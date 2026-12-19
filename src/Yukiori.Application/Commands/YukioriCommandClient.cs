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
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandWireResponseFrame>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, YukioriEventSubscription> _subscriptions = new(StringComparer.Ordinal);
    private ICommandTransportChannel? _channel;
    private CancellationTokenSource? _readCts;
    private Task? _readLoopTask;
    private string? _sessionToken;
    private long _nextRequestId;
    private int _disposed;

    public YukioriCommandClient(
        ICommandTransportChannel channel,
        YukioriCommandClientOptions? options = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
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

    public YukioriSessionInfo? SessionInfo { get; private set; }
    public LateResponseGuard RevisionGuard { get; }
    public bool IsConnected => SessionInfo is not null && Volatile.Read(ref _disposed) == 0 && _channel is not null;

    /// <summary>
    /// Connects over the underlying transport (when constructed with a channel factory) and performs
    /// the mandatory <c>hello</c> authentication handshake.
    /// </summary>
    public async Task<YukioriSessionInfo> ConnectAsync(string token, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Session authentication token must not be empty or whitespace.", nameof(token));

        _sessionToken = token;
        return await ConnectAndHandshakeCoreAsync(token, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Submits a command envelope to the IPC server. Automatically generates a stable UUID <c>commandId</c>
    /// when omitted, and when configured with a channel factory and <see cref="YukioriCommandClientOptions.MaxIdempotentRetryAttempts"/>,
    /// reconnects and retries retryable transport failures while reusing the exact same <c>commandId</c>.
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
        catch (JsonException ex)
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

        int maxAttempts = _channelFactory is not null ? _options.MaxIdempotentRetryAttempts + 1 : 1;
        YukioriCommandClientException? lastError = null;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                EnsureAuthenticated();
                CommandWireResponseFrame response = await SendRequestAsync(CommandWireOps.CommandSubmit, body, cancellationToken)
                    .ConfigureAwait(false);
                CommandWireReceiptDto dto = ExtractBody<CommandWireReceiptDto>(response);
                CommandResultEnvelope result = dto.ToEnvelope();

                if (result.Succeeded && result.Revision is { } updated)
                    UpdateClientRevisionGuard(updated, isSwitchDocument: IsDifferentDocument(updated.DocumentId));

                return result;
            }
            catch (YukioriCommandClientException ex) when (ex.Retryable && _channelFactory is not null && attempt + 1 < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                await ReconnectAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        throw lastError ?? new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Command submission failed.");
    }

    public async Task<CommandReceiptLookupResult> GetReceiptAsync(string commandId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty or whitespace.", nameof(commandId));

        EnsureAuthenticated();
        CommandWireResponseFrame response = await SendRequestAsync(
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

        EnsureAuthenticated();
        CommandWireResponseFrame response = await SendRequestAsync(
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

        EnsureAuthenticated();
        CommandWireResponseFrame response = await SendRequestAsync(
            CommandWireOps.EventsSubscribe,
            new CommandWireSubscribeRequest(lastSeenSequence),
            cancellationToken).ConfigureAwait(false);

        CommandWireSubscribeResponse dto = ExtractBody<CommandWireSubscribeResponse>(response);
        CommandEvent[] replayed = new CommandEvent[dto.ReplayedEvents.Count];
        for (int i = 0; i < dto.ReplayedEvents.Count; i++)
            replayed[i] = dto.ReplayedEvents[i].ToEvent();

        var subscription = new YukioriEventSubscription(
            this,
            dto.SubscriptionId,
            dto.SnapshotResyncRequired,
            dto.LatestSequence,
            dto.OldestRetainedSequence,
            replayed,
            filterLateRevisions,
            _options.ClientEventBufferCapacity);

        _subscriptions[dto.SubscriptionId] = subscription;
        return subscription;
    }

    public async Task<CommandPingResponse> PingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureAuthenticated();

        CommandWireResponseFrame response = await SendRequestAsync(
            CommandWireOps.Ping,
            new { },
            cancellationToken).ConfigureAwait(false);
        CommandWirePingResponse dto = ExtractBody<CommandWirePingResponse>(response);
        return new CommandPingResponse(
            dto.ServerTimeUtc,
            new ProjectRevision(dto.DocumentId, dto.Revision),
            dto.LatestEventSequence);
    }

    internal async ValueTask UnsubscribeInternalAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        _subscriptions.TryRemove(subscriptionId, out _);
        if (Volatile.Read(ref _disposed) != 0 || _channel is null || SessionInfo is null)
            return;

        try
        {
            _ = await SendRequestAsync(
                CommandWireOps.EventsUnsubscribe,
                new CommandWireUnsubscribeRequest(subscriptionId),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Transport may already be closed during unsubscribe/teardown.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await TearDownConnectionAsync(
            new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Client was disposed.", retryable: false))
            .ConfigureAwait(false);
        _reconnectLock.Dispose();
    }

    private async Task<YukioriSessionInfo> ConnectAndHandshakeCoreAsync(string token, CancellationToken cancellationToken)
    {
        if (_channel is null)
        {
            if (_channelFactory is null)
                throw new InvalidOperationException("No transport channel or channel factory is configured.");

            _channel = await _channelFactory(cancellationToken).ConfigureAwait(false);
        }

        _readCts = new CancellationTokenSource();
        _readLoopTask = Task.Run(() => ReadLoopAsync(_channel, _readCts.Token), CancellationToken.None);

        CommandWireResponseFrame response = await SendRequestAsync(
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

        SessionInfo = sessionInfo;
        RevisionGuard.ResetForDocument(sessionInfo.DocumentId, sessionInfo.Revision);
        return sessionInfo;
    }

    private async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        await _reconnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_channelFactory is null || string.IsNullOrEmpty(_sessionToken))
                throw new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Client cannot reconnect without a channel factory and token.");

            await TearDownConnectionAsync(
                new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Reconnecting transport channel.", retryable: true))
                .ConfigureAwait(false);

            await ConnectAndHandshakeCoreAsync(_sessionToken, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    private async Task TearDownConnectionAsync(Exception reason)
    {
        SessionInfo = null;

        CancellationTokenSource? readCts = Interlocked.Exchange(ref _readCts, null);
        Task? readLoop = Interlocked.Exchange(ref _readLoopTask, null);
        ICommandTransportChannel? channel = Interlocked.Exchange(ref _channel, null);

        if (readCts is not null)
        {
            try
            {
                await readCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore race.
            }
        }

        if (channel is not null)
        {
            try
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore teardown error.
            }
        }

        if (readLoop is not null)
        {
            try
            {
                await readLoop.ConfigureAwait(false);
            }
            catch
            {
                // Read loop handles errors internally.
            }
        }

        readCts?.Dispose();
        FailAllPendingRequests(reason);
        CompleteAllSubscriptions();
    }

    private void EnsureAuthenticated()
    {
        if (SessionInfo is null || _channel is null)
            throw new YukioriCommandClientException(CommandWireErrorCodes.HandshakeRequired, "Client must call ConnectAsync before sending requests.");
    }

    private async Task<CommandWireResponseFrame> SendRequestAsync<TBody>(
        string op,
        TBody body,
        CancellationToken cancellationToken)
    {
        ICommandTransportChannel? channel = _channel;
        if (channel is null)
            throw new YukioriCommandClientException(CommandWireErrorCodes.TransportClosed, "Transport channel is not connected.", retryable: true);

        string requestId = "req-" + Interlocked.Increment(ref _nextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<CommandWireResponseFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = tcs;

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
                await channel.WriteFrameAsync(bytes, _options.MaxFrameBytes, cancellationToken).ConfigureAwait(false);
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
                cancellationToken.ThrowIfCancellationRequested();
                throw new YukioriCommandClientException(
                    CommandWireErrorCodes.Timeout,
                    $"IPC request '{op}' timed out after {_options.RequestTimeout.TotalMilliseconds:F0} ms.",
                    retryable: true);
            }

            await timeoutCts.CancelAsync().ConfigureAwait(false);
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

    private async Task ReadLoopAsync(ICommandTransportChannel channel, CancellationToken ct)
    {
        Exception terminationReason = new YukioriCommandClientException(
            CommandWireErrorCodes.TransportClosed,
            "IPC transport closed by remote peer.",
            retryable: true);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                CommandNdjsonReadResult result = await channel.ReadFrameAsync(_options.MaxFrameBytes, ct).ConfigureAwait(false);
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

                DispatchIncomingFrame(result.Utf8Payload!);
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
            FailAllPendingRequests(terminationReason);
            CompleteAllSubscriptions();
        }
    }

    private void DispatchIncomingFrame(byte[] utf8Payload)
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

            if (!string.IsNullOrEmpty(response.Id) && _pendingRequests.TryRemove(response.Id, out TaskCompletionSource<CommandWireResponseFrame>? tcs))
            {
                tcs.TrySetResult(response);
            }
            else if (string.IsNullOrEmpty(response.Id) && !response.Ok && response.Error is not null)
            {
                // Uncorrelated transport-level error frame (e.g. HandshakeTimeout or FrameTooLarge).
                FailAllPendingRequests(YukioriCommandClientException.FromWireError(response.Error));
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
                UpdateClientRevisionGuard(evt.Revision, evt.MutationKind == RevisionMutationKind.SwitchDocument);

                if (_subscriptions.TryGetValue(eventFrame.SubscriptionId, out YukioriEventSubscription? sub))
                    sub.PushEvent(evt);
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

    private bool IsDifferentDocument(string documentId)
    {
        ProjectRevision? current = RevisionGuard.LastApplied;
        return current.HasValue && !string.Equals(current.Value.DocumentId, documentId, StringComparison.Ordinal);
    }

    private void UpdateClientRevisionGuard(ProjectRevision revision, bool isSwitchDocument)
    {
        if (isSwitchDocument)
            RevisionGuard.ResetForDocument(revision.DocumentId, revision.Revision);
        else
            _ = RevisionGuard.TryAccept(revision, allowEqualRevision: true);
    }

    private void FailAllPendingRequests(Exception exception)
    {
        foreach (string key in _pendingRequests.Keys.ToArray())
        {
            if (_pendingRequests.TryRemove(key, out TaskCompletionSource<CommandWireResponseFrame>? tcs))
                tcs.TrySetException(exception);
        }
    }

    private void CompleteAllSubscriptions()
    {
        foreach (string key in _subscriptions.Keys.ToArray())
        {
            if (_subscriptions.TryRemove(key, out YukioriEventSubscription? sub))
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
        int bufferCapacity)
    {
        _client = client;
        SubscriptionId = subscriptionId;
        SnapshotResyncRequired = snapshotResyncRequired;
        LatestSequence = latestSequence;
        OldestRetainedSequence = oldestRetainedSequence;
        ReplayedEvents = replayedEvents;
        _filterLateRevisions = filterLateRevisions;
        _channel = Channel.CreateBounded<YukioriEventNotification>(new BoundedChannelOptions(bufferCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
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

        _channel.Writer.TryWrite(new YukioriEventNotification(
            SubscriptionId,
            IsResyncRequired: false,
            Event: evt));
    }

    internal void PushResync(string reason, long? latestSequence, long? oldestRetainedSequence)
    {
        _channel.Writer.TryWrite(new YukioriEventNotification(
            SubscriptionId,
            IsResyncRequired: true,
            Event: null,
            ResyncReason: reason,
            LatestSequence: latestSequence,
            OldestRetainedSequence: oldestRetainedSequence));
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
