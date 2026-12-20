// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    [Theory]
    [InlineData("character.list", true)]
    [InlineData("character.list", false)]
    [InlineData("scene.snapshot", true)]
    [InlineData("scene.snapshot", false)]
    [InlineData("camera.get", true)]
    [InlineData("camera.get", false)]
    [InlineData("motion.get", true)]
    [InlineData("motion.get", false)]
    [InlineData("lighting.get", true)]
    [InlineData("lighting.get", false)]
    [InlineData("export.validate", true)]
    [InlineData("export.validate", false)]
    public async Task ReadCapture_McpPairsDataWithRevisionAcrossLocalUndo(string command, bool undoBeforeCapture)
    {
        using var workspace = CreateWorkspace();
        var path = WriteMinimalRiggedPmx("capture.pmx");
        var objectId = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "A", ModelRole.Character));
        await PrepareReadStatesAsync(workspace, objectId, command);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        object args = command switch
        {
            "motion.get" => new { objectId },
            "export.validate" => new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "capture.png"), startFrame = 0, endFrame = 0 },
            _ => new { }
        };

        async Task CheckAsync(string commandId, bool undone, bool replay = false)
        {
            var response = await peer.CallAsync(command, args, new { commandId });
            var meta = response.GetProperty("_meta");
            var revision = meta.GetProperty("revision");
            Assert.Equal(workspace.DocumentId, revision.GetProperty("documentId").GetGuid());
            Assert.Equal(undone ? 1L : 0L, revision.GetProperty("revision").GetInt64());
            Assert.Equal(replay, meta.GetProperty("replayedFromLedger").GetBoolean());
            CheckReadContent(command, Content(response), undone);
        }

        await CheckAsync("initial", false);
        InterleaveOnOwner(workspace, undoBeforeCapture, () => Assert.True(workspace.Undo()));
        await CheckAsync("interleaved", undoBeforeCapture);
        await CheckAsync("latest", true);
        await CheckAsync("interleaved", undoBeforeCapture, replay: true);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.Equal(1, service.Coordinator.RevisionState.Revision);
    }

    private static async Task PrepareReadStatesAsync(EditorProjectWorkspace workspace, Guid objectId, string command)
    {
        // Author two distinct states before attaching the service. Both capture timings start at B@0.
        using var setup = HostCommandDispatcher.CreateCoordinator(new EditorWorkspaceCommandHostAdapter(workspace));
        async Task PrepareAsync(string operation, object payload)
        {
            var result = await setup.SubmitAsync(new CommandEnvelope(CommandProtocolVersion.V1,
                Guid.NewGuid().ToString("N"), operation, "author", CommandDomainScopes.All,
                documentId: workspace.DocumentId.ToString("D"), payloadJson: JsonSerializer.Serialize(payload)), Ct);
            Assert.True(result.Succeeded, result.Error?.ToString());
        }
        switch (command)
        {
            case "camera.get":
                foreach (int fov in new[] { 40, 50 })
                    await PrepareAsync("camera.set", new
                    {
                        lookAt = new[] { 0, 1, 2 }, angleRadians = new[] { 0, 0, 0 }, distance = 20, fovDegrees = fov
                    });
                break;
            case "motion.get":
                await PrepareAsync("motion.bone.set", new
                {
                    objectId, keyframes = new[] { new { boneName = "root", frame = 6, translation = new[] { 1, 2, 3 } } }
                });
                break;
            case "lighting.get":
                foreach (float ev in new[] { 1f, 2f })
                    await PrepareAsync("lighting.settings.set", new { environmentStrength = 1f, exposureEv = ev });
                break;
            case "scene.snapshot":
            case "export.validate":
                workspace.Edit(edit => edit.Settings = edit.Settings with { Width = 1280 });
                workspace.Edit(edit => edit.Settings = edit.Settings with { Width = 1440 });
                break;
            case "character.list":
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "B", ModelRole.Character));
                break;
        }
    }

    private static void CheckReadContent(string command, JsonElement value, bool undone)
    {
        switch (command)
        {
            case "character.list":
                Assert.Equal(undone ? "A" : "B", Assert.Single(value.GetProperty("models").EnumerateArray()).GetProperty("name").GetString());
                break;
            case "motion.get":
                Assert.Equal(undone ? 0 : 1, value.GetProperty("boneKeyframeCount").GetInt32());
                break;
            case "camera.get":
                Assert.Equal(undone ? 40f : 50f, value.GetProperty("fovDegrees").GetSingle());
                break;
            case "lighting.get":
                Assert.Equal(undone ? 1f : 2f, value.GetProperty("settings").GetProperty("exposureEv").GetSingle());
                break;
            case "scene.snapshot":
                Assert.Equal(undone ? 1280 : 1440, value.GetProperty("settings").GetProperty("width").GetInt32());
                break;
            case "export.validate":
                Assert.Equal(undone ? 1280 : 1440, value.GetProperty("width").GetInt32());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }
    }

    [Fact]
    public async Task ReadCapture_ProjectSwitchAfterCaptureRetainsOldDataAndIdentity()
    {
        using var workspace = CreateWorkspace();
        var path = WriteMinimalRiggedPmx("switch.pmx");
        var id = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service);
        await peer.InitializeAsync();
        var old = workspace.DocumentId;
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(id, "B", ModelRole.Character));
        InterleaveOnOwner(workspace, beforeCapture: false, workspace.New);

        var captured = await peer.CallAsync("character.list");
        CheckReadContent("character.list", Content(captured), undone: false);
        var stamp = captured.GetProperty("_meta").GetProperty("revision");
        Assert.Equal(old, stamp.GetProperty("documentId").GetGuid());
        Assert.Equal(1, stamp.GetProperty("revision").GetInt64());

        var fresh = await peer.CallAsync("scene.snapshot");
        Assert.NotEqual(old, workspace.DocumentId);
        Assert.Equal(workspace.DocumentId, Content(fresh).GetProperty("documentId").GetGuid());
        Assert.Equal(0, Content(fresh).GetProperty("modelCount").GetInt32());
        var next = fresh.GetProperty("_meta").GetProperty("revision");
        Assert.Equal(workspace.DocumentId, next.GetProperty("documentId").GetGuid());
        Assert.Equal(0, next.GetProperty("revision").GetInt64());
        Assert.Equal(2, service.Coordinator.EventStream.LatestSequence);
    }

    private static void InterleaveOnOwner(EditorProjectWorkspace workspace, bool beforeCapture, Action change)
    {
        workspace.UiThreadMarshaler = async work =>
        {
            workspace.UiThreadMarshaler = null;
            if (beforeCapture)
                change();
            await work();
            if (!beforeCapture)
                change();
        };
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ReadCapture_IpcHonorsExplicitRevisionAndKeepsTheReadReceipt(bool before, bool bound)
    {
        using var workspace = CreateWorkspace();
        var path = WriteMinimalRiggedPmx("ipc-read.pmx");
        var objectId = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "A", ModelRole.Character));
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(objectId, "B", ModelRole.Character));
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var session = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        InterleaveOnOwner(workspace, before, () => Assert.True(workspace.Undo()));
        var read = await client.SubmitAsync("character.list", commandId: "read",
            documentId: session.DocumentId, expectedRevision: bound ? 0 : null, cancellationToken: Ct);
        if (before && bound)
        {
            Assert.Equal(CommandErrorCode.RevisionConflict, read.Error?.Code);
        }
        else
        {
            Assert.True(read.Succeeded, read.Error?.ToString());
            Assert.Equal(new ProjectRevision(session.DocumentId, before ? 1 : 0), read.Revision);
            Assert.Equal(before ? "A" : "B", Name(read));
        }
        var fresh = await client.ListCharactersAsync(cancellationToken: Ct);
        Assert.Equal(new ProjectRevision(session.DocumentId, 1), fresh.Revision);
        Assert.Equal("A", Name(fresh));
        var stale = await client.SubmitAsync("character.rename", JsonSerializer.Serialize(new { objectId, name = "C" }),
            "stale", session.DocumentId, 0, cancellationToken: Ct);
        Assert.Equal(CommandErrorCode.RevisionConflict, stale.Error?.Code);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);

        static string? Name(CommandResultEnvelope result)
        {
            using var doc = JsonDocument.Parse(result.ResultJson!);
            return Assert.Single(doc.RootElement.GetProperty("models").EnumerateArray()).GetProperty("name").GetString();
        }
    }
}
