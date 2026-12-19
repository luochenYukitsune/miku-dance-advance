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
}
