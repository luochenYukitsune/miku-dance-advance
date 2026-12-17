// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Physics;

namespace CpuSample;

internal static class Example
{
    private static ICharacterPhysicsBackend Open(float acceleration)
    {
        Vector3 gravity = new(0, acceleration, 0);
#if BEPU
        return new Yukiori.Physics.Bepu.MmdBepuPhysicsBackend(gravity, groundY: null);
#elif BULLET
        return new Yukiori.Physics.Bullet.BulletCharacterPhysicsBackend(gravity, groundY: null);
#endif
    }

    internal static void Run()
    {
        using var left = Ball.Create();
        using var right = Ball.Create();
        var down = Open(-225);
        var up = Open(225);
        left.EnablePhysicsAt(down, 0);
        right.EnablePhysicsAt(up, 0);
        for (int k = 0; k <= 8; k++)
        {
            Step(left, down, k, -1);
            Step(right, up, k, 1);
            if (k == 4)
            {
                left.ResetPhysics(0);
                for (int i = 0; i <= k; i++) Step(left, down, i, -1);
                Check(right, up, k, 1);
            }
        }
        Console.WriteLine($"TRACE {left.PhysicsBackendName} down={Height(left)} up={Height(right)}");
        left.DisablePhysics();
        Released(down);
        left.SampleAt(0);
        Step(left, null, 1, 0);
        left.Dispose();

        right.ResetPhysics(0);
        for (int k = 0; k <= 8; k++) Step(right, up, k, 1);
        right.SetGravity(Vector3.Zero);
        right.ResetPhysics(0);
        for (int k = 0; k <= 8; k++) Step(right, up, k, 0);
        right.Dispose();
        Released(up);
        CheckRejectedReplacement();
        Console.WriteLine("PASS rigid-isolation-reset-release");
    }

    private static void CheckRejectedReplacement()
    {
        using var actor = Ball.Create();
        var active = Open(-225);
        actor.EnablePhysicsAt(active, 0);
        Step(actor, active, 1, -1);
        var before = actor.CurrentSample;
        Host.Throws<InvalidOperationException>(() => actor.EnablePhysicsAt(active, 0));

        // Even a frame validation failure consumes a fresh backend. Only the active owner survives.
        var fresh = Open(225);
        Host.Throws<ArgumentOutOfRangeException>(() => actor.EnablePhysicsAt(fresh, double.NaN));
        Released(fresh);
        if (!ReferenceEquals(before.Surface, actor.CurrentSample.Surface) || actor.CleanupDiagnostics.Count != 0)
            throw new InvalidOperationException("Rejected replacement changed the display or failed to clean up.");
        Step(actor, active, 2, -1);
    }

    private static float Height(CharacterAnimationController actor) =>
        actor.BoneWorldMatrices.Single().Translation.Y;

    private static void Step(CharacterAnimationController actor, ICharacterPhysicsBackend? backend, int k, int sign)
    {
        if (k > 0) actor.Advance(k / 4d, 1d / 120);
        Check(actor, backend, k, sign);
    }

    private static void Check(CharacterAnimationController actor, ICharacterPhysicsBackend? backend, int k, int sign)
    {
        // Semi-implicit Euler, initial velocity 0, acceleration ±225, h=1/120, no damping.
        var expected = new Vector3(0, 8 + sign * k * (k + 1) / 128f, 0);
        if (actor.PhysicsEnabled != (backend != null) || actor.PhysicsFaulted ||
            actor.PhysicsLastStepCount != (k > 0 && backend != null ? 1 : 0) ||
            actor.PhysicsDiscardedSeconds != 0 || actor.BoneWorldMatrices.Single().Translation != expected ||
            (backend != null && backend.GetBodyWorldTransform(0).Translation != expected))
            throw new InvalidOperationException($"Rigid step {k} expected {expected}, bone Y={Height(actor)}");
    }

    private static void Released(ICharacterPhysicsBackend backend)
    {
        static void Closed(Action action)
        {
            try { action(); }
            catch (ObjectDisposedException) { return; }
            throw new InvalidOperationException("Backend still usable after release.");
        }

        Closed(() => backend.GetBodyWorldTransform(0));
        Closed(() => ((ICharacterGravityBackend)backend).SetGravity(Vector3.Zero));
    }
}
