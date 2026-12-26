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
using System.Threading;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Runtime;
using static SeekCpu;

internal static class Scrub
{
    internal static object Check() => new { mode = "scrub", warmSteps = Warm, whole = Run(false), split = Run(true) };

    private static void Vertices(OriginalFrameScene scene, float x, int steps)
    {
        float offset = Height(steps) - 8;
        var v = scene.Surface.Snapshot.Vertices;
        Require(v.Length == 3 && v[0] == BallVertex(x, 8, offset) && v[1] == BallVertex(x + 1, 8, offset)
                && v[2] == BallVertex(x, 9, offset), $"Scrub vertices x={x}, steps={steps}");
    }

    private static object Run(bool split)
    {
        var model = Ball.Create();
        var motion = new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes = new uint[] { 0, 15, 16, 42, 90 }.Select(f => new VmdBoneKeyframe
                { BoneName = "root", Frame = f, Translation = new(f, 0, 0) }).ToArray()
        };
        var layout = new SceneCompositionEditor();
        var rest = PmxCharacterLoader.PrepareRestPose(model);
        var item = layout.Add("ball", Path.GetFullPath("memory.pmx"), ModelRole.Character,
            new OriginalFrameScene(rest.Surface, rest.Outline, new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1)));
        var settings = new ProjectSettings
        {
            Physics = new() { Backend = ProjectPhysicsBackend.BepuMmd, SharedWorld = true, GroundEnabled = false, GravityY = -225 }
        };
        var worlds = new List<Observed>();
        var provider = new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException("Independent"),
            physics =>
            {
                var world = new Observed((MmdBepuPhysicsBackend)ProjectPhysicsRuntime.CreateRigid(physics));
                worlds.Add(world);
                return world;
            }, poseInitializationSubsteps: Warm);
        var project = new SceneProjectSession(layout, new(), [new SceneActorMotion(item.Id, model, motion)],
            provider, settings, initialFrame: 90);
        var rows = new List<object>();

        void Observe(string stage, OriginalFrameScene scene, double frame, float x, int steps, Observed owner)
        {
            var actor = project.Actors.Single();
            var snap = project.CaptureRenderSnapshot([new(item.Id, [0])]);
            var bone = snap.SceneInputs[item.Id].BoneWorldMatrices[0];
            Require(project.CurrentFrame == frame && actor.ObjectId == item.Id && actor.LocalFrame == frame &&
                    snap.SourceFrame == frame && ReferenceEquals(scene, project.Frame) && ReferenceEquals(scene, snap.Scene),
                    stage + " publication");
            // A preview resets the pose without adding to the live backend's cumulative step count.
            int expectedCalls = steps == 0 ? Warm : steps;
            Require(bone == Matrix4x4.CreateTranslation(x, Height(steps), 0) && owner.Body == bone &&
                    owner.Calls.Step == expectedCalls, stage + " body or steps");
            Vertices(scene, x, steps);
            rows.Add(new
            {
                stage, frame = project.CurrentFrame, x = bone.M41, yBits = HexBits(bone.M42),
                vertexYBits = HexBits(scene.Surface.Snapshot.Vertices[0].Position.Y), calls = owner.Calls
            });
        }

        OriginalFrameScene preview, settled;
        using (project)
        {
            var live = worlds.Single();
            Observe("start", project.Frame, 90, 90, Warm, live);
            Observe("preview", project.SeekWithoutPhysicsPreRoll(15), 15, 15, 0, live);
            SceneSeekRequest Capture() => project.TryCaptureSeekRequest(15)
                ?? throw new InvalidOperationException("Expected pre-roll");
            var old = Capture();
            using var stale = old.Prepare();
            Require(old.IsCurrent(project) && worlds.Count == 2 && worlds[1].Calls.Step == Warm,
                    "Detached warmup");

            // A second gesture returns to the same pose. Its predecessor must still be stale.
            Observe("reverse", project.SeekWithoutPhysicsPreRoll(42), 42, 42, 0, live);
            preview = project.SeekWithoutPhysicsPreRoll(15);
            Observe("return", preview, 15, 15, 0, live);
            Require(!old.IsCurrent(project) && !project.TryPublishSeek(stale), "Stale scrub accepted");
            worlds[1].CheckReleased();
            Require(ReferenceEquals(project.Frame, preview) && project.CurrentFrame == 15, "Stale publication");
            var request = Capture();
            var cancelled = new CancellationToken(canceled: true);
            try
            {
                using var unexpected = request.Prepare(cancelled);
                throw new InvalidOperationException("Cancelled scrub prepared");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled) { }
            Require(worlds.Count == 2 && request.IsCurrent(project) && ReferenceEquals(project.Frame, preview) &&
                    project.CurrentFrame == 15 && live.Calls.Step == Warm,
                    "Cancelled scrub changed live state");

            using var ready = request.Prepare();
            Require(worlds.Count == 3 && worlds[2].Calls.Step == Warm && live.Calls.Dispose == 0 &&
                    ReferenceEquals(preview, project.Frame), "Pending scrub");
            Require(project.TryPublishSeek(ready), "Scrub handoff");
            settled = project.Frame;
            Require(!ReferenceEquals(preview, settled) && !project.TryPublishSeek(ready), "Scrub republished");
            live.CheckReleased();
            var active = worlds[2];
            Observe("commit", settled, 15, 15, Warm, active);
            if (split)
            {
                Observe("half", project.Advance(1d / 240), 15.125, 15, Warm, active);
                Observe("step", project.Advance(1d / 240), 15.25, 15, Warm + 1, active);
            }
            Observe("advance", project.Advance(split ? 3d / 120 : 1d / 30), 16, 15, Warm + 4, active);
            Require(!project.CanUndo && !project.CanRedo && worlds.Count == 3, "Scrub history");
        }
        foreach (var world in worlds) world.CheckReleased();
        Require(project.CleanupDiagnostics.Count == 0, "Scrub cleanup");
        Vertices(preview, 15, 0);
        Vertices(settled, 15, Warm);
        return new { rows, released = worlds.Select(w => w.Calls).ToArray() };
    }
}
