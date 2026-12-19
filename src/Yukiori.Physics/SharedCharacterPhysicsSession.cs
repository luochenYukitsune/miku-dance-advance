// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Yukiori.Physics;

/// <summary>One complete actor's animation-before-physics pose in actor model space.</summary>
public sealed record SharedPhysicsActorSample(Guid ActorId, Matrix4x4[] BeforePhysicsBoneWorlds)
{
    internal Matrix4x4[]? ReflectionDestination { get; init; }
    // The scene can isolate the attachment transform from IK. Direct callers supply
    // the root delta through their bone palette as before.
    internal Matrix4x4? RootAttachment { get; init; }
    internal Matrix4x4? RootFrame(Matrix4x4[] bones) => bones.Length == 0 ? null : RootAttachment ?? bones[0];
    // A stopped actor can still need live bone reflection for a display just before its last key.
    internal bool DisplayOnly { get; init; }
    public bool Frozen { get; init; }
    public IReadOnlySet<int> DisabledBoneIndices { get; init; } = new HashSet<int>();
    public CharacterBodyImpulse[] Impulses { get; init; } = [];
}

/// <summary>Owns exactly one numerical world. Membership changes preserve unrelated actors and momentum.
/// The application controls the fixed-step timeline; each Step is exactly 1/120 second for all actors.</summary>
public sealed class SharedCharacterPhysicsSession : IDisposable
{
    private readonly ICharacterPhysicsMutableBackend backend;
    private readonly Dictionary<Guid, Actor> actors = [];
    private const int MaximumRetainedPreparationEntries = 16_384;
    private readonly List<(int Slot, Vector3 Linear, Vector3 Angular)> stepCommands = [];
    private readonly List<PhysicsKinematicTargetBatchItem> stepTargets = [];
    private readonly List<PhysicsJointPullBatchItem> reflectJoints = [];
    private readonly List<int> reflectBodySlots = [];
    private readonly List<int> reflectActorReadCounts = [];
    private Matrix4x4[]? reflectWorldTransforms;
    private readonly HashSet<Guid> validationSeenActors = [];
    private int preparationBuffersInUse;
    private int reflectionBuffersInUse;
    private int validationBuffersInUse;
    private bool disposed;
    public long StepCount { get; private set; }
    public string BackendName => backend.Name;
    public IReadOnlyList<string> Diagnostics => backend.Diagnostics;
    public IReadOnlyList<Guid> ActorIds => Array.AsReadOnly(actors.Keys.ToArray());
    public bool ContainsActor(Guid actorId) => actors.ContainsKey(actorId);
    public bool IsFaulted { get; private set; }
    /// <summary>Identity-only ownership check, before a replacement factory result can initialize a world.</summary>
    public bool UsesBackend(ICharacterPhysicsBackend candidate) => ReferenceEquals(backend, candidate);

    private readonly Action<Exception>? reportCleanup;

    public SharedCharacterPhysicsSession(ICharacterPhysicsMutableBackend backend) : this(backend, null) { }

    internal SharedCharacterPhysicsSession(ICharacterPhysicsMutableBackend backend, Action<Exception>? reportCleanup)
    {
        this.reportCleanup = reportCleanup;
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        try { backend.Initialize(new([], [], []), []); }
        catch (Exception error) { PhysicsCleanup.DisposeAfterFailure(backend, error, reportCleanup); throw; }
    }

    public void AddActor(Guid actorId, CharacterPhysicsDefinition definition, Matrix4x4 placement, ReadOnlySpan<Matrix4x4> animatedBoneWorlds)
    {
        RequireHealthy(); ArgumentNullException.ThrowIfNull(definition);
        if (actors.ContainsKey(actorId)) throw new ArgumentException("Actor identity is already present.", nameof(actorId));
        PhysicsMath.ValidateRigid(placement, nameof(placement));
        if (animatedBoneWorlds.Length != definition.Bones.Count) throw new ArgumentException("Actor bone count mismatch.", nameof(animatedBoneWorlds));
        foreach (var value in animatedBoneWorlds) PhysicsMath.ValidateRigid(value, nameof(animatedBoneWorlds));
        if (definition.Joints.Any(joint => joint.Type <= 5) && backend is ICharacterPhysicsJointPullBackend pull)
            pull.ValidateJointPullSupport();
        var mapped = new ActorBackend(backend, placement, reportCleanup);
        CharacterPhysicsSession? session = null;
        try
        {
            session = new(definition, mapped, animatedBoneWorlds.ToArray());
            actors.Add(actorId, new(definition, mapped, session)
                { PreviousRootWorld = animatedBoneWorlds.Length == 0 ? null : animatedBoneWorlds[0] });
        }
        catch (Exception error)
        {
            // Native allocation/rollback failures can leave an unknown membership state. A whole
            // ResetAll is the documented recovery boundary; never continue an uncertain world.
            IsFaulted = true;
            // A failed session constructor already unwinds its mapping. Only an unregistered
            // session returned to us is still ours to close.
            PhysicsCleanup.DisposeAfterFailure(session, error);
            throw;
        }
    }

    public void RemoveActor(Guid actorId)
    {
        RequireHealthy(); var actor = Find(actorId);
        try { actor.Session.Dispose(); actors.Remove(actorId); }
        catch { IsFaulted = true; throw; }
    }
    public void ReplaceActor(Guid actorId, CharacterPhysicsDefinition definition, Matrix4x4 placement, ReadOnlySpan<Matrix4x4> animatedBoneWorlds)
    {
        RequireHealthy(); var previous = Find(actorId); var temporaryId = Guid.NewGuid();
        AddActor(temporaryId, definition, placement, animatedBoneWorlds);
        var candidate = actors[temporaryId];
        try { previous.Session.Dispose(); }
        catch
        {
            IsFaulted = true; actors.Remove(temporaryId);
            try { candidate.Session.Dispose(); } catch { }
            throw;
        }
        actors.Remove(temporaryId); actors[actorId] = candidate;
    }
    public void ResetActor(Guid actorId, ReadOnlySpan<Matrix4x4> animatedBoneWorlds)
    {
        RequireHealthy(); var actor = Find(actorId);
        if (animatedBoneWorlds.Length != actor.Definition.Bones.Count) throw new ArgumentException("Actor bone count mismatch.", nameof(animatedBoneWorlds));
        foreach (var pose in animatedBoneWorlds) PhysicsMath.ValidateRigid(pose, nameof(animatedBoneWorlds));
        try
        {
            actor.Session.Reset(animatedBoneWorlds);
            actor.PreviousRootWorld = animatedBoneWorlds.Length == 0 ? null : animatedBoneWorlds[0];
        }
        catch { IsFaulted = true; throw; }
    }
    /// <summary>Resets every actor as one recovery boundary. This is a seek, not continuity preservation.</summary>
    public void ResetAll(IReadOnlyList<SharedPhysicsActorSample> samples)
    {
        RequireAlive(); ValidateSamples(samples);
        var rebuilt = new Dictionary<Guid, Actor>();
        try
        {
            // Seek intentionally resets every solver history and is also capable of recovering from
            // a failed partial membership mutation. Abandon stale slots before disposing old views.
            backend.Initialize(new([], [], []), []);
            var abandonFailures = new PhysicsCleanup.Failures();
            foreach (var actor in actors.Values) { actor.Backend.Abandon(); abandonFailures.Dispose(actor.Session); }
            abandonFailures.ThrowIfFailed();
            foreach (var sample in samples)
            {
                var previous = actors[sample.ActorId]; var mapped = new ActorBackend(backend, previous.Backend.Placement, reportCleanup);
                var session = new CharacterPhysicsSession(previous.Definition, mapped, sample.BeforePhysicsBoneWorlds);
                rebuilt.Add(sample.ActorId, new(previous.Definition, mapped, session)
                    { PreviousRootWorld = sample.RootFrame(sample.BeforePhysicsBoneWorlds) });
                for (int body = 0; body < previous.Definition.Bodies.Count; body++)
                {
                    var config = previous.Definition.Bodies[body];
                    backend.SetBodyKinematic(mapped.Slot(body), sample.Frozen || config.Mode == PhysicsBodyMode.Kinematic
                        || config.BoneIndex >= 0 && sample.DisabledBoneIndices.Contains(config.BoneIndex));
                }
            }
            actors.Clear(); foreach (var pair in rebuilt) actors.Add(pair.Key, pair.Value);
            IsFaulted = false; StepCount = 0;
        }
        catch (Exception error)
        {
            var failures = new PhysicsCleanup.Failures(error);
            foreach (var actor in rebuilt.Values) failures.Dispose(actor.Session);
            IsFaulted = true;
            throw;
        }
    }
    public void SetGravity(Vector3 gravity) { RequireHealthy(); backend.SetGravity(gravity); }
    /// <summary>Maps actor-local anchor indices into stable owner slots. Targets and samples stay in world space.</summary>
    public ICharacterSoftBodyBinding CreateSoftBodyBinding(Guid actorId)
    { RequireHealthy(); return Find(actorId).Session.CreateSoftBodyBinding(); }
    /// <summary>Returns scene-world body transform; actor bone output remains in model space.</summary>
    public Matrix4x4 GetBodyWorldTransform(Guid actorId, int localBodyIndex)
    { RequireHealthy(); var actor = Find(actorId); return backend.GetBodyWorldTransform(actor.Backend.Slot(localBodyIndex)); }

    // A host kick is already world-space. Resolve the actor's current mapping on
    // each replay instead of persisting a backend slot or rotating momentum twice.
    internal void ApplyWorldImpulse(Guid actorId, int localBodyIndex, Vector3 linear, Vector3 angular)
    {
        RequireHealthy();
        int slot = Find(actorId).Backend.Slot(localBodyIndex);
        if (!PhysicsMath.Finite(linear) || !PhysicsMath.Finite(angular))
            throw new ArgumentException("Impulse momentum must be finite.");
        try { backend.ApplyImpulse(slot, linear, angular); }
        catch { IsFaulted = true; throw; }
    }

    // Establish the attachment baseline once the scene has completed the last pose.
    internal void SetFrozenRoot(Guid actorId, Matrix4x4 rootWorld)
    {
        RequireHealthy();
        Find(actorId).PreviousRootWorld = rootWorld;
    }

    public IReadOnlyDictionary<Guid, Matrix4x4[]> Reflect(IReadOnlyList<SharedPhysicsActorSample> samples)
    {
        RequireHealthy(); ValidateSamples(samples);
        return ReflectValidated(samples);
    }

    private IReadOnlyDictionary<Guid, Matrix4x4[]> ReflectValidated(IReadOnlyList<SharedPhysicsActorSample> samples)
    {
        try
        {
            // Reflection can apply joint-pull corrections before a later backend read fails.
            // The same recovery boundary as Step must cover this public entry point too.
            var result = new Dictionary<Guid, Matrix4x4[]>(samples.Count);
            if (backend is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true } batched)
            {
                bool reuse = Interlocked.CompareExchange(ref reflectionBuffersInUse, 1, 0) == 0;
                var joints = reuse ? reflectJoints : new List<PhysicsJointPullBatchItem>();
                var bodySlots = reuse ? reflectBodySlots : new List<int>();
                var actorReadCounts = reuse ? reflectActorReadCounts : new List<int>();
                Matrix4x4[]? rentedTransforms = null;
                try
                {
                    for (int i = 0; i < samples.Count; i++)
                    {
                        var sample = samples[i];
                        var actor = actors[sample.ActorId];
                        if (!sample.Frozen)
                        {
                            if (!sample.DisplayOnly) joints.AddRange(actor.Backend.JointPulls);
                            actor.Session.CollectReflectedBodyIndices(sample.DisabledBoneIndices, actor.Backend.BodySlots, bodySlots, out int readCount);
                            actorReadCounts.Add(readCount);
                        }
                        else
                        {
                            var slotMap = actor.Backend.BodySlots;
                            for (int b = 0; b < slotMap.Length; b++) bodySlots.Add(slotMap[b]);
                            actorReadCounts.Add(slotMap.Length);
                        }
                    }

                    int totalReads = bodySlots.Count;
                    Span<Matrix4x4> worldTransformsSpan = Span<Matrix4x4>.Empty;
                    if (totalReads > 0)
                    {
                        if (reuse)
                        {
                            if (reflectWorldTransforms is null || reflectWorldTransforms.Length < totalReads)
                                reflectWorldTransforms = new Matrix4x4[totalReads];
                            worldTransformsSpan = reflectWorldTransforms.AsSpan(0, totalReads);
                        }
                        else
                        {
                            rentedTransforms = ArrayPool<Matrix4x4>.Shared.Rent(totalReads);
                            worldTransformsSpan = rentedTransforms.AsSpan(0, totalReads);
                        }
                    }

                    batched.CorrectJointsAndGetBodyTransforms(CollectionsMarshal.AsSpan(joints), CollectionsMarshal.AsSpan(bodySlots), worldTransformsSpan);

                    int offset = 0;
                    for (int i = 0; i < samples.Count; i++)
                    {
                        var sample = samples[i];
                        var actor = actors[sample.ActorId];
                        int count = actorReadCounts[i];
                        var slice = worldTransformsSpan.Slice(offset, count);
                        offset += count;
                        actor.Backend.ConvertWorldTransformsInPlace(slice);
                        var reflected = actor.Session.ReflectValidatedSharedPose(sample.BeforePhysicsBoneWorlds,
                            sample.DisabledBoneIndices, sample.Frozen, slice, sample.ReflectionDestination);
                        result.Add(sample.ActorId, reflected);
                        if (!sample.DisplayOnly) actor.PreviousRootWorld = sample.RootFrame(reflected);
                    }
                    return result;
                }
                finally
                {
                    if (rentedTransforms is not null)
                        ArrayPool<Matrix4x4>.Shared.Return(rentedTransforms, clearArray: true);
                    if (reuse)
                    {
                        joints.Clear();
                        bodySlots.Clear();
                        actorReadCounts.Clear();
                        if (joints.Capacity > MaximumRetainedPreparationEntries) joints.Capacity = 0;
                        if (bodySlots.Capacity > MaximumRetainedPreparationEntries) bodySlots.Capacity = 0;
                        if (actorReadCounts.Capacity > MaximumRetainedPreparationEntries) actorReadCounts.Capacity = 0;
                        if (reflectWorldTransforms is { Length: > MaximumRetainedPreparationEntries })
                            reflectWorldTransforms = null;
                        else if (reflectWorldTransforms is not null)
                            Array.Clear(reflectWorldTransforms);
                        Volatile.Write(ref reflectionBuffersInUse, 0);
                    }
                }
            }

            for (int i = 0; i < samples.Count; i++)
            {
                var sample = samples[i];
                var actor = actors[sample.ActorId];
                if (!sample.DisplayOnly && !sample.Frozen && backend is ICharacterPhysicsJointPullBackend pull)
                {
                    // A scalar callback can reset this actor and replace its mapped owner slots.
                    for (int j = 0; j < actor.Backend.JointPulls.Length; j++)
                    {
                        var joint = actor.Backend.JointPulls[j];
                        pull.CorrectJointOverextension(joint.BodyA, joint.BodyB, joint.MaximumDistance);
                    }
                }
                var reflected = actor.Session.ReflectValidatedSharedPose(sample.BeforePhysicsBoneWorlds,
                    sample.DisabledBoneIndices, sample.Frozen, sample.ReflectionDestination);
                result.Add(sample.ActorId, reflected);
                if (!sample.DisplayOnly) actor.PreviousRootWorld = sample.RootFrame(reflected);
            }
            return result;
        }
        catch { IsFaulted = true; throw; }
    }

    public IReadOnlyDictionary<Guid, Matrix4x4[]> Step(IReadOnlyList<SharedPhysicsActorSample> samples)
    {
        RequireHealthy(); ValidateSamples(samples);
        // Custom backends may call Step again while reading or consuming the prepared work.
        // An overlapping call keeps its own lists; this lease does not synchronize the solver.
        bool reuse = Interlocked.CompareExchange(ref preparationBuffersInUse, 1, 0) == 0;
        var commands = reuse ? stepCommands : new List<(int Slot, Vector3 Linear, Vector3 Angular)>();
        var targets = reuse ? stepTargets : new List<PhysicsKinematicTargetBatchItem>();
        try { return StepPrepared(samples, commands, targets); }
        finally
        {
            if (reuse)
            {
                // Entries contain only value types. Clear the count after success and preflight
                // failure alike, and drop unusually large arrays without copying them to shrink.
                commands.Clear(); targets.Clear();
                if (commands.Capacity > MaximumRetainedPreparationEntries) commands.Capacity = 0;
                if (targets.Capacity > MaximumRetainedPreparationEntries) targets.Capacity = 0;
                Volatile.Write(ref preparationBuffersInUse, 0);
            }
        }
    }

    private IReadOnlyDictionary<Guid, Matrix4x4[]> StepPrepared(IReadOnlyList<SharedPhysicsActorSample> samples,
        List<(int Slot, Vector3 Linear, Vector3 Angular)> commands,
        List<PhysicsKinematicTargetBatchItem> targets)
    {
        // Resolve local impulse orientation and every target before mutating any actor.
        for (int s = 0; s < samples.Count; s++)
        {
            var sample = samples[s];
            var actor = actors[sample.ActorId]; var definition = actor.Definition;
            for (int i = 0; i < definition.Bodies.Count; i++)
            {
                var body = definition.Bodies[i];
                bool disabled = body.BoneIndex >= 0 && sample.DisabledBoneIndices.Count > 0 && sample.DisabledBoneIndices.Contains(body.BoneIndex);
                int bone = body.BoneIndex >= 0 ? body.BoneIndex : definition.Bones.Count == 0 ? -1 : 0;
                var target = bone < 0 ? definition.BodyRestWorldTransforms[i] : definition.BodyBoneOffsets[i] * sample.BeforePhysicsBoneWorlds[bone];
                target = Affine(target * actor.Backend.Placement);
                if (sample.Frozen && body.BoneIndex < 0 && body.Mode != PhysicsBodyMode.Kinematic)
                {
                    // An unbound dynamic collider has no reflected bone from which its final pose
                    // can be reconstructed. Freeze the simulated pose, applying only a moving root
                    // attachment's delta; returning to its authored rest transform would teleport it.
                    target = backend.GetBodyWorldTransform(actor.Backend.Slot(i));
                    if (sample.RootFrame(sample.BeforePhysicsBoneWorlds) is { } root && actor.PreviousRootWorld is { } previousRoot
                        && Affine(previousRoot) != Affine(root))
                    {
                        Matrix4x4.Invert(actor.Backend.Placement, out var inversePlacement);
                        Matrix4x4.Invert(previousRoot, out var inverseRoot);
                        target = Affine(target * inversePlacement * inverseRoot * root * actor.Backend.Placement);
                    }
                }
                PhysicsMath.ValidateRigid(target, nameof(samples));
                targets.Add(new PhysicsKinematicTargetBatchItem(actor.Backend.Slot(i), sample.Frozen || disabled || body.Mode == PhysicsBodyMode.Kinematic, target));
            }
            var sampleImpulses = sample.Impulses;
            for (int j = 0; j < sampleImpulses.Length; j++)
            {
                var impulse = sampleImpulses[j];
                var body = definition.Bodies[impulse.BodyIndex];
                if (sample.Frozen || body.Mode == PhysicsBodyMode.Kinematic || body.Mass == 0 || (body.BoneIndex >= 0 && sample.DisabledBoneIndices.Count > 0 && sample.DisabledBoneIndices.Contains(body.BoneIndex))) continue;
                var rotation = impulse.Local ? backend.GetBodyWorldTransform(actor.Backend.Slot(impulse.BodyIndex)) : actor.Backend.Placement;
                var linear = Vector3.TransformNormal(impulse.Linear, rotation); var angular = Vector3.TransformNormal(impulse.Angular, rotation);
                if (!PhysicsMath.Finite(linear) || !PhysicsMath.Finite(angular)) throw new ArgumentException("Impulse conversion overflowed.", nameof(samples));
                commands.Add((actor.Backend.Slot(impulse.BodyIndex), linear, angular));
            }
        }
        try
        {
            if (backend is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true } batched)
            {
                batched.ApplyKinematicTargetsBatch(CollectionsMarshal.AsSpan(targets), (float)CharacterPhysicsSession.FixedStepSeconds);
            }
            else
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    backend.SetBodyKinematic(target.BodyIndex, target.Kinematic);
                    if (target.Kinematic) backend.SetKinematicTarget(target.BodyIndex, target.WorldTransform, (float)CharacterPhysicsSession.FixedStepSeconds);
                }
            }
            for (int i = 0; i < commands.Count; i++)
            {
                var command = commands[i];
                backend.ApplyImpulse(command.Slot, command.Linear, command.Angular);
            }
            backend.Step((float)CharacterPhysicsSession.FixedStepSeconds); StepCount++;
            return ReflectValidated(samples);
        }
        catch { IsFaulted = true; throw; }
    }

    private void ValidateSamples(IReadOnlyList<SharedPhysicsActorSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count != actors.Count)
            throw new ArgumentException("A shared step requires exactly one sample for every actor.", nameof(samples));

        bool reuse = Interlocked.CompareExchange(ref validationBuffersInUse, 1, 0) == 0;
        var seenActors = reuse ? validationSeenActors : new HashSet<Guid>(samples.Count);
        int maxSeen = 0;
        try
        {
            for (int i = 0; i < samples.Count; i++)
            {
                var sample = samples[i];
                if (sample is null || !seenActors.Add(sample.ActorId))
                    throw new ArgumentException("A shared step requires exactly one sample for every actor.", nameof(samples));
            }
            maxSeen = seenActors.Count;
        }
        finally
        {
            seenActors.Clear();
            if (reuse)
            {
                if (maxSeen > MaximumRetainedPreparationEntries) seenActors.TrimExcess();
                Volatile.Write(ref validationBuffersInUse, 0);
            }
        }

        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var actor = Find(sample.ActorId);
            ArgumentNullException.ThrowIfNull(sample.BeforePhysicsBoneWorlds); ArgumentNullException.ThrowIfNull(sample.DisabledBoneIndices); ArgumentNullException.ThrowIfNull(sample.Impulses);
            if (sample.BeforePhysicsBoneWorlds.Length != actor.Definition.Bones.Count)
                throw new ArgumentException("Actor sample has invalid bones.", nameof(samples));
            if (sample.DisabledBoneIndices.Count > 0)
            {
                if (sample.DisabledBoneIndices is HashSet<int> disabledSet)
                {
                    foreach (int bone in disabledSet)
                        if ((uint)bone >= (uint)actor.Definition.Bones.Count)
                            throw new ArgumentException("Actor sample has invalid bones.", nameof(samples));
                }
                else
                {
                    foreach (int bone in sample.DisabledBoneIndices)
                        if ((uint)bone >= (uint)actor.Definition.Bones.Count)
                            throw new ArgumentException("Actor sample has invalid bones.", nameof(samples));
                }
            }
            for (int bone = 0; bone < sample.BeforePhysicsBoneWorlds.Length; bone++)
            {
                var pose = sample.BeforePhysicsBoneWorlds[bone];
                try { PhysicsMath.ValidateRigid(pose, nameof(samples)); }
                catch (ArgumentException error)
                {
                    // Observe the exact rejected sample before stack unwinding discards it.
                    // These bounded values do not retain the actor, solver, or sample array.
                    try
                    {
                        error.Data["Physics.ActorId"] = sample.ActorId;
                        error.Data["Physics.BoneIndex"] = bone;
                        error.Data["Physics.Frozen"] = sample.Frozen;
                        error.Data["Physics.CompletedWorldSteps"] = StepCount;
                        error.Data["Physics.Backend"] = BackendName;
                        error.Data["Physics.RejectedBoneWorld"] = pose;
                        error.Data["Physics.RejectedMatrixSpace"] = "actor-model row-vector";
                    }
                    catch { }
                    throw;
                }
            }
            var impulses = sample.Impulses;
            for (int j = 0; j < impulses.Length; j++)
            {
                var impulse = impulses[j];
                if ((uint)impulse.BodyIndex >= (uint)actor.Definition.Bodies.Count || !PhysicsMath.Finite(impulse.Linear) || !PhysicsMath.Finite(impulse.Angular))
                    throw new ArgumentException("Actor impulses require valid body indices and finite momentum.", nameof(samples));
            }
        }
    }
    private Actor Find(Guid id) => actors.TryGetValue(id, out var actor) ? actor : throw new ArgumentException("Unknown physics actor.", nameof(id));
    private sealed record Actor(CharacterPhysicsDefinition Definition, ActorBackend Backend, CharacterPhysicsSession Session)
    { public Matrix4x4? PreviousRootWorld { get; set; } }
    private static Matrix4x4 Affine(Matrix4x4 value) { value.M14 = value.M24 = value.M34 = 0; value.M44 = 1; return value; }
    private void RequireAlive() => ObjectDisposedException.ThrowIf(disposed, this);
    private void RequireHealthy() { RequireAlive(); if (IsFaulted) throw new InvalidOperationException("Shared world failed; reset all actors before continuing."); }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        var failures = new PhysicsCleanup.Failures();
        // Each mapping reports its own failed operations. Propagate, but do not report them twice.
        foreach (var actor in actors.Values) failures.Dispose(actor.Session);
        actors.Clear();
        failures.Dispose(backend, reportCleanup);
        failures.ThrowIfFailed();
    }

    private sealed class ActorBackend(ICharacterPhysicsMutableBackend owner, Matrix4x4 placement, Action<Exception>? reportCleanup) : ICharacterPhysicsBackend, ICharacterImpulseBackend, ICharacterSoftBodyProvider, ICharacterPhysicsJointPullBackend
    {
        private readonly record struct JointSlot(int Handle, int BodyA, int BodyB);
        private int[] bodySlots = [];
        private JointSlot[] jointSlots = [];
        private readonly List<ICharacterSoftBodyBinding> bindings = [];
        private bool released;
        public Matrix4x4 Placement { get; } = placement;
        private readonly Matrix4x4 inversePlacement = Matrix4x4.Invert(placement, out var inverse) ? inverse : throw new ArgumentException("Invalid placement.");
        public string Name => owner.Name;
        public IReadOnlyList<string> Diagnostics => owner.Diagnostics;
        public ReadOnlySpan<int> BodySlots => bodySlots;
        public PhysicsJointPullBatchItem[] JointPulls { get; private set; } = [];
        public int Slot(int localIndex) => (uint)localIndex < (uint)bodySlots.Length ? bodySlots[localIndex] : throw new ArgumentOutOfRangeException(nameof(localIndex));
        public void ConvertWorldTransformsInPlace(Span<Matrix4x4> transforms)
        {
            for (int i = 0; i < transforms.Length; i++)
            {
                var world = transforms[i];
                PhysicsMath.ValidateRigid(world, nameof(owner));
                transforms[i] = Affine(world * inversePlacement);
            }
        }
        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> slots)
        {
            ObjectDisposedException.ThrowIf(released, this);
            if (owner is not ICharacterSoftBodyProvider provider)
                throw new NotSupportedException($"Physics backend '{owner.Name}' does not provide a coupled rigid-soft world.");
            var binding = provider.CreateSoftBodyBinding(slots.Select(Slot).ToArray());
            bindings.Add(binding); return binding;
        }
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> transforms)
        {
            ObjectDisposedException.ThrowIf(released, this);
            var bodies = new int[definition.Bodies.Count];
            var joints = new JointSlot[definition.Joints.Count];
            int bodyCount = 0, jointCount = 0;
            PhysicsJointDefinition? pending = null;
            var pulls = owner is ICharacterPhysicsJointPullBackend ? new List<PhysicsJointPullBatchItem>() : null;
            try
            {
                for (; bodyCount < bodies.Length; bodyCount++)
                    bodies[bodyCount] = owner.AddBody(definition.Bodies[bodyCount], Affine(transforms[bodyCount] * Placement));
                for (int i = 0; i < joints.Length; i++)
                {
                    var local = definition.Joints[i];
                    var joint = local with { BodyA = bodies[local.BodyA], BodyB = bodies[local.BodyB] };
                    pending = joint;
                    int handle = owner.AddJoint(joint, definition.JointLocalFramesA[i], definition.JointLocalFramesB[i]);
                    joints[jointCount++] = new(handle, joint.BodyA, joint.BodyB);
                    pending = null;
                    if (joint.Type <= 5) pulls?.Add(new(joint.BodyA, joint.BodyB, definition.JointMaximumDistances[i]));
                }
                var nextPulls = pulls?.ToArray() ?? [];
                ReleaseCurrent();
                bodySlots = bodies;
                jointSlots = joints;
                JointPulls = nextPulls;
            }
            catch (Exception error)
            {
                var failures = new PhysicsCleanup.Failures(error);
                ReleaseSlots(bodies.AsSpan(0, bodyCount), joints.AsSpan(0, jointCount), ref failures, rollback: true, pending);
                throw;
            }
        }

        private void ReleaseCurrent()
        {
            var failures = new PhysicsCleanup.Failures();
            foreach (var binding in bindings) failures.Dispose(binding, reportCleanup);
            bindings.Clear();
            ReleaseSlots(bodySlots, jointSlots, ref failures, rollback: false);
            bodySlots = [];
            jointSlots = [];
            JointPulls = [];
            failures.ThrowIfFailed();
        }

        private void ReleaseSlots(ReadOnlySpan<int> bodies, ReadOnlySpan<JointSlot> joints,
            ref PhysicsCleanup.Failures failures, bool rollback, PhysicsJointDefinition? pending = null)
        {
            // A throwing add/remove may already have changed the solver. Leave uncertain endpoints
            // to whole-world disposal, never guessing a handle or retrying a removal.
            HashSet<int>? protectedBodies = pending is null ? null : [pending.BodyA, pending.BodyB];
            for (int i = 0; i < joints.Length; i++)
            {
                var joint = joints[rollback ? joints.Length - 1 - i : i];
                try { owner.RemoveJoint(joint.Handle); }
                catch (Exception error)
                {
                    failures.Record(error, reportCleanup);
                    protectedBodies ??= [];
                    protectedBodies.Add(joint.BodyA);
                    protectedBodies.Add(joint.BodyB);
                }
            }
            for (int i = 0; i < bodies.Length; i++)
            {
                int body = bodies[rollback ? bodies.Length - 1 - i : i];
                if (protectedBodies?.Contains(body) == true) continue;
                try { owner.RemoveBody(body); }
                catch (Exception error) { failures.Record(error, reportCleanup); }
            }
        }
        public void SetKinematicTarget(int index, Matrix4x4 transform, float seconds) => owner.SetKinematicTarget(Slot(index), Affine(transform * Placement), seconds);
        public Matrix4x4 GetBodyWorldTransform(int index)
        {
            var world = owner.GetBodyWorldTransform(Slot(index));
            // Canonicalization may remove affine roundoff after placement conversion, but must
            // never turn a corrupt solver matrix into a valid model-space rigid pose.
            PhysicsMath.ValidateRigid(world, nameof(owner));
            return Affine(world * inversePlacement);
        }
        public void ApplyImpulse(int index, Vector3 linear, Vector3 angular) => owner.ApplyImpulse(Slot(index), Vector3.TransformNormal(linear, Placement), Vector3.TransformNormal(angular, Placement));
        public void CorrectJointOverextension(int bodyA, int bodyB, float maximumDistance)
        {
            if (owner is ICharacterPhysicsJointPullBackend pull)
                pull.CorrectJointOverextension(Slot(bodyA), Slot(bodyB), maximumDistance);
        }
        public void ValidateJointPullSupport()
        {
            if (owner is ICharacterPhysicsJointPullBackend pull) pull.ValidateJointPullSupport();
        }
        public void Step(float seconds) => throw new InvalidOperationException("Shared actors must be stepped together by their world owner.");
        public void Dispose()
        {
            if (released) return; released = true;
            ReleaseCurrent();
        }
        public void Abandon() { released = true; bodySlots = []; jointSlots = []; JointPulls = []; }
    }
}
