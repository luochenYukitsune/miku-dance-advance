// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins.Isolation;

public enum IsolatedPluginSessionState
{
    Created = 0,
    Starting = 1,
    Running = 2,
    Stopping = 3,
    Stopped = 4,
    Faulted = 5,
    Disposed = 6
}

/// <summary>Thread-safe, validated lifecycle state machine for one isolated plugin worker session.</summary>
public sealed class IsolatedPluginSessionStateMachine
{
    private readonly object _sync = new();
    private IsolatedPluginSessionState _state = IsolatedPluginSessionState.Created;

    public IsolatedPluginSessionState Current
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    public static bool IsValidTransition(IsolatedPluginSessionState from, IsolatedPluginSessionState to) =>
        (from, to) switch
        {
            (IsolatedPluginSessionState.Created, IsolatedPluginSessionState.Starting) => true,
            (IsolatedPluginSessionState.Created, IsolatedPluginSessionState.Faulted) => true,
            (IsolatedPluginSessionState.Created, IsolatedPluginSessionState.Disposed) => true,
            (IsolatedPluginSessionState.Starting, IsolatedPluginSessionState.Running) => true,
            (IsolatedPluginSessionState.Starting, IsolatedPluginSessionState.Stopping) => true,
            (IsolatedPluginSessionState.Starting, IsolatedPluginSessionState.Faulted) => true,
            (IsolatedPluginSessionState.Starting, IsolatedPluginSessionState.Disposed) => true,
            (IsolatedPluginSessionState.Running, IsolatedPluginSessionState.Stopping) => true,
            (IsolatedPluginSessionState.Running, IsolatedPluginSessionState.Faulted) => true,
            (IsolatedPluginSessionState.Running, IsolatedPluginSessionState.Disposed) => true,
            (IsolatedPluginSessionState.Stopping, IsolatedPluginSessionState.Stopped) => true,
            (IsolatedPluginSessionState.Stopping, IsolatedPluginSessionState.Faulted) => true,
            (IsolatedPluginSessionState.Stopping, IsolatedPluginSessionState.Disposed) => true,
            (IsolatedPluginSessionState.Stopped, IsolatedPluginSessionState.Disposed) => true,
            (IsolatedPluginSessionState.Faulted, IsolatedPluginSessionState.Disposed) => true,
            _ => false
        };

    public void TransitionTo(IsolatedPluginSessionState next)
    {
        lock (_sync)
        {
            if (!IsValidTransition(_state, next))
                throw new InvalidOperationException($"Invalid isolated plugin session state transition: {_state} -> {next}.");
            _state = next;
        }
    }

    public bool TryTransitionTo(IsolatedPluginSessionState next, out IsolatedPluginSessionState previous)
    {
        lock (_sync)
        {
            previous = _state;
            if (!IsValidTransition(_state, next))
                return false;
            _state = next;
            return true;
        }
    }
}

/// <summary>
/// Thread-safe UTF-8 diagnostic buffer strictly capped at <see cref="MaxBytes"/> (16 KiB by default).
/// </summary>
public sealed class BoundedStderrBuffer
{
    private readonly object _sync = new();
    private readonly byte[] _storage;
    private int _storedBytes;
    private long _totalBytesReceived;
    private bool _truncated;

    public BoundedStderrBuffer(int maxBytes = PluginExecutionPolicy.DefaultMaxStderrBytes)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");
        MaxBytes = maxBytes;
        _storage = new byte[maxBytes];
    }

    public int MaxBytes { get; }

    public int StoredBytes
    {
        get { lock (_sync) return _storedBytes; }
    }

    public long TotalBytesReceived
    {
        get { lock (_sync) return _totalBytesReceived; }
    }

    public bool WasTruncated
    {
        get { lock (_sync) return _truncated; }
    }

    public void AppendBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;

        lock (_sync)
        {
            _totalBytesReceived += bytes.Length;
            int remaining = _storage.Length - _storedBytes;
            if (remaining <= 0)
            {
                _truncated = true;
                return;
            }

            if (bytes.Length <= remaining)
            {
                bytes.CopyTo(_storage.AsSpan(_storedBytes));
                _storedBytes += bytes.Length;
            }
            else
            {
                bytes[..remaining].CopyTo(_storage.AsSpan(_storedBytes));
                _storedBytes += remaining;
                _truncated = true;
            }
        }
    }

    public void AppendText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        AppendBytes(Encoding.UTF8.GetBytes(text));
    }

    public string GetText()
    {
        lock (_sync)
        {
            if (_storedBytes == 0)
                return string.Empty;

            int validLength = TrimTrailingIncompleteUtf8Sequence(_storage.AsSpan(0, _storedBytes));
            return validLength == 0 ? string.Empty : Encoding.UTF8.GetString(_storage, 0, validLength);
        }
    }

    private static int TrimTrailingIncompleteUtf8Sequence(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty)
            return 0;

        int end = span.Length;
        int lookback = Math.Min(end, 4);
        int start = end - lookback;
        int leadIndex = end - 1;
        while (leadIndex >= start && (span[leadIndex] & 0b1100_0000) == 0b1000_0000)
            leadIndex--;

        if (leadIndex < start)
            return start;

        byte lead = span[leadIndex];
        int expectedLen = lead switch
        {
            < 0x80 => 1,
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => -1
        };

        if (expectedLen < 0)
            return leadIndex;

        int actualLen = end - leadIndex;
        return actualLen < expectedLen ? leadIndex : end;
    }
}

/// <summary>Exception raised when an out-of-process worker crashes or is terminated during an operation.</summary>
public sealed class IsolatedPluginFaultException(
    string pluginId,
    int? workerProcessId,
    int? exitCode,
    string message,
    string? stderr = null) : InvalidOperationException(message)
{
    public string PluginId { get; } = pluginId;
    public int? WorkerProcessId { get; } = workerProcessId;
    public int? ExitCode { get; } = exitCode;
    public string? Stderr { get; } = stderr;
}

/// <summary>
/// Owns a single out-of-process plugin worker process, its Windows Job Object guard, CurrentUserOnly NamedPipe,
/// 16 KiB bounded stderr capture, timeout/cancellation enforcement, and proxy withdrawal on fault.
/// </summary>
public sealed class IsolatedPluginSession : IAsyncDisposable
{
    private readonly string _pluginId;
    private readonly string _pluginDirectory;
    private readonly string _expectedPackageDigest;
    private readonly PluginHostInfo _hostInfo;
    private readonly IReadOnlyList<string> _allowedCapabilities;
    private readonly IsolatedPluginWorkerLaunchSpec _launchSpec;
    private readonly PluginExecutionPolicy _policy;
    private readonly Action<PluginLogEntry>? _logSink;
    private readonly Action<IsolatedPluginSession, string, int?>? _onFaulted;
    private readonly IsolatedPluginSessionStateMachine _stateMachine = new();
    private readonly BoundedStderrBuffer _stderr;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginIpcEnvelope>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private readonly object _faultSync = new();
    private readonly object _disposeSync = new();

    private PluginIpcChannel? _channel;
    private Process? _process;
    private WindowsJobObjectGuard? _jobGuard;
    private Task? _readLoopTask;
    private Task? _stderrTask;
    private Task? _stdoutTask;
    private Task? _exitMonitorTask;
    private Task? _disposeTask;
    private long _requestCounter;
    private int _proxiesWithdrawn;
    private bool _faultHandled;
    private int? _workerProcessId;
    private int? _exitCode;
    private string? _faultDiagnostic;
    private IReadOnlyList<ExtensionRegistration> _registrations = [];

    internal IsolatedPluginSession(
        string pluginId,
        string pluginDirectory,
        string expectedPackageDigest,
        PluginHostInfo hostInfo,
        IReadOnlyList<string> allowedCapabilities,
        IsolatedPluginWorkerLaunchSpec launchSpec,
        PluginExecutionPolicy policy,
        Action<PluginLogEntry>? logSink = null,
        Action<IsolatedPluginSession, string, int?>? onFaulted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPackageDigest);
        ArgumentNullException.ThrowIfNull(hostInfo);
        ArgumentNullException.ThrowIfNull(allowedCapabilities);
        ArgumentNullException.ThrowIfNull(launchSpec);
        ArgumentNullException.ThrowIfNull(policy);

        policy.Validate();
        _pluginId = pluginId;
        _pluginDirectory = Path.GetFullPath(pluginDirectory);
        _expectedPackageDigest = expectedPackageDigest;
        _hostInfo = hostInfo;
        _allowedCapabilities = allowedCapabilities.ToArray();
        _launchSpec = launchSpec;
        _policy = policy;
        _logSink = logSink;
        _onFaulted = onFaulted;
        _stderr = new BoundedStderrBuffer(policy.MaxStderrBytes);
    }

    internal static IsolatedPluginSession ForEntry(
        PluginCatalogEntry entry, PluginHostInfo host, IsolatedPluginWorkerLaunchSpec launch,
        PluginExecutionPolicy policy, Action<PluginLogEntry>? log,
        Action<IsolatedPluginSession, string, int?> faulted) =>
        new(entry.Id, entry.Directory, entry.Manifest!.Package.Digest, host,
            entry.Manifest.Capabilities.ToArray(), launch, policy, log, faulted);

    internal bool CanPublish => State == IsolatedPluginSessionState.Running && !ProxiesWithdrawn;

    internal async Task<PluginOperationResult> StopAndDisposeAsync()
    {
        try { return await StopAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { await DisposeAsync().ConfigureAwait(false); }
    }

    public string PluginId => _pluginId;
    public IsolatedPluginSessionState State => _stateMachine.Current;
    public int? WorkerProcessId => _workerProcessId;
    public int? ExitCode => _exitCode;
    public bool ProxiesWithdrawn => Volatile.Read(ref _proxiesWithdrawn) != 0;
    public bool IsBoundToJobObject { get; private set; }
    public string? JobObjectDiagnostic { get; private set; }
    public bool StderrWasTruncated => _stderr.WasTruncated;
    public long StderrBytesReceived => _stderr.TotalBytesReceived;
    internal IReadOnlyList<ExtensionRegistration> CommandRegistrations => _registrations;

    public string GetStderrText() => _stderr.GetText();

    internal async Task<PluginOperationResult> StartAsync(CancellationToken cancellationToken)
    {
        _stateMachine.TransitionTo(IsolatedPluginSessionState.Starting);
        string pipeName = PluginIpcChannel.CreateUniquePipeName();
        string authToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);
        startupCts.CancelAfter(_policy.StartupTimeout);

        try
        {
            _channel = PluginIpcChannel.CreateServer(pipeName, _policy.MaxIpcFrameBytes);
            if (_policy.BindWorkerToJobObject && WindowsJobObjectGuard.IsSupported)
            {
                _jobGuard = WindowsJobObjectGuard.TryCreate(out string? createDiag);
                if (_jobGuard is null && !string.IsNullOrWhiteSpace(createDiag))
                {
                    JobObjectDiagnostic = createDiag;
                    EmitHostWarning($"Windows Job Object creation failed for plugin '{_pluginId}'; relying on host-PID worker exit monitor. {createDiag}");
                }
            }

            _process = StartWorkerProcess(pipeName, authToken);
            _workerProcessId = _process.Id;
            if (_jobGuard is not null)
            {
                if (_jobGuard.TryAssignProcess(_process, out string? assignDiag))
                {
                    IsBoundToJobObject = true;
                    JobObjectDiagnostic = null;
                }
                else
                {
                    IsBoundToJobObject = false;
                    JobObjectDiagnostic = assignDiag;
                    Interlocked.Exchange(ref _jobGuard, null)?.Dispose();
                    if (!_process.HasExited && !string.IsNullOrWhiteSpace(assignDiag))
                    {
                        EmitHostWarning($"Windows Job Object assignment failed for plugin '{_pluginId}' (pid={_workerProcessId}); relying on host-PID worker exit monitor. {assignDiag}");
                    }
                }
            }

            _stdoutTask = DrainStreamAsync(_process.StandardOutput.BaseStream);
            _stderrTask = CaptureStderrAsync(_process.StandardError.BaseStream);

            using var connectLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(startupCts.Token);
            var earlyExitMonitor = MonitorEarlyExitAsync(_process, connectLinkedCts);

            TimeSpan acceptTimeout = _policy.PipeConnectTimeout < _policy.StartupTimeout
                ? _policy.PipeConnectTimeout
                : _policy.StartupTimeout;

            try
            {
                await _channel.WaitForConnectionAsync(acceptTimeout, connectLinkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _process.HasExited)
            {
                await AwaitStderrBrieflyAsync().ConfigureAwait(false);
                string diag = BuildProcessExitDiagnostic("Worker exited before establishing IPC connection.");
                await FailStartupAsync(diag).ConfigureAwait(false);
                return new PluginOperationResult(false, diag);
            }
            finally
            {
                try { connectLinkedCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            // Perform Hello handshake before starting the multiplexed read loop.
            string helloId = NextRequestId("hello");
            await _channel.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.HelloRequest,
                    helloId,
                    new HelloRequestPayload(authToken, Environment.ProcessId)),
                startupCts.Token).ConfigureAwait(false);

            PluginIpcEnvelope? helloReply = await _channel.ReceiveAsync(startupCts.Token).ConfigureAwait(false);
            if (helloReply is null || helloReply.Kind != PluginIpcMessageKind.HelloResponse)
            {
                await AwaitStderrBrieflyAsync().ConfigureAwait(false);
                string diag = BuildProcessExitDiagnostic("Worker closed connection or sent an invalid HelloResponse.");
                await FailStartupAsync(diag).ConfigureAwait(false);
                return new PluginOperationResult(false, diag);
            }

            var helloPayload = PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(helloReply);
            if (!helloPayload.Accepted)
            {
                string diag = $"Worker rejected handshake: {helloPayload.Error ?? "authentication failed"}";
                await FailStartupAsync(diag).ConfigureAwait(false);
                return new PluginOperationResult(false, diag);
            }

            if (helloPayload.ProtocolVersion != PluginIpcProtocol.ProtocolVersion
                || helloPayload.WorkerProcessId != _workerProcessId)
            {
                string diag = $"Worker handshake identity mismatch (protocol={helloPayload.ProtocolVersion}, pid={helloPayload.WorkerProcessId}, expectedPid={_workerProcessId}).";
                await FailStartupAsync(diag).ConfigureAwait(false);
                return new PluginOperationResult(false, diag);
            }

            // Start multiplexed receive loop and exit monitor.
            _readLoopTask = Task.Run(() => ReadLoopAsync(_channel, _sessionCts.Token));
            _exitMonitorTask = Task.Run(() => MonitorProcessExitAsync(_process));

            var startPayload = new StartPluginRequestPayload(
                _pluginId,
                _pluginDirectory,
                _expectedPackageDigest,
                _hostInfo.ApplicationVersion.ToString(),
                _hostInfo.ApiVersion,
                _hostInfo.Language,
                _allowedCapabilities);

            var startReply = await SendRequestAsync(
                PluginIpcMessageKind.StartPluginRequest,
                startPayload,
                startupCts.Token).ConfigureAwait(false);

            if (startReply.Kind != PluginIpcMessageKind.StartPluginResponse)
            {
                string diag = $"Unexpected response kind '{startReply.Kind}' during plugin startup.";
                await FailStartupAsync(diag).ConfigureAwait(false);
                return new PluginOperationResult(false, diag);
            }

            var startResponse = PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(startReply);
            if (!startResponse.Succeeded)
            {
                string diag = startResponse.Diagnostic ?? "Plugin failed to start in isolated worker.";
                await FailStartupAsync(diag).ConfigureAwait(false);
                return new PluginOperationResult(false, diag);
            }

            var regs = new List<ExtensionRegistration>(startResponse.Commands.Count);
            foreach (var descriptor in startResponse.Commands)
            {
                var proxy = new IsolatedCommandProxy(
                    this,
                    descriptor.RegistrationId,
                    descriptor.Title.ToLocalizedText(),
                    descriptor.Description?.ToLocalizedText());
                regs.Add(new ExtensionRegistration(_pluginId, PluginCapabilities.EditorCommands, descriptor.RegistrationId, proxy));
            }

            _registrations = regs.AsReadOnly();
            _stateMachine.TransitionTo(IsolatedPluginSessionState.Running);
            return new PluginOperationResult(true);
        }
        catch (TimeoutException ex)
        {
            string diag = $"Plugin '{_pluginId}' startup timed out after {_policy.StartupTimeout.TotalMilliseconds:F0} ms: {ex.Message}";
            await FailStartupAsync(diag).ConfigureAwait(false);
            return new PluginOperationResult(false, diag);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            string diag = $"Plugin '{_pluginId}' startup timed out after {_policy.StartupTimeout.TotalMilliseconds:F0} ms.";
            await FailStartupAsync(diag).ConfigureAwait(false);
            return new PluginOperationResult(false, diag);
        }
        catch (OperationCanceledException)
        {
            string diag = $"Plugin '{_pluginId}' startup was canceled.";
            await FailStartupAsync(diag).ConfigureAwait(false);
            return new PluginOperationResult(false, diag);
        }
        catch (Exception ex)
        {
            await AwaitStderrBrieflyAsync().ConfigureAwait(false);
            string diag = BuildProcessExitDiagnostic($"Plugin '{_pluginId}' failed to start in isolated worker: {ex.GetBaseException().Message}");
            await FailStartupAsync(diag).ConfigureAwait(false);
            return new PluginOperationResult(false, diag);
        }
    }

    internal async Task<PluginOperationResult> StopAsync(CancellationToken cancellationToken)
    {
        await _stopGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            WithdrawProxies();

            var current = _stateMachine.Current;
            if (current is IsolatedPluginSessionState.Stopped or IsolatedPluginSessionState.Disposed)
                return new PluginOperationResult(true);

            if (current == IsolatedPluginSessionState.Faulted)
            {
                TerminateWorkerProcessTree();
                await CleanupResourcesAsync().ConfigureAwait(false);
                return new PluginOperationResult(true);
            }

            if (current == IsolatedPluginSessionState.Created)
            {
                _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Disposed, out _);
                return new PluginOperationResult(true);
            }

            _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Stopping, out _);

            string? diagnostic = null;
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shutdownCts.CancelAfter(_policy.ShutdownTimeout);

            try
            {
                if (_channel is not null && _channel.IsConnected)
                {
                    var stopReply = await SendRequestAsync(
                        PluginIpcMessageKind.StopPluginRequest,
                        new StopPluginRequestPayload(_pluginId),
                        shutdownCts.Token).ConfigureAwait(false);

                    if (stopReply.Kind == PluginIpcMessageKind.StopPluginResponse)
                    {
                        var stopResp = PluginIpcProtocol.DeserializePayload<StopPluginResponsePayload>(stopReply);
                        if (!stopResp.Succeeded)
                            diagnostic = stopResp.Diagnostic ?? "Plugin reported failure during StopAsync.";
                    }

                    try
                    {
                        _ = await SendRequestAsync(
                            PluginIpcMessageKind.ShutdownRequest,
                            new ShutdownRequestPayload("host-disable"),
                            shutdownCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Worker may already be exiting cleanly.
                    }
                }

                if (_process is not null && !_process.HasExited)
                    await _process.WaitForExitAsync(shutdownCts.Token).ConfigureAwait(false);

                if (_process is not null && _process.HasExited)
                    _exitCode = _process.ExitCode;

                _stateMachine.TryTransitionTo(
                    diagnostic is null ? IsolatedPluginSessionState.Stopped : IsolatedPluginSessionState.Faulted,
                    out _);
            }
            catch (OperationCanceledException)
            {
                diagnostic = $"Plugin '{_pluginId}' shutdown timed out after {_policy.ShutdownTimeout.TotalMilliseconds:F0} ms; worker process tree terminated.";
                TerminateWorkerProcessTree();
                _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Faulted, out _);
            }
            catch (Exception ex)
            {
                diagnostic = $"Plugin '{_pluginId}' shutdown failed: {ex.GetBaseException().Message}";
                TerminateWorkerProcessTree();
                _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Faulted, out _);
            }
            finally
            {
                await CleanupResourcesAsync().ConfigureAwait(false);
            }

            return diagnostic is null
                ? new PluginOperationResult(true)
                : new PluginOperationResult(false, diagnostic);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    internal async ValueTask<PluginCommandResult> ExecuteCommandAsync(
        string registrationId,
        PluginCommandContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ProxiesWithdrawn || _stateMachine.Current != IsolatedPluginSessionState.Running)
        {
            throw new InvalidOperationException(
                $"Isolated plugin '{_pluginId}' is no longer active (state={_stateMachine.Current}); command proxy '{registrationId}' has been withdrawn.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string requestId = NextRequestId("cmd");
        var tcs = new TaskCompletionSource<PluginIpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingRequests.TryAdd(requestId, tcs))
            throw new InvalidOperationException("Failed to allocate unique IPC request identifier.");

        try
        {
            if (ProxiesWithdrawn || _stateMachine.Current != IsolatedPluginSessionState.Running)
            {
                throw CreateSessionInactiveException(
                    $"Isolated plugin '{_pluginId}' is no longer active (state={_stateMachine.Current}); command proxy '{registrationId}' has been withdrawn.");
            }

            var payload = new ExecuteCommandRequestPayload(
                registrationId,
                context.Language ?? "en",
                WorkspaceSelectionDto.FromSummary(context.Selection ?? WorkspaceSelectionSummary.Empty),
                context.TargetMetadata);

            var envelope = PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ExecuteCommandRequest, requestId, payload);
            await SendEnvelopeOrFaultAsync(envelope, cancellationToken).ConfigureAwait(false);

            PluginIpcEnvelope reply = await WaitForCommandResponseAsync(requestId, tcs.Task, cancellationToken).ConfigureAwait(false);
            if (reply.Kind != PluginIpcMessageKind.ExecuteCommandResponse)
                throw new InvalidDataException($"Unexpected IPC response kind '{reply.Kind}' for command '{registrationId}'.");

            var response = PluginIpcProtocol.DeserializePayload<ExecuteCommandResponsePayload>(reply);
            if (response.WasCanceled)
                throw new OperationCanceledException(response.ErrorMessage ?? "Plugin command was canceled.", cancellationToken);

            if (!response.Succeeded)
            {
                throw new InvalidOperationException(
                    $"{response.ErrorType ?? "PluginCommandException"}: {response.ErrorMessage ?? "Command failed in isolated worker."}");
            }

            return new PluginCommandResult(response.Message ?? string.Empty);
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }
    }

    private async Task<PluginIpcEnvelope> WaitForCommandResponseAsync(
        string requestId,
        Task<PluginIpcEnvelope> responseTask,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(_policy.CommandTimeout);
        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        Task completed;
        try
        {
            completed = await Task.WhenAny(responseTask, Task.Delay(Timeout.InfiniteTimeSpan, combinedCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            completed = Task.CompletedTask;
        }

        if (ReferenceEquals(completed, responseTask))
            return await responseTask.ConfigureAwait(false);

        // Request cancellation in the worker first.
        await TrySendCancelAsync(requestId).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
        {
            Task graceCompleted = await Task.WhenAny(responseTask, Task.Delay(_policy.CancellationGracePeriod)).ConfigureAwait(false);
            if (ReferenceEquals(graceCompleted, responseTask))
            {
                try
                {
                    var reply = await responseTask.ConfigureAwait(false);
                    if (reply.Kind == PluginIpcMessageKind.ExecuteCommandResponse)
                    {
                        var resp = PluginIpcProtocol.DeserializePayload<ExecuteCommandResponsePayload>(reply);
                        if (resp.WasCanceled)
                            throw new OperationCanceledException("Plugin command was cooperatively canceled.", cancellationToken);
                        return reply;
                    }
                }
                catch (IsolatedPluginFaultException)
                {
                    throw new OperationCanceledException("Plugin worker faulted during cancellation.", cancellationToken);
                }
                catch (InvalidOperationException) when (IsExpectedShutdownState())
                {
                    throw new OperationCanceledException("Plugin session stopped during cancellation.", cancellationToken);
                }
            }

            if (IsExpectedShutdownState())
                throw new OperationCanceledException($"Isolated plugin '{_pluginId}' stopped while command was canceling.", cancellationToken);

            string cancelDiag = $"Plugin '{_pluginId}' did not honor cancellation within {_policy.CancellationGracePeriod.TotalMilliseconds:F0} ms; worker process tree terminated.";
            FaultAndTerminate(cancelDiag);
            throw new OperationCanceledException(cancelDiag, cancellationToken);
        }

        if (IsExpectedShutdownState())
        {
            throw CreateSessionInactiveException(
                $"Isolated plugin '{_pluginId}' was stopped or disposed while a command was in flight (state={_stateMachine.Current}).");
        }

        string timeoutDiag = $"Plugin '{_pluginId}' command timed out after {_policy.CommandTimeout.TotalMilliseconds:F0} ms; worker process tree terminated.";
        FaultAndTerminate(timeoutDiag);
        throw new TimeoutException(timeoutDiag);
    }

    private async Task<PluginIpcEnvelope> SendRequestAsync<TPayload>(
        PluginIpcMessageKind kind,
        TPayload payload,
        CancellationToken cancellationToken)
    {
        string requestId = NextRequestId(kind.ToString());
        var tcs = new TaskCompletionSource<PluginIpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingRequests.TryAdd(requestId, tcs))
            throw new InvalidOperationException("Failed to allocate unique IPC request identifier.");

        try
        {
            var envelope = PluginIpcProtocol.CreateEnvelope(kind, requestId, payload);
            await SendEnvelopeOrFaultAsync(envelope, cancellationToken).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }
    }

    private async Task SendEnvelopeOrFaultAsync(PluginIpcEnvelope envelope, CancellationToken cancellationToken)
    {
        var channel = _channel;
        if (channel is null)
        {
            if (IsExpectedShutdownState())
            {
                throw CreateSessionInactiveException(
                    $"Isolated plugin '{_pluginId}' IPC channel is closed (state={_stateMachine.Current}).");
            }

            throw CreateFaultException("IPC channel is not open.");
        }

        try
        {
            await channel.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            if (IsExpectedShutdownState())
            {
                throw CreateSessionInactiveException(
                    $"Isolated plugin '{_pluginId}' IPC channel closed during shutdown (state={_stateMachine.Current}): {ex.Message}");
            }

            FaultAndTerminate($"Worker IPC channel disconnected: {ex.Message}");
            throw CreateFaultException(_faultDiagnostic ?? ex.Message);
        }
    }

    private async Task TrySendCancelAsync(string targetRequestId)
    {
        var channel = _channel;
        if (channel is null || !channel.IsConnected)
            return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var cancelEnvelope = PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.CancelRequest,
                NextRequestId("cancel"),
                new CancelRequestPayload(targetRequestId));
            await channel.SendAsync(cancelEnvelope, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cancellation frame; non-cooperative fallback kills the process tree.
        }
    }

    private async Task ReadLoopAsync(PluginIpcChannel channel, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                PluginIpcEnvelope? envelope = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (envelope is null)
                {
                    await AwaitStderrBrieflyAsync().ConfigureAwait(false);
                    HandleUnexpectedDisconnect("Worker IPC channel closed unexpectedly.");
                    return;
                }

                if (envelope.Kind == PluginIpcMessageKind.LogNotification)
                {
                    DispatchLogNotification(envelope);
                    continue;
                }

                if (_pendingRequests.TryGetValue(envelope.RequestId, out var pending))
                    pending.TrySetResult(envelope);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal session shutdown.
        }
        catch (Exception ex)
        {
            await AwaitStderrBrieflyAsync().ConfigureAwait(false);
            HandleUnexpectedDisconnect($"Worker IPC read failed: {ex.GetBaseException().Message}");
        }
    }

    private void DispatchLogNotification(PluginIpcEnvelope envelope)
    {
        var sink = _logSink;
        if (sink is null)
            return;

        try
        {
            var payload = PluginIpcProtocol.DeserializePayload<LogNotificationPayload>(envelope);
            sink(payload.ToLogEntry());
        }
        catch
        {
            // Never let a malformed log notification crash the host read loop.
        }
    }

    private async Task MonitorProcessExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(_sessionCts.Token).ConfigureAwait(false);
            _exitCode = process.ExitCode;
            await AwaitStderrBrieflyAsync().ConfigureAwait(false);
            HandleUnexpectedDisconnect($"Worker process {_workerProcessId} exited unexpectedly with exit code {_exitCode}.");
        }
        catch (OperationCanceledException)
        {
            // Session disposed or stopping.
        }
        catch
        {
            // Process handle already closed.
        }
    }

    private static async Task MonitorEarlyExitAsync(Process process, CancellationTokenSource connectCts)
    {
        try
        {
            await process.WaitForExitAsync(connectCts.Token).ConfigureAwait(false);
            connectCts.Cancel();
        }
        catch
        {
            // Connected before exit or canceled.
        }
    }

    private void HandleUnexpectedDisconnect(string reason)
    {
        var current = _stateMachine.Current;
        if (current is IsolatedPluginSessionState.Stopping or IsolatedPluginSessionState.Stopped or IsolatedPluginSessionState.Disposed)
            return;

        FaultAndTerminate(BuildProcessExitDiagnostic(reason));
    }

    private async Task FailStartupAsync(string diagnostic)
    {
        WithdrawProxies();
        _faultDiagnostic ??= diagnostic;
        _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Faulted, out _);
        TerminateWorkerProcessTree();
        FailAllPendingRequests(diagnostic);
        await CleanupResourcesAsync().ConfigureAwait(false);
    }

    private void FaultAndTerminate(string diagnostic)
    {
        WithdrawProxies();

        string effectiveDiagnostic;
        lock (_faultSync)
        {
            _faultDiagnostic ??= diagnostic;
            _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Faulted, out _);
            if (!_faultHandled)
            {
                _faultHandled = true;
                TerminateWorkerProcessTree();
                effectiveDiagnostic = _faultDiagnostic;
                try
                {
                    _onFaulted?.Invoke(this, effectiveDiagnostic, _exitCode);
                }
                catch
                {
                    // Fault observer errors must never break host containment.
                }
            }
            else
            {
                effectiveDiagnostic = _faultDiagnostic;
            }
        }

        // Wake pending callers strictly after host-side proxy withdrawal and Failed state transition.
        FailAllPendingRequests(effectiveDiagnostic);
    }

    private void EmitHostWarning(string message)
    {
        var sink = _logSink;
        if (sink is null)
            return;

        try
        {
            sink(new PluginLogEntry(_pluginId, PluginLogLevel.Warning, message, null, null, DateTimeOffset.UtcNow));
        }
        catch
        {
            // Log sink failures must never interfere with session lifecycle.
        }
    }

    private void WithdrawProxies()
    {
        Interlocked.Exchange(ref _proxiesWithdrawn, 1);
    }

    private void FailAllPendingRequests(string diagnostic)
    {
        var fault = CreateFaultException(diagnostic);
        foreach (var pair in _pendingRequests)
            pair.Value.TrySetException(fault);
    }

    private void CompletePendingRequestsOnCleanup()
    {
        if (_pendingRequests.IsEmpty)
            return;

        Exception terminationError = _stateMachine.Current == IsolatedPluginSessionState.Faulted
            ? CreateFaultException(_faultDiagnostic ?? $"Isolated plugin '{_pluginId}' faulted.")
            : CreateSessionInactiveException(
                $"Isolated plugin '{_pluginId}' was stopped or disposed while a request was in flight (state={_stateMachine.Current}).");

        foreach (var pair in _pendingRequests)
            pair.Value.TrySetException(terminationError);
    }

    private bool IsExpectedShutdownState() =>
        _stateMachine.Current is IsolatedPluginSessionState.Stopping
            or IsolatedPluginSessionState.Stopped
            or IsolatedPluginSessionState.Disposed;

    private static InvalidOperationException CreateSessionInactiveException(string message) =>
        new(message);

    private IsolatedPluginFaultException CreateFaultException(string message) =>
        new(_pluginId, _workerProcessId, _exitCode, message, _stderr.GetText());

    private Process StartWorkerProcess(string pipeName, string authToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _launchSpec.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _launchSpec.WorkingDirectory ?? Environment.CurrentDirectory
        };

        foreach (string arg in _launchSpec.BaseArguments)
            psi.ArgumentList.Add(arg);

        psi.ArgumentList.Add(PluginIpcProtocol.WorkerSwitch);
        psi.ArgumentList.Add(PluginIpcProtocol.PipeNameArg);
        psi.ArgumentList.Add(pipeName);

        // Pass auth token and expected digest ONLY through process environment, never command line.
        psi.Environment[PluginIpcProtocol.AuthTokenEnvVar] = authToken;
        psi.Environment[PluginIpcProtocol.ExpectedDigestEnvVar] = _expectedPackageDigest;

        return Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch isolated plugin worker process '{_launchSpec.FileName}'.");
    }

    private void TerminateWorkerProcessTree()
    {
        try { Volatile.Read(ref _jobGuard)?.TryTerminateAll(exitCode: 1); }
        catch { }

        var process = Volatile.Read(ref _process);
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                process.WaitForExit(milliseconds: 2000);
                if (process.HasExited)
                    _exitCode ??= process.ExitCode;
            }
            catch
            {
                // Process already exited or handle closed.
            }
        }
    }

    private async Task DrainStreamAsync(Stream stream)
    {
        byte[] buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0)
            {
                // Discard worker stdout so child never blocks on pipe backpressure.
            }
        }
        catch
        {
            // Pipe closed on exit.
        }
    }

    private async Task CaptureStderrAsync(Stream stream)
    {
        byte[] buffer = new byte[4096];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                _stderr.AppendBytes(buffer.AsSpan(0, read));
        }
        catch
        {
            // Pipe closed on exit.
        }
    }

    private async Task AwaitStderrBrieflyAsync()
    {
        var task = _stderrTask;
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); }
            catch { }
        }
    }

    private string BuildProcessExitDiagnostic(string prefix)
    {
        var process = _process;
        if (process is not null)
        {
            try
            {
                if (process.HasExited)
                    _exitCode ??= process.ExitCode;
            }
            catch
            {
            }
        }

        var sb = new StringBuilder(prefix);
        if (_workerProcessId is { } pid)
            sb.Append($" (pid={pid}");
        if (_exitCode is { } code)
            sb.Append(_workerProcessId is not null ? $", exitCode={code})" : $" (exitCode={code})");
        else if (_workerProcessId is not null)
            sb.Append(')');

        string stderr = _stderr.GetText().Trim();
        if (stderr.Length > 0)
        {
            string snippet = stderr.Length <= 512 ? stderr : stderr[..512];
            sb.Append(" stderr: ").Append(snippet);
        }

        string text = sb.ToString();
        return text.Length <= 2048 ? text : text[..2048];
    }

    private async Task CleanupResourcesAsync()
    {
        await _cleanupGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            try { _sessionCts.Cancel(); }
            catch (ObjectDisposedException) { }

            var channel = Interlocked.Exchange(ref _channel, null);
            if (channel is not null)
                await channel.DisposeAsync().ConfigureAwait(false);

            var jobGuard = Interlocked.Exchange(ref _jobGuard, null);
            jobGuard?.Dispose();

            var readLoopTask = Interlocked.Exchange(ref _readLoopTask, null);
            if (readLoopTask is not null)
            {
                try { await readLoopTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch { }
            }

            CompletePendingRequestsOnCleanup();

            var exitMonitorTask = Interlocked.Exchange(ref _exitMonitorTask, null);
            if (exitMonitorTask is not null)
            {
                try { await exitMonitorTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch { }
            }

            await AwaitStderrBrieflyAsync().ConfigureAwait(false);

            var process = Interlocked.Exchange(ref _process, null);
            if (process is not null)
            {
                try { process.Dispose(); }
                catch { }
            }
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? createdTcs = null;
        Task disposeTask;
        lock (_disposeSync)
        {
            if (_disposeTask is null)
            {
                createdTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = createdTcs.Task;
            }

            disposeTask = _disposeTask;
        }

        if (createdTcs is not null)
            return new ValueTask(RunDisposeCoreAsync(createdTcs));

        return new ValueTask(disposeTask);
    }

    private async Task RunDisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
            throw;
        }
    }

    private async Task DisposeCoreAsync()
    {
        WithdrawProxies();
        var state = _stateMachine.Current;
        if (state is IsolatedPluginSessionState.Running or IsolatedPluginSessionState.Stopping)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await _stopGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_stateMachine.Current is not (IsolatedPluginSessionState.Stopped or IsolatedPluginSessionState.Disposed))
                    TerminateWorkerProcessTree();
                await CleanupResourcesAsync().ConfigureAwait(false);
            }
            finally
            {
                _stopGate.Release();
            }
        }

        _stateMachine.TryTransitionTo(IsolatedPluginSessionState.Disposed, out _);
        _sessionCts.Dispose();
    }

    private string NextRequestId(string prefix) =>
        $"{prefix}-{Interlocked.Increment(ref _requestCounter)}";

    private sealed class IsolatedCommandProxy(
        IsolatedPluginSession session,
        string registrationId,
        LocalizedText title,
        LocalizedText? description) : IPluginCommand
    {
        public LocalizedText Title => title;
        public LocalizedText? Description => description;

        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
            session.ExecuteCommandAsync(registrationId, context, cancellationToken);
    }
}
