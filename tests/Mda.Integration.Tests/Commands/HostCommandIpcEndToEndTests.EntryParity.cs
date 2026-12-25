// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Formats;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    public enum EditDomain { Motion, Camera, Lighting, Scene }
    public enum EditEntry { Editor, Plugin, Batch, Live }

    public static IEnumerable<TheoryDataRow<EditDomain, EditEntry>> EntryCases() =>
        from domain in Enum.GetValues<EditDomain>()
        from entry in Enum.GetValues<EditEntry>()
        select new TheoryDataRow<EditDomain, EditEntry>(domain, entry);

    [Theory]
    [MemberData(nameof(EntryCases))]
    public async Task EntryParity_EditHasOneEventAndOneHistoryStep(EditDomain domain, EditEntry entry)
    {
        var cache = Environment.GetEnvironmentVariable("ModernCacheRoot")!;
        Assert.StartsWith(Path.Combine(cache, "editor-tests") + Path.DirectorySeparatorChar,
            EditorUserDataPaths.Current.RootDirectory, StringComparison.OrdinalIgnoreCase);
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        var before = workspace.TopUndoEntryId;
        var doc = workspace.DocumentId.ToString("D");
        var (read, write, command) = domain switch
        {
            EditDomain.Motion => (CommandScopes.MotionRead, CommandScopes.MotionWrite, "motion.morph.set"),
            EditDomain.Camera => (CommandScopes.CameraRead, CommandScopes.CameraWrite, "camera.set"),
            EditDomain.Lighting => (CommandScopes.LightingRead, CommandScopes.LightingWrite, "lighting.main.set"),
            EditDomain.Scene => (CommandScopes.SceneRead, CommandScopes.SceneWrite, "scene.settings.update"),
            _ => throw new ArgumentOutOfRangeException(nameof(domain))
        };
        var api = EntryService(workspace, domain);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions { DefaultGrantedScopes = CommandScopeSet.Of(read, write) });
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        Assert.Equal(doc, (await client.ConnectAsync(host.PrimarySessionToken, Ct)).DocumentId);
        await using var sub = await client.SubscribeEventsAsync(0, cancellationToken: Ct);
        await CheckState(0, false);

        if (entry == EditEntry.Editor)
            await EditInViewModel(workspace, domain);
        else if (entry == EditEntry.Plugin)
            await EditInPlugin(api, domain, id);
        else
            await CheckCommandReplayAsync(client, domain, entry, id, new("write", command,
                new(doc, 0), CommandScopeSet.Of(write), BatchPayload(domain, id)));

        var after = workspace.TopUndoEntryId;
        Assert.NotEqual(before, after);
        Assert.False(workspace.CanRedo);
        await CheckState(1, true);
        Assert.True(workspace.Undo());
        Assert.Equal(before, workspace.TopUndoEntryId);
        Assert.Equal(after, workspace.TopRedoEntryId);
        await CheckState(2, false);
        Assert.True(workspace.Redo());
        Assert.Equal(after, workspace.TopUndoEntryId);
        Assert.False(workspace.CanRedo);
        await CheckState(3, true);
        var first = entry is EditEntry.Editor or EditEntry.Plugin ? "scene.edited" : command;
        await CheckEntryEventsAsync(client, sub, doc, first);

        async Task CheckState(int revision, bool changed)
        {
            var result = domain switch
            {
                EditDomain.Motion => await client.GetMotionAsync(id, cancellationToken: Ct),
                EditDomain.Camera => await client.GetCameraAsync(cancellationToken: Ct),
                EditDomain.Lighting => await client.GetLightingAsync(cancellationToken: Ct),
                EditDomain.Scene => await client.GetSceneSnapshotAsync(cancellationToken: Ct),
                _ => throw new ArgumentOutOfRangeException(nameof(domain))
            };
            Assert.True(result.Succeeded, result.Error?.ToString());
            using var json = JsonDocument.Parse(result.ResultJson!);
            var body = json.RootElement;
            var state = await api.GetSnapshotAsync(Ct);
            Assert.Equal(new ProjectRevision(doc, revision), result.Revision);
            Assert.Equal(revision, host.Coordinator.EventStream.LatestSequence);
            Assert.Equal("A", Assert.Single(state.Scene.Models).Name);
            switch (domain)
            {
                case EditDomain.Motion:
                    AssertMotionEntry(await api.GetActorMotionAsync(id, Ct), body, changed);
                    break;
                case EditDomain.Camera:
                    AssertCameraEntry(await api.GetSceneTracksAsync(Ct), body, changed);
                    break;
                case EditDomain.Lighting:
                    AssertLightingEntry(await api.GetSceneTracksAsync(Ct), body, changed);
                    break;
                case EditDomain.Scene:
                    Assert.Equal(changed ? WorkspacePhysicsBackend.Bullet : WorkspacePhysicsBackend.HostDefault,
                        state.Settings.PhysicsBackend);
                    Assert.Equal(changed ? "Bullet" : "HostDefault",
                        body.GetProperty("settings").GetProperty("physicsBackend").GetString());
                    Assert.Equal(changed ? ProjectPhysicsBackend.Bullet : ProjectPhysicsBackend.BepuMmd,
                        workspace.Session!.Settings.Physics.EffectiveBackend);
                    break;
            }
        }
    }

    private static IWorkspaceService EntryService(EditorProjectWorkspace workspace, EditDomain domain)
    {
        var capability = domain == EditDomain.Scene
            ? PluginCapabilities.WorkspaceSettings
            : PluginCapabilities.WorkspaceAnimation;
        return workspace.CreateScopedWorkspaceService(new PluginServiceScope("example.entries",
            new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
            new HashSet<string> { PluginCapabilities.WorkspaceRead, capability }));
    }

    private static async Task CheckCommandReplayAsync(YukioriCommandClient client, EditDomain domain,
        EditEntry entry, Guid id, CommandBatchItem step)
    {
        var doc = step.Target.DocumentId;
        var options = new CommandCallOptions(step.CommandId, doc, 0, step.RequestedScopes.Scopes);
        var receipt = entry == EditEntry.Batch
            ? await SubmitOneAsync(client, step)
            : await LiveEdit(client, domain, id, options);
        Assert.True(receipt.Succeeded, receipt.Error?.ToString());
        Assert.False(receipt.ReplayedFromLedger);
        Assert.Equal(new ProjectRevision(doc, 1), receipt.Revision);
        var replay = entry == EditEntry.Batch
            ? await LiveEdit(client, domain, id, options)
            : await SubmitOneAsync(client, step);
        Assert.Equal(receipt.WithReplayFlag(), replay);
        var conflict = await client.SubmitAsync(step.CommandName, "{}", step.CommandId, doc, 0,
            step.RequestedScopes.Scopes, Ct);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflict.Error!.Code);
    }

    private static async Task<CommandResultEnvelope> SubmitOneAsync(YukioriCommandClient client, CommandBatchItem item)
    {
        var row = Assert.Single(await client.SubmitBatchAsync([item], Ct));
        Assert.Equal(item.CommandId, row.CommandId);
        Assert.Equal(item.Target, row.Target);
        Assert.Null(row.Failure);
        Assert.Equal(CommandBatchStatus.Succeeded, row.Status);
        return row.Receipt!;
    }

    private static async Task CheckEntryEventsAsync(YukioriCommandClient client, YukioriEventSubscription sub,
        string doc, string first)
    {
        var page = await client.ReplayEventsSinceAsync(0, cancellationToken: Ct);
        Assert.False(page.SnapshotResyncRequired);
        Assert.Equal([first, "scene.undo", "scene.redo"], page.Events.Select(e => e.CommandName).ToArray());
        await using var live = sub.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        for (int n = 0; n < 3; n++)
        {
            var expected = page.Events[n];
            Assert.Equal(n + 1L, expected.Sequence);
            Assert.Equal(new ProjectRevision(doc, n + 1), expected.Revision);
            Assert.True(await live.MoveNextAsync());
            Assert.False(live.Current.IsResyncRequired);
            var observed = live.Current.Event!;
            Assert.Equal(expected.CommandId, observed.CommandId);
            Assert.Equal(expected.CommandName, observed.CommandName);
            Assert.Equal(expected.Revision, observed.Revision);
            Assert.Equal(expected.Sequence, observed.Sequence);
        }
    }

    private static void AssertMotionEntry(ActorMotionSnapshot actor, JsonElement body, bool changed)
    {
        var keys = body.GetProperty("morphKeyframes").EnumerateArray().ToArray();
        Assert.Equal(changed ? 1 : 0, keys.Length);
        Assert.Equal(keys.Length, actor.MorphKeyframes.Count);
        if (changed)
        {
            var key = Assert.Single(keys);
            Assert.Equal("smile", key.GetProperty("morphName").GetString());
            Assert.Equal(9u, key.GetProperty("frame").GetUInt32());
            Assert.Equal(0.75f, key.GetProperty("weight").GetSingle());
            Assert.Equal(new MorphKeyframeData("smile", 9, 0.75f), Assert.Single(actor.MorphKeyframes));
        }
    }

    private static void AssertCameraEntry(SceneTracksSnapshot tracks, JsonElement body, bool changed)
    {
        var camera = Assert.Single(tracks.CameraKeyframes);
        var lookAt = changed ? new Vector3(2, 11, 3) : new Vector3(0, 10, 0);
        var distance = changed ? -32f : -45f;
        var fov = changed ? 48f : 30f;
        Assert.Equal(0u, camera.Frame);
        Assert.Equal(lookAt, camera.LookAt);
        Assert.Equal(Vector3.Zero, camera.AngleRadians);
        Assert.Equal(distance, camera.Distance);
        Assert.Equal(fov, camera.FovDegrees);
        Assert.True(camera.Perspective);
        Assert.Equal(1, body.GetProperty("keyframeCount").GetInt32());
        Assert.Equal(lookAt, ReadVector(body, "lookAt"));
        Assert.Equal(distance, body.GetProperty("distance").GetSingle());
        Assert.Equal(fov, body.GetProperty("fovDegrees").GetSingle());
        Assert.True(body.GetProperty("perspective").GetBoolean());
    }

    private static void AssertLightingEntry(SceneTracksSnapshot tracks, JsonElement body, bool changed)
    {
        var lights = tracks.LightKeyframes;
        var color = changed ? new Vector3(0.25f, 0.5f, 0.75f) : new Vector3(0.6f);
        var direction = changed ? new Vector3(0, -1, 0) : new Vector3(-0.5f, -1, 0.5f);
        Assert.Equal(changed ? 1 : 0, lights.Count);
        if (changed)
            Assert.Equal(new LightKeyframeData(0, color, direction), Assert.Single(lights));
        var main = body.GetProperty("mainLight");
        Assert.Equal(color, ReadVector(main, "color"));
        Assert.Equal(direction, ReadVector(main, "direction"));
    }

    private static Vector3 ReadVector(JsonElement obj, string property)
    {
        var array = obj.GetProperty(property);
        Assert.Equal(3, array.GetArrayLength());
        return new(array[0].GetSingle(), array[1].GetSingle(), array[2].GetSingle());
    }

    private static EditorSceneInspectorViewModel SceneEditor(EditorProjectWorkspace workspace)
    {
        var editor = new EditorSceneInspectorViewModel
        {
            CommitSceneMotionWithCameraParent = workspace.CommitSceneMotion,
            ConfirmSceneOverwriteAsync = _ => Task.FromResult(true)
        };
        editor.SetPmmCameraContext(workspace.Session);
        editor.SetSceneMotion(workspace.Session!.CaptureAuthoredContent().SceneMotion);
        return editor;
    }

    private static async Task EditInViewModel(EditorProjectWorkspace workspace, EditDomain domain)
    {
        if (domain == EditDomain.Scene)
        {
            // The physics menu commits this selection directly to the workspace.
            workspace.SetPhysicsBackend(ProjectPhysicsBackend.Bullet);
            return;
        }
        if (domain == EditDomain.Motion)
        {
            var actor = Assert.Single(workspace.Motions);
            var animation = new EditorAnimationViewModel { CommitMotion = workspace.CommitMotion };
            animation.SetActor(actor.ObjectId, actor.Model, actor.Motion, "A", actor.Detachment);
            animation.CurrentFrame = 9;
            var result = await animation.RegisterMorphBatchAsync([(0, 0.75f)]);
            Assert.True(result.Applied, result.Reason);
            return;
        }

        var editor = SceneEditor(workspace);
        if (domain == EditDomain.Camera)
        {
            editor.SetCameraDraft(new PmmCameraPose(new(2, 11, 3), Vector3.Zero, -32, 48, true));
            Assert.True(editor.CanRegisterCamera);
            await editor.RegisterCameraKeyframeAsync();
        }
        else
        {
            editor.SetLightDraft(new PmmLightPose(new(0.25f, 0.5f, 0.75f), -Vector3.UnitY));
            Assert.True(editor.CanRegisterLight);
            await editor.RegisterLightKeyframeAsync();
        }
    }

    private static async Task EditInPlugin(IWorkspaceService api, EditDomain domain, Guid id)
    {
        var edit = await api.EditAsync("Entry comparison", tx =>
        {
            switch (domain)
            {
                case EditDomain.Motion:
                    tx.RegisterMorphKeyframes(id, [new MorphKeyframeData("smile", 9, 0.75f)]);
                    break;
                case EditDomain.Camera:
                    tx.SetCameraPose(new CameraSnapshot(new(2, 11, 3), Vector3.Zero, -32, 48, true), true, 0);
                    break;
                case EditDomain.Lighting:
                    tx.SetMainLightPose(new LightSnapshot(new(0.25f, 0.5f, 0.75f), -Vector3.UnitY), true, 0);
                    break;
                case EditDomain.Scene:
                    tx.UpdateProjectSettings(new ProjectSettingsUpdate(PhysicsBackend: WorkspacePhysicsBackend.Bullet));
                    break;
            }
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.True(edit.Succeeded, edit.ErrorMessage);
    }

    private static string BatchPayload(EditDomain domain, Guid id) => domain switch
    {
        EditDomain.Motion => JsonSerializer.Serialize(new
        {
            objectId = id,
            keyframes = new[] { new { morphName = "smile", frame = 9, weight = 0.75f } }
        }),
        EditDomain.Camera => """
            {"lookAt":[2,11,3],"angleRadians":[0,0,0],"distance":-32,"fovDegrees":48,"perspective":true,"registerKeyframe":true,"frame":0}
            """,
        EditDomain.Lighting => """
            {"color":[0.25,0.5,0.75],"direction":[0,-1,0],"registerKeyframe":true,"frame":0}
            """,
        EditDomain.Scene => """{"physicsBackend":"Bullet"}""",
        _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };

    private static Task<CommandResultEnvelope> LiveEdit(YukioriCommandClient client, EditDomain domain,
        Guid id, CommandCallOptions options) => domain switch
    {
        EditDomain.Motion => client.SetMorphKeyframesAsync(id, [new MorphKeyframeCommandInput("smile", 9, 0.75f)], options, Ct),
        EditDomain.Camera => client.SetCameraAsync([2, 11, 3], [0, 0, 0], -32, 48, true,
            registerKeyframe: true, frame: 0, options: options, cancellationToken: Ct),
        EditDomain.Lighting => client.SetMainLightAsync([0.25f, 0.5f, 0.75f], [0, -1, 0], true, 0, options, Ct),
        EditDomain.Scene => client.UpdateSceneSettingsAsync(physicsBackend: "Bullet", options: options, cancellationToken: Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };

    private static byte[] SeedCameraCurve(EditorProjectWorkspace workspace)
    {
        // X moves from 0 to 2. At frame 5 the symmetric x controls give t=1/2.
        // Both y controls are zero, so progress is t^3=1/8 and the center X is 1/4.
        byte[] curve = [0, 127, 0, 0, 20, 107, 20, 107, 20, 107, 20, 107,
                       20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107];
        workspace.CommitSceneMotion(new VmdMotion
        {
            CameraKeyframes =
            [
                new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 },
                new() { Frame = 10, Interest = new(2, 10, 0), Distance = -45, ViewAngle = 30, Interpolation = curve }
            ]
        });
        return curve;
    }

    [Theory]
    [InlineData(EditEntry.Editor)]
    [InlineData(EditEntry.Plugin)]
    [InlineData(EditEntry.Plugin, true)]
    [InlineData(EditEntry.Batch)]
    [InlineData(EditEntry.Live)]
    public async Task EntryParity_CameraFovOnlyKeepsIncomingCurve(EditEntry entry, bool supplyCurve = false)
    {
        using var workspace = CreateWorkspace();
        AddNamedActor(workspace, "A");
        var curve = SeedCameraCurve(workspace);
        var api = EntryService(workspace, EditDomain.Camera);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions { DefaultGrantedScopes = CommandScopeSet.Of(CommandScopes.CameraRead, CommandScopes.CameraWrite) });
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(host.PrimarySessionToken, Ct);
        var before = await Sample(30, 0);
        Assert.Equal(curve, before.Bytes);
        Assert.Equal(0.25f, before.X);
        switch (entry)
        {
            case EditEntry.Editor:
                var editor = SceneEditor(workspace);
                editor.CurrentFrame = 10;
                editor.CameraFov = 48;
                await editor.RegisterCameraKeyframeAsync();
                break;
            case EditEntry.Plugin:
                var edit = await api.EditAsync("Camera FOV", tx =>
                {
                    tx.SetCameraPose(new(new(2, 10, 0), Vector3.Zero, -45, 48, true), true, 10,
                        supplyCurve ? curve : default(ReadOnlyMemory<byte>));
                    return ValueTask.CompletedTask;
                }, Ct);
                Assert.True(edit.Succeeded, edit.ErrorMessage);
                break;
            case EditEntry.Live:
                var live = await client.SetCameraAsync([2, 10, 0], [0, 0, 0], -45, 48, true,
                    registerKeyframe: true, frame: 10, options: new("fov", hello.DocumentId, 0), cancellationToken: Ct);
                Assert.True(live.Succeeded, live.Error?.ToString());
                break;
            case EditEntry.Batch:
                const string json = """
                    {"lookAt":[2,10,0],"angleRadians":[0,0,0],"distance":-45,"fovDegrees":48,"perspective":true,"registerKeyframe":true,"frame":10}
                    """;
                var item = new CommandBatchItem("fov", "camera.set", new(hello.DocumentId, 0),
                    CommandScopeSet.Of(CommandScopes.CameraWrite), json);
                var batch = await SubmitOneAsync(client, item);
                Assert.True(batch.Succeeded, batch.Error?.ToString());
                break;
        }
        var after = await Sample(48, 1);
        Assert.True(workspace.Undo());
        var undo = await Sample(30, 2);
        Assert.True(workspace.Redo());
        var redo = await Sample(48, 3);
        Assert.Equal(curve, undo.Bytes);
        Assert.Equal(before.X, undo.X);
        Assert.Equal(after.Bytes, redo.Bytes);
        Assert.Equal(after.X, redo.X);
        Assert.Equal(curve, after.Bytes);
        Assert.Equal(before.X, after.X);

        async Task<(byte[] Bytes, float X)> Sample(int fov, int revision)
        {
            var read = await client.GetCameraAsync(cancellationToken: Ct);
            Assert.True(read.Succeeded, read.Error?.ToString());
            Assert.Equal(new ProjectRevision(hello.DocumentId, revision), read.Revision);
            Assert.Equal(revision, host.Coordinator.EventStream.LatestSequence);
            var keys = (await api.GetSceneTracksAsync(Ct)).CameraKeyframes;
            Assert.Equal(2, keys.Count);
            var key = Assert.Single(keys, k => k.Frame == 10);
            Assert.Equal(new Vector3(2, 10, 0), key.LookAt);
            Assert.Equal((float)fov, key.FovDegrees);
            return (key.Interpolation.ToArray(), CameraCenterXAt(workspace, 5));
        }
    }

    private static float CameraCenterXAt(EditorProjectWorkspace workspace, int frame)
    {
        var motion = workspace.Session!.CaptureAuthoredContent().SceneMotion!.Motion;
        return new VmdSceneTracks(motion).CameraAt(frame)!.Value.LookAt.X;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryParity_ExplicitCurveWinsAndSurvivesLaterPoseInSameTransaction(bool writeAgain)
    {
        using var workspace = CreateWorkspace();
        AddNamedActor(workspace, "A");
        var original = SeedCameraCurve(workspace);
        var before = workspace.TopUndoEntryId;
        var api = EntryService(workspace, EditDomain.Camera);

        // Reflect the incoming X easing. At t=1/2, progress is 1 - (1-t)^3 = 7/8.
        var replacement = original.ToArray();
        replacement[2] = 127;
        replacement[3] = 127;
        var pose = new CameraSnapshot(new(2, 10, 0), Vector3.Zero, -45, 42, true);
        var edit = await api.EditAsync("Replace incoming curve", tx =>
        {
            tx.SetCameraPose(pose, registerKeyframe: true, frame: 10, interpolation: replacement.ToArray());
            if (writeAgain)
                tx.SetCameraPose(pose with { FovDegrees = 54 }, registerKeyframe: true, frame: 10);
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.True(edit.Succeeded, edit.ErrorMessage);

        var after = workspace.TopUndoEntryId;
        Assert.NotEqual(before, after);
        await CheckCurve(writeAgain ? 54 : 42, replacement, 1.75f);
        Assert.True(workspace.Undo());
        Assert.Equal(before, workspace.TopUndoEntryId);
        await CheckCurve(30, original, 0.25f);
        Assert.True(workspace.Redo());
        Assert.Equal(after, workspace.TopUndoEntryId);
        await CheckCurve(writeAgain ? 54 : 42, replacement, 1.75f);

        async Task CheckCurve(float fov, byte[] expected, float center)
        {
            var keys = (await api.GetSceneTracksAsync(Ct)).CameraKeyframes;
            Assert.Equal(2, keys.Count);
            var key = Assert.Single(keys, k => k.Frame == 10);
            Assert.Equal(fov, key.FovDegrees);
            Assert.Equal(expected, key.Interpolation.ToArray());
            Assert.Equal(center, CameraCenterXAt(workspace, 5));
        }
    }

    [Fact]
    public async Task EntryParity_NewCameraFrameUsesDefaultCurveWithoutCopyingPreviousKey()
    {
        using var workspace = CreateWorkspace();
        AddNamedActor(workspace, "A");
        var original = SeedCameraCurve(workspace);
        var api = EntryService(workspace, EditDomain.Camera);
        var edit = await api.EditAsync("New camera key", tx =>
        {
            var pose = new CameraSnapshot(new(4, 10, 0), Vector3.Zero, -45, 48, true);
            tx.SetCameraPose(pose, registerKeyframe: true, frame: 20);
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        await CheckNewKey(true);
        Assert.True(workspace.Undo());
        await CheckNewKey(false);
        Assert.True(workspace.Redo());
        await CheckNewKey(true);

        async Task CheckNewKey(bool added)
        {
            var keys = (await api.GetSceneTracksAsync(Ct)).CameraKeyframes;
            Assert.Equal(added ? 3 : 2, keys.Count);
            var previous = Assert.Single(keys, k => k.Frame == 10);
            Assert.Equal(original, previous.Interpolation.ToArray());
            Assert.Equal(0.25f, CameraCenterXAt(workspace, 5));
            if (added)
            {
                var key = Assert.Single(keys, k => k.Frame == 20);
                Assert.Equal(48f, key.FovDegrees);
                Assert.Equal(Enumerable.Repeat((byte)20, 24).ToArray(), key.Interpolation.ToArray());
                Assert.Equal(3f, CameraCenterXAt(workspace, 15));
            }
            else
            {
                Assert.DoesNotContain(keys, k => k.Frame == 20);
            }
        }
    }
}
