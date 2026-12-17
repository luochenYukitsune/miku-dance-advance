// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class RealtimeMotionBoundaryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Every input used here (including the neighbours of 1/300 s) is an integer
    // multiple of 2^-61. Round only once, after adding the exact frame increments.
    internal static double ExpectedFrame(double start, IEnumerable<double> updates)
    {
        static UInt128 Units(double value)
        {
            double scaled = Math.ScaleB(value, 61);
            Assert.Equal(Math.Truncate(scaled), scaled);
            return checked((UInt128)scaled);
        }

        UInt128 frames = Units(start);
        foreach (double seconds in updates) frames = checked(frames + Units(seconds) * 30);
        // Compare discarded bits to the midpoint before converting a large numerator.
        int shift = (int)UInt128.Log2(frames) - 52;
        if (shift <= 0) return Math.ScaleB((ulong)frames, -61);
        UInt128 leading = frames >> shift;
        UInt128 tail = frames - (leading << shift);
        UInt128 half = UInt128.One << (shift - 1);
        if (tail > half || tail == half && UInt128.IsOddInteger(leading)) leading++;
        return Math.ScaleB((ulong)leading, shift - 61);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void ContactAndSkinnedVertexMatchAcrossTheClipBoundary(ProjectPhysicsBackend backend, bool push)
    {
        // At 30 fps the sphere moves 0.1 per tick for four ticks, then holds for four.
        // The second sphere is free, initially out of contact and driven by no bone track.
        var split = Play(backend, false, push, 0, [4, 4], 8);
        Assert.True(split.BodyX > .6f);
        Assert.Equal(split, Play(backend, true, push, 0, [4, 4], 8));
        foreach (bool shared in new[] { false, true })
        {
            Assert.Equal(split, Play(backend, shared, push, 0, [8], 8));
            Assert.Equal(split, Play(backend, shared, push, 0, [.5, 7.5], 8));
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void EndTargetsRespectTheStartingPoseAndOneCatchUpBudget(ProjectPhysicsBackend backend, bool shared)
    {
        // Two motion ticks remain, including a half tick already pending at the crossing.
        Assert.Equal(Play(backend, shared, true, .5, [2, 4], 6), Play(backend, shared, true, .5, [.5, 5.5], 6));
        // No complete motion tick remains. The first target must be the end pose, without an impulse.
        Assert.Equal(Play(backend, shared, true, .875, [.5, 3.5], 4), Play(backend, shared, true, .875, [4], 4));
        // Discard 110 whole ticks, retain half a tick, then combine it with the next half tick.
        Assert.Equal(Play(backend, shared, true, 0, [4, 7], 11), Play(backend, shared, true, 0, [120.5, .5], 11));
        Play(backend, shared, false, 0, [8, 4], 4, realtime: false);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void FractionalEndsKeepTheLastPartialMotionTick(ProjectPhysicsBackend backend, bool push)
    {
        foreach (bool shared in new[] { false, true })
        {
            // Starting at .125 leaves 3.5 ticks of motion. Only three can fire impulses.
            var single = Play(backend, shared, push, .125, [1, 1, 1, 1, 1, 1, 1, 1], 8);
            Assert.Equal(single, Play(backend, shared, push, .125, [8], 8));
            Assert.Equal(single, Play(backend, shared, push, .125, [.5, 7.5], 8));
            Assert.Equal(single, Play(backend, shared, push, .125, [1.5, 6.5], 8));
            Assert.Equal(single, Play(backend, shared, push, .125, [3, .5, 4.5], 8));
            var late = Play(backend, shared, push, .625, [1, .5, 2.5], 4);
            Assert.Equal(late, Play(backend, shared, push, .625, [4], 4));
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void AttachedContactUsesBothMotionClocks(ProjectPhysicsBackend backend, bool push)
    {
        Check(1, new(0, 1, 0), new(1, 2, .4), 4);
        Check(0, new(0, 1, 0), new(0, 2, .4), 8);
        Check(.125, new(0, 1, .2), new(0, 2, .2), 8);
        Check(.125, new(0, 2, .2), new(0, 1, .2), 8);

        void Check(double start, Travel local, Travel parent, int count)
        {
            foreach (bool shared in new[] { false, true })
            {
                (float Body, float Vertex) Run(params double[] durations)
                    => PlayPair(backend, shared, push, start, durations, count, true, local, parent);
                var single = Run(Enumerable.Repeat(1d, count).ToArray());
                Assert.True(single.Body > .45f);
                Assert.Equal(single, Run(count));
                Assert.Equal(single, Run(.5, count - .5));
                Assert.Equal(single, Run(count / 2, count / 2));
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ChangingImpulseWeightsFollowTheSameBoundaryAsTheTarget(ProjectPhysicsBackend backend)
    {
        // The first four ticks see 1/4, 1/2, 3/4, 1. The remaining ticks must coast.
        foreach (bool shared in new[] { false, true })
        {
            (float Body, float Vertex) Run(params double[] durations)
                => PlayPair(backend, shared, true, 0, durations, 8, true, new(0, 1, .4, Ramp: true), null);
            var single = Run(1, 1, 1, 1, 1, 1, 1, 1);
            Assert.Equal(single, Run(8));
            Assert.Equal(single, Run(.5, 7.5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FractionalHostUpdatesDoNotDropTheLastImpulse(bool shared)
    {
        // Fifteen 144 Hz updates cover 12.5 ticks. The twelfth tick is exactly source frame 3.
        PlayPair(ProjectPhysicsBackend.BepuMmd, shared, true, 0, Enumerable.Repeat(120d / 144, 15).ToArray(),
            12, true, new(0, 3, .4), null);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void AttachedActorReachesTheLastSourceFrameWithoutAdvancingBeyondIt(ProjectPhysicsBackend backend)
    {
        var model = FreeBall();
        var rest = Rest(model);
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
        var child = layout.Add("child", "child.pmx", ModelRole.Character, rest);
        const double origin = uint.MaxValue - .5;
        foreach (double start in new[] { Math.BitDecrement(origin), origin, Math.BitIncrement(origin) })
        {
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(parent.Id, model, new Travel(0, 65, .25).Motion(false), PhysicsEnabled: false),
                 new(child.Id, model, UnitPush(60))], _ => world,
                initialFrame: start,
                outsideParents: [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: Token)
                { ContinueAfterMotionEnd = true };

            // Two physical ticks fit in three updates. Starting one ULP above the
            // nominal origin used to round down at each addition and hide the overflow.
            const double delta = 1d / 180;
            scene.Advance(delta, Token);
            scene.Advance(delta, Token);
            Assert.Equal(ExpectedFrame(start, [delta, delta]), scene.CurrentFrame);
            Assert.Single(world.Steps);
            var prior = scene.Frame;
            var actors = scene.Actors;
            double target = ExpectedFrame(start, [delta, delta, delta]);
            if (target > uint.MaxValue)
            {
                Assert.Equal(Math.BitIncrement((double)uint.MaxValue), target);
                Assert.Throws<ArgumentOutOfRangeException>("elapsedSeconds", () => scene.Advance(delta, Token));
                Assert.Same(prior, scene.Frame);
                Assert.Same(actors, scene.Actors);
                Assert.Equal(ExpectedFrame(start, [delta, delta]), scene.CurrentFrame);
                Assert.False(scene.IsFaulted);
                Assert.Single(world.Steps);
                Assert.Equal(0, world.ImpulseCount);
                // Retrying with the remaining interval reaches the limit just before tick two.
                scene.Advance(delta - (start - origin) / 30, Token);
                Assert.Equal((double)uint.MaxValue, scene.CurrentFrame);
                Assert.Single(world.Steps);
                Assert.Equal(0, world.ImpulseCount);
                continue;
            }

            scene.Advance(delta, Token);
            Assert.Equal(target, scene.CurrentFrame);
            Assert.Equal(65, scene.Actors[0].LocalFrame);
            Assert.Equal(60, scene.Actors[1].LocalFrame);
            Assert.Equal(.25f, scene.GetBoneWorldMatrices(parent.Id)[0].M41);
            Assert.Equal(2, world.Steps.Count);
            Assert.Equal(0, world.ImpulseCount);
            var published = scene.Frame;
            Assert.Throws<ArgumentOutOfRangeException>(() => scene.Advance(1d / 30, Token));
            Assert.False(scene.IsFaulted);
            Assert.Same(published, scene.Frame);
            Assert.Equal(target, scene.CurrentFrame);
            Assert.Equal(2, world.Steps.Count);
        }
    }

    public static TheoryData<ProjectPhysicsBackend, bool, bool> RebindingWorlds => new()
    {
        { ProjectPhysicsBackend.BepuMmd, false, false },
        { ProjectPhysicsBackend.BepuMmd, false, true },
        { ProjectPhysicsBackend.BepuMmd, true, false },
        { ProjectPhysicsBackend.BepuMmd, true, true },
        { ProjectPhysicsBackend.Bullet, false, false },
        { ProjectPhysicsBackend.Bullet, false, true },
        { ProjectPhysicsBackend.Bullet, true, false },
        { ProjectPhysicsBackend.Bullet, true, true }
    };

    [Theory]
    [MemberData(nameof(RebindingWorlds))]
    public void RebindingKeepsTheLastImpulseAtEquivalentHostTimes(ProjectPhysicsBackend backend, bool shared, bool attached)
    {
        var model = FreeBall();
        var rest = Rest(model);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "free.pmx", ModelRole.Character, rest);
        List<SceneActorMotion> motions = [new(actor.Id, model, new())];
        List<SceneOutsideParentBinding> bindings = [];
        if (attached)
        {
            var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
            motions.Add(new(parent.Id, model, new(), PhysicsEnabled: false));
            bindings.Add(new(actor.Id, 0, parent.Id, 0, Matrix4x4.Identity));
        }

        foreach (double offset in new[] { .125, .00001, 0 })
        {
            Check(30, 2, 2, offset);
            Check(90, 6, 2, offset);
            Check(144, 48, 10, offset);
            Check(300, 30, 3, offset);
            Check(144, 48, 32778, offset, initial: 32768);
        }
        // A restored clock may already be one ULP late. Seeking must clear any earlier roundoff.
        Check(30, 0, 2, 0, initial: Math.BitIncrement(2d));
        Check(144, 48, 2, 0, initial: 16384, seek: true);

        void Check(int rate, int updates, uint bindFrame, double offset, double initial = 0, bool seek = false)
        {
            ObservedWorld current = null!;
            ObservedWorld Create() => current = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects, motions, _ => Create(), outsideParents: bindings,
                sharedPhysicsFactory: shared ? Create : null, initialFrame: initial, cancellationToken: Token)
                { ContinueAfterMotionEnd = true };
            for (int i = 0; i < updates; i++) scene.Advance(1d / rate, Token);
            if (seek) scene.Seek(bindFrame, Token);
            if (offset > 0) scene.Advance(offset / 30, Token);
            double start = scene.CurrentFrame;
            Assert.InRange(Math.Abs(start - (bindFrame + offset)), 0, 1e-9);
            scene.BindMotion(new(actor.Id, model, UnitPush(bindFrame + 1)), Token);
            Assert.Equal(start, scene.CurrentFrame);

            // Only an unattached shared world retains the old tick grid across a rebind.
            AssertReboundTravel(scene, current, hitsEnd: offset == 0 || (shared && !attached));
        }
    }

    [Theory]
    [MemberData(nameof(RebindingWorlds))]
    public void ReboundIkSwitchChangesTheContactOnTheAuthoredTick(ProjectPhysicsBackend backend, bool shared, bool attached)
    {
        var model = IkContactPair();
        var rest = Rest(model);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "tip.pmx", ModelRole.Character, rest);
        var idle = new Travel(0, 60, 0).Motion(false);
        List<SceneActorMotion> motions = [new(actor.Id, model, idle)];
        List<SceneOutsideParentBinding> bindings = [];
        if (attached)
        {
            var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
            motions.Add(new(parent.Id, model, idle, IkEnabled: false, PhysicsEnabled: false));
            bindings.Add(new(actor.Id, 0, parent.Id, 0, Matrix4x4.Identity));
        }

        // The first three ticks still aim at Y. At the authored switch the tip returns to X,
        // only .15 from the free ball (combined radius .2). Compare solvers only to themselves.
        float reference = Check([1d / 30, 1d / 30, 1d / 30], 4);
        foreach (double offset in new[] { .00001, .125 })
        {
            Check([(3 - offset) / 30], 4, contact: false);
            Assert.Equal(reference, Check([(3 + offset) / 30], 4));
        }
        Assert.Equal(reference, Check([.009, .001, .. Enumerable.Repeat(.009, 10)], 4));
        Assert.Equal(reference, Check(Enumerable.Repeat(.009, 200), 55));

        // A restored fractional origin can be one ULP early. Keep the exact display sample
        // while the physical tick lands on the key, including an existing shared world.
        Assert.Equal(reference, Check([], 4, initial: Math.BitDecrement(3.75), steps: 1));

        float Check(IEnumerable<double> updates, uint key, bool contact = true, double initial = 0, int steps = 4)
        {
            ObservedWorld current = null!;
            ObservedWorld Create() => current = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects, motions, _ => Create(), outsideParents: bindings,
                sharedPhysicsFactory: shared ? Create : null, initialFrame: initial, cancellationToken: Token)
                { ContinueAfterMotionEnd = true };
            foreach (double seconds in updates) scene.Advance(seconds, Token);
            double start = scene.CurrentFrame;
            scene.BindMotion(new(actor.Id, model, SwitchOffAt(key, tail: 2)), Token);
            current.ContactSteps.Clear();
            scene.Advance(steps / 120d, Token);
            Assert.Equal(start + steps / 4d, scene.CurrentFrame);
            AssertContactSteps(current, steps, contact);
            var shown = scene.GetBoneWorldMatrices(actor.Id)[1].Translation;
            Assert.InRange(Vector3.Distance(start + steps / 4d < key ? Vector3.UnitY : Vector3.UnitX, shown), 0, 1e-5f);
            float free = current.ContactSteps[^1].FreeX;
            Assert.InRange(Math.Abs(scene.Frame.Surface.Snapshot.GetVertex(0).Position.X - free), 0, 1e-6f);
            return free;
        }
    }

    [Theory]
    [MemberData(nameof(RebindingWorlds))]
    public void AfterPhysicsParentPreservesItsSolvedPoseAcrossDisplaySamples(
        ProjectPhysicsBackend backend, bool rebind, bool cancellable)
    {
        var token = cancellable ? Token : CancellationToken.None;
        var parentModel = IkContactPair(afterPhysicsParent: true);
        var childModel = IkContactPair();
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parentModel));
        var child = layout.Add("child", "child.pmx", ModelRole.Character, Rest(childModel));
        var idle = new Travel(0, 6, 0).Motion(false);
        var turn = new SceneActorMotion(parent.Id, parentModel, SwitchOffAt(4, tail: 2));
        int steps = rebind ? 5 : 2;

        if (!rebind)
        {
            Check(3.75, contact: true);
            Check(3.75 - .00001, contact: false);
            Check(3.625, contact: false);
        }
        if (rebind)
        {
            Check(0, contact: true);
            Check(0, contact: true, Math.BitDecrement(.01));
            Check(0, contact: true, Math.BitIncrement(.01));
        }
        else Check(Math.BitDecrement(3.75), contact: true);

        void Check(double initial, bool contact, double interval = .01)
            => Assert.Equal(Play(initial, contact, interval, split: false), Play(initial, contact, interval, split: true));

        float Play(double initial, bool contact, double interval, bool split)
        {
            ObservedWorld world = null!;
            ObservedWorld Create() => world = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects,
                [rebind ? new(parent.Id, parentModel, idle) : turn, new(child.Id, childModel, idle, IkEnabled: false)],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: Create,
                outsideParents: [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)],
                initialFrame: initial, cancellationToken: token) { ContinueAfterMotionEnd = true };
            if (rebind)
            {
                for (int i = 0; i < 10; i++) scene.Advance(interval, token);
                scene.BindMotion(turn, token);
            }

            if (split)
            {
                scene.Advance((steps - 1) / 120d, token);
                // The display can still precede frame 4 while the physics tick has already disabled IK.
                double display = ExpectedFrame(initial, [.. Enumerable.Repeat(interval, rebind ? 10 : 0), (steps - 1) / 120d]);
                Assert.Equal(display, scene.CurrentFrame);
                if (rebind && interval < .01) Assert.Equal(Math.BitDecrement(4d), display);
                CheckDisplay(display >= 4 ? Vector3.UnitX : Vector3.UnitY);
                if (initial == 3.625)
                {
                    // Display reaches the switch midway between ticks. The next target must
                    // still use the solved pose from 3.875, even after two display samples.
                    scene.Advance(1d / 240, token);
                    Assert.Equal(4d, scene.CurrentFrame);
                    CheckDisplay(Vector3.UnitX);
                    scene.Advance(1d / 240, token);
                }
                else scene.Advance(1d / 120, token);
            }
            else scene.Advance(steps / 120d, token);

            // The child targets the parent's previous post-physics palette, one tick behind the switch.
            AssertContactSteps(world, steps, contact);
            CheckDisplay(Vector3.UnitX);
            float free = world.ContactSteps[^1].FreeX;
            Assert.InRange(Math.Abs(scene.Frame.Surface.Snapshot.GetVertex(3).Position.X - free), 0, 1e-6f);
            return free;

            void CheckDisplay(Vector3 expected)
            {
                Assert.InRange(Vector3.Distance(expected, scene.GetBoneWorldMatrices(parent.Id)[1].Translation), 0, 1e-5f);
                Assert.InRange(Vector3.Distance(expected, scene.GetBoneWorldMatrices(child.Id)[1].Translation), 0, 1e-5f);
            }
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ContactUpdatesOutsideParentBeforeDisplayAndBeforeNextTarget(bool attached, bool collide)
    {
        const double h = CharacterPhysicsSession.FixedStepSeconds;
        const float spacing = .575f;
        var layout = new SceneCompositionEditor();
        // Register the follower first. Its marker is attached, its free ball is a separate root.
        var b = ContactActor(layout, parent: false, collide, spacing);
        var a = ContactActor(layout, parent: true, collide, spacing);
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
        using var scene = new SceneAnimationSession(layout.Objects, [b, a], _ => throw new InvalidOperationException(),
            outsideParents: attached ? [new(b.ObjectId, 0, a.ObjectId, 1, Matrix4x4.Identity)] : [],
            sharedPhysicsFactory: () => world, sharedWorldGravity: Vector3.Zero, initialFrame: .75, cancellationToken: Token)
        { ContinueAfterMotionEnd = true };

        int Slot(float x) => Assert.Single(world.AddedBodies, body => body.X == x).Slot;
        int slotA = Slot(0), slotB = Slot(spacing), marker = Slot(1);
        Assert.Equal(3, new[] { slotA, slotB, marker }.Distinct().Count());
        var targets = new List<(int BeforeStep, float X)>();
        var solved = new List<(float A, float B)>();
        world.TargetObserved = (slot, x) =>
        {
            if (slot == marker) targets.Add((world.Steps.Count, x));
        };
        world.AfterStep = () => solved.Add((world.GetBodyWorldTransform(slotA).M41, world.GetBodyWorldTransform(slotB).M41));
        Assert.Empty(world.Steps);
        Assert.Equal(0, world.ImpulseCount);

        // In units of h, A travels 3 per tick until the gap closes at tick 3.
        // Elastic impact of masses 2 and 1 changes (3, 0) to (1, 4).
        Advance(1, 3, 0, 0);
        Advance(2, 6, 0, 3);
        Advance(3, 9, 0, 6);
        var old = scene.Frame.Surface.Snapshot;
        var oldBones = scene.GetBoneWorldMatrices(b.ObjectId);
        var oldMarker = oldBones[0];
        var oldPoint = old.GetVertex(0).Position;
        var oldBall = old.GetVertex(1).Position;
        int fourthA = collide ? 10 : 12;
        Advance(4, fourthA, collide ? 4 : 0, 9);
        scene.Advance(h / 2, Token);
        CheckDisplay(1.875, 4, fourthA, collide ? 4 : 0);
        Advance(5, collide ? 11 : 15, collide ? 8 : 0, fourthA, h / 2);

        scene.Dispose();
        Assert.Equal(1, world.Initializations);
        Assert.Equal(1, world.DisposeCount);
        Assert.Equal(new[] { slotA, slotB, marker }.Order(), world.RemovedBodies.Order());
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.Equal(oldMarker, oldBones[0]);
        Assert.Equal(oldPoint, old.GetVertex(0).Position);
        Assert.Equal(oldBall, old.GetVertex(1).Position);

        void Advance(int tick, int xA, int xB, int previousA, double seconds = h)
        {
            scene.Advance(seconds, Token);
            CheckDisplay(.75 + tick / 4d, tick, xA, xB);
            Assert.Equal(tick - 1, targets[^1].BeforeStep);
            Near(1 + (attached ? previousA * h : 0), targets[^1].X);
            Assert.Equal(slotA, world.ImpulseBody);
            Assert.Equal(tick == 1 ? 6f : 0f, world.Steps[^1].Impulse);
            Near(xA * h, solved[^1].A);
            Near(spacing + xB * h, solved[^1].B);
            Near(6 * tick * h, 2 * solved[^1].A + (solved[^1].B - spacing));
        }

        void CheckDisplay(double frame, int ticks, int xA, int xB)
        {
            Assert.Equal(frame, scene.CurrentFrame);
            Assert.Equal(1, scene.Actors.Single(actor => actor.ObjectId == a.ObjectId).LocalFrame);
            Assert.Equal(frame, scene.Actors.Single(actor => actor.ObjectId == b.ObjectId).LocalFrame);
            Assert.Equal((long)ticks, scene.SharedPhysicsStepCount);
            Assert.Equal(ticks, world.Steps.Count);
            Assert.Equal(ticks, solved.Count);
            Assert.Equal(ticks, targets.Count);
            Assert.Equal(1, world.ImpulseCount);
            var parent = scene.GetBoneWorldMatrices(a.ObjectId);
            var child = scene.GetBoneWorldMatrices(b.ObjectId);
            var shown = scene.Frame.Surface.Snapshot;
            Near(xA * h, parent[0].M41);
            Near(xA * h, parent[1].M41);
            Near(xA * h, shown.GetVertex(b.Model.Vertices.Count).Position.X);
            Near(spacing + xB * h, child[1].M41);
            Near(spacing + xB * h, shown.GetVertex(1).Position.X);
            Near(attached ? xA * h : 0, child[0].M41);
            Near(attached ? xA * h : 0, shown.GetVertex(0).Position.X);
        }

        static void Near(double expected, float actual) => Assert.InRange(Math.Abs(expected - actual), 0, 1e-6);
    }

    private static SceneActorMotion ContactActor(SceneCompositionEditor layout, bool parent, bool collide, float spacing)
    {
        const byte groupA = 2, groupB = 5;
        var center = parent ? Vector3.Zero : new Vector3(spacing, 0, 0);
        var sphere = new PmxRigidBody
        {
            Name = "sphere", EnglishName = "", BoneIndex = parent ? 0 : 1, Group = parent ? groupA : groupB,
            CollisionGroup = (ushort)(parent && !collide ? 0 : 1 << (parent ? groupB : groupA)),
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = center, Rotation = default,
            Mass = parent ? 2 : 1, TranslationDamping = 0, RotationDamping = 0, Repulsion = 1, Friction = 0,
            Operation = PmxRigidBodyOperation.Dynamic
        };
        var source = BepuWorkflowFixture.Model();
        var vertices = BallVertices(Vector3.Zero, 0);
        if (!parent) vertices[1] = BallVertex(center, 1);
        var model = new PmxModel
        {
            Header = source.Header, Name = parent ? "parent" : "child", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0], new() { Name = parent ? "late" : "free", EnglishName = "", Position = center,
                ParentIndex = parent ? 0 : -1, DeformDepth = parent ? 1 : 0,
                Flags = parent ? PmxBoneFlags.DeformAfterPhysics : PmxBoneFlags.None }],
            Vertices = vertices,
            Morphs = parent ? [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, new(6, 0, 0), Vector3.Zero)] }] : [],
            RigidBodies = parent ? [sphere] : [Ball(0, new(1, 2, 0), PmxRigidBodyOperation.Static, 0), sphere]
        };
        var actor = layout.Add(model.Name, model.Name + ".pmx", ModelRole.Character, Rest(model));
        return new(actor.Id, model, parent ? new Travel(0, 1, 0, Ramp: true).Motion(true) : new Travel(0, 4, 0).Motion(false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReboundDisplayJustBeforeTheFinalIkKeyKeepsTheEarlierPose(bool attached)
    {
        var model = IkContactPair();
        var rest = Rest(model);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("child", "child.pmx", ModelRole.Character, rest);
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
        var idle = new Travel(0, 10, 0).Motion(false);
        foreach (double interval in new[] { .01, Math.BitDecrement(.01), Math.BitIncrement(.01) })
        {
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(actor.Id, model, idle, PhysicsEnabled: false), new(parent.Id, model, idle, IkEnabled: false)],
                _ => throw new InvalidOperationException(),
                outsideParents: attached ? [new(actor.Id, 0, parent.Id, 0, Matrix4x4.Identity)] : [],
                sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null),
                cancellationToken: Token) { ContinueAfterMotionEnd = true };
            for (int i = 0; i < 10; i++) scene.Advance(interval, Token);
            scene.BindMotion(new(actor.Id, model, SwitchOffAt(4), PhysicsEnabled: false), Token);
            scene.Advance(1d / 30, Token);
            double display = ExpectedFrame(0, [.. Enumerable.Repeat(interval, 10), 1d / 30]);
            Assert.Equal(display, scene.CurrentFrame);
            if (interval < .01) Assert.Equal(Math.BitDecrement(4d), display);
            Assert.InRange(Vector3.Distance(display < 4 ? Vector3.UnitY : Vector3.UnitX,
                scene.GetBoneWorldMatrices(actor.Id)[1].Translation), 0, 1e-5f);
            scene.Advance(1d / 120, Token);
            Assert.InRange(Vector3.Distance(Vector3.UnitX, scene.GetBoneWorldMatrices(actor.Id)[1].Translation), 0, 1e-5f);
        }
    }

    private static void AssertContactSteps(ObservedWorld world, int steps, bool contact)
    {
        Assert.Equal(steps, world.ContactSteps.Count);
        Assert.All(world.ContactSteps, (sample, i) =>
        {
            bool touching = contact && i + 1 == steps;
            Assert.InRange(Vector3.Distance(touching ? Vector3.UnitX : Vector3.UnitY, sample.Tip), 0, 1e-5f);
            if (touching) Assert.True(sample.FreeX > 1.15001f);
            else Assert.Equal(1.15f, sample.FreeX);
        });
    }

    internal static VmdMotion SwitchOffAt(uint key, uint tail = 0) => new()
    {
        BoneKeyframes = new Travel(0, key + tail, 0).Motion(false).BoneKeyframes,
        IkKeyframes = [new() { Switches = [new("goal", true)] },
            new() { Frame = key, Switches = [new("goal", false)] }]
    };

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 16385)]
    [InlineData(ProjectPhysicsBackend.Bullet, 16385)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 32769)]
    [InlineData(ProjectPhysicsBackend.Bullet, 32769)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 65537)]
    [InlineData(ProjectPhysicsBackend.Bullet, 65537)]
    public void SharedRebindPreservesTheTickGridAcrossDiscardedTime(ProjectPhysicsBackend backend, int seconds)
    {
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "free.pmx", ModelRole.Character, Rest(model));
        uint frame = (uint)seconds * 30;
        foreach (int segments in new[] { 1, 2 })
        foreach (var (origin, carry) in new[] { (.00001, false), (.125, false), (0d, false), (0d, true) })
        {
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(actor.Id, model, new Travel(0, frame + 2, 0).Motion(false))],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
                initialFrame: origin, cancellationToken: Token) { ContinueAfterMotionEnd = true };
            for (int i = 0; i < segments; i++) scene.Advance((double)seconds / segments, Token);
            Assert.Equal(10 * segments, world.Steps.Count);
            Assert.InRange(Math.Abs(scene.CurrentFrame - (frame + origin)), 0, 1e-9);

            // A carried half-step changes the displayed clock, not the grid. A shifted origin changes both.
            if (carry) scene.Advance(1d / 240, Token);
            scene.BindMotion(new(actor.Id, model, UnitPush(frame + 1)), Token);
            Assert.Equal(10 * segments, world.Steps.Count);
            AssertReboundTravel(scene, world, hitsEnd: origin == 0);
            scene.Advance(1d / 240, Token);
            Assert.Equal(carry ? 9 : 8, world.Steps.Count);
            Assert.Equal(0, world.Steps[^1].Impulse);
        }
    }

    private static VmdMotion UnitPush(uint end) => new()
    {
        BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = end }],
        MorphKeyframes = [new() { MorphName = "push", Weight = 1 }, new() { MorphName = "push", Frame = end, Weight = 1 }]
    };

    private static void AssertReboundTravel(SceneAnimationSession scene, ObservedWorld current, bool hitsEnd)
    {
        current.Steps.Clear();
        int pushes = hitsEnd ? 4 : 3;
        scene.Advance(1d / 30, Token);
        Assert.Equal(4, current.Steps.Count);
        Assert.Equal(pushes, current.ImpulseCount);
        // Unit mass at rest. The four velocities are 1, 2, 3, then either 4 or 3.
        AssertPosition(hitsEnd ? 10 : 9);
        scene.Advance(1d / 30, Token);
        Assert.Equal(8, current.Steps.Count);
        Assert.Equal(pushes, current.ImpulseCount);
        Assert.All(current.Steps, (step, i) => Assert.Equal(i < pushes ? 1f : 0f, step.Impulse));
        AssertPosition(hitsEnd ? 26 : 21);

        void AssertPosition(int distanceInTicks)
        {
            double expected = distanceInTicks / 120d;
            Assert.InRange(Math.Abs(current.GetBodyWorldTransform(current.ImpulseBody).M41 - expected), 0, 1e-6);
            Assert.InRange(Math.Abs(scene.Frame.Surface.Snapshot.GetVertex(0).Position.X - expected), 0, 1e-6);
        }
    }

    [Fact]
    public void SuppressingImpulsesDoesNotShortenTheMotionOrChangeDiscardedTime()
    {
        var model = ContactPair();
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        using var actor = new CharacterAnimationController(model, new Travel(0, 1, .4).Motion(true), surface, outline);
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
        actor.EnablePhysics(world, 0);
        actor.Advance(1, 120.5 / 120, applyImpulses: false);
        Assert.Equal(10, actor.PhysicsLastStepCount);
        Assert.Equal(110d / 120, actor.PhysicsDiscardedSeconds);
        Assert.All(world.Steps, (step, i) =>
        {
            Assert.InRange(Math.Abs(.04 * (i + 1) - step.Target), 0, 1e-6);
            Assert.Equal(0, step.Impulse);
        });
        actor.Advance(1, .5 / 120, applyImpulses: false);
        Assert.Equal(1, actor.PhysicsLastStepCount);
        Assert.Equal(110d / 120, actor.PhysicsDiscardedSeconds);
    }

    internal readonly record struct Travel(uint Start, uint End, double Distance, bool Ramp = false)
    {
        internal double At(double frame) => Distance * Math.Clamp((frame - Start) / (End - Start), 0, 1);
        internal VmdMotion Motion(bool push) => new()
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = Start },
                new() { BoneName = "root", Frame = End, Translation = new((float)Distance, 0, 0) }],
            MorphKeyframes = !push ? [] : Ramp
                ? [new() { MorphName = "push", Frame = Start, Weight = 0 }, new() { MorphName = "push", Frame = End, Weight = 1 }]
                : [new() { MorphName = "push", Weight = 1 }]
        };
    }

    private static (float BodyX, float VertexX) Play(ProjectPhysicsBackend backend, bool shared, bool push,
        double start, double[] ticks, int expectedSteps, bool realtime = true)
        => PlayPair(backend, shared, push, start, ticks, expectedSteps, realtime, new(0, 1, .4), null);

    private static (float BodyX, float VertexX) PlayPair(ProjectPhysicsBackend backend, bool shared, bool push,
        double start, double[] ticks, int expectedSteps, bool realtime, Travel local, Travel? parent)
    {
        var model = ContactPair();
        var layout = new SceneCompositionEditor();
        var rest = Rest(model);
        var actor = layout.Add(model.Name, "pair.pmx", ModelRole.Character, rest);
        List<SceneActorMotion> motions = [new(actor.Id, model, local.Motion(push))];
        List<SceneOutsideParentBinding> bindings = [];
        if (parent is { } travel)
        {
            var target = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
            motions.Add(new(target.Id, model, travel.Motion(false), PhysicsEnabled: false));
            bindings.Add(new(actor.Id, 0, target.Id, 0, Matrix4x4.Identity));
        }
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        using var scene = new SceneAnimationSession(layout.Objects, motions, _ => world, outsideParents: bindings,
            sharedPhysicsFactory: shared ? () => world : null, initialFrame: start, cancellationToken: Token)
            { ContinueAfterMotionEnd = realtime };
        foreach (double duration in ticks) scene.Advance(duration / 120, Token);

        Assert.Equal(expectedSteps, world.Steps.Count);
        for (int i = 0; i < expectedSteps; i++)
        {
            double boundary = start + (i + 1) / 4d;
            double expected = local.At(boundary) + (parent?.At(boundary) ?? 0);
            Assert.InRange(Math.Abs(expected - world.Steps[i].Target), 0, 1e-6);
            float weight = local.Ramp ? (float)((boundary - local.Start) / (local.End - local.Start)) : 1;
            Assert.Equal(push && boundary <= local.End ? .01f * weight : 0, world.Steps[i].Impulse);
        }
        Assert.Equal(motions.Count, scene.Actors.Count);
        Assert.Equal(local.End, scene.Actors.Single(item => item.ObjectId == actor.Id).LocalFrame);
        Assert.Equal(realtime ? ExpectedFrame(start, ticks.Select(t => t / 120)) : 1, scene.CurrentFrame);
        Assert.Equal(.4f, scene.GetBoneWorldMatrices(actor.Id)[0].M41);
        Assert.Equal(backend == ProjectPhysicsBackend.Bullet, world.UsedBatch);
        float body = world.GetBodyWorldTransform(1).M41;
        float vertex = scene.Frame.Surface.Snapshot.GetVertex(0).Position.X;
        Assert.InRange(MathF.Abs(body - vertex), 0, 1e-6f);
        return (body, vertex);
    }

    internal static OriginalFrameScene Rest(PmxModel model)
    {
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        return new OriginalFrameScene(surface, outline, new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1));
    }

    internal static PmxModel FreeBall(int boneIndex = 0, Vector3? center = null)
        => FreeBall(Ball(boneIndex, center ?? new(0, 2, 0), PmxRigidBodyOperation.Dynamic), 1);

    internal static PmxModel FreeBall(PmxRigidBody body, float push, params PmxMorph[] extraMorphs)
    {
        var source = BepuWorkflowFixture.Model();
        return new PmxModel
        {
            Header = source.Header, Name = "free", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0]], Vertices = source.Vertices,
            Morphs = [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, new(push, 0, 0), Vector3.Zero)] }, .. extraMorphs],
            RigidBodies = [body]
        };
    }

    private static PmxModel ContactPair()
    {
        var source = BepuWorkflowFixture.Model();
        var center = new Vector3(.45f, 2, 0);
        return new()
        {
            Header = source.Header, Name = "pair", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0], new() { Name = "free", EnglishName = "", Position = center, ParentIndex = -1,
                DeformDepth = 0, Flags = PmxBoneFlags.None }],
            Vertices = BallVertices(center, 1),
            Morphs = [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(1, false, new(.01f, 0, 0), Vector3.Zero)] }],
            RigidBodies = [Ball(0, new(0, 2, 0), PmxRigidBodyOperation.Static), Ball(1, center, PmxRigidBodyOperation.Dynamic)]
        };
    }

    private static PmxModel IkContactPair(bool afterPhysicsParent = false)
    {
        var center = new Vector3(1.15f, 0, 0);
        return IkRig(afterPhysicsParent ? [Ball(3, center, PmxRigidBodyOperation.Dynamic, collisionGroup: 0)]
            : [Ball(1, Vector3.UnitX, PmxRigidBodyOperation.Static), Ball(3, center, PmxRigidBodyOperation.Dynamic)],
            afterPhysicsParent);
    }

    internal static PmxModel IkRig(PmxRigidBody[] bodies, bool afterPhysicsParent = false, PmxVertex[]? vertices = null)
    {
        var source = BepuWorkflowFixture.Model();
        var center = new Vector3(1.15f, 0, 0);
        return new()
        {
            Header = source.Header, Name = "ik", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0],
                new() { Name = "tip", EnglishName = "", Position = Vector3.UnitX, ParentIndex = 0,
                    DeformDepth = 0, Flags = PmxBoneFlags.None },
                new() { Name = "goal", EnglishName = "", Position = Vector3.UnitY, ParentIndex = -1,
                    DeformDepth = 1, Flags = afterPhysicsParent ? PmxBoneFlags.Ik | PmxBoneFlags.DeformAfterPhysics : PmxBoneFlags.Ik,
                    IkTargetBoneIndex = 1, IkIterationCount = 8,
                    IkLimit = MathF.PI, IkLinks = [new(0, false, Vector3.Zero, Vector3.Zero)] },
                new() { Name = "free", EnglishName = "", Position = center, ParentIndex = -1,
                    DeformDepth = 0, Flags = PmxBoneFlags.None }],
            Vertices = vertices ?? BallVertices(center, 3), Morphs = [],
            RigidBodies = bodies
        };
    }

    internal static PmxVertex[] BallVertices(Vector3 center, int bone)
        => [BallVertex(center, bone), BallVertex(center + Vector3.UnitX, bone), BallVertex(center + Vector3.UnitZ, bone)];

    private static PmxVertex BallVertex(Vector3 p, int bone)
        => new()
        {
            Position = p, Normal = Vector3.UnitY, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [bone, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
        };

    internal static PmxRigidBody Ball(int bone, Vector3 position, PmxRigidBodyOperation operation,
        ushort collisionGroup = ushort.MaxValue) => new()
    {
        Name = "ball", EnglishName = "", BoneIndex = bone, Group = 0, CollisionGroup = collisionGroup,
        Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.1f), Translation = position, Rotation = Vector3.Zero,
        Mass = 1, TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0, Operation = operation
    };

    internal sealed class ObservedWorld(ICharacterPhysicsMutableBackend world) : ICharacterPhysicsBatchedBackend
    {
        private float target, impulse;
        private Vector3 gravity;
        internal List<Vector3> GravitySteps { get; } = [];
        private int? tip, free;
        internal Vector3 DynamicBodyPosition => world.GetBodyWorldTransform(free ?? throw new InvalidOperationException()).Translation;
        internal List<(Vector3 Tip, float FreeX)> ContactSteps { get; } = [];
        internal List<(float Target, float Impulse)> Steps { get; } = [];
        internal Action<int, float>? TargetObserved { get; set; }
        internal Action? AfterStep { get; set; }
        internal int ImpulseCount { get; private set; }
        internal List<(int Slot, float X)> AddedBodies { get; } = [];
        internal List<int> RemovedBodies { get; } = [];
        internal int Initializations { get; private set; }
        internal int DisposeCount { get; private set; }
        internal int ImpulseBody { get; private set; }
        internal bool UsedBatch { get; private set; }
        public bool SupportsBatchedExecution => world is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true };
        public string Name => world.Name;
        public IReadOnlyList<string> Diagnostics => world.Diagnostics;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses)
        {
            Initializations++;
            world.Initialize(definition, poses);
            for (int i = 0; i < definition.Bodies.Count; i++) TrackBody(definition.Bodies[i], i);
        }
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose)
        {
            int index = world.AddBody(body, pose);
            AddedBodies.Add((index, pose.M41));
            TrackBody(body, index);
            return index;
        }
        private void TrackBody(PhysicsBodyDefinition body, int index)
        {
            // Replacing a shared actor can allocate different slots for the new pair.
            if (body.Mode == PhysicsBodyMode.Kinematic) tip = index;
            else free = index;
        }
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => world.AddJoint(joint, a, b);
        public void RemoveJoint(int index) => world.RemoveJoint(index);
        public void RemoveBody(int index)
        {
            world.RemoveBody(index);
            RemovedBodies.Add(index);
        }
        public void ResetBody(int index, Matrix4x4 pose) => world.ResetBody(index, pose);
        public void SetBodyKinematic(int index, bool kinematic) => world.SetBodyKinematic(index, kinematic);
        public void SetGravity(Vector3 value) => world.SetGravity(gravity = value);
        public Matrix4x4 GetBodyWorldTransform(int index) => world.GetBodyWorldTransform(index);
        private void ObserveTarget(int index, float x)
        {
            if (index == 0) target = x;
            TargetObserved?.Invoke(index, x);
        }
        public void SetKinematicTarget(int index, Matrix4x4 pose, float seconds)
        {
            ObserveTarget(index, pose.M41);
            world.SetKinematicTarget(index, pose, seconds);
        }
        public void ApplyKinematicTargetsBatch(ReadOnlySpan<PhysicsKinematicTargetBatchItem> targets, float seconds)
        {
            UsedBatch = true;
            foreach (var item in targets)
                ObserveTarget(item.BodyIndex, item.WorldTransform.M41);
            ((ICharacterPhysicsBatchedBackend)world).ApplyKinematicTargetsBatch(targets, seconds);
        }
        public void CorrectJointsAndGetBodyTransforms(ReadOnlySpan<PhysicsJointPullBatchItem> joints, ReadOnlySpan<int> ids, Span<Matrix4x4> poses)
            => ((ICharacterPhysicsBatchedBackend)world).CorrectJointsAndGetBodyTransforms(joints, ids, poses);
        public void ApplyImpulse(int index, Vector3 linear, Vector3 angular)
        {
            ImpulseBody = index;
            ImpulseCount++;
            impulse += linear.X;
            world.ApplyImpulse(index, linear, angular);
        }
        public void Step(float seconds)
        {
            GravitySteps.Add(gravity);
            Steps.Add((target, impulse));
            target = float.NaN;
            impulse = 0;
            world.Step(seconds);
            AfterStep?.Invoke();
            if (tip is int a && free is int b)
                ContactSteps.Add((world.GetBodyWorldTransform(a).Translation, world.GetBodyWorldTransform(b).M41));
        }
        public void Dispose() { DisposeCount++; world.Dispose(); }
    }
}
