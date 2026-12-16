// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class RealtimePmmGravityTests
{
    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void DisplayBeforeTheNoiseKeyPreservesTheLastPhysicalGravity(ProjectPhysicsBackend backend, bool shared)
    {
        // Noise starts at frame 1 and holds the previous acceleration until its first half-second update.
        // A genuinely early tick still interpolates the linear track before the switch.
        Check(.75, -17.5f);
        Check(.75 - .00001, -19.9999f);
        Check(.625, -18.75f);
        Check(Math.BitDecrement(.75), -17.5f);
        Check(Math.BitIncrement(.75), -17.5f);

        void Check(double start, float gravity)
            => AssertFall(backend, shared, start, [gravity, gravity], [1d / 120, 1d / 120]);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void SubstepDisplaysDoNotAdvanceTheNoiseTrack(ProjectPhysicsBackend backend, bool shared)
    {
        // Four physical ticks, with the displayed time at the key and on either side.
        const double step = 1d / 300;
        foreach (double interval in new[] { step, Math.BitDecrement(step), Math.BitIncrement(step) })
            AssertFall(backend, shared, 0, [-12.5f, -15, -17.5f, -17.5f, -17.5f],
                [.. Enumerable.Repeat(interval, 10), 1d / 120]);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, 1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 1)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, 1)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, 4)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 4)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, 4)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 4)]
    public void StabilizationSamplesGravityAtTheDisplayWithoutConsumingThePartialTick(
        ProjectPhysicsBackend backend, bool shared, int count)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        using var scene = CreateScene(model, backend, shared, 0, out var world);
        Assert.Equal(shared, scene.UsesSharedPhysicsWorld);

        // The linear track runs from -10 to -20. At frame 1 noise holds the last playback tick's value.
        scene.Advance(1d / 240, token);
        Assert.Empty(world.GravitySteps);
        var result = scene.StabilizePhysicsAtCurrentFrame(count, token);
        Assert.Equal(.125, scene.CurrentFrame);
        Assert.Equal(Enumerable.Repeat(new Vector3(0, -11.25f, 0), count), world.GravitySteps);
        double fall = -11.25 * count * (count + 1) / (2 * 120 * 120);
        Assert.InRange(Math.Abs(world.GetBodyWorldTransform(0).M42 - model.RigidBodies[0].Translation.Y - fall), 0, 1e-6);
        Assert.InRange(Math.Abs(result.Surface.Snapshot.GetVertex(0).Position.Y - model.Vertices[0].Position.Y - fall), 0, 1e-6);

        scene.Advance(1d / 240, token);
        Assert.Equal(.25, scene.CurrentFrame);
        Assert.Equal(count + 1, world.GravitySteps.Count);
        Assert.Equal(-12.5f, world.GravitySteps[^1].Y);
        scene.Advance(2.5 / 120, token);
        Assert.Equal(.875, scene.CurrentFrame);
        Assert.Equal(-17.5f, world.GravitySteps[^1].Y);
        scene.StabilizePhysicsAtCurrentFrame(count, token);
        Assert.Equal(Enumerable.Repeat(new Vector3(0, -18.75f, 0), count), world.GravitySteps.Skip(count + 3));
        scene.Advance(1d / 240, token);
        Assert.Equal(1, scene.CurrentFrame);
        Assert.Equal(2 * count + 4, world.GravitySteps.Count);
        Assert.Equal(-17.5f, world.GravitySteps[^1].Y);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void StabilizationDoesNotAdvanceOrRestartTheNoiseInterval(ProjectPhysicsBackend backend, bool shared)
    {
        var token = TestContext.Current.CancellationToken;
        using var scene = CreateScene(FreeBall(), backend, shared, 0, out var world);
        // Three linear ticks followed by 59 noisy ticks. The gate opens strictly after half a second.
        for (int i = 0; i < 62; i++) scene.Advance(1d / 120, token);
        Assert.Equal(-17.5f, world.GravitySteps[^1].Y);
        scene.StabilizePhysicsAtCurrentFrame(4, token);
        scene.Advance(1d / 120, token);
        Assert.Equal(67, world.GravitySteps.Count);
        Assert.All(world.GravitySteps.Skip(62), value => Assert.Equal(new Vector3(0, -17.5f, 0), value));
        scene.Advance(1d / 120, token);
        Assert.NotEqual(new Vector3(0, -17.5f, 0), world.GravitySteps[^1]);
    }

    private static SceneAnimationSession CreateScene(PmxModel model, ProjectPhysicsBackend backend, bool shared,
        double start, out ObservedWorld world)
    {
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "free.pmx", ModelRole.Character, Rest(model));
        var controls = ScenePmmControlState.Create(GravityTrack(), [new(actor.Id, 0, model)]);
        var motion = PmmMotionAdapter.Convert(controls.ExportDocument().Models[0], model);
        ObservedWorld solver = null!;
        ObservedWorld Create() => solver = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        var scene = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)], _ => Create(),
            sharedPhysicsFactory: shared ? Create : null, initialFrame: start, pmmControls: controls,
            cancellationToken: TestContext.Current.CancellationToken) { ContinueAfterMotionEnd = true };
        world = solver;
        return scene;
    }

    private static void AssertFall(ProjectPhysicsBackend backend, bool shared, double start, float[] gravity, double[] split)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        // In undamped free fall, each acceleration contributes to every remaining step including its own.
        double displacement = gravity.Select((g, i) => (double)g * (gravity.Length - i)).Sum() / (120 * 120);
        Assert.Equal(Play([gravity.Length / 120d]), Play(split));

        (float Body, float Vertex) Play(double[] updates)
        {
            using var scene = CreateScene(model, backend, shared, start, out var world);
            Assert.Equal(shared, scene.UsesSharedPhysicsWorld);
            for (int i = 0; i < updates.Length; i++)
            {
                scene.Advance(updates[i], token);
                Assert.Equal(ExpectedFrame(start, updates.Take(i + 1)), scene.CurrentFrame);
            }
            Assert.Equal(gravity.Select(g => new Vector3(0, g, 0)), world.GravitySteps);
            float body = world.GetBodyWorldTransform(0).M42;
            float vertex = scene.Frame.Surface.Snapshot.GetVertex(0).Position.Y;
            Assert.InRange(Math.Abs(body - model.RigidBodies[0].Translation.Y - displacement), 0, 1e-6);
            Assert.InRange(Math.Abs(vertex - model.Vertices[0].Position.Y - displacement), 0, 1e-6);
            return (body, vertex);
        }
    }

    private static PmmDocument GravityTrack()
    {
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(curve => curve).ToArray();
        return new()
        {
            AnsiCodePage = 932, PanelStates = new byte[7], OutputWidth = 640, OutputHeight = 480, CameraFov = 30,
            Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
            Settings = new() { PhysicsSimulationMode = 1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64],
                SelectionTrailerFlag = 0, CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1 },
            Models = [new()
            {
                Name = new(0, "free", []), Path = new(0, "free.pmx", []), BoneNames = [new(0, "root", [])],
                SelectedMorphIndices = [-1, -1, -1, -1], Visible = true, LastFrame = 60,
                InitialBoneKeyframes = [new() { NextIndex = 1, Rotation = Quaternion.Identity, Interpolation = linear }],
                BoneKeyframes = [new() { ObjectIndex = 1, Frame = 60, Rotation = Quaternion.Identity, Interpolation = linear }],
                InitialModelKeyframe = new() { Visible = true },
                BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)]
            }],
            Gravity = new()
            {
                InitialKeyframe = new() { NextIndex = 1, Acceleration = 1, Direction = -Vector3.UnitY },
                Keyframes = [new() { ObjectIndex = 1, Frame = 1, Acceleration = 2, Direction = -Vector3.UnitY, NoiseEnabled = true, Noise = 2 }]
            }
        };
    }
}
