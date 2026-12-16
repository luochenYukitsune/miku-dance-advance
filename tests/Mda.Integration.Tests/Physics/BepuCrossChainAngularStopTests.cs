// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuCrossChainAngularStopTests(ITestOutputHelper output)
{
    private const float Dt = 1f / 120, AngularSpeed = 3, StepAngle = AngularSpeed * Dt;

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void CoincidentAngularLockMatchesBulletImpulseAndErrorHalving(int direction)
    {
        var bullet = Trace(ProjectPhysicsBackend.Bullet, direction, limit: 0, ticks: 8);
        var candidate = Trace(ProjectPhysicsBackend.BepuMmd, direction, limit: 0, ticks: 8);
        var rows = new List<string> { "tick_120hz,expected_rad,bullet_rad,bepu_mmd_rad" };
        for (int t = 0; t < bullet.Length; t++)
        {
            // Strict violation creates the bilateral row one tick after the impulse.
            // Each subsequent correction removes half the remaining angular error.
            float expected = direction * MathF.ScaleB(StepAngle, -t);
            rows.Add(FormattableString.Invariant($"{t + 1},{expected:R},{bullet[t]:R},{candidate[t]:R}"));
            Assert.InRange(Math.Abs(bullet[t] - expected), 0, .00001f);
            Assert.InRange(Math.Abs(candidate[t] - bullet[t]), 0, .00001f);
        }
        WriteRows($"cross-chain-angular-lock-{(direction > 0 ? "positive" : "negative")}.csv", rows);
    }

    [Fact]
    public void OppositeAngularImpulsesMeasureSignedStopsAndBulletDiscreteRecovery()
    {
        const float limit = .035f;
        var rows = new List<string> { "backend,starting_direction,tick_120hz,signed_angle_z_rad" };
        // Two free steps: the first ends inside the interval, the second outside it. Bullet's
        // following velocity correction removes half the overshoot, then the unilateral stop releases.
        float overshoot = 2 * StepAngle - limit;
        float[] expected = [StepAngle, 2 * StepAngle, limit + .5f * overshoot, limit, limit - .5f * overshoot];
        foreach (var backend in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            var positive = Trace(backend, 1, limit, ticks: 14, reverseAt: 5);
            var negative = Trace(backend, -1, limit, ticks: 14, reverseAt: 5);
            for (int t = 0; t < positive.Length; t++)
            {
                rows.Add(FormattableString.Invariant($"{backend},1,{t + 1},{positive[t]:R}"));
                rows.Add(FormattableString.Invariant($"{backend},-1,{t + 1},{negative[t]:R}"));
                Assert.InRange(Math.Abs(positive[t] + negative[t]), 0, .0001f);
                if (backend == ProjectPhysicsBackend.Bullet && t < expected.Length)
                    Assert.InRange(Math.Abs(positive[t] - expected[t]), 0, .0001f);
                if (backend == ProjectPhysicsBackend.BepuMmd)
                    Assert.InRange(Math.Abs(positive[t]), 0, limit + .003f);
            }
            // The kick at tick six reverses the body and brings it near the other signed stop.
            Assert.InRange(Math.Abs(positive[0] - StepAngle), 0, .0001f);
            Assert.True(positive.Take(5).Max() >= limit - .003f);
            Assert.True(positive.Skip(5).Min() <= -limit + .003f);
        }
        WriteRows("cross-chain-angular-impulse.csv", rows);
    }

    private void WriteRows(string name, List<string> rows)
    {
        foreach (string row in rows) output.WriteLine(row);
        string? folder = Environment.GetEnvironmentVariable("MMD_CROSS_CHAIN_RESULTS");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, name), rows);
        }
    }

    private static float[] Trace(ProjectPhysicsBackend backend, int direction, float limit, int ticks, int reverseAt = -1)
    {
        // A sphere makes the angular momentum/velocity relation independent of orientation.
        var body = new PhysicsBodyDefinition("rotor", -1, PhysicsShapeKind.Sphere, new(.5f),
            Vector3.Zero, Vector3.Zero, .5f, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);
        var joint = new PhysicsJointDefinition("stop", 0, 1, 1, Vector3.Zero, Vector3.Zero,
            Vector3.One, -Vector3.One, new(1, 1, -limit), new(-1, -1, limit), Vector3.Zero, Vector3.Zero);
        var model = new CharacterPhysicsDefinition([], [body with { Mode = PhysicsBodyMode.Kinematic }, body], [joint]);
        using var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        world.Initialize(model, [Matrix4x4.Identity, Matrix4x4.Identity]);
        float inertia = .4f * body.Mass * body.Size.X * body.Size.X;
        var kick = Vector3.UnitZ * (direction * inertia * AngularSpeed);
        world.ApplyImpulse(1, Vector3.Zero, kick);
        var angles = new float[ticks];
        for (int t = 0; t < angles.Length; t++)
        {
            if (t == reverseAt) world.ApplyImpulse(1, Vector3.Zero, -kick);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            angles[t] = MathF.Atan2(pose.M12, pose.M11);
        }
        return angles;
    }
}
