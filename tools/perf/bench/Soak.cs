// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;

namespace PerfBench;

internal static class Soak
{
    // Restrict the diagnostic to the existing world. A second, independently stepped backend
    // could remain finite even while the live animation's unbound rigid bodies become invalid.
    private static readonly FieldInfo SharedWorld = typeof(SceneAnimationSession).GetField("sharedWorld",
        BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException("SceneAnimationSession.sharedWorld");
    private static SharedCharacterPhysicsSession LiveWorld(SceneAnimationSession session) =>
        SharedWorld.GetValue(session) as SharedCharacterPhysicsSession ?? throw new InvalidOperationException("The shared world is absent.");

    private readonly record struct MemorySample(int Cycle, long LiveBytes, long HeapBytes, long WorkingSet,
        long PrivateBytes, int Handles, int Gen0, int Gen1, int Gen2);

    public static object Playback(BenchConfig config, int seed)
    {
        if (config.Physics != "shared") throw new ArgumentException("The endurance study requires --physics shared.");
        var scene = new BenchScene(config, checked((uint)(config.Frames + config.Warmup + 240)));
        using var session = scene.CreateSession();
        const double dt = 1d / 30;
        var random = new Random(seed);
        var actors = scene.Motions.Take(config.Characters).ToArray();
        if (actors.Any(a => a.Model.RigidBodies.Count == 0)) throw new ArgumentException("Every endurance actor must have rigid bodies.");
        var poseMs = new double[config.Frames];
        var operations = new List<object>();
        var memory = new List<MemorySample>();
        using var process = Process.GetCurrentProcess();
        int seeks = 0, resets = 0, removals = 0, additions = 0, disabled = 0, enabled = 0;
        long checkedBones = 0, checkedBodies = 0;
        for (int i = 0; i < config.Warmup; i++) session.Advance(dt);
        memory.Add(MeasureMemory(process, 0, collect: true));
        int nextSeek = random.Next(30, 61);
        int changingActor = 0, disabledActor = -1;
        for (int frame = 0; frame < config.Frames; frame++)
        {
            if (frame == nextSeek)
            {
                bool rewind = seeks % 4 == 3;
                int target = rewind ? 0 : random.Next(Math.Max(1, (int)scene.DurationFrames - 120));
                session.Seek(target);
                if (session.CurrentFrame != target) throw new InvalidOperationException("Seek did not reach its absolute target.");
                operations.Add(new { frame, kind = rewind ? "rewind" : "seek", target });
                ++seeks;
                if (rewind) ++resets;
                nextSeek += random.Next(30, 61);
            }
            // Clearing and binding are the live scene's shared-world RemoveActor / AddActor route.
            // Perform the pair at one clock boundary so even a one-character run keeps advancing.
            if (frame % 180 == 64)
            {
                var motion = actors[changingActor++ % actors.Length];
                session.ClearMotion(motion.ObjectId);
                if (LiveWorld(session).ContainsActor(motion.ObjectId)) throw new InvalidOperationException("Cleared actor remains in the shared solver.");
                ++removals;
                session.BindMotion(motion);
                if (!LiveWorld(session).ContainsActor(motion.ObjectId)) throw new InvalidOperationException("Restored actor is absent from the solver.");
                ++additions;
                operations.Add(new { frame, kind = "remove-add", actor = (changingActor - 1) % actors.Length });
            }
            if (frame % 120 == 6)
            {
                disabledActor = (frame / 120) % actors.Length;
                var actor = actors[disabledActor];
                session.SetActorOptions(actor.ObjectId, actor.IkEnabled, actor.MorphsEnabled, false);
                if (LiveWorld(session).ContainsActor(actor.ObjectId)) throw new InvalidOperationException("Disabled actor still has rigid bodies.");
                ++disabled;
                operations.Add(new { frame, kind = "disable", actor = disabledActor });
            }
            if (frame % 120 == 9 && disabledActor >= 0)
            {
                var actor = actors[disabledActor];
                session.SetActorOptions(actor.ObjectId, actor.IkEnabled, actor.MorphsEnabled, true);
                if (!LiveWorld(session).ContainsActor(actor.ObjectId)) throw new InvalidOperationException("Enabled actor has no rigid bodies.");
                ++enabled;
                operations.Add(new { frame, kind = "enable", actor = disabledActor });
                disabledActor = -1;
            }
            double before = session.CurrentFrame;
            long start = Stopwatch.GetTimestamp();
            session.Advance(dt);
            poseMs[frame] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (session.CurrentFrame <= before || session.IsFaulted) throw new InvalidOperationException($"Playback did not advance at frame {frame}.");
            var world = LiveWorld(session);
            foreach (var actor in actors)
            {
                var bones = session.GetBoneWorldMatrices(actor.ObjectId);
                if (bones.Count != actor.Model.Bones.Count) throw new InvalidOperationException("Bone count changed.");
                foreach (var transform in bones) RequireFinite(transform, frame);
                checkedBones += bones.Count;
                if (!world.ContainsActor(actor.ObjectId)) continue;
                for (int b = 0; b < actor.Model.RigidBodies.Count; b++)
                    RequireFinite(world.GetBodyWorldTransform(actor.ObjectId, b), frame);
                checkedBodies += actor.Model.RigidBodies.Count;
            }
            if ((frame + 1) % 180 == 0) memory.Add(MeasureMemory(process, frame + 1, collect: false));
        }
        int window = Math.Max(1, Math.Min(180, poseMs.Length / 2));
        var windows = Enumerable.Range(0, (poseMs.Length + window - 1) / window)
            .Select(i => { var samples = poseMs.Skip(i * window).Take(window).Order().ToArray(); return new { first = i * window + 1, count = samples.Length,
                p50 = PerfBench.Playback.Percentile(samples, .5), p95 = PerfBench.Playback.Percentile(samples, .95) }; }).ToArray();
        memory.Add(MeasureMemory(process, config.Frames, collect: true));
        return new { schema = Output.Schema, status = "ok", scene.RigidBackendName, config.Characters, config.Frames, config.Warmup, seed,
            seeks, resets, removals, additions, disabled, enabled, checkedBones, checkedBodies, poseMs, windows, operations, memory };
    }

    public static object WorldCycles(BenchConfig config, int cycles)
    {
        if (cycles < 1) throw new ArgumentOutOfRangeException(nameof(cycles));
        var model = PmxReader.Read(config.Models[0]);
        var definition = PmxCharacterPhysicsAdapter.Convert(model).Definition;
        var rest = definition.Bones.Select(b => b.RestWorld).ToArray();
        if (definition.Bodies.Count == 0) throw new ArgumentException("Supply a model with rigid bodies.");
        var memory = new MemorySample[cycles + 1];
        using var process = Process.GetCurrentProcess();
        // Exclude first-use JIT, shared libraries and page commits from the first measured lifetime.
        ExecuteWorldCycle(config, definition, rest);
        memory[0] = MeasureMemory(process, 0, collect: true);
        for (int cycle = 1; cycle <= cycles; cycle++)
        {
            var (backend, world) = ExecuteWorldCycle(config, definition, rest);
            memory[cycle] = MeasureMemory(process, cycle, collect: true);
            if (backend.IsAlive || world.IsAlive) throw new InvalidOperationException($"Disposed world is strongly reachable after collection in cycle {cycle}.");
        }
        return new { schema = Output.Schema, status = "ok", solver = config.Solver.ToString(), cycles, actors = config.Characters,
            bodiesPerActor = definition.Bodies.Count, jointsPerActor = definition.Joints.Count, releasedBackendWorldPairs = cycles, memory };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Backend, WeakReference World) ExecuteWorldCycle(BenchConfig config, CharacterPhysicsDefinition definition, Matrix4x4[] rest)
    {
        var backend = ProjectPhysicsRuntime.CreateRigid(config.Solver);
        using var world = new SharedCharacterPhysicsSession(backend);
        var samples = new SharedPhysicsActorSample[config.Characters];
        for (int i = 0; i < samples.Length; i++)
        {
            var id = Guid.NewGuid();
            world.AddActor(id, definition, Matrix4x4.CreateTranslation(i * 8, 0, 0), rest);
            samples[i] = new(id, rest);
        }
        for (int substep = 0; substep < 4; substep++)
            foreach (var bones in world.Step(samples).Values)
                foreach (var transform in bones) RequireFinite(transform, substep);
        return (new(backend), new(world));
    }

    private static void RequireFinite(in Matrix4x4 transform, int frame)
    {
        foreach (float x in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in transform)))
            if (!float.IsFinite(x)) throw new ArithmeticException($"Non-finite transform at frame {frame}.");
    }

    private static MemorySample MeasureMemory(Process process, int cycle, bool collect)
    {
        if (collect)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        }
        process.Refresh();
        return new(cycle, GC.GetTotalMemory(false), GC.GetGCMemoryInfo().HeapSizeBytes, process.WorkingSet64,
            process.PrivateMemorySize64, process.HandleCount, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }
}
