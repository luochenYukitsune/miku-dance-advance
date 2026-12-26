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
    [InlineData("motion.morph.set", McpAuthorizationPreset.AssistedAuthoring)]
    [InlineData("motion.morph.set", McpAuthorizationPreset.Custom)]
    [InlineData("motion.bone.set", McpAuthorizationPreset.FullControl)]
    [InlineData("motion.ik.set", McpAuthorizationPreset.FullControl)]
    [InlineData("camera.set", McpAuthorizationPreset.FullControl)]
    public async Task Mcp_Authorization_KeyReplacementRequiresApprovalBoundToContent(string tool, McpAuthorizationPreset preset)
    {
        using var ws = CreateWorkspace();
        var objectId = SeedActor(ws);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        var policy = preset == McpAuthorizationPreset.FullControl
            ? McpAuthorizationPolicy.FullControl
            : McpAuthorizationPolicy.AssistedAuthoring;
        await using var peer = new McpPeer(host, policy);
        await peer.InitializeAsync();

        var doc = ws.DocumentId.ToString("D");
        var initial = new ProjectRevision(doc, 0);
        var target = new ProjectRevision(doc, 1);
        var input = KeyPayload(tool, objectId, 1);
        // New MDA projects already have a frame-zero camera key.
        object? approval = null;
        if (tool == "camera.set")
        {
            Assert.Equal(1, Content(await peer.CallAsync("camera.get")).GetProperty("keyframeCount").GetInt32());
            approval = Permit(peer, await Ask(peer, tool, input, "first", initial));
        }
        var first = await peer.CallAsync(tool, input, Target("first", initial, approval));
        Assert.Equal(target, Received(first));
        await AssertSingleKeyAsync(peer, tool, objectId, target, replaced: false);
        var undo = ws.TopUndoEntryId;
        if (preset == McpAuthorizationPreset.Custom)
        {
            peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(
                allowedScopes: CommandScopeSet.Of(McpScopes.MotionRead, McpScopes.MotionWrite),
                confirmationRequiredTools: ["mda." + tool]));
            var metadata = (await peer.ListAsync())["mda." + tool].GetProperty("annotations");
            Assert.True(metadata.GetProperty("requiresConfirmation").GetBoolean());
        }

        var replacement = KeyPayload(tool, objectId, 2);
        var key = await Ask(peer, tool, replacement, "mismatch", target);
        var wrong = Target("mismatch", target, Permit(peer, key));
        await peer.CallAsync(tool, KeyPayload(tool, objectId, 3), wrong, McpErrorCode.ConfirmationInvalid);
        Assert.Equal(undo, ws.TopUndoEntryId);
        await AssertSingleKeyAsync(peer, tool, objectId, target, replaced: false);

        var fresh = await Ask(peer, tool, replacement, "replace", target);
        Assert.Equal(undo, ws.TopUndoEntryId);
        await AssertSingleKeyAsync(peer, tool, objectId, target, replaced: false);
        var result = await peer.CallAsync(tool, replacement, Target("replace", target, Permit(peer, fresh)));
        Assert.Equal(new ProjectRevision(doc, 2), Received(result));
        if (tool == "camera.set")
        {
            Assert.True(Content(result).GetProperty("registeredKeyframe").GetBoolean());
            Assert.Equal(0, Content(result).GetProperty("frame").GetInt32());
        }
        await AssertSingleKeyAsync(peer, tool, objectId, Received(result), replaced: true);

        if (preset == McpAuthorizationPreset.Custom)
            peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring);
        var back = await ConfirmUndoAsync(peer, ws, "back", Received(result));
        Assert.Equal(undo, ws.TopUndoEntryId);
        await AssertSingleKeyAsync(peer, tool, objectId, Received(back), replaced: false);
    }

    // Version 3 changes the arguments at the same frame after version 2 was approved.
    private static object KeyPayload(string tool, Guid objectId, int version) => tool switch
    {
        "motion.morph.set" => Morph(objectId, 7, version switch { 1 => 0.25f, 2 => 0.75f, _ => 0.5f }),
        "motion.bone.set" => new
        {
            objectId, keyframes = new[] { new { boneName = "root", frame = 0, translation = new[] { version, 0, 0 } } }
        },
        "motion.ik.set" when version == 3 => new { objectId, frame = 0, visible = false, switches = new { root = false } },
        "motion.ik.set" => new { objectId, frame = 0, visible = version == 1 },
        "camera.set" => new
        {
            lookAt = new[] { 0, 2, 0 }, angleRadians = new[] { 0, 0, 0 }, distance = 20,
            fovDegrees = 40 + version, registerKeyframe = true, frame = 0
        },
        _ => throw new ArgumentOutOfRangeException(nameof(tool))
    };

    private static async Task AssertSingleKeyAsync(
        McpPeer peer, string tool, Guid objectId, ProjectRevision revision, bool replaced)
    {
        if (tool == "camera.set")
        {
            var camera = await peer.CallAsync("camera.get");
            Assert.Equal(revision, Received(camera));
            Assert.Equal(1, Content(camera).GetProperty("keyframeCount").GetInt32());
            Assert.Equal(replaced ? 42f : 41f, Content(camera).GetProperty("fovDegrees").GetSingle());
            return;
        }

        var reply = await peer.CallAsync("motion.get", new { objectId });
        Assert.Equal(revision, Received(reply));
        JsonElement Row(string field) => Assert.Single(Content(reply).GetProperty(field).EnumerateArray());
        switch (tool)
        {
            case "motion.morph.set":
                var morph = Row("morphKeyframes");
                Assert.Equal(7, morph.GetProperty("frame").GetInt32());
                Assert.Equal("smile", morph.GetProperty("morphName").GetString());
                Assert.Equal(replaced ? 0.75f : 0.25f, morph.GetProperty("weight").GetSingle());
                break;
            case "motion.bone.set":
                var bone = Row("boneKeyframes");
                Assert.Equal(0, bone.GetProperty("frame").GetInt32());
                Assert.Equal("root", bone.GetProperty("boneName").GetString());
                Assert.Equal(replaced ? 2f : 1f, bone.GetProperty("translation")[0].GetSingle());
                break;
            case "motion.ik.set":
                var ik = Row("ikKeyframes");
                Assert.Equal(0, ik.GetProperty("frame").GetInt32());
                Assert.Equal(!replaced, ik.GetProperty("visible").GetBoolean());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(tool));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mcp_Authorization_RedoOfDeletionChecksCurrentRightsBeforeFreshApproval(bool keepAnotherActor)
    {
        using var ws = CreateWorkspace();
        var objectId = SeedActor(ws);
        var remaining = new List<Guid>();
        if (keepAnotherActor)
        {
            var path = WriteMinimalRiggedPmx("keep.pmx");
            remaining.Add(ws.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character));
        }
        var all = new[] { objectId }.Concat(remaining).ToArray();
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var doc = ws.DocumentId.ToString("D");
        async Task<Guid[]> Actors(long revision)
        {
            var reply = await peer.CallAsync("character.list");
            Assert.Equal(new ProjectRevision(doc, revision), Received(reply));
            return Content(reply).GetProperty("models").EnumerateArray()
                .Select(m => m.GetProperty("objectId").GetGuid()).ToArray();
        }
        Assert.Equal(all, await Actors(0));
        var target = new ProjectRevision(doc, 0);
        var args = new { objectId };
        var id = await Ask(peer, "character.remove", args, "drop", target);
        var result = await peer.CallAsync("character.remove", args, Target("drop", target, Permit(peer, id)));
        Assert.Equal(remaining.ToArray(), await Actors(1));
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(
            allowAllScopes: true, deniedTools: ["mda.character.add"]));
        await peer.CallAsync("scene.undo", meta: Target("back", Received(result)), error: McpErrorCode.Unauthorized);
        Assert.Equal(remaining.ToArray(), await Actors(1));
        Assert.Equal(1, host.Coordinator.EventStream.LatestSequence);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var back = await ConfirmUndoAsync(peer, ws, "back", Received(result));
        Assert.Equal(all, await Actors(2));
        var restored = new ProjectRevision(doc, 2);
        Assert.Equal(restored, Received(back));
        var redoEntry = ws.TopRedoEntryId;

        var session = peer.Bridge.Session;
        var restricted = CommandScopeSet.Of(McpScopes.SceneRead, McpScopes.SceneWrite, McpScopes.CharacterRead);
        void Limit(bool denyRedo) => session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(
            allowedScopes: restricted,
            deniedScopes: CommandScopeSet.Of(McpScopes.CharacterWrite),
            deniedTools: denyRedo ? ["mda.character.remove", "mda.scene.redo"] : ["mda.character.remove"]));

        Limit(true);
        await peer.CallAsync("scene.redo", null, Target("blocked", restored), McpErrorCode.Unauthorized);
        Assert.Equal(all, await Actors(2));
        Assert.Equal(redoEntry, ws.TopRedoEntryId);

        Limit(false);
        await peer.CallAsync("character.remove", args, Target("again", restored), McpErrorCode.Unauthorized);
        await peer.CallAsync("scene.redo", null, Target("restricted", restored), McpErrorCode.Unauthorized);
        Assert.Equal(all, await Actors(2));
        Assert.Equal(redoEntry, ws.TopRedoEntryId);

        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowedScopes: CommandScopeSet.Of(
            McpScopes.SceneRead, McpScopes.SceneWrite, McpScopes.CharacterRead, McpScopes.CharacterWrite)));
        var fresh = await Ask(peer, "scene.redo", new { }, "redo", restored);
        Assert.Equal(all, await Actors(2));
        Assert.Equal(redoEntry, ws.TopRedoEntryId);
        var redo = await peer.CallAsync("scene.redo", meta: Target("redo", restored, Permit(peer, fresh)));
        Assert.True(Content(redo).GetProperty("applied").GetBoolean());
        Assert.Equal(new ProjectRevision(doc, 3), Received(redo));
        Assert.Equal(remaining.ToArray(), await Actors(3));
        Assert.Equal(redoEntry, ws.TopUndoEntryId);
    }

    [Fact]
    public async Task Mcp_UndoAddRequiresDeletePermissionAndCannotFollowAChangedStack()
    {
        using var ws = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var initial = host.Coordinator.RevisionState.Current;
        var added = await peer.CallAsync("character.add", new
        {
            sourcePath = WriteMinimalRiggedPmx("rig.pmx"), role = "Character"
        }, Target("actor", initial));
        var state = Received(added);
        var entry = ws.TopUndoEntryId;
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(
            CommandScopeSet.Of(McpScopes.SceneWrite, McpScopes.CharacterWrite), deniedTools: ["mda.character.remove"]));
        await peer.CallAsync("scene.undo", meta: Target("undo", state), error: McpErrorCode.Unauthorized);
        Assert.Equal(entry, ws.TopUndoEntryId);
        Assert.Equal(1, host.Coordinator.EventStream.LatestSequence);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var old = Permit(peer, await Ask(peer, "scene.undo", new { }, "undo", state));
        await peer.CallAsync("scene.settings.update", new { width = 1432 }, Target("width", state));
        var newer = ws.TopUndoEntryId;
        Assert.NotEqual(entry, newer);
        await peer.CallAsync("scene.undo", meta: Target("undo", state, old), error: McpErrorCode.RevisionConflict);
        Assert.Equal(newer, ws.TopUndoEntryId);
        Assert.Equal(2, host.Coordinator.EventStream.LatestSequence);
        Assert.True(ws.Undo());
        Assert.Equal(entry, ws.TopUndoEntryId);
        await ConfirmUndoAsync(peer, ws, "retry", host.Coordinator.RevisionState.Current);
        Assert.Equal(entry, ws.TopRedoEntryId);
    }

    [Theory]
    [InlineData("lighting.main.set")]
    [InlineData("lighting.self_shadow.set")]
    [InlineData("camera.set")]
    public async Task Mcp_OnlyRegisteringOverAnExistingSceneKeyRequiresApproval(string tool)
    {
        using var ws = CreateWorkspace();
        SeedActor(ws);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        object Pose(bool registerKeyframe, int frame, int n) => tool switch
        {
            "camera.set" => new { registerKeyframe, frame, lookAt = new[] { 0, n, 0 },
                angleRadians = new[] { 0, 0, 0 }, distance = 20, fovDegrees = 40 + n },
            "lighting.main.set" => new { registerKeyframe, frame, color = new[] { 1f, n / 4f, 0f },
                direction = new[] { 0, -1, 0 } },
            _ => new { registerKeyframe, frame, mode = 1, distance = 100 + n }
        };
        var state = host.Coordinator.RevisionState;
        await peer.CallAsync(tool, Pose(false, 0, 1), Target("pose", state.Current));
        await peer.CallAsync(tool, Pose(true, 11, 1), Target("insert", state.Current));
        var prior = state.Current;
        var top = ws.TopUndoEntryId;
        var replacement = Pose(true, 11, 2);
        var approve = Permit(peer, await Ask(peer, tool, replacement, "replace", prior));
        Assert.Equal(top, ws.TopUndoEntryId);
        Assert.Equal(2, host.Coordinator.EventStream.LatestSequence);
        await peer.CallAsync(tool, Pose(true, 12, 2), Target("replace", prior, approve), McpErrorCode.ConfirmationInvalid);
        Assert.Equal(top, ws.TopUndoEntryId);
        var other = Permit(peer, await Ask(peer, tool, replacement, "replace", prior));
        var token = Permit(peer, await Ask(peer, tool, replacement, "stale", prior));
        await peer.CallAsync(tool, replacement, Target("replace", prior, other));
        await peer.CallAsync(tool, replacement, Target("stale", prior, token), McpErrorCode.RevisionConflict);
        Assert.Equal(3, host.Coordinator.EventStream.LatestSequence);
        Assert.Equal(3, state.Current.Revision);
    }

    [Theory]
    [InlineData("motion.morph", false)]
    [InlineData("motion.morph", true)]
    [InlineData("motion.bone", false)]
    [InlineData("motion.bone", true)]
    public async Task Mcp_UndoChecksEachDistinctTrackEffectBeforeAskingForApproval(string track, bool mixed)
    {
        using var workspace = CreateWorkspace();
        var objectId = SeedActor(workspace);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.AssistedAuthoring);
        await peer.InitializeAsync();
        var state = host.Coordinator.RevisionState;
        string set = track + ".set";
        object Key(int frame, float value) => track == "motion.bone"
            ? new { boneName = "root", frame, translation = new[] { value, 0, 0 } }
            : new { morphName = "smile", frame, weight = value };
        object Payload(params object[] keyframes) => new { objectId, keyframes };
        await peer.CallAsync(set, Payload(Key(13, .125f)), Target("seed", state.Current));
        var prior = workspace.TopUndoEntryId;
        var change = mixed ? Payload(Key(13, .625f), Key(29, .375f)) : Payload(Key(13, .625f));
        object approval = Permit(peer, await Ask(peer, set, change, "change", state.Current));
        await peer.CallAsync(set, change, Target("change", state.Current, approval));
        var after = state.Current;
        var top = workspace.TopUndoEntryId;
        Assert.NotEqual(prior, top);

        void Deny(string operation) => peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(
            CommandScopeSet.Of(McpScopes.MotionWrite, McpScopes.MotionRead, McpScopes.SceneWrite, McpScopes.SceneRead),
            deniedTools: ["mda." + track + "." + operation]));

        async Task CheckDenied()
        {
            await peer.CallAsync("scene.undo", meta: Target("back", after), error: McpErrorCode.Unauthorized);
            Assert.Equal(after, state.Current);
            Assert.Equal(top, workspace.TopUndoEntryId);
            Assert.False(workspace.CanRedo);
            Assert.Equal(2, host.Coordinator.EventStream.LatestSequence);
        }

        Deny("set");
        await CheckDenied();
        Deny("remove");
        if (mixed)
        {
            await CheckDenied();
            peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring);
        }
        // A pure replacement restores a value without removing any address.
        await ConfirmUndoAsync(peer, workspace, "back", after);
        Assert.Equal(prior, workspace.TopUndoEntryId);
        Assert.Equal(top, workspace.TopRedoEntryId);
        var motion = Content(await peer.CallAsync("motion.get", new { objectId }));
        bool bone = track == "motion.bone";
        var key = Assert.Single(motion.GetProperty(bone ? "boneKeyframes" : "morphKeyframes").EnumerateArray());
        Assert.Equal(13, key.GetProperty("frame").GetInt32());
        Assert.Equal(.125f, (bone ? key.GetProperty("translation")[0] : key.GetProperty("weight")).GetSingle());
        Assert.Equal(3, host.Coordinator.EventStream.LatestSequence);
    }
}
