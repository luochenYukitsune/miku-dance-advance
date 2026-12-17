// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Physics;

internal sealed partial class SeekCpu
{
    private const int WarmFrames = 30;
    private const int PlaybackFrames = WarmFrames + 4;

    private static string Bits(float value) => BitConverter.SingleToUInt32Bits(value).ToString("X8");

    private static object ReadBall(string stage, OriginalFrameScene scene, Matrix4x4 bone, int steps, bool retained)
    {
        float height = Height(steps);
        Require(bone == Matrix4x4.CreateTranslation(0, height, 0), stage + " bone");
        var snapshot = scene.Surface.Snapshot;
        var skin = snapshot.WholeDeformation;
        // The initial scene predates the deferred skinning switch.
        float offset = height - 8;
        Require(snapshot.HasDeferredDeformation == (steps != 0) &&
                snapshot.IsDeferredDeformationMaterialized == retained, stage + " before read");
        Require(steps == 0 ? skin is null :
                skin != null && skin.SkinMatrices.Length == 1 &&
                skin.SkinMatrices[0] == Matrix4x4.CreateTranslation(0, offset, 0), stage + " palette");

        // Round the skin translation first. Adding the bind position back need not recover height.
        SceneVertex Point(float x, float y) => new(new(x, y + offset, 0), Vector3.UnitZ, Vector2.Zero);
        var v = snapshot.Vertices.ToArray();
        Require(v.Length == 3 && v[0] == Point(0, 8) && v[1] == Point(1, 8) && v[2] == Point(0, 9),
                stage + " vertices");
        Require(snapshot.IsDeferredDeformationMaterialized == (steps != 0) &&
                snapshot.Vertices.SequenceEqual(v), stage + " repeat");
        return new
        {
            boneY = Bits(bone.M42), skinY = skin == null ? null : Bits(skin.SkinMatrices[0].M42),
            y = v.Select(p => Bits(p.Position.Y)).ToArray()
        };
    }

    private static void RequireDisposed(Action probe, string stage)
    {
        try { probe(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException(stage + " still usable");
    }

    private void Playback()
    {
        ICharacterPhysicsMutableBackend? backend = null;
        ICharacterPhysicsMutableBackend CreateWorld()
        {
            Require(backend == null, "Playback world replaced");
            return backend = Shared(settings.Physics);
        }

        var held = new List<(int frame, OriginalFrameScene scene, IReadOnlyList<Matrix4x4> bones)>();
        OriginalFrameScene? previous = null;
        var session = new SceneAnimationSession(layout.Objects, [track],
            _ => throw new InvalidOperationException("Independent"), initialFrame: 0,
            sharedPhysicsFactory: CreateWorld, sharedWorldGravity: settings.Physics.Gravity)
            { DeferVertexSkinningToRenderer = true };

        void Observe(string phase, int frame, OriginalFrameScene scene)
        {
            string stage = $"{phase} {frame}";
            int expected = phase == "initial" ? 0 : Warm + 4 * frame;
            long steps = session.SharedPhysicsStepCount;
            Require(steps == expected, $"{stage} steps={steps}, expected={expected}");
            var actor = session.Actors.Single();
            Require(actor.ObjectId == track.ObjectId && actor.ObjectId == layout.Objects.Single().Id &&
                    actor.Visible && actor.HasMotion && actor.DurationFrames == Start &&
                    actor.SupportsPhysics && actor.PhysicsEnabled && session.UsesSharedPhysicsWorld &&
                    !session.ContinueAfterMotionEnd && !session.EnableSharedActorClocks && !session.IsFaulted,
                    stage + " actor");
            Require(session.CurrentFrame == frame && actor.LocalFrame == frame &&
                    ReferenceEquals(session.Frame, scene) && !ReferenceEquals(previous, scene), stage + " publication");

            var owner = owners?.Single();
            var calls = owner?.Calls;
            var bones = session.GetBoneWorldMatrices(track.ObjectId);
            var body = owner?.Body;
            if (owner != null)
                Require(calls == new Observed.Counts(1, 1, 0, expected, 0) && body == bones.Single(), stage + " world");
            var point = ReadBall(stage, scene, bones.Single(), expected, retained: false);
            long afterRead = session.SharedPhysicsStepCount;
            Require(afterRead == steps && calls == owner?.Calls && ReferenceEquals(session.Frame, scene),
                    stage + " read changed state");
            rows.Add(new { phase, frame = session.CurrentFrame, actor.LocalFrame, steps, afterRead, calls,
                           bodyY = body.HasValue ? Bits(body.Value.M42) : null, point });
            previous = scene;
            if (frame is 2 or WarmFrames) held.Add((frame, scene, bones));
        }

        void Revisit(string stage)
        {
            foreach (var old in held)
                ReadBall($"{stage} {old.frame}", old.scene, old.bones.Single(), Warm + 4 * old.frame, retained: true);
        }

        using (session)
        {
            Observe("initial", 0, session.Frame);
            Observe("settled", 0, session.StabilizePhysicsAtCurrentFrame(Warm));
            for (int f = 1; f <= PlaybackFrames; f++)
                Observe(f <= WarmFrames ? "warm" : "play", f, session.Advance(1d / 30));
            Revisit("retained");
            Require(session.SharedPhysicsStepCount == Warm + 4 * PlaybackFrames, "Retained read advanced world");
        }
        Revisit("retired");
        RequireDisposed(() => _ = session.Frame, "Frame");
        RequireDisposed(() => session.Advance(1d / 30), "Advance");
        if (backend is not ICharacterPhysicsJointPullBackend rigid) throw new InvalidOperationException("Backend");
        RequireDisposed(rigid.ValidateJointPullSupport, "Backend");
        Require(session.CleanupDiagnostics.Count == 0, "Playback cleanup");
        if (owners != null)
            Require(owners.Single().Calls == new Observed.Counts(1, 1, 0, Warm + 4 * PlaybackFrames, 1), "Retired world");
    }
}
