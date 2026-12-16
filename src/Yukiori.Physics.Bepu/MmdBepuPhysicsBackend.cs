// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;

namespace Yukiori.Physics.Bepu;

/// <summary>A BEPU 2.4 rigid-body world for PMX characters. The session owns animation sampling
/// and bone reflection, including position alignment for PMX mode 2.</summary>
public sealed partial class MmdBepuPhysicsBackend : ICharacterPhysicsMutableBackend, ICharacterPhysicsJointPullBackend, ICharacterSoftBodyProvider
{
    // Closing an uninitialized backend must not resolve optional solver types, even at JIT time.
    private IDisposable? world;
    private Vector3 gravity;
    private readonly float? groundY;
    private bool disposed, coupledStepFailed;
    private readonly List<SoftBinding> softBindings = [];

    public string Name => "MMD BEPU 2.4.0";
    public bool SupportsConcurrentIndependentWorlds => true;
    public bool SupportsCoupledSoftBodies { get; }
    public IReadOnlyList<string> Diagnostics => (world as World)?.Diagnostics ?? Array.Empty<string>();

    public MmdBepuPhysicsBackend(Vector3? gravity, float? groundY) : this(gravity, groundY, false) { }

    public MmdBepuPhysicsBackend(Vector3? gravity = null, float? groundY = 0, bool coupledSoftBodies = false)
    {
        this.gravity = gravity ?? new Vector3(0, -98, 0);
        if (!Finite(this.gravity)) throw new ArgumentOutOfRangeException(nameof(gravity));
        if (groundY is float height && !float.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(groundY));
        this.groundY = groundY;
        SupportsCoupledSoftBodies = coupledSoftBodies;
    }

    public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(definition);
        if (bodyWorldTransforms.Length != definition.Bodies.Count)
            throw new ArgumentException("Body transform count differs from the PMX definition.", nameof(bodyWorldTransforms));

        var candidate = new World(groundY);
        try
        {
            for (int i = 0; i < definition.Bodies.Count; ++i)
                candidate.AddBody(definition.Bodies[i], ToPose(bodyWorldTransforms[i]));
            for (int i = 0; i < definition.Joints.Count; ++i)
                candidate.AddJoint(definition.Joints[i], definition.JointLocalFramesA[i], definition.JointLocalFramesB[i]);
        }
        catch (Exception error)
        {
            PhysicsCleanup.DisposeAfterFailure(candidate, error);
            throw;
        }
        var previous = world;
        InvalidateBindings();
        world = candidate;
        coupledStepFailed = false;
        previous?.Dispose();
    }

    public int AddBody(PhysicsBodyDefinition body, Matrix4x4 worldTransform)
    {
        var current = RequireWorld();
        ArgumentNullException.ThrowIfNull(body);
        if (body.BoneIndex < -1) throw new ArgumentException("Invalid bone index.", nameof(body));
        // A shared world has no global bone table. Validate the authored physical properties in isolation.
        _ = new CharacterPhysicsDefinition([], [body with { BoneIndex = -1 }], []);
        return current.AddBody(body, ToPose(worldTransform));
    }

    public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 localFrameA, Matrix4x4 localFrameB)
    {
        var current = RequireWorld();
        ArgumentNullException.ThrowIfNull(joint);
        if (joint.BodyA == joint.BodyB) throw new ArgumentException("A joint needs distinct bodies.", nameof(joint));
        var a = current.BodyAt(joint.BodyA).Definition;
        var b = current.BodyAt(joint.BodyB).Definition;
        _ = new CharacterPhysicsDefinition([], [a with { BoneIndex = -1 }, b with { BoneIndex = -1 }],
            [joint with { BodyA = 0, BodyB = 1 }]);
        PhysicsMath.ValidateRigid(localFrameA, nameof(localFrameA));
        PhysicsMath.ValidateRigid(localFrameB, nameof(localFrameB));
        return current.AddJoint(joint, localFrameA, localFrameB);
    }

    public void RemoveBody(int bodyIndex)
    {
        var current = RequireWorld();
        foreach (var binding in softBindings)
            if (binding.ReferencesSlot(bodyIndex)) throw new InvalidOperationException("Release the soft binding before removing its rigid slot.");
        current.RemoveBody(bodyIndex);
    }
    public void RemoveJoint(int jointIndex) => RequireWorld().RemoveJoint(jointIndex);
    public void ResetBody(int bodyIndex, Matrix4x4 worldTransform) => RequireWorld().ResetBody(bodyIndex, ToPose(worldTransform));
    public void SetBodyKinematic(int bodyIndex, bool kinematic) => RequireWorld().SetBodyKinematic(bodyIndex, kinematic);

    public Matrix4x4 GetBodyWorldTransform(int bodyIndex)
    {
        var current = RequireWorld();
        var pose = current.Reference(current.BodyAt(bodyIndex)).Pose;
        var transform = Matrix4x4.CreateFromQuaternion(pose.Orientation);
        transform.Translation = pose.Position;
        return transform;
    }

    public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds)
    {
        var slot = RequireWorld().BodyAt(bodyIndex);
        if (!slot.FollowsAnimation) throw new ArgumentException("Expected an animated or frozen body.", nameof(bodyIndex));
        if (!float.IsFinite(stepSeconds) || stepSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(stepSeconds));
        var pose = ToPose(worldTransform);
        slot.Target = pose;
        slot.TargetSeconds = stepSeconds;
    }

    public void ApplyImpulse(int bodyIndex, Vector3 linearImpulse, Vector3 angularImpulse)
    {
        var current = RequireWorld();
        var slot = current.BodyAt(bodyIndex);
        if (!Finite(linearImpulse) || !Finite(angularImpulse)) throw new ArgumentException("Impulse must be finite.");
        if (slot.Immovable) return;
        var body = current.Reference(slot);
        body.Awake = true;
        body.ApplyLinearImpulse(linearImpulse);
        body.ApplyAngularImpulse(angularImpulse);
    }

    public void SetGravity(Vector3 gravity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!Finite(gravity)) throw new ArgumentOutOfRangeException(nameof(gravity));
        // MMD body descriptions disable sleeping, so existing islands also see this change on the next step.
        this.gravity = gravity;
    }

    public void Step(float stepSeconds)
    {
        var current = RequireWorld();
        if (!float.IsFinite(stepSeconds) || stepSeconds <= 0 || stepSeconds > 1f / 15 || !float.IsFinite(1f / stepSeconds))
            throw new ArgumentOutOfRangeException(nameof(stepSeconds));
        if (softBindings.Count == 0) current.Step(stepSeconds, gravity);
        else StepCoupled(current, stepSeconds);
    }

    public void ValidateJointPullSupport() => ObjectDisposedException.ThrowIf(disposed, this);

    public void CorrectJointOverextension(int bodyA, int bodyB, float maximumDistance)
    {
        var current = RequireWorld();
        var a = current.Reference(current.BodyAt(bodyA));
        var b = current.Reference(current.BodyAt(bodyB));
        if (bodyA == bodyB || !float.IsFinite(maximumDistance) || maximumDistance < 0)
            throw new ArgumentException("Pull correction requires distinct bodies and a finite nonnegative distance.");
        var offset = b.Pose.Position - a.Pose.Position;
        float distance = offset.Length();
        if (distance - maximumDistance < 2) return;
        // Original MMD pull acts on B's origin and momentum only, in authored joint order.
        b.Pose.Position = a.Pose.Position + offset * (maximumDistance / distance);
        b.Velocity = default;
        b.UpdateBounds();
    }

    private World RequireWorld()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (coupledStepFailed) throw new InvalidOperationException("Reinitialize the coupled world after a failed numerical step.");
        return world as World ?? throw new InvalidOperationException("Physics is not initialized.");
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static RigidPose ToPose(Matrix4x4 transform)
    {
        PhysicsMath.ValidateRigid(transform, nameof(transform));
        return new RigidPose(transform.Translation, Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(transform)));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var previous = world;
        world = null;
        if (previous is null) return;
        ReleaseWorld(previous);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseWorld(IDisposable previous)
    {
        try { InvalidateBindings(); }
        catch (Exception error)
        {
            PhysicsCleanup.DisposeAfterFailure(previous, error);
            throw;
        }
        previous.Dispose();
    }
}
