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

public sealed class BepuCrossChainPinTests(ITestOutputHelper output)
{
    [Fact]
    public void CoincidentPinReceivesASingleLinearImpulseWithoutRotationOrContact()
    {
        const float dt = 1f / 120;
        var body = new PhysicsBodyDefinition("block", -1, PhysicsShapeKind.Box, new(.1f, .2f, .07f),
            Vector3.Zero, Vector3.Zero, .125f, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);
        var joint = new PhysicsJointDefinition("pin", 0, 1, 1, Vector3.Zero, Vector3.Zero,
            Vector3.Zero, Vector3.Zero, Vector3.One, -Vector3.One, Vector3.Zero, Vector3.Zero);
        var model = new CharacterPhysicsDefinition([], [body with { Mode = PhysicsBodyMode.Kinematic }, body], [joint]);
        var trace = new List<string> { "backend,tick_120hz,pin_x,bullet_prediction_x" };
        foreach (var backend in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            using var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            world.Initialize(model, [Matrix4x4.Identity, Matrix4x4.Identity]);
            // Unit change in linear velocity. With coincident anchors, no moment or pull correction occurs.
            world.ApplyImpulse(1, Vector3.UnitX * body.Mass, Vector3.Zero);
            for (int tick = 1; tick <= 16; tick++)
            {
                world.Step(dt);
                var p = world.GetBodyWorldTransform(1).Translation;
                // Generic6Dof in 2.75 activates each translation axis only on strict limit violation.
                // The first uncorrected tick moves by dt. Subsequent active rows recover half its error.
                float prediction = MathF.ScaleB(dt, 1 - tick);
                trace.Add(FormattableString.Invariant($"{backend},{tick},{p.X:R},{prediction:R}"));
                Assert.Equal(0f, p.Y);
                Assert.Equal(0f, p.Z);
                Assert.InRange(Math.Abs(p.X), 0, dt + 1e-6f);
                if (backend == ProjectPhysicsBackend.Bullet)
                    Assert.InRange(Math.Abs(p.X - prediction), 0, 1e-6f);
            }
        }
        foreach (string line in trace) output.WriteLine(line);
        string? folder = Environment.GetEnvironmentVariable("MMD_CROSS_CHAIN_RESULTS");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "cross-chain-pin-impulse.csv"), trace);
        }
    }
}
