// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Runtime;
using static SeekCpu;

internal static class ExportCpu
{
    private const int Width = 320;
    private const int HeightPx = 180;
    private const int Fps = 60;
    private const uint PreRollFrames = 15;
    private const uint StartFrame = 15;
    private const uint EndFrame = 22;
    private const long ExpectedFrameCount = 15;
    private const long ExpectedSimulationTicks = 88; // 15 * 4 pre-roll + 14 * 2 interval ticks at 120Hz.

    private static readonly ProjectSettings Settings = new()
    {
        Physics = new()
        {
            Backend = ProjectPhysicsBackend.BepuMmd,
            SharedWorld = true,
            GroundEnabled = false,
            GravityY = -225
        }
    };

    private sealed record FrameRow(long Index, double SourceFrame, int Steps, string BoneY, string VertexSha256);

    private sealed class SyncProgress : IProgress<OfflineFrameProgress>
    {
        private readonly object gate = new();
        private readonly List<OfflineFrameProgress> events = [];

        public void Report(OfflineFrameProgress value)
        {
            lock (gate) events.Add(value);
        }

        public OfflineFrameProgress[] Snapshot()
        {
            lock (gate) return events.ToArray();
        }
    }

    private static string VerifyAndHashVertices(OriginalFrameScene scene, int steps, string stage)
    {
        float offset = Height(steps) - 8f;
        var buffer = new SceneVertex[3];
        var snapshot = scene.Surface.Snapshot;
        Require(snapshot.VertexCount == 3, stage + " vertex count");
        snapshot.CopyVertices(0, buffer);
        Require(buffer[0] == BallVertex(0, 8, offset) &&
                buffer[1] == BallVertex(1, 8, offset) &&
                buffer[2] == BallVertex(0, 9, offset), stage + " vertices");
        return Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes<SceneVertex>(buffer)));
    }

    private static (SceneProjectSession Session, Guid ActorId, List<Observed> Owners) CreateSession(PmxModel model, VmdMotion motion)
    {
        var owners = new List<Observed>();
        var rest = PmxCharacterLoader.PrepareRestPose(model);
        var layout = new SceneCompositionEditor();
        var item = layout.Add("ball", Path.GetFullPath("memory.pmx"), ModelRole.Character,
            new OriginalFrameScene(rest.Surface, rest.Outline,
                new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1)));
        var track = new SceneActorMotion(item.Id, model, motion);
        var provider = new ProjectSettingsBackendProvider(
            (_, _) => throw new InvalidOperationException("Independent backend unexpected"),
            physics =>
            {
                Require(physics == Settings.Physics, "Unexpected export physics settings");
                var real = (MmdBepuPhysicsBackend)ProjectPhysicsRuntime.CreateRigid(physics);
                var observed = new Observed(real);
                owners.Add(observed);
                return observed;
            },
            poseInitializationSubsteps: Warm);
        var session = new SceneProjectSession(layout, new(), [track], provider, Settings, initialFrame: 0)
            { DeferVertexSkinningToRenderer = true };
        Require(owners.Count == 1 && owners[0].Calls == new Observed.Counts(1, 1, 0, Warm, 0), "Initial export world");
        return (session, item.Id, owners);
    }

    private static (FrameRow[] Rows, Observed.Counts[] Calls, int ProgressCount) RunExport(
        PmxModel model, VmdMotion motion, OfflineFramePlan plan, bool overlap)
    {
        string route = overlap ? "overlap" : "serial";
        var (session, actorId, owners) = CreateSession(model, motion);
        var captureGate = new object();
        var rows = new List<FrameRow>((int)ExpectedFrameCount);
        var retained = new List<(OriginalFrameScene Scene, int Steps, string Sha256)>();
        var progress = new SyncProgress();

        async ValueTask Capture(OfflineFrame frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (overlap) await Task.Yield();
            token.ThrowIfCancellationRequested();

            long index = frame.Sample.Index;
            string stage = $"{route}[{index}]";
            Require(frame.Width == Width && frame.Height == HeightPx, stage + " dimensions");
            Require(frame.Sample.PresentationTime == new OfflineFrameTime(index, Fps), stage + " pts");
            var expectedSource = new OfflineFrameTime(StartFrame * 2 + index, 2);
            Require(frame.Sample.RequestedSourceFrame == expectedSource &&
                    frame.Sample.SampledSourceFrame == expectedSource, stage + " sampled source frame");

            int steps = Warm + (int)PreRollFrames * 4 + (int)(2 * index);
            float height = Height(steps);
            var bone = frame.SceneInputs[actorId].BoneWorldMatrices[0];
            Require(bone == Matrix4x4.CreateTranslation(0, height, 0), stage + " bone");

            string sha256 = VerifyAndHashVertices(frame.Scene, steps, stage);
            lock (captureGate)
            {
                Require(index == rows.Count, stage + " capture order");
                rows.Add(new(index, frame.Sample.SampledSourceFrame.ToDouble(), steps, HexBits(bone.M42), sha256));
                if (index == 0 || index == ExpectedFrameCount - 1)
                    retained.Add((frame.Scene, steps, sha256));
            }
        }

        OfflineFrameProgress[] progressEvents;
        using (session)
        {
            var result = OfflineFrameRunner.RunProjectAsync(
                session, plan, Capture, progress,
                sceneInputRequests: [new(actorId, [0])],
                overlapCapture: overlap).GetAwaiter().GetResult();

            Require(result.CompletedFrames == ExpectedFrameCount &&
                    result.SimulationTicks == ExpectedSimulationTicks, route + " run result");
            lock (captureGate)
            {
                Require(rows.Count == ExpectedFrameCount && retained.Count == 2, route + " frame count");
            }
            Require(session.CurrentFrame == EndFrame && !session.IsFaulted, route + " final clock");
            progressEvents = progress.Snapshot();
            Require(progressEvents.Length == ExpectedFrameCount + 1, route + " progress count");
            for (int i = 0; i < progressEvents.Length; i++)
            {
                var ev = progressEvents[i];
                Require(ev.CompletedFrames == i && ev.TotalFrames == ExpectedFrameCount, route + " progress order");
            }
            Require(progressEvents[^1].SimulationTicks == ExpectedSimulationTicks &&
                    progressEvents[^1].PresentationTime == new OfflineFrameTime(ExpectedFrameCount - 1, Fps),
                    route + " final progress");

            Require(owners.Count == 2 &&
                    owners[0].Calls == new Observed.Counts(1, 1, 0, Warm, 1) &&
                    owners[1].Calls == new Observed.Counts(1, 1, 0, Warm + (int)ExpectedSimulationTicks, 0),
                    route + " active backend calls");
            foreach (var item in retained)
                Require(VerifyAndHashVertices(item.Scene, item.Steps, route + " retained") == item.Sha256,
                        route + " retained hash");
        }

        Require(session.CleanupDiagnostics.Count == 0, route + " cleanup diagnostics");
        RequireClosed(() => _ = session.Frame, route + " session frame");
        foreach (var owner in owners) owner.CheckReleased();
        var calls = owners.Select(o => o.Calls).ToArray();
        Require(calls.Length == 2 &&
                calls[0] == new Observed.Counts(1, 1, 0, Warm, 1) &&
                calls[1] == new Observed.Counts(1, 1, 0, Warm + (int)ExpectedSimulationTicks, 1),
                route + " single-dispose proof");
        foreach (var item in retained)
            Require(VerifyAndHashVertices(item.Scene, item.Steps, route + " post-close") == item.Sha256,
                    route + " post-close hash");

        return (rows.ToArray(), calls, progressEvents.Length);
    }

    private static object CheckOutOfRangeEndFrame(PmxModel model, VmdMotion motion)
    {
        var (session, actorId, owners) = CreateSession(model, motion);
        uint durationFrames = session.DurationFrames;
        Require(durationFrames == EndFrame, "Unexpected export duration");
        uint badEndFrame = durationFrames + 1;
        var invalidPlan = new OfflineFramePlan(Width, HeightPx, new OfflineFrameRate(Fps, 1),
            StartFrame, badEndFrame, physicsPreRollFrames: PreRollFrames, includeEndFrame: true);
        int captureCalls = 0;
        bool rejected = false;
        using (session)
        {
            try
            {
                _ = OfflineFrameRunner.RunProjectAsync(
                    session, invalidPlan,
                    (_, _) => { captureCalls++; return ValueTask.CompletedTask; },
                    sceneInputRequests: [new(actorId, [0])],
                    overlapCapture: false).GetAwaiter().GetResult();
            }
            catch (ArgumentOutOfRangeException)
            {
                rejected = true;
            }
            Require(rejected, "Out-of-range endFrame was not rejected");
            Require(captureCalls == 0 && session.CurrentFrame == 0 && !session.IsFaulted &&
                    owners.Count == 1 && owners[0].Calls == new Observed.Counts(1, 1, 0, Warm, 0),
                    "Out-of-range rejection mutated session or physics");
        }
        Require(session.CleanupDiagnostics.Count == 0, "Out-of-range cleanup diagnostics");
        owners.Single().CheckReleased();
        return new
        {
            rejected,
            durationFrames,
            requestedEndFrame = badEndFrame,
            captureCalls,
            calls = owners.Single().Calls
        };
    }

    public static object Check()
    {
        var model = Ball.Create();
        var motion = new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes = new uint[] { 0, StartFrame, EndFrame }
                .Select(f => new VmdBoneKeyframe { BoneName = "root", Frame = f, Translation = new(f, 0, 0) })
                .ToArray()
        };
        byte[] pmxBytes = PmxWriter.ToBytes(model);
        byte[] vmdBytes = VmdWriter.ToBytes(motion);

        var plan = new OfflineFramePlan(Width, HeightPx, new OfflineFrameRate(Fps, 1),
            StartFrame, EndFrame, physicsPreRollFrames: PreRollFrames, includeEndFrame: true);
        Require(plan.FrameCount == ExpectedFrameCount && plan.SimulationStartFrame == 0 &&
                plan.PhysicsPreRollFrames == PreRollFrames, "Offline plan parameters");

        var serial = RunExport(model, motion, plan, overlap: false);
        var overlap = RunExport(model, motion, plan, overlap: true);
        Require(serial.Rows.SequenceEqual(overlap.Rows), "Serial and overlap frames diverged");
        Require(serial.Calls.SequenceEqual(overlap.Calls), "Serial and overlap backend lifecycles diverged");
        var outOfRange = CheckOutOfRangeEndFrame(model, motion);

        return new
        {
            mode = "export-cpu",
            fps = Fps,
            startFrame = StartFrame,
            endFrame = EndFrame,
            preRollFrames = PreRollFrames,
            frameCount = ExpectedFrameCount,
            simulationTicks = ExpectedSimulationTicks,
            model = Convert.ToHexString(SHA256.HashData(pmxBytes)),
            motion = Convert.ToHexString(SHA256.HashData(vmdBytes)),
            serialMatchesOverlap = true,
            serial = new { frames = serial.Rows, calls = serial.Calls, progressEvents = serial.ProgressCount },
            overlap = new { frames = overlap.Rows, calls = overlap.Calls, progressEvents = overlap.ProgressCount },
            outOfRange
        };
    }
}
