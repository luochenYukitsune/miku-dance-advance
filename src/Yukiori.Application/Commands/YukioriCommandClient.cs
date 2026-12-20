// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Yukiori.Application.Commands;

/// <summary>
/// Configuration for <see cref="YukioriCommandClient"/>.
/// </summary>
public sealed class YukioriCommandClientOptions
{
    public string ClientName { get; init; } = "yukiori-csharp-sdk";
    public string ClientVersion { get; init; } = "1.0.0";
    public int MaxFrameBytes { get; init; } = CommandTransportProtocol.DefaultMaxFrameBytes;
    public TimeSpan RequestTimeout { get; init; } = CommandTransportProtocol.DefaultRequestTimeout;
    public int MaxIdempotentRetryAttempts { get; init; }
    public int ClientEventBufferCapacity { get; init; } = CommandTransportProtocol.DefaultEventQueueCapacity;
    public TimeProvider? TimeProvider { get; init; }

    public void Validate()
    {
        if (MaxFrameBytes < 256)
            throw new ArgumentOutOfRangeException(nameof(MaxFrameBytes), MaxFrameBytes, "MaxFrameBytes must be at least 256.");
        if (RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout), RequestTimeout, "RequestTimeout must be positive.");
        if (MaxIdempotentRetryAttempts < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxIdempotentRetryAttempts), MaxIdempotentRetryAttempts, "MaxIdempotentRetryAttempts cannot be negative.");
        if (ClientEventBufferCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(ClientEventBufferCapacity), ClientEventBufferCapacity, "ClientEventBufferCapacity must be at least 1.");
    }
}

/// <summary>
/// Exception raised when an IPC transport or protocol request fails.
/// </summary>
public sealed class YukioriCommandClientException : Exception
{
    public string ErrorCode { get; }
    public CommandErrorCode? ProtocolErrorCode { get; }
    public bool Retryable { get; }
    public string? Details { get; }

    public YukioriCommandClientException(
        string errorCode,
        string message,
        bool retryable = false,
        string? details = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? CommandWireErrorCodes.ProtocolError : errorCode;
        ProtocolErrorCode = CommandWireErrorCodes.TryToCommandErrorCode(ErrorCode, out CommandErrorCode parsed)
            ? parsed
            : null;
        Retryable = retryable;
        Details = details;
    }

    public static YukioriCommandClientException FromWireError(CommandWireError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new YukioriCommandClientException(error.Code, error.Message, error.Retryable, error.Details);
    }
}

/// <summary>
/// Handshake metadata returned by the IPC server after successful authentication.
/// </summary>
public sealed record YukioriSessionInfo(
    string SessionId,
    CommandProtocolVersion ProtocolVersion,
    string CallerId,
    CommandScopeSet GrantedScopes,
    string DocumentId,
    long Revision,
    long LatestEventSequence);

/// <summary>
/// Result of querying a command receipt via <c>command.receipt</c>.
/// </summary>
public sealed record CommandReceiptLookupResult(
    string CommandId,
    bool Found,
    bool Pruned,
    string Status,
    CommandResultEnvelope? Receipt);

/// <summary>
/// Result of replaying events via <c>events.replay</c>.
/// </summary>
public sealed record CommandEventReplayPage(
    bool SnapshotResyncRequired,
    long LatestSequence,
    long OldestRetainedSequence,
    IReadOnlyList<CommandEvent> Events,
    bool HasMore,
    CommandError? Error);

/// <summary>
/// Live event or resync notification delivered to a <see cref="YukioriEventSubscription"/>.
/// </summary>
public sealed record YukioriEventNotification(
    string SubscriptionId,
    bool IsResyncRequired,
    CommandEvent? Event = null,
    string? ResyncReason = null,
    long? LatestSequence = null,
    long? OldestRetainedSequence = null);

/// <summary>
/// Ping response returned by the IPC server.
/// </summary>
public sealed record CommandPingResponse(
    DateTimeOffset ServerTimeUtc,
    ProjectRevision Revision,
    long LatestEventSequence);

/// <summary>
/// Official pure-BCL C# client SDK for Yukiori Wire Protocol v1.0 over NDJSON IPC transports
/// (in-memory streams, local <c>CurrentUserOnly</c> NamedPipe, or owner-only Unix domain socket).
/// </summary>
public sealed class YukioriCommandClient : IAsyncDisposable
{
    private readonly Func<CancellationToken, ValueTask<ICommandTransportChannel>>? _channelFactory;
    private readonly YukioriCommandClientOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _stateLock = new();
    private readonly Lock _revisionGuardLock = new();
    private long _headEpoch;
    private long _headSequence;
    private string? _recoveryWindow;
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ConcurrentDictionary<string, PendingRequest> _pendingRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, YukioriEventSubscription> _subscriptions = new(StringComparer.Ordinal);
    private ICommandTransportChannel? _injectedChannel;
    private ConnectionState? _connection;
    private YukioriSessionInfo? _sessionInfo;
    private string? _sessionToken;
    private Task? _disposeTask;
    private long _connectionEpoch;
    private long _nextRequestId;
    private int _disposed;

    public YukioriCommandClient(
        ICommandTransportChannel channel,
        YukioriCommandClientOptions? options = null)
    {
        _injectedChannel = channel ?? throw new ArgumentNullException(nameof(channel));
        _options = options ?? new YukioriCommandClientOptions();
        _options.Validate();
        _timeProvider = _options.TimeProvider ?? TimeProvider.System;
        RevisionGuard = new LateResponseGuard();
    }

    public YukioriCommandClient(
        Func<CancellationToken, ValueTask<ICommandTransportChannel>> channelFactory,
        YukioriCommandClientOptions? options = null)
    {
        _channelFactory = channelFactory ?? throw new ArgumentNullException(nameof(channelFactory));
        _options = options ?? new YukioriCommandClientOptions();
        _options.Validate();
        _timeProvider = _options.TimeProvider ?? TimeProvider.System;
        RevisionGuard = new LateResponseGuard();
    }

    public YukioriSessionInfo? SessionInfo => Volatile.Read(ref _sessionInfo);
    public LateResponseGuard RevisionGuard { get; }

    public bool IsConnected
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            lock (_stateLock)
            {
                return _connection is { IsClosed: false } && _sessionInfo is not null;
            }
        }
    }

    /// <summary>
    /// Connects over the underlying transport (when constructed with a channel factory) and performs
    /// the mandatory <c>hello</c> authentication handshake.
    /// </summary>
    public async Task<YukioriSessionInfo> ConnectAsync(string token, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Session authentication token must not be empty or whitespace.", nameof(token));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        await WaitReconnectLockAsync(linkedCts.Token, cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (_stateLock)
            {
                _sessionToken = token;
            }

            return await ConnectAndHandshakeCoreLockedAsync(token, linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    /// <summary>
    /// Submits a command envelope to the IPC server. Automatically generates a stable UUID <c>commandId</c>
    /// when omitted, and when configured with a channel factory and <see cref="YukioriCommandClientOptions.MaxIdempotentRetryAttempts"/>,
    /// reconnects and retries retryable transport failures while reusing the exact same <c>commandId</c>.
    /// The returned revision belongs to the original receipt. Consult RevisionGuard for the latest
    /// observed host state. Do not manually retry an unknown ID after ledger expiry or server restart.
    /// A FrameTooLarge receipt error can follow a committed command. Check host state before
    /// taking further action. Do not retry the command to recover an oversized receipt.
    /// Supply documentId and expectedRevision when editing a specific snapshot.
    /// </summary>
    public async Task<CommandResultEnvelope> SubmitAsync(
        string commandName,
        string payloadJson = "{}",
        string? commandId = null,
        string? documentId = null,
        long? expectedRevision = null,
        IEnumerable<string>? requestedScopes = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(commandName))
            throw new ArgumentException("CommandName must not be empty or whitespace.", nameof(commandName));

        string effectiveCommandId = string.IsNullOrWhiteSpace(commandId)
            ? Guid.NewGuid().ToString("D")
            : commandId;

        JsonElement payloadElement;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
            payloadElement = doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException { InnerException: System.Text.EncoderFallbackException })
        {
            throw new YukioriCommandClientException(
                CommandWireErrorCodes.InvalidPayload,
                "Command payload is not valid JSON.",
                retryable: false,
                details: ex.Message,
                innerException: ex);
        }

        IReadOnlyList<string>? scopeList = requestedScopes is null ? null : requestedScopes.ToArray();
        var body = new CommandWireSubmitRequest(
            effectiveCommandId,
            commandName,
            documentId,
            expectedRevision,
            payloadElement,
            scopeList);

        string? originalDocument;
        string? originalWindow;
        lock (_revisionGuardLock)
        {
            originalDocument = RevisionGuard.LastApplied?.DocumentId;
            originalWindow = _recoveryWindow;
        }

        int maxAttempts = _channelFactory is not null ? _options.MaxIdempotentRetryAttempts + 1 : 1;
        YukioriCommandClientException? lastError = null;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            // Keep attemptEpoch = 0 until an authenticated connection is actually obtained so a
            // concurrent caller arriving during another thread's hello handshake does not pass
            // the in-flight new epoch to ReconnectAsync and tear down the healthy new connection.
            long attemptEpoch = 0;
            try
            {
                ConnectionState conn = EnsureAuthenticatedConnection();
                attemptEpoch = conn.Epoch;
                if (attempt > 0)
                {
                    bool legacy = conn.RecoveryWindow is null;
                    if (legacy != (originalWindow is null) || (legacy && originalDocument != RevisionGuard.LastApplied?.DocumentId))
                        throw new YukioriCommandClientException(CommandWireErrorCodes.SnapshotResyncRequired,
                            "Cannot verify the original retry window or document on a legacy connection.");
                    body = body with { RetryDocumentId = originalDocument, RetryWindow = originalWindow };
                }

                CommandResultEnvelope? result = null;
                await SendRequestOnConnectionAsync(
                    conn, CommandWireOps.CommandSubmit, body, cancellationToken,
                    onResponseSync: (response, epoch) =>
                    {
                        if (!response.Ok)
                            return;
                        var dto = ExtractBody<CommandWireReceiptDto>(response);
                        result = dto.ToEnvelope();
                        if (dto.CurrentHead is { } head)
                            ObserveHead(epoch, new ProjectRevision(head.DocumentId, head.Revision),
                                head.LatestEventSequence, true, head.RecoveryWindow);
                        else if (result.Succeeded && !result.ReplayedFromLedger && result.Revision is { } updated)
                            ObserveHead(epoch, updated, null, commandName == "scene.new");
                    }).ConfigureAwait(false);
                return result ?? throw new YukioriCommandClientException(
                    CommandWireErrorCodes.ProtocolError, "Missing command receipt.");
            }
            catch (YukioriCommandClientException ex) when (
                IsTransportReconnectError(ex) &&
                _channelFactory is not null &&
                attempt + 1 < maxAttempts &&
                !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                try
                {
                    await ReconnectAsync(attemptEpoch, cancellationToken).ConfigureAwait(false);
                }
                catch (YukioriCommandClientException reconnectEx) when (reconnectEx.Retryable && Volatile.Read(ref _disposed) == 0)
                {
                    lastError = reconnectEx;
                }
                catch (Exception reconnectEx) when (reconnectEx is IOException or ObjectDisposedException && Volatile.Read(ref _disposed) == 0)
                {
                    lastError = new YukioriCommandClientException(
                        CommandWireErrorCodes.TransportClosed,
                        "Failed to reconnect IPC transport.",
                        retryable: true,
                        details: reconnectEx.Message,
                        innerException: reconnectEx);
                }
            }
        }

        throw lastError ?? new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Command submission failed.");
    }

    public async Task<CommandReceiptLookupResult> GetReceiptAsync(string commandId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty or whitespace.", nameof(commandId));

        ConnectionState conn = EnsureAuthenticatedConnection();
        CommandWireResponseFrame response = await SendRequestOnConnectionAsync(
            conn,
            CommandWireOps.CommandReceipt,
            new CommandWireReceiptRequest(commandId),
            cancellationToken).ConfigureAwait(false);

        CommandWireReceiptResponse dto = ExtractBody<CommandWireReceiptResponse>(response);
        return new CommandReceiptLookupResult(
            dto.CommandId,
            dto.Found,
            dto.Pruned,
            dto.Status,
            dto.Receipt?.ToEnvelope());
    }

    public async Task<CommandEventReplayPage> ReplayEventsSinceAsync(
        long lastSeenSequence,
        int? maxCount = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (lastSeenSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(lastSeenSequence), lastSeenSequence, "LastSeenSequence cannot be negative.");

        ConnectionState conn = EnsureAuthenticatedConnection();
        CommandWireResponseFrame response = await SendRequestOnConnectionAsync(
            conn,
            CommandWireOps.EventsReplay,
            new CommandWireReplayRequest(lastSeenSequence, maxCount),
            cancellationToken).ConfigureAwait(false);

        CommandWireReplayResponse dto = ExtractBody<CommandWireReplayResponse>(response);
        CommandEvent[] events = new CommandEvent[dto.Events.Count];
        for (int i = 0; i < dto.Events.Count; i++)
            events[i] = dto.Events[i].ToEvent();

        return new CommandEventReplayPage(
            dto.SnapshotResyncRequired,
            dto.LatestSequence,
            dto.OldestRetainedSequence,
            events,
            dto.HasMore,
            CommandWireErrorCodes.TryToCommandError(dto.Error));
    }

    /// <summary>
    /// Subscribes to live server command events with optional replay starting after <paramref name="lastSeenSequence"/>.
    /// When <paramref name="filterLateRevisions"/> is true, the subscription applies a dedicated
    /// <see cref="LateResponseGuard"/> to reject stale or duplicate revision pushes within the same document
    /// while automatically resetting on <see cref="RevisionMutationKind.SwitchDocument"/>.
    /// </summary>
    public async Task<YukioriEventSubscription> SubscribeEventsAsync(
        long? lastSeenSequence = null,
        bool filterLateRevisions = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (lastSeenSequence.HasValue && lastSeenSequence.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(lastSeenSequence), lastSeenSequence, "LastSeenSequence cannot be negative.");

        ConnectionState conn = EnsureAuthenticatedConnection();
        var subStateLock = new Lock();
        bool aborted = false;
        YukioriEventSubscription? createdSubscription = null;

        try
        {
            _ = await SendRequestOnConnectionAsync(
                conn,
                CommandWireOps.EventsSubscribe,
                new CommandWireSubscribeRequest(lastSeenSequence),
                cancellationToken,
                onResponseSync: (resp, connEpoch) =>
                {
                    if (!resp.Ok)
                        return;

                    CommandWireSubscribeResponse dto = ExtractBody<CommandWireSubscribeResponse>(resp);
                    CommandEvent[] replayed = new CommandEvent[dto.ReplayedEvents.Count];
                    for (int i = 0; i < dto.ReplayedEvents.Count; i++)
                    {
                        replayed[i] = dto.ReplayedEvents[i].ToEvent();
                        ObserveEvent(connEpoch, replayed[i]);
                    }

                    var subscription = new YukioriEventSubscription(
                        this,
                        dto.SubscriptionId,
                        dto.SnapshotResyncRequired,
                        dto.LatestSequence,
                        dto.OldestRetainedSequence,
                        replayed,
                        filterLateRevisions,
                        _options.ClientEventBufferCapacity,
                        connEpoch);

                    bool shouldUnsubscribeOrphan = false;
                    lock (subStateLock)
                    {
                        if (aborted)
                        {
                            shouldUnsubscribeOrphan = true;
                        }
                        else
                        {
                            // Register synchronously on the read-loop thread BEFORE ReadLoopAsync reads
                            // the next frame so immediate live event or resync_required pushes are never lost.
                            _subscriptions[dto.SubscriptionId] = subscription;
                            createdSubscription = subscription;
                        }
                    }

                    if (shouldUnsubscribeOrphan)
                    {
                        subscription.CompleteChannel();
                        string orphanSubscriptionId = dto.SubscriptionId;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await UnsubscribeInternalAsync(orphanSubscriptionId, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Best-effort server unsubscribe for an aborted subscription without blocking ReadLoopAsync.
                            }
                        });
                    }
                }).ConfigureAwait(false);
        }
        catch
        {
            YukioriEventSubscription? orphan;
            lock (subStateLock)
            {
                aborted = true;
                orphan = createdSubscription;
                createdSubscription = null;
            }

            if (orphan is not null)
                await orphan.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        YukioriEventSubscription? registered;
        lock (subStateLock)
        {
            registered = createdSubscription;
        }

        if (registered is null)
            throw new YukioriCommandClientException(CommandWireErrorCodes.ProtocolError, "Server response did not register an event subscription.");

        return registered;
    }

    public async Task<CommandPingResponse> PingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ConnectionState conn = EnsureAuthenticatedConnection();

        CommandWirePingResponse? dto = null;
        await SendRequestOnConnectionAsync(conn, CommandWireOps.Ping, new { }, cancellationToken,
            onResponseSync: (response, epoch) =>
            {
                if (!response.Ok)
                    return;
                dto = ExtractBody<CommandWirePingResponse>(response);
                ObserveHead(epoch, new ProjectRevision(dto.DocumentId, dto.Revision), dto.LatestEventSequence, true);
            }).ConfigureAwait(false);
        if (dto is null)
            throw new YukioriCommandClientException(CommandWireErrorCodes.ProtocolError, "Missing ping response.");
        return new CommandPingResponse(
            dto.ServerTimeUtc,
            new ProjectRevision(dto.DocumentId, dto.Revision),
            dto.LatestEventSequence);
    }

    internal async ValueTask UnsubscribeInternalAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        _subscriptions.TryRemove(subscriptionId, out _);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        ConnectionState? conn;
        lock (_stateLock)
        {
            conn = _connection;
            if (conn is null || conn.IsClosed || _sessionInfo is null)
                return;
        }

        try
        {
            _ = await SendRequestOnConnectionAsync(
                conn,
                CommandWireOps.EventsUnsubscribe,
                new CommandWireUnsubscribeRequest(subscriptionId),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Transport may already be closed during unsubscribe/teardown.
        }
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_stateLock)
        {
            if (_disposeTask is not null)
            {
                disposeTask = _disposeTask;
            }
            else
            {
                Interlocked.Exchange(ref _disposed, 1);
                _disposeTask = DisposeCoreAsync();
                disposeTask = _disposeTask;
            }
        }

        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation race.
        }

        // Coordinate with any in-flight ConnectAsync/ReconnectAsync so late factory channels
        // or handshake tasks cannot outlive DisposeAsync or trigger ObjectDisposedException on _reconnectLock.
        await _reconnectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ConnectionState? current;
            lock (_stateLock)
            {
                current = _connection;
                _sessionToken = null;
            }

            await TearDownConnectionCoreAsync(
                current,
                new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Client was disposed.", retryable: false),
                disposeInjectedChannel: true).ConfigureAwait(false);
        }
        finally
        {
            _reconnectLock.Release();
        }

        _disposeCts.Dispose();
    }

    private async Task WaitReconnectLockAsync(CancellationToken linkedCt, CancellationToken callerCt)
    {
        try
        {
            await _reconnectLock.WaitAsync(linkedCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 && !callerCt.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(YukioriCommandClient));
        }
    }

    private async Task<YukioriSessionInfo> ConnectAndHandshakeCoreLockedAsync(string token, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        ConnectionState? previous;
        lock (_stateLock)
        {
            previous = _connection;
        }

        if (previous is not null)
        {
            await TearDownConnectionCoreAsync(
                previous,
                new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Replacing previous IPC connection.", retryable: true),
                disposeInjectedChannel: false).ConfigureAwait(false);
        }

        ICommandTransportChannel channel;
        bool ownsCreatedChannel = false;
        if (_channelFactory is not null)
        {
            try
            {
                channel = await _channelFactory(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(YukioriCommandClient));
            }

            ownsCreatedChannel = true;
            if (Volatile.Read(ref _disposed) != 0)
            {
                try
                {
                    await channel.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore teardown race.
                }

                throw new ObjectDisposedException(nameof(YukioriCommandClient));
            }
        }
        else
        {
            channel = _injectedChannel ?? throw new InvalidOperationException("No transport channel or channel factory is configured.");
        }

        var conn = new ConnectionState(Interlocked.Increment(ref _connectionEpoch), channel);
        lock (_stateLock)
        {
            _connection = conn;
            _sessionInfo = null;
        }

        conn.ReadLoopTask = Task.Run(() => ReadLoopAsync(conn), CancellationToken.None);

        try
        {
            CommandWireResponseFrame response = await SendRequestOnConnectionAsync(
                conn,
                CommandWireOps.Hello,
                new CommandWireHelloRequest(token, _options.ClientName, _options.ClientVersion),
                cancellationToken).ConfigureAwait(false);

            CommandWireHelloResponse hello = ExtractBody<CommandWireHelloResponse>(response);
            CommandProtocolVersion version = CommandProtocolVersion.TryParse(hello.ProtocolVersion, out CommandProtocolVersion parsed)
                ? parsed
                : CommandProtocolVersion.V1;
            var sessionInfo = new YukioriSessionInfo(
                hello.SessionId,
                version,
                hello.CallerId,
                CommandScopeSet.From(hello.GrantedScopes),
                hello.DocumentId,
                hello.Revision,
                hello.LatestEventSequence);

            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (!ReferenceEquals(_connection, conn) || conn.IsClosed)
                {
                    throw conn.ClosedReason ?? new YukioriCommandClientException(
                        CommandWireErrorCodes.TransportClosed,
                        "IPC transport closed during handshake.",
                        retryable: true);
                }

                conn.RecoveryWindow = hello.RecoveryWindow;
                lock (_revisionGuardLock)
                {
                    _headEpoch = conn.Epoch;
                    _headSequence = hello.LatestEventSequence;
                    _recoveryWindow = hello.RecoveryWindow;
                    RevisionGuard.ResetForDocument(sessionInfo.DocumentId, sessionInfo.Revision);
                }
                _sessionInfo = sessionInfo;
            }

            return sessionInfo;
        }
        catch (Exception ex)
        {
            await TearDownConnectionCoreAsync(
                conn,
                ex,
                disposeInjectedChannel: ownsCreatedChannel).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReconnectAsync(long failedEpoch, CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        await WaitReconnectLockAsync(linkedCts.Token, cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            string? token;
            lock (_stateLock)
            {
                if (_channelFactory is null || string.IsNullOrEmpty(_sessionToken))
                {
                    throw new YukioriCommandClientException(
                        CommandWireErrorCodes.TransportClosed,
                        "Client cannot reconnect without a channel factory and token.",
                        retryable: false);
                }

                // Epoch guard: if another concurrent caller already established a newer healthy connection,
                // reuse it instead of tearing it down.
                if (_connection is { IsClosed: false } current &&
                    current.Epoch > failedEpoch &&
                    _sessionInfo is not null)
                {
                    return;
                }

                token = _sessionToken;
            }

            await ConnectAndHandshakeCoreLockedAsync(token, linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    private async Task TearDownConnectionCoreAsync(
        ConnectionState? target,
        Exception reason,
        bool disposeInjectedChannel)
    {
        ConnectionState? conn;
        ICommandTransportChannel? extraInjectedToDispose = null;

        lock (_stateLock)
        {
            conn = target ?? _connection;
            if (conn is not null && ReferenceEquals(_connection, conn))
            {
                _connection = null;
                _sessionInfo = null;
            }
            else if (target is null)
            {
                _sessionInfo = null;
            }

            if (disposeInjectedChannel && _injectedChannel is not null)
            {
                if (conn is null || !ReferenceEquals(_injectedChannel, conn.Channel))
                    extraInjectedToDispose = _injectedChannel;
                _injectedChannel = null;
            }
        }

        if (conn is not null)
        {
            conn.TryMarkClosed(reason);

            try
            {
                await conn.ReadCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore race.
            }

            if (_channelFactory is not null || disposeInjectedChannel)
            {
                try
                {
                    await conn.Channel.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore teardown error.
                }
            }

            if (conn.ReadLoopTask is not null)
            {
                try
                {
                    await conn.ReadLoopTask.ConfigureAwait(false);
                }
                catch
                {
                    // Read loop handles errors internally.
                }
            }

            conn.ReadCts.Dispose();
            FailPendingRequestsForEpoch(conn.Epoch, reason);
            CompleteSubscriptionsForEpoch(conn.Epoch);
        }

        if (extraInjectedToDispose is not null)
        {
            try
            {
                await extraInjectedToDispose.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore teardown error.
            }
        }
    }

    private ConnectionState EnsureAuthenticatedConnection()
    {
        lock (_stateLock)
        {
            if (_connection is { IsClosed: false } conn && _sessionInfo is not null)
                return conn;

            if (_sessionToken is null)
            {
                throw new YukioriCommandClientException(
                    CommandWireErrorCodes.HandshakeRequired,
                    "Client must call ConnectAsync before sending requests.");
            }
        }

        throw new YukioriCommandClientException(
            CommandWireErrorCodes.TransportClosed,
            "IPC transport channel is disconnected.",
            retryable: true);
    }

    private static bool IsTransportReconnectError(YukioriCommandClientException ex) =>
        ex.Retryable &&
        (string.Equals(ex.ErrorCode, CommandWireErrorCodes.TransportClosed, StringComparison.Ordinal) ||
         string.Equals(ex.ErrorCode, CommandWireErrorCodes.ServerShuttingDown, StringComparison.Ordinal));

    private async Task<CommandWireResponseFrame> SendRequestOnConnectionAsync<TBody>(
        ConnectionState conn,
        string op,
        TBody body,
        CancellationToken cancellationToken,
        Action<CommandWireResponseFrame, long>? onResponseSync = null)
    {
        if (conn.ClosedReason is { } closedBefore)
            throw closedBefore;

        string requestId = "req-" + Interlocked.Increment(ref _nextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<CommandWireResponseFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = new PendingRequest(tcs, conn.Epoch, onResponseSync);

        // Double-check AFTER publishing to _pendingRequests so a concurrent ReadLoopAsync exit
        // cannot strand this request waiting until RequestTimeout.
        if (conn.ClosedReason is { } closedAfter)
        {
            _pendingRequests.TryRemove(requestId, out _);
            throw closedAfter;
        }

        try
        {
            JsonElement bodyElement = JsonSerializer.SerializeToElement(body, CommandTransportProtocol.SerializerOptions);
            var frame = new CommandWireRequestFrame(
                CommandWireFrameTypes.Request,
                requestId,
                op,
                CommandTransportProtocol.ProtocolVersion,
                bodyElement);

            byte[] bytes = CommandNdjsonFraming.SerializeFrame(frame, _options.MaxFrameBytes);
            try
            {
                await conn.Channel.WriteFrameAsync(bytes, _options.MaxFrameBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new YukioriCommandClientException(
                    CommandWireErrorCodes.TransportClosed,
                    "Failed to write request frame to IPC transport.",
                    retryable: true,
                    details: ex.Message,
                    innerException: ex);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task timeoutTask = Task.Delay(_options.RequestTimeout, _timeProvider, timeoutCts.Token);
            Task winner = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(false);

            if (winner == timeoutTask)
            {
                _pendingRequests.TryRemove(requestId, out _);
                if (tcs.Task.IsFaulted)
                    _ = tcs.Task.Exception;

                cancellationToken.ThrowIfCancellationRequested();
                throw new YukioriCommandClientException(
                    CommandWireErrorCodes.Timeout,
                    $"IPC request '{op}' timed out after {_options.RequestTimeout.TotalMilliseconds:F0} ms.",
                    retryable: true);
            }

            await timeoutCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await timeoutTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when response arrives before timeout.
            }

            CommandWireResponseFrame response = await tcs.Task.ConfigureAwait(false);
            if (!response.Ok)
            {
                throw response.Error is not null
                    ? YukioriCommandClientException.FromWireError(response.Error)
                    : new YukioriCommandClientException(CommandWireErrorCodes.ProtocolError, $"IPC operation '{op}' failed without error details.");
            }

            return response;
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }
    }

    private async Task ReadLoopAsync(ConnectionState conn)
    {
        Exception terminationReason = new YukioriCommandClientException(
            CommandWireErrorCodes.TransportClosed,
            "IPC transport closed by remote peer.",
            retryable: true);

        try
        {
            while (!conn.ReadCts.IsCancellationRequested)
            {
                CommandNdjsonReadResult result = await conn.Channel.ReadFrameAsync(_options.MaxFrameBytes, conn.ReadCts.Token).ConfigureAwait(false);
                if (result.Status == CommandNdjsonReadStatus.EndOfStream)
                    break;

                if (result.Status != CommandNdjsonReadStatus.Frame)
                {
                    terminationReason = new YukioriCommandClientException(
                        result.Status == CommandNdjsonReadStatus.FrameTooLarge
                            ? CommandWireErrorCodes.PayloadSizeLimitExceeded
                            : CommandWireErrorCodes.ProtocolError,
                        result.ErrorMessage ?? "Invalid incoming NDJSON frame from server.",
                        retryable: false);
                    break;
                }

                DispatchIncomingFrame(result.Utf8Payload!, conn);
            }
        }
        catch (OperationCanceledException)
        {
            terminationReason = new YukioriCommandClientException(
                CommandWireErrorCodes.Cancelled,
                "IPC client read loop cancelled.",
                retryable: false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            terminationReason = new YukioriCommandClientException(
                CommandWireErrorCodes.TransportClosed,
                "IPC transport read loop terminated due to connection loss.",
                retryable: true,
                details: ex.Message,
                innerException: ex);
        }
        catch (Exception ex)
        {
            terminationReason = new YukioriCommandClientException(
                CommandWireErrorCodes.ProtocolError,
                "IPC client read loop encountered an unexpected error.",
                retryable: false,
                details: ex.Message,
                innerException: ex);
        }
        finally
        {
            // 1. Mark connection closed FIRST so concurrent SendRequest double-checks fail fast.
            conn.TryMarkClosed(terminationReason);

            // 2. Clear active client connection & session state only if this connection is still active.
            lock (_stateLock)
            {
                if (ReferenceEquals(_connection, conn))
                {
                    _connection = null;
                    _sessionInfo = null;
                }
            }

            // 3. Fail pending requests and complete subscriptions scoped strictly to this connection epoch.
            FailPendingRequestsForEpoch(conn.Epoch, terminationReason);
            CompleteSubscriptionsForEpoch(conn.Epoch);
        }
    }

    private void DispatchIncomingFrame(byte[] utf8Payload, ConnectionState conn)
    {
        using JsonDocument doc = JsonDocument.Parse(utf8Payload, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = CanonicalJsonOptions.DefaultMaxDepth + 4
        });

        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out JsonElement typeElem) ||
            typeElem.ValueKind != JsonValueKind.String)
        {
            return;
        }

        string? type = typeElem.GetString();
        if (string.Equals(type, CommandWireFrameTypes.Response, StringComparison.Ordinal))
        {
            CommandWireResponseFrame? response = root.Deserialize<CommandWireResponseFrame>(CommandTransportProtocol.SerializerOptions);
            if (response is null)
                return;

            if (!string.IsNullOrEmpty(response.Id) && _pendingRequests.TryRemove(response.Id, out PendingRequest? pending))
            {
                if (pending.OnResponseSync is not null)
                {
                    try
                    {
                        pending.OnResponseSync(response, conn.Epoch);
                    }
                    catch (Exception ex)
                    {
                        pending.Tcs.TrySetException(ex);
                        return;
                    }
                }

                pending.Tcs.TrySetResult(response);
            }
            else if (string.IsNullOrEmpty(response.Id) && !response.Ok && response.Error is not null)
            {
                // Uncorrelated transport-level error frame (e.g. HandshakeTimeout or FrameTooLarge).
                FailPendingRequestsForEpoch(conn.Epoch, YukioriCommandClientException.FromWireError(response.Error));
            }
        }
        else if (string.Equals(type, CommandWireFrameTypes.Event, StringComparison.Ordinal))
        {
            CommandWireEventFrame? eventFrame = root.Deserialize<CommandWireEventFrame>(CommandTransportProtocol.SerializerOptions);
            if (eventFrame is null || string.IsNullOrWhiteSpace(eventFrame.SubscriptionId))
                return;

            if (string.Equals(eventFrame.Kind, CommandWireEventKinds.Event, StringComparison.Ordinal) && eventFrame.Event is not null)
            {
                CommandEvent evt = eventFrame.Event.ToEvent();
                if (_subscriptions.TryGetValue(eventFrame.SubscriptionId, out YukioriEventSubscription? sub))
                {
                    ObserveEvent(conn.Epoch, evt);
                    sub.PushEvent(evt);
                }
            }
            else if (string.Equals(eventFrame.Kind, CommandWireEventKinds.ResyncRequired, StringComparison.Ordinal))
            {
                if (_subscriptions.TryGetValue(eventFrame.SubscriptionId, out YukioriEventSubscription? sub))
                {
                    sub.PushResync(
                        eventFrame.ResyncReason ?? "Server requested snapshot resync.",
                        eventFrame.LatestSequence,
                        eventFrame.OldestRetainedSequence);
                }
            }
        }
    }

    private void ObserveEvent(long epoch, CommandEvent evt) =>
        ObserveHead(epoch, evt.Revision, evt.Sequence, evt.MutationKind == RevisionMutationKind.SwitchDocument,
            isEvent: true);

    private void ObserveHead(long epoch, ProjectRevision revision, long? sequence, bool canSwitch,
        string? recoveryWindow = null, bool isEvent = false)
    {
        lock (_revisionGuardLock)
        {
            if (epoch != _headEpoch || sequence < _headSequence || (isEvent && sequence == _headSequence))
                return;
            if (RevisionGuard.LastApplied?.DocumentId == revision.DocumentId)
                RevisionGuard.TryAccept(revision, allowEqualRevision: true);
            else if (canSwitch)
                RevisionGuard.ResetForDocument(revision.DocumentId, revision.Revision);
            else
                return;
            _headSequence = sequence ?? _headSequence;
            _recoveryWindow = recoveryWindow ?? _recoveryWindow;
        }
    }

    private void FailPendingRequestsForEpoch(long epoch, Exception exception)
    {
        foreach (KeyValuePair<string, PendingRequest> entry in _pendingRequests)
        {
            if (entry.Value.ConnectionEpoch == epoch && _pendingRequests.TryRemove(entry.Key, out PendingRequest? pending))
                pending.Tcs.TrySetException(exception);
        }
    }

    private void CompleteSubscriptionsForEpoch(long epoch)
    {
        foreach (KeyValuePair<string, YukioriEventSubscription> entry in _subscriptions)
        {
            if (entry.Value.ConnectionEpoch == epoch && _subscriptions.TryRemove(entry.Key, out YukioriEventSubscription? sub))
                sub.CompleteChannel();
        }
    }

    private static T ExtractBody<T>(CommandWireResponseFrame response) where T : class
    {
        if (!response.Body.HasValue)
            throw new YukioriCommandClientException(CommandWireErrorCodes.ProtocolError, "Server response did not contain a body.");

        T? parsed = response.Body.Value.Deserialize<T>(CommandTransportProtocol.SerializerOptions);
        if (parsed is null)
            throw new YukioriCommandClientException(CommandWireErrorCodes.ProtocolError, $"Server response body could not be parsed as {typeof(T).Name}.");

        return parsed;
    }

    private sealed class ConnectionState
    {
        private Exception? _closedReason;

        public ConnectionState(long epoch, ICommandTransportChannel channel)
        {
            Epoch = epoch;
            Channel = channel;
            ReadCts = new CancellationTokenSource();
        }

        public long Epoch { get; }
        public string? RecoveryWindow { get; set; }
        public ICommandTransportChannel Channel { get; }
        public CancellationTokenSource ReadCts { get; }
        public Task? ReadLoopTask { get; set; }
        public Exception? ClosedReason => Volatile.Read(ref _closedReason);
        public bool IsClosed => Volatile.Read(ref _closedReason) is not null;

        public bool TryMarkClosed(Exception reason) =>
            Interlocked.CompareExchange(ref _closedReason, reason, null) is null;
    }

    private sealed class PendingRequest(
        TaskCompletionSource<CommandWireResponseFrame> tcs,
        long connectionEpoch,
        Action<CommandWireResponseFrame, long>? onResponseSync)
    {
        public TaskCompletionSource<CommandWireResponseFrame> Tcs { get; } = tcs;
        public long ConnectionEpoch { get; } = connectionEpoch;
        public Action<CommandWireResponseFrame, long>? OnResponseSync { get; } = onResponseSync;
    }
}

/// <summary>
/// Client-side handle for an active server event subscription with optional built-in
/// <see cref="LateResponseGuard"/> filtering for out-of-order or duplicate revision pushes.
/// </summary>
public sealed class YukioriEventSubscription : IAsyncDisposable
{
    private readonly YukioriCommandClient _client;
    private readonly Channel<YukioriEventNotification> _channel;
    private readonly bool _filterLateRevisions;
    private readonly Lock _filterLock = new();
    private readonly LateResponseGuard _guard = new();
    private long _lastAcceptedSequence;
    private long _droppedLateOrDuplicateCount;
    private int _disposed;

    internal YukioriEventSubscription(
        YukioriCommandClient client,
        string subscriptionId,
        bool snapshotResyncRequired,
        long latestSequence,
        long oldestRetainedSequence,
        IReadOnlyList<CommandEvent> replayedEvents,
        bool filterLateRevisions,
        int bufferCapacity,
        long connectionEpoch = 0)
    {
        _client = client;
        SubscriptionId = subscriptionId;
        SnapshotResyncRequired = snapshotResyncRequired;
        LatestSequence = latestSequence;
        OldestRetainedSequence = oldestRetainedSequence;
        ReplayedEvents = replayedEvents;
        ConnectionEpoch = connectionEpoch;
        _filterLateRevisions = filterLateRevisions;
        _channel = Channel.CreateBounded<YukioriEventNotification>(new BoundedChannelOptions(bufferCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        for (int i = 0; i < replayedEvents.Count; i++)
        {
            CommandEvent evt = replayedEvents[i];
            if (evt.Sequence > _lastAcceptedSequence)
                _lastAcceptedSequence = evt.Sequence;
            if (evt.MutationKind == RevisionMutationKind.SwitchDocument)
                _guard.ResetForDocument(evt.Revision.DocumentId, evt.Revision.Revision);
            else
                _ = _guard.TryAccept(evt.Revision, allowEqualRevision: true);
        }
    }

    public string SubscriptionId { get; }
    public bool SnapshotResyncRequired { get; }
    public long LatestSequence { get; }
    public long OldestRetainedSequence { get; }
    public IReadOnlyList<CommandEvent> ReplayedEvents { get; }
    public long DroppedLateOrDuplicateCount => Interlocked.Read(ref _droppedLateOrDuplicateCount);
    internal long ConnectionEpoch { get; }

    internal void PushEvent(CommandEvent evt)
    {
        if (_filterLateRevisions)
        {
            lock (_filterLock)
            {
                if (evt.Sequence <= _lastAcceptedSequence)
                {
                    Interlocked.Increment(ref _droppedLateOrDuplicateCount);
                    return;
                }

                if (evt.MutationKind == RevisionMutationKind.SwitchDocument)
                {
                    _guard.ResetForDocument(evt.Revision.DocumentId, evt.Revision.Revision);
                }
                else
                {
                    // Allow equal revision for strictly newer event sequences (e.g. non-mutating export.run events)
                    // while rejecting stale revisions and unexpected cross-document pushes.
                    LateResponseDecision decision = _guard.TryAccept(evt.Revision, allowEqualRevision: true);
                    if (decision != LateResponseDecision.Accepted)
                    {
                        Interlocked.Increment(ref _droppedLateOrDuplicateCount);
                        return;
                    }
                }

                _lastAcceptedSequence = evt.Sequence;
            }
        }

        Enqueue(new YukioriEventNotification(
            SubscriptionId,
            IsResyncRequired: false,
            Event: evt));
    }

    internal void PushResync(string reason, long? latestSequence, long? oldestRetainedSequence)
    {
        Enqueue(new YukioriEventNotification(
            SubscriptionId,
            IsResyncRequired: true,
            Event: null,
            ResyncReason: reason,
            LatestSequence: latestSequence,
            OldestRetainedSequence: oldestRetainedSequence));
    }

    private void Enqueue(YukioriEventNotification item)
    {
        // The connection read loop is the sole producer. Keep it nonblocking but
        // make a local overrun visible even when the transport itself is healthy.
        if (_channel.Writer.TryWrite(item))
            return;
        _channel.Reader.TryRead(out _);
        _channel.Writer.TryWrite(new YukioriEventNotification(SubscriptionId, true, null,
            "Client event buffer overflow. Resync from snapshot.", item.Event?.Sequence ?? item.LatestSequence));
    }

    internal void CompleteChannel() => _channel.Writer.TryComplete();

    public async IAsyncEnumerable<YukioriEventNotification> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (YukioriEventNotification item in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CompleteChannel();
        await _client.UnsubscribeInternalAsync(SubscriptionId, CancellationToken.None).ConfigureAwait(false);
    }
}
