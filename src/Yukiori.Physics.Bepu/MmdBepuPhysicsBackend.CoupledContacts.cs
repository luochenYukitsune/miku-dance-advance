// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;
using BepuUtilities;

namespace Yukiori.Physics.Bepu;

internal interface ISoftBodyAnchorSolver
{
    void SolveBeforeInternalConstraints(float dt);
}

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed partial class CoupledSoftBoundary : ISoftBodyBoundary, ISoftBodyAnchorSolver
    {
        private readonly World world;
        private readonly BodySlot[] slots;
        private readonly SoftBodyMesh mesh;
        private readonly ContactMaterial material;
        private readonly float? groundY;
        private readonly Anchor[] anchors;
        private readonly (int A, int B)[] ropeEdges;
        private readonly HashSet<(int Node, BodySlot Body)> anchored = [];
        private readonly Vector3[] driftVelocity;
        private readonly record struct Anchor(int Node, BodySlot Body, Vector3 Local);

        internal CoupledSoftBoundary(World world, int[] slots, SoftBodyComponent component, SoftBodyMesh mesh, float? groundY)
        {
            this.world = world; this.mesh = mesh;
            this.slots = slots.Select(world.BodyAt).ToArray();
            var settings = mesh.Settings;
            material = new((ushort)(1 << settings.Group), settings.CollisionMask, Math.Max(0, settings.Config[6]), 0);
            this.groundY = material.CollidesWith(ContactMaterial.Ground) ? groundY : null;
            driftVelocity = new Vector3[mesh.Ids.Length];
            var result = new List<Anchor>();
            foreach (var part in component.Parts)
                foreach (var anchor in part.Anchors)
                {
                    int node = component.Map[anchor.VertexIndex];
                    var slot = this.slots[anchor.BodyIndex];
                    if (!anchored.Add((node, slot))) continue;
                    var pose = world.Reference(slot).Pose;
                    var local = Vector3.Transform(mesh.Positions[node] - pose.Position, Quaternion.Conjugate(pose.Orientation));
                    if (!PhysicsMath.Finite(local)) throw new ArgumentException("Soft anchor offset exceeds rigid-local storage.");
                    result.Add(new(node, slot, local));
                }
            anchors = result.ToArray();
            var edges = new HashSet<(int A, int B)>();
            foreach (var part in component.Parts)
                if (part.Shape == SoftBodyShape.Rope)
                    for (int i = 1; i < part.VertexIndices.Count; ++i)
                    {
                        int a = component.Map[part.VertexIndices[i - 1]], b = component.Map[part.VertexIndices[i]];
                        edges.Add((Math.Min(a, b), Math.Max(a, b)));
                    }
            ropeEdges = edges.Order().ToArray();
        }

        // The rigid owner executes these post-step commands in original PMX source/anchor order.
        public void Near(int node, int actorLocalBody)
        {
            var slot = slots[actorLocalBody];
            var body = world.Reference(slot);
            if (slot.Definition.Mode == PhysicsBodyMode.Kinematic)
            {
                if (!mesh.Pinned[node]) mesh.Velocities[node] += body.Pose.Position - mesh.Positions[node];
            }
            else if (!slot.Immovable)
            {
                body.Awake = true;
                body.Pose.Position = mesh.Positions[node];
                body.UpdateBounds();
            }
        }

        public void SolveBeforeInternalConstraints(float dt)
        {
            float hardness = Math.Clamp(mesh.Settings.Config[11], 0, 1);
            if (hardness == 0) return;
            foreach (var anchor in anchors)
            {
                if (!anchor.Body.HasSoftNearThisStep) continue;
                // PMX dynamic Near will replace this rigid's origin after the solve. Exchange a
                // point impulse before the material links, without integrating another rigid pose.
                // The Node displacement includes prediction and all earlier projections this step.
                var body = world.Reference(anchor.Body);
                var offset = Vector3.Transform(anchor.Local, body.Pose.Orientation);
                var point = new PointMass(body, anchor.Body, offset, dt);
                var x = mesh.Positions[anchor.Node];
                var relativeMotion = point.Velocity * dt - (x - mesh.Previous[anchor.Node]);
                var error = body.Pose.Position + offset - x;
                var displacementImpulse = point.SolvePoint(relativeMotion + error * hardness, mesh.InverseMass[anchor.Node]);
                mesh.Positions[anchor.Node] += displacementImpulse * mesh.InverseMass[anchor.Node];
                point.Kick(-displacementImpulse / dt);
            }
        }

        public void Project(SoftBodyMesh mesh, float dt)
        {
            foreach (var anchor in anchors)
                if (!anchor.Body.HasSoftNearThisStep) SolveAnchor(anchor, dt, velocity: false, rigidVelocityScale: 1f / dt);
            float velocityFactor = 1f - Math.Clamp(mesh.Settings.Config[1], 0, 1);
            NodeContacts(mesh, dt, frozen: false, afterStep: false, velocity: false, velocityFactor, rigidVelocityFactor: 1f);
        }

        public void ProjectDrift(SoftBodyMesh mesh, float dt)
        {
            float driftScale = mesh.Settings.Config[0];
            foreach (var anchor in anchors)
                if (!anchor.Body.HasSoftNearThisStep) SolveAnchor(anchor, dt, velocity: false, rigidVelocityScale: driftScale / dt);
            NodeContacts(mesh, dt, frozen: false, afterStep: false, velocity: false, velocityFactor: driftScale, rigidVelocityFactor: driftScale, driftPass: true);
        }

        public void Finish(SoftBodyMesh mesh, float dt)
        {
            for (int i = 0; i < driftVelocity.Length; ++i)
            {
                mesh.Velocities[i] -= driftVelocity[i];
                driftVelocity[i] = default;
            }
            if (mesh.Settings.Iterations[1] == 0 && mesh.Settings.Iterations[2] == 0) return;
            foreach (var anchor in anchors)
                if (!anchor.Body.HasSoftNearThisStep) SolveAnchor(anchor, dt, velocity: true);
            NodeContacts(mesh, dt, frozen: false, afterStep: false, velocity: true);
        }

        private void SolveAnchor(Anchor anchor, float dt, bool velocity, float rigidVelocityScale = 0)
        {
            float hardness = Math.Clamp(mesh.Settings.Config[11], 0, 1);
            if (hardness == 0) return;
            var body = world.Reference(anchor.Body);
            var offset = Vector3.Transform(anchor.Local, body.Pose.Orientation);
            var rigid = new PointMass(body, anchor.Body, offset, dt);
            var particle = Particle.Node(anchor.Node);
            var delta = velocity ? rigid.Velocity - mesh.Velocities[anchor.Node]
                : body.Pose.Position + offset - mesh.Positions[anchor.Node];
            if (delta == Vector3.Zero) return;
            var impulse = rigid.SolvePoint(delta, mesh.InverseMass[anchor.Node]) * hardness;
            if (velocity)
            {
                particle.Add(mesh.Velocities, mesh, impulse);
                rigid.Kick(-impulse);
            }
            else
            {
                particle.Add(mesh.Positions, mesh, impulse);
                rigid.Move(-impulse, rigidVelocityScale);
            }
        }

        private readonly record struct Particle(int A, int B, int C, Vector3 Weight)
        {
            public static Particle Node(int node) => new(node, node, node, Vector3.UnitX);

            public float Inverse(SoftBodyMesh m) => m.InverseMass[A] * Weight.X * Weight.X
                + m.InverseMass[B] * Weight.Y * Weight.Y + m.InverseMass[C] * Weight.Z * Weight.Z;

            public Vector3 Get(Vector3[] values) => values[A] * Weight.X + values[B] * Weight.Y + values[C] * Weight.Z;

            public void Add(Vector3[] target, SoftBodyMesh m, Vector3 impulse)
            {
                target[A] += impulse * (Weight.X * m.InverseMass[A]);
                if (Weight.Y != 0) target[B] += impulse * (Weight.Y * m.InverseMass[B]);
                if (Weight.Z != 0) target[C] += impulse * (Weight.Z * m.InverseMass[C]);
            }
        }

        // The BEPU world-space inertia cache is valid only during its velocity solve.
        // Outside that interval recompute it from the current orientation and local inertia.
        private readonly struct PointMass
        {
            private readonly BodyReference body;
            private readonly Symmetric3x3 inertia;
            private readonly Vector3 offset;
            private readonly float inverseMass;
            public readonly Vector3 Velocity, Motion;

            public PointMass(BodyReference body, BodySlot slot, Vector3 offset, float dt)
            {
                this.body = body; this.offset = offset;
                inverseMass = slot.Immovable ? 0 : body.LocalInertia.InverseMass;
                inertia = default;
                if (inverseMass != 0) body.ComputeInverseInertia(out inertia);
                var pose = body.Pose;
                Vector3 local = Vector3.Transform(offset, Quaternion.Conjugate(pose.Orientation));
                var old = slot.PreviousSoftPose;
                Motion = (pose.Position - old.Position) + (offset - Vector3.Transform(local, old.Orientation));
                Velocity = slot.FollowsAnimation ? Motion / dt : body.Velocity.Linear + Vector3.Cross(body.Velocity.Angular, offset);
            }

            private Vector3 Angular(Vector3 impulse)
            {
                Symmetric3x3.TransformWithoutOverlap(Vector3.Cross(offset, impulse), inertia, out var change);
                return change;
            }

            private Vector3 Response(Vector3 impulse) => inverseMass == 0 ? Vector3.Zero
                : impulse * inverseMass + Vector3.Cross(Angular(impulse), offset);

            public double Along(Vector3 axis) => Vector3.Dot(axis, Response(axis));

            public Vector3 SolvePoint(Vector3 error, double soft)
            {
                var x = Response(Vector3.UnitX); var y = Response(Vector3.UnitY); var z = Response(Vector3.UnitZ);
                double xx = x.X + soft, xy = x.Y, xz = x.Z, yy = y.Y + soft, yz = y.Z, zz = z.Z + soft;
                double a = yy * zz - yz * yz, b = xz * yz - xy * zz, c = xy * yz - xz * yy;
                double d = xx * zz - xz * xz, e = xy * xz - xx * yz, f = xx * yy - xy * xy;
                double det = xx * a + xy * b + xz * c;
                if (!(det > 0)) return default;
                return new((float)((a * error.X + b * error.Y + c * error.Z) / det),
                    (float)((b * error.X + d * error.Y + e * error.Z) / det),
                    (float)((c * error.X + e * error.Y + f * error.Z) / det));
            }

            public void Kick(Vector3 impulse)
            {
                if (inverseMass == 0 || impulse == Vector3.Zero) return;
                var live = body;
                var linear = live.Velocity.Linear + impulse * inverseMass;
                var angular = live.Velocity.Angular + Angular(impulse);
                if (!PhysicsMath.Finite(linear) || !PhysicsMath.Finite(angular))
                    throw new ArgumentException("Rigid-soft contact momentum exceeds float storage.");
                live.Awake = true;
                live.Velocity.Linear = linear; live.Velocity.Angular = angular;
            }

            public void Move(Vector3 impulse, float velocityScale)
            {
                if (inverseMass == 0 || impulse == Vector3.Zero) return;
                var live = body;
                var angular = Angular(impulse);
                var translation = impulse * inverseMass;
                var position = live.Pose.Position + translation;
                var linearSpeed = live.Velocity.Linear + translation * velocityScale;
                var angularSpeed = live.Velocity.Angular + angular * velocityScale;
                float angle = angular.Length();
                if (!float.IsFinite(angle) || !PhysicsMath.Finite(position) || !PhysicsMath.Finite(linearSpeed) || !PhysicsMath.Finite(angularSpeed))
                    throw new ArgumentException("Rigid-soft pose or velocity correction exceeds float storage.");
                var orientation = live.Pose.Orientation;
                if (angle > 0)
                    orientation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(angular / angle, angle) * orientation);
                live.Awake = true;
                live.Pose.Position = position; live.Pose.Orientation = orientation;
                live.Velocity.Linear = linearSpeed; live.Velocity.Angular = angularSpeed;
                live.UpdateBounds();
            }
        }

        private void Resolve(SoftBodyMesh m, Particle soft, PointMass rigid, Vector3 normal, float depth,
            float friction, float hardness, float split, float dt, float velocityFactor, float rigidVelocityFactor,
            bool frozen, bool afterStep, bool driftPass, bool velocity, bool embedded)
        {
            double w = (frozen ? 0 : soft.Inverse(m)) + rigid.Along(normal);
            if (!(w > 0) || hardness <= 0) return;
            if (velocity)
            {
                var relative = (frozen ? Vector3.Zero : soft.Get(m.Velocities)) - rigid.Velocity;
                float speed = Vector3.Dot(relative, normal);
                if (speed >= 0) return;
                float lambda = (float)(-speed / w) * hardness;
                var impulse = normal * lambda;
                var tangent = relative - normal * speed;
                float slip = tangent.Length();
                if (slip > 0 && friction > 0)
                {
                    var axis = tangent / slip;
                    double wt = (frozen ? 0 : soft.Inverse(m)) + rigid.Along(axis);
                    if (wt > 0) impulse -= axis * (float)Math.Min(slip / wt, friction * Math.Abs(lambda));
                }
                if (!frozen) soft.Add(m.Velocities, m, impulse);
                rigid.Kick(-impulse);
            }
            else if (depth > 0)
            {
                float lambda = (float)(depth / w) * hardness;
                var impulse = normal * lambda;
                if (!afterStep && !driftPass && friction > 0)
                {
                    var displacement = soft.Get(m.Positions) - soft.Get(m.Previous) - rigid.Motion;
                    var tangent = displacement - normal * Vector3.Dot(displacement, normal);
                    float slip = tangent.Length();
                    if (slip > 0)
                    {
                        var axis = tangent / slip;
                        double wt = soft.Inverse(m) + rigid.Along(axis);
                        if (wt > 0) impulse -= axis * (float)Math.Min(slip / wt, friction * lambda);
                    }
                }
                if (!frozen)
                {
                    soft.Add(m.Positions, m, impulse);
                    if (velocityFactor > 0)
                    {
                        if (split > 0) soft.Add(driftVelocity, m, impulse * (split * velocityFactor / dt));
                        else if (embedded) soft.Add(driftVelocity, m, normal * (lambda * velocityFactor / dt));
                    }
                }
                rigid.Move(-impulse, afterStep || (split == 0 && embedded) ? 0 : (1 - split) * rigidVelocityFactor / dt);
            }
        }
    }
}
