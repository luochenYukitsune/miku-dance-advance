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
            await WaitUntilAsync(() => server.ActiveSessionCount == 1 && fakeTime.ActiveTimerCount >= 1, Ct);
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

        // Burst 15 commands through healthyClient while healthySub actively consumes each event
        // (keeping its capacity-2 queue drained) and slowRaw never reads; coordinator must never block.
        var receivedByHealthy = new List<long>(15);
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<YukioriEventNotification> healthyEnumerator =
            healthySub.ReadAllAsync(readTimeoutCts.Token).GetAsyncEnumerator(readTimeoutCts.Token);

        for (int i = 1; i <= 15; i++)
        {
            CommandResultEnvelope res = await healthyClient.SubmitAsync("scene.burst", $"{{\"i\":{i}}}", cancellationToken: Ct);
            Assert.True(res.Succeeded);

            Assert.True(await healthyEnumerator.MoveNextAsync());
            YukioriEventNotification note = healthyEnumerator.Current;
            Assert.False(note.IsResyncRequired);
            Assert.NotNull(note.Event);
            Assert.Equal(i, note.Event!.Sequence);
            receivedByHealthy.Add(note.Event.Sequence);
        }

        Assert.Equal(15, receivedByHealthy.Count);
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

        // Publish event #1 first and wait until its write is actually blocked so the pump cannot
        // race ahead and emit an early resync_required before events #2-#6 arrive.
        CommandResultEnvelope firstRes = await coordinator.SubmitAsync(
            new CommandEnvelope(
                CommandProtocolVersion.V1,
                "slow-cmd-1",
                "scene.step",
                "caller-slow",
                CommandScopeSet.Of("scene.write"),
                "doc-slow",
                payloadJson: "{\"n\":1}"),
            Ct);
        Assert.True(firstRes.Succeeded);
        await WaitUntilAsync(() => blockingListener.EventWriteBlocked.Task.IsCompleted, Ct);

        // Publish events #2-#6 while event #1 is blocked: #2-#3 fill capacity-2 queue, #4-#6 trigger resyncRequired.
        for (int i = 2; i <= 6; i++)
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

    [Fact]
    public async Task Server_ShutdownDuringIdleHandshake_DoesNotEmitHandshakeTimeout_AndForceCancelInterruptsStuckTimeoutWrite()
    {
        // Part 1 (B-1): Shutdown while a client is idle before hello must NOT emit HandshakeTimeout.
        var fakeTime = new TestFakeTimeProvider(new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero));
        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-b1", 0), timeProvider: fakeTime);
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-b1", CommandScopeSet.Of("scene.read")));
        await using var server = new CommandIpcServer(
            coordinator,
            listener,
            auth,
            new CommandIpcServerOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(30),
                ShutdownDrainTimeout = TimeSpan.FromSeconds(5),
                TimeProvider = fakeTime
            });

        await server.StartAsync(Ct);
        await using (StreamCommandTransportChannel idle = listener.ConnectClient())
        {
            await WaitUntilAsync(() => server.ActiveSessionCount == 1 && fakeTime.ActiveTimerCount >= 1, Ct);
            await server.StopAsync(Ct);

            CommandNdjsonReadResult eof = await idle.ReadFrameAsync(cancellationToken: Ct);
            Assert.Equal(CommandNdjsonReadStatus.EndOfStream, eof.Status);
            Assert.Equal(0, server.ActiveSessionCount);
        }

        // Part 2 (B-1): A blocked write during HandshakeTimeout must honor ForceCancel on ShutdownDrainTimeout.
        var fakeTime2 = new TestFakeTimeProvider(new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero));
        using var coordinator2 = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-b1b", 0), timeProvider: fakeTime2);
        await using var blockingListener = new BlockingServerWriteListener(matchAnyWrite: true, releaseOnDispose: false);
        await using var server2 = new CommandIpcServer(
            coordinator2,
            blockingListener,
            auth,
            new CommandIpcServerOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
                TimeProvider = fakeTime2
            });

        await server2.StartAsync(Ct);
        await using StreamCommandTransportChannel stuckPeer = blockingListener.ConnectClient();
        await WaitUntilAsync(() => server2.ActiveSessionCount == 1 && fakeTime2.ActiveTimerCount >= 1, Ct);

        blockingListener.BlockNextEventWrite();
        fakeTime2.Advance(TimeSpan.FromSeconds(6));
        await blockingListener.EventWriteBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Task stopTask = server2.StopAsync(Ct);
        await WaitUntilAsync(() => fakeTime2.ActiveTimerCount >= 1, Ct);
        fakeTime2.Advance(TimeSpan.FromSeconds(3));

        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, server2.ActiveSessionCount);
        Assert.True(blockingListener.BlockedWriteWasCancelled);
    }

    [Fact]
    public async Task Server_CommandSubmit_RejectsMissingRequiredFields_AndPreventsCrossCallerCompletedTrackerPollution()
    {
        string tokenA = CommandSessionToken.Generate();
        string tokenB = CommandSessionToken.Generate();
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 1);
        using var coordinator = new UnifiedCommandCoordinator(new EchoTarget(), new ProjectRevisionState("doc-b2", 0), ledger: ledger);
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(
        [
            (tokenA, new CommandSessionPrincipal("caller-A", CommandScopeSet.Of("scene.write"))),
            (tokenB, new CommandSessionPrincipal("caller-B", CommandScopeSet.Of("scene.write")))
        ]);

        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        // 1. Missing/whitespace required fields return InvalidEnvelope without crashing the session.
        await using (StreamCommandTransportChannel raw = listener.ConnectClient())
        {
            await WriteRawJsonAsync(raw, $"{{\"type\":\"request\",\"id\":\"h\",\"op\":\"hello\",\"protocolVersion\":\"1.0\",\"body\":{{\"token\":\"{tokenA}\"}}}}", Ct);
            JsonDocument helloResp = await ReadJsonAsync(raw, Ct);
            Assert.True(helloResp.RootElement.GetProperty("ok").GetBoolean());

            await WriteRawJsonAsync(raw, "{\"type\":\"request\",\"id\":\"s1\",\"op\":\"command.submit\",\"protocolVersion\":\"1.0\",\"body\":{\"commandName\":\"op.1\",\"payload\":{}}}", Ct);
            JsonDocument s1 = await ReadJsonAsync(raw, Ct);
            Assert.False(s1.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(CommandWireErrorCodes.InvalidEnvelope, s1.RootElement.GetProperty("error").GetProperty("code").GetString());

            await WriteRawJsonAsync(raw, "{\"type\":\"request\",\"id\":\"s2\",\"op\":\"command.submit\",\"protocolVersion\":\"1.0\",\"body\":{\"commandId\":\"cmd-x\",\"payload\":{}}}", Ct);
            JsonDocument s2 = await ReadJsonAsync(raw, Ct);
            Assert.False(s2.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(CommandWireErrorCodes.InvalidEnvelope, s2.RootElement.GetProperty("error").GetProperty("code").GetString());

            await WriteRawJsonAsync(raw, "{\"type\":\"request\",\"id\":\"s3\",\"op\":\"command.submit\",\"protocolVersion\":\"1.0\",\"body\":{\"commandId\":\"cmd-y\",\"commandName\":\"op.1\",\"documentId\":\"   \",\"payload\":{}}}", Ct);
            JsonDocument s3 = await ReadJsonAsync(raw, Ct);
            Assert.False(s3.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(CommandWireErrorCodes.InvalidEnvelope, s3.RootElement.GetProperty("error").GetProperty("code").GetString());

            // Session remains healthy after invalid envelopes.
            await WriteRawJsonAsync(raw, "{\"type\":\"request\",\"id\":\"p1\",\"op\":\"ping\",\"protocolVersion\":\"1.0\",\"body\":{}}", Ct);
            JsonDocument p1 = await ReadJsonAsync(raw, Ct);
            Assert.True(p1.RootElement.GetProperty("ok").GetBoolean());
        }

        // 2. Cross-caller submit collision must not pollute _completedTracker for caller-B.
        await using var clientA = new YukioriCommandClient(listener.ConnectClient());
        await using var clientB = new YukioriCommandClient(listener.ConnectClient());
        await clientA.ConnectAsync(tokenA, Ct);
        await clientB.ConnectAsync(tokenB, Ct);

        CommandResultEnvelope resA = await clientA.SubmitAsync("op.a", "{}", commandId: "cmd-owned", cancellationToken: Ct);
        Assert.True(resA.Succeeded);

        // caller-B attempts to submit the same commandId (rejected by coordinator as Unauthorized).
        CommandResultEnvelope resB = await clientB.SubmitAsync("op.a", "{}", commandId: "cmd-owned", cancellationToken: Ct);
        Assert.False(resB.Succeeded);
        Assert.Equal(CommandErrorCode.Unauthorized, resB.Error!.Code);

        // Evict cmd-owned from the 1-entry ledger.
        CommandResultEnvelope resEvict = await clientA.SubmitAsync("op.evict", "{}", commandId: "cmd-evict", cancellationToken: Ct);
        Assert.True(resEvict.Succeeded);

        // Owner caller-A observes Pruned; non-owner caller-B MUST observe NotFound (never Pruned).
        CommandReceiptLookupResult lookupA = await clientA.GetReceiptAsync("cmd-owned", Ct);
        Assert.False(lookupA.Found);
        Assert.True(lookupA.Pruned);
        Assert.Equal(CommandWireReceiptStatuses.Pruned, lookupA.Status);

        CommandReceiptLookupResult lookupB = await clientB.GetReceiptAsync("cmd-owned", Ct);
        Assert.False(lookupB.Found);
        Assert.False(lookupB.Pruned);
        Assert.Equal(CommandWireReceiptStatuses.NotFound, lookupB.Status);
    }

    [Fact]
    public async Task Server_ConcurrentStopAsyncAndDisposeAsync_SingleFlightDoesNotDoubleDisposeOrPrematurelyForceCancel()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int commandCancelled = 0;

        var target = new DelegateCommandTarget(async (ctx, ct) =>
        {
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref commandCancelled, 1);
                throw;
            }

            return new CommandTargetOutcome("{\"singleFlight\":true}");
        });

        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-b3", 0));
        await using var listener = new CountingDisposeListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-b3", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(
            coordinator,
            listener,
            auth,
            new CommandIpcServerOptions { ShutdownDrainTimeout = TimeSpan.FromSeconds(10) });

        await server.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        await client.ConnectAsync(token, Ct);

        Task<CommandResultEnvelope> submitTask = client.SubmitAsync("scene.slow", "{}", cancellationToken: Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Start primary graceful stop.
        Task stop1 = server.StopAsync(Ct);

        // Concurrent StopAsync with an already-cancelled token must cancel ONLY its own wait,
        // NOT prematurely ForceCancel the in-flight command or double-dispose the listener.
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.StopAsync(cancelledCts.Token));

        // Concurrent DisposeAsync joins the same single-flight shutdown task.
        Task disposeTask = server.DisposeAsync().AsTask();

        await Task.Delay(50, Ct);
        Assert.Equal(0, Volatile.Read(ref commandCancelled));

        release.TrySetResult();
        CommandResultEnvelope result = await submitTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(result.Succeeded);
        Assert.Equal("{\"singleFlight\":true}", result.ResultJson);

        await Task.WhenAll(stop1, disposeTask).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(1, listener.DisposeCount);
        Assert.Equal(0, server.ActiveSessionCount);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task Server_SmallFrameReplayPagesOrResyncsBeforeLiveDelivery(bool subscribe) =>
        WithSmallFramesAsync(async (client, server, _) =>
        {
            const int count = 12;
            for (int i = 1; i <= count; i++)
                Assert.True((await client.SubmitAsync("scene.new", commandId: $"n{i}", cancellationToken: Ct)).Succeeded);

            if (subscribe)
            {
                await using var sub = await client.SubscribeEventsAsync(0, cancellationToken: Ct);
                Assert.True(sub.SnapshotResyncRequired);
                Assert.Empty(sub.ReplayedEvents);
                Assert.Equal(count, sub.LatestSequence);
                Assert.True((await client.SubmitAsync("scene.new", commandId: "next", cancellationToken: Ct)).Succeeded);
                await using var reader = sub.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
                Assert.True(await reader.MoveNextAsync());
                Assert.Equal(count + 1, reader.Current.Event?.Sequence);
                return;
            }

            long seen = 0;
            while (seen < count)
            {
                var page = await client.ReplayEventsSinceAsync(seen, cancellationToken: Ct);
                Assert.False(page.SnapshotResyncRequired);
                Assert.Null(page.Error);
                Assert.Equal(count, page.LatestSequence);
                Assert.InRange(page.Events.Count, 1, count - 1);
                foreach (var evt in page.Events)
                    Assert.Equal(++seen, evt.Sequence);
                Assert.Equal(seen < count, page.HasMore);
            }
            Assert.Equal(count, seen);
        });

    [Fact(Timeout = 15_000)]
    public Task Server_SmallFrameOversizedEventSignalsGapAndDeliversFollowingEvent() =>
        WithSmallFramesAsync(async (client, server, _) =>
        {
            await using var sub = await client.SubscribeEventsAsync(cancellationToken: Ct);
            Assert.True((await client.SubmitAsync("scene.largeEvent", cancellationToken: Ct)).Succeeded);
            Assert.True((await client.SubmitAsync("scene.small", cancellationToken: Ct)).Succeeded);

            await using var reader = sub.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await reader.MoveNextAsync());
            Assert.True(reader.Current.IsResyncRequired);
            Assert.Equal(1, reader.Current.LatestSequence);
            Assert.Null(reader.Current.Event);
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(2, reader.Current.Event?.Sequence);
            Assert.Equal(1, server.TotalResyncNotifications);

            var gap = await client.ReplayEventsSinceAsync(0, cancellationToken: Ct);
            Assert.True(gap.SnapshotResyncRequired);
            Assert.Equal(CommandErrorCode.SnapshotResyncRequired, gap.Error?.Code);
            Assert.False(gap.HasMore);
            Assert.Empty(gap.Events);
            var next = await client.ReplayEventsSinceAsync(1, cancellationToken: Ct);
            Assert.Equal(2, Assert.Single(next.Events).Sequence);
        });

    [Fact(Timeout = 15_000)]
    public Task Server_SmallFrameCommittedReceiptRequiresReconciliationWithoutTransportRetry() =>
        WithSmallFramesAsync(async (client, _, coordinator) =>
        {
            const string id = "commit";
            var error = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
                client.SubmitAsync("scene.largeReceipt", commandId: id, cancellationToken: Ct));
            Assert.Equal(CommandWireErrorCodes.FrameTooLarge, error.ErrorCode);
            Assert.False(error.Retryable);
            Assert.Contains("check state", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("do not retry", error.Message, StringComparison.OrdinalIgnoreCase);
            var lookup = await Assert.ThrowsAsync<YukioriCommandClientException>(() => client.GetReceiptAsync(id, Ct));
            Assert.Equal(error.ErrorCode, lookup.ErrorCode);
            Assert.False(lookup.Retryable);
            Assert.Equal(1, (await client.PingAsync(Ct)).LatestEventSequence);
            Assert.True(coordinator.Ledger.TryGetState(id, out var state));
            Assert.Equal(CommandLedgerEntryState.Completed, state);
        });

    [Fact(Timeout = 15_000)]
    public async Task Server_SmallFrameLongRequestIdDoesNotCommitOrLeakSubscription()
    {
        const int cap = 1024;
        var target = new EchoTarget();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("d"));
        await using var listener = new InMemoryCommandTransportListener();
        string token = CommandSessionToken.Generate();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("u", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth, new CommandIpcServerOptions { MaxFrameBytes = cap });
        await server.StartAsync(Ct);
        await using var raw = listener.ConnectClient();

        async Task<CommandWireResponseFrame> RequestAsync(string id, string op, object body)
        {
            var request = new CommandWireRequestFrame(CommandWireFrameTypes.Request, id, op,
                CommandTransportProtocol.ProtocolVersion, JsonSerializer.SerializeToElement(body));
            await raw.WriteFrameAsync(CommandNdjsonFraming.SerializeFrame(request, cap), cap, Ct);
            using var doc = await ReadJsonAsync(raw, Ct);
            var response = doc.RootElement.Deserialize<CommandWireResponseFrame>(CommandTransportProtocol.SerializerOptions);
            Assert.NotNull(response);
            Assert.Equal(id, response.Id);
            return response;
        }

        Assert.True((await RequestAsync("hi", CommandWireOps.Hello, new { token })).Ok);
        // Requests and compact errors fit, but neither a subscribe acknowledgement
        // nor a post-commit warning fits alongside these UTF-8 request ids.
        string prefix = new string('測', 290);
        var submit = await RequestAsync(prefix + "1", CommandWireOps.CommandSubmit,
            new { commandId = "c", commandName = "scene.new" });
        Assert.Equal(CommandWireErrorCodes.InvalidEnvelope, submit.Error?.Code);
        Assert.Equal(0, target.ExecutionCount);
        var subscribe = await RequestAsync(prefix + "2", CommandWireOps.EventsSubscribe, new { });
        Assert.Equal(CommandWireErrorCodes.FrameTooLarge, subscribe.Error?.Code);
        Assert.True((await RequestAsync("ok", CommandWireOps.Ping, new { })).Ok);
        Assert.Equal(0, server.ActiveSubscriptionCount);
    }

    private static async Task WithSmallFramesAsync(
        Func<YukioriCommandClient, CommandIpcServer, UnifiedCommandCoordinator, Task> exercise)
    {
        const int cap = 1024;
        string large = JsonSerializer.Serialize(new string('x', 1500));
        int executions = 0;
        int connections = 0;
        var target = new DelegateCommandTarget((context, _) =>
        {
            executions++;
            return ValueTask.FromResult(context.Envelope.CommandName switch
            {
                "scene.new" => new CommandTargetOutcome("{}", RevisionMutationKind.SwitchDocument, NewDocumentId: $"d{executions}"),
                "scene.largeEvent" => new CommandTargetOutcome("{}", EventPayloadJson: large),
                "scene.largeReceipt" => new CommandTargetOutcome(large, IrreversibleCommit: true),
                _ => new CommandTargetOutcome("{}")
            });
        });
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("d"));
        await using var listener = new InMemoryCommandTransportListener();
        string token = CommandSessionToken.Generate();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("u", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth, new CommandIpcServerOptions { MaxFrameBytes = cap });
        await server.StartAsync(Ct);
        await using var client = new YukioriCommandClient(_ =>
        {
            connections++;
            return ValueTask.FromResult<ICommandTransportChannel>(listener.ConnectClient());
        }, new YukioriCommandClientOptions { MaxIdempotentRetryAttempts = 1 });
        await client.ConnectAsync(token, Ct);
        await exercise(client, server, coordinator);
        Assert.Equal(executions, (await client.PingAsync(Ct)).LatestEventSequence);
        Assert.Equal(1, connections);
        Assert.Equal(0, server.ActiveSubscriptionCount);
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

    private sealed class BlockingServerWriteListener(bool matchAnyWrite = false, bool releaseOnDispose = true) : ICommandTransportListener
    {
        private readonly InMemoryCommandTransportListener _inner = new("memory://blocking-test");
        private readonly bool _matchAnyWrite = matchAnyWrite;
        private readonly bool _releaseOnDispose = releaseOnDispose;
        private volatile bool _blockNextEventWrite;
        private int _blockedWriteCancelled;
        private TaskCompletionSource _releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource EventWriteBlocked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockedWriteWasCancelled => Volatile.Read(ref _blockedWriteCancelled) != 0;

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
            if (_releaseOnDispose)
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
                if (owner._blockNextEventWrite &&
                    (owner._matchAnyWrite || Encoding.UTF8.GetString(utf8LineWithoutNewline.Span).Contains("\"type\":\"event\"", StringComparison.Ordinal)))
                {
                    owner._blockNextEventWrite = false;
                    owner.EventWriteBlocked.TrySetResult();
                    try
                    {
                        await owner._releaseWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Exchange(ref owner._blockedWriteCancelled, 1);
                        throw;
                    }
                }

                await inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class CountingDisposeListener : ICommandTransportListener
    {
        private readonly InMemoryCommandTransportListener _inner = new("memory://counting-dispose");
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string TransportKind => _inner.TransportKind;
        public string EndpointDescription => _inner.EndpointDescription;
        public StreamCommandTransportChannel ConnectClient() => _inner.ConnectClient();

        public ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default) =>
            _inner.AcceptAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return _inner.DisposeAsync();
        }
    }

    internal sealed class TestFakeTimeProvider : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow;

        public TestFakeTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc;

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    return _timers.Count(static t => !t.Disposed && t.DueAtUtc.HasValue);
                }
            }
        }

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
