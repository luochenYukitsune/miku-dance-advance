// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics.Runtime;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuProductWorkflowTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PluginSwitchesLiveSolversAndPmaReopensMotionWithUndoRedoAndPmmPreflight()
    {
        string folder = Path.Combine(Path.GetTempPath(), "mda-bepu-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var source = Workspace(folder);
            var model = BepuWorkflowFixture.Model(spring: -.25f);
            string pmx = Path.Combine(folder, "dancer.pmx");
            File.WriteAllBytes(pmx, PmxWriter.ToBytes(model));
            var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmx, source.Preferences.PmxMaxBytes, Token);
            Guid id = source.AddModel(pmx, asset, ModelRole.Character);
            var motion = BepuWorkflowFixture.TurnJumpAndCrouch();
            source.BindMotion(id, motion);
            var api = Api(source);

            foreach (var selection in new[] { WorkspacePhysicsBackend.Bullet, WorkspacePhysicsBackend.BepuMmd,
                         WorkspacePhysicsBackend.Bepu, WorkspacePhysicsBackend.Bullet, WorkspacePhysicsBackend.BepuMmd })
            {
                await Switch(api, selection);
                AssertOwner(source, selection);
                Assert.Equal(selection == WorkspacePhysicsBackend.BepuMmd,
                    new EditorModelPropertiesViewModel(source, id).HasNegativeBepuSpring);
                source.Session!.Advance(1d / 30, Token);
            }

            string project = Path.Combine(folder, "dance.pma");
            source.Session!.Seek(0, Token);
            source.Save(project, Token);
            using var reopened = Workspace(folder);
            reopened.Open(project, Token);
            var reopenedApi = Api(reopened);
            Assert.Equal(WorkspacePhysicsBackend.BepuMmd, (await reopenedApi.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
            AssertOwner(reopened, WorkspacePhysicsBackend.BepuMmd);
            var restoredMotion = Assert.Single(reopened.Motions);
            Assert.Equal(motion.Sha256, restoredMotion.Asset!.Sha256);
            Assert.Equal(-.25f, Assert.Single(restoredMotion.Model.Joints).SpringRotationFactor.X);
            reopened.Session!.Seek(0, Token);
            SceneObjectRenderRequest[] request = [new(id, boneIndices: [0, 1])];
            for (int i = 0; i < 24; i++)
            {
                source.Session.Advance(1d / 30, Token);
                reopened.Session.Advance(1d / 30, Token);
                var expected = source.Session.CaptureRenderSnapshot(request).SceneInputs[id].BoneWorldMatrices[1];
                var actual = reopened.Session.CaptureRenderSnapshot(request).SceneInputs[id].BoneWorldMatrices[1];
                Assert.Equal(expected, actual);
            }
            Assert.Contains(EditorProjectInterchange.InspectPmmExport(reopened.Session!).Issues, i => i.Code == "physics-backend");

            await Switch(reopenedApi, WorkspacePhysicsBackend.Bullet);
            AssertOwner(reopened, WorkspacePhysicsBackend.Bullet);
            Assert.DoesNotContain(EditorProjectInterchange.InspectPmmExport(reopened.Session!).Issues, i => i.Code == "physics-backend");
            Assert.True(reopened.Undo());
            AssertOwner(reopened, WorkspacePhysicsBackend.BepuMmd);
            Assert.Equal(WorkspacePhysicsBackend.BepuMmd, (await reopenedApi.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
            Assert.True(reopened.Redo());
            AssertOwner(reopened, WorkspacePhysicsBackend.Bullet);
            Assert.Equal(WorkspacePhysicsBackend.Bullet, (await reopenedApi.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurnJumpCrouchAndRepeatedSeeksReproduceTheSolvedDynamicBone(bool shared)
    {
        var model = BepuWorkflowFixture.Model();
        using var scene = Scene(model, BepuWorkflowFixture.TurnJumpAndCrouch(), shared);
        Guid actor = Assert.Single(scene.Actors).ObjectId;
        SceneObjectRenderRequest[] request = [new(actor, boneIndices: [0, 1])];
        Matrix4x4[] Capture()
        {
            var bones = scene.CaptureRenderSnapshot(request).SceneInputs[actor].BoneWorldMatrices;
            return [bones[0], bones[1]];
        }
        Matrix4x4[][] Play()
        {
            scene.Seek(0, Token);
            var frames = new Matrix4x4[61][];
            frames[0] = Capture();
            for (int f = 1; f < frames.Length; f++)
            {
                scene.Advance(1d / 30, Token);
                frames[f] = Capture();
            }
            return frames;
        }

        var first = Play();
        Assert.InRange(first[30][0].Translation.Y, 1.9999f, 2.0001f);
        Assert.InRange(first[40][0].Translation.Y, -.6501f, -.6499f);
        Assert.True(first[16][0].M11 < -.9f);
        Assert.NotEqual(first[30][1], first[16][1]);
        Dictionary<int, Matrix4x4[]> poses = [];
        for (int n = 0; n < 64; n++)
        {
            int target = n * 37 % 31;
            scene.Seek(target, Token);
            var pose = Capture();
            if (poses.TryGetValue(target, out var expected)) Assert.Equal(expected, pose);
            else poses.Add(target, pose);
        }
        var second = Play();
        for (int f = 0; f < first.Length; f++) Assert.Equal(first[f], second[f]);

        using var disabled = Scene(model, BepuWorkflowFixture.TurnJumpAndCrouch(), shared, physicsEnabled: false);
        Assert.False(Assert.Single(disabled.Actors).PhysicsEnabled);
        Guid disabledActor = Assert.Single(disabled.Actors).ObjectId;
        SceneObjectRenderRequest[] disabledRequest = [new(disabledActor, boneIndices: [0, 1])];
        for (int f = 1; f <= 30; f++)
        {
            disabled.Advance(1d / 30, Token);
            if (f is 16 or 30)
            {
                var baseline = disabled.CaptureRenderSnapshot(disabledRequest).SceneInputs[disabledActor].BoneWorldMatrices;
                Assert.Equal(first[f][0], baseline[0]);
                Assert.True(Vector3.Distance(first[f][1].Translation, baseline[1].Translation) > .01f,
                    $"Expected dynamic tip bone to diverge from physics-disabled baseline at frame {f}.");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManagedClothDeformsAndSwitchesToACoupledMmdOwner(bool shared)
    {
        var model = BepuWorkflowFixture.Model(cloth: true, spring: -1);
        using var scene = Scene(model, Hold(), shared);
        var actor = Assert.Single(scene.Actors);
        Assert.Contains(actor.Diagnostics, d => d.Contains("Negative stiffness", StringComparison.Ordinal));
        Assert.Contains(actor.Diagnostics, d => d.Contains("external rigid proxies", StringComparison.Ordinal));
        var initial = scene.Frame.Surface.Snapshot.Vertices.ToArray();
        for (int i = 0; i < 8; i++) scene.Advance(1d / 30, Token);
        var deformed = scene.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.Contains(deformed, v => v.Position.Y < initial[0].Position.Y - .01f);
        Assert.Contains(deformed, v => Vector3.Distance(v.Position, model.Vertices[0].Position) < .0001f);

        scene.Edit(edit => edit.Settings = edit.Settings with
        { Physics = edit.Settings.Physics with { CoupledSoftBodies = true } }, Token);
        Assert.True(scene.Settings.Physics.CoupledSoftBodies);
        Assert.Equal(shared ? "MMD BEPU 2.4.0 (shared world)" : "MMD BEPU 2.4.0", Assert.Single(scene.Actors).PhysicsBackend);
        double frame = scene.CurrentFrame;
        scene.Advance(1d / 30, Token);
        Assert.True(scene.CurrentFrame > frame);
        Assert.Contains(scene.Frame.Surface.Snapshot.Vertices.ToArray(),
            v => Vector3.Distance(v.Position, model.Vertices[0].Position) < .0001f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedLegacyBepuCouplingPreservesLivePlayback(bool shared)
    {
        var model = BepuWorkflowFixture.Model(cloth: true);
        using var scene = Scene(model, Hold(), shared, ProjectPhysicsBackend.Bepu);
        scene.Advance(1d / 30, Token);
        var live = scene.Frame;
        double frame = scene.CurrentFrame;
        var failure = Record.Exception(() => scene.Edit(edit => edit.Settings = edit.Settings with
        { Physics = edit.Settings.Physics with { CoupledSoftBodies = true } }, Token));
        var capability = Assert.IsType<ProjectPhysicsCapabilityException>(Assert.IsAssignableFrom<Exception>(failure).GetBaseException());
        Assert.Equal("coupledSoftBodies", capability.Capability);
        Assert.Equal(ProjectPhysicsBackend.Bepu, capability.Backend);
        Assert.Equal(EditorLocalization.Text("Mda.Text.d100dcbec02f"),
            EditorShellViewModel.DescribeActivityFailure(failure, previewFailure: false));
        Assert.Same(live, scene.Frame);
        Assert.False(scene.Settings.Physics.CoupledSoftBodies);
        Assert.False(scene.CanUndo);
        scene.Advance(1d / 30, Token);
        Assert.True(scene.CurrentFrame > frame);
        scene.Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with
        { Backend = ProjectPhysicsBackend.Bullet, CoupledSoftBodies = true } }, Token);
        Assert.Contains("Bullet", Assert.Single(scene.Actors).PhysicsBackend);
        scene.Advance(1d / 30, Token);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.HostDefault)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void DynamicNearRequiresACoupledOwner(ProjectPhysicsBackend backend)
    {
        var model = BepuWorkflowFixture.Model(cloth: true, near: true);
        var failure = Record.Exception(() => { using var rejected = Scene(model, Hold(), false, backend); });
        var cause = Assert.IsType<NotSupportedException>(Assert.IsAssignableFrom<Exception>(failure).GetBaseException());
        Assert.Contains("Near", cause.Message);
        using var accepted = Scene(model, Hold(), false, backend, coupled: true);
        accepted.Advance(1d / 30, Token);
        Assert.True(Assert.Single(accepted.Actors).PhysicsEnabled);
    }

    [Theory]
    [InlineData(false, ProjectPhysicsBackend.BepuMmd)]
    [InlineData(true, ProjectPhysicsBackend.BepuMmd)]
    [InlineData(false, ProjectPhysicsBackend.Bullet)]
    [InlineData(true, ProjectPhysicsBackend.Bullet)]
    public void InheritedCoupledPmaPreservesItsConcreteSolver(bool shared, ProjectPhysicsBackend saved)
    {
        string folder = Path.Combine(Path.GetTempPath(), "mda-inherited-cloth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var model = BepuWorkflowFixture.Model(cloth: true);
            string pmx = Path.Combine(folder, "cloth.pmx");
            File.WriteAllBytes(pmx, PmxWriter.ToBytes(model));
            string pma = Path.Combine(folder, "cloth.pma");
            using var source = Workspace(folder);
            var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmx, source.Preferences.PmxMaxBytes, Token);
            var id = source.AddModel(pmx, asset, ModelRole.Character);
            source.BindMotion(id, Hold());
            source.Edit(edit => edit.Settings = edit.Settings with
            { Physics = edit.Settings.Physics with { DefaultRigidBackend = saved, CoupledSoftBodies = true, SharedWorld = shared } });
            Assert.Equal(ProjectPhysicsBackend.HostDefault, source.Session!.Settings.Physics.Backend);
            Assert.Equal(saved, source.Session.Settings.Physics.DefaultRigidBackend);
            AssertOwner(source, (WorkspacePhysicsBackend)saved, shared);
            source.Save(pma, Token);

            using var reopened = Workspace(folder);
            reopened.Open(pma, Token);
            var settings = reopened.Session!.Settings.Physics;
            Assert.Equal(ProjectPhysicsBackend.HostDefault, settings.Backend);
            Assert.True(settings.CoupledSoftBodies);
            Assert.Equal(shared, settings.SharedWorld);
            Assert.Equal(saved, settings.DefaultRigidBackend);
            AssertOwner(reopened, (WorkspacePhysicsBackend)saved, shared);
            reopened.Session.Advance(1d / 30, Token);
            Assert.True(reopened.Session.CurrentFrame > 0);
        }
        finally { Directory.Delete(folder, true); }
    }

    private static SceneMotionAsset Hold() => SceneMotionAsset.FromMotion(new VmdMotion
    {
        ModelName = "dancer", BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 60 }]
    });

    private static SceneProjectSession Scene(PmxModel model, SceneMotionAsset motion, bool shared,
        ProjectPhysicsBackend backend = ProjectPhysicsBackend.BepuMmd, bool coupled = false, bool physicsEnabled = true)
    {
        var layout = new SceneCompositionEditor();
        var asset = EditorProjectWorkspace.CreateModelAsset(model, Path.GetFullPath("dancer.pmx"), Token);
        var actor = layout.Add(model.Name, "dancer.pmx", ModelRole.Character, asset.Source);
        return new(layout, new SceneLightingEditor(), [new(actor.Id, model, motion.Motion, PhysicsEnabled: physicsEnabled, Asset: motion)],
            ProjectPhysicsRuntime.CreateProjectProvider(0), new() { Physics = new() { Backend = backend,
                SharedWorld = shared, CoupledSoftBodies = coupled } }, cancellationToken: Token);
    }

    private static EditorProjectWorkspace Workspace(string folder) => new(EditorModernRenderEngine.Instance)
    {
        PackageCacheDirectory = Path.Combine(folder, Guid.NewGuid().ToString("N"))
    };

    private static IWorkspaceService Api(EditorProjectWorkspace workspace) =>
        workspace.CreateScopedWorkspaceService(new PluginServiceScope("org.example.bepu-workflow",
            new PluginHostInfo(new Version(0, 2), 3, "en"),
            new HashSet<string>([PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceSettings], StringComparer.Ordinal)));

    private static async Task Switch(IWorkspaceService api, WorkspacePhysicsBackend selection)
    {
        var result = await api.EditAsync("Switch physics", tx =>
        {
            tx.UpdateProjectSettings(new(PhysicsBackend: selection));
            Assert.Equal(selection, tx.Snapshot.Settings.PhysicsBackend);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(selection, (await api.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
    }

    private static void AssertOwner(EditorProjectWorkspace workspace, WorkspacePhysicsBackend selection, bool shared = false)
    {
        using var expected = ProjectPhysicsRuntime.CreateRigid((ProjectPhysicsBackend)selection);
        var actor = Assert.Single(workspace.Session!.Actors);
        Assert.True(actor.PhysicsEnabled);
        Assert.Equal(shared ? expected.Name + " (shared world)" : expected.Name, actor.PhysicsBackend);
    }
}
