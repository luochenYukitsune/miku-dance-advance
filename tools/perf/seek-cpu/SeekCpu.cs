// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Runtime;

internal sealed partial class SeekCpu
{
    private const int Start = 90;
    private const int Target = 15;
    internal const int Warm = 120;
    private readonly SceneCompositionEditor layout = new();
    private readonly SceneActorMotion track;
    private readonly ProjectSettings settings = new()
    {
        Physics = new() { Backend = ProjectPhysicsBackend.BepuMmd, SharedWorld = true,
                          GroundEnabled = false, GravityY = -225 }
    };
    private readonly List<Observed>? owners;
    private readonly List<object> rows = [];
    private readonly bool measure;

    private SeekCpu(bool trace, bool measure)
    {
        owners = trace ? [] : null;
        this.measure = measure;
        var model = Ball.Create();
        var motion = new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes = new uint[] { 0, Target, Target + 1, Start }.Select(f => new VmdBoneKeyframe
                { BoneName = "root", Frame = f, Translation = new(f, 0, 0) }).ToArray()
        };
        var rest = PmxCharacterLoader.PrepareRestPose(model);
        var item = layout.Add("ball", Path.GetFullPath("memory.pmx"), ModelRole.Character,
            new OriginalFrameScene(rest.Surface, rest.Outline,
                new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1)));
        track = new(item.Id, model, motion);
    }

    internal static void Require(bool ok, string stage)
    {
        if (!ok) throw new InvalidOperationException(stage);
    }

    internal static string HexBits(float value) => BitConverter.SingleToUInt32Bits(value).ToString("X8");

    internal static SceneVertex BallVertex(float x, float y, float offset) =>
        new(new(x, y + offset, 0), Vector3.UnitZ, Vector2.Zero);

    internal static void RequireClosed(Action probe, string stage)
    {
        try { probe(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException(stage + " still usable after disposal");
    }

    private ICharacterPhysicsMutableBackend Shared(ProjectPhysicsSettings physics)
    {
        Require(physics == settings.Physics, "Unexpected physics settings");
        var real = ProjectPhysicsRuntime.CreateRigid(physics);
        if (owners is null) return real;
        var observed = new Observed((MmdBepuPhysicsBackend)real);
        owners.Add(observed);
        return observed;
    }

    // Semi-implicit Euler, rounding each operation to binary32. The closed form loses one ULP.
    internal static float Height(int steps)
    {
        const float h = 1f / 120;
        float y = 8, v = 0;
        for (int i = 0; i < steps; i++)
        {
            v += -225 * h;
            y += v * h;
        }
        return y;
    }

    private static void Vertices(string stage, OriginalFrameScene scene, Vector3 origin)
    {
        var v = scene.Surface.Snapshot.Vertices;
        Require(v.Length == 3 && v[0].Position == origin && v[1].Position == origin + Vector3.UnitX &&
                v[2].Position == origin + Vector3.UnitY, stage + " vertices");
    }

    private void Verify(string stage, double frame, OriginalFrameScene scene, Matrix4x4 bone,
                        int expectedFrame, int k, params Observed.Counts[] expected)
    {
        // A dynamic body holds X=15 even when the source advances to its next authored key at 16.
        var origin = new Vector3(expectedFrame == Start ? Start : Target, Height(k), 0);
        Require(frame == expectedFrame && bone == Matrix4x4.CreateTranslation(origin),
                $"{stage} frame={frame}, bone={bone.Translation}, expected={origin}");
        Vertices(stage, scene, origin);
        var calls = owners?.Select(o => o.Calls).ToArray();
        if (owners != null)
        {
            if (!calls!.SequenceEqual(expected))
                throw new InvalidOperationException(stage + " calls: " + JsonSerializer.Serialize(calls));
            Require(owners[^1].Body == bone, stage + " rigid pose");
        }
        rows.Add(new
        {
            stage, frame, x = bone.M41, y = bone.M42,
            yBits = BitConverter.SingleToUInt32Bits(bone.M42).ToString("X8"), calls
        });
    }

    private long Stamp() => measure ? Stopwatch.GetTimestamp() : 0;

    private void Project()
    {
        IProjectPhysicsBackendProvider provider = owners == null
            ? ProjectPhysicsRuntime.CreateProjectProvider()
            : new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException("Independent"),
                Shared, poseInitializationSubsteps: Warm);
        using var project = new SceneProjectSession(layout, new(), [track], provider, settings, initialFrame: Start)
            { DeferVertexSkinningToRenderer = true };
        Matrix4x4 Bone(OriginalFrameScene frame)
        {
            var snapshot = project.CaptureRenderSnapshot([new(track.ObjectId, [0])]);
            Require(snapshot.SourceFrame == project.CurrentFrame && ReferenceEquals(frame, snapshot.Scene)
                    && ReferenceEquals(frame, project.Frame), "Project publication");
            return snapshot.SceneInputs[track.ObjectId].BoneWorldMatrices[0];
        }

        var start = project.Frame;
        var active = new Observed.Counts(1, 1, 0, Warm, 0);
        var retired = active with { Dispose = 1 };
        Verify("start", project.CurrentFrame, start, Bone(start), Start, Warm, active);
        OriginalFrameScene? atRelease = null;
        double? releaseFrame = null;
        if (owners != null)
            owners.Single().AtRelease = () => { releaseFrame = project.CurrentFrame; atRelease = project.Frame; };

        long begin = Stamp();
        var target = project.Seek(Target);
        long end = Stamp();
        Require(!ReferenceEquals(start, target), "Old frame was reused");
        Verify("seek", project.CurrentFrame, target, Bone(target), Target, Warm, retired, active);
        if (owners != null)
        {
            Require(releaseFrame == Target && ReferenceEquals(atRelease, target), "Release before publication");
            rows.Add(new { stage = "retire", releaseFrame });
        }
        if (measure) rows.Add(new { stage = "sample", seekTicks = end - begin });

        var next = project.Advance(1d / 30);
        Verify("advance", project.CurrentFrame, next, Bone(next), Target + 1, Warm + 4,
               retired, active with { Step = Warm + 4 });
        Vertices("retained target", target, new(Target, Height(Warm), 0));
        Require(project.CleanupDiagnostics.Count == 0 && !project.CanUndo && !project.CanRedo, "Project state");
    }

    private void Single()
    {
        using var session = new SceneAnimationSession(layout.Objects, [track],
            _ => throw new InvalidOperationException("Independent"), initialFrame: Start,
            sharedPhysicsFactory: () => Shared(settings.Physics), sharedWorldGravity: settings.Physics.Gravity)
            { DeferVertexSkinningToRenderer = true };
        Matrix4x4 Bone(OriginalFrameScene frame)
        {
            Require(ReferenceEquals(frame, session.Frame), "Single publication");
            return session.GetBoneWorldMatrices(track.ObjectId).Single();
        }

        var initial = new Observed.Counts(1, 1, 0, 0, 0);
        var reset = new Observed.Counts(2, 2, 0, 0, 0);
        Verify("start", session.CurrentFrame, session.Frame, Bone(session.Frame), Start, 0, initial);
        long begin = Stamp();
        var target = session.Seek(Target);
        long end = Stamp();
        Verify("seek", session.CurrentFrame, target, Bone(target), Target, 0, reset);

        long beforeWarm = Stamp();
        var warm = session.StabilizePhysicsAtCurrentFrame(Warm);
        long afterWarm = Stamp();
        Verify("stabilize", session.CurrentFrame, warm, Bone(warm), Target, Warm, reset with { Step = Warm });
        if (measure) rows.Add(new { stage = "sample", seekTicks = end - begin, stabilizeTicks = afterWarm - beforeWarm });

        var next = session.Advance(1d / 30);
        Verify("advance", session.CurrentFrame, next, Bone(next), Target + 1, Warm + 4, reset with { Step = Warm + 4 });
        Vertices("retained reset", target, new(Target, 8, 0));
        Vertices("retained target", warm, new(Target, Height(Warm), 0));
        Require(session.CleanupDiagnostics.Count == 0, "Single cleanup");
    }

    private object Run(string route)
    {
        if (route == "project") Project();
        else if (route == "single") Single();
        else if (route == "playback") Playback();
        else throw new ArgumentOutOfRangeException(nameof(route));
        if (owners != null)
        {
            foreach (var owner in owners) owner.CheckReleased();
            rows.Add(new { stage = "closed", releases = owners.Sum(o => o.Calls.Dispose) });
        }
        return new { route, traced = owners != null, rows };
    }

    public static int Main(string[] args)
    {
        try { return Execute(args); }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal const float Ideal = 8 - Warm * (Warm + 1) / 128f;

    internal static List<object> Checks()
    {
        Require(Height(Warm) != Ideal, "Lost the rounding counterexample");
        var checks = new List<object>();
        foreach (string route in new[] { "project", "single" })
        {
            checks.Add(new SeekCpu(false, false).Run(route));
            checks.Add(new SeekCpu(true, false).Run(route));
        }
        return checks;
    }

    private static int Execute(string[] args)
    {
        if (args is ["playback"])
        {
            var direct = new SeekCpu(false, false).Run("playback");
            var tracked = new SeekCpu(true, false).Run("playback");
            Console.WriteLine(JsonSerializer.Serialize(new { mode = "playback", direct, tracked }));
            return 0;
        }
        if (args is ["pose" or "pair" or "joint" or "load" or "open" or "scrub" or "export-cpu" or "long-run"])
        {
            object result = args[0] switch
            {
                "pose" => Pose.Check(),
                "pair" => Pair.Check(),
                "joint" => Joint.Check(),
                "load" => Load.Check(),
                "open" => Open.Check(),
                "scrub" => Scrub.Check(),
                "export-cpu" => ExportCpu.Check(),
                _ => LongRun.Check()
            };
            Console.WriteLine(JsonSerializer.Serialize(result));
            return 0;
        }
        if (args is ["plan" or "audit" or "audit-witness", ..]) return Schedule.Run(args);
        if (args is ["report", ..]) return Report.Run(args);
        bool check = args is ["check"];
        int count = 0;
        if (!check && !(args is ["sample", "project" or "single", var n] && int.TryParse(n, out count) && count > 0))
        {
            Console.Error.WriteLine("SeekCpu check | pose | pair | playback | joint | load | open | scrub | export-cpu | long-run | plan <folder> | audit <folder> <plan-hash> <aa-hash> [abba-hash] | audit-witness <folder> <plan-hash> <batch> <aa-hash> <aa-witness-hash> [<abba-hash> <abba-witness-hash>] | report project|single <count> <hz> <exit> | sample project|single <positive-count>");
            return 2;
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode = args[0], samples = count, runtime = Environment.Version.ToString(), os = RuntimeInformation.OSDescription,
            arch = RuntimeInformation.ProcessArchitecture.ToString(), processors = Environment.ProcessorCount,
            ideal = Ideal, checks = Checks()
        }));
        if (check) return 0;

        string selected = args[1];
        _ = new SeekCpu(false, true).Run(selected); // Discard one complete instrumented sequence.
        var phases = PhaseEvidence.Recorder.Start(count);
        for (int i = 0; i < count; i++)
        {
            phases?.Boundary(i);
            var run = new SeekCpu(false, true).Run(selected);
            Console.WriteLine(JsonSerializer.Serialize(new { i, frequency = Stopwatch.Frequency, run }));
        }
        phases?.Boundary(count);
        phases?.Save();
        ProbeIdentity.RecordSlot();
        return 0;
    }
}
