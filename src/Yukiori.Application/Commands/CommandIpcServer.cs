// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Text.Json;

namespace Yukiori.Application.Commands;

/// <summary>
/// Configuration for <see cref="CommandIpcServer"/>.
/// </summary>
public sealed class CommandIpcServerOptions
{
    public int MaxFrameBytes { get; init; } = CommandTransportProtocol.DefaultMaxFrameBytes;
    public TimeSpan HandshakeTimeout { get; init; } = CommandTransportProtocol.DefaultHandshakeTimeout;
    public int MaxAuthFailures { get; init; } = CommandTransportProtocol.DefaultMaxAuthFailures;
    public int MaxConcurrentSessions { get; init; } = CommandTransportProtocol.DefaultMaxConcurrentSessions;
    public int MaxSubscriptionsPerSession { get; init; } = CommandTransportProtocol.DefaultMaxSubscriptionsPerSession;
    public int EventQueueCapacityPerSubscription { get; init; } = CommandTransportProtocol.DefaultEventQueueCapacity;
    public int MaxReplayCount { get; init; } = CommandTransportProtocol.DefaultMaxReplayCount;
    public TimeSpan ShutdownDrainTimeout { get; init; } = CommandTransportProtocol.DefaultShutdownDrainTimeout;
    public int TrackedCompletedCommandCapacity { get; init; } = CommandTransportProtocol.DefaultTrackedCompletedIds;
    public TimeProvider? TimeProvider { get; init; }

    public void Validate()
    {
        if (MaxFrameBytes < 256)
            throw new ArgumentOutOfRangeException(nameof(MaxFrameBytes), MaxFrameBytes, "MaxFrameBytes must be at least 256.");
        if (HandshakeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(HandshakeTimeout), HandshakeTimeout, "HandshakeTimeout must be positive.");
        if (MaxAuthFailures < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxAuthFailures), MaxAuthFailures, "MaxAuthFailures must be at least 1.");
        if (MaxConcurrentSessions < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentSessions), MaxConcurrentSessions, "MaxConcurrentSessions must be at least 1.");
        if (MaxSubscriptionsPerSession < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxSubscriptionsPerSession), MaxSubscriptionsPerSession, "MaxSubscriptionsPerSession must be at least 1.");
        if (EventQueueCapacityPerSubscription < 1)
            throw new ArgumentOutOfRangeException(nameof(EventQueueCapacityPerSubscription), EventQueueCapacityPerSubscription, "EventQueueCapacityPerSubscription must be at least 1.");
        if (MaxReplayCount < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxReplayCount), MaxReplayCount, "MaxReplayCount must be at least 1.");
        if (ShutdownDrainTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ShutdownDrainTimeout), ShutdownDrainTimeout, "ShutdownDrainTimeout cannot be negative.");
        if (TrackedCompletedCommandCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(TrackedCompletedCommandCapacity), TrackedCompletedCommandCapacity, "TrackedCompletedCommandCapacity must be at least 1.");
    }
}

/// <summary>
/// Multi-session asynchronous NDJSON IPC server routing authenticated Wire Protocol v1.0
/// requests to a single-owner <see cref="UnifiedCommandCoordinator"/>.
/// </summary>
/// <remarks>
/// Lifecycle order:
/// 1. <see cref="StartAsync"/> begins accepting channels from the configured <see cref="ICommandTransportListener"/>.
/// 2. Each accepted channel must complete a <c>hello</c> handshake within <see cref="CommandIpcServerOptions.HandshakeTimeout"/>.
/// 3. Authenticated sessions execute <c>command.submit</c>, <c>command.receipt</c>, <c>events.replay</c>,
///    <c>events.subscribe</c>, <c>events.unsubscribe</c>, and <c>ping</c>.
/// 4. On client EOF or disconnect, all event stream subscriptions are disposed and push tasks drained
///    strictly before closing the channel so zero late callbacks write to a disposed transport.
/// 5. <see cref="StopAsync"/> / <see cref="DisposeAsync"/> are idempotent: stop accepting new connections,
///    cancel subscriptions, wait up to <see cref="CommandIpcServerOptions.ShutdownDrainTimeout"/> for in-flight
///    commands, and deterministically close all sessions.
/// </remarks>
public sealed class CommandIpcServer : IAsyncDisposable
{
    private readonly UnifiedCommandCoordinator _coordinator;
    private readonly ICommandTransportListener _listener;
    private readonly ICommandSessionAuthenticator _authenticator;
    private readonly CommandIpcServerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SessionContext> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _documentGate = new();
    private int _activeSubmissions;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptLoopTask;
    private Task? _stopTask;
    private int _state; // 0 = created, 1 = running, 2 = stopping, 3 = stopped
    private int _activeSubscriptions;
    private long _totalAcceptedSessions;
    private long _totalResyncNotifications;

    public CommandIpcServer(
        UnifiedCommandCoordinator coordinator,
        ICommandTransportListener listener,
        ICommandSessionAuthenticator authenticator,
        CommandIpcServerOptions? options = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _listener = listener ?? throw new ArgumentNullException(nameof(listener));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _options = options ?? new CommandIpcServerOptions();
        _options.Validate();
        _timeProvider = _options.TimeProvider ?? TimeProvider.System;
        _coordinator.Ledger.ConfigureRetirementWindow(_options.TrackedCompletedCommandCapacity);
    }

    /// <summary>Optional identity source for an editor that can replace its document outside IPC.</summary>
    public Func<string>? HostDocumentId { get; init; }

    /// <summary>Call on host document changes. A scene.new notification can arrive before its
    /// command commits, so reconcile again when the last submission leaves instead of double-publishing.</summary>
    public void RefreshHostDocument()
    {
        if (HostDocumentId is null)
            return;
        lock (_documentGate)
        {
            if (_activeSubmissions != 0 || _coordinator.Ledger.InFlightCount != 0)
                return;
            string id = HostDocumentId();
            if (_coordinator.RevisionState.DocumentId == id)
                return;
            var revision = _coordinator.RevisionState.SwitchDocument(id);
            _coordinator.EventStream.Publish(Guid.NewGuid().ToString("N"), "scene.documentChanged",
                revision, RevisionMutationKind.SwitchDocument, null, _timeProvider.GetUtcNow());
        }
    }

    /// <summary>Report an edit at its workspace commit point, including command and rollback notifications.</summary>
    public void RecordHostEdit(string documentId, RevisionMutationKind mutation, bool fromCommand)
    {
        if (!IsRunning)
            return;
        string name = mutation switch
        {
            RevisionMutationKind.Apply => "scene.edited",
            RevisionMutationKind.Undo => "scene.undo",
            RevisionMutationKind.Redo => "scene.redo",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        _coordinator.ObserveHostMutation(documentId, name, mutation, fromCommand);
    }

    internal Task<CommandResultEnvelope> SubmitHostCommandAsync(CommandEnvelope envelope, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(!IsRunning, this);
        RefreshHostDocument();
        return SubmitAsync(envelope, ct);
    }

    private async Task<CommandResultEnvelope> SubmitAsync(CommandEnvelope envelope, CancellationToken ct)
    {
        if (HostDocumentId is null)
            return await _coordinator.SubmitAsync(envelope, ct).ConfigureAwait(false);

        lock (_documentGate)
            _activeSubmissions++;
        try
        {
            return await _coordinator.SubmitAsync(envelope, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_documentGate)
                _activeSubmissions--;
            RefreshHostDocument();
        }
    }

    private CommandWireHead CaptureHead()
    {
        // Read the sequence first: never pair an older document with a later switch event.
        long sequence = _coordinator.EventStream.LatestSequence;
        ProjectRevision current = _coordinator.RevisionState.Current;
        return new(current.DocumentId, current.Revision, sequence, _coordinator.Ledger.RecoveryWindow);
    }

    public string TransportKind => _listener.TransportKind;
    public string EndpointDescription => _listener.EndpointDescription;
    public bool IsRunning => Volatile.Read(ref _state) == 1;
    public int ActiveSessionCount => _sessions.Count;
    public int ActiveSubscriptionCount => Volatile.Read(ref _activeSubscriptions);
    public long TotalAcceptedSessions => Interlocked.Read(ref _totalAcceptedSessions);
    public long TotalResyncNotifications => Interlocked.Read(ref _totalResyncNotifications);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lifecycleLock)
        {
            if (_state == 1)
                return Task.CompletedTask;
            if (_state >= 2)
                throw new ObjectDisposedException(nameof(CommandIpcServer), "CommandIpcServer has already been stopped or disposed.");

            _state = 1;
            _acceptCts = new CancellationTokenSource();
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_acceptCts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;

        lock (_lifecycleLock)
        {
            if (_state == 3)
                return Task.CompletedTask;

            if (_state == 2)
            {
                // Single-flight shutdown: concurrent callers join the in-progress shutdown task
                // without re-entering teardown or prematurely force-cancelling active sessions.
                stopTask = _stopTask!;
            }
            else
            {
                CancellationTokenSource? acceptCts = _state == 1 ? _acceptCts : null;
                Task? acceptLoop = _state == 1 ? _acceptLoopTask : null;
                _state = 2;
                _stopTask = StopCoreAsync(acceptCts, acceptLoop);
                stopTask = _stopTask;
            }
        }

        return cancellationToken.CanBeCanceled
            ? stopTask.WaitAsync(cancellationToken)
            : stopTask;
    }

    private async Task StopCoreAsync(CancellationTokenSource? acceptCts, Task? acceptLoop)
    {
        try
        {
            if (acceptCts is not null)
                await acceptCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation race.
        }

        try
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore listener shutdown errors.
        }

        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop.ConfigureAwait(false);
            }
            catch
            {
                // Accept loop faults are already contained.
            }
        }

        // Notify all active sessions to begin graceful drain: cancel subscription pushers and stop
        // reading new requests while allowing any currently executing command to finish within the drain timeout.
        SessionContext[] activeSessions = _sessions.Values.ToArray();
        Task[] sessionTasks = new Task[activeSessions.Length];
        for (int i = 0; i < activeSessions.Length; i++)
        {
            activeSessions[i].BeginGracefulDrain();
            sessionTasks[i] = activeSessions[i].CompletionTask;
        }

        if (sessionTasks.Length > 0)
        {
            Task allDone = Task.WhenAll(sessionTasks);
            if (!allDone.IsCompleted)
            {
                if (_options.ShutdownDrainTimeout > TimeSpan.Zero)
                {
                    using var drainCts = new CancellationTokenSource();
                    Task delayTask = DelayAsync(_options.ShutdownDrainTimeout, _timeProvider, drainCts.Token);
                    Task completed = await Task.WhenAny(allDone, delayTask).ConfigureAwait(false);
                    if (completed == allDone)
                    {
                        await drainCts.CancelAsync().ConfigureAwait(false);
                        try
                        {
                            await delayTask.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected when drain finishes before timeout.
                        }
                    }
                    else
                    {
                        foreach (SessionContext session in activeSessions)
                            session.ForceCancel();
                    }
                }
                else
                {
                    foreach (SessionContext session in activeSessions)
                        session.ForceCancel();
                }

                try
                {
                    await allDone.ConfigureAwait(false);
                }
                catch
                {
                    // Session tasks are expected to catch and clean up internally.
                }
            }
        }

        acceptCts?.Dispose();
        lock (_lifecycleLock)
        {
            _acceptCts = null;
            _acceptLoopTask = null;
            _state = 3;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(CancellationToken acceptCt)
    {
        while (!acceptCt.IsCancellationRequested)
        {
            ICommandTransportChannel? channel;
            try
            {
                channel = await _listener.AcceptAsync(acceptCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (acceptCt.IsCancellationRequested || Volatile.Read(ref _state) >= 2)
                    break;
                continue;
            }

            if (channel is null)
                break;

            if (Volatile.Read(ref _state) >= 2 || _sessions.Count >= _options.MaxConcurrentSessions)
            {
                try
                {
                    await SendErrorResponseSafeAsync(
                        channel,
                        requestId: string.Empty,
                        new CommandWireError(
                            CommandWireErrorCodes.ServerShuttingDown,
                            Volatile.Read(ref _state) >= 2
                                ? "IPC server is shutting down."
                                : "IPC server reached maximum concurrent session capacity.",
                            Retryable: true),
                        CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    await channel.DisposeAsync().ConfigureAwait(false);
                }

                continue;
            }

            string sessionId = Guid.NewGuid().ToString("N");
            Interlocked.Increment(ref _totalAcceptedSessions);
            var session = new SessionContext(this, sessionId, channel);
            if (_sessions.TryAdd(sessionId, session))
            {
                session.Start();
            }
            else
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void OnSessionClosed(string sessionId) => _sessions.TryRemove(sessionId, out _);

    private void IncrementActiveSubscriptions() => Interlocked.Increment(ref _activeSubscriptions);

    private void DecrementActiveSubscriptions() => Interlocked.Decrement(ref _activeSubscriptions);

    private void RecordResyncNotification() => Interlocked.Increment(ref _totalResyncNotifications);

    private async ValueTask SendErrorResponseSafeAsync(
        ICommandTransportChannel channel,
        string requestId,
        CommandWireError error,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = new CommandWireResponseFrame(
                CommandWireFrameTypes.Response,
                requestId,
                Ok: false,
                Body: null,
                Error: error);
            byte[] bytes = CommandNdjsonFraming.SerializeFrame(response, _options.MaxFrameBytes);
            await channel.WriteFrameAsync(bytes, _options.MaxFrameBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Peer already disconnected or channel disposed.
        }
    }

    private static Task DelayAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        Task.Delay(delay, timeProvider, cancellationToken);

    private sealed class SessionContext
    {
        private readonly CommandIpcServer _server;
        private readonly string _sessionId;
        private readonly ICommandTransportChannel _channel;
        private readonly CancellationTokenSource _readLoopCts = new();
        private readonly CancellationTokenSource _forceCancelCts = new();
        private readonly ConcurrentDictionary<string, SubscriptionWorker> _subscriptions = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CommandSessionPrincipal? _principal;
        private int _authFailures;
        private int _draining;

        public SessionContext(CommandIpcServer server, string sessionId, ICommandTransportChannel channel)
        {
            _server = server;
            _sessionId = sessionId;
            _channel = channel;
        }

        public Task CompletionTask => _completion.Task;

        public void Start() => _ = Task.Run(RunAsync, CancellationToken.None);

        public void BeginGracefulDrain()
        {
            if (Interlocked.Exchange(ref _draining, 1) != 0)
                return;

            CancelAllSubscriptionsNonBlocking();
            try
            {
                _readLoopCts.Cancel();
            }
            catch
            {
                // Ignore race with disposal.
            }
        }

        public void ForceCancel()
        {
            BeginGracefulDrain();
            try
            {
                _forceCancelCts.Cancel();
            }
            catch
            {
                // Ignore race with disposal.
            }
        }

        private async Task RunAsync()
        {
            try
            {
                if (!await PerformHandshakeAsync().ConfigureAwait(false))
                    return;

                await ProcessAuthenticatedRequestsAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown or cancellation.
            }
            catch (ObjectDisposedException)
            {
                // Channel closed.
            }
            catch (IOException)
            {
                // Peer disconnected.
            }
            finally
            {
                // Strictly dispose all event subscriptions and drain push workers BEFORE closing the channel
                // so no late event callback can ever write to a disposed transport.
                await DisposeAllSubscriptionsAsync().ConfigureAwait(false);

                try
                {
                    await _channel.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore teardown errors.
                }

                _readLoopCts.Dispose();
                _forceCancelCts.Dispose();
                _server.OnSessionClosed(_sessionId);
                _completion.TrySetResult();
            }
        }

        private async Task<bool> PerformHandshakeAsync()
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(_readLoopCts.Token, _forceCancelCts.Token);
            using var timerCancelCts = CancellationTokenSource.CreateLinkedTokenSource(handshakeCts.Token);
            Task timeoutTask = DelayAsync(_server._options.HandshakeTimeout, _server._timeProvider, timerCancelCts.Token);

            try
            {
                while (!handshakeCts.IsCancellationRequested)
                {
                    Task<CommandNdjsonReadResult> readTask = _channel
                        .ReadFrameAsync(_server._options.MaxFrameBytes, handshakeCts.Token)
                        .AsTask();

                    Task winner = await Task.WhenAny(readTask, timeoutTask).ConfigureAwait(false);
                    if (winner == timeoutTask)
                    {
                        bool timedOut = timeoutTask.IsCompletedSuccessfully
                            && !handshakeCts.IsCancellationRequested
                            && !_readLoopCts.IsCancellationRequested
                            && !_forceCancelCts.IsCancellationRequested;

                        await handshakeCts.CancelAsync().ConfigureAwait(false);

                        if (timedOut)
                        {
                            try
                            {
                                await SendErrorAsync(
                                    string.Empty,
                                    new CommandWireError(
                                        CommandWireErrorCodes.HandshakeTimeout,
                                        "IPC session handshake timed out before completing authentication.",
                                        Retryable: true),
                                    _forceCancelCts.Token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                            {
                                // Peer disconnected or forced shutdown interrupted timeout response write.
                            }
                        }

                        await ConvergeAbandonedReadTaskAsync(readTask).ConfigureAwait(false);
                        return false;
                    }

                    CommandNdjsonReadResult readResult = await readTask.ConfigureAwait(false);
                    if (!await HandleReadResultErrorsAsync(readResult, _forceCancelCts.Token).ConfigureAwait(false))
                        return false;

                    if (!TryParseRequestFrame(readResult.Utf8Payload!, out CommandWireRequestFrame? request, out string requestId, out CommandWireError? parseError))
                    {
                        await SendErrorAsync(requestId, parseError!, _forceCancelCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (!string.Equals(request!.Op, CommandWireOps.Hello, StringComparison.Ordinal))
                    {
                        _authFailures++;
                        await SendErrorAsync(
                            request.Id,
                            new CommandWireError(
                                CommandWireErrorCodes.Unauthorized,
                                "Authentication handshake ('hello') is required before sending other operations.",
                                Retryable: false,
                                Details: CommandWireErrorCodes.HandshakeRequired),
                            _forceCancelCts.Token).ConfigureAwait(false);

                        if (_authFailures >= _server._options.MaxAuthFailures)
                            return false;

                        continue;
                    }

                    if (!CommandProtocolVersion.TryParse(request.ProtocolVersion, out CommandProtocolVersion clientVersion) ||
                        !clientVersion.IsSupported)
                    {
                        await SendErrorAsync(
                            request.Id,
                            new CommandWireError(
                                CommandWireErrorCodes.UnsupportedProtocolVersion,
                                $"Unsupported wire protocol version '{request.ProtocolVersion}'. Supported version is '{CommandTransportProtocol.ProtocolVersion}'."),
                            _forceCancelCts.Token).ConfigureAwait(false);
                        return false;
                    }

                    CommandWireHelloRequest? hello = DeserializeBody<CommandWireHelloRequest>(request.Body, out string? bodyError);
                    if (hello is null)
                    {
                        _authFailures++;
                        await SendErrorAsync(
                            request.Id,
                            new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, bodyError ?? "Invalid hello request body."),
                            _forceCancelCts.Token).ConfigureAwait(false);
                        if (_authFailures >= _server._options.MaxAuthFailures)
                            return false;
                        continue;
                    }

                    if (!_server._authenticator.TryAuthenticate(hello.Token, out CommandSessionPrincipal? principal) || principal is null)
                    {
                        _authFailures++;
                        await SendErrorAsync(
                            request.Id,
                            new CommandWireError(
                                CommandWireErrorCodes.Unauthorized,
                                "Session authentication failed."),
                            _forceCancelCts.Token).ConfigureAwait(false);

                        if (_authFailures >= _server._options.MaxAuthFailures)
                            return false;

                        continue;
                    }

                    _principal = principal;
                    await timerCancelCts.CancelAsync().ConfigureAwait(false);

                    _server.RefreshHostDocument();
                    CommandWireHead current = _server.CaptureHead();
                    var helloResponse = new CommandWireHelloResponse(
                        _sessionId,
                        CommandTransportProtocol.ProtocolVersion,
                        principal.CallerId,
                        principal.GrantedScopes.Scopes,
                        current.DocumentId,
                        current.Revision,
                        current.LatestEventSequence)
                    {
                        RecoveryWindow = current.RecoveryWindow
                    };

                    return await SendSuccessAsync(request.Id, helloResponse, _forceCancelCts.Token).ConfigureAwait(false);
                }

                return false;
            }
            finally
            {
                await timerCancelCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await timeoutTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when handshake completes or shuts down before timer fires.
                }
            }
        }

        private async Task ConvergeAbandonedReadTaskAsync(Task<CommandNdjsonReadResult> readTask)
        {
            if (!readTask.IsCompleted)
            {
                try
                {
                    await _channel.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore teardown race when unblocking an abandoned read.
                }
            }

            try
            {
                await readTask.WaitAsync(_forceCancelCts.Token).ConfigureAwait(false);
            }
            catch
            {
                if (!readTask.IsCompleted)
                {
                    _ = readTask.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        private async Task ProcessAuthenticatedRequestsAsync()
        {
            while (!_readLoopCts.IsCancellationRequested && !_forceCancelCts.IsCancellationRequested)
            {
                CommandNdjsonReadResult readResult;
                try
                {
                    readResult = await _channel
                        .ReadFrameAsync(_server._options.MaxFrameBytes, _readLoopCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _draining) != 0)
                {
                    return;
                }

                if (!await HandleReadResultErrorsAsync(readResult, _forceCancelCts.Token).ConfigureAwait(false))
                    return;

                if (!TryParseRequestFrame(readResult.Utf8Payload!, out CommandWireRequestFrame? request, out string requestId, out CommandWireError? parseError))
                {
                    await SendErrorAsync(requestId, parseError!, _forceCancelCts.Token).ConfigureAwait(false);
                    continue;
                }

                if (!CommandProtocolVersion.TryParse(request!.ProtocolVersion, out CommandProtocolVersion version) ||
                    !version.IsSupported)
                {
                    await SendErrorAsync(
                        request.Id,
                        new CommandWireError(
                            CommandWireErrorCodes.UnsupportedProtocolVersion,
                            $"Unsupported wire protocol version '{request.ProtocolVersion}'. Supported version is '{CommandTransportProtocol.ProtocolVersion}'."),
                        _forceCancelCts.Token).ConfigureAwait(false);
                    continue;
                }

                _server.RefreshHostDocument();
                switch (request.Op)
                {
                    case CommandWireOps.Hello:
                        await SendErrorAsync(
                            request.Id,
                            new CommandWireError(
                                CommandWireErrorCodes.ProtocolError,
                                "Session handshake ('hello') has already completed and cannot be repeated."),
                            _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    case CommandWireOps.CommandSubmit:
                        await HandleCommandSubmitAsync(request, version, _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    case CommandWireOps.CommandReceipt:
                        await HandleCommandReceiptAsync(request, _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    case CommandWireOps.EventsReplay:
                        await HandleEventsReplayAsync(request, _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    case CommandWireOps.EventsSubscribe:
                        await HandleEventsSubscribeAsync(request, _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    case CommandWireOps.EventsUnsubscribe:
                        await HandleEventsUnsubscribeAsync(request, _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    case CommandWireOps.Ping:
                        await HandlePingAsync(request, _forceCancelCts.Token).ConfigureAwait(false);
                        break;

                    default:
                        await SendErrorAsync(
                            request.Id,
                            new CommandWireError(
                                CommandWireErrorCodes.UnknownOperation,
                                $"Unknown IPC operation '{request.Op}'."),
                            _forceCancelCts.Token).ConfigureAwait(false);
                        break;
                }
            }
        }

        private async Task HandleCommandSubmitAsync(
            CommandWireRequestFrame request,
            CommandProtocolVersion version,
            CancellationToken commandCt)
        {
            CommandWireSubmitRequest? submit = DeserializeBody<CommandWireSubmitRequest>(request.Body, out string? bodyError);
            if (submit is null)
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, bodyError ?? "Invalid command.submit body."),
                    commandCt).ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(submit.CommandId))
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Field 'commandId' is required."),
                    commandCt).ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(submit.CommandName))
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Field 'commandName' is required."),
                    commandCt).ConfigureAwait(false);
                return;
            }

            if (submit.DocumentId is not null && string.IsNullOrWhiteSpace(submit.DocumentId))
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Field 'documentId' cannot be whitespace when provided."),
                    commandCt).ConfigureAwait(false);
                return;
            }

            CommandSessionPrincipal principal = _principal!;
            if (!principal.TryResolveEffectiveScopes(submit.RequestedScopes, out CommandScopeSet effectiveScopes, out CommandError? scopeError))
            {
                await SendErrorAsync(
                    request.Id,
                    CommandWireErrorCodes.FromCommandError(scopeError!),
                    commandCt).ConfigureAwait(false);
                return;
            }

            string payloadJson = submit.Payload.HasValue && submit.Payload.Value.ValueKind != JsonValueKind.Undefined
                ? submit.Payload.Value.GetRawText()
                : "{}";

            var envelope = new CommandEnvelope(
                version,
                submit.CommandId,
                submit.CommandName,
                principal.CallerId,
                effectiveScopes,
                submit.DocumentId,
                submit.ExpectedRevision,
                payloadJson,
                _server._timeProvider.GetUtcNow())
            {
                RetryDocumentId = submit.RetryDocumentId
            };

            // Even a very long request id must leave room for a correlated post-commit error.
            if (!CommandNdjsonFraming.TrySerializeFrame(
                OversizedResponse(request.Id, receipt: true), _server._options.MaxFrameBytes, out _))
            {
                await SendErrorAsync(request.Id, new CommandWireError(
                    CommandWireErrorCodes.InvalidEnvelope, "Shorten request id."), commandCt).ConfigureAwait(false);
                return;
            }

            CommandResultEnvelope result;
            var ledger = _server._coordinator.Ledger;
            if (submit.RetryWindow is not null)
                ledger.BeginRetry(submit.CommandId, submit.RetryWindow);
            try
            {
                result = await _server.SubmitAsync(envelope, commandCt).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.ServerShuttingDown, "Command coordinator is shutting down.", Retryable: true),
                    commandCt).ConfigureAwait(false);
                return;
            }
            finally
            {
                if (submit.RetryWindow is not null)
                    ledger.EndRetry(submit.CommandId);
            }

            CommandWireReceiptDto dto = CommandWireReceiptDto.FromEnvelope(result) with
            {
                CurrentHead = _server.CaptureHead()
            };
            await SendSuccessAsync(request.Id, dto, commandCt).ConfigureAwait(false);
        }

        private async Task HandleCommandReceiptAsync(CommandWireRequestFrame request, CancellationToken ct)
        {
            CommandWireReceiptRequest? req = DeserializeBody<CommandWireReceiptRequest>(request.Body, out string? bodyError);
            if (req is null || string.IsNullOrWhiteSpace(req.CommandId))
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, bodyError ?? "Field 'commandId' is required."),
                    ct).ConfigureAwait(false);
                return;
            }

            CommandSessionPrincipal principal = _principal!;
            if (_server._coordinator.TryGetCompletedReceipt(
                req.CommandId,
                principal.CallerId,
                principal.GrantedScopes,
                out CommandResultEnvelope? receipt,
                out CommandError? error))
            {
                await SendSuccessAsync(
                    request.Id,
                    new CommandWireReceiptResponse(
                        req.CommandId,
                        Found: true,
                        Pruned: false,
                        Status: CommandWireReceiptStatuses.Completed,
                        Receipt: CommandWireReceiptDto.FromEnvelope(receipt!)),
                    ct).ConfigureAwait(false);
                return;
            }

            if (error is not null)
            {
                await SendErrorAsync(request.Id, CommandWireErrorCodes.FromCommandError(error), ct).ConfigureAwait(false);
                return;
            }

            if (_server._coordinator.Ledger.TryGetState(req.CommandId, out CommandLedgerEntryState state) &&
                state == CommandLedgerEntryState.InFlight)
            {
                await SendSuccessAsync(
                    request.Id,
                    new CommandWireReceiptResponse(
                        req.CommandId,
                        Found: false,
                        Pruned: false,
                        Status: CommandWireReceiptStatuses.InFlight,
                        Receipt: null),
                    ct).ConfigureAwait(false);
                return;
            }

            bool wasPruned = _server._coordinator.Ledger.WasPruned(principal.CallerId, req.CommandId);
            await SendSuccessAsync(
                request.Id,
                new CommandWireReceiptResponse(
                    req.CommandId,
                    Found: false,
                    Pruned: wasPruned,
                    Status: wasPruned ? CommandWireReceiptStatuses.Pruned : CommandWireReceiptStatuses.NotFound,
                    Receipt: null),
                ct).ConfigureAwait(false);
        }

        private async Task HandleEventsReplayAsync(CommandWireRequestFrame request, CancellationToken ct)
        {
            CommandWireReplayRequest req = request.Body.HasValue && request.Body.Value.ValueKind != JsonValueKind.Null && request.Body.Value.ValueKind != JsonValueKind.Undefined
                ? DeserializeBody<CommandWireReplayRequest>(request.Body, out string? bodyError) ?? new CommandWireReplayRequest()
                : new CommandWireReplayRequest();

            if (request.Body.HasValue && request.Body.Value.ValueKind != JsonValueKind.Null && request.Body.Value.ValueKind != JsonValueKind.Undefined)
            {
                if (DeserializeBody<CommandWireReplayRequest>(request.Body, out string? parseErr) is null)
                {
                    await SendErrorAsync(
                        request.Id,
                        new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, parseErr ?? "Invalid events.replay body."),
                        ct).ConfigureAwait(false);
                    return;
                }
            }

            if (req.LastSeenSequence < 0)
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Field 'lastSeenSequence' cannot be negative."),
                    ct).ConfigureAwait(false);
                return;
            }

            int maxCount = req.MaxCount.HasValue
                ? Math.Clamp(req.MaxCount.Value, 1, _server._options.MaxReplayCount)
                : _server._options.MaxReplayCount;

            CommandEventReplayResult replay = _server._coordinator.EventStream.ReadSince(req.LastSeenSequence);
            var response = new CommandWireReplayResponse(
                replay.RequiresSnapshotResync, replay.LatestSequence, replay.OldestRetainedSequence, [],
                Error: replay.Error is null ? null : CommandWireErrorCodes.FromCommandError(replay.Error));

            if (replay.Events.Count > 0)
            {
                var page = FitEvents(request.Id, response, replay.Events, maxCount);
                response = page.Count == 0
                    ? response with
                    {
                        SnapshotResyncRequired = true,
                        Error = new CommandWireError(CommandWireErrorCodes.SnapshotResyncRequired,
                            "Event exceeds frame limit. Read a snapshot.")
                    }
                    : response with { Events = page, HasMore = page.Count < replay.Events.Count };
            }

            await SendSuccessAsync(request.Id, response, ct).ConfigureAwait(false);
        }

        // Budget the actual UTF-8 envelope (including the request id) and comma-separated
        // elements. Stop at the first gap instead of materializing the whole replay ring.
        private List<CommandWireEventDto> FitEvents<T>(
            string requestId, T emptyResponse, IReadOnlyList<CommandEvent> events, int maxCount)
        {
            int remaining = _server._options.MaxFrameBytes - JsonSerializer.SerializeToUtf8Bytes(
                SuccessFrame(requestId, emptyResponse), CommandTransportProtocol.SerializerOptions).Length;
            // The empty replay envelope reserves the longer "hasMore":false spelling.
            var page = new List<CommandWireEventDto>();
            int count = Math.Min(events.Count, maxCount);
            for (int i = 0; i < count; i++)
            {
                var dto = CommandWireEventDto.FromEvent(events[i]);
                int size = JsonSerializer.SerializeToUtf8Bytes(dto, CommandTransportProtocol.SerializerOptions).Length;
                remaining -= size + (i == 0 ? 0 : 1);
                if (remaining < 0)
                    break;
                page.Add(dto);
            }
            return page;
        }

        private async Task HandleEventsSubscribeAsync(CommandWireRequestFrame request, CancellationToken ct)
        {
            CommandWireSubscribeRequest req;
            if (!request.Body.HasValue || request.Body.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                req = new CommandWireSubscribeRequest();
            }
            else
            {
                CommandWireSubscribeRequest? parsed = DeserializeBody<CommandWireSubscribeRequest>(request.Body, out string? bodyError);
                if (parsed is null)
                {
                    await SendErrorAsync(
                        request.Id,
                        new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, bodyError ?? "Invalid events.subscribe body."),
                        ct).ConfigureAwait(false);
                    return;
                }

                req = parsed;
            }

            if (req.LastSeenSequence.HasValue && req.LastSeenSequence.Value < 0)
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Field 'lastSeenSequence' cannot be negative."),
                    ct).ConfigureAwait(false);
                return;
            }

            if (_subscriptions.Count >= _server._options.MaxSubscriptionsPerSession)
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(
                        CommandWireErrorCodes.SubscriptionLimitExceeded,
                        $"Session reached maximum subscription limit ({_server._options.MaxSubscriptionsPerSession})."),
                    ct).ConfigureAwait(false);
                return;
            }

            string subscriptionId = Guid.NewGuid().ToString("N");
            var worker = new SubscriptionWorker(
                _server,
                this,
                subscriptionId,
                _server._options.EventQueueCapacityPerSubscription);

            // Subscribe BEFORE reading replay buffer so events emitted during replay are buffered
            // and deduplicated monotonically by sequence number without any gap.
            var stream = _server._coordinator.EventStream;
            worker.AttachStreamHandle(stream.Subscribe(worker.EnqueueFromStream));

            var replay = req.LastSeenSequence is long since ? stream.ReadSince(since) : null;
            long baseline = replay?.LatestSequence ?? stream.LatestSequence;
            var response = new CommandWireSubscribeResponse(
                subscriptionId, replay?.RequiresSnapshotResync ?? false, baseline,
                replay?.OldestRetainedSequence ?? stream.OldestRetainedSequence, []);
            if (replay is { Events.Count: > 0 })
            {
                // Subscribe has no continuation cursor. A partial replay would silently
                // lose events between the page and the live delivery baseline.
                var page = FitEvents(request.Id, response, replay.Events, replay.Events.Count);
                response = page.Count == replay.Events.Count
                    ? response with { ReplayedEvents = page }
                    : response with { SnapshotResyncRequired = true };
            }

            if (!_subscriptions.TryAdd(subscriptionId, worker))
            {
                await worker.DisposeAsync().ConfigureAwait(false);
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.ExecutionFailed, "Failed to register subscription."),
                    ct).ConfigureAwait(false);
                return;
            }

            _server.IncrementActiveSubscriptions();

            // Never push or retain a subscription the peer could not learn about.
            if (await SendSuccessAsync(request.Id, response, ct).ConfigureAwait(false))
                worker.StartPushing(baseline);
            else
                await RemoveSubscriptionAsync(subscriptionId).ConfigureAwait(false);
        }

        private async Task HandleEventsUnsubscribeAsync(CommandWireRequestFrame request, CancellationToken ct)
        {
            CommandWireUnsubscribeRequest? req = DeserializeBody<CommandWireUnsubscribeRequest>(request.Body, out string? bodyError);
            if (req is null || string.IsNullOrWhiteSpace(req.SubscriptionId))
            {
                await SendErrorAsync(
                    request.Id,
                    new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, bodyError ?? "Field 'subscriptionId' is required."),
                    ct).ConfigureAwait(false);
                return;
            }

            bool removed = await RemoveSubscriptionAsync(req.SubscriptionId).ConfigureAwait(false);
            await SendSuccessAsync(request.Id, new CommandWireUnsubscribeResponse(req.SubscriptionId, removed), ct).ConfigureAwait(false);
        }

        private Task HandlePingAsync(CommandWireRequestFrame request, CancellationToken ct)
        {
            CommandWireHead current = _server.CaptureHead();
            var response = new CommandWirePingResponse(
                _server._timeProvider.GetUtcNow(),
                current.DocumentId,
                current.Revision,
                current.LatestEventSequence);

            return SendSuccessAsync(request.Id, response, ct);
        }

        private async Task<bool> HandleReadResultErrorsAsync(CommandNdjsonReadResult readResult, CancellationToken ct)
        {
            switch (readResult.Status)
            {
                case CommandNdjsonReadStatus.Frame:
                    return true;

                case CommandNdjsonReadStatus.EndOfStream:
                    return false;

                case CommandNdjsonReadStatus.FrameTooLarge:
                    await SendErrorAsync(
                        string.Empty,
                        new CommandWireError(
                            CommandWireErrorCodes.PayloadSizeLimitExceeded,
                            readResult.ErrorMessage ?? "Incoming frame exceeded maximum allowed size.",
                            Retryable: false,
                            Details: CommandWireErrorCodes.FrameTooLarge),
                        ct).ConfigureAwait(false);
                    return false;

                case CommandNdjsonReadStatus.TruncatedFrame:
                    await SendErrorAsync(
                        string.Empty,
                        new CommandWireError(
                            CommandWireErrorCodes.ProtocolError,
                            readResult.ErrorMessage ?? "Truncated NDJSON frame."),
                        ct).ConfigureAwait(false);
                    return false;

                case CommandNdjsonReadStatus.InvalidFrame:
                    await SendErrorAsync(
                        string.Empty,
                        new CommandWireError(
                            CommandWireErrorCodes.ProtocolError,
                            readResult.ErrorMessage ?? "Invalid NDJSON frame."),
                        ct).ConfigureAwait(false);
                    return false;

                default:
                    return false;
            }
        }

        private bool TryParseRequestFrame(
            byte[] utf8Payload,
            out CommandWireRequestFrame? request,
            out string requestId,
            out CommandWireError? error)
        {
            request = null;
            requestId = string.Empty;
            error = null;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(utf8Payload, new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = CanonicalJsonOptions.DefaultMaxDepth + 4
                });

                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = new CommandWireError(CommandWireErrorCodes.ProtocolError, "Wire frame must be a JSON object.");
                    return false;
                }

                if (root.TryGetProperty("id", out JsonElement idElem) && idElem.ValueKind == JsonValueKind.String)
                    requestId = idElem.GetString() ?? string.Empty;

                if (!root.TryGetProperty("type", out JsonElement typeElem) ||
                    typeElem.ValueKind != JsonValueKind.String ||
                    !string.Equals(typeElem.GetString(), CommandWireFrameTypes.Request, StringComparison.Ordinal))
                {
                    error = new CommandWireError(CommandWireErrorCodes.ProtocolError, "Wire frame 'type' must be 'request'.");
                    return false;
                }

                if (string.IsNullOrWhiteSpace(requestId))
                {
                    error = new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Wire request frame requires a non-empty string 'id'.");
                    return false;
                }

                if (!root.TryGetProperty("op", out JsonElement opElem) ||
                    opElem.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(opElem.GetString()))
                {
                    error = new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Wire request frame requires a non-empty string 'op'.");
                    return false;
                }

                string protocolVersion = CommandTransportProtocol.ProtocolVersion;
                if (root.TryGetProperty("protocolVersion", out JsonElement pvElem))
                {
                    if (pvElem.ValueKind != JsonValueKind.String)
                    {
                        error = new CommandWireError(CommandWireErrorCodes.InvalidEnvelope, "Wire request frame 'protocolVersion' must be a string.");
                        return false;
                    }

                    protocolVersion = pvElem.GetString() ?? string.Empty;
                }

                JsonElement? body = root.TryGetProperty("body", out JsonElement bodyElem)
                    ? bodyElem.Clone()
                    : null;

                request = new CommandWireRequestFrame(
                    CommandWireFrameTypes.Request,
                    requestId,
                    opElem.GetString()!,
                    protocolVersion,
                    body);
                return true;
            }
            catch (JsonException ex)
            {
                error = new CommandWireError(CommandWireErrorCodes.ProtocolError, "Malformed JSON request frame.", Details: ex.Message);
                return false;
            }
        }

        private static T? DeserializeBody<T>(JsonElement? body, out string? error) where T : class
        {
            error = null;
            if (!body.HasValue || body.Value.ValueKind != JsonValueKind.Object)
            {
                error = "Request 'body' must be a JSON object.";
                return null;
            }

            try
            {
                T? parsed = body.Value.Deserialize<T>(CommandTransportProtocol.SerializerOptions);
                if (parsed is null)
                {
                    error = "Request 'body' could not be deserialized.";
                    return null;
                }

                return parsed;
            }
            catch (JsonException ex)
            {
                error = $"Invalid request 'body': {ex.Message}";
                return null;
            }
        }

        private static CommandWireResponseFrame SuccessFrame<T>(string requestId, T body) =>
            new(CommandWireFrameTypes.Response, requestId, Ok: true,
                Body: JsonSerializer.SerializeToElement(body, CommandTransportProtocol.SerializerOptions));

        private static CommandWireResponseFrame OversizedResponse(string requestId, bool receipt) =>
            new(CommandWireFrameTypes.Response, requestId, Ok: false,
                Error: new CommandWireError(CommandWireErrorCodes.FrameTooLarge, receipt
                    ? "Receipt too large. Command may have executed. Check state. Do not retry."
                    : "Response exceeds frame limit."));

        private async Task<bool> SendSuccessAsync<T>(string requestId, T body, CancellationToken ct)
        {
            if (await TryWriteWireFrameAsync(SuccessFrame(requestId, body), ct).ConfigureAwait(false))
                return true;

            bool receipt = body is CommandWireReceiptDto or CommandWireReceiptResponse;
            await SendSizeErrorAsync(requestId, receipt, ct).ConfigureAwait(false);
            return false;
        }

        private async Task SendErrorAsync(string requestId, CommandWireError error, CancellationToken ct)
        {
            var frame = new CommandWireResponseFrame(CommandWireFrameTypes.Response, requestId, Ok: false, Error: error);
            if (!await TryWriteWireFrameAsync(frame, ct).ConfigureAwait(false))
                await SendSizeErrorAsync(requestId, receipt: false, ct).ConfigureAwait(false);
        }

        private async Task SendSizeErrorAsync(string requestId, bool receipt, CancellationToken ct)
        {
            if (!await TryWriteWireFrameAsync(OversizedResponse(requestId, receipt), ct).ConfigureAwait(false))
                throw new IOException("Request id leaves no room for a correlated response.");
        }

        internal async ValueTask<bool> TryWriteWireFrameAsync<T>(T frame, CancellationToken ct)
        {
            int limit = _server._options.MaxFrameBytes;
            if (!CommandNdjsonFraming.TrySerializeFrame(frame, limit, out byte[] bytes))
                return false;
            await _channel.WriteFrameAsync(bytes, limit, ct).ConfigureAwait(false);
            return true;
        }

        private void CancelAllSubscriptionsNonBlocking()
        {
            foreach (SubscriptionWorker worker in _subscriptions.Values)
                worker.RequestStopNonBlocking();
        }

        private async Task<bool> RemoveSubscriptionAsync(string id)
        {
            if (!_subscriptions.TryRemove(id, out var worker))
                return false;

            await worker.DisposeAsync().ConfigureAwait(false);
            _server.DecrementActiveSubscriptions();
            return true;
        }

        private async Task DisposeAllSubscriptionsAsync()
        {
            foreach (string id in _subscriptions.Keys.ToArray())
                await RemoveSubscriptionAsync(id).ConfigureAwait(false);
        }
    }

    private sealed class SubscriptionWorker : IAsyncDisposable
    {
        private readonly CommandIpcServer _server;
        private readonly SessionContext _session;
        private readonly string _subscriptionId;
        private readonly int _capacity;
        private readonly Lock _queueLock = new();
        private readonly Queue<CommandEvent> _queue = new();
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly CancellationTokenSource _stopCts = new();
        private IDisposable? _streamHandle;
        private Task? _pumpTask;
        private bool _signalPending;
        private bool _resyncRequired;
        private bool _completed;
        private int _disposed;

        public SubscriptionWorker(
            CommandIpcServer server,
            SessionContext session,
            string subscriptionId,
            int capacity)
        {
            _server = server;
            _session = session;
            _subscriptionId = subscriptionId;
            _capacity = capacity;
        }

        public void AttachStreamHandle(IDisposable streamHandle) => _streamHandle = streamHandle;

        public void StartPushing(long dedupFloorSequence)
        {
            _pumpTask = Task.Run(() => PumpLoopAsync(dedupFloorSequence), CancellationToken.None);
        }

        /// <summary>
        /// Non-blocking callback invoked by <see cref="CommandEventStream"/> outside its state lock.
        /// Never blocks on slow network/pipe consumers; on overflow marks resyncRequired and drops backlog.
        /// </summary>
        public void EnqueueFromStream(CommandEvent evt)
        {
            bool shouldRelease = false;
            lock (_queueLock)
            {
                if (_completed)
                    return;

                if (_queue.Count >= _capacity)
                {
                    _queue.Clear();
                    _resyncRequired = true;
                }
                else if (!_resyncRequired)
                {
                    _queue.Enqueue(evt);
                }

                if (!_signalPending)
                {
                    _signalPending = true;
                    shouldRelease = true;
                }
            }

            if (shouldRelease)
            {
                try
                {
                    _signal.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Worker already disposed.
                }
            }
        }

        public void RequestStopNonBlocking()
        {
            lock (_queueLock)
            {
                _completed = true;
                _queue.Clear();
            }

            try
            {
                _stopCts.Cancel();
            }
            catch
            {
                // Ignore race with disposal.
            }
        }

        private async Task SendResyncAsync(long sequence, string reason)
        {
            var frame = new CommandWireEventFrame(
                CommandWireFrameTypes.Event, _subscriptionId, CommandWireEventKinds.ResyncRequired,
                ResyncReason: reason, LatestSequence: sequence,
                OldestRetainedSequence: _server._coordinator.EventStream.OldestRetainedSequence);
            // Never continue silently past a gap if even its compact marker cannot be delivered.
            if (!await _session.TryWriteWireFrameAsync(frame, _stopCts.Token).ConfigureAwait(false))
            {
                _session.BeginGracefulDrain();
                return;
            }

            _server.RecordResyncNotification();
        }

        private async Task PumpLoopAsync(long lastDeliveredSequence)
        {
            try
            {
                while (!_stopCts.IsCancellationRequested)
                {
                    await _signal.WaitAsync(_stopCts.Token).ConfigureAwait(false);

                    while (!_stopCts.IsCancellationRequested)
                    {
                        bool sendResync = false;
                        CommandEvent? nextEvent = null;

                        lock (_queueLock)
                        {
                            if (_completed)
                                return;

                            if (_resyncRequired)
                            {
                                _resyncRequired = false;
                                sendResync = true;
                            }
                            else if (_queue.Count > 0)
                            {
                                nextEvent = _queue.Dequeue();
                            }
                            else
                            {
                                _signalPending = false;
                                break;
                            }
                        }

                        if (sendResync)
                        {
                            long latest = _server._coordinator.EventStream.LatestSequence;
                            await SendResyncAsync(latest, "Subscriber queue overflow.").ConfigureAwait(false);
                            lastDeliveredSequence = Math.Max(lastDeliveredSequence, latest);
                            continue;
                        }

                        if (nextEvent is not null && nextEvent.Sequence > lastDeliveredSequence)
                        {
                            var eventFrame = new CommandWireEventFrame(
                                CommandWireFrameTypes.Event,
                                _subscriptionId,
                                CommandWireEventKinds.Event,
                                Event: CommandWireEventDto.FromEvent(nextEvent));
                            if (!await _session.TryWriteWireFrameAsync(eventFrame, _stopCts.Token).ConfigureAwait(false))
                            {
                                // Only this sequence is missing. Do not skip later queued events.
                                await SendResyncAsync(nextEvent.Sequence, "Event exceeds frame limit.").ConfigureAwait(false);
                            }
                            lastDeliveredSequence = nextEvent.Sequence;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Clean unsubscribe or disconnect.
            }
            catch (ObjectDisposedException)
            {
                // Transport closed.
            }
            catch (IOException)
            {
                // Peer disconnected.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // Unsubscribe from CommandEventStream first so zero new callbacks enter EnqueueFromStream.
            _streamHandle?.Dispose();
            RequestStopNonBlocking();

            if (_pumpTask is not null)
            {
                try
                {
                    await _pumpTask.ConfigureAwait(false);
                }
                catch
                {
                    // Pump loop errors are already handled.
                }
            }

            _stopCts.Dispose();
            _signal.Dispose();
        }
    }
}
