// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ManagedCoupledSoakTests(ITestOutputHelper output)
{
    private static readonly Vector3 Gravity = new(0, -9.8f, 0);
    private static readonly Matrix4x4[] Bones = [Matrix4x4.Identity];
    private static readonly CharacterPhysicsDefinition Character = new([new(-1, Matrix4x4.Identity)],
        [new("attached sphere", 0, PhysicsShapeKind.Sphere, new(.1f), new(.5f, 2.5f, 0),
            Vector3.Zero, 1, .08f, .1f, 0, .4f, 0, 0, PhysicsBodyMode.Dynamic)], []);
    private static readonly Vector3[] Rest = [new(0, 3, 0), new(.5f, 3, 0), new(0, 2.5f, 0), new(.5f, 2.5f, 0)];
    private static readonly SoftBodyDefinition Cloth = new("cloth", SoftBodyShape.TriMesh,
        [0, 1, 2, 3], Rest, [0, 2, 1, 1, 2, 3], [0, 1], [new(0, 3)], new() { CollisionMask = 0 });

    private sealed class Actor(SharedCharacterPhysicsSession world, int index) : IDisposable
    {
        public readonly Guid Id = new(index + 1, 0, 0, new byte[8]);
        public readonly Vector3[] Targets = Rest.Select(p => p + new Vector3(3 * index, 0, 0)).ToArray();
        public ICharacterSoftBodyBinding Binding { get; private set; } = null!;
        public bool Frozen { get; set; }

        public void Add()
        {
            world.AddActor(Id, Character, Matrix4x4.CreateTranslation(3 * index, 0, 0), Bones);
            Bind();
        }

        public void Bind()
        {
            Binding = world.CreateSoftBodyBinding(Id);
            Binding.Initialize([Cloth], Targets);
            Binding.SetFrozen(Frozen);
        }

        public void Pose(int subframe)
        {
            float offset = MathF.Sin((subframe + index * 17) * .023f) * .16f;
            for (int i = 0; i < Rest.Length; i++)
                Targets[i] = Rest[i] + new Vector3(3 * index + offset, 0, 0);
        }

        public SharedPhysicsActorSample Sample() => new(Id, Bones) { Frozen = Frozen };
        public void Dispose() => Binding.Dispose();
    }

    [Fact]
    public void SharedWorldRetainsFiniteRigidAndSoftSamplesAcross3600PlaybackFrames()
    {
        var owner = new MmdBepuPhysicsBackend(Gravity, 0, coupledSoftBodies: true);
        using var world = new SharedCharacterPhysicsSession(owner);
        var actors = new List<Actor>();
        var events = new Random(41239);
        int nextSeek = 29, timeline = 0, seeks = 0, zeroSeeks = 0, additions = 0, removals = 0, frozenSteps = 0;
        var evidence = Environment.GetEnvironmentVariable("MMD_SOFT_AUDIT_DIRECTORY");
        if (evidence is not null) Directory.CreateDirectory(evidence);
        using var writer = new BinaryWriter(evidence is null ? Stream.Null : File.Create(Path.Combine(evidence, "coupled-trajectory.bin")));
        void Add(int index)
        {
            var actor = new Actor(world, index);
            actor.Pose(timeline);
            actor.Add();
            actors.Add(actor);
            additions++;
        }
        try
        {
            Add(0); Add(1);
            for (int frame = 0; frame < 3600; frame++)
            {
                if (frame % 120 == 20) Add(2);
                if (frame % 120 == 85)
                {
                    var last = actors[^1];
                    last.Dispose();
                    world.RemoveActor(last.Id);
                    actors.RemoveAt(actors.Count - 1);
                    Assert.False(world.ContainsActor(last.Id));
                    removals++;
                }
                if (frame == nextSeek)
                {
                    seeks++;
                    timeline = seeks % 4 == 0 ? 0 : events.Next(1, 3600) * 4;
                    if (timeline == 0) zeroSeeks++;
                    foreach (var actor in actors) actor.Pose(timeline);
                    world.ResetAll(actors.Select(a => a.Sample()).ToArray());
                    Assert.Equal(0, world.StepCount);
                    foreach (var actor in actors)
                    {
                        Assert.Throws<ObjectDisposedException>(() => actor.Binding.Sample());
                        actor.Dispose();
                        actor.Bind();
                    }
                    nextSeek = frame + events.Next(19, 54);
                }
                actors[1].Frozen = frame % 75 is >= 21 and < 43;
                foreach (var actor in actors) actor.Binding.SetFrozen(actor.Frozen);
                var samples = actors.Select(a => a.Sample()).ToArray();
                var frozenBefore = actors[1].Frozen ? Assert.Single(actors[1].Binding.Sample()).Positions.ToArray() : null;
                writer.Write(frame);
                writer.Write(timeline);
                writer.Write(actors.Count);
                for (int substep = 0; substep < 4; substep++)
                {
                    timeline++;
                    foreach (var actor in actors)
                    {
                        if (actor.Frozen) continue;
                        actor.Pose(timeline);
                        actor.Binding.SetTargets(actor.Targets);
                    }
                    long before = world.StepCount;
                    var reflected = world.Step(samples);
                    Assert.Equal(before + 1, world.StepCount);
                    foreach (var actor in actors)
                    {
                        WriteMatrix(writer, world.GetBodyWorldTransform(actor.Id, 0));
                        WriteMatrix(writer, Assert.Single(reflected[actor.Id]));
                        var cloth = Assert.Single(actor.Binding.Sample());
                        Assert.Equal(4, cloth.VertexIndices.Length);
                        for (int i = 0; i < cloth.VertexIndices.Length; i++)
                        {
                            writer.Write(cloth.VertexIndices[i]);
                            WriteVector(writer, cloth.Positions[i]);
                            WriteVector(writer, cloth.Normals[i]);
                        }
                        if (actor.Frozen)
                        {
                            Assert.Equal(frozenBefore, cloth.Positions);
                            frozenSteps++;
                        }
                    }
                }
            }
            Assert.False(world.IsFaulted);
            Assert.Equal(32, additions);
            Assert.Equal(30, removals);
            Assert.True(seeks > 75 && zeroSeeks > 18 && frozenSteps > 0);
            output.WriteLine($"3600 frames, 14400 owner steps, {seeks} seeks ({zeroSeeks} to zero), {additions} additions, {removals} removals, {frozenSteps} frozen actor steps.");
        }
        finally
        {
            foreach (var actor in actors) actor.Dispose();
        }
    }

    [Fact]
    public void HundredCoupledWorldsReleaseTheirOwnersAndBindings()
    {
        var references = new List<WeakReference>();
        var rows = new List<string> { "cycles,handles,liveManagedBytes" };
        _ = CreateAndRelease();
        using var process = Process.GetCurrentProcess();
        process.Refresh(); _ = process.HandleCount;
        for (int cycle = 0; cycle <= 100; cycle++)
        {
            if (cycle != 0) references.AddRange(CreateAndRelease());
            if (cycle % 10 != 0) continue;
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            process.Refresh();
            rows.Add(FormattableString.Invariant($"{cycle},{process.HandleCount},{GC.GetTotalMemory(false)}"));
            Assert.DoesNotContain(references, reference => reference.IsAlive);
        }
        Assert.Equal(400, references.Count);
        var evidence = Environment.GetEnvironmentVariable("MMD_SOFT_AUDIT_DIRECTORY");
        if (evidence is not null)
        {
            Directory.CreateDirectory(evidence);
            File.WriteAllLines(Path.Combine(evidence, "coupled-release.csv"), rows);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateAndRelease()
    {
        var owner = new MmdBepuPhysicsBackend(Gravity, 0, coupledSoftBodies: true);
        using var world = new SharedCharacterPhysicsSession(owner);
        using var first = new Actor(world, 0);
        using var second = new Actor(world, 1);
        first.Add(); second.Add();
        world.Step([first.Sample(), second.Sample()]);
        _ = first.Binding.Sample();
        _ = second.Binding.Sample();
        return [new(owner), new(world), new(first.Binding), new(second.Binding)];
    }

    private static void WriteMatrix(BinaryWriter writer, Matrix4x4 value)
    {
        foreach (float component in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in value)))
        {
            Assert.True(float.IsFinite(component));
            writer.Write(component);
        }
    }

    private static void WriteVector(BinaryWriter writer, Vector3 value)
    {
        Assert.True(float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z));
        writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
    }
}
