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
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Runtime;

internal static class Joint
{
    private const int WarmFrames = 30;
    private const int StabilizationSteps = 120;
    private static readonly ProjectPhysicsSettings Physics = new()
    {
        Backend = ProjectPhysicsBackend.BepuMmd, SharedWorld = true, GravityY = -98, GroundEnabled = false
    };

    public static object Check()
    {
        byte[] pmx = PmxWriter.ToBytes(Pendulum.Model()), vmd = VmdWriter.ToBytes(Pendulum.Motion());
        var history = new List<Matrix4x4>();
        var tracked = Run(pmx, vmd, history, tracked: true);
        var direct = Run(pmx, vmd, history, tracked: false);
        return new
        {
            mode = "joint", model = Convert.ToHexString(SHA256.HashData(pmx)),
            motion = Convert.ToHexString(SHA256.HashData(vmd)),
            tracked, direct
        };
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void CheckGeometry(OriginalFrameScene frame, IReadOnlyList<Matrix4x4> bones, float x, string tag)
    {
        Require(bones.Count == 2 && bones[0] == Matrix4x4.CreateTranslation(x, 0, 0), tag + " root");
        var snapshot = frame.Surface.Snapshot;
        var points = snapshot.Vertices.ToArray();
        Require(points.Length == 3 && points[0].Position == new Vector3(-1 + x, 3 + x, 0) &&
            points[1].Position == new Vector3(1 + x, 3, 0) && points[2].Position == new Vector3(x, 5, 0) &&
            points.All(p => p.Normal == -Vector3.UnitZ && p.Uv == Vector2.Zero) &&
            snapshot.Vertices.SequenceEqual(points), tag + " geometry");
    }

    private static void CheckTip(float x, int f, bool initial, Matrix4x4 tip, Matrix4x4? body, string tag)
    {
        Require(float.IsFinite(tip.GetDeterminant()) && tip.M14 == 0 && tip.M24 == 0 &&
            tip.M34 == 0 && tip.M44 == 1, tag + " affine tip");
        if (body is { } expected)
        {
            // Solve in the translated parent space, then publish back in model space.
            // Both binary32 roundings matter. The inverse mapping need not be unique.
            expected.M41 = (expected.M41 - x) + x;
            Require(tip == expected, tag + " parent space");
        }
        var rest = Matrix4x4.CreateTranslation(x, 2, 0);
        if (initial) Require(tip == rest, tag + " rest");
        // Specific to this motion and interval. Do not apply to arbitrary animation.
        if (f > 0) Require(tip != rest, tag + " static tip");
    }

    private static void CheckMotion(List<Matrix4x4> tips, int first, int last)
    {
        bool shifted = false, rotated = false, changed = false;
        for (int f = first; f <= last; f++)
        {
            // Entries 0 and 1 are both at frame zero, before and after stabilization.
            var tip = tips[f + 1];
            shifted |= tip.M41 != RootX(f);
            rotated |= tip.M12 != 0 || tip.M21 != 0;
            changed |= tip != tips[f];
        }
        Require(shifted && rotated && changed, $"No joint motion in frames {first}..{last}");
    }

    private static float RootX(int f) => Math.Min(f % 30, 30 - f % 30) / 60f;

    private static void RequireClosed(Action read)
    {
        try { read(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("Retired joint world is still usable.");
    }

    private static object Run(byte[] pmx, byte[] vmd, List<Matrix4x4> history, bool tracked)
    {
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
            Require(real is null, "Rebuilt joint world");
            real = (MmdBepuPhysicsBackend)ProjectPhysicsRuntime.CreateRigid(Physics);
            if (!tracked) return real;
            return probe = new Observed(real);
        }

        var scene = new SceneAnimationSession(layout.Objects, [new SceneActorMotion(item.Id, model, motion)],
            _ => throw new InvalidOperationException("Independent world"), initialFrame: 0,
            sharedPhysicsFactory: Shared, sharedWorldGravity: Physics.Gravity);
        int last = WarmFrames + (tracked ? 301 : 30);
        int steps = 0, differences = 0;
        var tips = tracked ? history : new List<Matrix4x4>();
        var held = new List<Action>();
        OriginalFrameScene? previous = null;

        void Inspect(int f, OriginalFrameScene frame)
        {
            string tag = $"{(tracked ? "tracked" : "direct")} frame {f} state {tips.Count}";
            bool initial = tips.Count == 0;
            Require(f == Math.Max(0, tips.Count - 1), tag + " order");
            steps = initial ? 0 : StabilizationSteps + 4 * f;
            Require(scene.SharedPhysicsStepCount == steps, tag + " steps");
            probe?.CheckJoint(steps, closed: false);
            var actor = scene.Actors.Single();
            Require(scene.CurrentFrame == f && actor.LocalFrame == f && actor.ObjectId == item.Id &&
                actor.DurationFrames == 4200 && actor.HasMotion && actor.Visible && actor.PhysicsEnabled &&
                actor.MorphsEnabled && scene.UsesSharedPhysicsWorld && !scene.IsFaulted &&
                !scene.EnableSharedActorClocks && !scene.ContinueAfterMotionEnd, tag + " actor clock");
            Require(ReferenceEquals(frame, scene.Frame) && !ReferenceEquals(previous, frame), tag + " publication");
            float x = RootX(f);
            var bones = scene.GetBoneWorldMatrices(item.Id);
            CheckGeometry(frame, bones, x, tag);
            var tip = bones[1];
            var body = probe?.Body;
            if (probe != null)
            {
                Require(probe.Anchor == Matrix4x4.CreateTranslation(x, 3, 0), tag + " anchor");
                if (body != tip) differences++;
            }
            CheckTip(x, f, initial, tip, body, tag);
            if (!tracked) Require(tip == history[tips.Count], tag + " shared prefix");
            tips.Add(tip);

            if (f is 15 or 30) held.Add(() =>
            {
                CheckGeometry(frame, bones, x, tag);
                Require(bones[1] == tip, tag + " retained tip");
            });
            Require(scene.SharedPhysicsStepCount == steps && ReferenceEquals(frame, scene.Frame), tag + " readback");
            probe?.CheckJoint(steps, closed: false);
            previous = frame;
        }

        using (scene)
        {
            Require(real != null && (probe != null) == tracked, "Unexpected joint backend");
            real!.ValidateJointPullSupport();
            scene.DeferVertexSkinningToRenderer = true;
            Inspect(0, scene.Frame);
            Inspect(0, scene.StabilizePhysicsAtCurrentFrame(StabilizationSteps));
            for (int f = 1; f <= last; f++) Inspect(f, scene.Advance(1d / 30));
            Require(tips.Count == last + 2 && held.Count == 2, "Incomplete joint sequence");
            CheckMotion(tips, 1, WarmFrames);
            CheckMotion(tips, WarmFrames + 1, last);
            foreach (var read in held) read();
            Require(scene.SharedPhysicsStepCount == steps, "Final joint world");
        }
        foreach (var read in held) read();
        RequireClosed(() => _ = scene.Frame);
        RequireClosed(() => scene.Advance(1d / 30));
        RequireClosed(() => real!.ValidateJointPullSupport());
        probe?.CheckReleased();
        probe?.CheckJoint(steps, closed: true);
        Require(scene.CleanupDiagnostics.Count == 0, "Joint cleanup");
        return new
        {
            states = tips.Count, warm = WarmFrames, play = last - WarmFrames, last, steps,
            bodyDifferences = tracked ? (int?)differences : null, calls = probe?.Calls
        };
    }
}
