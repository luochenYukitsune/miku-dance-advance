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

// Two independently driven supports carry flat, light boxes. Only the travelling sphere can collide.
internal static class BepuCrossChainScene
{
    internal const int Links = 4;
    internal const float Pitch = .55f;
    internal const int Rest = 24, Period = 72, Cycles = 5, Stop = Rest + Period * Cycles, End = Stop + 120;
    private const int Probe = 2, FirstBox = 3;
    private const float Radius = .29f;
    private static readonly Vector3 HalfSize = new(.12f, .245f, .07f);
    private static readonly Vector3 LateralPlay = new(.06f, .035f, .09f);
    private static readonly Vector3 Tilt = Vector3.UnitZ * (MathF.PI / 8);

    internal sealed record Sample(Vector3[] Tips, Matrix4x4[] Bodies, Vector3 ProbeCenter,
        float[] ChainGaps, float[] CrossGaps, float[] Depths, float[] MiddleAngles, float[] CrossExcess);

    private static int Box(int side, int link) => FirstBox + side * Links + link;
    private static Vector3 Root(int side) => new(side == 0 ? -.38f : .38f, 4.8f, 0);
    private static Vector3 Center(int side, int link) => Root(side) - Vector3.UnitY * ((link + .5f) * Pitch);
    private static readonly Vector3 ProbeRest = Center(0, Links - 2) + Vector3.UnitZ * 1.2f;

    private static CharacterPhysicsDefinition Build(bool contact, bool cross, bool lockedMiddle)
    {
        var bones = new List<PhysicsBoneDefinition>();
        var bodies = new List<PhysicsBodyDefinition>();
        var joints = new List<PhysicsJointDefinition>();
        for (int side = 0; side < 2; side++) AddKinematic($"support-{side}", Root(side), .1f, 0, 0);
        AddKinematic("probe", ProbeRest, Radius, 1, contact ? (ushort)(1 << 2) : (ushort)0);
        var angleRange = new Vector3(.65f, lockedMiddle ? 0 : .65f, .65f);
        var travel = lockedMiddle ? LateralPlay : Vector3.Zero;
        for (int side = 0; side < 2; side++)
        for (int link = 0; link < Links; link++)
        {
            int index = Box(side, link);
            int parent = link == 0 ? side : index - 1;
            Vector3 center = Center(side, link);
            Vector3 anchor = center + Vector3.UnitY * (Pitch / 2);
            bones.Add(new(parent, Matrix4x4.CreateTranslation(anchor)));
            bodies.Add(new($"box-{side}-{link}", index, PhysicsShapeKind.Box, HalfSize, center, Vector3.Zero,
                .075f - link * .012f, .16f, .24f, 0, .32f, lockedMiddle ? 2 + side : 2, 1 << 1, PhysicsBodyMode.Dynamic));
            joints.Add(new($"pin-{side}-{link}", parent, index, 1, anchor, lockedMiddle ? Tilt : Vector3.Zero,
                Vector3.Zero, Vector3.Zero, -angleRange, angleRange, Vector3.Zero, Vector3.Zero));
        }
        if (cross)
        {
            // Off-centre anchors on two pairs close loops. The lateral pins permit free rotation.
            foreach (int link in new[] { 1, 3 })
            {
                var anchor = (Center(0, link) + Center(1, link)) / 2;
                joints.Add(new($"cross-{link}", Box(0, link), Box(1, link), 1, anchor, Vector3.Zero,
                    -travel, travel, Vector3.One, -Vector3.One, Vector3.Zero, Vector3.Zero));
            }
        }
        for (int side = 0; side < 2; side++)
            bones.Add(new(Box(side, Links - 1), Matrix4x4.CreateTranslation(Root(side) - Vector3.UnitY * (Pitch * Links))));
        return new(bones, bodies, joints);

        void AddKinematic(string name, Vector3 center, float radius, int group, ushort mask)
        {
            bones.Add(new(-1, Matrix4x4.CreateTranslation(center)));
            bodies.Add(new(name, bodies.Count, PhysicsShapeKind.Sphere, new(radius), center, Vector3.Zero,
                0, 0, 0, 0, .32f, group, mask, PhysicsBodyMode.Kinematic));
        }
    }

    internal static Sample[] Run(ProjectPhysicsBackend backend, bool contact, bool cross, bool lockedMiddle)
    {
        var model = Build(contact, cross, lockedMiddle);
        var localFrame = Matrix4x4.CreateRotationZ(lockedMiddle ? Tilt.Z : 0);
        using var session = new CharacterPhysicsSession(model, ProjectPhysicsRuntime.CreateRigid(backend, new(0, -48, 0), null));
        var pose = model.Bones.Select(bone => bone.RestWorld).ToArray();
        var samples = new Sample[End + 1];
        for (int tick = 0; tick <= End; tick++)
        {
            // The phase closes on the rest pose. The sphere crosses the undisturbed left column.
            int cycleTick = Math.Clamp(tick - Rest, 0, Cycles * Period) % Period;
            float phase = MathF.Tau * cycleTick / Period;
            float left = .30f * MathF.Sin(phase), right = .15f * (MathF.Cos(phase) - 1);
            for (int side = 0; side < 2; side++)
            {
                var offset = Vector3.UnitZ * (side == 0 ? left : right);
                SetPosition(side, offset);
                for (int link = 0; link < Links; link++) SetPosition(Box(side, link), offset);
                SetPosition(pose.Length - 2 + side, offset);
            }
            SetPosition(Probe, Vector3.UnitZ * (.81f * (MathF.Cos(phase) - 1)));
            var reflected = session.Advance(tick == 0 ? 0 : CharacterPhysicsSession.FixedStepSeconds, pose);
            Assert.Equal(tick == 0 ? 0 : 1, session.LastStepCount);
            var bodies = new Matrix4x4[2 * Links];
            var chainGaps = new float[bodies.Length];
            var depths = new float[bodies.Length];
            var crossGaps = new float[2];
            var middleAngles = new float[bodies.Length];
            var crossExcess = new float[2];
            Vector3 probe = session.GetBodyWorldTransform(Probe).Translation;
            for (int side = 0; side < 2; side++)
            for (int link = 0; link < Links; link++)
            {
                int ordinal = side * Links + link;
                var body = session.GetBodyWorldTransform(Box(side, link));
                bodies[ordinal] = body;
                var parent = link == 0 ? session.GetBodyWorldTransform(side) : bodies[ordinal - 1];
                var upper = link == 0 ? parent.Translation
                    : Vector3.Transform(-Vector3.UnitY * (Pitch / 2), bodies[ordinal - 1]);
                chainGaps[ordinal] = Vector3.Distance(upper, Vector3.Transform(Vector3.UnitY * (Pitch / 2), body));
                depths[ordinal] = SphereBoxDepth(probe, body);
                var az = Vector3.TransformNormal(Vector3.UnitZ, localFrame * parent);
                var bx = Vector3.TransformNormal(Vector3.UnitX, localFrame * body);
                middleAngles[ordinal] = MathF.Asin(Math.Clamp(Vector3.Dot(bx, az), -1, 1));
            }
            for (int pair = 0; pair < crossGaps.Length; pair++)
            {
                int link = 2 * pair + 1;
                var halfSpan = (Root(1) - Root(0)) / 2;
                var a = Vector3.Transform(halfSpan, bodies[link]);
                var b = Vector3.Transform(-halfSpan, bodies[Links + link]);
                crossGaps[pair] = Vector3.Distance(a, b);
                var localDelta = Vector3.TransformNormal(b - a, Matrix4x4.Transpose(bodies[link]));
                var travel = lockedMiddle ? LateralPlay : Vector3.Zero;
                crossExcess[pair] = (localDelta - Vector3.Clamp(localDelta, -travel, travel)).Length();
            }
            samples[tick] = new([reflected[^2].Translation, reflected[^1].Translation], bodies, probe, chainGaps, crossGaps, depths,
                middleAngles, crossExcess);
        }
        return samples;

        void SetPosition(int bone, Vector3 offset) => pose[bone].Translation = model.Bones[bone].RestWorld.Translation + offset;
    }

    // Distance to the oriented box surface, including the distance to the nearest face when inside.
    private static float SphereBoxDepth(Vector3 sphere, Matrix4x4 box)
    {
        Matrix4x4.Invert(box, out var inverse);
        Vector3 fromFace = Vector3.Abs(Vector3.Transform(sphere, inverse)) - HalfSize;
        float signedDistance = Vector3.Max(fromFace, Vector3.Zero).Length()
            + Math.Min(0, Math.Max(fromFace.X, Math.Max(fromFace.Y, fromFace.Z)));
        return Math.Max(0, Radius - signedDistance);
    }
}
