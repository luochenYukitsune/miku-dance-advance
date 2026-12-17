// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins.Isolation;

/// <summary>
/// Headless out-of-process plugin worker host. Validates the environment-variable auth token
/// and plugin package SHA-256 digest before delegating lifecycle, command execution, and logging
/// to <see cref="PluginManager"/>.
/// </summary>
public sealed class IsolatedPluginWorkerHost
{
    public const int ExitCodeSuccess = 0;
    public const int ExitCodeInvalidArguments = 2;
    public const int ExitCodeAuthenticationFailed = 3;
    public const int ExitCodeFatalError = 4;

    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Entry-point dispatcher intended for the first line of <c>Program.Main</c>.
    /// Returns <c>true</c> if <c>--yukiori-plugin-worker</c> was handled headlessly.
    /// </summary>
    public static bool TryRunFromArgs(string[] args, out int exitCode)
    {
        if (args is null || args.Length == 0 || !string.Equals(args[0], PluginIpcProtocol.WorkerSwitch, StringComparison.Ordinal))
        {
            exitCode = ExitCodeSuccess;
            return false;
        }

        if (!TryParsePipeArgument(args, out string? pipeName, out string? parseError))
        {
            Console.Error.WriteLine(parseError);
            exitCode = ExitCodeInvalidArguments;
            return true;
        }

        string? expectedToken = Environment.GetEnvironmentVariable(PluginIpcProtocol.AuthTokenEnvVar);
        if (string.IsNullOrWhiteSpace(expectedToken))
        {
            Console.Error.WriteLine($"Missing required worker authentication environment variable '{PluginIpcProtocol.AuthTokenEnvVar}'.");
            exitCode = ExitCodeInvalidArguments;
            return true;
        }

        string? expectedDigest = Environment.GetEnvironmentVariable(PluginIpcProtocol.ExpectedDigestEnvVar);
        try
        {
            exitCode = RunNamedPipeAsync(pipeName!, expectedToken, expectedDigest, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"IsolatedPluginWorkerHost fatal error: {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
            exitCode = ExitCodeFatalError;
        }

        return true;
    }

    public static async Task<int> RunNamedPipeAsync(
        string pipeName,
        string expectedAuthToken,
        string? expectedEnvDigest,
        CancellationToken cancellationToken,
        int maxFrameBytes = PluginIpcProtocol.MaxFrameBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAuthToken);

        await using var channel = await PluginIpcChannel
            .ConnectClientAsync(pipeName, DefaultConnectTimeout, cancellationToken, maxFrameBytes)
            .ConfigureAwait(false);
        return await RunChannelAsync(channel, expectedAuthToken, expectedEnvDigest, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> RunChannelAsync(
        PluginIpcChannel channel,
        string expectedAuthToken,
        string? expectedEnvDigest,
        CancellationToken cancellationToken,
        TimeSpan? handshakeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAuthToken);

        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var host = new IsolatedPluginWorkerHost(channel, expectedAuthToken, expectedEnvDigest, workerCts);
        return await host.RunLoopAsync(handshakeTimeout ?? DefaultHandshakeTimeout).ConfigureAwait(false);
    }

    private readonly PluginIpcChannel _channel;
    private readonly byte[] _expectedTokenHash;
    private readonly string? _expectedEnvDigest;
    private readonly CancellationTokenSource _workerCts;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightCommands = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<PluginLogEntry> _pendingLogs = new();
    private readonly SemaphoreSlim _logFlushGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private PluginManager? _manager;
    private string? _activePluginId;
    private Dictionary<string, IPluginCommand> _commands = new(StringComparer.Ordinal);
    private long _logSequence;

    private IsolatedPluginWorkerHost(
        PluginIpcChannel channel,
        string expectedAuthToken,
        string? expectedEnvDigest,
        CancellationTokenSource workerCts)
    {
        _channel = channel;
        _expectedTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedAuthToken));
        _expectedEnvDigest = string.IsNullOrWhiteSpace(expectedEnvDigest) ? null : expectedEnvDigest.Trim();
        _workerCts = workerCts;
    }

    private async Task<int> RunLoopAsync(TimeSpan handshakeTimeout)
    {
        try
        {
            if (!await PerformHandshakeAsync(handshakeTimeout).ConfigureAwait(false))
                return ExitCodeAuthenticationFailed;

            while (!_workerCts.IsCancellationRequested)
            {
                PluginIpcEnvelope? envelope;
                try
                {
                    envelope = await _channel.ReceiveAsync(_workerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_workerCts.IsCancellationRequested)
                {
                    break;
                }
                catch (EndOfStreamException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }

                if (envelope is null)
                    break;

                bool keepRunning = await DispatchEnvelopeAsync(envelope).ConfigureAwait(false);
                if (!keepRunning)
                    break;
            }

            return ExitCodeSuccess;
        }
        finally
        {
            CancelAllInFlightCommands();
            await DisposeManagerAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> PerformHandshakeAsync(TimeSpan handshakeTimeout)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_workerCts.Token);
        timeoutCts.CancelAfter(handshakeTimeout);

        PluginIpcEnvelope? first;
        try
        {
            first = await _channel.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }

        if (first is null)
            return false;

        if (first.Kind != PluginIpcMessageKind.HelloRequest)
        {
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.HelloResponse,
                    first.RequestId,
                    new HelloResponsePayload(false, Environment.ProcessId, PluginIpcProtocol.ProtocolVersion, "Expected HelloRequest as first IPC message.")),
                CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        HelloRequestPayload hello;
        try
        {
            hello = PluginIpcProtocol.DeserializePayload<HelloRequestPayload>(first);
        }
        catch (Exception ex)
        {
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.HelloResponse,
                    first.RequestId,
                    new HelloResponsePayload(false, Environment.ProcessId, PluginIpcProtocol.ProtocolVersion, $"Invalid HelloRequest payload: {ex.Message}")),
                CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(hello.AuthToken ?? string.Empty));
        if (!CryptographicOperations.FixedTimeEquals(_expectedTokenHash, providedHash))
        {
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.HelloResponse,
                    first.RequestId,
                    new HelloResponsePayload(false, Environment.ProcessId, PluginIpcProtocol.ProtocolVersion, "Worker authentication token mismatch.")),
                CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        await _channel.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.HelloResponse,
                first.RequestId,
                new HelloResponsePayload(true, Environment.ProcessId, PluginIpcProtocol.ProtocolVersion, null)),
            _workerCts.Token).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> DispatchEnvelopeAsync(PluginIpcEnvelope envelope)
    {
        switch (envelope.Kind)
        {
            case PluginIpcMessageKind.StartPluginRequest:
                await HandleStartPluginAsync(envelope).ConfigureAwait(false);
                return true;

            case PluginIpcMessageKind.ExecuteCommandRequest:
                StartCommandExecution(envelope);
                return true;

            case PluginIpcMessageKind.CancelRequest:
                HandleCancelRequest(envelope);
                return true;

            case PluginIpcMessageKind.StopPluginRequest:
                await HandleStopPluginAsync(envelope).ConfigureAwait(false);
                return true;

            case PluginIpcMessageKind.ShutdownRequest:
                await HandleShutdownAsync(envelope).ConfigureAwait(false);
                return false;

            default:
                await SendSafeAsync(
                    PluginIpcProtocol.CreateEnvelope(
                        PluginIpcMessageKind.ErrorResponse,
                        envelope.RequestId,
                        new ErrorResponsePayload("unsupported_message", $"Unsupported IPC message kind '{envelope.Kind}'.")),
                    _workerCts.Token).ConfigureAwait(false);
                return true;
        }
    }

    private async Task HandleStartPluginAsync(PluginIpcEnvelope envelope)
    {
        await _lifecycleGate.WaitAsync(_workerCts.Token).ConfigureAwait(false);
        try
        {
            if (_manager is not null)
            {
                await SendStartFailureAsync(envelope.RequestId, "A plugin is already active in this worker process.").ConfigureAwait(false);
                return;
            }

            StartPluginRequestPayload request;
            try
            {
                request = PluginIpcProtocol.DeserializePayload<StartPluginRequestPayload>(envelope);
            }
            catch (Exception ex)
            {
                await SendStartFailureAsync(envelope.RequestId, $"Invalid StartPluginRequest: {ex.Message}").ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(request.PluginId)
                || string.IsNullOrWhiteSpace(request.PluginDirectory)
                || string.IsNullOrWhiteSpace(request.ExpectedPackageDigest))
            {
                await SendStartFailureAsync(envelope.RequestId, "StartPluginRequest requires pluginId, pluginDirectory, and expectedPackageDigest.").ConfigureAwait(false);
                return;
            }

            if (_expectedEnvDigest is not null
                && !string.Equals(_expectedEnvDigest, request.ExpectedPackageDigest, StringComparison.OrdinalIgnoreCase))
            {
                await SendStartFailureAsync(envelope.RequestId, "Expected package digest does not match worker environment pin.").ConfigureAwait(false);
                return;
            }

            if (!Version.TryParse(request.HostApplicationVersion, out var hostVersion))
            {
                await SendStartFailureAsync(envelope.RequestId, $"Invalid host application version '{request.HostApplicationVersion}'.").ConfigureAwait(false);
                return;
            }

            string fullPluginDir;
            string? parentDir;
            try
            {
                fullPluginDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.PluginDirectory));
                parentDir = Path.GetDirectoryName(fullPluginDir);
            }
            catch (Exception ex)
            {
                await SendStartFailureAsync(envelope.RequestId, $"Invalid plugin directory: {ex.Message}").ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(fullPluginDir))
            {
                await SendStartFailureAsync(envelope.RequestId, "Plugin directory does not exist or has no valid parent discovery root.").ConfigureAwait(false);
                return;
            }

            PluginManifest manifest;
            try
            {
                manifest = await PluginManifest.ReadAsync(fullPluginDir, _workerCts.Token).ConfigureAwait(false);
                if (!string.Equals(manifest.Id, request.PluginId, StringComparison.Ordinal))
                {
                    await SendStartFailureAsync(envelope.RequestId, $"Manifest plugin id '{manifest.Id}' does not match requested id '{request.PluginId}'.").ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(manifest.Package.Digest, request.ExpectedPackageDigest, StringComparison.OrdinalIgnoreCase))
                {
                    await SendStartFailureAsync(envelope.RequestId, "Plugin package SHA-256 digest mismatch during worker verification.").ConfigureAwait(false);
                    return;
                }

                manifest.Package.Verify(fullPluginDir, _workerCts.Token);
            }
            catch (Exception ex)
            {
                await SendStartFailureAsync(envelope.RequestId, $"Worker package verification failed: {Describe(ex)}").ConfigureAwait(false);
                return;
            }

            var allowedSet = new HashSet<string>(request.AllowedCapabilities ?? [], StringComparer.Ordinal);
            foreach (string capability in manifest.Capabilities)
            {
                if (!allowedSet.Contains(capability))
                {
                    await SendStartFailureAsync(envelope.RequestId, $"Plugin capability '{capability}' is not permitted for out-of-process worker execution.").ConfigureAwait(false);
                    return;
                }
            }

            List<PluginCapability> hostCapabilities;
            try
            {
                hostCapabilities = BuildHostCapabilities(allowedSet);
            }
            catch (Exception ex)
            {
                await SendStartFailureAsync(envelope.RequestId, Describe(ex)).ConfigureAwait(false);
                return;
            }

            var hostInfo = new PluginHostInfo(hostVersion, request.HostApiVersion, request.HostLanguage ?? "en");
            var manager = new PluginManager(hostInfo, hostCapabilities, services: null, logSink: EnqueueLog);
            try
            {
                var refreshResult = await manager.RefreshAsync([parentDir], _workerCts.Token).ConfigureAwait(false);
                if (!refreshResult.Succeeded)
                {
                    await manager.DisposeAsync().ConfigureAwait(false);
                    await SendStartFailureAsync(envelope.RequestId, refreshResult.Diagnostic ?? "Worker plugin refresh failed.").ConfigureAwait(false);
                    return;
                }

                var enableResult = await manager.EnableApprovedAsync(
                    request.PluginId,
                    info => PluginPaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(info.Directory)), fullPluginDir)
                        && info.Package is not null
                        && string.Equals(info.Package.Digest, request.ExpectedPackageDigest, StringComparison.OrdinalIgnoreCase),
                    _workerCts.Token).ConfigureAwait(false);

                await FlushPendingLogsAsync(_workerCts.Token).ConfigureAwait(false);

                if (!enableResult.Succeeded)
                {
                    await manager.DisposeAsync().ConfigureAwait(false);
                    await SendStartFailureAsync(envelope.RequestId, enableResult.Diagnostic ?? "Plugin failed to start in worker.").ConfigureAwait(false);
                    return;
                }

                var registered = manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)
                    .Where(e => string.Equals(e.PluginId, request.PluginId, StringComparison.Ordinal))
                    .ToArray();

                var commandMap = new Dictionary<string, IPluginCommand>(StringComparer.Ordinal);
                var descriptors = new List<PluginCommandDescriptorDto>(registered.Length);
                foreach (var ext in registered)
                {
                    commandMap[ext.RegistrationId] = ext.Value;
                    descriptors.Add(new PluginCommandDescriptorDto(
                        ext.RegistrationId,
                        PluginLocalizedTextDto.FromLocalizedText(ext.Value.Title),
                        ext.Value.Description is { } desc ? PluginLocalizedTextDto.FromLocalizedText(desc) : null));
                }

                _manager = manager;
                _activePluginId = request.PluginId;
                _commands = commandMap;

                await _channel.SendAsync(
                    PluginIpcProtocol.CreateEnvelope(
                        PluginIpcMessageKind.StartPluginResponse,
                        envelope.RequestId,
                        new StartPluginResponsePayload(true, null, descriptors)),
                    _workerCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await manager.DisposeAsync().ConfigureAwait(false);
                await FlushPendingLogsAsync(CancellationToken.None).ConfigureAwait(false);
                await SendStartFailureAsync(envelope.RequestId, Describe(ex)).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void StartCommandExecution(PluginIpcEnvelope envelope)
    {
        var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(_workerCts.Token);
        if (!_inFlightCommands.TryAdd(envelope.RequestId, cmdCts))
        {
            cmdCts.Dispose();
            _ = SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandResponse,
                    envelope.RequestId,
                    new ExecuteCommandResponsePayload(false, ErrorType: nameof(InvalidOperationException), ErrorMessage: "Duplicate command request id.")),
                _workerCts.Token);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteCommandCoreAsync(envelope, cmdCts.Token).ConfigureAwait(false);
            }
            finally
            {
                if (_inFlightCommands.TryRemove(envelope.RequestId, out var removed))
                    removed.Dispose();
            }
        });
    }

    private async Task ExecuteCommandCoreAsync(PluginIpcEnvelope envelope, CancellationToken cancellationToken)
    {
        ExecuteCommandRequestPayload request;
        try
        {
            request = PluginIpcProtocol.DeserializePayload<ExecuteCommandRequestPayload>(envelope);
        }
        catch (Exception ex)
        {
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandResponse,
                    envelope.RequestId,
                    new ExecuteCommandResponsePayload(false, ErrorType: nameof(InvalidDataException), ErrorMessage: ex.Message)),
                _workerCts.Token).ConfigureAwait(false);
            return;
        }

        if (!_commands.TryGetValue(request.RegistrationId, out var command))
        {
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandResponse,
                    envelope.RequestId,
                    new ExecuteCommandResponsePayload(false, ErrorType: nameof(KeyNotFoundException), ErrorMessage: $"Command '{request.RegistrationId}' is not registered in worker.")),
                _workerCts.Token).ConfigureAwait(false);
            return;
        }

        try
        {
            var selection = request.Selection?.ToSummary() ?? WorkspaceSelectionSummary.Empty;
            var cmdContext = new PluginCommandContext(
                request.Language ?? "en",
                selection,
                Ui: null,
                request.TargetMetadata);

            var result = await command.ExecuteAsync(cmdContext, cancellationToken).ConfigureAwait(false);
            await FlushPendingLogsAsync(_workerCts.Token).ConfigureAwait(false);

            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandResponse,
                    envelope.RequestId,
                    new ExecuteCommandResponsePayload(true, result.Message ?? string.Empty)),
                _workerCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FlushPendingLogsAsync(CancellationToken.None).ConfigureAwait(false);
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandResponse,
                    envelope.RequestId,
                    new ExecuteCommandResponsePayload(
                        false,
                        ErrorType: nameof(OperationCanceledException),
                        ErrorMessage: "Command execution was canceled.",
                        WasCanceled: true)),
                _workerCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await FlushPendingLogsAsync(CancellationToken.None).ConfigureAwait(false);
            var actual = ex.GetBaseException();
            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandResponse,
                    envelope.RequestId,
                    new ExecuteCommandResponsePayload(
                        false,
                        ErrorType: actual.GetType().Name,
                        ErrorMessage: Limit(actual.Message),
                        WasCanceled: false)),
                _workerCts.Token).ConfigureAwait(false);
        }
    }

    private void HandleCancelRequest(PluginIpcEnvelope envelope)
    {
        try
        {
            var payload = PluginIpcProtocol.DeserializePayload<CancelRequestPayload>(envelope);
            if (!string.IsNullOrWhiteSpace(payload.TargetRequestId)
                && _inFlightCommands.TryGetValue(payload.TargetRequestId, out var cts))
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        catch
        {
            // Malformed cancel notification is ignored rather than crashing the loop.
        }
    }

    private async Task HandleStopPluginAsync(PluginIpcEnvelope envelope)
    {
        CancelAllInFlightCommands();
        await _lifecycleGate.WaitAsync(_workerCts.Token).ConfigureAwait(false);
        try
        {
            if (_manager is null || _activePluginId is null)
            {
                await SendSafeAsync(
                    PluginIpcProtocol.CreateEnvelope(
                        PluginIpcMessageKind.StopPluginResponse,
                        envelope.RequestId,
                        new StopPluginResponsePayload(true, null)),
                    _workerCts.Token).ConfigureAwait(false);
                return;
            }

            var manager = _manager;
            var pluginId = _activePluginId;
            _manager = null;
            _activePluginId = null;
            _commands = new Dictionary<string, IPluginCommand>(StringComparer.Ordinal);

            var disableResult = await manager.DisableAsync(pluginId, _workerCts.Token).ConfigureAwait(false);
            await manager.DisposeAsync().ConfigureAwait(false);
            await FlushPendingLogsAsync(_workerCts.Token).ConfigureAwait(false);

            await SendSafeAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.StopPluginResponse,
                    envelope.RequestId,
                    new StopPluginResponsePayload(disableResult.Succeeded, disableResult.Diagnostic)),
                _workerCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task HandleShutdownAsync(PluginIpcEnvelope envelope)
    {
        CancelAllInFlightCommands();
        await DisposeManagerAsync().ConfigureAwait(false);
        await FlushPendingLogsAsync(CancellationToken.None).ConfigureAwait(false);
        await SendSafeAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.ShutdownResponse,
                envelope.RequestId,
                new ShutdownResponsePayload(true)),
            CancellationToken.None).ConfigureAwait(false);
    }

    private void EnqueueLog(PluginLogEntry entry)
    {
        _pendingLogs.Enqueue(entry);
        _ = FlushPendingLogsAsync(_workerCts.Token);
    }

    private async Task FlushPendingLogsAsync(CancellationToken cancellationToken)
    {
        if (_pendingLogs.IsEmpty)
            return;

        try
        {
            await _logFlushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            while (_pendingLogs.TryDequeue(out var entry))
            {
                long seq = Interlocked.Increment(ref _logSequence);
                var envelope = PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.LogNotification,
                    $"log-{seq}",
                    LogNotificationPayload.FromLogEntry(entry));
                await SendSafeAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _logFlushGate.Release();
        }
    }

    private void CancelAllInFlightCommands()
    {
        foreach (var pair in _inFlightCommands)
        {
            try { pair.Value.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task DisposeManagerAsync()
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var manager = _manager;
            _manager = null;
            _activePluginId = null;
            _commands = new Dictionary<string, IPluginCommand>(StringComparer.Ordinal);
            if (manager is not null)
                await manager.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private Task SendStartFailureAsync(string requestId, string diagnostic) =>
        SendSafeAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.StartPluginResponse,
                requestId,
                new StartPluginResponsePayload(false, Limit(diagnostic), [])),
            _workerCts.Token);

    private async Task SendSafeAsync(PluginIpcEnvelope envelope, CancellationToken cancellationToken)
    {
        try
        {
            await _channel.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transport failures during shutdown or host disconnect.
        }
    }

    private static List<PluginCapability> BuildHostCapabilities(HashSet<string> allowedCapabilities)
    {
        var result = new List<PluginCapability>();
        foreach (string cap in allowedCapabilities)
        {
            if (string.Equals(cap, PluginCapabilities.EditorCommands, StringComparison.Ordinal))
            {
                result.Add(new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)));
            }
            else
            {
                throw new InvalidOperationException($"Capability '{cap}' is not supported by the PR1 out-of-process worker host.");
            }
        }

        return result;
    }

    private static bool TryParsePipeArgument(string[] args, out string? pipeName, out string? error)
    {
        pipeName = null;
        error = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], PluginIpcProtocol.PipeNameArg, StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = $"Missing value for '{PluginIpcProtocol.PipeNameArg}'.";
                    return false;
                }

                pipeName = args[++i];
            }
            else
            {
                error = $"Unknown worker argument '{args[i]}'.";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            error = $"Missing required worker argument '{PluginIpcProtocol.PipeNameArg} <pipe-name>'.";
            return false;
        }

        return true;
    }

    private static string Describe(Exception exception)
    {
        var actual = exception.GetBaseException();
        return Limit($"{actual.GetType().Name}: {actual.Message}");
    }

    private static string Limit(string value) => value.Length <= 2048 ? value : value[..2048];
}
