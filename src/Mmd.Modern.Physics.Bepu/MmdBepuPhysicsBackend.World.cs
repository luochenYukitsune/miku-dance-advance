using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuUtilities.Memory;

namespace Mmd.Modern.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed class BodySlot(PhysicsBodyDefinition definition, BodyHandle handle, TypedIndex shape, BodyInertia inertia)
    {
        public readonly PhysicsBodyDefinition Definition = definition;
        public readonly BodyHandle Handle = handle;
        public readonly TypedIndex Shape = shape;
        public readonly BodyInertia AuthoredInertia = inertia;
        public readonly List<JointSlot> Joints = [];
        public bool Frozen;
        public bool FollowsAnimation => Frozen || Definition.Mode == PhysicsBodyMode.Kinematic;
        public bool Immovable => FollowsAnimation || Definition.Mass == 0;
        public RigidPose Target;
        public float TargetSeconds;
        public float DampingSeconds, LinearDecay, AngularDecay;
    }

    private sealed class JointSlot(PhysicsJointDefinition definition, BodySlot a, BodySlot b, Matrix4x4 frameA, Matrix4x4 frameB)
    {
        public readonly PhysicsJointDefinition Definition = definition;
        public readonly BodySlot A = a, B = b;
        public readonly Matrix4x4 FrameA = frameA, FrameB = frameB;
        public readonly List<ConstraintHandle> Handles = [];
    }

    private sealed class World : IDisposable
    {
        private readonly BufferPool pool = new();
        private readonly Simulation simulation;
        private readonly RestitutionContacts restitution = new();
        // Public slot numbers monotonically increase even when BEPU recycles internal handles.
        private readonly Dictionary<int, BodySlot> bodies = [];
        private readonly Dictionary<int, JointSlot> joints = [];
        private readonly Dictionary<int, PhysicsBodyDefinition> materials = [];
        private int nextBody;
        private int nextJoint;
        private readonly List<string> messages = ["PMX rigid bodies and joints of types 0 through 5 are supported. Soft bodies are unsupported."];
        public IReadOnlyList<string> Diagnostics { get; }

        public World(float? groundY)
        {
            Diagnostics = messages.AsReadOnly();
            try
            {
                simulation = Simulation.Create(pool, new Contacts(materials, restitution), new PoseIntegration(), new SolveDescription(10, 1));
                PmxBepuJoint.Register(simulation);
                simulation.Solver.Register<PmxBepuExtendedConstraint>();
                if (groundY is float y)
                {
                    // BEPU's convex ground has a finite footprint; its upper face matches the stage height.
                    var floor = simulation.Shapes.Add(new Box(50000, 1, 50000));
                    simulation.Statics.Add(new StaticDescription(new Vector3(0, y - .5f, 0), floor));
                    messages.Add("The ground spans 50000 × 50000 PMX units about the world origin.");
                }
            }
            catch
            {
                simulation?.Dispose();
                pool.Clear();
                throw;
            }
        }

        public BodySlot BodyAt(int index) => bodies.TryGetValue(index, out var slot)
            ? slot : throw new ArgumentOutOfRangeException(nameof(index));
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
            materials.Add(handle.Value, definition);
            bodies.Add(nextBody, slot);
            if (definition.LinearDamping is < 0 or > 1 || definition.AngularDamping is < 0 or > 1)
                Report("Authored damping outside [0,1] is clamped for integration.");
            if (definition.Friction < 0) Report("Negative friction coefficients are clamped to zero.");
            return nextBody++;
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
            joints.Add(nextJoint, joint);
            if (definition.Type == 0 && (Vector3.Min(definition.LinearSpring, Vector3.Zero) != Vector3.Zero
                || Vector3.Min(definition.AngularSpring, Vector3.Zero) != Vector3.Zero))
                Report("Negative stiffness on PMX spring joints is ignored.");
            PmxBepuExtendedConstraint.ReportDifferences(definition, Report);
            return nextJoint++;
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
            if (!joints.TryGetValue(index, out var joint)) throw new ArgumentOutOfRangeException(nameof(index));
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
            materials.Remove(slot.Handle.Value);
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
            foreach (var slot in bodies.Values)
            {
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
            restitution.BeginStep(seconds, gravity);
            simulation.Timestep(seconds);
            foreach (var slot in bodies.Values)
            {
                if (slot.TargetSeconds <= 0) continue;
                slot.TargetSeconds = Math.Max(0, slot.TargetSeconds - seconds);
                if (slot.TargetSeconds > 0) continue;
                var body = Reference(slot);
                body.Pose = slot.Target;
                body.Velocity = default;
                body.UpdateBounds();
            }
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
            simulation.Dispose();
            pool.Clear();
        }
    }
}
