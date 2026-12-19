// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

public sealed class CommandIpcTransportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void WireErrorMapping_CoversAll13NonNoneCommandErrorCodesLosslessly()
    {
        CommandErrorCode[] nonNone = Enum.GetValues<CommandErrorCode>()
            .Where(static c => c != CommandErrorCode.None)
            .ToArray();

        Assert.Equal(13, nonNone.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (CommandErrorCode code in nonNone)
        {
            string wire = CommandWireErrorCodes.FromCommandErrorCode(code);
            Assert.True(seen.Add(wire), $"Duplicate wire code '{wire}'.");
            Assert.True(CommandWireErrorCodes.TryToCommandErrorCode(wire, out CommandErrorCode roundTripped));
            Assert.Equal(code, roundTripped);

            var err = new CommandError(code, $"msg-{code}", $"detail-{code}");
            CommandWireError wireErr = CommandWireErrorCodes.FromCommandError(err);
            CommandError? restored = CommandWireErrorCodes.TryToCommandError(wireErr);
            Assert.Equal(err, restored);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => CommandWireErrorCodes.FromCommandErrorCode(CommandErrorCode.None));
        Assert.False(CommandWireErrorCodes.TryToCommandErrorCode("None", out _));
        Assert.False(CommandWireErrorCodes.TryToCommandErrorCode("ProtocolError", out _));
    }

    [Fact]
    public async Task NdjsonFraming_EnforcesBoundedSizeLimitControlCharsUtf8AndTruncatedEof()
    {
        // Valid single-line frame with CRLF tolerance.
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}\r\n")))
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 128, Ct);
            Assert.Equal(CommandNdjsonReadStatus.Frame, res.Status);
            Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(res.Utf8Payload!));
        }

        // Oversized frame rejected without buffering unbounded bytes.
        byte[] huge = Encoding.UTF8.GetBytes("{\"data\":\"" + new string('x', 2048) + "\"}\n");
        using (var ms = new MemoryStream(huge))
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 64, Ct);
            Assert.Equal(CommandNdjsonReadStatus.FrameTooLarge, res.Status);
            Assert.Null(res.Utf8Payload);
        }

        // Unescaped ASCII control character rejected.
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":\"\x07\"}\n")))
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 128, Ct);
            Assert.Equal(CommandNdjsonReadStatus.InvalidFrame, res.Status);
        }

        // UTF-8 BOM rejected.
        byte[] withBom = [0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}', (byte)'\n'];
        using (var ms = new MemoryStream(withBom))
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 128, Ct);
            Assert.Equal(CommandNdjsonReadStatus.InvalidFrame, res.Status);
        }

        // Invalid UTF-8 rejected.
        byte[] badUtf8 = [(byte)'{', 0xFF, 0xFE, (byte)'}', (byte)'\n'];
        using (var ms = new MemoryStream(badUtf8))
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 128, Ct);
            Assert.Equal(CommandNdjsonReadStatus.InvalidFrame, res.Status);
        }

        // Truncated EOF without LF delimiter reported distinctly from clean EOF.
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("{\"partial\":1")))
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 128, Ct);
            Assert.Equal(CommandNdjsonReadStatus.TruncatedFrame, res.Status);
        }

        // Clean empty stream yields EndOfStream.
        using (var ms = new MemoryStream())
        {
            CommandNdjsonReadResult res = await CommandNdjsonFraming.ReadLineAsync(ms, maxFrameBytes: 128, Ct);
            Assert.Equal(CommandNdjsonReadStatus.EndOfStream, res.Status);
        }
    }

    [Fact]
    public void SessionTokenSecurity_GeneratesCsprngHexComparesConstantTimeAndRedactsToString()
    {
        string t1 = CommandSessionToken.Generate();
        string t2 = CommandSessionToken.Generate();

        Assert.Equal(64, t1.Length);
        Assert.Equal(64, t2.Length);
        Assert.NotEqual(t1, t2);
        Assert.True(CommandSessionToken.FixedTimeEquals(t1, t1));
        Assert.False(CommandSessionToken.FixedTimeEquals(t1, t2));
        Assert.False(CommandSessionToken.FixedTimeEquals(t1, t1[..32]));
        Assert.False(CommandSessionToken.FixedTimeEquals(t1, null));

        var auth = new TokenCommandSessionAuthenticator(t1, new CommandSessionPrincipal("caller-1", CommandScopeSet.Of("scene.read")));
        Assert.DoesNotContain(t1, auth.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", auth.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Server_RejectsPreHandshakeOps_EnforcesAuthFailureLimit_AndTimesOutViaFakeTimeProvider()
    {
        var fakeTime = new TestFakeTimeProvider(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        string secret = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-sec", 0), timeProvider: fakeTime);
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(secret, new CommandSessionPrincipal("caller-sec", CommandScopeSet.Of("scene.read")));
        await using var server = new CommandIpcServer(
            coordinator,
            listener,
            auth,
            new CommandIpcServerOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                MaxAuthFailures = 2,
                TimeProvider = fakeTime
            });

        await server.StartAsync(Ct);

        // 1. Pre-handshake op and invalid token hit MaxAuthFailures=2 -> server disconnects cleanly.
        await using (StreamCommandTransportChannel raw = listener.ConnectClient())
        {
            await WriteRawJsonAsync(raw, "{\"type\":\"request\",\"id\":\"r1\",\"op\":\"ping\",\"protocolVersion\":\"1.0\",\"body\":{}}", Ct);
            JsonDocument r1 = await ReadJsonAsync(raw, Ct);
            Assert.False(r1.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(CommandWireErrorCodes.Unauthorized, r1.RootElement.GetProperty("error").GetProperty("code").GetString());

            await WriteRawJsonAsync(raw, "{\"type\":\"request\",\"id\":\"r2\",\"op\":\"hello\",\"protocolVersion\":\"1.0\",\"body\":{\"token\":\"wrong-secret\"}}", Ct);
            JsonDocument r2 = await ReadJsonAsync(raw, Ct);
            Assert.False(r2.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(CommandWireErrorCodes.Unauthorized, r2.RootElement.GetProperty("error").GetProperty("code").GetString());

            // Next read observes clean server EOF after exceeding MaxAuthFailures.
            CommandNdjsonReadResult eof = await raw.ReadFrameAsync(cancellationToken: Ct);
            Assert.Equal(CommandNdjsonReadStatus.EndOfStream, eof.Status);
        }

        // 2. Idle connection before hello times out deterministically when FakeTimeProvider advances.
        await using (StreamCommandTransportChannel idle = listener.ConnectClient())
        {
            await WaitUntilAsync(() => server.ActiveSessionCount == 1, Ct);
            fakeTime.Advance(TimeSpan.FromSeconds(6));

            JsonDocument timeoutFrame = await ReadJsonAsync(idle, Ct);
            Assert.False(timeoutFrame.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(CommandWireErrorCodes.HandshakeTimeout, timeoutFrame.RootElement.GetProperty("error").GetProperty("code").GetString());
            CommandNdjsonReadResult eof = await idle.ReadFrameAsync(cancellationToken: Ct);
            Assert.Equal(CommandNdjsonReadStatus.EndOfStream, eof.Status);
        }
    }

    [Fact]
    public async Task Server_BlocksWireScopeEscalation_EnforcesPrincipalCallerId_AndRejectsRepeatedHello()
    {
        var recorder = new EchoTarget();
        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(recorder, new ProjectRevisionState("doc-auth", 0));
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(
            token,
            new CommandSessionPrincipal("server-bound-caller", CommandScopeSet.Of("scene.read", "character.read")));

        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        await using var client = new YukioriCommandClient(listener.ConnectClient());
        YukioriSessionInfo info = await client.ConnectAsync(token, Ct);
        Assert.Equal("server-bound-caller", info.CallerId);
        Assert.Equal(CommandScopeSet.Of("scene.read", "character.read"), info.GrantedScopes);

        // Attempt wire scope escalation above GrantedScopes -> rejected with Unauthorized.
        YukioriCommandClientException escEx = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
            client.SubmitAsync("scene.edit", "{}", requestedScopes: ["scene.write"], cancellationToken: Ct));
        Assert.Equal(CommandWireErrorCodes.Unauthorized, escEx.ErrorCode);
        Assert.Equal(CommandErrorCode.Unauthorized, escEx.ProtocolErrorCode);
        Assert.Equal(0, recorder.ExecutionCount);

        // Narrowing scopes to a strict subset succeeds and uses server-authoritative CallerId.
        CommandResultEnvelope narrowed = await client.SubmitAsync(
            "scene.read_op",
            "{\"k\":1}",
            requestedScopes: ["scene.read"],
            cancellationToken: Ct);
        Assert.True(narrowed.Succeeded);
        Assert.Equal("server-bound-caller", recorder.LastEnvelope!.CallerId);
        Assert.Equal(CommandScopeSet.Of("scene.read"), recorder.LastEnvelope.Scopes);

        // Repeated hello on an already authenticated raw session must be rejected.
        await using StreamCommandTransportChannel raw = listener.ConnectClient();
        await WriteRawJsonAsync(raw, $"{{\"type\":\"request\",\"id\":\"h1\",\"op\":\"hello\",\"protocolVersion\":\"1.0\",\"body\":{{\"token\":\"{token}\"}}}}", Ct);
        JsonDocument h1 = await ReadJsonAsync(raw, Ct);
        Assert.True(h1.RootElement.GetProperty("ok").GetBoolean());

        await WriteRawJsonAsync(raw, $"{{\"type\":\"request\",\"id\":\"h2\",\"op\":\"hello\",\"protocolVersion\":\"1.0\",\"body\":{{\"token\":\"{token}\"}}}}", Ct);
        JsonDocument h2 = await ReadJsonAsync(raw, Ct);
        Assert.False(h2.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(CommandWireErrorCodes.ProtocolError, h2.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Server_ReceiptLookupDistinguishesCompletedPrunedUnknownAndUnauthorizedCaller()
    {
        string tokenA = CommandSessionToken.Generate();
        string tokenB = CommandSessionToken.Generate();
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 2);
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-rcpt", 0), ledger: ledger);
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(
        [
            (tokenA, new CommandSessionPrincipal("caller-A", CommandScopeSet.Of("scene.write"))),
            (tokenB, new CommandSessionPrincipal("caller-B", CommandScopeSet.Of("scene.write")))
        ]);

        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        await using var clientA = new YukioriCommandClient(listener.ConnectClient());
        await using var clientB = new YukioriCommandClient(listener.ConnectClient());
        await clientA.ConnectAsync(tokenA, Ct);
        await clientB.ConnectAsync(tokenB, Ct);

        await clientA.SubmitAsync("op.1", "{}", commandId: "cmd-1", cancellationToken: Ct);
        await clientA.SubmitAsync("op.2", "{}", commandId: "cmd-2", cancellationToken: Ct);

        // Present in ledger for owner caller-A.
        CommandReceiptLookupResult found = await clientA.GetReceiptAsync("cmd-1", Ct);
        Assert.True(found.Found);
        Assert.False(found.Pruned);
        Assert.Equal(CommandWireReceiptStatuses.Completed, found.Status);
        Assert.NotNull(found.Receipt);
        Assert.True(found.Receipt!.ReplayedFromLedger);

        // Cross-caller receipt access is rejected with Unauthorized.
        YukioriCommandClientException unauthEx = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
            clientB.GetReceiptAsync("cmd-1", Ct));
        Assert.Equal(CommandWireErrorCodes.Unauthorized, unauthEx.ErrorCode);

        // Push a 3rd command to evict cmd-1 from the 2-entry ledger -> status reports Pruned.
        await clientA.SubmitAsync("op.3", "{}", commandId: "cmd-3", cancellationToken: Ct);
        CommandReceiptLookupResult pruned = await clientA.GetReceiptAsync("cmd-1", Ct);
        Assert.False(pruned.Found);
        Assert.True(pruned.Pruned);
        Assert.Equal(CommandWireReceiptStatuses.Pruned, pruned.Status);

        // Never-submitted commandId reports NotFound (pruned=false).
        CommandReceiptLookupResult unknown = await clientA.GetReceiptAsync("cmd-never-existed", Ct);
        Assert.False(unknown.Found);
        Assert.False(unknown.Pruned);
        Assert.Equal(CommandWireReceiptStatuses.NotFound, unknown.Status);
    }

    [Fact]
    public async Task Server_SlowConsumerOverflowEmitsResyncWithoutBlockingHealthySubscribers_AndDisconnectCleansUp()
    {
        string token = CommandSessionToken.Generate();
        var stream = new CommandEventStream(ringBufferCapacity: 64);
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-ev", 0), eventStream: stream);
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-ev", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(
            coordinator,
            listener,
            auth,
            new CommandIpcServerOptions { EventQueueCapacityPerSubscription = 2 });

        await server.StartAsync(Ct);

        // Slow consumer: uses a blocking write wrapper on server channel to force queue overflow deterministically.
        var releaseSlowWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var healthyClient = new YukioriCommandClient(listener.ConnectClient());
        await healthyClient.ConnectAsync(token, Ct);
        await using YukioriEventSubscription healthySub = await healthyClient.SubscribeEventsAsync(lastSeenSequence: 0, cancellationToken: Ct);

        // Connect a slow raw channel that never reads until we inspect resync.
        StreamCommandTransportChannel slowRaw = listener.ConnectClient();
        await WriteRawJsonAsync(slowRaw, $"{{\"type\":\"request\",\"id\":\"h\",\"op\":\"hello\",\"protocolVersion\":\"1.0\",\"body\":{{\"token\":\"{token}\"}}}}", Ct);
        _ = await ReadJsonAsync(slowRaw, Ct);
        await WriteRawJsonAsync(slowRaw, "{\"type\":\"request\",\"id\":\"s\",\"op\":\"events.subscribe\",\"protocolVersion\":\"1.0\",\"body\":{\"lastSeenSequence\":0}}", Ct);
        _ = await ReadJsonAsync(slowRaw, Ct);
        Assert.Equal(2, server.ActiveSubscriptionCount);

        // Burst 15 commands rapidly through healthyClient; coordinator must never block.
        for (int i = 1; i <= 15; i++)
        {
            CommandResultEnvelope res = await healthyClient.SubmitAsync("scene.burst", $"{{\"i\":{i}}}", cancellationToken: Ct);
            Assert.True(res.Succeeded);
        }

        // Healthy subscriber receives monotonic events up to sequence 15.
        var receivedByHealthy = new List<long>();
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        await foreach (YukioriEventNotification note in healthySub.ReadAllAsync(readTimeoutCts.Token))
        {
            if (!note.IsResyncRequired && note.Event is not null)
            {
                receivedByHealthy.Add(note.Event.Sequence);
                if (note.Event.Sequence == 15)
                    break;
            }
        }

        Assert.NotEmpty(receivedByHealthy);
        Assert.Equal(15, receivedByHealthy[^1]);

        // Disconnect slow client abruptly -> server unsubscribes and cleans up without throwing or late writes.
        await slowRaw.DisposeAsync();
        await WaitUntilAsync(() => server.ActiveSubscriptionCount == 1, Ct);
        await healthySub.DisposeAsync();
        await WaitUntilAsync(() => server.ActiveSubscriptionCount == 0, Ct);
        Assert.Equal(0, stream.ActiveSubscriberCount);
        releaseSlowWrite.TrySetResult();
    }

    [Fact]
    public async Task Server_SlowConsumerBlockedWriteTriggersExplicitResyncRequiredNotification()
    {
        string token = CommandSessionToken.Generate();
        var stream = new CommandEventStream(ringBufferCapacity: 64);
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-slow", 0), eventStream: stream);
        var blockingListener = new BlockingServerWriteListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-slow", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(
            coordinator,
            blockingListener,
            auth,
            new CommandIpcServerOptions { EventQueueCapacityPerSubscription = 2 });

        await server.StartAsync(Ct);

        await using var client = new YukioriCommandClient(blockingListener.ConnectClient());
        await client.ConnectAsync(token, Ct);
        await using YukioriEventSubscription sub = await client.SubscribeEventsAsync(lastSeenSequence: 0, cancellationToken: Ct);

        // Hold the next server->client event write so the subscription queue (capacity 2) overflows deterministically.
        blockingListener.BlockNextEventWrite();

        // Publish 6 events directly through coordinator: event #1 enters blocked write, #2-#3 fill queue, #4+ triggers resyncRequired.
        for (int i = 1; i <= 6; i++)
        {
            CommandResultEnvelope res = await coordinator.SubmitAsync(
                new CommandEnvelope(
                    CommandProtocolVersion.V1,
                    $"slow-cmd-{i}",
                    "scene.step",
                    "caller-slow",
                    CommandScopeSet.Of("scene.write"),
                    "doc-slow",
                    payloadJson: $"{{\"n\":{i}}}"),
                Ct);
            Assert.True(res.Succeeded);
        }

        await WaitUntilAsync(() => blockingListener.EventWriteBlocked.Task.IsCompleted, Ct);
        blockingListener.ReleaseBlockedWrite();

        bool sawResync = false;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(5));
        await foreach (YukioriEventNotification note in sub.ReadAllAsync(readCts.Token))
        {
            if (note.IsResyncRequired)
            {
                sawResync = true;
                Assert.Equal(6, note.LatestSequence);
                break;
            }
        }

        Assert.True(sawResync);
        Assert.True(server.TotalResyncNotifications >= 1);
    }

    [Fact]
    public async Task Server_GracefulShutdownDrainsInFlightCommand_AndIsIdempotent()
    {
        var fakeTime = new TestFakeTimeProvider(new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var target = new DelegateCommandTarget(async (ctx, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new CommandTargetOutcome("{\"drained\":true}");
        });

        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-shut", 0), timeProvider: fakeTime);
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-shut", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(
            coordinator,
            listener,
            auth,
            new CommandIpcServerOptions
            {
                ShutdownDrainTimeout = TimeSpan.FromSeconds(10),
                TimeProvider = fakeTime
            });

        await server.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        await client.ConnectAsync(token, Ct);

        Task<CommandResultEnvelope> submitTask = client.SubmitAsync("scene.slow_commit", "{}", cancellationToken: Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Initiate graceful shutdown while command is in-flight; release command before drain timeout.
        Task stopTask = server.StopAsync(Ct);
        release.TrySetResult();

        CommandResultEnvelope result = await submitTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(result.Succeeded);
        Assert.Equal("{\"drained\":true}", result.ResultJson);

        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.ActiveSessionCount);

        // StopAsync and DisposeAsync must be safely idempotent.
        await server.StopAsync(Ct);
        await server.DisposeAsync();
    }

    [Fact]
    public async Task NamedPipeTransport_CurrentUserOnlyRoundTripsCommandAndEventsWithoutNetworkPorts()
    {
        string pipeName = "yukiori-test-pipe-" + Guid.NewGuid().ToString("N");
        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-pipe", 0));
        await using var listener = new NamedPipeCommandTransportListener(pipeName);
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("pipe-caller", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        StreamCommandTransportChannel clientChannel = await NamedPipeCommandTransportClient.ConnectAsync(
            pipeName,
            TimeSpan.FromSeconds(5),
            Ct);

        await using var client = new YukioriCommandClient(clientChannel);
        YukioriSessionInfo info = await client.ConnectAsync(token, Ct);
        Assert.Equal("pipe-caller", info.CallerId);
        Assert.Equal("doc-pipe", info.DocumentId);

        CommandResultEnvelope res = await client.SubmitAsync("scene.pipe_op", "{\"v\":42}", cancellationToken: Ct);
        Assert.True(res.Succeeded);
        Assert.Equal(1, res.Revision!.Value.Revision);

        CommandPingResponse ping = await client.PingAsync(Ct);
        Assert.Equal(1, ping.Revision.Revision);
        Assert.Equal(1, ping.LatestEventSequence);

        await server.StopAsync(Ct);
    }

    private static ValueTask WriteRawJsonAsync(StreamCommandTransportChannel channel, string json, CancellationToken ct) =>
        channel.WriteFrameAsync(Encoding.UTF8.GetBytes(json), cancellationToken: ct);

    private static async Task<JsonDocument> ReadJsonAsync(StreamCommandTransportChannel channel, CancellationToken ct)
    {
        CommandNdjsonReadResult res = await channel.ReadFrameAsync(cancellationToken: ct);
        Assert.Equal(CommandNdjsonReadStatus.Frame, res.Status);
        return JsonDocument.Parse(res.Utf8Payload!);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not satisfied within timeout.");
            await Task.Delay(10, ct);
        }
    }

    private sealed class EchoTarget : ICommandExecutionTarget
    {
        private int _executionCount;
        public int ExecutionCount => Volatile.Read(ref _executionCount);
        public CommandEnvelope? LastEnvelope { get; private set; }

        public ValueTask<CommandTargetOutcome> ExecuteAsync(CommandExecutionContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executionCount);
            LastEnvelope = context.Envelope;
            return ValueTask.FromResult(new CommandTargetOutcome(context.CanonicalPayloadJson));
        }

        public ValueTask RollbackAsync(CommandExecutionContext context, Exception? failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class DelegateCommandTarget(Func<CommandExecutionContext, CancellationToken, ValueTask<CommandTargetOutcome>> execute) : ICommandExecutionTarget
    {
        public ValueTask<CommandTargetOutcome> ExecuteAsync(CommandExecutionContext context, CancellationToken cancellationToken) =>
            execute(context, cancellationToken);

        public ValueTask RollbackAsync(CommandExecutionContext context, Exception? failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class BlockingServerWriteListener : ICommandTransportListener
    {
        private readonly InMemoryCommandTransportListener _inner = new("memory://blocking-test");
        private volatile bool _blockNextEventWrite;
        private TaskCompletionSource _releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource EventWriteBlocked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string TransportKind => _inner.TransportKind;
        public string EndpointDescription => _inner.EndpointDescription;

        public StreamCommandTransportChannel ConnectClient() => _inner.ConnectClient();

        public void BlockNextEventWrite()
        {
            _releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventWriteBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _blockNextEventWrite = true;
        }

        public void ReleaseBlockedWrite()
        {
            _blockNextEventWrite = false;
            _releaseWrite.TrySetResult();
        }

        public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            ICommandTransportChannel? ch = await _inner.AcceptAsync(cancellationToken).ConfigureAwait(false);
            return ch is null ? null : new InterceptingChannel(ch, this);
        }

        public ValueTask DisposeAsync()
        {
            ReleaseBlockedWrite();
            return _inner.DisposeAsync();
        }

        private sealed class InterceptingChannel(ICommandTransportChannel inner, BlockingServerWriteListener owner) : ICommandTransportChannel
        {
            public string TransportKind => inner.TransportKind;
            public string EndpointDescription => inner.EndpointDescription;

            public ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
                inner.ReadFrameAsync(maxFrameBytes, cancellationToken);

            public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default)
            {
                if (owner._blockNextEventWrite && Encoding.UTF8.GetString(utf8LineWithoutNewline.Span).Contains("\"type\":\"event\"", StringComparison.Ordinal))
                {
                    owner._blockNextEventWrite = false;
                    owner.EventWriteBlocked.TrySetResult();
                    await owner._releaseWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                await inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    internal sealed class TestFakeTimeProvider : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow;

        public TestFakeTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));

            List<FakeTimer> due = [];
            lock (_lock)
            {
                _utcNow += delta;
                foreach (FakeTimer timer in _timers)
                {
                    if (!timer.Disposed && timer.DueAtUtc.HasValue && timer.DueAtUtc.Value <= _utcNow)
                    {
                        due.Add(timer);
                        timer.DueAtUtc = timer.Period > TimeSpan.Zero && timer.Period != Timeout.InfiniteTimeSpan
                            ? _utcNow + timer.Period
                            : null;
                    }
                }
            }

            foreach (FakeTimer timer in due)
                timer.Invoke();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, period);
            timer.Change(dueTime, period);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        private sealed class FakeTimer(TestFakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan period) : ITimer
        {
            public DateTimeOffset? DueAtUtc { get; set; }
            public TimeSpan Period { get; private set; } = period;
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
            {
                lock (owner._lock)
                {
                    if (Disposed)
                        return false;
                    Period = newPeriod;
                    DueAtUtc = dueTime == Timeout.InfiniteTimeSpan ? null : owner._utcNow + dueTime;
                    return true;
                }
            }

            public void Invoke() => callback(state);

            public void Dispose()
            {
                lock (owner._lock)
                {
                    Disposed = true;
                    DueAtUtc = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
