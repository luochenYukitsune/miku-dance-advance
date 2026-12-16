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
using Xunit;

namespace Mda.Integration.Tests;

public sealed class HeadlessSceneIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadedCharacterMatchesEditorBonesAndDefersVerticesThroughPlaybackAndReset(bool physics)
    {
        var token = TestContext.Current.CancellationToken;
        byte[] pmx = PmxWriter.ToBytes(BepuWorkflowFixture.Model());
        byte[] vmd = VmdWriter.ToBytes(new VmdMotion
        {
            ModelName = "dancer",
            BoneKeyframes = [new() { BoneName = "root" },
                new() { BoneName = "root", Frame = 6, Translation = new(3, 0, 0) }]
        });
        using var character = Load(pmx, vmd);
        var provider = physics ? CharacterPhysicsProvider.BepuMmd() : CharacterPhysicsProvider.Disabled;
        var backend = provider.IsEnabled ? provider.CreateRigid() : null;
        if (backend is not null) character.EnablePhysics(backend, 0);

        using var project = LoadInEditor(pmx, vmd, physics, token);
        var id = Assert.Single(project.Actors).ObjectId;

        Check(0, character.SampleAt(0).Surface.Snapshot);
        var first = Advance(.5, 1d / 60);
        if (backend is not null)
        {
            var rejected = provider.CreateRigid();
            Assert.Throws<ArgumentOutOfRangeException>(() => character.EnablePhysicsAt(rejected, double.NaN));
            Assert.Throws<ObjectDisposedException>(() => rejected.GetBodyWorldTransform(0));
            Assert.False(character.PhysicsFaulted);
        }
        var middle = Advance(3, 2.5 / 30);
        Assert.Equal(physics, character.BoneWorldMatrices[1] != Matrix4x4.CreateTranslation(1.5f, 2, 0));
        Advance(6, 3d / 30);
        project.Seek(0, token);
        Check(0, character.ResetPhysics(0).Surface.Snapshot);
        var replay = Advance(.5, 1d / 60);
        character.Dispose();

        if (backend is not null) Assert.Throws<ObjectDisposedException>(() => backend.GetBodyWorldTransform(0));
        Assert.Throws<ObjectDisposedException>(() => character.SampleAt(0));
        // Even the first vertex access can occur after the controller and its solver have gone away.
        Assert.False(middle.IsDeferredDeformationMaterialized);
        Assert.Equal(new Vector3(1.5f, 4, 0), middle.GetVertex(0).Position);
        Assert.True(middle.IsDeferredDeformationMaterialized);
        Assert.Equal(project.Frame.Surface.Snapshot.Vertices, replay.Vertices);
        Assert.Equal(first.Vertices, replay.Vertices);

        SceneSnapshot Advance(double frame, double seconds)
        {
            project.Advance(seconds, token);
            var snapshot = character.Advance(frame, seconds).Surface.Snapshot;
            Check(frame, snapshot);
            return snapshot;
        }

        void Check(double frame, SceneSnapshot snapshot)
        {
            Assert.Equal(frame, project.CurrentFrame);
            var bones = project.CaptureRenderSnapshot([new(id, boneIndices: [0, 1])]).SceneInputs[id].BoneWorldMatrices;
            Assert.Equal(Matrix4x4.CreateTranslation((float)frame / 2, 0, 0), character.BoneWorldMatrices[0]);
            Assert.Equal(bones[0], character.BoneWorldMatrices[0]);
            Assert.Equal(bones[1], character.BoneWorldMatrices[1]);
            Assert.False(Assert.Single(snapshot.DeformationRanges).Deformation.IsMaterialized);
            Assert.False(snapshot.IsDeferredDeformationMaterialized);
        }
    }

    private static SceneProjectSession LoadInEditor(byte[] pmx, byte[] vmd, bool physics, CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("mda-headless-");
        try
        {
            string path = Path.Combine(folder.FullName, "dancer.pmx");
            string motion = Path.Combine(folder.FullName, "dance.vmd");
            File.WriteAllBytes(path, pmx);
            File.WriteAllBytes(motion, vmd);
            var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(path, pmx.Length, token);
            var clip = EditorProjectInterchange.PrepareVmd(motion, asset.Model, token: token);
            var layout = new SceneCompositionEditor();
            var id = layout.Add(asset.Model.Name, path, ModelRole.Character, asset.Source).Id;
            // Both consumers start from the authored pose with no settling time.
            return new SceneProjectSession(layout, new(),
                [new(id, asset.Model, clip.Motion, PhysicsEnabled: physics, Asset: clip)],
                ProjectPhysicsRuntime.CreateProjectProvider(poseInitializationSubsteps: 0), cancellationToken: token);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static CharacterAnimationController Load(byte[] pmx, byte[] vmd)
    {
        using var model = new MemoryStream(pmx, writable: false);
        using var motion = new MemoryStream(vmd, writable: false);
        return PmxCharacterLoader.Load(model, motion);
    }
}
