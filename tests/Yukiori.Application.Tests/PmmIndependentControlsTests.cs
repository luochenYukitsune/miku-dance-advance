// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bullet;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class PmmIndependentControlsTests
{
    [Fact]
    public void DisabledBonesUseNamesAndNeverAffectTheOtherWorld()
    {
        var worlds = Worlds();
        using var playback = Playback(worlds, switches: true, precedingBone: true);
        playback.Seek(0); playback.Advance(1, 1d / 30);
        Assert.All(worlds, world => Assert.Equal(1, world.ActiveCount));
        Assert.True(worlds[0].Bodies[0].Kinematic); Assert.False(worlds[1].Bodies[0].Kinematic);
        Assert.InRange(MathF.Abs(playback.Frame.Surface.Snapshot.Vertices[0].Position.X - 1), 0, 1e-4f);
        Assert.True(playback.Frame.Surface.Snapshot.Vertices[3].Position.Y < 0);
        playback.Advance(2, 1d / 30);
        Assert.False(worlds[0].Bodies[0].Kinematic);
        Assert.True(playback.Frame.Surface.Snapshot.Vertices[0].Position.Y < 0);
        Assert.False(playback.UsesSharedPhysicsWorld); Assert.Equal(0, playback.SharedPhysicsStepCount);
        Assert.Equal(8, playback.PhysicsLastStepCount);
    }

    [Fact]
    public void GravityUsesSavedStateThenTimelineAndExtendsDuration()
    {
        var worlds = Worlds();
        var gravity = new PmmGravity { Acceleration = 3, Direction = Vector3.UnitZ,
            InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY },
            Keyframes = [new() { Frame = 40, Acceleration = 4, Direction = Vector3.UnitX }] };
        using var playback = Playback(worlds, gravity: gravity);
        Assert.Equal(40u, playback.DurationFrames);
        Assert.All(worlds, world => Assert.Equal(new(0, 0, 30), world.Gravity));
        playback.Seek(0);
        Assert.All(worlds, world => Assert.Equal(new(0, -10, 0), world.Gravity));
        var initializations = worlds.Select(w => w.Initializations).ToArray();
        playback.Advance(1, 1d / 30);
        Assert.All(worlds, world => Assert.True(world.Gravity.X > 0));
        Assert.Equal(initializations, worlds.Select(w => w.Initializations));
    }

    [Fact]
    public void BoneSwitchesBetweenHostFramesMatchFixedStepReplay()
    {
        var coarseWorlds = Worlds(); var fineWorlds = Worlds();
        using var coarse = Playback(coarseWorlds, switches: true);
        using var fine = Playback(fineWorlds, switches: true);
        coarse.Seek(0); fine.Seek(0); coarse.Advance(2, 2d / 30);
        for (int i = 1; i <= 8; i++) fine.Advance(i * .25, 1d / 120);
        Assert.Equal(fine.Frame.Surface.Snapshot.Vertices.ToArray(), coarse.Frame.Surface.Snapshot.Vertices.ToArray());
        Assert.True(coarse.Frame.Surface.Snapshot.Vertices[0].Position.X > 1);
    }

    [Fact]
    public void NoiseAdvancesOncePerPhysicalBoundaryAndSeekReplaysAllWorlds()
    {
        var worlds = Worlds();
        using var playback = Playback(worlds, gravity: Noise());
        playback.Seek(0); var initial = worlds[0].Gravity;
        for (int i = 1; i <= 64; i++) playback.Advance(i * .25, 1d / 120);
        var noisy = worlds[0].Gravity; var expected = playback.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.NotEqual(initial, noisy); Assert.Equal(noisy, worlds[1].Gravity);
        playback.Advance(16, 1d / 30);
        Assert.Equal(noisy, worlds[0].Gravity); Assert.Equal(0, playback.PhysicsLastStepCount);
        playback.Seek(0); Assert.Equal(initial, worlds[0].Gravity);
        for (int i = 1; i <= 64; i++) playback.Advance(i * .25, 1d / 120);
        Assert.Equal(noisy, worlds[0].Gravity);
        Assert.Equal(expected, playback.Frame.Surface.Snapshot.Vertices.ToArray());
    }

    [Fact]
    public void ShortActorsFreezeEvenWhenGravityKeysExtendScenePastLastActor()
    {
        var worlds = Worlds();
        using var playback = Playback(worlds, shortEnd: 1,
            gravity: new() { InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY },
                Keyframes = [new() { Frame = 40, Acceleration = 2, Direction = Vector3.UnitX }] });
        playback.Seek(0); playback.Advance(1, 1d / 30);
        var shortActor = playback.Frame.Surface.Snapshot.Vertices[0].Position;
        for (int i = 2; i <= 30; i++) playback.Advance(i, 1d / 30);
        var allActors = playback.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.Equal(shortActor, allActors[0].Position);
        Assert.NotEqual(shortActor, allActors[3].Position);
        for (int i = 31; i <= 40; i++) playback.Advance(i, 1d / 30);
        Assert.Equal(allActors, playback.Frame.Surface.Snapshot.Vertices.ToArray());
        Assert.All(worlds, world => Assert.True(world.Bodies[0].Kinematic));
    }

    [Fact]
    public void FrozenChildStillFollowsCurrentNonphysicalParent()
    {
        var worlds = Worlds();
        using var playback = Playback(worlds, shortEnd: 1, outsideParent: true);
        playback.Seek(0);
        for (int i = 1; i <= 3; i++) playback.Advance(i, 1d / 30);
        Assert.InRange(MathF.Abs(playback.Frame.Surface.Snapshot.Vertices[0].Position.X - 3), 0, 1e-4f);
    }

    [Fact]
    public void SeekUpdatesDisabledModeWithoutStepping()
    {
        var worlds = Worlds(); using var playback = Playback(worlds, switches: true);
        playback.Seek(1); Assert.True(worlds[0].Bodies[0].Kinematic);
        Assert.All(worlds, world => Assert.Equal(0, world.Steps));
        playback.Seek(2); Assert.False(worlds[0].Bodies[0].Kinematic);
        Assert.Equal(0, playback.PhysicsLastStepCount);
    }

    [Fact]
    public void BackwardAndMalformedTimeFailBeforePublishedOrSolverMutation()
    {
        var worlds = Worlds(); using var playback = Playback(worlds);
        playback.Seek(0); playback.Advance(1, 1d / 30);
        var published = playback.Frame; var poses = worlds.Select(w => w.Bodies[0].Transform).ToArray();
        var steps = worlds.Select(w => w.Steps).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => playback.Advance(.5, 1d / 120));
        foreach (double elapsed in new[] { -1d, double.NaN, double.PositiveInfinity, 86400.01 })
            Assert.Throws<ArgumentOutOfRangeException>(() => playback.Advance(2, elapsed));
        Assert.Same(published, playback.Frame); Assert.Equal(1, playback.CurrentFrame);
        Assert.Equal(poses, worlds.Select(w => w.Bodies[0].Transform)); Assert.Equal(steps, worlds.Select(w => w.Steps));
    }

    [Fact]
    public void MalformedControlsFailBeforeAllocatingAnyWorld()
    {
        int allocated = 0;
        Assert.Throws<InvalidDataException>(() => PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            allocated: () => allocated++, gravity: new() { InitialKeyframe = new() { Acceleration = float.NaN } }));
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void MissingMutableCapabilityFailsExplicitlyForControlledDocuments()
    {
        Assert.Throws<NotSupportedException>(() => PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            switches: true, factory: () => new LegacyBackend()));
    }

    [Fact]
    public void FaultInSecondWorldBlocksEveryWorldUntilSeekRecovery()
    {
        var first = new FaultBackend(); var second = new FaultBackend(); int next = 0;
        using var playback = PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            factory: () => next++ == 0 ? first : second);
        playback.Seek(0); var published = playback.Frame; second.FailNextStep = true;
        Assert.Throws<InvalidOperationException>(() => playback.Advance(.25, 1d / 120));
        Assert.Equal(1, first.Inner.Steps); Assert.Equal(0, second.Inner.Steps);
        Assert.Same(published, playback.Frame); Assert.Equal(0, playback.CurrentFrame);
        Assert.Throws<InvalidOperationException>(() => playback.Advance(.5, 1d / 120));
        Assert.Equal(1, first.Inner.Steps); Assert.Equal(0, second.Inner.Steps);
        Assert.Same(published, playback.Frame);
        playback.Seek(0); playback.Advance(.25, 1d / 120);
        Assert.Equal(2, first.Inner.Steps); Assert.Equal(1, second.Inner.Steps);
    }

    [Fact]
    public void FailureAfterCompletedTicksKeepsPublishedBonesAndSkinTogether()
    {
        var first = new FaultBackend();
        var second = new FaultBackend();
        int next = 0;
        using var playback = PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            factory: () => next++ == 0 ? first : second);
        playback.Seek(0);
        var published = playback.Frame;
        var bone = playback.GetBoneWorldTransform(0, 0);
        second.FailAfterSteps = 2;
        Assert.Throws<InvalidOperationException>(() => playback.Advance(1, 1d / 30));
        Assert.Equal(3, first.Inner.Steps);
        Assert.Equal(2, second.Inner.Steps);
        Assert.Equal(0, playback.CurrentFrame);
        Assert.Same(published, playback.Frame);
        Assert.Equal(bone, playback.GetBoneWorldTransform(0, 0));
        playback.Seek(0);
        playback.Advance(.25, 1d / 120);
        Assert.NotEqual(bone, playback.GetBoneWorldTransform(0, 0));
    }

    [Fact]
    public void MissingCapabilityOnReenablePreservesDisabledPlayback()
    {
        int next = 0;
        using var playback = PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            factory: () => next++ < 2 ? new TrackingSharedBackend() : new LegacyBackend());
        playback.Seek(1); playback.SetPhysics(false);
        var published = playback.Frame; var position = playback.GetBoneWorldTransform(0, 0);
        Assert.Throws<NotSupportedException>(() => playback.SetPhysics(true));
        Assert.False(playback.PhysicsEnabled); Assert.Same(published, playback.Frame);
        Assert.Equal(1, playback.CurrentFrame); Assert.Equal(position, playback.GetBoneWorldTransform(0, 0));
    }

    [Fact]
    public void ControlledToggleResetAndDisposalOwnEachBackendExactlyOnce()
    {
        var worlds = new List<FaultBackend>();
        using var playback = PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false, switches: true,
            factory: () => { var world = new FaultBackend(); worlds.Add(world); return world; });
        playback.Seek(0); playback.Advance(1, 1d / 30);
        Assert.True(worlds[0].Inner.Bodies[0].Kinematic); Assert.Equal(2, worlds.Count);
        playback.Reset(); Assert.Equal(2, worlds.Count); Assert.Equal(0, playback.PhysicsLastStepCount);
        Assert.True(worlds[0].Inner.Bodies[0].Kinematic);
        playback.SetPhysics(false); Assert.False(playback.PhysicsEnabled);
        Assert.All(worlds, world => Assert.Equal(1, world.DisposeCount));
        playback.SetPhysics(true); Assert.True(playback.PhysicsEnabled); Assert.Equal(4, worlds.Count);
        Assert.True(worlds[2].Inner.Bodies[0].Kinematic);
        Assert.All(worlds.Skip(2), world => Assert.Equal(0, world.DisposeCount));
        playback.Advance(2, 1d / 30); Assert.False(worlds[2].Inner.Bodies[0].Kinematic);
        playback.Dispose(); playback.Dispose();
        Assert.All(worlds, world => Assert.Equal(1, world.DisposeCount));
    }

    [Fact]
    public void NoControlDocumentsRetainLegacyBackendCompatibility()
    {
        int allocated = 0;
        using var playback = PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            gravity: new() { Acceleration = 1, Direction = -Vector3.UnitY,
                InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY } },
            allocated: () => allocated++, factory: () => new LegacyBackend());
        playback.Seek(0); playback.Advance(1, 1d / 30);
        Assert.Equal(4, allocated); // Saved-pose controllers are replaced when entering the timeline.
    }

    [Fact]
    public void ReusingFactoryBackendIsRejectedBeforeSecondWorldInitialization()
    {
        var backend = new TrackingSharedBackend();
        Assert.Throws<InvalidOperationException>(() => PmmSharedPhysicsTests.Playback(backend, sharedPhysicsWorld: false));
        Assert.Equal(1, backend.Initializations);
    }

    [Fact]
    public void NoControlLegacyFactoryReuseIsRejectedBeforeSecondInitialization()
    {
        var backend = new LegacyBackend(); int calls = 0, beforeSecondActor = 0;
        Assert.Throws<InvalidOperationException>(() => PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false,
            gravity: new() { Acceleration = 1, Direction = -Vector3.UnitY,
                InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY } }, factory: () =>
                { if (++calls == 2) beforeSecondActor = backend.Initializations; return backend; }));
        Assert.Equal(2, calls); Assert.True(beforeSecondActor > 0);
        Assert.Equal(beforeSecondActor, backend.Initializations);
    }

    [Fact]
    public void RealBulletIndependentWorldsNeverContactOverlappingOtherActors()
    {
        int allocated = 0;
        using var playback = PmmSharedPhysicsTests.Playback(new(), sharedPhysicsWorld: false, switches: true,
            factory: () => { allocated++; return new BulletCharacterPhysicsBackend(Vector3.Zero, null); },
            gravity: new() { Acceleration = 0, InitialKeyframe = new() { Acceleration = 0 } });
        playback.Seek(0);
        for (int i = 1; i <= 3; i++) playback.Advance(i * .25, 1d / 120);
        Assert.Equal(2, allocated);
        Assert.Equal(playback.Frame.Surface.Snapshot.Vertices[0].Position,
            playback.Frame.Surface.Snapshot.Vertices[3].Position);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 3)]
    [InlineData(true, false, 3)]
    [InlineData(false, true, 0)]
    [InlineData(true, true, 0)]
    public void CrossingShortEndConsumesOnlyCompleteLocalTicks(bool gravityKey, bool switches, int priorSteps)
    {
        // Switching from the saved pose to the timeline can recreate the pair of worlds.
        var worlds = new List<TrackingSharedBackend>();
        TrackingSharedBackend CreateWorld()
        {
            var world = new TrackingSharedBackend { Gravity = new(0, -225, 0) };
            worlds.Add(world);
            return world;
        }
        using var playback = PmmSharedPhysicsTests.Playback(new(), switches, shortEnd: 8,
            gravity: TailGravity(gravityKey), sharedPhysicsWorld: false, factory: CreateWorld);
        const double tick = CharacterPhysicsSession.FixedStepSeconds;
        if (switches)
        {
            playback.Seek(0);
            playback.Advance(1, 4 * tick);
            Assert.True(worlds[^2].Bodies[0].Kinematic);
            playback.Advance(2, 4 * tick);
            Assert.False(worlds[^2].Bodies[0].Kinematic);
        }

        playback.Seek(priorSteps == 0 ? 7.875 : 7);
        if (priorSteps != 0) playback.Advance(7.875, priorSteps * tick);
        CheckDrop(0, priorSteps);
        playback.Advance(8.125, tick);
        CheckDrop(0, priorSteps);
        CheckDrop(1, priorSteps + 1);
        Assert.Equal(1, playback.PhysicsLastStepCount);
        playback.Advance(8.375, tick);
        CheckDrop(0, priorSteps);
        CheckDrop(1, priorSteps + 2);
        // Controlled worlds still update frozen kinematic targets. Only the long actor falls.
        Assert.Equal(gravityKey || switches ? 2 : 1, playback.PhysicsLastStepCount);

        void CheckDrop(int actor, int steps)
        {
            // The sphere starts two units above the root. Gravity adds -1/64 per tick to displacement.
            float y = -steps * (steps + 1) / 128f;
            Assert.Equal(2 + y, worlds[worlds.Count - 2 + actor].GetBodyWorldTransform(0).M42);
            Assert.Equal(y, playback.GetBoneWorldTransform(actor, 0).M42);
            Assert.Equal(y, playback.Frame.Surface.Snapshot.Vertices[3 * actor].Position.Y);
        }
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(8.125, false)]
    [InlineData(8, true)]
    [InlineData(8.125, true)]
    public void LastFullTickIncludesAnyPendingFractionAndUsesTheGravityKey(double target, bool split)
    {
        var worlds = Worlds();
        using var playback = Playback(worlds, shortEnd: 8, gravity: TailGravity(true, Vector3.UnitX));
        const double tick = CharacterPhysicsSession.FixedStepSeconds;
        playback.Seek(7.75);
        if (split)
        {
            playback.Advance(7.875, tick / 2);
            Assert.Equal(Vector3.Zero, playback.GetBoneWorldTransform(0, 0).Translation);
        }
        playback.Advance(target, tick);
        // The backend integrates in float, including the conversion of 1/120 before both multiplications.
        var expected = new Vector3(225f * (float)tick * (float)tick, 0, 0);
        Assert.Equal(expected, playback.GetBoneWorldTransform(0, 0).Translation);
        Assert.Equal(expected, playback.Frame.Surface.Snapshot.Vertices[0].Position);
        Assert.Equal(expected + 2 * Vector3.UnitY, worlds[0].GetBodyWorldTransform(0).Translation);
        playback.Advance(target + .25, tick);
        Assert.Equal(expected, playback.GetBoneWorldTransform(0, 0).Translation);
        Assert.Equal(3 * expected, playback.GetBoneWorldTransform(1, 0).Translation);
    }

    [Fact]
    public void CrossingEndInOneAdvanceOnlyClipsTheShortWorldAndKeepsTheGravityChange()
    {
        var worlds = Worlds();
        using var playback = Playback(worlds, shortEnd: 8, gravity: TailGravity(true, Vector3.UnitX));
        playback.Seek(7.375);
        playback.Advance(8.125, 3 * CharacterPhysicsSession.FixedStepSeconds);
        Assert.Equal(2, worlds[0].Steps);
        Assert.Equal(3, worlds[1].Steps);
        Assert.Equal(5, playback.PhysicsLastStepCount);
        Assert.All(worlds, world => Assert.Equal(225 * Vector3.UnitX, world.Gravity));
        var shortPose = playback.GetBoneWorldTransform(0, 0);
        var longPose = playback.GetBoneWorldTransform(1, 0);
        Assert.True(longPose.M41 > shortPose.M41);
        playback.Advance(8.375, CharacterPhysicsSession.FixedStepSeconds);
        Assert.Equal(shortPose, playback.GetBoneWorldTransform(0, 0));
        Assert.True(playback.GetBoneWorldTransform(1, 0).M41 > longPose.M41);
    }

    private static PmmGravity TailGravity(bool keyed, Vector3? direction = null) => new()
    {
        Acceleration = 22.5f, Direction = -Vector3.UnitY,
        InitialKeyframe = new() { Acceleration = 22.5f, Direction = -Vector3.UnitY },
        Keyframes = keyed ? [new() { Frame = 8, Acceleration = 22.5f, Direction = direction ?? -Vector3.UnitY }] : []
    };

    private static TrackingSharedBackend[] Worlds() => [new(), new()];
    private static PmmGravity Noise() => new() { InitialKeyframe = new() { Acceleration = 9.8f,
        Direction = -Vector3.UnitY, NoiseEnabled = true, Noise = 2 } };
    private static PmmProjectPlayback Playback(TrackingSharedBackend[] worlds, bool switches = false,
        bool precedingBone = false, int shortEnd = 30, PmmGravity? gravity = null, bool outsideParent = false)
    {
        int next = 0;
        return PmmSharedPhysicsTests.Playback(worlds[0], switches, shortEnd, gravity, outsideParent,
            precedingPmxBone: precedingBone, sharedPhysicsWorld: false, factory: () => worlds[next++]);
    }

    private sealed class LegacyBackend : ICharacterPhysicsBackend
    {
        private Matrix4x4[] poses = [];
        public int Initializations { get; private set; }
        public string Name => "legacy no-control backend";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> transforms)
        { Initializations++; poses = transforms.ToArray(); }
        public void SetKinematicTarget(int index, Matrix4x4 transform, float seconds) => poses[index] = transform;
        public Matrix4x4 GetBodyWorldTransform(int index) => poses[index];
        public void Step(float seconds) { }
        public void Dispose() { }
    }

    private sealed class FaultBackend : ICharacterPhysicsMutableBackend
    {
        internal TrackingSharedBackend Inner { get; } = new();
        internal bool FailNextStep;
        internal int? FailAfterSteps;
        internal int DisposeCount;
        public string Name => Inner.Name;
        public IReadOnlyList<string> Diagnostics => Inner.Diagnostics;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> transforms) => Inner.Initialize(definition, transforms);
        public int AddBody(PhysicsBodyDefinition definition, Matrix4x4 transform) => Inner.AddBody(definition, transform);
        public int AddJoint(PhysicsJointDefinition definition, Matrix4x4 a, Matrix4x4 b) => Inner.AddJoint(definition, a, b);
        public void RemoveBody(int index) => Inner.RemoveBody(index);
        public void RemoveJoint(int index) => Inner.RemoveJoint(index);
        public void ResetBody(int index, Matrix4x4 transform) => Inner.ResetBody(index, transform);
        public void SetBodyKinematic(int index, bool enabled) => Inner.SetBodyKinematic(index, enabled);
        public void SetKinematicTarget(int index, Matrix4x4 transform, float seconds) => Inner.SetKinematicTarget(index, transform, seconds);
        public Matrix4x4 GetBodyWorldTransform(int index) => Inner.GetBodyWorldTransform(index);
        public void SetGravity(Vector3 gravity) => Inner.SetGravity(gravity);
        public void ApplyImpulse(int index, Vector3 linear, Vector3 angular) => Inner.ApplyImpulse(index, linear, angular);
        public void Step(float seconds)
        {
            if (FailNextStep || Inner.Steps == FailAfterSteps) { FailNextStep = false; FailAfterSteps = null; throw new InvalidOperationException("Injected second-world failure."); }
            Inner.Step(seconds);
        }
        public void Dispose() { DisposeCount++; Inner.Dispose(); }
    }
}
