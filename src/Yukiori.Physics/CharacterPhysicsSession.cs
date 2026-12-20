// Ported from saba (https://github.com/benikabocha/saba) @ 29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332, MIT License, Copyright (c) 2016-2017 benikabocha
// PMXModel.cpp reset/physics reflection and MMDPhysics.cpp motion-state semantics.
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)
using System.Buffers;
using System.Numerics;

namespace Yukiori.Physics;

/// <summary>Stateful experimental physics timeline. Call Reset on seek; replay forward explicitly for a physical seek.</summary>
public sealed class CharacterPhysicsSession : IDisposable
{
    public const double FixedStepSeconds = 1.0 / 120;
    public const int MaximumSubsteps = 10;
    internal const double StepToleranceSeconds = 1e-12;
    internal static int CountFixedSteps(double availableSeconds)
        => (int)Math.Floor((availableSeconds + StepToleranceSeconds) / FixedStepSeconds);

    private readonly CharacterPhysicsDefinition definition;
    private readonly ICharacterPhysicsBackend backend;
    private readonly int[] drivenBodies;
    private readonly int[] kinematicBodyIndices;
    private readonly PhysicsJointPullBatchItem[] jointPullItems;
    private readonly Matrix4x4[] kinematicStarts;
    private readonly Matrix4x4[] kinematicTargets;
    private readonly PhysicsKinematicTargetBatchItem[] kinematicBatchBuffer;
    private int advanceBuffersInUse;
    private double accumulator;
    private Vector3? gravity;
    private bool disposed;
    private readonly List<ICharacterSoftBodyBinding> softBindings = [];
    public int LastStepCount { get; private set; }
    public double DiscardedSeconds { get; private set; }
    public string BackendName => backend.Name;
    public IReadOnlyList<string> Diagnostics => backend.Diagnostics;

    /// <summary>Attaches actor-local soft content to this session's numerical owner. No extra clock is created.</summary>
    public ICharacterSoftBodyBinding CreateSoftBodyBinding()
    {
        var binding = CreatePlaybackBinding();
        softBindings.Add(binding);
        return binding;
    }

    // The independent character playback owns its binding across reset, disable and disposal.
    // Do not also register it in the session's list of publicly borrowed bindings.
    internal ICharacterSoftBodyBinding CreatePlaybackBinding()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (backend is not ICharacterSoftBodyProvider provider)
            throw new NotSupportedException($"Physics backend '{backend.Name}' does not provide a coupled rigid-soft world.");
        return provider.CreateSoftBodyBinding(Enumerable.Range(0, definition.Bodies.Count).ToArray());
    }

    private void ReleaseSoftBindings()
    {
        var failures = new PhysicsCleanup.Failures();
        ReleaseSoftBindings(ref failures);
        failures.ThrowIfFailed();
    }

    private void ReleaseSoftBindings(ref PhysicsCleanup.Failures failures)
    {
        var active = softBindings.ToArray();
        softBindings.Clear();
        foreach (var binding in active) failures.Dispose(binding);
    }

    public CharacterPhysicsSession(CharacterPhysicsDefinition definition, ICharacterPhysicsBackend backend,
        IReadOnlyList<Matrix4x4>? initialBoneWorlds = null)
    {
        this.definition = definition ?? throw new ArgumentNullException(nameof(definition));
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        drivenBodies = new int[definition.Bones.Count];
        Array.Fill(drivenBodies, -1);
        int kinematicCount = 0;
        for (int i = 0; i < definition.Bodies.Count; i++)
        {
            var body = definition.Bodies[i];
            if (body.BoneIndex >= 0 && body.Mode != PhysicsBodyMode.Kinematic) drivenBodies[body.BoneIndex] = i;
            if (body.Mode == PhysicsBodyMode.Kinematic) kinematicCount++;
        }
        kinematicBodyIndices = new int[kinematicCount];
        int k = 0;
        for (int i = 0; i < definition.Bodies.Count; i++)
            if (definition.Bodies[i].Mode == PhysicsBodyMode.Kinematic) kinematicBodyIndices[k++] = i;
        kinematicStarts = kinematicCount == 0 ? [] : new Matrix4x4[kinematicCount];
        kinematicTargets = kinematicCount == 0 ? [] : new Matrix4x4[kinematicCount];
        kinematicBatchBuffer = kinematicCount == 0 ? [] : new PhysicsKinematicTargetBatchItem[kinematicCount];

        int pullCount = 0;
        for (int i = 0; i < definition.Joints.Count; i++)
            if (definition.Joints[i].Type <= 5) pullCount++;
        jointPullItems = pullCount == 0 ? [] : new PhysicsJointPullBatchItem[pullCount];
        int p = 0;
        for (int i = 0; i < definition.Joints.Count; i++)
        {
            var joint = definition.Joints[i];
            if (joint.Type <= 5)
                jointPullItems[p++] = new PhysicsJointPullBatchItem(joint.BodyA, joint.BodyB, definition.JointMaximumDistances[i]);
        }

        try
        {
            if (initialBoneWorlds is Matrix4x4[] initialArray)
                Reset(initialArray);
            else
            {
                var initial = new Matrix4x4[definition.Bones.Count];
                if (initialBoneWorlds is not null)
                {
                    if (initialBoneWorlds.Count != initial.Length)
                        throw new ArgumentException("Physics pose bone count differs from the definition.", nameof(initialBoneWorlds));
                    for (int i = 0; i < initial.Length; i++) initial[i] = initialBoneWorlds[i];
                }
                else
                {
                    for (int i = 0; i < initial.Length; i++) initial[i] = definition.Bones[i].RestWorld;
                }
                Reset(initial);
            }
        }
        catch (Exception error) { PhysicsCleanup.DisposeAfterFailure(backend, error); throw; }
    }

    public void Reset(ReadOnlySpan<Matrix4x4> animatedBoneWorlds)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ValidatePose(animatedBoneWorlds);
        var transforms = new Matrix4x4[definition.Bodies.Count];
        for (int i = 0; i < transforms.Length; i++) transforms[i] = BodyTarget(i, animatedBoneWorlds);
        // Recreate the solver: no previous contact pairs, warm starts, impulses, velocity, or fractional step survive.
        backend.Initialize(definition, transforms);
        // Initialize is transactional in the owner; only retire the old borrowed views after it succeeds.
        ReleaseSoftBindings();
        if (gravity is Vector3 acceleration) ((ICharacterGravityBackend)backend).SetGravity(acceleration);
        accumulator = 0; LastStepCount = 0; DiscardedSeconds = 0;
    }

    /// <summary>Changes acceleration without resetting elapsed time, contacts, poses or momentum.</summary>
    public void SetGravity(Vector3 gravity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!PhysicsMath.Finite(gravity)) throw new ArgumentOutOfRangeException(nameof(gravity), "Gravity must be finite.");
        if (backend is not ICharacterGravityBackend configurable)
            throw new NotSupportedException($"Physics backend '{backend.Name}' does not support changing gravity.");
        configurable.SetGravity(gravity);
        this.gravity = gravity;
    }

    /// <summary>Input is immutable. Returns a fresh array after physics and hierarchy propagation.</summary>
    public Matrix4x4[] Advance(double elapsedSeconds, ReadOnlySpan<Matrix4x4> animatedBoneWorlds,
        ReadOnlySpan<CharacterBodyImpulse> impulses = default, Action? beforeStep = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds < 0 || elapsedSeconds > 86400) throw new ArgumentOutOfRangeException(nameof(elapsedSeconds));
        ValidatePose(animatedBoneWorlds);
        ValidateImpulses(impulses);
        BeginAdvance(elapsedSeconds);
        Simulate(LastStepCount, animatedBoneWorlds, impulses, beforeStep, interpolate: true);
        return Reflect(animatedBoneWorlds);
    }

    // Charge the whole interval once, whether the caller supplies one end pose or a pose per tick.
    // The source clock includes discarded ticks, the solver only executes LastStepCount.
    internal (int Requested, double Pending) BeginAdvance(double elapsedSeconds)
    {
        double pending = accumulator;
        double available = pending + elapsedSeconds;
        int requested = CountFixedSteps(available);
        LastStepCount = Math.Min(MaximumSubsteps, requested);
        accumulator = Math.Max(0, available - requested * FixedStepSeconds);
        DiscardedSeconds += (requested - LastStepCount) * FixedStepSeconds;
        return (requested, pending);
    }

    internal Matrix4x4[] EvaluateBoundary(bool step, ReadOnlySpan<Matrix4x4> bones,
        ReadOnlySpan<CharacterBodyImpulse> impulses, Action? beforeStep, Matrix4x4[]? destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidatePose(bones);
        if (step)
        {
            ValidateImpulses(impulses);
            Simulate(1, bones, impulses, beforeStep, interpolate: false);
        }
        // Displaying the fractional remainder must not perform another joint correction.
        return Reflect(bones, destination: destination, correctJoints: step);
    }

    private void Simulate(int stepCount, ReadOnlySpan<Matrix4x4> animatedBoneWorlds,
        ReadOnlySpan<CharacterBodyImpulse> impulses, Action? beforeStep, bool interpolate)
    {
        if (stepCount == 0) return;
        bool reuse = kinematicBodyIndices.Length > 0
            && Interlocked.CompareExchange(ref advanceBuffersInUse, 1, 0) == 0;
        var starts = !interpolate || kinematicBodyIndices.Length == 0 ? []
            : reuse ? kinematicStarts : new Matrix4x4[kinematicBodyIndices.Length];
        var targets = kinematicBodyIndices.Length == 0 ? []
            : reuse ? kinematicTargets : new Matrix4x4[kinematicBodyIndices.Length];
        var batchBuffer = kinematicBodyIndices.Length == 0 ? []
            : reuse ? kinematicBatchBuffer : new PhysicsKinematicTargetBatchItem[kinematicBodyIndices.Length];
        CharacterBodyImpulse[]? rentedImpulses = !impulses.IsEmpty
            ? ArrayPool<CharacterBodyImpulse>.Shared.Rent(impulses.Length)
            : null;
        try
        {
            if (starts.Length > 0)
            {
                if (backend is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true } batchedReads)
                    batchedReads.CorrectJointsAndGetBodyTransforms([], kinematicBodyIndices, starts);
                else
                    for (int k = 0; k < kinematicBodyIndices.Length; k++)
                        starts[k] = backend.GetBodyWorldTransform(kinematicBodyIndices[k]);
            }
            for (int k = 0; k < kinematicBodyIndices.Length; k++)
                targets[k] = BodyTarget(kinematicBodyIndices[k], animatedBoneWorlds);

            var worldImpulses = rentedImpulses is null ? Span<CharacterBodyImpulse>.Empty : rentedImpulses.AsSpan(0, impulses.Length);
            for (int step = 0; step < stepCount; step++)
            {
                // Resolve the complete sample before mutating this step. A local impulse follows the
                // body's simulated orientation at this boundary, not the animated bone's rotation.
                if (!impulses.IsEmpty)
                {
                    worldImpulses.Clear();
                    for (int j = 0; j < impulses.Length; j++)
                    {
                        var impulse = impulses[j]; var config = definition.Bodies[impulse.BodyIndex];
                        if (config.Mode == PhysicsBodyMode.Kinematic || config.Mass == 0) continue;
                        if (impulse.Local)
                        {
                            var world = backend.GetBodyWorldTransform(impulse.BodyIndex);
                            PhysicsMath.ValidateRigid(world, nameof(backend));
                            impulse = impulse with { Local = false, Linear = Vector3.TransformNormal(impulse.Linear, world),
                                Angular = Vector3.TransformNormal(impulse.Angular, world) };
                            if (!PhysicsMath.Finite(impulse.Linear) || !PhysicsMath.Finite(impulse.Angular))
                                throw new ArgumentException("Local impulse conversion produced nonfinite momentum.", nameof(impulses));
                        }
                        worldImpulses[j] = impulse;
                    }
                }
                beforeStep?.Invoke();
                if (targets.Length > 0)
                    ApplyKinematicTargets(starts, targets, batchBuffer, (step + 1f) / stepCount);
                if (!impulses.IsEmpty)
                {
                    for (int j = 0; j < worldImpulses.Length; j++)
                    {
                        var impulse = worldImpulses[j];
                        if (impulse.Linear != Vector3.Zero || impulse.Angular != Vector3.Zero)
                            ((ICharacterImpulseBackend)backend).ApplyImpulse(impulse.BodyIndex, impulse.Linear, impulse.Angular);
                    }
                }
                backend.Step((float)FixedStepSeconds);
            }
        }
        finally
        {
            if (rentedImpulses is not null)
                ArrayPool<CharacterBodyImpulse>.Shared.Return(rentedImpulses, clearArray: true);
            if (reuse)
            {
                Array.Clear(starts);
                Array.Clear(targets);
                Array.Clear(batchBuffer);
                Volatile.Write(ref advanceBuffersInUse, 0);
            }
        }
    }

    private void ApplyKinematicTargets(Matrix4x4[] starts, Matrix4x4[] targets,
        PhysicsKinematicTargetBatchItem[] batch, float fraction)
    {
        var batched = backend as ICharacterPhysicsBatchedBackend;
        bool useBatch = batched?.SupportsBatchedExecution == true;
        for (int k = 0; k < targets.Length; k++)
        {
            // A sampled boundary is already exact. Only a caller supplying a single end pose
            // needs a starting transform and interpolation across its catch-up steps.
            var target = starts.Length == 0 ? targets[k] : Interpolate(starts[k], targets[k], fraction);
            if (useBatch) batch[k] = new(kinematicBodyIndices[k], true, target);
            else backend.SetKinematicTarget(kinematicBodyIndices[k], target, (float)FixedStepSeconds);
        }
        if (useBatch) batched!.ApplyKinematicTargetsBatch(batch, (float)FixedStepSeconds);
    }

    /// <summary>Validates the entire sampled command list without changing clock or solver state.</summary>
    public void ValidateImpulses(ReadOnlySpan<CharacterBodyImpulse> impulses)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        bool requiresCapability = false;
        foreach (var impulse in impulses)
        {
            if ((uint)impulse.BodyIndex >= (uint)definition.Bodies.Count
                || !PhysicsMath.Finite(impulse.Linear) || !PhysicsMath.Finite(impulse.Angular))
                throw new ArgumentException("Impulse requires a valid body index and finite momentum.", nameof(impulses));
            var body = definition.Bodies[impulse.BodyIndex];
            requiresCapability |= body.Mode != PhysicsBodyMode.Kinematic && body.Mass > 0
                && (impulse.Linear != Vector3.Zero || impulse.Angular != Vector3.Zero);
        }
        if (requiresCapability && backend is not ICharacterImpulseBackend)
            throw new NotSupportedException($"Physics backend '{backend.Name}' does not support impulse morph execution.");
    }

    public Matrix4x4 GetBodyWorldTransform(int bodyIndex)
    { ObjectDisposedException.ThrowIf(disposed, this); return backend.GetBodyWorldTransform(bodyIndex); }

    private Matrix4x4 BodyTarget(int index, ReadOnlySpan<Matrix4x4> input)
    {
        int bone = definition.Bodies[index].BoneIndex;
        if (bone < 0) bone = input.Length == 0 ? -1 : 0;
        return bone < 0 ? definition.BodyRestWorldTransforms[index] : definition.BodyBoneOffsets[index] * input[bone];
    }

    /// <summary>Reflects an already advanced shared solver without stepping it. Disabled bones keep their animated pose.</summary>
    public Matrix4x4[] ReflectPose(ReadOnlySpan<Matrix4x4> input, IReadOnlySet<int>? disabledBoneIndices = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ValidatePose(input);
        if (disabledBoneIndices is { Count: > 0 })
        {
            if (disabledBoneIndices is HashSet<int> disabledSet)
            {
                foreach (int index in disabledSet)
                    if ((uint)index >= (uint)definition.Bones.Count)
                        throw new ArgumentException("Disabled physics bone is outside the definition.", nameof(disabledBoneIndices));
            }
            else
            {
                foreach (int index in disabledBoneIndices)
                    if ((uint)index >= (uint)definition.Bones.Count)
                        throw new ArgumentException("Disabled physics bone is outside the definition.", nameof(disabledBoneIndices));
            }
        }
        return Reflect(input, disabledBoneIndices);
    }

    internal void CollectReflectedBodyIndices(IReadOnlySet<int>? disabledBoneIndices, ReadOnlySpan<int> bodySlotMap, List<int> destination, out int addedCount)
    {
        int start = destination.Count;
        bool hasDisabled = disabledBoneIndices is { Count: > 0 };
        var order = definition.BoneOrder;
        for (int i = 0; i < order.Length; i++)
        {
            int bone = order[i];
            int bodyIndex = drivenBodies[bone];
            if (bodyIndex < 0 || (hasDisabled && disabledBoneIndices!.Contains(bone))) continue;
            destination.Add(bodySlotMap[bodyIndex]);
        }
        addedCount = destination.Count - start;
    }

    // The shared owner already validated the complete sample before touching the solver.
    internal Matrix4x4[] ReflectValidatedSharedPose(ReadOnlySpan<Matrix4x4> input,
        IReadOnlySet<int> disabledBoneIndices, bool frozen, Matrix4x4[]? destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        // The shared owner applied its mapped joints in authored order before reading this actor.
        if (!frozen) return ReflectCore(input, disabledBoneIndices, [], usePreFetched: false, destination);

        // Keep the already completed frozen pose. Converting its kinematic colliders
        // back to bones would feed offset/placement roundoff into the next tick.
        for (int body = 0; body < definition.Bodies.Count; body++)
            PhysicsMath.ValidateRigid(backend.GetBodyWorldTransform(body), nameof(backend));
        var result = input.ToArray();
        for (int bone = 0; bone < result.Length; bone++) result[bone] = CanonicalAffine(result[bone]);
        return result;
    }

    internal Matrix4x4[] ReflectValidatedSharedPose(ReadOnlySpan<Matrix4x4> input,
        IReadOnlySet<int> disabledBoneIndices, bool frozen, ReadOnlySpan<Matrix4x4> preFetchedBodyPoses, Matrix4x4[]? destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!frozen) return ReflectCore(input, disabledBoneIndices, preFetchedBodyPoses, usePreFetched: true, destination);

        for (int i = 0; i < preFetchedBodyPoses.Length; i++)
            PhysicsMath.ValidateRigid(preFetchedBodyPoses[i], nameof(backend));
        var result = input.ToArray();
        for (int bone = 0; bone < result.Length; bone++) result[bone] = CanonicalAffine(result[bone]);
        return result;
    }

    private Matrix4x4[] Reflect(ReadOnlySpan<Matrix4x4> input, IReadOnlySet<int>? disabledBoneIndices = null,
        Matrix4x4[]? destination = null, bool correctJoints = true)
    {
        if (backend is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true } batched)
        {
            int maxBodyCount = definition.BoneOrder.Length;
            int[]? rentedIndices = null;
            Matrix4x4[]? rentedPoses = null;
            Span<int> bodyIndices = maxBodyCount <= 128
                ? stackalloc int[maxBodyCount]
                : (rentedIndices = ArrayPool<int>.Shared.Rent(maxBodyCount)).AsSpan(0, maxBodyCount);
            Span<Matrix4x4> bodyPoses = maxBodyCount <= 128
                ? stackalloc Matrix4x4[maxBodyCount]
                : (rentedPoses = ArrayPool<Matrix4x4>.Shared.Rent(maxBodyCount)).AsSpan(0, maxBodyCount);
            try
            {
                bool hasDisabled = disabledBoneIndices is { Count: > 0 };
                int readCount = 0;
                var order = definition.BoneOrder;
                for (int i = 0; i < order.Length; i++)
                {
                    int bone = order[i];
                    int bodyIndex = drivenBodies[bone];
                    if (bodyIndex < 0 || (hasDisabled && disabledBoneIndices!.Contains(bone))) continue;
                    bodyIndices[readCount++] = bodyIndex;
                }
                ReadOnlySpan<PhysicsJointPullBatchItem> pulls = correctJoints && backend is ICharacterPhysicsJointPullBackend
                    ? jointPullItems
                    : ReadOnlySpan<PhysicsJointPullBatchItem>.Empty;
                batched.CorrectJointsAndGetBodyTransforms(pulls, bodyIndices.Slice(0, readCount), bodyPoses.Slice(0, readCount));
                return ReflectCore(input, disabledBoneIndices, bodyPoses.Slice(0, readCount), usePreFetched: true, destination);
            }
            finally
            {
                if (rentedIndices is not null) ArrayPool<int>.Shared.Return(rentedIndices);
                if (rentedPoses is not null) ArrayPool<Matrix4x4>.Shared.Return(rentedPoses);
            }
        }
        if (correctJoints && backend is ICharacterPhysicsJointPullBackend pull)
            for (int i = 0; i < definition.Joints.Count; i++)
            {
                var joint = definition.Joints[i];
                if (joint.Type > 5) continue;
                pull.CorrectJointOverextension(joint.BodyA, joint.BodyB, definition.JointMaximumDistances[i]);
            }
        return ReflectCore(input, disabledBoneIndices, ReadOnlySpan<Matrix4x4>.Empty, usePreFetched: false, destination);
    }

    private Matrix4x4[] ReflectCore(ReadOnlySpan<Matrix4x4> input, IReadOnlySet<int>? disabledBoneIndices,
        ReadOnlySpan<Matrix4x4> preFetchedBodyPoses, bool usePreFetched, Matrix4x4[]? destination)
    {
        // BoneOrder assigns every element before any child reads its parent.
        var result = destination ?? new Matrix4x4[input.Length];
        bool hasDisabled = disabledBoneIndices is { Count: > 0 };
        int cursor = 0;
        // Topological reflection preserves dynamic child world poses even when PMX bodies are not sorted by bone.
        // Last PMX body wins if several dynamic bodies drive the same bone.
        foreach (int bone in definition.BoneOrder)
        {
            int parent = definition.Bones[bone].ParentIndex;
            if (parent < 0 || result[parent] == CanonicalAffine(input[parent]))
            {
                // Nothing changed this bone's effective parent. Preserve the sampled pose
                // instead of feeding inverse/product roundoff back into every frozen tick.
                // Only the already validated affine column needs exact canonicalization.
                result[bone] = CanonicalAffine(input[bone]);
            }
            else
            {
                Matrix4x4.Invert(input[parent], out var inverseParent);
                var local = CanonicalAffine(input[bone] * CanonicalAffine(inverseParent));
                result[bone] = CanonicalAffine(local * result[parent]);
            }
            int bodyIndex = drivenBodies[bone];
            if (bodyIndex < 0 || (hasDisabled && disabledBoneIndices!.Contains(bone))) continue;
            var bodyWorld = usePreFetched ? preFetchedBodyPoses[cursor++] : backend.GetBodyWorldTransform(bodyIndex);
            // Do not let affine correction conceal a corrupt backend pose.
            PhysicsMath.ValidateRigid(bodyWorld, nameof(backend));
            var physical = CanonicalAffine(definition.InverseBodyBoneOffsets[bodyIndex] * bodyWorld);
            if (definition.Bodies[bodyIndex].Mode == PhysicsBodyMode.DynamicAligned) physical.Translation = result[bone].Translation;
            result[bone] = physical;
        }
        return result;
    }

    private static Matrix4x4 CanonicalAffine(Matrix4x4 value)
    {
        value.M14 = value.M24 = value.M34 = 0; value.M44 = 1;
        return value;
    }

    private void ValidatePose(ReadOnlySpan<Matrix4x4> input)
    {
        if (input.Length != definition.Bones.Count) throw new ArgumentException("Physics pose bone count differs from the definition.", nameof(input));
        foreach (var transform in input) PhysicsMath.ValidateRigid(transform, nameof(input));
    }

    private static Matrix4x4 Interpolate(Matrix4x4 start, Matrix4x4 target, float fraction)
    {
        var rotation = Quaternion.Slerp(Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(start)),
            Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(target)), fraction);
        return Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(Vector3.Lerp(start.Translation, target.Translation, fraction));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var failures = new PhysicsCleanup.Failures();
        ReleaseSoftBindings(ref failures);
        failures.Dispose(backend);
        failures.ThrowIfFailed();
    }
}
