// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Mda.App.Mcp;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    private sealed class McpPeer : IAsyncDisposable
    {
        private readonly MemoryStream _input = new();
        private readonly MemoryStream _output = new();
        private int _id;

        internal MdaMcpHostBridge Bridge { get; }

        internal McpPeer(HostCommandIpcService service, McpAuthorizationPolicy? policy = null, TimeProvider? clock = null)
        {
            Bridge = new MdaMcpHostBridge(service, _input, _output, "writer", policy, clock);
        }

        internal async Task InitializeAsync()
        {
            var response = await RequestAsync("initialize", new
            {
                protocolVersion = "2025-03-26",
                capabilities = new { },
                clientInfo = new { name = "test", version = "1" }
            });
            Assert.Equal("2025-03-26", response.GetProperty("result").GetProperty("protocolVersion").GetString());
            await PumpAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });
            Assert.Equal(0, _output.Length);
        }

        internal async Task<Dictionary<string, JsonElement>> ListAsync() =>
            (await RequestAsync("tools/list", new { })).GetProperty("result").GetProperty("tools")
                .EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!, StringComparer.Ordinal);

        internal async Task<JsonElement> CallAsync(
            string command, object? args = null, object? meta = null, McpErrorCode? error = null)
        {
            var response = await RequestAsync("tools/call", new
            {
                name = "mda." + command,
                arguments = args ?? new { },
                _meta = meta ?? new { }
            });
            if (error.HasValue)
            {
                var failure = response.GetProperty("error");
                Assert.Equal((int)error.Value, failure.GetProperty("code").GetInt32());
                return failure;
            }

            Assert.False(response.TryGetProperty("error", out var fault), fault.ToString());
            return response.GetProperty("result");
        }

        private async Task<JsonElement> RequestAsync(string method, object parameters)
        {
            await PumpAsync(new { jsonrpc = "2.0", id = ++_id, method, @params = parameters });
            using var doc = JsonDocument.Parse(_output.ToArray());
            Assert.Equal(_id, doc.RootElement.GetProperty("id").GetInt32());
            return doc.RootElement.Clone();
        }

        private async Task PumpAsync(object request)
        {
            _input.SetLength(0);
            _output.SetLength(0);
            JsonSerializer.Serialize(_input, request);
            _input.WriteByte((byte)'\n');
            _input.Position = 0;
            Assert.True(await Bridge.PumpNextMessageAsync(Ct));
        }

        public ValueTask DisposeAsync() => Bridge.DisposeAsync();
    }

    private static object Target(string commandId, ProjectRevision target, object? confirmation = null) =>
        new { commandId, documentId = target.DocumentId, expectedRevision = target.Revision, confirmation };

    private static JsonElement Content(JsonElement result) => result.GetProperty("structuredContent");

    [Fact]
    public async Task Mcp_CatalogAndExecutionFollowHostPolicyAndRequireBoundWrites()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service);
        await peer.InitializeAsync();
        var before = new ProjectRevision(workspace.DocumentId.ToString("D"), 0);
        var write = Target("resize", before);
        var resize = new { width = 1080 };

        var read = await peer.ListAsync();
        Assert.Equal(["mda.camera.get", "mda.character.list", "mda.lighting.get", "mda.motion.get", "mda.scene.snapshot"],
            read.Keys.Order(StringComparer.Ordinal).ToArray());
        await peer.CallAsync("scene.settings.update", resize, write, McpErrorCode.Unauthorized);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring);
        var assisted = await peer.ListAsync();
        Assert.Equal(32, assisted.Count);
        Assert.DoesNotContain("mda.export.run", assisted.Keys);
        await peer.CallAsync("export.run", error: McpErrorCode.Unauthorized);
        await peer.CallAsync("scene.settings.update", resize, error: McpErrorCode.InvalidParams);
        await peer.CallAsync("scene.settings.update", new { width = 1080, unknown = 1 }, write, McpErrorCode.InvalidParams);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var all = await peer.ListAsync();
        Assert.Equal(34, all.Count);
        Assert.True(all["mda.scene.settings.update"].GetProperty("inputSchema").GetProperty("properties")
            .TryGetProperty("width", out _));
        Assert.Equal(["mda.character.remove", "mda.export.run", "mda.lighting.group.remove", "mda.lighting.native.remove",
                "mda.motion.bone.remove", "mda.motion.morph.remove", "mda.scene.new"],
            all.Where(p => p.Value.GetProperty("annotations").GetProperty("requiresConfirmation").GetBoolean())
                .Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());

        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowedScopes: CommandScopeSet.Of("camera.read")));
        Assert.Equal("mda.camera.get", Assert.Single((await peer.ListAsync()).Keys));
        await peer.CallAsync("scene.settings.update", resize, write, McpErrorCode.Unauthorized);
        Assert.Equal(before, service.Coordinator.RevisionState.Current);
        Assert.False(workspace.CanUndo);
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task Mcp_AndIpcShareCommandReceiptsEventHistoryAndUndo()
    {
        using var workspace = CreateWorkspace();
        // Settings belong to an open project. Reopen the fixture to start with empty undo history.
        var model = WriteMinimalRiggedPmx("resize.pmx");
        workspace.AddModel(model, EditorProjectWorkspace.LoadModelAsset(model, Ct), ModelRole.Character);
        var project = Path.Combine(_tempDir, "resize.pma");
        workspace.Save(project, Ct);
        workspace.New();
        workspace.Open(project, Ct);
        Assert.False(workspace.CanUndo);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions { DefaultCallerId = "writer" });
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var initial = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        await using var subscription = await client.SubscribeEventsAsync(0, cancellationToken: Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        async Task<int> WidthAsync() => Content(await peer.CallAsync("scene.snapshot"))
            .GetProperty("settings").GetProperty("width").GetInt32();

        int prior = await WidthAsync();
        Assert.NotEqual(1232, prior);
        var before = new ProjectRevision(initial.DocumentId, 0);
        var edit = Target("size", before);
        var resize = new { width = 1232, height = 720 };
        var first = await peer.CallAsync("scene.settings.update", resize, edit);
        var meta = first.GetProperty("_meta");
        Assert.False(meta.GetProperty("replayedFromLedger").GetBoolean());
        Assert.Equal(1, meta.GetProperty("revision").GetProperty("revision").GetInt64());
        Assert.Equal(1232, await WidthAsync());
        var undoId = workspace.TopUndoEntryId;
        var replay = await client.SubmitAsync("scene.settings.update", """{ "height": 720, "width": 1232 }""",
            "size", initial.DocumentId, 0, ["scene.write"], Ct);
        Assert.True(replay.Succeeded, replay.Error?.ToString());
        Assert.True(replay.ReplayedFromLedger);
        Assert.Equal(new ProjectRevision(initial.DocumentId, 1), replay.Revision);
        await peer.CallAsync("scene.settings.update", new { width = 1024 }, edit, McpErrorCode.IdempotencyConflict);
        await peer.CallAsync("scene.settings.update", new { width = 1024 }, Target("stale", before), McpErrorCode.RevisionConflict);
        Assert.Equal(undoId, workspace.TopUndoEntryId);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);

        var undo = await client.UndoSceneAsync(cancellationToken: Ct);
        Assert.True(undo.Succeeded, undo.Error?.ToString());
        Assert.Equal(prior, await WidthAsync());
        Assert.False(workspace.CanUndo);
        var redo = await peer.CallAsync("scene.redo", meta: Target("redo", new ProjectRevision(initial.DocumentId, 2)));
        Assert.True(Content(redo).GetProperty("applied").GetBoolean());
        Assert.Equal(1232, await WidthAsync());
        Assert.Equal(new ProjectRevision(initial.DocumentId, 3), service.Coordinator.RevisionState.Current);
        var history = await client.ReplayEventsSinceAsync(0, cancellationToken: Ct);
        Assert.False(history.SnapshotResyncRequired);
        Assert.Equal([1L, 2L, 3L], history.Events.Select(e => e.Sequence).ToArray());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await using var live = subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        foreach (var expected in history.Events)
        {
            Assert.True(await live.MoveNextAsync());
            Assert.False(live.Current.IsResyncRequired);
            Assert.Equal(expected.Sequence, live.Current.Event!.Sequence);
            Assert.Equal(expected.CommandId, live.Current.Event.CommandId);
        }
    }

    [Fact]
    public async Task Mcp_SixDomainsReachWorkspaceAndExportRequiresSingleUseApproval()
    {
        using var workspace = CreateWorkspace();
        var runner = new StubExportRunner();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions { ExportRunner = runner });
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var state = service.Coordinator.RevisionState;
        var add = await peer.CallAsync("character.add", new
        {
            sourcePath = WriteMinimalRiggedPmx("hero.pmx"), name = "主角", role = "Character"
        }, Target("add", state.Current));
        var actor = Assert.Single(workspace.Session!.Objects);
        Assert.Equal(actor.Id, Content(add).GetProperty("objectId").GetGuid());
        var models = Content(await peer.CallAsync("character.list")).GetProperty("models");
        Assert.Equal("主角", Assert.Single(models.EnumerateArray()).GetProperty("name").GetString());
        var seek = await peer.CallAsync("motion.seek", new { frame = 6, runPhysicsPreRoll = false }, Target("seek", state.Current));
        Assert.Equal(6, Content(seek).GetProperty("currentFrame").GetDouble());
        await peer.CallAsync("camera.set", new
        {
            lookAt = new[] { 0, 1, 2 }, angleRadians = new[] { 0, 0, 0 }, distance = 20, fovDegrees = 35
        }, Target("camera", state.Current));
        Assert.Equal(35, Content(await peer.CallAsync("camera.get")).GetProperty("fovDegrees").GetSingle());
        await peer.CallAsync("lighting.settings.set", new { environmentStrength = 1.4f, exposureEv = 0.3f },
            Target("lights", state.Current));
        Assert.Equal(1.4f, Content(await peer.CallAsync("lighting.get")).GetProperty("settings")
            .GetProperty("environmentStrength").GetSingle());
        Assert.Equal(1, Content(await peer.CallAsync("scene.snapshot")).GetProperty("modelCount").GetInt32());
        var output = new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "frame.png"), startFrame = 0, endFrame = 0 };
        Assert.True(Content(await peer.CallAsync("export.validate", output)).GetProperty("valid").GetBoolean());
        var prior = state.Current;
        var challenge = await peer.CallAsync("export.run", output, Target("render", prior), McpErrorCode.ConfirmationRequired);
        var challengeId = challenge.GetProperty("data").GetProperty("challengeId").GetString()!;
        Assert.Equal(0, runner.CallCount);
        var approval = peer.Bridge.Confirmations.Approve(challengeId, "editor");
        Assert.True(approval.Succeeded);
        var bound = Target("render", prior, new { challengeId, token = approval.PlaintextToken });
        var published = await peer.CallAsync("export.run", output, bound);
        Assert.True(Content(published).GetProperty("outputPublished").GetBoolean());
        await peer.CallAsync("export.run", output, bound, McpErrorCode.ConfirmationAlreadyConsumed);
        Assert.Equal(1, runner.CallCount);
        Assert.Equal(prior, state.Current);
        Assert.Equal(5, service.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task LocalHistory_RejectsStaleMcpAndIpcWritesAndPreservesTheOriginalReceipt()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions { DefaultCallerId = "writer" });
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var initial = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var document = initial.DocumentId;
        var added = await peer.CallAsync("character.add", new
        {
            sourcePath = WriteMinimalRiggedPmx("local.pmx"), name = "A", role = "Character"
        }, Target("add", new ProjectRevision(document, 0)));
        var objectId = Content(added).GetProperty("objectId").GetGuid();
        var rename = new { objectId, name = "B" };
        var receipt = await client.SubmitAsync("character.rename", JsonSerializer.Serialize(rename),
            "rename", document, 1, ["character.write"], Ct);
        Assert.True(receipt.Succeeded, receipt.Error?.ToString());
        Assert.Equal(new ProjectRevision(document, 2), receipt.Revision);

        async Task CheckAsync(string expected, long revision)
        {
            var read = await peer.CallAsync("character.list");
            Assert.Equal(expected, Assert.Single(Content(read).GetProperty("models").EnumerateArray()).GetProperty("name").GetString());
            Assert.Equal(revision, read.GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
            Assert.Equal(new ProjectRevision(document, revision), service.Coordinator.RevisionState.Current);
            Assert.Equal(revision, service.Coordinator.EventStream.LatestSequence);
        }

        Assert.True(workspace.Undo());
        await CheckAsync("A", 3);
        await peer.CallAsync("character.rename", new { objectId, name = "C" },
            Target("stale", new ProjectRevision(document, 2)), McpErrorCode.RevisionConflict);
        var replay = await peer.CallAsync("character.rename", rename, Target("rename", new ProjectRevision(document, 1)));
        var meta = replay.GetProperty("_meta");
        Assert.True(meta.GetProperty("replayedFromLedger").GetBoolean());
        Assert.Equal(2, meta.GetProperty("revision").GetProperty("revision").GetInt64());
        await CheckAsync("A", 3);

        Assert.True(workspace.Redo());
        Assert.False(workspace.Redo());
        await CheckAsync("B", 4);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "D", ModelRole.Character));
        workspace.Save(Path.Combine(_tempDir, "local.pma"), Ct);
        await CheckAsync("D", 5);
        var rejected = await client.SubmitAsync("character.rename", JsonSerializer.Serialize(rename),
            "late", document, 4, ["character.write"], Ct);
        Assert.Equal(CommandErrorCode.RevisionConflict, rejected.Error?.Code);
        await CheckAsync("D", 5);

        workspace.New();
        var switched = new ProjectRevision(workspace.DocumentId.ToString("D"), 0);
        Assert.NotEqual(document, switched.DocumentId);
        Assert.Equal(switched, service.Coordinator.RevisionState.Current);
        await peer.CallAsync("character.rename", rename, Target("old", new ProjectRevision(document, 5)),
            McpErrorCode.RevisionConflict);
        var events = (await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events;
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], events.Select(e => e.Sequence).ToArray());
        Assert.Equal([RevisionMutationKind.Apply, RevisionMutationKind.Apply, RevisionMutationKind.Undo,
            RevisionMutationKind.Redo, RevisionMutationKind.Apply, RevisionMutationKind.SwitchDocument],
            events.Select(e => e.MutationKind).ToArray());
        for (int i = 0; i < 5; i++)
            Assert.Equal(new ProjectRevision(document, i + 1), events[i].Revision);
        Assert.Equal(switched, events[^1].Revision);
    }

    [Fact]
    public async Task LocalHistory_UndoBeforeUiDispatchRejectsAnAlreadyQueuedRename()
    {
        using var workspace = CreateWorkspace();
        var path = WriteMinimalRiggedPmx("queued.pmx");
        var objectId = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "A", ModelRole.Character));
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "B", ModelRole.Character));
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        var target = service.Coordinator.RevisionState.Current;
        workspace.UiThreadMarshaler = work =>
        {
            workspace.UiThreadMarshaler = null;
            Assert.True(workspace.Undo());
            return work();
        };

        try
        {
            await peer.CallAsync("character.rename", new { objectId, name = "C" },
                Target("queued", target), McpErrorCode.RevisionConflict);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        var models = Content(await peer.CallAsync("character.list")).GetProperty("models");
        Assert.Equal("A", Assert.Single(models.EnumerateArray()).GetProperty("name").GetString());
        Assert.True(workspace.CanRedo);
        Assert.Equal(new ProjectRevision(target.DocumentId, 1), service.Coordinator.RevisionState.Current);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task LocalHistory_CancelledCommandAndItsRollbackPublishNothingThenRetryCommitsOnce()
    {
        using var workspace = CreateWorkspace();
        var path = WriteMinimalRiggedPmx("cancel.pmx");
        var objectId = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "A", ModelRole.Character));
        var undoId = workspace.TopUndoEntryId;
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        var before = service.Coordinator.RevisionState.Current;
        var rename = new { objectId, name = "B" };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        void CancelOnChange(object? sender, EventArgs args) => cancellation.Cancel();
        workspace.Changed += CancelOnChange;
        try
        {
            var result = await service.Coordinator.SubmitAsync(new CommandEnvelope(CommandProtocolVersion.V1,
                "retry", "character.rename", "writer", CommandScopeSet.Of("character.write"),
                documentId: before.DocumentId, expectedRevision: 0, payloadJson: JsonSerializer.Serialize(rename)),
                cancellation.Token);
            Assert.Equal(CommandErrorCode.Cancelled, result.Error?.Code);
        }
        finally
        {
            workspace.Changed -= CancelOnChange;
        }

        Assert.Equal(before, service.Coordinator.RevisionState.Current);
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);
        Assert.Equal(undoId, workspace.TopUndoEntryId);
        Assert.False(workspace.CanRedo);
        var models = Content(await peer.CallAsync("character.list")).GetProperty("models");
        Assert.Equal("A", Assert.Single(models.EnumerateArray()).GetProperty("name").GetString());
        var retry = await peer.CallAsync("character.rename", rename, Target("retry", before));
        Assert.False(retry.GetProperty("_meta").GetProperty("replayedFromLedger").GetBoolean());
        Assert.Equal(1, service.Coordinator.RevisionState.Revision);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.True(workspace.Undo());
        Assert.Equal(undoId, workspace.TopUndoEntryId);
        Assert.Equal(2, service.Coordinator.RevisionState.Revision);
        Assert.Equal(2, service.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task LocalHistory_UndoAfterUiCommitKeepsReceiptAndEventsInMutationOrder()
    {
        using var workspace = CreateWorkspace();
        var path = WriteMinimalRiggedPmx("late.pmx");
        var objectId = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "A", ModelRole.Character));
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        var before = service.Coordinator.RevisionState.Current;
        // Perform a local undo after the UI owner commits, before the command continuation runs.
        workspace.UiThreadMarshaler = async work =>
        {
            workspace.UiThreadMarshaler = null;
            await work();
            Assert.True(workspace.Undo());
        };

        var args = new { objectId, name = "B" };
        var request = Target("rename", before);
        var response = await peer.CallAsync("character.rename", args, request);
        Assert.Equal(1, response.GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
        var replay = await peer.CallAsync("character.rename", args, request);
        Assert.True(replay.GetProperty("_meta").GetProperty("replayedFromLedger").GetBoolean());
        Assert.Equal(1, replay.GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
        var models = Content(await peer.CallAsync("character.list")).GetProperty("models");
        Assert.Equal("A", Assert.Single(models.EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(new ProjectRevision(before.DocumentId, 2), service.Coordinator.RevisionState.Current);
        await using var observer = new YukioriCommandClient(listener.ConnectClient());
        await observer.ConnectAsync(service.PrimarySessionToken, Ct);
        var events = (await observer.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events;
        Assert.Equal(["character.rename", "scene.undo"], events.Select(e => e.CommandName).ToArray());
        Assert.Equal([1L, 2L], events.Select(e => e.Revision.Revision).ToArray());
    }

    [Fact]
    public async Task Mcp_InvalidSecondKeyframeCannotCommitTheFirstAndCorrectedBatchUndoesTogether()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        var state = service.Coordinator.RevisionState;
        var added = await peer.CallAsync("character.add", new
        {
            sourcePath = WriteMinimalRiggedPmx("rig.pmx"), role = "Character"
        }, Target("add", state.Current));
        var objectId = Content(added).GetProperty("objectId").GetGuid();
        var prior = state.Current;
        var history = workspace.TopUndoEntryId;
        object Batch(int[] second) => new
        {
            objectId,
            keyframes = new[]
            {
                new { boneName = "root", frame = 6, translation = new[] { 1, 2, 3 } },
                new { boneName = "root", frame = 9, translation = second }
            }
        };
        async Task<int> CountAsync() =>
            Content(await peer.CallAsync("motion.get", new { objectId })).GetProperty("boneKeyframeCount").GetInt32();

        await peer.CallAsync("motion.bone.set", Batch([4, 5]), Target("invalid", prior), McpErrorCode.InvalidParams);
        Assert.Equal(0, await CountAsync());
        Assert.Equal(prior, state.Current);
        Assert.Equal(history, workspace.TopUndoEntryId);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);

        await peer.CallAsync("motion.bone.set", Batch([4, 5, 6]), Target("corrected", prior));
        Assert.Equal(2, await CountAsync());
        Assert.Equal(2, service.Coordinator.EventStream.LatestSequence);
        await peer.CallAsync("scene.undo", meta: Target("undo", state.Current));
        Assert.Equal(0, await CountAsync());
        Assert.Equal(history, workspace.TopUndoEntryId);
        Assert.Equal(3, service.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task Mcp_CancellingStreamRunClosesChallengesWithoutStoppingTheHost()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var before = service.Coordinator.RevisionState.Current;
        var pending = await peer.CallAsync("scene.new", meta: Target("reset", before), error: McpErrorCode.ConfirmationRequired);
        var id = pending.GetProperty("data").GetProperty("challengeId").GetString()!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.Bridge.RunAsync(new CancellationToken(true)));
        Assert.Equal(McpSessionState.Closed, peer.Bridge.Session.State);
        Assert.False(peer.Bridge.Confirmations.Approve(id, "editor").Succeeded);
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);
        await using var resumed = new McpPeer(service);
        await resumed.InitializeAsync();
        var snapshot = Content(await resumed.CallAsync("scene.snapshot"));
        Assert.Equal(before.DocumentId, snapshot.GetProperty("documentId").GetString());
    }

    [Fact]
    public async Task Mcp_DenialCancellationAndExpiryLeaveDocumentIntactUntilFreshApproval()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        var clock = new ManualTimeProvider();
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.FullControl, clock);
        await peer.InitializeAsync();
        var state = service.Coordinator.RevisionState;
        var prior = state.Current;
        var authority = peer.Bridge.Confirmations;

        async Task<string> ChallengeAsync()
        {
            var response = await peer.CallAsync("scene.new", meta: Target("reset", prior), error: McpErrorCode.ConfirmationRequired);
            return response.GetProperty("data").GetProperty("challengeId").GetString()!;
        }

        object Approved(string challengeId)
        {
            var approved = authority.Approve(challengeId, "editor");
            Assert.True(approved.Succeeded);
            return Target("reset", prior, new { challengeId, token = approved.PlaintextToken });
        }

        var denied = await ChallengeAsync();
        Assert.True(authority.Deny(denied, "editor").Succeeded);
        await peer.CallAsync("scene.new", meta: Target("reset", prior, new { challengeId = denied, token = "unused" }),
            error: McpErrorCode.ConfirmationDenied);
        var id = await ChallengeAsync();
        var cancelled = Approved(id);
        Assert.True(authority.Cancel(id).Succeeded);
        await peer.CallAsync("scene.new", meta: cancelled, error: McpErrorCode.ConfirmationCancelled);
        var narrowed = Approved(await ChallengeAsync());
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.ReadOnly);
        await peer.CallAsync("scene.new", meta: narrowed, error: McpErrorCode.Unauthorized);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        await peer.CallAsync("scene.new", meta: narrowed, error: McpErrorCode.ConfirmationCancelled);
        var expired = Approved(await ChallengeAsync());
        clock.Advance(TimeSpan.FromMinutes(3));
        await peer.CallAsync("scene.new", meta: expired, error: McpErrorCode.ConfirmationExpired);
        Assert.Equal(prior, state.Current);
        Assert.Equal(prior.DocumentId, workspace.DocumentId.ToString("D"));
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);

        var reset = await peer.CallAsync("scene.new", meta: Approved(await ChallengeAsync()));
        Assert.Equal(workspace.DocumentId, Content(reset).GetProperty("documentId").GetGuid());
        Assert.NotEqual(prior.DocumentId, state.DocumentId);
        Assert.Equal(new ProjectRevision(workspace.DocumentId.ToString("D"), 0), state.Current);
        await peer.CallAsync("scene.settings.update", new { width = 1232 }, Target("old", prior), McpErrorCode.RevisionConflict);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.False(workspace.CanUndo);
    }
}
