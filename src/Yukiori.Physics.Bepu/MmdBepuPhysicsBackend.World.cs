// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuUtilities.Memory;

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    internal const float FloorWidth = 50000;

    internal sealed class BodySlot(PhysicsBodyDefinition definition, BodyHandle handle, TypedIndex shape, BodyInertia inertia)
    {
        public readonly PhysicsBodyDefinition Definition = definition;
        public readonly BodyHandle Handle = handle;
        public readonly TypedIndex Shape = shape;
        public readonly BodyInertia AuthoredInertia = inertia;
        public readonly List<JointSlot> Joints = [];
        // Keep the underside of the finite stage box out of reach of every dynamic collider.
        public readonly float GroundRadius = new ContactMaterial(definition).CollidesWith(ContactMaterial.Ground)
            ? definition.Shape switch
            {
                PhysicsShapeKind.Box => definition.Size.Length(),
                PhysicsShapeKind.Capsule => definition.Size.X + definition.Size.Y * .5f,
                _ => definition.Size.X
            } : -1f;
        public bool Frozen;
        public bool HasSoftNearThisStep;
        public bool FollowsAnimation => Frozen || Definition.Mode == PhysicsBodyMode.Kinematic;
        public bool Immovable => FollowsAnimation || Definition.Mass == 0;
        public RigidPose Target, PreviousSoftPose;
        public float TargetSeconds;
        public float DampingSeconds, LinearDecay, AngularDecay;
    }

    internal sealed class JointSlot(PhysicsJointDefinition definition, BodySlot a, BodySlot b, Matrix4x4 frameA, Matrix4x4 frameB)
    {
        public readonly PhysicsJointDefinition Definition = definition;
        public readonly BodySlot A = a, B = b;
        public readonly Matrix4x4 FrameA = frameA, FrameB = frameB;
        public readonly List<ConstraintHandle> Handles = [];
    }

    // Public IDs stay unique across removals. The usual contiguous actor range has O(1)
    // reads; after membership edits the sorted fallback retains storage only for live IDs.
    private sealed class PublicSlots<T> where T : class
    {
        private readonly SortedList<int, T> live = new();
        private int next;

        public int Add(T value)
        {
            live.Add(next, value);
            return next++;
        }

        public T Get(int index)
        {
            if (live.Count > 0)
            {
                int offset = index - live.GetKeyAtIndex(0);
                if ((uint)offset < (uint)live.Count && live.GetKeyAtIndex(offset) == index)
                    return live.GetValueAtIndex(offset);
                if (live.TryGetValue(index, out var value)) return value;
            }
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        public void Remove(int index)
        {
            live.Remove(index);
            if (live.Count <= live.Capacity / 4) live.TrimExcess();
        }
    }

    // BEPU recycles body handles. Both callbacks and iteration use the same handle table.
    internal readonly record struct HandleSlot(BodySlot? Body, ContactMaterial Material);

    private sealed class World : IDisposable
    {
        private readonly BufferPool pool = new();
        private readonly Simulation simulation;
        private readonly CachedContacts? cachedContacts;
        private readonly CachedBallSocket? cachedBallSocket;
        private readonly StaticHandle floorHandle;
        private readonly TypedIndex floorShape;
        private readonly float floorY;
        private readonly bool hasFloor;
        private float floorMidpoint;
        private readonly RestitutionContacts restitution = new();
        private readonly PublicSlots<BodySlot> bodies = new();
        private readonly PublicSlots<JointSlot> joints = new();
        private readonly List<HandleSlot> handles = [];
        private readonly List<string> messages = ["PMX rigid bodies and joints of types 0 through 5 are supported. Independent and coupled soft bodies use the managed PMX soft solver."];
        public IReadOnlyList<string> Diagnostics { get; }

        public World(float? groundY)
        {
            Diagnostics = messages.AsReadOnly();
            try
            {
                simulation = Simulation.Create(pool, new Contacts(handles, restitution), new PoseIntegration(), new SolveDescription(10, 1));
                cachedContacts = CachedContacts.Install(simulation, restitution);
                cachedBallSocket = CachedBallSocket.Install(simulation);
                PmxBepuJoint.Register(simulation);
                simulation.Solver.Register<PmxBepuExtendedConstraint>();
                if (groundY is float y)
                {
                    // BEPU's convex ground has a finite footprint; its upper face matches the stage height.
                    hasFloor = true;
                    floorY = y;
                    floorMidpoint = y - .5f;
                    floorShape = simulation.Shapes.Add(new Box(FloorWidth, 1, FloorWidth));
                    floorHandle = simulation.Statics.Add(new StaticDescription(new Vector3(0, floorMidpoint, 0), floorShape));
                    messages.Add("The ground spans 50000 × 50000 PMX units about the world origin.");
                }
            }
            catch
            {
                cachedBallSocket?.Dispose();
                cachedContacts?.Dispose();
                simulation?.Dispose();
                pool.Clear();
                throw;
            }
        }

        public ReadOnlySpan<HandleSlot> BodyHandles => CollectionsMarshal.AsSpan(handles);

        public void CaptureSoftPoses()
        {
            foreach (var entry in handles)
                if (entry.Body is { } body)
                {
                    body.PreviousSoftPose = Reference(body).Pose;
                    body.HasSoftNearThisStep = false;
                }
        }

        public BodySlot BodyAt(int index) => bodies.Get(index);
        public BodyReference Reference(BodySlot slot) => simulation.Bodies.GetBodyReference(slot.Handle);

        public int AddBody(PhysicsBodyDefinition definition, RigidPose pose)
        {
            float mass = definition.Mode == PhysicsBodyMode.Kinematic ? 0 : definition.Mass;
            var (shape, inertia) = CreateShape(definition, mass);
            BodyHandle handle;
            try
            {
                var description = mass == 0 ? BodyDescription.CreateKinematic(pose, shape, -1f)
                    : BodyDescription.CreateDynamic(pose, inertia, shape, -1f);
                handle = simulation.Bodies.Add(description);
            }
            catch
            {
                simulation.Shapes.RemoveAndDispose(shape, pool);
                throw;
            }
            var slot = new BodySlot(definition, handle, shape, inertia);
            var entry = new HandleSlot(slot, new ContactMaterial(definition));
            // A recycled BEPU handle may be above the trimmed tail after unrelated actors leave.
            if (handle.Value >= handles.Count)
            {
                handles.EnsureCapacity(handle.Value + 1);
                while (handles.Count <= handle.Value) handles.Add(default);
            }
            handles[handle.Value] = entry;
            if (definition.LinearDamping is < 0 or > 1 || definition.AngularDamping is < 0 or > 1)
                Report("Authored damping outside [0,1] is clamped for integration.");
            if (definition.Friction < 0) Report("Negative friction coefficients are clamped to zero.");
            return bodies.Add(slot);
        }

        private (TypedIndex, BodyInertia) CreateShape(PhysicsBodyDefinition body, float mass)
        {
            var size = body.Size;
            switch (body.Shape)
            {
                case PhysicsShapeKind.Sphere:
                    return AddShape(new Sphere(size.X), mass);
                case PhysicsShapeKind.Box:
                    var fullSize = 2 * size;
                    if (!Finite(fullSize)) throw new ArgumentOutOfRangeException(nameof(body), "Box dimensions exceed BEPU's range.");
                    return AddShape(new Box(fullSize.X, fullSize.Y, fullSize.Z), mass);
                case PhysicsShapeKind.Capsule:
                    // Bullet 2.75 btCapsuleShape uses a box enlarged by the 0.04 convex margin for inertia.
                    // Keep the authored capsule for collision, including its zero-height sphere limit.
                    float width = 2 * (size.X + .04f);
                    float height = 2 * (size.X + size.Y * .5f + .04f);
                    if (!float.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(body), "Capsule dimensions exceed BEPU's range.");
                    BodyInertia inertia = mass == 0 ? default : new Box(width, height, width).ComputeInertia(mass);
                    return size.Y == 0 ? AddShape(new Sphere(size.X), mass, inertia)
                        : AddShape(new Capsule(size.X, size.Y), mass, inertia);
                default:
                    throw new ArgumentOutOfRangeException(nameof(body));
            }
        }

        private (TypedIndex, BodyInertia) AddShape<T>(T shape, float mass, BodyInertia? authoredInertia = null) where T : unmanaged, IConvexShape
        {
            BodyInertia inertia = authoredInertia ?? (mass == 0 ? default : shape.ComputeInertia(mass));
            if (mass > 0 && (!float.IsFinite(inertia.InverseMass) || !float.IsFinite(inertia.InverseInertiaTensor.XX)
                || !float.IsFinite(inertia.InverseInertiaTensor.YY) || !float.IsFinite(inertia.InverseInertiaTensor.ZZ)))
                throw new ArgumentOutOfRangeException(nameof(mass), "Body inertia exceeds BEPU's range.");
            return (simulation.Shapes.Add(shape), inertia);
        }

        public int AddJoint(PhysicsJointDefinition definition, Matrix4x4 frameA, Matrix4x4 frameB)
        {
            if (definition.Type > 5)
                throw new NotSupportedException($"Joint '{definition.Name}' uses unsupported PMX joint type {definition.Type}.");
            var joint = new JointSlot(definition, BodyAt(definition.BodyA), BodyAt(definition.BodyB), frameA, frameB);
            Build(joint);
            joint.A.Joints.Add(joint);
            joint.B.Joints.Add(joint);
            if (PhysicsJointDefinition.HasNegativeSpringStiffness(definition.Type, definition.LinearSpring, definition.AngularSpring))
                Report("Negative stiffness drives active PMX spring axes away from equilibrium. Wide or open limits can allow large excursions. Extreme motor speeds are capped to protect floating-point computations.");
            PmxBepuExtendedConstraint.ReportDifferences(definition, Report);
            return joints.Add(joint);
        }

        private void Build(JointSlot joint)
        {
            if (joint.A.Immovable && joint.B.Immovable) return;
            try
            {
                if (joint.Definition.Type <= 1)
                    PmxBepuJoint.Build(simulation, joint.A.Handle, joint.B.Handle, joint.Definition, joint.FrameA, joint.FrameB, joint.Handles);
                else
                    PmxBepuExtendedConstraint.Build(simulation, joint.A.Handle, joint.B.Handle, joint.Definition, joint.FrameA, joint.FrameB, joint.Handles);
            }
            catch
            {
                RemoveConstraints(joint);
                throw;
            }
        }

        private void RemoveConstraints(JointSlot joint)
        {
            foreach (var handle in joint.Handles) simulation.Solver.Remove(handle);
            joint.Handles.Clear();
        }

        public void RemoveJoint(int index)
        {
            var joint = joints.Get(index);
            RemoveConstraints(joint);
            joint.A.Joints.Remove(joint);
            joint.B.Joints.Remove(joint);
            joints.Remove(index);
        }

        public void RemoveBody(int index)
        {
            var slot = BodyAt(index);
            if (slot.Joints.Count > 0) throw new InvalidOperationException("Remove referencing joints before removing this body.");
            restitution.Forget(slot.Handle);
            simulation.Bodies.Remove(slot.Handle);
            simulation.Shapes.RemoveAndDispose(slot.Shape, pool);
            handles[slot.Handle.Value] = default;
            if (slot.Handle.Value == handles.Count - 1)
            {
                int length = handles.Count - 1;
                while (length > 0 && handles[length - 1].Body is null) length--;
                handles.RemoveRange(length, handles.Count - length);
                if (length <= handles.Capacity / 4) handles.TrimExcess();
            }
            bodies.Remove(index);
        }

        public void ResetBody(int index, RigidPose pose)
        {
            var slot = BodyAt(index);
            var body = Reference(slot);
            body.Awake = true;
            // Discard accumulated impulses only on constraints and contact pairs touching the teleported body.
            foreach (var joint in slot.Joints) RemoveConstraints(joint);
            ClearContacts(body);
            slot.TargetSeconds = 0;
            body.Pose = pose;
            body.Velocity = default;
            body.UpdateBounds();
            foreach (var joint in slot.Joints) Build(joint);
        }

        private void ClearContacts(BodyReference body)
        {
            restitution.Forget(body.Handle);
            for (int i = body.Constraints.Count - 1; i >= 0; --i)
            {
                var handle = body.Constraints[i].ConnectingConstraintHandle;
                if (NarrowPhase.IsContactConstraintType(simulation.Solver.HandleToConstraint[handle.Value].TypeId))
                    simulation.Solver.Remove(handle);
            }
        }

        public void SetBodyKinematic(int index, bool kinematic)
        {
            var slot = BodyAt(index);
            if (slot.Definition.Mode == PhysicsBodyMode.Kinematic || slot.Frozen == kinematic) return;
            foreach (var joint in slot.Joints) RemoveConstraints(joint);
            slot.Frozen = kinematic;
            slot.TargetSeconds = 0;
            var body = Reference(slot);
            body.Awake = true;
            ClearContacts(body);
            body.SetLocalInertia(slot.Immovable ? default : slot.AuthoredInertia);
            body.Velocity = default;
            foreach (var joint in slot.Joints) Build(joint);
        }

        public void Step(float seconds, Vector3 gravity)
        {
            float lowest = floorMidpoint;
            float nextHalfHeight = 0;
            foreach (var entry in handles)
            {
                var slot = entry.Body;
                if (slot is null) continue;
                var body = Reference(slot);
                if (slot.TargetSeconds > 0)
                {
                    // Move through the solver so animated colliders transfer momentum to dynamic bodies.
                    float duration = Math.Max(slot.TargetSeconds, seconds);
                    body.Velocity.Linear = (slot.Target.Position - body.Pose.Position) / duration;
                    body.Velocity.Angular = AngularVelocity(body.Pose.Orientation, slot.Target.Orientation, duration);
                }
                else if (!slot.Immovable)
                {
                    if (hasFloor && slot.GroundRadius >= 0)
                    {
                        float lowerBound = body.Pose.Position.Y - slot.GroundRadius;
                        if (lowerBound < lowest)
                            IncludeFloorExtent(body.Pose.Position, slot.GroundRadius, lowerBound, ref lowest, ref nextHalfHeight);
                    }
                    // Authored damping is immutable. Fixed steps reuse the same exponential decay;
                    // callers taking variable steps get the factors for their current duration.
                    if (slot.DampingSeconds != seconds)
                    {
                        slot.LinearDecay = Damping(slot.Definition.LinearDamping, seconds);
                        slot.AngularDecay = Damping(slot.Definition.AngularDamping, seconds);
                        slot.DampingSeconds = seconds;
                    }
                    body.Velocity.Linear = (body.Velocity.Linear + gravity * seconds) * slot.LinearDecay;
                    body.Velocity.Angular *= slot.AngularDecay;
                }
            }
            if (nextHalfHeight > 0) ExtendFloor(nextHalfHeight);
            restitution.BeginStep(seconds, gravity);
            simulation.Timestep(seconds);
            foreach (var entry in handles)
            {
                var slot = entry.Body;
                if (slot is null) continue;
                if (slot.TargetSeconds <= 0) continue;
                slot.TargetSeconds = Math.Max(0, slot.TargetSeconds - seconds);
                if (slot.TargetSeconds > 0) continue;
                var body = Reference(slot);
                body.Pose = slot.Target;
                body.Velocity = default;
                body.UpdateBounds();
            }
        }

        private void IncludeFloorExtent(Vector3 center, float radius, float lowerBound, ref float lowest, ref float nextHalfHeight)
        {
            if (MathF.Abs(center.X) - radius > FloorWidth * .5f
                || MathF.Abs(center.Z) - radius > FloorWidth * .5f) return;

            float required = floorY - lowerBound;
            // Reserve room for further motion when the new box can still represent its original top.
            float halfHeight = MathF.Min(required * 2, FloorWidth * .5f);
            if (required > FloorWidth * .5f)
            {
                Report("The stage cannot resolve ground penetration deeper than its horizontal half span.");
                return;
            }
            if (!KeepsFloorHeight(halfHeight))
            {
                halfHeight = required;
                if (!KeepsFloorHeight(halfHeight))
                {
                    Report("The stage cannot represent a collider at this depth without changing the ground height.");
                    return;
                }
            }
            lowest = lowerBound;
            nextHalfHeight = halfHeight;
        }

        private bool KeepsFloorHeight(float halfHeight) => float.IsFinite(halfHeight * 2)
            && (floorY - halfHeight) + halfHeight == floorY;

        private void ExtendFloor(float halfHeight)
        {
            floorMidpoint = floorY - halfHeight;
            simulation.Shapes.GetShape<Box>(floorShape.Index) = new Box(FloorWidth, halfHeight * 2, FloorWidth);
            simulation.Statics.ApplyDescription(floorHandle, new StaticDescription(new Vector3(0, floorMidpoint, 0), floorShape));
        }

        private static float Damping(float damping, float seconds) => MathF.Pow(1 - Math.Clamp(damping, 0, 1), seconds);

        private static Vector3 AngularVelocity(Quaternion from, Quaternion to, float duration)
        {
            var delta = Quaternion.Normalize(to * Quaternion.Conjugate(from));
            if (delta.W < 0) delta = -delta;
            var axis = new Vector3(delta.X, delta.Y, delta.Z);
            float sine = axis.Length();
            float angleScale = sine < 1e-8f ? 2 : 2 * MathF.Atan2(sine, delta.W) / sine;
            return axis * (angleScale / duration);
        }

        private void Report(string message)
        {
            if (!messages.Contains(message)) messages.Add(message);
        }

        public void Dispose()
        {
            cachedBallSocket?.Dispose();
            cachedContacts?.Dispose();
            simulation.Dispose();
            pool.Clear();
        }
    }
}
