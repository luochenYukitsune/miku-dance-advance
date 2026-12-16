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

// Authored in raw PMX units. The head turns about its own pivot while the shoulder stays still.
internal static class BepuHairChainScene
{
    internal const int Links = 4;
    internal const float LinkLength = .9f;
    internal const int RestTick = 24;
    internal const int StopTick = 48;
    internal const int ReturnTick = 108;
    internal const int NeutralTick = 132;
    internal const int EndTick = 360;
    private const int Head = 0;
    private const int Shoulder = 1;
    private const int FirstLink = 2;
    private const float LinkRadius = .13f;
    private const float CylinderLength = LinkLength - 2 * LinkRadius;
    private const float ShoulderRadius = .46f;
    private static readonly Vector3 HeadCenter = new(0, 12, 0);
    private static readonly Vector3 Root = new(.9f, 11.5f, 0);
    private static readonly Vector3 ShoulderCenter = new(.60f, 9.87f, .69f);

    internal sealed record Sample(Matrix4x4[] Bodies, Matrix4x4[] Bones, Vector3 Tip, float[] Penetration)
    {
        public float MaxPenetration => Penetration.Max();
    }

    private static CharacterPhysicsDefinition Model(bool shoulderContact)
    {
        var bones = new List<PhysicsBoneDefinition>
        {
            new(-1, Matrix4x4.CreateTranslation(HeadCenter)),
            new(-1, Matrix4x4.CreateTranslation(ShoulderCenter))
        };
        var bodies = new List<PhysicsBodyDefinition>
        {
            new("head", Head, PhysicsShapeKind.Sphere, new(.2f), HeadCenter, Vector3.Zero,
                0, 0, 0, 0, .4f, 0, 0, PhysicsBodyMode.Kinematic),
            new("shoulder", Shoulder, PhysicsShapeKind.Sphere, new(ShoulderRadius), ShoulderCenter, Vector3.Zero,
                0, 0, 0, 0, .4f, 1, shoulderContact ? (ushort)(1 << 2) : (ushort)0, PhysicsBodyMode.Kinematic)
        };
        var joints = new List<PhysicsJointDefinition>();
        for (int link = 0; link < Links; link++)
        {
            int index = FirstLink + link;
            int parent = link == 0 ? Head : index - 1;
            var anchor = Root - Vector3.UnitY * (link * LinkLength);
            bones.Add(new(parent, Matrix4x4.CreateTranslation(anchor)));
            bodies.Add(new($"hair-{link}", index, PhysicsShapeKind.Capsule, new(LinkRadius, CylinderLength, 0),
                anchor - Vector3.UnitY * (LinkLength / 2), Vector3.Zero, .5f - .07f * link,
                .18f, .32f, 0, .4f, 2, 1 << 1, PhysicsBodyMode.Dynamic));
            joints.Add(new($"joint-{link}", parent, index, 0, anchor, new(.12f, -.22f, .17f),
                Vector3.Zero, Vector3.Zero, new(-.29f, -.46f, -.18f), new(.59f, .17f, .42f),
                Vector3.Zero, new(2.5f, .7f, 1.3f)));
        }

        // The last bone has no body. Its reflected position verifies hierarchical motion at the visible tip.
        bones.Add(new(FirstLink + Links - 1, Matrix4x4.CreateTranslation(Root - Vector3.UnitY * (Links * LinkLength))));
        return new(bones, bodies, joints);
    }

    private static Matrix4x4[] AnimatedPose(CharacterPhysicsDefinition model, int tick)
    {
        float turn = tick <= StopTick ? Math.Clamp((float)(tick - RestTick) / (StopTick - RestTick), 0, 1)
            : Math.Clamp((float)(NeutralTick - tick) / (NeutralTick - ReturnTick), 0, 1);
        var aboutHead = Matrix4x4.CreateTranslation(-HeadCenter)
            * Matrix4x4.CreateFromYawPitchRoll(-1.05f * turn, .10f * turn, .08f * turn)
            * Matrix4x4.CreateTranslation(HeadCenter);
        var pose = new Matrix4x4[model.Bones.Count];
        for (int bone = 0; bone < pose.Length; bone++)
            pose[bone] = bone == Shoulder ? model.Bones[bone].RestWorld : model.Bones[bone].RestWorld * aboutHead;
        return pose;
    }

    internal static (Sample[] First, Sample[]? Replay) Run(ProjectPhysicsBackend backend, bool shoulderContact, bool replay = false)
    {
        var model = Model(shoulderContact);
        using var session = new CharacterPhysicsSession(model,
            ProjectPhysicsRuntime.CreateRigid(backend, new(0, -98, 0), groundY: null));
        var first = Play();
        if (!replay) return (first, null);
        session.Reset(AnimatedPose(model, 0));
        return (first, Play());

        Sample[] Play()
        {
            var samples = new Sample[EndTick + 1];
            for (int tick = 0; tick <= EndTick; tick++)
            {
                var reflected = session.Advance(tick == 0 ? 0 : CharacterPhysicsSession.FixedStepSeconds, AnimatedPose(model, tick));
                Assert.Equal(tick == 0 ? 0 : 1, session.LastStepCount);
                var bodies = new Matrix4x4[Links];
                var bones = new Matrix4x4[Links];
                var penetration = new float[Links];
                for (int link = 0; link < Links; link++)
                {
                    bodies[link] = session.GetBodyWorldTransform(FirstLink + link);
                    bones[link] = reflected[FirstLink + link];
                    penetration[link] = ShoulderPenetration(bodies[link]);
                }
                samples[tick] = new(bodies, bones, reflected[^1].Translation, penetration);
            }
            return samples;
        }
    }

    private static float ShoulderPenetration(Matrix4x4 capsule)
    {
        var halfAxis = Vector3.TransformNormal(Vector3.UnitY, capsule) * (CylinderLength / 2);
        var start = capsule.Translation - halfAxis;
        var segment = 2 * halfAxis;
        float t = Math.Clamp(Vector3.Dot(ShoulderCenter - start, segment) / segment.LengthSquared(), 0, 1);
        return Math.Max(0, ShoulderRadius + LinkRadius - Vector3.Distance(start + t * segment, ShoulderCenter));
    }
}
