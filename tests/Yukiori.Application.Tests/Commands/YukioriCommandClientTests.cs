// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

public sealed class YukioriCommandClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Client_IdempotentRetryReusesCommandIdAcrossTransportDropAndExecutesTargetOnce()
    {
        int executions = 0;
        var target = new DelegateTarget((ctx, _) =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.FromResult(new CommandTargetOutcome($"{{\"cmd\":\"{ctx.Envelope.CommandId}\"}}"));
        });

        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-retry", 0));
        await using var listener = new DropAfterFirstSubmitResponseListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("retry-caller", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        await using var client = new YukioriCommandClient(
            _ => ValueTask.FromResult<ICommandTransportChannel>(listener.ConnectClient()),
            new YukioriCommandClientOptions
            {
                MaxIdempotentRetryAttempts = 2
            });

        await client.ConnectAsync(token, Ct);
        CommandResultEnvelope result = await client.SubmitAsync("scene.retry_op", "{\"x\":1}", cancellationToken: Ct);

        Assert.True(result.Succeeded);
        Assert.True(result.ReplayedFromLedger);
        Assert.Equal(1, Volatile.Read(ref executions));
        Assert.Equal(1, result.Revision!.Value.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostNewSceneReceiptIsHistoricalEvenAfterReconnect(bool expireWindow)
    {
        var target = new DelegateTarget((ctx, _) => ValueTask.FromResult(new CommandTargetOutcome(
            "{}", MutationKind: RevisionMutationKind.SwitchDocument, NewDocumentId: ctx.Envelope.CommandId)));
        var rights = CommandScopeSet.Of("scene.write");
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("start"),
            new CommandIdempotencyLedger(expireWindow ? 1 : 3));
        await using var listener = new DropAfterFirstSubmitResponseListener();
        string token = CommandSessionToken.Generate();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller", rights));
        await using var server = new CommandIpcServer(coordinator, listener, auth,
            new CommandIpcServerOptions { TrackedCompletedCommandCapacity = 1 });
        await server.StartAsync(Ct);
        int connections = 0;
        await using var client = new YukioriCommandClient(async ct =>
        {
            if (++connections == 2)
            {
                foreach (string id in new[] { "B", "C" })
                {
                    var next = await coordinator.SubmitAsync(
                        new CommandEnvelope(CommandProtocolVersion.V1, id, "scene.new", "caller", rights), ct);
                    Assert.True(next.Succeeded);
                }
            }
            return listener.ConnectClient();
        }, new YukioriCommandClientOptions { MaxIdempotentRetryAttempts = 1 });

        await client.ConnectAsync(token, Ct);
        // Fill the receipt and retired-id queues before losing the response. In both
        // cases the recovery window rotates, but a retained A must still be replayed.
        for (int i = 0; i < coordinator.Ledger.MaxCompletedEntries + 1; i++)
        {
            string id = $"prior-{i}";
            var lease = coordinator.Ledger.Acquire(id, id, "caller", rights);
            coordinator.Ledger.Complete(id, lease.LeaseId, CommandResultEnvelope.Failure(
                CommandProtocolVersion.V1, id, new CommandError(CommandErrorCode.Cancelled, "Fixture"),
                coordinator.RevisionState.Current, DateTimeOffset.UtcNow));
        }
        var reply = await client.NewSceneAsync(new CommandCallOptions("A"), Ct);
        if (expireWindow)
        {
            Assert.False(reply.Succeeded);
            Assert.Equal(CommandErrorCode.SnapshotResyncRequired, reply.Error!.Code);
        }
        else
        {
            Assert.True(reply.ReplayedFromLedger);
            Assert.Equal(new ProjectRevision("A", 0), reply.Revision);
        }
        Assert.Equal(2, connections);
        Assert.Equal(3, coordinator.EventStream.LatestSequence);
        Assert.Equal(new ProjectRevision("C", 0), coordinator.RevisionState.Current);
        Assert.Equal(coordinator.RevisionState.Current, client.RevisionGuard.LastApplied);
    }

    [Fact]
    public async Task LocalQueueOverflowReportsMissingSwitchInsteadOfSilentlySkippingIt()
    {
        using var coordinator = new UnifiedCommandCoordinator(
            new DelegateTarget((_, _) => ValueTask.FromResult(new CommandTargetOutcome("{}"))),
            new ProjectRevisionState("A"));
        await using var listener = new InMemoryCommandTransportListener();
        string token = CommandSessionToken.Generate();
        var auth = new TokenCommandSessionAuthenticator(token,
            new CommandSessionPrincipal("observer", CommandScopeSet.Of("scene.read")));
        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient(),
            new YukioriCommandClientOptions { ClientEventBufferCapacity = 1 });
        await client.ConnectAsync(token, Ct);
        await using var sub = await client.SubscribeEventsAsync(cancellationToken: Ct);
        var switched = coordinator.RevisionState.SwitchDocument("B");
        coordinator.EventStream.Publish("new", "scene.new", switched, RevisionMutationKind.SwitchDocument, "{}", DateTimeOffset.UtcNow);
        var edited = coordinator.RevisionState.Advance();
        coordinator.EventStream.Publish("add", "character.add", edited, RevisionMutationKind.Apply, "{}", DateTimeOffset.UtcNow);
        await WaitUntilAsync(() => client.RevisionGuard.LastApplied == edited, Ct);
        // The same read loop can only deliver this barrier after enqueueing the edit.
        await client.PingAsync(Ct);
        await using var notes = sub.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await notes.MoveNextAsync());
        Assert.True(notes.Current.IsResyncRequired);
        Assert.Equal(2, notes.Current.LatestSequence);
        Assert.Null(notes.Current.Event);
        Assert.Equal(2, (await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events.Count);
    }

    [Fact]
    public async Task Client_EventSubscriptionLateResponseGuardFiltersStaleAndDuplicateRevisionsAndResetsOnDocumentSwitch()
    {
        (StreamCommandTransportChannel clientCh, StreamCommandTransportChannel serverCh) = InMemoryCommandTransportListener.CreateConnectedPair();
        await using var _ = serverCh;

        // Minimal deterministic mock server over in-memory pair to inject out-of-order / duplicate revision pushes.
        Task serverTask = Task.Run(async () =>
        {
            // 1. Handle hello
            CommandNdjsonReadResult helloRaw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
            using JsonDocument helloDoc = JsonDocument.Parse(helloRaw.Utf8Payload!);
            string helloId = helloDoc.RootElement.GetProperty("id").GetString()!;
            await WriteJsonAsync(serverCh, new
            {
                type = "response",
                id = helloId,
                ok = true,
                body = new
                {
                    sessionId = "s-mock",
                    protocolVersion = "1.0",
                    callerId = "c-mock",
                    grantedScopes = new[] { "scene.read" },
                    documentId = "doc-1",
                    revision = 0,
                    latestEventSequence = 0
                }
            }, Ct);

            // 2. Handle events.subscribe
            CommandNdjsonReadResult subRaw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
            using JsonDocument subDoc = JsonDocument.Parse(subRaw.Utf8Payload!);
            string subReqId = subDoc.RootElement.GetProperty("id").GetString()!;
            await WriteJsonAsync(serverCh, new
            {
                type = "response",
                id = subReqId,
                ok = true,
                body = new
                {
                    subscriptionId = "sub-1",
                    snapshotResyncRequired = false,
                    latestSequence = 0,
                    oldestRetainedSequence = 0,
                    replayedEvents = Array.Empty<object>()
                }
            }, Ct);

            // Push seq=1 rev=5 (accepted), stale seq=2 rev=3 (dropped), duplicate seq=1 rev=5 (dropped),
            // non-mutating seq=3 rev=5 like export.run (accepted), SwitchDocument seq=4 doc-2@0 (accepted), seq=5 doc-2@1 (accepted).
            await PushEventAsync(serverCh, "sub-1", 1, "doc-1", 5, "Apply", Ct);
            await PushEventAsync(serverCh, "sub-1", 2, "doc-1", 3, "Apply", Ct);
            await PushEventAsync(serverCh, "sub-1", 1, "doc-1", 5, "Apply", Ct);
            await PushEventAsync(serverCh, "sub-1", 3, "doc-1", 5, "Apply", Ct);
            await PushEventAsync(serverCh, "sub-1", 4, "doc-2", 0, "SwitchDocument", Ct);
            await PushEventAsync(serverCh, "sub-1", 5, "doc-2", 1, "Apply", Ct);

            // Wait for unsubscribe or EOF
            CommandNdjsonReadResult last = await serverCh.ReadFrameAsync(cancellationToken: Ct);
            if (last.Status == CommandNdjsonReadStatus.Frame)
            {
                using JsonDocument unsubDoc = JsonDocument.Parse(last.Utf8Payload!);
                string id = unsubDoc.RootElement.GetProperty("id").GetString()!;
                await WriteJsonAsync(serverCh, new
                {
                    type = "response",
                    id,
                    ok = true,
                    body = new { subscriptionId = "sub-1", removed = true }
                }, Ct);
            }
        }, Ct);

        await using var client = new YukioriCommandClient(clientCh);
        await client.ConnectAsync("mock-token", Ct);
        await using YukioriEventSubscription sub = await client.SubscribeEventsAsync(filterLateRevisions: true, cancellationToken: Ct);

        var accepted = new List<(long Seq, ProjectRevision Rev)>();
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(5));

        await foreach (YukioriEventNotification note in sub.ReadAllAsync(readCts.Token))
        {
            Assert.False(note.IsResyncRequired);
            accepted.Add((note.Event!.Sequence, note.Event.Revision));
            if (accepted.Count == 4)
                break;
        }

        Assert.Equal(
            [
                (1L, new ProjectRevision("doc-1", 5)),
                (3L, new ProjectRevision("doc-1", 5)),
                (4L, new ProjectRevision("doc-2", 0)),
                (5L, new ProjectRevision("doc-2", 1))
            ],
            accepted);
        Assert.Equal(2, sub.DroppedLateOrDuplicateCount);

        await sub.DisposeAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task ClientExtensions_CoverAll34SixDomainCommandsWithExactCommandNamesAndPayloadFields()
    {
        var recorded = new List<(string CommandName, string CanonicalPayload)>();
        var target = new DelegateTarget((ctx, _) =>
        {
            recorded.Add((ctx.Envelope.CommandName, ctx.CanonicalPayloadJson));
            return ValueTask.FromResult(new CommandTargetOutcome("{\"ok\":true}"));
        });

        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-ext", 0));
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(
            token,
            new CommandSessionPrincipal(
                "ext-caller",
                CommandScopeSet.Of(
                    "character.read", "character.write",
                    "motion.read", "motion.write",
                    "camera.read", "camera.write",
                    "lighting.read", "lighting.write",
                    "scene.read", "scene.write",
                    "export.run")));

        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        await using var client = new YukioriCommandClient(listener.ConnectClient());
        await client.ConnectAsync(token, Ct);

        Guid objId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid lightId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid groupId = Guid.Parse("33333333-3333-3333-3333-333333333333");

        // 1. Character (7)
        await client.ListCharactersAsync(cancellationToken: Ct);
        await client.AddCharacterAsync("hero.pmx", name: "Hero", role: "Character", position: [1f, 2f, 3f], cancellationToken: Ct);
        await client.RemoveCharacterAsync(objId, cancellationToken: Ct);
        await client.TransformCharacterAsync(objId, [4f, 5f, 6f], scale: 1.5f, cancellationToken: Ct);
        await client.RenameCharacterAsync(objId, "Hero2", cancellationToken: Ct);
        await client.SetCharacterVisibilityAsync(objId, false, cancellationToken: Ct);
        await client.SetCharacterPurposeAsync(objId, "Environment", environmentIndoor: true, cancellationToken: Ct);

        // 2. Motion (8)
        await client.GetMotionAsync(objId, cancellationToken: Ct);
        await client.SeekMotionAsync(30.0, runPhysicsPreRoll: false, cancellationToken: Ct);
        await client.SetBoneKeyframesAsync(objId, [new BoneKeyframeCommandInput("root", 5, [0f, 1f, 0f])], cancellationToken: Ct);
        await client.RemoveBoneKeyframesAsync(objId, "root", [5u], cancellationToken: Ct);
        await client.SetMorphKeyframesAsync(objId, [new MorphKeyframeCommandInput("smile", 5, 0.75f)], cancellationToken: Ct);
        await client.RemoveMorphKeyframesAsync(objId, "smile", [5u], cancellationToken: Ct);
        await client.SetIkKeyframeAsync(objId, 5, true, new Dictionary<string, bool> { ["ik_leg"] = true }, cancellationToken: Ct);
        await client.SetAnimationFlagsAsync(objId, ikEnabled: true, morphsEnabled: true, physicsEnabled: false, cancellationToken: Ct);

        // 3. Camera (2)
        await client.GetCameraAsync(cancellationToken: Ct);
        await client.SetCameraAsync([0f, 10f, 0f], [0f, 0f, 0f], 45f, 30f, cancellationToken: Ct);

        // 4. Lighting (9)
        await client.GetLightingAsync(cancellationToken: Ct);
        await client.SetMainLightAsync([1f, 1f, 1f], [-0.5f, -1f, 0.5f], cancellationToken: Ct);
        await client.SetSelfShadowAsync(1, 120f, cancellationToken: Ct);
        await client.AddNativeLightAsync("Key", "Point", [0f, 5f, 0f], [1f, 0.9f, 0.8f], intensity: 2f, cancellationToken: Ct);
        await client.UpdateNativeLightAsync(lightId, intensity: 3f, cancellationToken: Ct);
        await client.RemoveNativeLightAsync(lightId, cancellationToken: Ct);
        await client.AddLightGroupAsync("Stage", enabled: true, intensity: 1.2f, cancellationToken: Ct);
        await client.RemoveLightGroupAsync(groupId, cancellationToken: Ct);
        await client.SetLightingSettingsAsync(1.5f, 0.25f, cancellationToken: Ct);

        // 5. Scene (6)
        await client.GetSceneSnapshotAsync(cancellationToken: Ct);
        await client.UpdateSceneSettingsAsync(width: 1920, height: 1080, cancellationToken: Ct);
        await client.SetSceneSelectionAsync(selectedObjectId: objId, cancellationToken: Ct);
        await client.UndoSceneAsync(cancellationToken: Ct);
        await client.RedoSceneAsync(cancellationToken: Ct);
        await client.NewSceneAsync(cancellationToken: Ct);

        // 6. Export (2)
        await client.ValidateExportAsync("PngImage", "out.png", cancellationToken: Ct);
        await client.RunExportAsync("PngImage", "out.png", cancellationToken: Ct);

        Assert.Equal(34, recorded.Count);
        Assert.Equal(34, recorded.Select(static r => r.CommandName).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(recorded, r => r.CommandName == "character.add" && r.CanonicalPayload.Contains("\"sourcePath\":\"hero.pmx\"", StringComparison.Ordinal));
        Assert.Contains(recorded, r => r.CommandName == "motion.bone.set" && r.CanonicalPayload.Contains("\"boneName\":\"root\"", StringComparison.Ordinal));
        Assert.Contains(recorded, r => r.CommandName == "lighting.settings.set" && r.CanonicalPayload.Contains("\"exposureEv\":0.25", StringComparison.Ordinal));
        Assert.Contains(recorded, r => r.CommandName == "export.run" && r.CanonicalPayload.Contains("\"mediaKind\":\"PngImage\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Client_SubscribeEvents_ReceivesImmediateFirstEventAndResyncWithoutRaceLoss()
    {
        // C-1 regression: server emits subscribe response immediately followed by live event + resync_required
        // in the same write burst. Client must register subscription synchronously before reading the next frame.
        for (int round = 0; round < 10; round++)
        {
            (StreamCommandTransportChannel clientCh, StreamCommandTransportChannel serverCh) = InMemoryCommandTransportListener.CreateConnectedPair();
            await using var _ = serverCh;
            string subId = $"sub-immediate-{round}";

            Task serverTask = Task.Run(async () =>
            {
                CommandNdjsonReadResult helloRaw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
                using JsonDocument helloDoc = JsonDocument.Parse(helloRaw.Utf8Payload!);
                string helloId = helloDoc.RootElement.GetProperty("id").GetString()!;
                await WriteJsonAsync(serverCh, new
                {
                    type = "response",
                    id = helloId,
                    ok = true,
                    body = new
                    {
                        sessionId = $"s-c1-{round}",
                        protocolVersion = "1.0",
                        callerId = "c-c1",
                        grantedScopes = new[] { "scene.read" },
                        documentId = "doc-c1",
                        revision = 0,
                        latestEventSequence = 0
                    }
                }, Ct);

                CommandNdjsonReadResult subRaw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
                using JsonDocument subDoc = JsonDocument.Parse(subRaw.Utf8Payload!);
                string subReqId = subDoc.RootElement.GetProperty("id").GetString()!;

                // Write subscribe response, first live event, and resync_required back-to-back with zero delay.
                await WriteJsonAsync(serverCh, new
                {
                    type = "response",
                    id = subReqId,
                    ok = true,
                    body = new
                    {
                        subscriptionId = subId,
                        snapshotResyncRequired = false,
                        latestSequence = 0,
                        oldestRetainedSequence = 0,
                        replayedEvents = Array.Empty<object>()
                    }
                }, Ct);
                await PushEventAsync(serverCh, subId, 1, "doc-c1", 1, "Apply", Ct);
                await WriteJsonAsync(serverCh, new
                {
                    type = "event",
                    subscriptionId = subId,
                    kind = "resync_required",
                    resyncReason = "Immediate overflow",
                    latestSequence = 2,
                    oldestRetainedSequence = 2
                }, Ct);

                // Handle subsequent events.unsubscribe cleanly so sub.DisposeAsync() returns immediately.
                CommandNdjsonReadResult unsubRaw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
                if (unsubRaw.Status == CommandNdjsonReadStatus.Frame)
                {
                    using JsonDocument unsubDoc = JsonDocument.Parse(unsubRaw.Utf8Payload!);
                    string unsubId = unsubDoc.RootElement.GetProperty("id").GetString()!;
                    await WriteJsonAsync(serverCh, new
                    {
                        type = "response",
                        id = unsubId,
                        ok = true,
                        body = new { subscriptionId = subId, removed = true }
                    }, Ct);
                }
            }, Ct);

            await using var client = new YukioriCommandClient(clientCh);
            await client.ConnectAsync("tok", Ct);
            await using YukioriEventSubscription sub = await client.SubscribeEventsAsync(cancellationToken: Ct);

            var received = new List<YukioriEventNotification>();
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));
            await foreach (YukioriEventNotification note in sub.ReadAllAsync(readCts.Token))
            {
                received.Add(note);
                if (received.Count == 2)
                    break;
            }

            Assert.Equal(2, received.Count);
            Assert.False(received[0].IsResyncRequired);
            Assert.Equal(1, received[0].Event!.Sequence);
            Assert.True(received[1].IsResyncRequired);
            Assert.Equal(2, received[1].LatestSequence);

            await sub.DisposeAsync();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
    }

    [Fact]
    public async Task Client_ConcurrentReconnect_EpochGuardPreventsStorm_AndHandshakeFailureAndDisposeCleanUp()
    {
        // Part 1 (C-2): Two concurrent SubmitAsync calls failing on the same epoch trigger only ONE reconnect.
        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(
            new DelegateTarget((ctx, _) => ValueTask.FromResult(new CommandTargetOutcome($"{{\"id\":\"{ctx.Envelope.CommandId}\"}}"))),
            new ProjectRevisionState("doc-c2", 0));
        await using var listener = new DropBothFirstSessionSubmitsListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-c2", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        int factoryCalls = 0;
        await using var client = new YukioriCommandClient(
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return ValueTask.FromResult<ICommandTransportChannel>(listener.ConnectClient());
            },
            new YukioriCommandClientOptions { MaxIdempotentRetryAttempts = 2 });

        await client.ConnectAsync(token, Ct);
        Assert.Equal(1, Volatile.Read(ref factoryCalls));

        Task<CommandResultEnvelope> t1 = client.SubmitAsync("scene.c2a", "{}", commandId: "c2-a", cancellationToken: Ct);
        Task<CommandResultEnvelope> t2 = client.SubmitAsync("scene.c2b", "{}", commandId: "c2-b", cancellationToken: Ct);
        CommandResultEnvelope[] results = await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.All(results, static r => Assert.True(r.Succeeded));
        // Exactly 2 channels total (initial + single shared reconnect), proving epoch guard stopped reconnect storm.
        Assert.Equal(2, Volatile.Read(ref factoryCalls));

        // Part 2 (C-2): Handshake failure disposes factory-created channel and leaves client disconnected.
        int createdDisposed = 0;
        await using var failClient = new YukioriCommandClient(
            _ => ValueTask.FromResult<ICommandTransportChannel>(
                new DisposeTrackingChannel(listener.ConnectClient(), () => Interlocked.Increment(ref createdDisposed))));

        YukioriCommandClientException authEx = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
            failClient.ConnectAsync("wrong-token", Ct));
        Assert.Equal(CommandWireErrorCodes.Unauthorized, authEx.ErrorCode);
        Assert.False(failClient.IsConnected);
        Assert.Equal(1, Volatile.Read(ref createdDisposed));

        // Part 3 (C-2): DisposeAsync during blocked channelFactory does not throw ObjectDisposedException
        // and disposes late-returning channel cleanly without leaking an orphan read loop.
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int lateChannelDisposed = 0;

        var slowClient = new YukioriCommandClient(async _ =>
        {
            factoryEntered.TrySetResult();
            await releaseFactory.Task.ConfigureAwait(false);
            return new DisposeTrackingChannel(listener.ConnectClient(), () => Interlocked.Increment(ref lateChannelDisposed));
        });

        Task connectTask = slowClient.ConnectAsync(token, Ct);
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Task disposeTask = slowClient.DisposeAsync().AsTask();
        releaseFactory.TrySetResult();

        await Assert.ThrowsAnyAsync<Exception>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(slowClient.IsConnected);
        Assert.Equal(1, Volatile.Read(ref lateChannelDisposed));
    }

    [Fact]
    public async Task Client_ReadLoopExit_MarksDisconnectedFailsFastAndAllowsIdleReconnect()
    {
        // Part 1 (C-3): EOF from peer marks IsConnected=false, SessionInfo=null, and fails next request
        // immediately with TransportClosed instead of hanging for the full 30s RequestTimeout.
        (StreamCommandTransportChannel clientCh, StreamCommandTransportChannel serverCh) = InMemoryCommandTransportListener.CreateConnectedPair();
        Task serverHandshake = Task.Run(async () =>
        {
            CommandNdjsonReadResult helloRaw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
            using JsonDocument helloDoc = JsonDocument.Parse(helloRaw.Utf8Payload!);
            string helloId = helloDoc.RootElement.GetProperty("id").GetString()!;
            await WriteJsonAsync(serverCh, new
            {
                type = "response",
                id = helloId,
                ok = true,
                body = new
                {
                    sessionId = "s-c3",
                    protocolVersion = "1.0",
                    callerId = "c-c3",
                    grantedScopes = new[] { "scene.read" },
                    documentId = "doc-c3",
                    revision = 0,
                    latestEventSequence = 0
                }
            }, Ct);
        }, Ct);

        await using var singleClient = new YukioriCommandClient(
            clientCh,
            new YukioriCommandClientOptions { RequestTimeout = TimeSpan.FromSeconds(30) });

        await singleClient.ConnectAsync("tok", Ct);
        await serverHandshake.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(singleClient.IsConnected);

        // Close server side while client is idle.
        await serverCh.DisposeAsync();
        await WaitUntilAsync(() => !singleClient.IsConnected, Ct);
        Assert.Null(singleClient.SessionInfo);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        YukioriCommandClientException ex = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
            singleClient.PingAsync(Ct));
        sw.Stop();
        Assert.Equal(CommandWireErrorCodes.TransportClosed, ex.ErrorCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected fast failure, took {sw.Elapsed}.");

        // Part 2 (C-3): Factory-backed client auto-reconnects on SubmitAsync after an idle server restart.
        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(
            new DelegateTarget((_, _) => ValueTask.FromResult(new CommandTargetOutcome("{\"ok\":true}"))),
            new ProjectRevisionState("doc-c3-reconn", 0));
        await using var listener = new InMemoryCommandTransportListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-c3", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        StreamCommandTransportChannel? firstChannel = null;
        await using var reconnClient = new YukioriCommandClient(
            _ =>
            {
                StreamCommandTransportChannel ch = listener.ConnectClient();
                firstChannel ??= ch;
                return ValueTask.FromResult<ICommandTransportChannel>(ch);
            },
            new YukioriCommandClientOptions { MaxIdempotentRetryAttempts = 1 });

        await reconnClient.ConnectAsync(token, Ct);
        Assert.True(reconnClient.IsConnected);

        // Force idle disconnect on first channel.
        await firstChannel!.DisposeAsync();
        await WaitUntilAsync(() => !reconnClient.IsConnected, Ct);

        CommandResultEnvelope submitted = await reconnClient.SubmitAsync("scene.after_idle_drop", "{}", cancellationToken: Ct);
        Assert.True(submitted.Succeeded);
        Assert.True(reconnClient.IsConnected);
    }

    [Fact]
    public async Task Client_SubmitDuringInProgressReconnectHello_ReusesNewEpochWithoutTearingItDown()
    {
        // R2-B1 (C-2): A concurrent SubmitAsync arriving while another caller is in the middle of
        // the new epoch's hello handshake must pass attemptEpoch = 0 to ReconnectAsync and reuse
        // the healthy new epoch once hello completes instead of tearing it down.
        string token = CommandSessionToken.Generate();
        using var coordinator = new UnifiedCommandCoordinator(
            new DelegateTarget((ctx, _) => ValueTask.FromResult(new CommandTargetOutcome($"{{\"id\":\"{ctx.Envelope.CommandId}\"}}"))),
            new ProjectRevisionState("doc-r2b1", 0));
        await using var listener = new DelaySecondSessionHelloListener();
        var auth = new TokenCommandSessionAuthenticator(token, new CommandSessionPrincipal("caller-r2b1", CommandScopeSet.Of("scene.write")));
        await using var server = new CommandIpcServer(coordinator, listener, auth);
        await server.StartAsync(Ct);

        int factoryCalls = 0;
        StreamCommandTransportChannel? firstChannel = null;
        await using var client = new YukioriCommandClient(
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                StreamCommandTransportChannel ch = listener.ConnectClient();
                firstChannel ??= ch;
                return ValueTask.FromResult<ICommandTransportChannel>(ch);
            },
            new YukioriCommandClientOptions { MaxIdempotentRetryAttempts = 1 });

        await client.ConnectAsync(token, Ct);
        Assert.Equal(1, Volatile.Read(ref factoryCalls));

        // Force idle disconnect on Epoch 1 so the next SubmitAsync initiates reconnect to Epoch 2.
        await firstChannel!.DisposeAsync();
        await WaitUntilAsync(() => !client.IsConnected, Ct);

        // Caller A enters ReconnectAsync, creates Epoch 2, and blocks awaiting the Epoch 2 hello response.
        Task<CommandResultEnvelope> submitA = client.SubmitAsync("scene.r2b1_a", "{}", commandId: "r2b1-a", cancellationToken: Ct);
        await listener.SecondSessionHelloInFlight.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Caller B arrives while _connectionEpoch is already 2 and _sessionInfo is still null.
        // EnsureAuthenticatedConnection() fails synchronously and parks Caller B on _reconnectLock.
        Task<CommandResultEnvelope> submitB = client.SubmitAsync("scene.r2b1_b", "{}", commandId: "r2b1-b", cancellationToken: Ct);
        Assert.False(submitB.IsCompleted);

        // Allow Epoch 2 hello to complete; both callers must share Epoch 2 with zero teardown.
        listener.ReleaseSecondSessionHello();

        CommandResultEnvelope[] results = await Task.WhenAll(submitA, submitB).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.All(results, static r => Assert.True(r.Succeeded));
        Assert.Equal(2, Volatile.Read(ref factoryCalls));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Client_SubscribeEvents_CancelAndTimeoutRace_NeverLeaksOrphanSubscription()
    {
        // R2-B2 (C-1): Concurrent cancellation or timeout racing with onResponseSync registration
        // must never leave an orphan subscription in client._subscriptions and must keep the connection healthy.
        FieldInfo subscriptionsField = typeof(YukioriCommandClient).GetField("_subscriptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(subscriptionsField);

        // Part 1: Cancellation racing with subscribe response deserialization/registration on ReadLoopAsync.
        (StreamCommandTransportChannel rawClientCh, StreamCommandTransportChannel serverCh) = InMemoryCommandTransportListener.CreateConnectedPair();
        await using var _serverDisp = serverCh;
        int subSeq = 0;

        // Pre-build a moderately sized replayedEvents array so ExtractBody inside onResponseSync has a
        // measurable CPU window after _pendingRequests.TryRemove while cancellation races concurrently.
        object[] replayedBatch = Enumerable.Range(1, 150)
            .Select(i => (object)new
            {
                sequence = i,
                commandId = $"replay-{i}",
                commandName = "scene.op",
                documentId = "doc-r2b2",
                revision = i,
                mutationKind = "Apply",
                payload = new { idx = i },
                occurredAtUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero)
            })
            .ToArray();

        Task serverTask = Task.Run(async () =>
        {
            while (true)
            {
                CommandNdjsonReadResult raw = await serverCh.ReadFrameAsync(cancellationToken: Ct);
                if (raw.Status != CommandNdjsonReadStatus.Frame)
                    break;

                using JsonDocument doc = JsonDocument.Parse(raw.Utf8Payload!);
                string reqId = doc.RootElement.GetProperty("id").GetString()!;
                string op = doc.RootElement.GetProperty("op").GetString()!;

                if (string.Equals(op, CommandWireOps.Hello, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(serverCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new
                        {
                            sessionId = "s-r2b2",
                            protocolVersion = "1.0",
                            callerId = "c-r2b2",
                            grantedScopes = new[] { "scene.read" },
                            documentId = "doc-r2b2",
                            revision = 0,
                            latestEventSequence = 150
                        }
                    }, Ct);
                }
                else if (string.Equals(op, CommandWireOps.EventsSubscribe, StringComparison.Ordinal))
                {
                    int n = Interlocked.Increment(ref subSeq);
                    await WriteJsonAsync(serverCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new
                        {
                            subscriptionId = $"sub-r2b2-{n}",
                            snapshotResyncRequired = false,
                            latestSequence = 150,
                            oldestRetainedSequence = 1,
                            replayedEvents = replayedBatch
                        }
                    }, Ct);
                }
                else if (string.Equals(op, CommandWireOps.EventsUnsubscribe, StringComparison.Ordinal))
                {
                    string unsubId = doc.RootElement.GetProperty("body").GetProperty("subscriptionId").GetString()!;
                    await WriteJsonAsync(serverCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new { subscriptionId = unsubId, removed = true }
                    }, Ct);
                }
                else if (string.Equals(op, CommandWireOps.Ping, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(serverCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new
                        {
                            serverTimeUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero),
                            documentId = "doc-r2b2",
                            revision = 0,
                            latestEventSequence = 150
                        }
                    }, Ct);
                }
            }
        }, Ct);

        Func<byte[], Task>? onClientReadFrame = null;
        var wrappedClientCh = new InterceptingReadChannel(rawClientCh,
            payload => onClientReadFrame?.Invoke(payload) ?? Task.CompletedTask);

        await using (var client = new YukioriCommandClient(wrappedClientCh))
        {
            await client.ConnectAsync("tok", Ct);
            var subscriptions = (ConcurrentDictionary<string, YukioriEventSubscription>)subscriptionsField.GetValue(client)!;
            int cancelledRounds = 0;

            for (int round = 0; round < 20; round++)
            {
                using var subCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                CancellationTokenSource roundCts = subCts;
                bool useThreadPool = (round % 2) == 1;
                int triggered = 0;

                // Hold one received reply until the public subscribe task observes cancellation.
                // The other rounds still race inline and queued cancellation against dispatch.
                var releaseReply = round == 0 ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                string expectedId = $"sub-r2b2-{round + 1}";
                onClientReadFrame = async payload =>
                {
                    using JsonDocument frame = JsonDocument.Parse(payload);
                    if (frame.RootElement.TryGetProperty("body", out var body) &&
                        body.TryGetProperty("replayedEvents", out _) &&
                        body.GetProperty("subscriptionId").GetString() == expectedId &&
                        Interlocked.Exchange(ref triggered, 1) == 0)
                    {
                        if (useThreadPool)
                        {
                            ThreadPool.QueueUserWorkItem(static state =>
                            {
                                try { ((CancellationTokenSource)state!).Cancel(); }
                                catch (ObjectDisposedException) { }
                            }, roundCts);
                        }
                        else
                        {
                            try { roundCts.Cancel(); }
                            catch (ObjectDisposedException) { }
                            if (releaseReply is not null)
                                await releaseReply.Task.WaitAsync(Ct);
                        }
                    }
                };

                try
                {
                    await using YukioriEventSubscription sub = await client.SubscribeEventsAsync(cancellationToken: subCts.Token);
                }
                catch (OperationCanceledException) when (subCts.IsCancellationRequested && !Ct.IsCancellationRequested)
                {
                    cancelledRounds++;
                }
                finally
                {
                    onClientReadFrame = null;
                    releaseReply?.TrySetResult();
                }

                if (round == 0)
                    Assert.Equal(1, cancelledRounds);

                // PingAsync acts as a strict FIFO barrier on ReadLoopAsync so any in-flight onResponseSync
                // for the previous subscribe frame has completed before we assert _subscriptions is empty.
                CommandPingResponse ping = await client.PingAsync(Ct);
                Assert.Equal("doc-r2b2", ping.Revision.DocumentId);
                Assert.Empty(subscriptions);
            }

            Assert.True(cancelledRounds > 0, "Expected at least one round to hit the cancellation race path.");
        }

        await serverCh.DisposeAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Part 2: Timeout on SubscribeEventsAsync leaves zero local orphan subscriptions and preserves connection health.
        (StreamCommandTransportChannel timeoutClientCh, StreamCommandTransportChannel timeoutServerCh) = InMemoryCommandTransportListener.CreateConnectedPair();
        await using var _timeoutServerDisp = timeoutServerCh;
        var lateReplySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task timeoutServerTask = Task.Run(async () =>
        {
            while (true)
            {
                CommandNdjsonReadResult raw = await timeoutServerCh.ReadFrameAsync(cancellationToken: Ct);
                if (raw.Status != CommandNdjsonReadStatus.Frame)
                    break;

                using JsonDocument doc = JsonDocument.Parse(raw.Utf8Payload!);
                string reqId = doc.RootElement.GetProperty("id").GetString()!;
                string op = doc.RootElement.GetProperty("op").GetString()!;

                if (string.Equals(op, CommandWireOps.Hello, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(timeoutServerCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new
                        {
                            sessionId = "s-r2b2-timeout",
                            protocolVersion = "1.0",
                            callerId = "c-r2b2-timeout",
                            grantedScopes = new[] { "scene.read" },
                            documentId = "doc-r2b2-timeout",
                            revision = 0,
                            latestEventSequence = 0
                        }
                    }, Ct);
                }
                else if (string.Equals(op, CommandWireOps.EventsSubscribe, StringComparison.Ordinal))
                {
                    await Task.Delay(120, Ct);
                    await WriteJsonAsync(timeoutServerCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new
                        {
                            subscriptionId = "sub-r2b2-timeout",
                            snapshotResyncRequired = false,
                            latestSequence = 0,
                            oldestRetainedSequence = 0,
                            replayedEvents = Array.Empty<object>()
                        }
                    }, Ct);
                    lateReplySent.TrySetResult();
                }
                else if (string.Equals(op, CommandWireOps.EventsUnsubscribe, StringComparison.Ordinal))
                {
                    string unsubId = doc.RootElement.GetProperty("body").GetProperty("subscriptionId").GetString()!;
                    await WriteJsonAsync(timeoutServerCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new { subscriptionId = unsubId, removed = true }
                    }, Ct);
                }
                else if (string.Equals(op, CommandWireOps.Ping, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(timeoutServerCh, new
                    {
                        type = "response",
                        id = reqId,
                        ok = true,
                        body = new
                        {
                            serverTimeUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero),
                            documentId = "doc-r2b2-timeout",
                            revision = 0,
                            latestEventSequence = 0
                        }
                    }, Ct);
                }
            }
        }, Ct);

        await using (var timeoutClient = new YukioriCommandClient(
            timeoutClientCh,
            new YukioriCommandClientOptions { RequestTimeout = TimeSpan.FromMilliseconds(40) }))
        {
            await timeoutClient.ConnectAsync("tok", Ct);
            var timeoutSubscriptions = (ConcurrentDictionary<string, YukioriEventSubscription>)subscriptionsField.GetValue(timeoutClient)!;

            YukioriCommandClientException timeoutEx = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
                timeoutClient.SubscribeEventsAsync(cancellationToken: Ct));
            Assert.Equal(CommandWireErrorCodes.Timeout, timeoutEx.ErrorCode);

            await lateReplySent.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            CommandPingResponse pingAfterTimeout = await timeoutClient.PingAsync(Ct);
            Assert.Equal("doc-r2b2-timeout", pingAfterTimeout.Revision.DocumentId);
            Assert.Empty(timeoutSubscriptions);
        }

        await timeoutServerCh.DisposeAsync();
        await timeoutServerTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    private static ValueTask WriteJsonAsync<T>(StreamCommandTransportChannel ch, T frame, CancellationToken ct) =>
        ch.WriteFrameAsync(CommandNdjsonFraming.SerializeFrame(frame), cancellationToken: ct);

    private static ValueTask PushEventAsync(StreamCommandTransportChannel ch, string subId, long seq, string docId, long rev, string mutationKind, CancellationToken ct) =>
        WriteJsonAsync(ch, new
        {
            type = "event",
            subscriptionId = subId,
            kind = "event",
            @event = new
            {
                sequence = seq,
                commandId = $"cmd-{seq}",
                commandName = "scene.op",
                documentId = docId,
                revision = rev,
                mutationKind,
                payload = new { seq },
                occurredAtUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero)
            }
        }, ct);

    private sealed class DelegateTarget(Func<CommandExecutionContext, CancellationToken, ValueTask<CommandTargetOutcome>> execute) : ICommandExecutionTarget
    {
        public ValueTask<CommandTargetOutcome> ExecuteAsync(CommandExecutionContext context, CancellationToken cancellationToken) =>
            execute(context, cancellationToken);

        public ValueTask RollbackAsync(CommandExecutionContext context, Exception? failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class DropAfterFirstSubmitResponseListener : ICommandTransportListener
    {
        private readonly InMemoryCommandTransportListener _inner = new("memory://drop-retry");
        private int _dropped;

        public string TransportKind => _inner.TransportKind;
        public string EndpointDescription => _inner.EndpointDescription;
        public StreamCommandTransportChannel ConnectClient() => _inner.ConnectClient();

        public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            ICommandTransportChannel? ch = await _inner.AcceptAsync(cancellationToken).ConfigureAwait(false);
            return ch is null ? null : new DropFirstSubmitChannel(ch, this);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();

        private sealed class DropFirstSubmitChannel(ICommandTransportChannel inner, DropAfterFirstSubmitResponseListener owner) : ICommandTransportChannel
        {
            public string TransportKind => inner.TransportKind;
            public string EndpointDescription => inner.EndpointDescription;

            public ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
                inner.ReadFrameAsync(maxFrameBytes, cancellationToken);

            public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default)
            {
                string text = Encoding.UTF8.GetString(utf8LineWithoutNewline.Span);
                // Intercept the very first command.submit response (identifiable by "replayedFromLedger") and drop the transport
                // AFTER the coordinator has already committed the command to the idempotency ledger.
                if (text.Contains("\"replayedFromLedger\":false", StringComparison.Ordinal) &&
                    Interlocked.CompareExchange(ref owner._dropped, 1, 0) == 0)
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                    throw new IOException("Simulated transport disconnect right after server commit.");
                }

                await inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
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

    private sealed class DisposeTrackingChannel(ICommandTransportChannel inner, Action onDispose) : ICommandTransportChannel
    {
        private int _disposed;
        public string TransportKind => inner.TransportKind;
        public string EndpointDescription => inner.EndpointDescription;

        public ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
            inner.ReadFrameAsync(maxFrameBytes, cancellationToken);

        public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
            inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken);

        public ValueTask CloseAsync(CancellationToken cancellationToken = default) => DisposeAsync();

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose();
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class DropBothFirstSessionSubmitsListener : ICommandTransportListener
    {
        private readonly InMemoryCommandTransportListener _inner = new("memory://drop-concurrent-reconnect");
        private int _sessionCount;
        private int _firstSessionSubmitsSeen;
        private readonly TaskCompletionSource _bothSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string TransportKind => _inner.TransportKind;
        public string EndpointDescription => _inner.EndpointDescription;
        public StreamCommandTransportChannel ConnectClient() => _inner.ConnectClient();

        public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            ICommandTransportChannel? ch = await _inner.AcceptAsync(cancellationToken).ConfigureAwait(false);
            if (ch is null)
                return null;
            int idx = Interlocked.Increment(ref _sessionCount);
            return idx == 1 ? new DropAfterTwoSubmitsChannel(ch, this) : ch;
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();

        private sealed class DropAfterTwoSubmitsChannel(ICommandTransportChannel inner, DropBothFirstSessionSubmitsListener owner) : ICommandTransportChannel
        {
            public string TransportKind => inner.TransportKind;
            public string EndpointDescription => inner.EndpointDescription;

            public async ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default)
            {
                CommandNdjsonReadResult res = await inner.ReadFrameAsync(maxFrameBytes, cancellationToken).ConfigureAwait(false);
                if (res.Status == CommandNdjsonReadStatus.Frame &&
                    Encoding.UTF8.GetString(res.Utf8Payload!).Contains("\"op\":\"command.submit\"", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref owner._firstSessionSubmitsSeen) >= 2)
                    {
                        owner._bothSeen.TrySetResult();
                        await inner.DisposeAsync().ConfigureAwait(false);
                        return CommandNdjsonReadResult.EndOfStream;
                    }

                    // Wait briefly for the second concurrent submit to also be in flight before dropping the channel.
                    await Task.WhenAny(owner._bothSeen.Task, Task.Delay(500, cancellationToken)).ConfigureAwait(false);
                    await inner.DisposeAsync().ConfigureAwait(false);
                    return CommandNdjsonReadResult.EndOfStream;
                }

                return res;
            }

            public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
                inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken);

            public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class DelaySecondSessionHelloListener : ICommandTransportListener
    {
        private readonly InMemoryCommandTransportListener _inner = new("memory://delay-second-hello");
        private int _sessionCount;
        private readonly TaskCompletionSource _secondHelloInFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseSecondHello = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string TransportKind => _inner.TransportKind;
        public string EndpointDescription => _inner.EndpointDescription;
        public Task SecondSessionHelloInFlight => _secondHelloInFlight.Task;
        public void ReleaseSecondSessionHello() => _releaseSecondHello.TrySetResult();
        public StreamCommandTransportChannel ConnectClient() => _inner.ConnectClient();

        public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            ICommandTransportChannel? ch = await _inner.AcceptAsync(cancellationToken).ConfigureAwait(false);
            if (ch is null)
                return null;
            int idx = Interlocked.Increment(ref _sessionCount);
            return idx == 2 ? new HoldHelloChannel(ch, this) : ch;
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();

        private sealed class HoldHelloChannel(ICommandTransportChannel inner, DelaySecondSessionHelloListener owner) : ICommandTransportChannel
        {
            private int _held;
            public string TransportKind => inner.TransportKind;
            public string EndpointDescription => inner.EndpointDescription;

            public async ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default)
            {
                CommandNdjsonReadResult res = await inner.ReadFrameAsync(maxFrameBytes, cancellationToken).ConfigureAwait(false);
                if (res.Status == CommandNdjsonReadStatus.Frame &&
                    Encoding.UTF8.GetString(res.Utf8Payload!).Contains("\"op\":\"hello\"", StringComparison.Ordinal) &&
                    Interlocked.Exchange(ref _held, 1) == 0)
                {
                    owner._secondHelloInFlight.TrySetResult();
                    await owner._releaseSecondHello.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return res;
            }

            public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
                inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken);

            public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class InterceptingReadChannel(ICommandTransportChannel inner, Func<byte[], Task> onReadFrame) : ICommandTransportChannel
    {
        public string TransportKind => inner.TransportKind;
        public string EndpointDescription => inner.EndpointDescription;

        public async ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default)
        {
            CommandNdjsonReadResult res = await inner.ReadFrameAsync(maxFrameBytes, cancellationToken).ConfigureAwait(false);
            if (res.Status == CommandNdjsonReadStatus.Frame && res.Utf8Payload is not null)
                await onReadFrame(res.Utf8Payload).ConfigureAwait(false);
            return res;
        }

        public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> utf8LineWithoutNewline, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes, CancellationToken cancellationToken = default) =>
            inner.WriteFrameAsync(utf8LineWithoutNewline, maxFrameBytes, cancellationToken);

        public ValueTask CloseAsync(CancellationToken cancellationToken = default) => inner.CloseAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
