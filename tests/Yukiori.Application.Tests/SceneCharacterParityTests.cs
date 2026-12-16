// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class SceneCharacterParityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ScenePlaybackAndReplayMatchAbsoluteSamplesEvenWhileHidden()
    {
        var model = Model();
        var motion = new VmdMotion
        {
            BoneKeyframes = SharedPhysicsFixture.Motion(4, new(8, 0, 0)).BoneKeyframes,
            MorphKeyframes =
            [
                new() { MorphName = "lift", Weight = 0 }, new() { MorphName = "lift", Frame = 4, Weight = 1 },
                new() { MorphName = "tint", Weight = 1 }, new() { MorphName = "tint", Frame = 4, Weight = 0 }
            ],
            IkKeyframes = [new() { Visible = true }, new() { Frame = 1, Visible = false }, new() { Frame = 3, Visible = true }],
            CameraKeyframes = [new() { Frame = 40, ViewAngle = 30 }]
        };
        using var scene = StartScene(model, motion, out var actor);
        using var character = new CharacterAnimationController(model, motion, actor.Source.Surface, actor.Source.Outline!);
        Assert.Equal(4u, scene.DurationFrames);
        Assert.Equal(4u, character.DurationFrames);

        Check(0);
        scene.Advance(1d / 60, Token);
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Seek(1.5, Token));
        Check(.5);
        scene.Advance(1d / 30, Token);
        Check(1.5, visible: false);
        scene.Advance(2d / 30, Token);
        Check(3.5);
        scene.Advance(1, Token);
        Check(4);
        scene.Seek(0, Token);
        Check(0);
        scene.Advance(1d / 60, Token);
        Check(.5);

        void Check(double frame, bool visible = true)
        {
            var pose = character.SampleAt(frame);
            var state = Assert.Single(scene.Actors);
            Assert.Equal(frame, scene.CurrentFrame);
            Assert.Equal(frame, state.LocalFrame);
            Assert.Equal(visible, state.Visible);
            Assert.Equal(visible, character.IsVisible);

            // Over four linear frames the root moves 8 in X, vertex zero rises 4 and the tint fades from 1 to 0.
            float t = (float)frame;
            var root = Matrix4x4.CreateTranslation(2 * t, 0, 0);
            var vertex = new Vector3(2 * t, t, 0);
            var tint = new Vector4(1 - t / 4);
            Assert.Equal(root, Assert.Single(character.BoneWorldMatrices));
            Assert.Equal(root, Assert.Single(scene.GetBoneWorldMatrices(actor.Id)));
            Assert.Equal(tint, character.MorphChannels.TextureFactors[0].Diffuse.Add);
            Assert.Equal(tint, scene.GetMorphChannels(actor.Id).TextureFactors[0].Diffuse.Add);
            Assert.Equal(vertex, pose.Surface.Snapshot.Vertices[0].Position);
            var published = scene.Frame.Surface.Snapshot;
            if (visible)
            {
                Assert.Equal(vertex, published.Vertices[0].Position);
                Assert.Equal(pose.Surface.Snapshot.Vertices, published.Vertices);
            }
            else Assert.True(published.IsEmpty);
        }
    }

    [Fact]
    public void DetachedMorphExtendsOnlyTheSceneClockAndTheActorHoldsItsLastPose()
    {
        var model = Model();
        var retained = SharedPhysicsFixture.Motion(2, new(4, 0, 0));
        var authored = new VmdMotion
        {
            BoneKeyframes = retained.BoneKeyframes,
            MorphKeyframes = [new() { MorphName = "lift", Frame = 8, Weight = 1 }]
        };
        using var scene = StartScene(model, authored, out var actor, new([], ["lift"], [], []));
        // Supply just the known retained track, independently of the scene's detachment filter.
        using var character = new CharacterAnimationController(model, retained, actor.Source.Surface, actor.Source.Outline!);
        Assert.Equal(8u, scene.DurationFrames);
        Assert.Equal(2u, Assert.Single(scene.Actors).DurationFrames);
        Assert.Equal(2u, character.DurationFrames);

        scene.Advance(1d / 30, Token);
        Check(1, 1);
        scene.Advance(.1, Token);
        Check(4, 2);
        scene.Advance(1, Token);
        Check(8, 2);
        scene.Seek(12, Token);
        Check(12, 2);
        scene.Advance(.1, Token);
        Check(12, 2);
        scene.Seek(0, Token);
        Check(0, 0);

        void Check(double sourceFrame, double localFrame)
        {
            var pose = character.SampleAt(sourceFrame);
            Assert.Equal(sourceFrame, scene.CurrentFrame);
            Assert.Equal(localFrame, Assert.Single(scene.Actors).LocalFrame);
            var expected = new Vector3(2 * (float)localFrame, 0, 0);
            Assert.Equal(expected, pose.Surface.Snapshot.Vertices[0].Position);
            Assert.Equal(expected, scene.Frame.Surface.Snapshot.Vertices[0].Position);
            Assert.Equal(Assert.Single(character.BoneWorldMatrices), Assert.Single(scene.GetBoneWorldMatrices(actor.Id)));
        }
    }

    [Fact]
    public void UnmatchedRemainderAfterDetachmentRejectsRebindingWithoutInterruptingPlayback()
    {
        var model = EditedMotionProjectTests.Model();
        var motion = SharedPhysicsFixture.Motion(4, new(8, 0, 0));
        using var scene = StartScene(model, motion, out var actor);
        var before = scene.Advance(1d / 60, Token);
        var unmatched = new VmdMotion { BoneKeyframes = [new() { BoneName = "ROOT", Frame = 20 }] };
        var replacement = new VmdMotion { BoneKeyframes = [.. motion.BoneKeyframes, .. unmatched.BoneKeyframes] };

        Assert.Throws<NotSupportedException>(() =>
        {
            using var rejected = new CharacterAnimationController(model, unmatched, actor.Source.Surface,
                actor.Source.Outline!, allowEmptyMotion: true);
        });
        var error = Assert.Throws<SceneActorAnimationException>(() => scene.BindMotion(
            new(actor.Id, model, replacement, PhysicsEnabled: false) { Detachment = new(["root"], [], [], []) }, Token));
        Assert.Equal(actor.Id, error.ObjectId);
        Assert.IsType<NotSupportedException>(error.InnerException);
        Assert.False(scene.IsFaulted);
        Assert.Same(before, scene.Frame);
        Assert.Equal(.5, scene.CurrentFrame);
        Assert.Equal(4u, scene.DurationFrames);
        Assert.Equal(new Vector3(2, 0, 0), scene.Advance(1d / 60, Token).Surface.Snapshot.Vertices[0].Position);
    }

    private static SceneAnimationSession StartScene(PmxModel model, VmdMotion motion, out EditableSceneObject actor,
        SceneMotionDetachment? detachment = null)
    {
        var layout = new SceneCompositionEditor();
        actor = layout.Add("actor", "actor.pmx", ModelRole.Character, EditedMotionProjectTests.Rest(model));
        return new(layout.Objects, [new(actor.Id, model, motion, PhysicsEnabled: false) { Detachment = detachment }],
            _ => throw new InvalidOperationException("Unexpected physics allocation."), cancellationToken: Token);
    }

    private static PmxModel Model()
    {
        var tint = MaterialMorphAdapterTests.Offset(0, PmxMaterialMorphOperation.Add, Vector4.Zero)
            with { TextureFactor = Vector4.One };
        return MaterialMorphAdapterTests.Model([
            new() { Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
                PositionOffsets = [new(0, new(0, 4, 0))] },
            MaterialMorphAdapterTests.Morph("tint", tint)
        ], rig: true);
    }
}
