// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed partial class CoupledSoftBoundary
    {
        private readonly record struct Patch(Vector3 Normal, Vector3 RigidOffset, Vector3 Weights, float Depth);

        internal void BeginSubstep() => Array.Clear(driftVelocity);

        private (float Hardness, float Split) Coefficients(bool immovable)
        {
            var settings = mesh.Settings;
            if ((settings.Flags & 2) == 0) return (Math.Clamp(settings.Config[immovable ? 9 : 8], 0, 1), 0);
            var cluster = SoftBodyClusterContact.ForRigid(settings, immovable);
            return (cluster.Hardness, cluster.ImpulseSplit);
        }

        private static Vector3 ToLocal(RigidPose pose, Vector3 point)
            => Vector3.Transform(point - pose.Position, Quaternion.Conjugate(pose.Orientation));

        private static float BoundRadius(PhysicsBodyDefinition body) => body.Shape switch
        {
            PhysicsShapeKind.Sphere => body.Size.X,
            PhysicsShapeKind.Capsule => body.Size.X + body.Size.Y * .5f,
            _ => body.Size.Length()
        };

        private void NodeContacts(SoftBodyMesh m, float dt, bool frozen, bool afterStep, bool velocity,
            float velocityFactor = 0, float rigidVelocityFactor = 0, bool driftPass = false)
        {
            const float tolerance = 1e-5f;
            float margin = m.Settings.Margin;
            bool allowEmbedded = !velocity && !frozen && (m.Settings.Flags & 2) == 0 && (!afterStep || m.Settings.Iterations[1] == 0)
                && (!driftPass || m.Settings.Iterations[1] == 0);
            if (!frozen && groundY is float floor)
            {
                var coefficients = Coefficients(true);
                for (int i = 0; i < m.Positions.Length; ++i)
                {
                    float distance = SoftBodyBoundaryGeometry.StageDistance(m.Positions[i], floor, out var normal);
                    float depth = margin - distance;
                    if (depth < (velocity ? -tolerance : 0)) continue;
                    bool embedded = allowEmbedded && SoftBodyBoundaryGeometry.StageDistance(m.Previous[i], floor, out _) < margin;
                    Resolve(m, Particle.Node(i), default, normal, depth, material.Friction * ContactMaterial.Ground.Friction,
                        coefficients.Hardness, coefficients.Split, dt, velocityFactor, rigidVelocityFactor, false, afterStep, driftPass, velocity, embedded);
                }
            }
            foreach (var entry in world.BodyHandles)
            {
                if (entry.Body is not { } slot || !material.CollidesWith(entry.Material) || (frozen && slot.Immovable)) continue;
                var body = world.Reference(slot);
                float bound = BoundRadius(slot.Definition) + margin + tolerance;
                var coefficients = Coefficients(slot.Immovable);
                float friction = material.Friction * entry.Material.Friction;
                for (int i = 0; i < m.Positions.Length; ++i)
                {
                    if (anchored.Contains((i, slot))) continue;
                    var pose = body.Pose;
                    var p = m.Positions[i];
                    var separation = Vector3.Abs(p - pose.Position);
                    if (separation.X > bound || separation.Y > bound || separation.Z > bound) continue;
                    var d = slot.Definition;
                    var local = ToLocal(pose, p);
                    float distance = SoftBodyBoundaryGeometry.SignedDistance(d.Shape, d.Size, local, out var localNormal);
                    float depth = margin - distance;
                    if (depth < (velocity ? -tolerance : 0)) continue;
                    var normal = Vector3.Transform(localNormal, pose.Orientation);
                    var rigid = new PointMass(body, slot, p - normal * distance - pose.Position, dt);
                    bool embedded = allowEmbedded && SoftBodyBoundaryGeometry.SignedDistance(d.Shape, d.Size,
                        ToLocal(slot.PreviousSoftPose, m.Previous[i]), out _) < margin;
                    Resolve(m, Particle.Node(i), rigid, normal, depth, friction, coefficients.Hardness, coefficients.Split,
                        dt, velocityFactor, rigidVelocityFactor, frozen, afterStep, driftPass, velocity, embedded);
                }
            }
        }

        public void ProjectRigidFaces(SoftBodyMesh m, bool frozen, float dt)
        {
            if (m.Settings.Iterations[1] == 0 && m.Settings.Iterations[2] == 0 && !frozen) return;
            if (frozen)
            {
                NodeContacts(m, dt, true, true, true);
                NodeContacts(m, dt, true, true, false);
            }
            foreach (var entry in world.BodyHandles)
            {
                if (entry.Body is not { } slot || !material.CollidesWith(entry.Material) || (frozen && slot.Immovable)) continue;
                var body = world.Reference(slot);
                var coefficients = Coefficients(slot.Immovable);
                float margin = m.Settings.Margin, friction = material.Friction * entry.Material.Friction;
                float bound = BoundRadius(slot.Definition) + margin;
                foreach (var edge in ropeEdges)
                {
                    if (anchored.Contains((edge.A, slot)) && anchored.Contains((edge.B, slot))) continue;
                    var a = m.Positions[edge.A]; var b = m.Positions[edge.B];
                    var pose = body.Pose;
                    if (!BoundsMeet(a, b, a, pose.Position, pose.Position, bound)) continue;
                    if (!SegmentContact(slot.Definition, pose, a, b, margin, out var p)) continue;
                    var particle = new Particle(edge.A, edge.B, edge.B, p.Weights);
                    ApplyPatch(m, frozen, dt, slot, body, particle, p, friction, coefficients);
                }
                for (int j = 0; j < m.Triangles.Length; j += 3)
                {
                    int ia = m.Triangles[j], ib = m.Triangles[j + 1], ic = m.Triangles[j + 2];
                    var a = m.Positions[ia]; var b = m.Positions[ib]; var c = m.Positions[ic];
                    var pose = body.Pose;
                    if (!BoundsMeet(Vector3.Min(a, m.Previous[ia]), Vector3.Min(b, m.Previous[ib]), Vector3.Min(c, m.Previous[ic]),
                            Vector3.Max(a, m.Previous[ia]), Vector3.Max(b, m.Previous[ib]), Vector3.Max(c, m.Previous[ic]),
                            slot.PreviousSoftPose.Position, pose.Position, bound)) continue;
                    if (anchored.Contains((ia, slot)) && anchored.Contains((ib, slot)) && anchored.Contains((ic, slot))) continue;
                    bool swept = SweptFace(m, frozen, dt, slot, body, pose, ia, ib, ic, a, b, c,
                        m.Previous[ia], m.Previous[ib], m.Previous[ic], margin, out var patch);
                    if (!swept && !TriangleContact(slot.Definition, pose, slot.PreviousSoftPose.Position, a, b, c, margin, out patch)) continue;
                    // Endpoints are already covered by the node pass for discrete contacts.
                    // Keep swept vertex hits because end-of-step node checks miss pass-throughs.
                    if (!swept && (patch.Weights.X >= 1 || patch.Weights.Y >= 1 || patch.Weights.Z >= 1)) continue;
                    ApplyPatch(m, frozen, dt, slot, body, new(ia, ib, ic, patch.Weights), patch, friction, coefficients);
                }
            }
        }

        private static Vector3 SnapWeights(Vector3 weights)
        {
            if (weights.X < 1e-5f) weights.X = 0;
            if (weights.Y < 1e-5f) weights.Y = 0;
            if (weights.Z < 1e-5f) weights.Z = 0;
            float sum = weights.X + weights.Y + weights.Z;
            return sum > 0 ? weights / sum : Vector3.UnitX;
        }

        private static bool HasEffectiveInverseMass(SoftBodyMesh m, bool frozen, float dt, BodySlot slot,
            BodyReference body, Particle soft, Patch patch)
        {
            var rigid = new PointMass(body, slot, patch.RigidOffset, dt);
            return (frozen ? 0 : soft.Inverse(m)) + rigid.Along(patch.Normal) > 0;
        }

        private static void ApplyPatch(SoftBodyMesh m, bool frozen, float dt, BodySlot slot, BodyReference body,
            Particle soft, Patch patch, float friction, (float Hardness, float Split) coefficients)
        {
            var rigid = new PointMass(body, slot, patch.RigidOffset, dt);
            // Separate velocity impulses from post-step geometric depenetration.
            float ws = frozen ? 0 : soft.Inverse(m);
            double w = ws + rigid.Along(patch.Normal);
            if (!(w > 0) || coefficients.Hardness <= 0) return;
            var relative = (frozen ? Vector3.Zero : soft.Get(m.Velocities)) - rigid.Velocity;
            float closing = Vector3.Dot(relative, patch.Normal);
            double positional = Math.Max(patch.Depth, 0) * coefficients.Hardness / w;
            double normalImpulse = Math.Max(0, -closing) * coefficients.Hardness / w;
            if ((m.Settings.Flags & 2) != 0) normalImpulse += (1 - coefficients.Split) * positional / dt;
            var impulse = patch.Normal * (float)normalImpulse;
            var tangent = relative - closing * patch.Normal;
            float slip = tangent.Length();
            if (slip > 0 && friction > 0)
            {
                var axis = tangent / slip;
                double wt = ws + rigid.Along(axis);
                if (wt > 0) impulse -= axis * (float)Math.Min(slip / wt, friction * normalImpulse);
            }
            if (!frozen)
            {
                soft.Add(m.Velocities, m, impulse);
                soft.Add(m.Positions, m, patch.Normal * (float)positional);
            }
            rigid.Kick(-impulse);
            rigid.Move(-patch.Normal * (float)positional, 0);
        }

        private static bool BoundsMeet(Vector3 a, Vector3 b, Vector3 c, Vector3 oldCenter, Vector3 center, float radius)
            => BoundsMeet(a, b, c, a, b, c, oldCenter, center, radius);

        private static bool BoundsMeet(Vector3 aMin, Vector3 bMin, Vector3 cMin, Vector3 aMax, Vector3 bMax, Vector3 cMax,
            Vector3 oldCenter, Vector3 center, float radius)
        {
            var min = Vector3.Min(aMin, Vector3.Min(bMin, cMin));
            var max = Vector3.Max(aMax, Vector3.Max(bMax, cMax));
            return Vector3.LessThanOrEqualAll(min - new Vector3(radius), Vector3.Max(oldCenter, center))
                && Vector3.LessThanOrEqualAll(Vector3.Min(oldCenter, center), max + new Vector3(radius));
        }

        private static bool SegmentContact(PhysicsBodyDefinition d, RigidPose pose, Vector3 a, Vector3 b, float margin, out Patch result)
        {
            result = default;
            var start = ToLocal(pose, a); var delta = ToLocal(pose, b) - start;
            if (delta == Vector3.Zero) return false;
            // The signed distance to a convex rigid is convex along the rope; its directional
            // derivative brackets the closest interior point, also on oriented boxes and capsules.
            float low = 0, high = 1;
            for (int pass = 0; pass < 24; ++pass)
            {
                float t = (low + high) * .5f;
                SoftBodyBoundaryGeometry.SignedDistance(d.Shape, d.Size, start + delta * t, out var normal);
                if (Vector3.Dot(normal, delta) > 0) high = t; else low = t;
            }
            float weight = (low + high) * .5f;
            if (weight <= 1e-6f || weight >= 1 - 1e-6f) return false;
            float distance = SoftBodyBoundaryGeometry.SignedDistance(d.Shape, d.Size, start + delta * weight, out var n);
            if (distance >= margin) return false;
            var direction = Vector3.Transform(n, pose.Orientation);
            result = new(direction, Vector3.Lerp(a, b, weight) - direction * distance - pose.Position,
                new(1 - weight, weight, 0), margin - distance);
            return true;
        }
    }
}
