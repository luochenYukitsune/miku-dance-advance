// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Runtime;
using static SeekCpu;

internal static class LongRun
{
    private const int StabilizationSteps = 120;
    private const int WarmFrames = 60;
    private const int Windows = 4;
    private const int WindowFrames = 300;
    private const long MaxHeapDriftBytes = 256L * 1024;
    private const long MinMonotonicGrowthBytes = 4L * 1024;

    private static readonly ProjectPhysicsSettings Physics = new()
    {
        Backend = ProjectPhysicsBackend.BepuMmd,
        SharedWorld = true,
        GravityY = -98,
        GroundEnabled = false
    };

    private static float RootX(int f) => Math.Min(f % 30, 30 - f % 30) / 60f;

    private static long MeasureLiveHeapBytes()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static Matrix4x4 VerifyDeferredFrame(
        SceneAnimationSession session, Observed probe, Guid actorId, int frame,
        OriginalFrameScene scene, long materializationsStart)
    {
        int expectedSteps = StabilizationSteps + 4 * frame;
        if (session.SharedPhysicsStepCount != expectedSteps)
            throw new InvalidOperationException($"Long-run frame {frame} step count mismatch.");
        probe.CheckJoint(expectedSteps, closed: false);
        if (!ReferenceEquals(scene, session.Frame) || session.CurrentFrame != frame || session.IsFaulted)
            throw new InvalidOperationException($"Long-run frame {frame} session state mismatch.");

        var snapshot = scene.Surface.Snapshot;
        var deformation = snapshot.WholeDeformation;
        if (!snapshot.HasDeferredDeformation || snapshot.IsDeferredDeformationMaterialized ||
            deformation is null || deformation.IsMaterialized)
            throw new InvalidOperationException($"Long-run frame {frame} triggered CPU materialization.");

        float x = RootX(frame);
        var rootExpected = Matrix4x4.CreateTranslation(x, 0, 0);
        if (deformation.SkinMatrices.Length != 2 || deformation.SkinMatrices[0] != rootExpected)
            throw new InvalidOperationException($"Long-run frame {frame} skin palette mismatch.");

        var bones = session.GetBoneWorldMatrices(actorId);
        if (bones.Count != 2 || bones[0] != rootExpected)
            throw new InvalidOperationException($"Long-run frame {frame} root bone mismatch.");

        var tip = bones[1];
        if (!float.IsFinite(tip.GetDeterminant()) || tip.M14 != 0 || tip.M24 != 0 || tip.M34 != 0 || tip.M44 != 1)
            throw new InvalidOperationException($"Long-run frame {frame} non-affine tip.");
        var rest = Matrix4x4.CreateTranslation(x, 2, 0);
        if (frame > 0 && tip == rest)
            throw new InvalidOperationException($"Long-run frame {frame} static tip.");

        if (probe.Anchor != Matrix4x4.CreateTranslation(x, 3, 0))
            throw new InvalidOperationException($"Long-run frame {frame} anchor mismatch.");
        var expectedTip = probe.Body;
        expectedTip.M41 = (expectedTip.M41 - x) + x;
        if (tip != expectedTip)
            throw new InvalidOperationException($"Long-run frame {frame} parent-space tip mismatch.");

        if (SceneDeformation.CpuMaterializations != materializationsStart)
            throw new InvalidOperationException($"Long-run frame {frame} unexpected CPU materialization.");
        return tip;
    }

    public static object Check()
    {
        byte[] pmx = PmxWriter.ToBytes(Pendulum.Model());
        byte[] vmd = VmdWriter.ToBytes(Pendulum.Motion());
        using var modelStream = new MemoryStream(pmx, writable: false);
        using var motionStream = new MemoryStream(vmd, writable: false);
        var model = PmxReader.Read(modelStream);
        var motion = VmdReader.Read(motionStream);

        var rest = PmxCharacterLoader.PrepareRestPose(model);
        var layout = new SceneCompositionEditor();
        var item = layout.Add("R", Path.GetFullPath("memory.pmx"), ModelRole.Character,
            new OriginalFrameScene(rest.Surface, rest.Outline,
                new(Vector4.Zero, Matrix4x4.Identity, new(0, 4, -10), 30, 2)));

        MmdBepuPhysicsBackend? real = null;
        Observed? probe = null;
        ICharacterPhysicsMutableBackend Shared()
        {
            Require(real is null, "Rebuilt long-run physics world");
            real = (MmdBepuPhysicsBackend)ProjectPhysicsRuntime.CreateRigid(Physics);
            return probe = new Observed(real);
        }

        long materializationsStart = SceneDeformation.CpuMaterializations;
        var session = new SceneAnimationSession(layout.Objects, [new SceneActorMotion(item.Id, model, motion)],
            _ => throw new InvalidOperationException("Independent world unexpected"), initialFrame: 0,
            sharedPhysicsFactory: Shared, sharedWorldGravity: Physics.Gravity)
            { DeferVertexSkinningToRenderer = true };

        var windowAllocated = new long[Windows];
        var windowHeapAfter = new long[Windows];
        var windowHeapDrift = new long[Windows];
        var windowSummaries = new object[Windows];
        long baselineHeapBytes;
        bool monotonicAllocationBloat;
        int totalFrames = WarmFrames + Windows * WindowFrames;
        int totalSteps = StabilizationSteps + 4 * totalFrames;

        using (session)
        {
            Require(real != null && probe != null, "Missing long-run backend");
            real!.ValidateJointPullSupport();
            var actor = session.Actors.Single();
            Require(actor.ObjectId == item.Id && actor.DurationFrames == 4200 &&
                    actor.HasMotion && actor.Visible && actor.PhysicsEnabled &&
                    actor.MorphsEnabled && session.UsesSharedPhysicsWorld &&
                    session.DeferVertexSkinningToRenderer, "Long-run actor configuration");

            var settled = session.StabilizePhysicsAtCurrentFrame(StabilizationSteps);
            Matrix4x4 previousTip = VerifyDeferredFrame(session, probe!, item.Id, 0, settled, materializationsStart);

            bool warmShifted = false, warmRotated = false, warmChanged = false;
            for (int f = 1; f <= WarmFrames; f++)
            {
                var frameScene = session.Advance(1d / 30);
                var tip = VerifyDeferredFrame(session, probe!, item.Id, f, frameScene, materializationsStart);
                warmShifted |= tip.M41 != RootX(f);
                warmRotated |= tip.M12 != 0 || tip.M21 != 0;
                warmChanged |= tip != previousTip;
                previousTip = tip;
            }
            Require(warmShifted && warmRotated && warmChanged, "No joint motion during warm-up");

            baselineHeapBytes = MeasureLiveHeapBytes();

            for (int w = 0; w < Windows; w++)
            {
                int startFrame = WarmFrames + w * WindowFrames + 1;
                int endFrame = startFrame + WindowFrames - 1;
                bool shifted = false, rotated = false, changed = false;

                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                for (int f = startFrame; f <= endFrame; f++)
                {
                    var frameScene = session.Advance(1d / 30);
                    var tip = VerifyDeferredFrame(session, probe!, item.Id, f, frameScene, materializationsStart);
                    shifted |= tip.M41 != RootX(f);
                    rotated |= tip.M12 != 0 || tip.M21 != 0;
                    changed |= tip != previousTip;
                    previousTip = tip;
                }
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                long heapAfter = MeasureLiveHeapBytes();
                long drift = heapAfter - baselineHeapBytes;

                Require(shifted && rotated && changed, "No joint motion in steady-state window");
                Require(allocated >= 0, "Negative process allocation delta");
                Require(Math.Abs(drift) <= MaxHeapDriftBytes,
                    $"Long-run window {w} FullGC heap drift {drift} exceeded {MaxHeapDriftBytes} bytes.");
                Require(SceneDeformation.CpuMaterializations == materializationsStart,
                    "Long-run steady-state CPU materialization");

                windowAllocated[w] = allocated;
                windowHeapAfter[w] = heapAfter;
                windowHeapDrift[w] = drift;
                windowSummaries[w] = new
                {
                    window = w,
                    startFrame,
                    endFrame,
                    frames = WindowFrames,
                    steps = StabilizationSteps + 4 * endFrame,
                    allocatedBytes = allocated,
                    heapAfterBytes = heapAfter,
                    heapDriftBytes = drift,
                    cpuMaterializations = SceneDeformation.CpuMaterializations - materializationsStart
                };
            }

            bool fullIncreasing = windowAllocated[Windows - 1] - windowAllocated[0] >= MinMonotonicGrowthBytes;
            for (int w = 1; w < Windows; w++)
                fullIncreasing &= windowAllocated[w - 1] < windowAllocated[w];
            bool tailIncreasing = Windows >= 3 &&
                windowAllocated[Windows - 1] - windowAllocated[1] >= MinMonotonicGrowthBytes;
            for (int w = 2; w < Windows; w++)
                tailIncreasing &= windowAllocated[w - 1] < windowAllocated[w];
            monotonicAllocationBloat = fullIncreasing || tailIncreasing;
            Require(!monotonicAllocationBloat,
                $"Long-run per-window allocations grew monotonically: [{string.Join(", ", windowAllocated)}]");

            long allocBaseline = Math.Min(windowAllocated[0], windowAllocated[1]);
            long allocCeiling = allocBaseline + Math.Max(64L * 1024, allocBaseline / 10);
            for (int w = 1; w < Windows; w++)
                Require(windowAllocated[w] <= allocCeiling,
                    $"Long-run window {w} allocation {windowAllocated[w]} exceeded ceiling {allocCeiling}.");
            Require(session.SharedPhysicsStepCount == totalSteps, "Long-run final step count");
        }

        RequireClosed(() => _ = session.Frame, "Long-run frame");
        RequireClosed(() => session.Advance(1d / 30), "Long-run advance");
        RequireClosed(() => real!.ValidateJointPullSupport(), "Long-run backend");
        probe!.CheckReleased();
        probe.CheckJoint(totalSteps, closed: true);
        Require(session.CleanupDiagnostics.Count == 0, "Long-run cleanup");
        Require(SceneDeformation.CpuMaterializations == materializationsStart, "Long-run post-close CPU materialization");

        long maxAbsHeapDriftBytes = windowHeapDrift.Max(Math.Abs);
        return new
        {
            mode = "long-run",
            model = Convert.ToHexString(SHA256.HashData(pmx)),
            motion = Convert.ToHexString(SHA256.HashData(vmd)),
            stabilizationSteps = StabilizationSteps,
            warmFrames = WarmFrames,
            windows = Windows,
            windowFrames = WindowFrames,
            totalFrames,
            totalSteps,
            cpuMaterializations = SceneDeformation.CpuMaterializations - materializationsStart,
            baselineHeapBytes,
            maxAbsHeapDriftBytes,
            heapDriftLimitBytes = MaxHeapDriftBytes,
            monotonicAllocationBloat,
            windowStats = windowSummaries,
            calls = probe.Calls
        };
    }
}
