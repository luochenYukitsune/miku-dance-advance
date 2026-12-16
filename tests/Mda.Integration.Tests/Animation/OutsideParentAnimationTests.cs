// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class OutsideParentAnimationTests
{
    private static readonly Matrix4x4 Parent = Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(10, 20, 30);

    [Fact] public void SingleBoneBindingReplacesOrdinaryParentAndRestOffsetThenChildrenInherit()
    {
        var animator = Chain();
        var sample = animator.Sample(0, new(OutsideParents: new Dictionary<int, Matrix4x4> { [1] = Parent }));
        Near(new(8, 0, 0), sample.BoneWorldMatrices[0].Translation);
        Near(new(10, 22, 30), sample.BoneWorldMatrices[1].Translation);
        Near(new(9, 22, 30), sample.BoneWorldMatrices[2].Translation);
        Near(-Vector3.UnitX, Vector3.TransformNormal(Vector3.UnitX, sample.BoneWorldMatrices[1]));
        Near(sample.BoneWorldMatrices[2].Translation, sample.Vertices[0].Position);
    }

    [Fact] public void WholeModelBindingPreservesRestPositionsAndSingleBoneBindingOverridesIt()
    {
        var animator = Chain();
        var options = new CharacterEvaluationOptions(OutsideParents: new Dictionary<int, Matrix4x4> { [-1] = Parent });
        var sample = animator.Sample(0, options);
        Near(new(10, 28, 30), sample.BoneWorldMatrices[0].Translation);
        Near(new(10, 31, 30), sample.BoneWorldMatrices[1].Translation);
        var both = animator.Sample(0, options with { OutsideParents = new Dictionary<int, Matrix4x4> { [-1] = Parent, [1] = Matrix4x4.Identity } });
        Near(new(2, 0, 0), both.BoneWorldMatrices[1].Translation);
        Near(new(2, 1, 0), both.BoneWorldMatrices[2].Translation);
    }

    [Fact] public void WholeModelBindingUsesTheSameWorldSpaceInsideIk()
    {
        RigBone[] bones = [new("link", Vector3.Zero, -1), new("tip", Vector3.UnitX, 0),
            new("goal", Vector3.UnitY, -1, Ik: new(1, 4, MathF.PI, [new(0)]))];
        var animator = new CharacterAnimator(new(bones, [], []), new([]));
        var sample = animator.Sample(0, new(OutsideParents: new Dictionary<int, Matrix4x4> { [-1] = Parent }));
        Near(Vector3.Transform(Vector3.UnitY, Parent), sample.BoneWorldMatrices[1].Translation);
        Near(sample.BoneWorldMatrices[2].Translation, sample.BoneWorldMatrices[1].Translation);
    }

    [Fact] public void PhysicsReflectionRemovesExternalParentBeforeRecomposingAndSnapshotsInputs()
    {
        var parents = new Dictionary<int, Matrix4x4> { [1] = Parent };
        using var evaluation = Chain().BeginPhysicsSample(0, new(OutsideParents: parents));
        Near(new(10, 22, 30), evaluation.BeforePhysicsBoneWorldMatrices[1].Translation);
        parents[1] = Matrix4x4.Identity;
        var worlds = evaluation.BeforePhysicsBoneWorldMatrices.ToArray();
        worlds[1].Translation = new(50, 60, 70);
        var result = evaluation.Complete(worlds, [1]);
        Near(new(50, 60, 70), result.BoneWorldMatrices[1].Translation);
        Near(new(49, 60, 70), result.BoneWorldMatrices[2].Translation);
    }

    [Fact] public void WholeModelPhysicsReflectionDoesNotApplyTheParentTwice()
    {
        using var evaluation = Chain().BeginPhysicsSample(0, new(OutsideParents: new Dictionary<int, Matrix4x4> { [-1] = Parent }));
        var worlds = evaluation.BeforePhysicsBoneWorldMatrices.ToArray();
        worlds[0].Translation = new(50, 60, 70);
        var result = evaluation.Complete(worlds, [0]);
        Near(new(50, 60, 70), result.BoneWorldMatrices[0].Translation);
        Near(new(50, 63, 70), result.BoneWorldMatrices[1].Translation);
    }

    [Fact] public void EmptyAndClearedBindingsRestoreExactDefaultAndRejectInvalidInputs()
    {
        var animator = Chain(); var baseline = animator.Sample(0);
        Assert.Equal(baseline.BoneWorldMatrices, animator.Sample(0, new(OutsideParents: new Dictionary<int, Matrix4x4>())).BoneWorldMatrices);
        animator.Sample(0, new(OutsideParents: new Dictionary<int, Matrix4x4> { [1] = Parent }));
        Assert.Equal(baseline.BoneWorldMatrices, animator.Sample(0).BoneWorldMatrices);
        foreach (int index in new[] { -2, 3 })
            Assert.Throws<ArgumentException>(() => animator.Sample(0, new(OutsideParents: new Dictionary<int, Matrix4x4> { [index] = Parent })));
        Assert.Throws<ArgumentException>(() => animator.Sample(0, new(OutsideParents: new Dictionary<int, Matrix4x4> { [0] = Matrix4x4.CreateTranslation(float.NaN, 0, 0) })));
    }

    [Fact] public void ControllerCopiesParentsInvalidatesSameFrameCacheAndRetainsReadOnlyLastWorlds()
    {
        var model = MorphApplicationTests.Model([]);
        using var controller = MorphApplicationTests.Controller(model, new() { BoneKeyframes = [new() { BoneName = "root", Frame = 0,
            Translation = Vector3.Zero, Rotation = Quaternion.Identity, Interpolation = new byte[64] }] });
        Assert.Empty(controller.BoneWorldMatrices);
        var baseline = controller.Sample(0); var originalWorlds = controller.BoneWorldMatrices;
        var parents = new Dictionary<int, Matrix4x4> { [-1] = Parent };
        controller.SetOutsideParents(parents); parents[-1] = Matrix4x4.Identity;
        var bound = controller.Sample(0);
        Assert.NotSame(baseline.Surface, bound.Surface);
        Near(Parent.Translation, controller.BoneWorldMatrices[0].Translation);
        Near(Vector3.Zero, originalWorlds[0].Translation);
        Assert.Throws<NotSupportedException>(() => ((IList<Matrix4x4>)controller.BoneWorldMatrices)[0] = Matrix4x4.Identity);
        Assert.Same(bound.Surface, controller.Sample(0).Surface);
        controller.SetOutsideParents(null);
        Assert.Equal(baseline.Surface.Snapshot.Vertices.ToArray(), controller.Sample(0).Surface.Snapshot.Vertices.ToArray());
        Near(Vector3.Zero, controller.BoneWorldMatrices[0].Translation);
    }

    [Fact] public void TrackWindowResetsLocalTransformAfterLastKeyframeAndSkipsInterpolationAtSwitch()
    {
        var ext = Matrix4x4.CreateTranslation(20, 0, 0);
        RigBone[] bones = [new("root", Vector3.Zero, -1), new("bound", new(1, 0, 0), 0)];
        var rig = new CharacterRig(bones, [new(new(1, 0, 0), Vector3.UnitY, Vector2.Zero)],
            [new(SkinningKind.Bdef1, 1, -1, -1, -1, new(1, 0, 0, 0))]);

        var clip = new MotionClip([
            new("bound", [
                new(0, new(0, 0, 0), Quaternion.Identity, BoneCurves.Linear),
                new(10, new(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), BoneCurves.Linear),
                new(20, new(20, 0, 0), Quaternion.Identity, BoneCurves.Linear),
            ])
        ]);
        var animator = new CharacterAnimator(rig, clip);

        // BeginFrame strictly inside (0, 10) suppresses interpolation toward key 10.
        var optBegin = new CharacterEvaluationOptions(
            OutsideParents: new Dictionary<int, Matrix4x4> { [1] = ext },
            OutsideParentTrackWindows: new Dictionary<int, OutsideParentTrackWindow> { [1] = new(5, 0) });
        Near(new(20, 0, 0), animator.Sample(4, optBegin).BoneWorldMatrices[1].Translation);
        Near(new(30, 0, 0), animator.Sample(6, optBegin).BoneWorldMatrices[1].Translation);

        // BeginFrame == next keyframe still interpolates normally; EndFrame == next keyframe does NOT.
        var optBeginAtEnd = new CharacterEvaluationOptions(
            OutsideParentTrackWindows: new Dictionary<int, OutsideParentTrackWindow> { [1] = new(10, 0) });
        Near(new(6, 0, 0), animator.Sample(5, optBeginAtEnd).BoneWorldMatrices[1].Translation);
        var optEndAtNext = new CharacterEvaluationOptions(
            OutsideParentTrackWindows: new Dictionary<int, OutsideParentTrackWindow> { [1] = new(0, 10) });
        Near(new(1, 0, 0), animator.Sample(5, optEndAtNext).BoneWorldMatrices[1].Translation);

        // Rule 1A: once frame reaches BeginFrame after last bone keyframe, local bone offset resets to identity.
        var tailClip = new MotionClip([
            new("bound", [
                new(0, Vector3.Zero, Quaternion.Identity, BoneCurves.Linear),
                new(5, new(5, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), BoneCurves.Linear),
            ])
        ]);
        var tailAnimator = new CharacterAnimator(rig, tailClip);
        var optTail = new CharacterEvaluationOptions(
            OutsideParents: new Dictionary<int, Matrix4x4> { [1] = ext },
            OutsideParentTrackWindows: new Dictionary<int, OutsideParentTrackWindow> { [1] = new(10, 0) });
        Near(new(25, 0, 0), tailAnimator.Sample(9, optTail).BoneWorldMatrices[1].Translation);
        var afterReset = tailAnimator.Sample(10, optTail).BoneWorldMatrices[1];
        Near(new(20, 0, 0), afterReset.Translation);
        Near(Vector3.UnitX, Vector3.TransformNormal(Vector3.UnitX, afterReset));
    }

    private static CharacterAnimator Chain()
    {
        RigBone[] bones = [new("root", new(5, 0, 0), -1), new("bound", new(6, 0, 0), 0), new("child", new(7, 0, 0), 1)];
        var rig = new CharacterRig(bones, [new(new(7, 0, 0), Vector3.UnitY, Vector2.Zero)],
            [new(SkinningKind.Bdef1, 2, -1, -1, -1, new(1, 0, 0, 0))]);
        var clip = new MotionClip([new("root", [new(0, new(3, 0, 0), Quaternion.Identity, BoneCurves.Linear)]),
            new("bound", [new(0, new(2, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), BoneCurves.Linear)])]);
        return new(rig, clip);
    }
    private static void Near(Vector3 expected, Vector3 actual) => Assert.InRange(Vector3.Distance(expected, actual), 0, 1e-4f);
}
