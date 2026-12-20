// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// Phase ordering also references babylon-mmd (MIT), mmdRuntime.ts beforePhysics/afterPhysics,
// commit ccb750db2998ed1067017eaf67f3fc987cfba6f8. The fixed clock and frozen-actor contract are project-specific.
using System.Numerics;
using System.Runtime.ExceptionServices;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    private readonly Func<ICharacterPhysicsMutableBackend>? sharedPhysicsFactory;
    private readonly Vector3? sharedWorldGravity;
    private SharedCharacterPhysicsSession? sharedWorld;
    private double sharedAccumulator, sharedSampleFrame;
    public bool UsesSharedPhysicsWorld => sharedPhysicsFactory is not null && sharedWorld is not null;
    public long SharedPhysicsStepCount => UsesSharedPhysicsWorld ? sharedWorld!.StepCount : 0;
    private CharacterAnimationController.SharedPhysicsStatus? sharedStatus;
    private readonly Dictionary<Guid, SharedCharacterPhysicsSession> controlledWorlds = [];
    private readonly List<CharacterAnimationController.SharedPhysicsStatus> controlledStatuses = [];
    private sealed record CachedControlParents(SceneOutsideParentBinding[] StaticBindings, SceneOutsideParentBinding[] Combined);
    private CachedControlParents?[]? controlParentsByInterval;
    private Vector3? currentControlGravity;

    // Seeking evaluates the latest mapping in either direction, without replaying past edits.
    private sealed record ActorClock(double SceneFrame, double LocalFrame, double Speed, LoopRange? Loop = null)
    {
        public double At(double frame) => Loop is { } range
            ? range.Sample(frame, this)
            : Math.FusedMultiplyAdd(frame - SceneFrame, Speed, LocalFrame);
    }

    private readonly record struct LoopRange(double Start, double End)
    {
        public double Sample(double frame, ActorClock anchor)
        {
            if (anchor.Speed == 0 || frame == anchor.SceneFrame) return anchor.LocalFrame;

            // Reduce before rounding. Even a finite speed can overflow a double product,
            // and rounding a point just inside the end to the seam would select the wrong pose.
            const int scale = -FrameRemainder.UnitExponent;
            BigInteger start = FrameRemainder.Units(Start);
            BigInteger period = (FrameRemainder.Units(End) - start) << scale;
            BigInteger delta = FrameRemainder.Units(frame) - FrameRemainder.Units(anchor.SceneFrame);
            BigInteger offset = ((FrameRemainder.Units(anchor.LocalFrame) - start) << scale)
                + delta * FrameRemainder.Units(anchor.Speed);
            BigInteger phase = offset % period;
            if (phase.Sign < 0) phase += period;
            double local = FrameRemainder.Round((start << scale) + phase, scale);
            return local == End ? Math.BitDecrement(End) : local;
        }
    }

    private bool HasIndependentActorClocks => entries.Length == 2 && (entries[0].Clock is not null || entries[1].Clock is not null);

    private void RequireMutableSceneStructure()
    {
        RequireAlive();
        if (HasIndependentActorClocks)
            throw new InvalidOperationException("Clear independent clocks before changing bindings or outside parents.");
        if (HasControlTracks)
            throw new InvalidOperationException("Edit PMM-bound motions and parent tracks through SceneProjectSession.Edit so controls, authored motion and solver candidates commit together.");
    }

    // Pause holds authored input only. The body stays dynamic, and the shared solver
    // still steps. Test the unclamped time so holding a last pose cannot repeat a push.
    private bool ShouldApplySharedImpulses(Entry entry, BoundaryClock boundary)
    {
        if (entry.Clock is not { } clock) return ShouldApplyMotionImpulses(entry.Controller!, boundary.Frame);
        if (!boundary.Step || clock.Speed == 0) return false;
        if (clock.Loop is not null) return true;
        double local = clock.At(boundary.Frame);
        return local >= 0 && ShouldApplyMotionImpulses(entry.Controller!, local);
    }

    private void EvaluateRealtimeBoundary(Entry entry, RealtimeBoundary tick, bool suppliesParent)
    {
        var controller = entry.Controller!;
        var motion = entry.Motion!;
        controller.EvaluateRealtimeBoundary(tick, motion.IkEnabled, motion.MorphsEnabled, suppliesParent,
            applyImpulses: tick.Step && ShouldApplyMotionImpulses(controller, tick.Frame));
    }

    private void AdvanceRealtimeAttachments(Entry[] source, double frame, double elapsed, CancellationToken token)
    {
        // An attached graph is always rebuilt together. Each solver charges the same interval once.
        // Finish the parent at each tick before resolving the child's effective outside parents.
        var topology = GetSharedBoundaryTopology(source, outsideBindings);
        RealtimeAdvance? clock = null;
        foreach (var entry in source)
        {
            if (entry.Backend is null) continue;
            var timing = entry.Controller!.BeginRealtimeAdvance(CurrentFrame, elapsed);
            clock ??= timing;
            if (clock != timing) throw new InvalidOperationException("Attached physics clocks must start at the same boundary.");
        }
        var plan = clock!.Value;
        var ticks = plan.Boundaries(frame, elapsed, stackalloc RealtimeBoundary[plan.Steps + 1]);
        foreach (var tick in ticks)
        {
            foreach (int index in topology.TopologicalOrder)
            {
                token.ThrowIfCancellationRequested();
                var entry = source[index];
                if (entry.Controller is not { } controller) continue;
                var motion = entry.Motion!;
                bool suppliesParent = topology.ParentObjectIds.Contains(entry.Object.Id);
                if (!tick.Display && entry.Backend is null && !controller.SoftBodiesEnabled && !suppliesParent) continue;
                try
                {
                    var parents = BuildBoundaryOutsideParents(source, entry, topology.BindingsByIndex[index],
                        topology.ParentActorIndicesByBinding[index], [], (parent, _) => source[parent].Controller!.BoneWorldMatrices);
                    if (parents is not null) controller.SetOutsideParents(parents);
                    if (entry.Backend is not null)
                        EvaluateRealtimeBoundary(entry, tick, suppliesParent);
                    else
                    {
                        // The solver origin can round past the source limit even for a valid display time.
                        double localFrame = Math.Min(tick.Frame, controller.DurationFrames);
                        if (!tick.Display && !controller.SoftBodiesEnabled)
                            controller.SampleRigidInitializationBoneWorlds(localFrame, motion.IkEnabled, motion.MorphsEnabled);
                        else
                            controller.Advance(localFrame, tick.SoftElapsed, motion.IkEnabled, motion.MorphsEnabled);
                    }
                    if (tick.Display && LocalFrameIfPoseChanged(entry, controller.CurrentSample) is { } local)
                        source[index] = entry with { LocalFrame = local };
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { throw new SceneActorAnimationException(entry.Object.Id, "advance", error); }
            }
        }
    }

    // Candidates must reject a factory alias before initializing or disposing any live solver.
    private bool UsesPhysicsBackend(ICharacterPhysicsBackend backend)
        => entries.Any(e => ReferenceEquals(e.Backend, backend)) || sharedWorld?.UsesBackend(backend) == true
            || controlledWorlds.Values.Any(world => world.UsesBackend(backend));

    private SceneOutsideParentBinding[] ControlParents(double frame)
    {
        if (controlTracks is null) return outsideBindings;
        int interval = controlTracks.ParentIntervalIndexAt(frame);
        var cache = EnsureControlParentsCache();
        var entry = Volatile.Read(ref cache[interval]);
        if (entry is not null && ReferenceEquals(entry.StaticBindings, outsideBindings))
            return entry.Combined;
        var computed = BuildControlParents(interval, outsideBindings);
        var next = new CachedControlParents(outsideBindings, computed);
        var raced = Interlocked.CompareExchange(ref cache[interval], next, entry);
        return raced is not null && ReferenceEquals(raced.StaticBindings, outsideBindings) ? raced.Combined : computed;
    }

    private CachedControlParents?[] EnsureControlParentsCache()
    {
        var cache = Volatile.Read(ref controlParentsByInterval);
        if (cache is not null) return cache;
        var created = new CachedControlParents?[controlTracks!.ParentIntervalCount];
        return Interlocked.CompareExchange(ref controlParentsByInterval, created, null) ?? created;
    }

    private SceneOutsideParentBinding[] BuildControlParents(int interval, SceneOutsideParentBinding[] staticBindings)
    {
        var dynamic = controlTracks!.OutsideParentsArrayAtInterval(interval);
        var ground = controlTracks.GroundOutsideParentsAtInterval(interval);
        SceneOutsideParentBinding[] result;
        if (staticBindings.Length == 0)
            result = dynamic;
        else if (dynamic.Length == 0)
            result = staticBindings;
        else
        {
            result = new SceneOutsideParentBinding[staticBindings.Length + dynamic.Length];
            staticBindings.CopyTo(result, 0);
            dynamic.CopyTo(result, staticBindings.Length);
        }
        if (staticBindings.Length > 0)
        {
            var subjects = new HashSet<(Guid ObjectId, int BoneIndex)>(result.Length + ground.Count);
            for (int i = 0; i < result.Length; i++)
                if (!subjects.Add((result[i].ObjectId, result[i].BoneIndex)))
                    throw new InvalidDataException("Static and PMM outside-parent tracks cannot author the same active subject.");
            for (int i = 0; i < ground.Count; i++)
                if (!subjects.Add((ground[i].ObjectId, ground[i].BoneIndex)))
                    throw new InvalidDataException("Static and PMM outside-parent tracks cannot author the same active subject.");
        }
        return result;
    }

    private ScenePmmGroundOutsideParent[] ControlGroundParents(Guid id, double frame)
        => controlTracks is null ? [] : controlTracks.GroundParentsForActorAtInterval(id, controlTracks.ParentIntervalIndexAt(frame));

    private IReadOnlyDictionary<int, OutsideParentTrackWindow>? ControlTrackWindows(Guid id, double frame)
        => controlTracks is null ? null : controlTracks.TrackWindowsForActorAtInterval(id, controlTracks.ParentIntervalIndexAt(frame));

    private static Matrix4x4 GroundOutsideParentTransform(PmxModel model, int boneIndex, Matrix4x4 inverseObjectWorld)
        => AffineProduct(Matrix4x4.CreateTranslation(model.Bones[boneIndex].Position) * inverseObjectWorld);

    private static Dictionary<int, Matrix4x4>? CombineWithGroundParents(RuntimeSceneObject item, PmxModel model,
        IReadOnlyDictionary<int, Matrix4x4>? parents, IReadOnlyList<ScenePmmGroundOutsideParent> groundParents)
    {
        if (groundParents.Count == 0) return parents is null ? null : new Dictionary<int, Matrix4x4>(parents);
        Matrix4x4.Invert(item.World, out var inverseWorld);
        var combined = parents is null ? new Dictionary<int, Matrix4x4>(groundParents.Count) : new Dictionary<int, Matrix4x4>(parents);
        for (int i = 0; i < groundParents.Count; i++)
            combined[groundParents[i].BoneIndex] = GroundOutsideParentTransform(model, groundParents[i].BoneIndex, inverseWorld);
        return combined;
    }

    private IReadOnlySet<int> ControlDisabled(Guid id, double frame)
        => controlTracks is null ? EmptyDisabledBones
            : controlTracks.DisabledBoneSetForActorAtInterval(id, controlTracks.DisabledIntervalIndexAt(frame)) ?? EmptyDisabledBones;

    private void ValidateControls(Entry[] source)
    {
        if (controlTracks is null) return;
        if (source.Any(e => e.Motion is null)) throw new InvalidDataException("PMM controls require an explicitly bound motion and skeleton for every actor.");
        controlTracks.ValidateActors(source.ToDictionary(e => e.Object.Id, e => e.Motion!.Model));
        int lastInterval = -1;
        foreach (int frame in controlTracks.BoundaryFrames)
        {
            int interval = controlTracks.ParentIntervalIndexAt(frame);
            if (interval == lastInterval) continue;
            lastInterval = interval;
            _ = ValidateOutsideParents(ControlParents(frame), source);
        }
    }

    private SharedCharacterPhysicsSession? CreateSessionWorlds(Entry[] source, double frame)
    {
        if (controlTracks is null) return sharedPhysicsFactory is null ? null : CreateSharedWorld(source, frame);
        _ = controlTracks.ResetGravity(frame);
        if (sharedPhysicsFactory is not null) return CreateSharedWorld(source, frame);
        var allocated = new HashSet<ICharacterPhysicsBackend>(ReferenceEqualityComparer.Instance);
        try
        {
            for (int i = 0; i < source.Length; i++)
            {
                var entry = source[i];
                if (entry.Motion is not { PhysicsEnabled: true } || entry.Controller is not { } controller
                    || !(controller.SupportsPhysics || coupledSoftBodies && controller.SupportsSoftBodies)) continue;
                var backend = physicsFactory(RequireEditorObject(entry.EditorObject)) ?? throw new InvalidOperationException("PMM control physics factory returned no backend.");
                if (!allocated.Add(backend)) throw new InvalidOperationException("Independent PMM control actors require distinct backend instances.");
                if (backend is not ICharacterPhysicsMutableBackend mutable)
                {
                    var unsupported = new NotSupportedException("PMM dynamic controls require an incremental mutable physics backend.");
                    PhysicsCleanup.DisposeAfterFailure(backend, unsupported, reportWorldCleanup);
                    throw unsupported;
                }
                var actor = new[] { entry };
                var world = CreateSharedWorld(actor, frame, mutable);
                controlledWorlds.Add(entry.Object.Id, world); controlledStatuses.Add(sharedStatus!); source[i] = actor[0];
            }
            sharedStatus = new("Independent PMM control worlds", []);
            sharedAccumulator = 0; sharedSampleFrame = frame;
            return controlledWorlds.Values.FirstOrDefault();
        }
        catch (Exception error)
        {
            var failures = new PhysicsCleanup.Failures(error);
            DisposeSessionWorlds(ref failures);
            throw;
        }
    }

    private SharedCharacterPhysicsSession? ActorWorld(Entry entry, SharedCharacterPhysicsSession? fallback)
        => HasControlTracks && sharedPhysicsFactory is null ? controlledWorlds.GetValueOrDefault(entry.Object.Id) : fallback;

    private void ApplyControlGravity(Entry[] source, double frame, bool reset, bool step)
    {
        if (controlTracks is null) return;
        Vector3 gravity = reset
            ? controlTracks.ResetGravity(frame)
            : controlTracks.AdvanceGravity(frame, step ? CharacterPhysicsSession.FixedStepSeconds : 0);
        SetControlGravity(source, gravity);
    }

    private void SetControlGravity(Entry[] source, Vector3 gravity)
    {
        currentControlGravity = gravity;
        for (int i = 0; i < source.Length; i++)
        {
            var entry = source[i];
            if (entry.Controller?.SoftBodiesEnabled != true) continue;
            Matrix4x4.Invert(entry.Object.World, out var inverse);
            entry.Controller.SetSoftBodyGravity(Vector3.TransformNormal(gravity, inverse));
        }
    }

    private void DisposeSessionWorlds()
    {
        var failures = new PhysicsCleanup.Failures();
        DisposeSessionWorlds(ref failures);
        failures.ThrowIfFailed();
    }

    private void DisposeSessionWorlds(ref PhysicsCleanup.Failures failures)
    {
        var shared = sharedWorld;
        var worlds = controlledWorlds.Count == 0 ? null : controlledWorlds.Values.ToArray();
        controlledWorlds.Clear(); controlledStatuses.Clear(); sharedWorld = null;
        // Each SharedCharacterPhysicsSession already reports its own backend cleanup failures;
        // do not pass reportWorldCleanup again or SharedReplay/RealtimeRoster will log duplicates.
        if (worlds is null) failures.Dispose(shared);
        else foreach (var world in worlds) failures.Dispose(world);
    }
    // Encapsulates deferred preview leaf state so every transition (working, commit, clear) goes through one owner.
    private sealed class PreviewLeafState
    {
        private Dictionary<Guid, double> pending = [];
        private Dictionary<Guid, double>? working;

        public bool HasPending => pending.Count > 0;
        public int PendingCount => pending.Count;
        public bool IsWorking => working is not null;
        public bool HasWorkingPending => working is { Count: > 0 };
        public IReadOnlyDictionary<Guid, double> Pending => pending;

        public bool TryGetPending(Guid objectId, out double frame) => pending.TryGetValue(objectId, out frame);

        public WorkingScope BeginWorking()
        {
            if (working is not null)
                throw new InvalidOperationException("Preview leaf working scope is already active.");
            working = new(pending);
            return new(this, working);
        }

        public void SetWorking(Guid objectId, double frame)
        {
            if (working is not null) working[objectId] = frame;
        }

        public void RemoveWorking(Guid objectId) => working?.Remove(objectId);

        public void CommitWorking()
        {
            if (working is not null)
            {
                pending = working;
                working = null;
            }
        }

        public void Clear()
        {
            pending.Clear();
            working = null;
        }

        public readonly struct WorkingScope(PreviewLeafState owner, Dictionary<Guid, double> working) : IDisposable
        {
            public void Dispose()
            {
                if (ReferenceEquals(owner.working, working))
                    owner.working = null;
            }
        }
    }

    // Only leaves skipped at a successful preview boundary are recorded. A later boundary
    // replaces their clock, so repeated unpublished advances never build a backlog.
    private readonly PreviewLeafState previewLeaves = new();
    // Per-session observation seam for deterministic scheduler tests; never set by production.
    private Action<Guid>? PreviewLeafObserverForTesting = null;

    private const string ParallelPreviewSwitch = "Yukiori.Application.ExperimentalParallelPreviewLeaves";
    private const string ParallelPreviewDegree = "Yukiori.Application.ExperimentalParallelPreviewLeaves.Degree";
    private const string PhysicalPreviewSwitch = "Yukiori.Application.ExperimentalPhysicalPreviewLeaves";
    private static readonly HashSet<Guid> EmptyGuidSet = new();
    private static readonly IReadOnlySet<int> EmptyDisabledBones = new HashSet<int>();

    // Arrays and exact List<T> instances have known read behavior. In particular, an arbitrary
    // IReadOnlyList (including a read-only wrapper over user code) may run side effects on read.
    private static bool StandardList<T>(IReadOnlyList<T>? list)
        => list is T[] || list?.GetType() == typeof(List<T>);

    private static bool StandardPreviewModel(PmxModel model)
    {
        if (!StandardList(model.SoftBodies) || !StandardList(model.Bones)
            || !StandardList(model.Morphs) || !StandardList(model.Materials)) return false;
        // Rig and morph adapters snapshot these definitions at construction. Check them as well
        // so unknown collections retain the original fully ordered evaluation route.
        foreach (var bone in model.Bones)
            if (bone is null || !StandardList(bone.IkLinks)) return false;
        foreach (var morph in model.Morphs)
            if (morph is null || !StandardList(morph.GroupOffsets) || !StandardList(morph.PositionOffsets)
                || !StandardList(morph.BoneOffsets) || !StandardList(morph.UvOffsets)
                || !StandardList(morph.MaterialOffsets) || !StandardList(morph.FlipOffsets)
                || !StandardList(morph.ImpulseOffsets)) return false;
        return true;
    }

    private bool CanCompletePreviewLeavesInParallel(CancellationToken token, Entry[] source)
    {
        if (token.CanBeCanceled || previewLeaves.PendingCount < 2
            || !AppContext.TryGetSwitch(ParallelPreviewSwitch, out bool enabled) || !enabled) return false;
        var controllers = new HashSet<CharacterAnimationController>();
        var models = new HashSet<PmxModel>();
        foreach (var (id, _) in previewLeaves.Pending)
        {
            var entry = source[Index(id)];
            if (entry.Controller is not { } controller || entry.Motion is not { } motion
                || controller.HasDeferredRigidPose || !controllers.Add(controller)) return false;
            if (models.Add(motion.Model) && !StandardPreviewModel(motion.Model)) return false;
        }
        return true;
    }

    private void CompletePreviewLeavesParallel(Entry[] next)
    {
        var work = previewLeaves.Pending.Select(item => (Index: Index(item.Key), Id: item.Key, Frame: item.Value)).ToArray();
        var poses = new (OriginalStyleScene Surface, OriginalOutlineData Outline)?[work.Length];
        var errors = new ExceptionDispatchInfo?[work.Length];
        int maximum = Math.Min(16, Math.Max(1, Environment.ProcessorCount));
        int degree = AppContext.GetData(ParallelPreviewDegree) is int requested ? Math.Clamp(requested, 1, maximum) : maximum;
        Parallel.For(0, work.Length, new ParallelOptions { MaxDegreeOfParallelism = degree, TaskScheduler = TaskScheduler.Default }, i =>
        {
            try
            {
                var item = work[i]; var entry = next[item.Index]; var motion = entry.Motion!;
                PreviewLeafObserverForTesting?.Invoke(item.Id);
                bool retained;
                using (PoseEvaluationMetrics.Measure("preview.visual.retain", item.Id))
                    retained = entry.Controller!.TryRetainCompleteRigidPlaybackPose(item.Frame, motion.IkEnabled, motion.MorphsEnabled);
                if (!retained)
                    using (PoseEvaluationMetrics.Measure("preview.visual.sample", item.Id))
                        poses[i] = entry.Controller.SampleAt(item.Frame, motion.IkEnabled, motion.MorphsEnabled);
            }
            catch (Exception error) { errors[i] = ExceptionDispatchInfo.Capture(error); }
        });
        // Join every worker before inspecting failures, then preserve the original enumeration
        // order, including failures from the per-entry frame/material merge.
        for (int i = 0; i < work.Length; i++)
        {
            errors[i]?.Throw();
            if (poses[i] is { } pose)
            {
                int index = work[i].Index; var entry = next[index];
                next[index] = entry with { LocalFrame = SharedLocalFrame(entry, pose) };
            }
        }
    }

    private void CompletePreviewLeaves(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!previewLeaves.HasPending) return;
        // Total wall time includes the child sampling, composition, and state-capture phases.
        using var totalMeasure = PoseEvaluationMetrics.Measure("preview.complete.total");
        var next = (Entry[])entries.Clone(); bool samplingStarted = false;
        try
        {
            if (CanCompletePreviewLeavesInParallel(token, next))
            {
                samplingStarted = true;
                CompletePreviewLeavesParallel(next);
            }
            else foreach (var (id, frame) in previewLeaves.Pending)
            {
                token.ThrowIfCancellationRequested();
                int index = Index(id); var entry = next[index]; var motion = entry.Motion!;
                samplingStarted = true;
                PreviewLeafObserverForTesting?.Invoke(id);
                if (entry.Controller!.HasDeferredRigidPose)
                {
                    using var completionMeasure = PoseEvaluationMetrics.Measure("preview.physical.complete", id);
                    var pose = entry.Controller.CompleteDeferredRigidPose(frame);
                    next[index] = entry with { LocalFrame = SharedLocalFrame(entry, pose) };
                }
                else
                {
                    bool retained;
                    using (PoseEvaluationMetrics.Measure("preview.visual.retain", id))
                        retained = entry.Controller.TryRetainCompleteRigidPlaybackPose(frame, motion.IkEnabled, motion.MorphsEnabled);
                    if (!retained)
                    {
                        (OriginalStyleScene Surface, OriginalOutlineData Outline) pose;
                        using (PoseEvaluationMetrics.Measure("preview.visual.sample", id))
                            pose = entry.Controller.SampleAt(frame, motion.IkEnabled, motion.MorphsEnabled);
                        next[index] = entry with { LocalFrame = SharedLocalFrame(entry, pose) };
                    }
                }
                token.ThrowIfCancellationRequested();
            }
            token.ThrowIfCancellationRequested();
            OriginalFrameScene composed;
            using (PoseEvaluationMetrics.Measure("preview.compose"))
                composed = Compose(next, published);
            IReadOnlyList<SceneActorPlaybackState> nextStates;
            using (PoseEvaluationMetrics.Measure("preview.capture-states"))
                nextStates = CaptureStates(next, CurrentFrame);
            token.ThrowIfCancellationRequested();
            entries = next; published = composed; states = nextStates; previewLeaves.Clear();
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException || samplingStarted) MarkFault(error);
            throw;
        }
    }

    private SharedCharacterPhysicsSession CreateSharedWorld(Entry[] source, double frame, ICharacterPhysicsMutableBackend? supplied = null)
    {
        var backend = supplied ?? sharedPhysicsFactory!() ?? throw new InvalidOperationException("Shared physics factory returned no backend.");
        if (UsesPhysicsBackend(backend))
            throw new InvalidOperationException("A candidate shared world requires a newly owned backend; the active world cannot be reused.");
        var candidate = new SharedCharacterPhysicsSession(backend, reportWorldCleanup);
        try
        {
            var status = new CharacterAnimationController.SharedPhysicsStatus(candidate.BackendName, candidate.Diagnostics);
            foreach (var entry in source)
            {
                if (entry.Controller is not { } controller || entry.Motion is not { PhysicsEnabled: true } motion
                    || !(controller.SupportsPhysics || coupledSoftBodies && controller.SupportsSoftBodies)) continue;
                PhysicsMath.ValidateRigid(entry.Object.World, nameof(source));
                using var pending = controller.BeginSharedPhysicsSample(Math.Min(frame, controller.DurationFrames), motion.IkEnabled, motion.MorphsEnabled, ControlDisabled(entry.Object.Id, frame));
                var definition = PmxCharacterPhysicsAdapter.Convert(motion.Model).Definition;
                candidate.AddActor(entry.Object.Id, definition, entry.Object.World, pending.BeforePhysicsBoneWorlds);
                if (coupledSoftBodies && controller.SupportsSoftBodies)
                    controller.ResetSharedCoupledSoftBodies(candidate, entry.Object.Id, entry.Object.World, pending);
                if (sharedWorldGravity is { } gravity) candidate.SetGravity(gravity);
                var pose = pending.Complete(pending.BeforePhysicsBoneWorlds, SharedSoftRigidWorlds(entry, candidate));
                controller.CommitSharedSolve();
                AnchorStoppedActor(entry, candidate);
                controller.AttachSharedPhysics(status);
                int index = Array.IndexOf(source, entry);
                source[index] = entry with { LocalFrame = SharedLocalFrame(entry, pose) };
            }
            sharedStatus = status; sharedAccumulator = 0; sharedSampleFrame = frame;
            return candidate;
        }
        catch (Exception error)
        {
            foreach (var entry in source) entry.Controller?.DetachSharedPhysics();
            PhysicsCleanup.DisposeAfterFailure(candidate, error);
            throw;
        }
    }

    private static OriginalFrameScene SharedLocalFrame(Entry entry, (OriginalStyleScene Surface, OriginalOutlineData Outline) pose)
        => new(pose.Surface, pose.Outline, entry.Object.Source.OutlineOptions,
            materials: PmxOriginalFrameAdapter.FromEvaluatedMaterials(entry.Motion!.Model, pose.Surface, pose.Outline));

    private static Matrix4x4[] SharedSoftRigidWorlds(Entry entry, SharedCharacterPhysicsSession world)
    {
        if (entry.Controller is not { SoftBodiesEnabled: true }) return [];
        Matrix4x4.Invert(entry.Object.World, out var inversePlacement);
        return Enumerable.Range(0, entry.Motion!.Model.RigidBodies.Count)
            .Select(index => AffineProduct(world.GetBodyWorldTransform(entry.Object.Id, index) * inversePlacement)).ToArray();
    }

    private OriginalFrameScene EvaluateShared(double frame, double elapsed, bool reset, CancellationToken token, FrameRemainder remainder,
        Entry[]? clockEdit = null)
    {
        token.ThrowIfCancellationRequested(); var world = sharedWorld!;
        var next = clockEdit ?? (Entry[])entries.Clone();
        // A clock edit reflects the new pose without consuming the partial tick.
        PlaybackStepPlan plan = reset ? default
            : clockEdit is not null ? new(0, 0, sharedAccumulator)
            : PlaybackStepPlan.Create(sharedAccumulator, elapsed);
        double grid = reset ? frame : sharedSampleFrame;
        try
        {
            if (reset)
                EvaluateSharedBoundary(next, world, new(frame, sharedSampleFrame, BoundaryAction.Reset), token);
            else
            {
                bool deferPlaybackSkins = !coupledSoftBodies
                    && next.All(entry => entry.Controller?.SoftBodiesEnabled != true && entry.Motion?.Model.SoftBodies.Count is not > 0);
                var timing = ContinueAfterMotionEnd ? PlaybackTiming.Realtime : PlaybackTiming.Editor;
                grid = plan.Execute(grid, frame, timing, next, static entry => entry.Controller,
                    clock => EvaluateSharedBoundary(next, world, clock, token,
                        deferRigidSkinning: deferPlaybackSkins && clock.Intermediate));
            }
            // A partially sampled preview is not a publishable frame. Retain the last complete
            // frame for fault diagnostics; the first actual reader completes and composes it.
            bool incomplete = previewLeaves.HasWorkingPending;
            var composed = incomplete ? published : Compose(next, published);
            var nextStates = incomplete ? states : CaptureStates(next, frame);
            token.ThrowIfCancellationRequested();
            sharedSampleFrame = grid;
            sharedAccumulator = plan.RemainderSeconds;
            sharedStatus!.DiscardedSeconds = reset ? 0 : sharedStatus.DiscardedSeconds + plan.DiscardedSeconds;
            sharedStatus.LastStepCount = plan.Steps; sharedStatus.IsFaulted = false;
            foreach (var status in controlledStatuses) { status.LastStepCount = plan.Steps; status.IsFaulted = false; status.DiscardedSeconds = sharedStatus.DiscardedSeconds; }
            entries = next; published = composed; states = nextStates; PublishClock(frame, remainder);
            if (reset) previewLeaves.Clear();
            else if (previewLeaves.IsWorking) previewLeaves.CommitWorking();
            ClearFault();
            return published;
        }
        catch (Exception error) { MarkFault(error); sharedStatus!.IsFaulted = true; foreach (var status in controlledStatuses) status.IsFaulted = true; throw; }
    }

    // A fixed-clock gesture changes only each entry's completed pose. Its validated attachment
    // topology and actor indices therefore belong to the request, while effective parent matrices
    // and frozen anchors must still be calculated at every physical boundary.
    private SharedBoundaryTopology? cachedBoundaryTopology;

    private sealed record SharedBoundaryTopology(
        SceneOutsideParentBinding[] Parents,
        Guid[] ActorIds,
        PmxModel?[] ActorModels,
        IReadOnlyList<PmxBone>?[] ActorBoneLists,
        int[] ActorBoneCounts,
        Dictionary<Guid, int> ObjectIndexById,
        int[] TopologicalOrder,
        int[][] Levels,
        SceneOutsideParentBinding[][] BindingsByIndex,
        int[][] ParentActorIndicesByBinding,
        HashSet<Guid> ParentObjectIds)
    {
        internal bool Matches(Entry[] source, SceneOutsideParentBinding[] activeParents)
        {
            if (!ReferenceEquals(Parents, activeParents) && (Parents.Length != 0 || activeParents.Length != 0))
                return false;
            if (ActorIds.Length != source.Length) return false;
            for (int i = 0; i < source.Length; i++)
            {
                var entry = source[i];
                var model = entry.Motion?.Model;
                if (ActorIds[i] != entry.Object.Id
                    || !ReferenceEquals(ActorModels[i], model)
                    || !ReferenceEquals(ActorBoneLists[i], model?.Bones)
                    || ActorBoneCounts[i] != (model?.Bones.Count ?? -1))
                    return false;
            }
            return true;
        }
    }

    private sealed record SharedBoundaryGraph(
        SharedBoundaryTopology Topology,
        IReadOnlySet<int>?[] DisabledByIndex,
        ScenePmmGroundOutsideParent[][] GroundByIndex,
        IReadOnlyDictionary<int, OutsideParentTrackWindow>?[] TrackWindowsByIndex)
    {
        internal SceneOutsideParentBinding[] Parents => Topology.Parents;
        internal int[] Order => Topology.TopologicalOrder;
    }

    private readonly record struct NonPhysicalAttachedState(double Local, bool SampleFrozen,
        bool DeferFrozenSkin, IReadOnlyDictionary<int, BoneLocalTransform>? Overrides);

    private SharedBoundaryTopology GetSharedBoundaryTopology(Entry[] source, SceneOutsideParentBinding[] activeParents)
    {
        var cached = Volatile.Read(ref cachedBoundaryTopology);
        if (cached is not null && cached.Matches(source, activeParents))
            return cached;
        var built = BuildSharedBoundaryTopology(source, activeParents);
        Volatile.Write(ref cachedBoundaryTopology, built);
        return built;
    }

    private static SharedBoundaryTopology BuildSharedBoundaryTopology(Entry[] source, SceneOutsideParentBinding[] activeParents)
    {
        if (activeParents.Length > 100_000)
            throw new ArgumentException("Too many outside-parent bindings.", "bindings");
        int count = source.Length;
        var actorIds = new Guid[count];
        var actorModels = new PmxModel?[count];
        var actorBoneLists = new IReadOnlyList<PmxBone>?[count];
        var actorBoneCounts = new int[count];
        var indices = new Dictionary<Guid, int>(count);
        for (int i = 0; i < count; i++)
        {
            var entry = source[i];
            Guid id = entry.Object.Id;
            var model = entry.Motion?.Model;
            actorIds[i] = id;
            actorModels[i] = model;
            actorBoneLists[i] = model?.Bones;
            actorBoneCounts[i] = model?.Bones.Count ?? -1;
            indices.Add(id, i);
        }

        if (activeParents.Length == 0)
        {
            var order = new int[count];
            for (int i = 0; i < count; i++) order[i] = i;
            var emptyBindings = new SceneOutsideParentBinding[count][];
            var emptyParentIndices = new int[count][];
            for (int i = 0; i < count; i++)
            {
                emptyBindings[i] = [];
                emptyParentIndices[i] = [];
            }
            int[][] levels = count == 0 ? [] : [order];
            return new(activeParents, actorIds, actorModels, actorBoneLists, actorBoneCounts,
                indices, order, levels, emptyBindings, emptyParentIndices, EmptyGuidSet);
        }

        var slots = new HashSet<(Guid, int)>(activeParents.Length);
        var parentObjectIds = new HashSet<Guid>();
        var groupedBindings = new List<SceneOutsideParentBinding>?[count];
        var groupedParentIndices = new List<int>?[count];
        var distinctParents = new List<int>?[count];
        for (int b = 0; b < activeParents.Length; b++)
        {
            var binding = activeParents[b];
            if (binding is null || !indices.TryGetValue(binding.ObjectId, out int child)
                || !indices.TryGetValue(binding.ParentObjectId, out int parent)
                || child == parent || !slots.Add((binding.ObjectId, binding.BoneIndex)))
                throw new ArgumentException("Outside-parent slots require distinct known models and unique subjects.", "bindings");
            var childModel = source[child].Motion?.Model;
            var parentModel = source[parent].Motion?.Model;
            if (childModel is null || parentModel is null || binding.BoneIndex < -1 || binding.BoneIndex >= childModel.Bones.Count
                || binding.ParentBoneIndex < 0 || binding.ParentBoneIndex >= parentModel.Bones.Count)
                throw new ArgumentException("Outside parents require bound models and valid bone indices.", "bindings");
            ValidateAffine(binding.Offset);
            parentObjectIds.Add(binding.ParentObjectId);
            (groupedBindings[child] ??= []).Add(binding);
            (groupedParentIndices[child] ??= []).Add(parent);
            var distinct = distinctParents[child] ??= [];
            if (!distinct.Contains(parent)) distinct.Add(parent);
        }

        var visitState = new byte[count];
        var topoOrder = new int[count];
        int topoCount = 0;
        void Visit(int index)
        {
            if (visitState[index] == 2) return;
            if (visitState[index] == 1)
                throw new ArgumentException("Outside-parent model dependency cycle.", "bindings");
            visitState[index] = 1;
            if (distinctParents[index] is { } parents)
                for (int p = 0; p < parents.Count; p++) Visit(parents[p]);
            visitState[index] = 2;
            topoOrder[topoCount++] = index;
        }
        for (int i = 0; i < count; i++) Visit(i);

        var depths = new int[count];
        int maxDepth = 0;
        for (int k = 0; k < topoOrder.Length; k++)
        {
            int idx = topoOrder[k];
            if (distinctParents[idx] is not { } parents) continue;
            int depth = 0;
            for (int p = 0; p < parents.Count; p++)
            {
                int candidate = depths[parents[p]] + 1;
                if (candidate > depth) depth = candidate;
            }
            depths[idx] = depth;
            if (depth > maxDepth) maxDepth = depth;
        }

        var levelLists = new List<int>[maxDepth + 1];
        for (int i = 0; i < count; i++) (levelLists[depths[i]] ??= []).Add(i);
        var topoLevels = new int[maxDepth + 1][];
        for (int l = 0; l < topoLevels.Length; l++) topoLevels[l] = levelLists[l]!.ToArray();

        var bindingsByIndex = new SceneOutsideParentBinding[count][];
        var parentIndicesByBinding = new int[count][];
        for (int i = 0; i < count; i++)
        {
            bindingsByIndex[i] = groupedBindings[i]?.ToArray() ?? [];
            parentIndicesByBinding[i] = groupedParentIndices[i]?.ToArray() ?? [];
        }

        return new(activeParents, actorIds, actorModels, actorBoneLists, actorBoneCounts,
            indices, topoOrder, topoLevels, bindingsByIndex, parentIndicesByBinding, parentObjectIds);
    }

    private SharedBoundaryGraph PrepareSharedBoundaryGraph(Entry[] source, double frame)
    {
        var parents = ControlParents(frame);
        var topology = GetSharedBoundaryTopology(source, parents);
        // Control tracks and the authored clock are fixed for this request. Only physical actors
        // need these sets; effective parent matrices remain live boundary inputs below.
        var disabled = new IReadOnlySet<int>?[source.Length];
        var ground = new ScenePmmGroundOutsideParent[source.Length][];
        var trackWindows = new IReadOnlyDictionary<int, OutsideParentTrackWindow>?[source.Length];
        for (int index = 0; index < source.Length; index++)
        {
            Guid id = source[index].Object.Id;
            ground[index] = ControlGroundParents(id, frame);
            trackWindows[index] = ControlTrackWindows(id, frame);
            if (source[index].Controller?.PhysicsEnabled == true)
                disabled[index] = ControlDisabled(id, frame);
        }
        return new(topology, disabled, ground, trackWindows);
    }

    private Dictionary<int, Matrix4x4>? BuildBoundaryOutsideParents(Entry[] source, Entry entry,
        SceneOutsideParentBinding[] bindings, int[] parentIndices, ScenePmmGroundOutsideParent[] groundParents,
        Func<int, int, IReadOnlyList<Matrix4x4>> resolveParentWorlds)
    {
        if (bindings.Length == 0 && groundParents.Length == 0) return null;
        Matrix4x4.Invert(entry.Object.World, out var inverseWorld);
        var parents = new Dictionary<int, Matrix4x4>(bindings.Length + groundParents.Length);
        for (int b = 0; b < bindings.Length; b++)
        {
            var binding = bindings[b];
            int parentIndex = parentIndices[b];
            var parentEntry = source[parentIndex];
            var worlds = resolveParentWorlds(parentIndex, binding.ParentBoneIndex);
            parents.Add(binding.BoneIndex, AffineProduct(binding.Offset * worlds[binding.ParentBoneIndex] * parentEntry.Object.World * inverseWorld));
        }
        for (int g = 0; g < groundParents.Length; g++)
        {
            int bone = groundParents[g].BoneIndex;
            parents.Add(bone, GroundOutsideParentTransform(entry.Motion!.Model, bone, inverseWorld));
        }
        return parents;
    }

    private OriginalFrameScene? EvaluateNonPhysicalAfterPhysics(Entry entry, NonPhysicalAttachedState info,
        Dictionary<int, Matrix4x4> afterParents, Guid? interactiveObjectId, bool deferRigidSkinning)
    {
        var controller = entry.Controller!; var motion = entry.Motion!;
        bool fullFrozenAfter = info.SampleFrozen
            && controller.RequiresFullEvaluationForFrozenOutsideParents(afterParents, trackWindowChanged: false);
        if (info.SampleFrozen && !fullFrozenAfter)
        {
            if (info.DeferFrozenSkin)
            {
                controller.RefreshSharedFrozenOutsideParents(afterParents, deferSkinning: true);
                if (!deferRigidSkinning)
                {
                    using var frozenPose = controller.BeginSharedPhysicsSample(info.Local, motion.IkEnabled, motion.MorphsEnabled,
                        frozen: true, localBoneOverrides: info.Overrides);
                    return SharedLocalFrame(entry, frozenPose.Complete(frozenPose.BeforePhysicsBoneWorlds));
                }
                return null;
            }
            if (HasControlTracks)
            {
                if (controller.RefreshSharedFrozenOutsideParents(afterParents, deferSkinning: false))
                    return SharedLocalFrame(entry, controller.CurrentSample);
                return null;
            }
            return SharedLocalFrame(entry, controller.RefreshFrozenOutsideParents(afterParents));
        }
        controller.SetOutsideParents(afterParents);
        if (interactiveObjectId.HasValue)
        {
            using var pose = controller.BeginSharedPhysicsSample(info.Local, motion.IkEnabled, motion.MorphsEnabled,
                frozen: false, localBoneOverrides: info.Overrides);
            if (deferRigidSkinning) { pose.CompleteRigidBoneWorlds(pose.BeforePhysicsBoneWorlds); return null; }
            return SharedLocalFrame(entry, pose.Complete(pose.BeforePhysicsBoneWorlds));
        }
        if (deferRigidSkinning)
        {
            controller.SampleRigidInitializationBoneWorlds(info.Local, motion.IkEnabled, motion.MorphsEnabled);
            return null;
        }
        return SharedLocalFrame(entry, controller.SampleAt(info.Local, motion.IkEnabled, motion.MorphsEnabled));
    }

    private static OriginalFrameScene? LocalFrameIfPoseChanged(Entry entry, (OriginalStyleScene Surface, OriginalOutlineData Outline) pose)
        => ReferenceEquals(pose.Surface, entry.LocalFrame.Surface) && ReferenceEquals(pose.Outline, entry.LocalFrame.Outline)
            ? null
            : SharedLocalFrame(entry, pose);

    private static void EnrichPhysicsStepException(Exception error, Entry[] source,
        int singleEntryIndex, IReadOnlyList<PendingPhysicsPose>? batchItems,
        double frame, double prior)
    {
        try
        {
            error.Data["Animation.SourceFrame"] = frame;
            error.Data["Animation.PriorSourceFrame"] = prior;
            if (error.Data["Physics.ActorId"] is Guid id)
            {
                Entry? matched = null;
                if (singleEntryIndex >= 0)
                {
                    if (source[singleEntryIndex].Object.Id == id) matched = source[singleEntryIndex];
                }
                else if (batchItems is not null)
                {
                    for (int i = 0; i < batchItems.Count; i++)
                    {
                        var candidate = source[batchItems[i].Index];
                        if (candidate.Object.Id == id) { matched = candidate; break; }
                    }
                }
                if (matched is { } entry)
                {
                    string name = entry.Object.Name;
                    error.Data["Animation.ActorName"] = name.Length <= 4096 ? name : name[..4096];
                    if (error.Data["Physics.BoneIndex"] is int bone && entry.Motion is { } motion
                        && (uint)bone < (uint)motion.Model.Bones.Count)
                    {
                        string boneName = motion.Model.Bones[bone].Name;
                        error.Data["Animation.BoneName"] = boneName.Length <= 4096 ? boneName : boneName[..4096];
                    }
                }
            }
        }
        catch { }
    }

    private void EvaluateSharedBoundary(Entry[] source, SharedCharacterPhysicsSession world, BoundaryClock clock,
        CancellationToken token, bool initializing = false,
        Guid? interactiveObjectId = null, IReadOnlyDictionary<int, BoneLocalTransform>? localBoneOverrides = null,
        IReadOnlySet<Guid>? activeActors = null, bool deferRigidSkinning = false, SharedBoundaryGraph? boundaryGraph = null)
    {
        double frame = clock.Frame;
        bool reset = clock.Reset;
        if (deferRigidSkinning && (reset || coupledSoftBodies
            || source.Any(entry => entry.Controller?.SoftBodiesEnabled == true)))
            throw new InvalidOperationException("Deferred rigid skinning requires a rigid-only non-reset boundary.");
        var activeParents = boundaryGraph?.Parents ?? ControlParents(frame);
        var topology = boundaryGraph?.Topology ?? GetSharedBoundaryTopology(source, activeParents);
        using var poses = new BoundaryPoses(source.Length, clock, activeParents.Length > 0);
        // A pure visual leaf supplies no input to this unpublished physical boundary.
        // Recompute this set at every clock: PMM can attach/detach actors mid-advance.
        var requiredParents = (deferRigidSkinning || previewLeaves.IsWorking) && !initializing && !interactiveObjectId.HasValue
            ? topology.ParentObjectIds : null;
        if (coupledSoftBodies)
        {
            var preview = new Dictionary<Guid, Matrix4x4[]>(source.Length);
            foreach (int index in topology.TopologicalOrder)
            {
                var entry = source[index]; if (entry.Controller is not { } controller) continue;
                var bindings = topology.BindingsByIndex[index];
                var parentIndices = topology.ParentActorIndicesByBinding[index];
                var parents = BuildBoundaryOutsideParents(source, entry, bindings, parentIndices,
                    ControlGroundParents(entry.Object.Id, frame), (parentIdx, _) => preview[source[parentIdx].Object.Id]);
                preview.Add(entry.Object.Id, controller.PreviewCoupledBoundary(Math.Min(frame, controller.DurationFrames),
                    entry.Motion!.IkEnabled, entry.Motion.MorphsEnabled, parents, ControlDisabled(entry.Object.Id, frame),
                    !initializing && clock.CanFreeze(controller, ContinueAfterMotionEnd), ControlTrackWindows(entry.Object.Id, frame)));
            }
        }
        if (!initializing && !clock.DisplayOnly) ApplyControlGravity(source, frame, reset, clock.Step);
        // Preserve membership at the start of an uncontrolled boundary, including when a
        // later actor invokes user code. PMM-controlled actors consult their live world.
        bool[]? physicalAtBoundary = null;
        if (!HasControlTracks && world is not null)
        {
            physicalAtBoundary = new bool[source.Length];
            for (int i = 0; i < source.Length; i++)
                physicalAtBoundary[i] = world.ContainsActor(source[i].Object.Id);
        }
        int maxDegree = Math.Clamp(Environment.ProcessorCount, 1, 16);
        bool canParallelBoundary = !token.CanBeCanceled
            && !coupledSoftBodies
            && !interactiveObjectId.HasValue
            && activeActors is null
            && maxDegree >= 2
            && !PoseEvaluationEventSource.Log.IsEnabled()
            && !AnySoftBodyController(source)
            && AreControllersParallelSafe(source);
        if (canParallelBoundary)
            PrepareSharedBoundaryLevelsParallel(source, world, topology, boundaryGraph, physicalAtBoundary, requiredParents,
                clock, initializing, deferRigidSkinning, maxDegree, poses);
        else
            PrepareSharedBoundarySerial(source, world, topology, boundaryGraph, physicalAtBoundary, requiredParents,
                clock, initializing, deferRigidSkinning, poses,
                token, interactiveObjectId, localBoneOverrides, activeActors);

        var results = SolveBoundaryWorlds(source, world, poses.Physical, clock, canParallelBoundary, maxDegree);
        if (activeParents.Length == 0 && poses.SoftOnly is null)
            CompleteUnattachedPoses(source, world, poses.Physical, results, clock, deferRigidSkinning, canParallelBoundary, maxDegree);
        else if (canParallelBoundary)
            CompletePhase3LevelsParallel(source, world, topology, boundaryGraph, clock, deferRigidSkinning, maxDegree, poses, results);
        else
            CompleteAttachedPosesSerial(source, world, topology, boundaryGraph, clock, deferRigidSkinning, poses, results, interactiveObjectId);
    }

    private OriginalFrameScene? ApplyNonPhysicalParents(Entry entry, bool frozen, bool attached,
        bool deferFrozenSkin, bool trackWindowChanged, Dictionary<int, Matrix4x4>? parents,
        out bool fullEvalFrozen, out bool sampleFrozen, out bool publishedFrozenDisplay)
    {
        var controller = entry.Controller!;
        fullEvalFrozen = frozen && (attached || HasControlTracks)
            && controller.RequiresFullEvaluationForFrozenOutsideParents(parents, trackWindowChanged);
        sampleFrozen = frozen && !fullEvalFrozen;
        publishedFrozenDisplay = false;
        if (fullEvalFrozen)
        {
            controller.SetOutsideParents(parents);
            return null;
        }
        if (HasControlTracks && frozen)
        {
            bool updated = controller.RefreshSharedFrozenOutsideParents(parents ?? [], deferFrozenSkin);
            if (updated)
            {
                publishedFrozenDisplay = true;
                return LocalFrameIfPoseChanged(entry, controller.CurrentSample);
            }
            return null;
        }
        if (frozen && attached)
        {
            if (deferFrozenSkin) controller.RefreshSharedFrozenOutsideParents(parents!, deferSkinning: true);
            else
            {
                var refreshed = controller.RefreshFrozenOutsideParents(parents!);
                publishedFrozenDisplay = true;
                return LocalFrameIfPoseChanged(entry, refreshed);
            }
            return null;
        }
        if (attached || HasControlTracks)
            controller.SetOutsideParents(parents);
        return null;
    }

    private OriginalFrameScene? CompletePendingSample(Entry entry, SharedCharacterPhysicsSession? world,
        PendingPhysicsPose item,
        Matrix4x4[] boneWorlds, BoundaryClock clock, bool deferRigidSkinning, Dictionary<int, Matrix4x4>? afterParents = null)
    {
        if (deferRigidSkinning)
        {
            using var completionMeasure = PoseEvaluationMetrics.Measure("boundary.physical.complete-bones", entry.Object.Id);
            item.Pose.CompleteRigidBoneWorlds(boneWorlds, afterParents);
            return null;
        }
        if (item.DeferPreview)
        {
            using var completionMeasure = PoseEvaluationMetrics.Measure("boundary.physical.complete-deferred-bones", entry.Object.Id);
            item.Pose.CompleteRigidBoneWorldsAndDefer(boneWorlds, afterParents);
            return null;
        }
        using var fullCompletionMeasure = PoseEvaluationMetrics.Measure("boundary.physical.complete-full", entry.Object.Id);
        var softRigidWorlds = entry.Controller!.SoftBodiesEnabled ? SharedSoftRigidWorlds(entry, ActorWorld(entry, world)!) : [];
        return SharedLocalFrame(entry, item.Pose.Complete(boneWorlds, softRigidWorlds, clock.SoftElapsed(item.Physics.Frozen), afterParents));
    }

    private void AnchorStoppedActor(Entry entry, SharedCharacterPhysicsSession? candidate = null)
    {
        if (!ContinueAfterMotionEnd)
            entry.Controller!.AnchorStoppedActor(candidate ?? ActorWorld(entry, sharedWorld)!, entry.Object.Id);
    }

    private void CommitPendingSampleCompletion(Entry[] source,
        PendingPhysicsPose item,
        OriginalFrameScene? completedFrame, BoundaryClock clock, bool deferRigidSkinning)
    {
        var entry = source[item.Index];
        double frame = clock.Frame;
        if (clock.Reset || clock.Step) entry.Controller!.CommitSharedSolve();
        // Reset and stabilization can complete the last pose without crossing the end.
        // Once frozen, only the solver tick can advance the collider's reference.
        if (!item.Physics.Frozen)
            AnchorStoppedActor(entry);
        if (deferRigidSkinning) return;
        if (item.DeferPreview)
        {
            previewLeaves.SetWorking(entry.Object.Id, entry.MotionFrame(frame));
            return;
        }
        source[item.Index] = entry with { LocalFrame = completedFrame! };
        previewLeaves.RemoveWorking(entry.Object.Id);
    }

    private readonly record struct Phase1LevelWorkItem(
        int EntryIndex,
        double LocalFrame,
        bool Frozen,
        SceneOutsideParentBinding[] Bindings,
        int[] ParentIndices,
        ScenePmmGroundOutsideParent[] GroundParents,
        bool TrackWindowChanged,
        bool Physical,
        IReadOnlySet<int>? Disabled);

    private readonly record struct Phase3LevelWorkItem(
        int EntryIndex,
        int PendingSlot,
        bool HasPhase3Parent);

    private static bool AnySoftBodyController(Entry[] source)
    {
        for (int i = 0; i < source.Length; i++)
            if (source[i].Controller?.SoftBodiesEnabled == true) return true;
        return false;
    }

    private static bool AreControllersParallelSafe(Entry[] source)
    {
        if (source.Length < 2) return false;
        var controllers = new HashSet<CharacterAnimationController>(source.Length, ReferenceEqualityComparer.Instance);
        var models = new HashSet<PmxModel>(ReferenceEqualityComparer.Instance);
        int activeCount = 0;
        for (int i = 0; i < source.Length; i++)
        {
            var entry = source[i];
            if (entry.Controller is not { } controller) continue;
            activeCount++;
            if (!controllers.Add(controller)
                || entry.Motion is not { } motion
                || (models.Add(motion.Model) && !StandardPreviewModel(motion.Model)))
                return false;
        }
        return activeCount >= 2;
    }

    private void PrepareSharedBoundaryLevelsParallel(Entry[] source, SharedCharacterPhysicsSession? world,
        SharedBoundaryTopology topology, SharedBoundaryGraph? boundaryGraph, bool[]? physicalAtBoundary,
        HashSet<Guid>? requiredParents, BoundaryClock clock, bool initializing,
        bool deferRigidSkinning, int maxDegree,
        BoundaryPoses poses)
    {
        double frame = clock.Frame;
        bool reset = clock.Reset;
        bool physicalPreviewSwitchEnabled = previewLeaves.IsWorking && !deferRigidSkinning && !initializing && !reset
            && requiredParents is not null && AppContext.TryGetSwitch(PhysicalPreviewSwitch, out bool enabled) && enabled;
        var levelWork = new List<Phase1LevelWorkItem>();
        for (int levelIndex = 0; levelIndex < topology.Levels.Length; levelIndex++)
        {
            int[] level = topology.Levels[levelIndex];
            levelWork.Clear();
            for (int k = 0; k < level.Length; k++)
            {
                int index = level[k];
                var entry = source[index];
                var controller = entry.Controller;
                if (controller is null) continue;
                double local = entry.MotionFrame(frame);
                bool frozen = !initializing && clock.CanFreeze(controller, ContinueAfterMotionEnd);
                var bindings = topology.BindingsByIndex[index];
                var parentIndices = topology.ParentActorIndicesByBinding[index];
                var groundParents = boundaryGraph is not null ? boundaryGraph.GroundByIndex[index] : ControlGroundParents(entry.Object.Id, frame);
                var trackWindows = boundaryGraph is not null ? boundaryGraph.TrackWindowsByIndex[index] : ControlTrackWindows(entry.Object.Id, frame);
                bool hasBindings = bindings.Length != 0;
                bool attached = hasBindings || groundParents.Length != 0;
                bool trackWindowChanged = HasControlTracks && controller.SetOutsideParentTrackWindows(trackWindows);
                bool physical = physicalAtBoundary?[index] ?? (ActorWorld(entry, world)?.ContainsActor(entry.Object.Id) == true);

                if (!physical && deferRigidSkinning && requiredParents is not null && frozen && !initializing && !reset
                    && !requiredParents.Contains(entry.Object.Id)
                    && controller.CanDeferFrozenAttachmentBoundary(bindings, groundParents, trackWindowChanged))
                {
                    continue;
                }

                if (!physical)
                {
                    if (CanDeferVisualLeaf(entry, requiredParents, frame, frozen, attached, reset))
                    {
                        if (HasControlTracks) controller.SetOutsideParents(null);
                        previewLeaves.SetWorking(entry.Object.Id, local);
                        continue;
                    }
                    if (frozen && !reset && !attached && !trackWindowChanged
                        && (!controller.HasUnpublishedRigidBonePose || deferRigidSkinning)
                        && (!HasControlTracks || !controller.HasAnyOutsideParents))
                    {
                        if (HasControlTracks)
                        {
                            poses.BeforeParents[index] = null;
                            poses.HasBeforeParents[index] = true;
                        }
                        if (!deferRigidSkinning) previewLeaves.RemoveWorking(entry.Object.Id);
                        continue;
                    }
                }

                // Initialize lazy maps and any reset palette on the caller thread.
                // Workers in this level only read samples from completed parent levels.
                for (int b = 0; b < bindings.Length; b++)
                    _ = poses.WorldsForChild(source, parentIndices[b], bindings[b].ParentBoneIndex);

                var disabled = physical
                    ? (boundaryGraph?.DisabledByIndex[index] ?? (!HasControlTracks ? EmptyDisabledBones : ControlDisabled(entry.Object.Id, frame)))
                    : null;
                levelWork.Add(new(index, local, frozen, bindings, parentIndices, groundParents, trackWindowChanged, physical, disabled));
            }

            int workCount = levelWork.Count;
            if (workCount == 0) continue;
            var localFrames = new OriginalFrameScene?[workCount];
            var preparations = new CharacterAnimationController.SharedPreparedPhysicsSample?[workCount];
            var phase1ParentsOut = new Dictionary<int, Matrix4x4>?[workCount];
            var hasPhase1ParentsOut = new bool[workCount];
            var nonPhysicalAttachedOut = new NonPhysicalAttachedState?[workCount];
            try
            {
                void ExecuteWorkItem(int w)
                {
                    var item = levelWork[w];
                    var entry = source[item.EntryIndex];
                    var controller = entry.Controller!;
                    var motion = entry.Motion!;
                    bool hasBindings = item.Bindings.Length != 0;
                    bool attached = hasBindings || item.GroundParents.Length != 0;
                    Dictionary<int, Matrix4x4>? parents = attached
                        ? BuildBoundaryOutsideParents(source, entry, item.Bindings, item.ParentIndices, item.GroundParents,
                            (parentIdx, parentBone) => poses.WorldsForChild(source, parentIdx, parentBone))
                        : null;
                    if (attached || HasControlTracks)
                    {
                        phase1ParentsOut[w] = parents;
                        hasPhase1ParentsOut[w] = true;
                    }
                    if (!item.Physical)
                    {
                        bool deferFrozenSkin = deferRigidSkinning || controller.HasUnpublishedRigidBonePose;
                        if (ApplyNonPhysicalParents(entry, item.Frozen, attached, deferFrozenSkin,
                            item.TrackWindowChanged, parents, out bool fullEvalFrozen, out bool sampleFrozen, out bool publishedFrozenDisplay) is { } frozenFrame)
                        {
                            localFrames[w] = frozenFrame;
                        }
                        if (!initializing && !reset && !item.TrackWindowChanged && !fullEvalFrozen
                            && controller.TryRetainCompleteRigidPlaybackPose(item.LocalFrame, motion.IkEnabled, motion.MorphsEnabled))
                        {
                            if (hasBindings) nonPhysicalAttachedOut[w] = new(item.LocalFrame, sampleFrozen, deferFrozenSkin, null);
                            return;
                        }
                        if (SampleNonPhysicalRigidBoundary(entry, item.LocalFrame, sampleFrozen, reset, attached,
                            publishedFrozenDisplay, deferRigidSkinning) is { } rigidFrame)
                            localFrames[w] = rigidFrame;
                        if (hasBindings) nonPhysicalAttachedOut[w] = new(item.LocalFrame, sampleFrozen, deferFrozenSkin, null);
                    }
                    else
                    {
                        preparations[w] = controller.BeginWorldSample(item.LocalFrame, motion.IkEnabled, motion.MorphsEnabled,
                            item.Disabled!, item.Frozen, parents, item.TrackWindowChanged);
                    }
                }

                void CommitWorkItem(int w)
                {
                    var item = levelWork[w];
                    int index = item.EntryIndex;
                    var entry = source[index];
                    var controller = entry.Controller!;
                    if (hasPhase1ParentsOut[w])
                    {
                        poses.BeforeParents[index] = phase1ParentsOut[w];
                        poses.HasBeforeParents[index] = true;
                    }
                    if (!item.Physical)
                    {
                        if (localFrames[w] is { } localFrame)
                            source[index] = entry with { LocalFrame = localFrame };
                        if (nonPhysicalAttachedOut[w] is { } attachedState)
                            poses.NonPhysicalAttachments![index] = attachedState;
                        if (!deferRigidSkinning) previewLeaves.RemoveWorking(entry.Object.Id);
                    }
                    else
                    {
                        var preparation = preparations[w]!;
                        bool deferPreview = physicalPreviewSwitchEnabled && !item.Frozen
                            && item.Bindings.Length == 0 && item.GroundParents.Length == 0
                            && item.LocalFrame < controller.DurationFrames;
                        poses.AddPhysical(index, entry, preparation, item.Disabled!,
                            !initializing && ShouldApplySharedImpulses(entry, clock), deferPreview);
                        preparations[w] = null; // The boundary now owns this worker's preparation.
                    }
                }

                RunBoundaryWorkers(workCount, maxDegree, ExecuteWorkItem, CommitWorkItem);
            }
            finally
            {
                for (int w = 0; w < preparations.Length; w++) preparations[w]?.Dispose();
            }
        }
    }

    private void CompletePhase3LevelsParallel(Entry[] source, SharedCharacterPhysicsSession? world, SharedBoundaryTopology topology,
        SharedBoundaryGraph? boundaryGraph, BoundaryClock clock, bool deferRigidSkinning, int maxDegree,
        BoundaryPoses poses, Matrix4x4[]?[] resultsByEntryIndex)
    {
        var updatedInPhase3 = new bool[source.Length];
        var levelWork = new List<Phase3LevelWorkItem>();
        for (int levelIndex = 0; levelIndex < topology.Levels.Length; levelIndex++)
        {
            int[] level = topology.Levels[levelIndex];
            levelWork.Clear();
            for (int k = 0; k < level.Length; k++)
            {
                int index = level[k];
                var entry = source[index];
                if (entry.Controller is null) continue;
                int p = poses.PhysicalSlots[index];
                bool hasNonPhysical = poses.NonPhysicalAttachments is not null && poses.NonPhysicalAttachments[index].HasValue;
                if (p < 0 && !hasNonPhysical) continue;
                bool hasPhase3Parent = HasUpdatedParent(source, topology, poses, updatedInPhase3, index);
                if (p < 0 && !hasPhase3Parent) continue;
                levelWork.Add(new(index, p, hasPhase3Parent));
            }

            int workCount = levelWork.Count;
            if (workCount == 0) continue;
            var completeFrames = new OriginalFrameScene?[workCount];
            var updatedOut = new bool[workCount];

            void ExecuteWorkItem(int w)
            {
                var item = levelWork[w];
                int index = item.EntryIndex;
                var entry = source[index];
                var afterParents = item.HasPhase3Parent
                    ? ResolveUpdatedParents(source, topology, boundaryGraph, poses, index, clock.Frame) : null;
                if (item.PendingSlot >= 0)
                {
                    var pendingItem = poses.Physical[item.PendingSlot];
                    var boneWorlds = resultsByEntryIndex[index]!;
                    completeFrames[w] = CompletePendingSample(entry, world, pendingItem, boneWorlds, clock, deferRigidSkinning, afterParents);
                    updatedOut[w] = afterParents is not null;
                }
                else if (afterParents is not null)
                {
                    var info = poses.NonPhysicalAttachments![index]!.Value;
                    completeFrames[w] = EvaluateNonPhysicalAfterPhysics(entry, info, afterParents, null, deferRigidSkinning);
                    updatedOut[w] = true;
                }
            }

            void CommitWorkItem(int w)
            {
                var item = levelWork[w];
                int index = item.EntryIndex;
                if (item.PendingSlot >= 0)
                {
                    CommitPendingSampleCompletion(source, poses.Physical[item.PendingSlot], completeFrames[w], clock, deferRigidSkinning);
                }
                else if (updatedOut[w])
                {
                    if (completeFrames[w] is { } localFrame)
                        source[index] = source[index] with { LocalFrame = localFrame };
                    if (!deferRigidSkinning) previewLeaves.RemoveWorking(source[index].Object.Id);
                }
                if (updatedOut[w]) updatedInPhase3[index] = true;
            }

            RunBoundaryWorkers(workCount, maxDegree, ExecuteWorkItem, CommitWorkItem);
        }
    }

    private void BindSharedMotion(int index, SceneActorMotion motion, CancellationToken token)
    {
        var previous = entries[index]; var candidate = PrepareEntry(previous.Object, motion, CurrentFrame, token, editorObject: previous.EditorObject);
        CharacterAnimationController.SharedPreparedPhysicsSample? initial = null;
        try
        {
            bool has = sharedWorld!.ContainsActor(motion.ObjectId);
            if (motion.PhysicsEnabled && candidate.Controller!.SupportsPhysics)
            {
                initial = candidate.Controller.BeginSharedPhysicsSample(Math.Min(CurrentFrame, candidate.Controller.DurationFrames), motion.IkEnabled, motion.MorphsEnabled);
                candidate = candidate with { LocalFrame = SharedLocalFrame(candidate, initial.Complete(initial.BeforePhysicsBoneWorlds)) };
            }
            var next = (Entry[])entries.Clone(); next[index] = candidate;
            var prospective = Compose(next, null); // All topology/material failures precede solver membership changes.
            if (initial is not null)
            {
                var definition = PmxCharacterPhysicsAdapter.Convert(motion.Model).Definition;
                if (has) sharedWorld.ReplaceActor(motion.ObjectId, definition, candidate.Object.World, initial.BeforePhysicsBoneWorlds);
                else sharedWorld.AddActor(motion.ObjectId, definition, candidate.Object.World, initial.BeforePhysicsBoneWorlds);
                candidate.Controller!.CommitSharedSolve();
                AnchorStoppedActor(candidate, sharedWorld);
                candidate.Controller!.AttachSharedPhysics(sharedStatus!);
            }
            else if (has) sharedWorld.RemoveActor(motion.ObjectId);
            entries = next; published = prospective; states = CaptureStates(next, CurrentFrame); DurationFrames = Duration(next);
        }
        catch (Exception error)
        {
            if (sharedWorld!.IsFaulted) { MarkFault(error); sharedStatus!.IsFaulted = true; }
            Release(candidate); throw;
        }
        finally { initial?.Dispose(); }
        Release(previous);
    }
}
