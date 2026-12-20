// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class PmmProjectPlayback
{
    private readonly bool useSharedPhysics;
    private readonly bool requiresControlledPhysics;
    private readonly PmmPhysicsControlTracks physicsControls;
    private readonly Dictionary<(int Model, int PmmBone), int> sharedBoneMapping = [];
    private SharedCharacterPhysicsSession? pmmSharedWorld;
    private CharacterAnimationController.SharedPhysicsStatus? pmmSharedStatus;
    private readonly Dictionary<int, SharedCharacterPhysicsSession> pmmIndependentWorlds = [];
    private readonly Dictionary<int, CharacterAnimationController.SharedPhysicsStatus> pmmIndependentStatuses = [];
    private double pmmSharedAccumulator, pmmSharedSampleFrame;
    private PmmGravityNoise pmmGravityNoise = new();
    public bool UsesSharedPhysicsWorld => useSharedPhysics;
    public long SharedPhysicsStepCount => pmmSharedWorld?.StepCount ?? 0;
    private static Guid SharedActorId(int index) => new(index, 0, 0, new byte[8]);

    private bool RequiresPmmPhysicsControls(PmmDocument document)
    {
        if (document.Models.Any(model => model.BoneStates.Any(state => state.PhysicsDisabled)
            || model.InitialBoneKeyframes.Concat(model.BoneKeyframes).Any(key => key.PhysicsDisabled))) return true;
        if (document.Version == 1) return false;
        return document.Gravity.Keyframes.Count != 0 || physicsControls.SavedGravity.NoiseEnabled
            || physicsControls.GravityAt(0).NoiseEnabled
            || physicsControls.SavedGravity.WorldGravity != physicsControls.GravityAt(0).WorldGravity;
    }

    // The same boundary scheduler drives one shared world or one single-actor world per model.
    // Check object identity before initializing a new world: reusing an injected backend would
    // erase the first actor and turn independent physics into an accidental shared solver.
    private bool EnsurePmmPhysicsWorlds(double frame, bool saved)
    {
        if (pmmSharedStatus is not null) return false;
        var allocated = new HashSet<ICharacterPhysicsBackend>(ReferenceEqualityComparer.Instance);
        SharedCharacterPhysicsSession CreateWorld()
        {
            var backend = physicsFactory(SharedGravityAt(frame, saved), Plan.EffectivePhysics.GroundEnabled ? 0 : null)
                ?? throw new InvalidOperationException("PMM physics factory returned no backend.");
            if (retiredCoupledWorlds.Any(world => world.UsesBackend(backend)))
                throw new InvalidOperationException("A candidate PMM coupled world requires a newly owned backend.");
            if (!allocated.Add(backend)) throw new InvalidOperationException("Independent PMM physics requires a distinct backend instance for each model.");
            if (backend is not ICharacterPhysicsMutableBackend mutable)
            {
                var unsupported = new NotSupportedException("PMM dynamic controls require an incremental ICharacterPhysicsMutableBackend (gravity and body-mode updates).");
                PhysicsCleanup.DisposeAfterFailure(backend, unsupported);
                throw unsupported;
            }
            return new(mutable);
        }
        try
        {
            if (useSharedPhysics)
            {
                pmmSharedWorld = CreateWorld(); pmmSharedStatus = new(pmmSharedWorld.BackendName, pmmSharedWorld.Diagnostics);
            }
            else
            {
                foreach (var pair in entries.Where(pair => pair.Value.Source.Model.RigidBodies.Count > 0
                    || coupledSoftBodies && pair.Value.Source.Model.SoftBodies.Count > 0))
                {
                    var world = CreateWorld(); pmmIndependentWorlds.Add(pair.Key, world);
                    pmmIndependentStatuses.Add(pair.Key, new(world.BackendName, world.Diagnostics));
                }
                pmmSharedStatus = new("Independent PMM physics worlds", []);
            }
            pmmSharedSampleFrame = frame; pmmSharedAccumulator = 0;
            return true;
        }
        catch (Exception error) { DisposePmmPhysicsWorldsAfterFailure(error); throw; }
    }

    private SharedCharacterPhysicsSession PmmWorld(int id) => useSharedPhysics ? pmmSharedWorld! : pmmIndependentWorlds[id];
    private CharacterAnimationController.SharedPhysicsStatus PmmStatus(int id) => useSharedPhysics ? pmmSharedStatus! : pmmIndependentStatuses[id];
    private IEnumerable<CharacterAnimationController.SharedPhysicsStatus> PmmStatuses()
        => useSharedPhysics ? [pmmSharedStatus!] : pmmIndependentStatuses.Values;
    private void DisposePmmPhysicsWorlds()
    {
        var failures = new PhysicsCleanup.Failures();
        DisposePmmPhysicsWorlds(ref failures);
        failures.ThrowIfFailed();
    }

    private void DisposePmmPhysicsWorldsAfterFailure(Exception primary)
    {
        var failures = new PhysicsCleanup.Failures(primary);
        DisposePmmPhysicsWorlds(ref failures);
    }

    private void DisposePmmPhysicsWorlds(ref PhysicsCleanup.Failures failures)
    {
        var shared = pmmSharedWorld;
        var independent = pmmIndependentWorlds.Count == 0 ? null : pmmIndependentWorlds.Values.ToArray();
        pmmSharedWorld = null;
        pmmIndependentWorlds.Clear(); pmmIndependentStatuses.Clear(); pmmSharedStatus = null;
        failures.Dispose(shared);
        if (independent is not null)
            foreach (var world in independent) failures.Dispose(world);
    }

    private Vector3 SharedGravityAt(double frame, bool saved)
        => Plan.Document.Version == 1 ? Plan.EffectivePhysics.Gravity
            : (saved ? physicsControls!.SavedGravity : physicsControls!.GravityAt(frame)).WorldGravity;
    private PmmGravityPose SharedGravityPose(double frame, bool saved)
        => Plan.Document.Version == 1 ? new(9.8f,-Vector3.UnitY,false,0,Plan.EffectivePhysics.Gravity)
            : saved ? physicsControls!.SavedGravity : physicsControls!.GravityAt(frame);

    private void PrevalidateSharedPhysicsBindings()
    {
        foreach (var entry in entries.Values)
        {
            var source = entry.Source.Source;
            var keyBones = PmmMotionAdapter.ResolveTracks(source.InitialBoneKeyframes, source.BoneKeyframes, source.BoneNames.Count, "physics bone")
                .Where(pair => pair.Key.PhysicsDisabled).Select(pair => pair.Track);
            var savedBones = source.BoneStates.Select((state, index) => (state, index)).Where(pair => pair.state.PhysicsDisabled).Select(pair => pair.index);
            foreach (int bone in keyBones.Concat(savedBones).Distinct()) sharedBoneMapping.Add((source.Index, bone), MapBone(entry.Source, bone));
        }
    }

    private void EvaluatePmmShared(double frame, double elapsed, bool reset, bool ik, bool morphs, bool saved)
    {
        if (coupledSoftBodies && !buildingCoupledGraph && (reset || pmmSharedStatus is null
            || entries.Values.Any(entry => entry.Controller is null || entry.Saved != saved)))
        { RebuildCoupledPmmGraph(frame, ik, morphs, saved); return; }
        if (!reset && frame < CurrentFrame) throw new ArgumentOutOfRangeException(nameof(frame), "Use Seek to move a physical timeline backwards.");
        if (!reset && pmmSharedStatus is not null && (pmmSharedStatus.IsFaulted || PmmStatuses().Any(status => status.IsFaulted)))
            throw new InvalidOperationException("PMM physics failed; use Seek or Reset to recover every world before advancing.");
        if (!saved) elapsed = Math.Min(elapsed, Math.Max(0, (frame - CurrentFrame) / SceneAnimationSession.FramesPerSecond));
        bool created = EnsurePmmPhysicsWorlds(frame, saved);
        PreparePmmControllers(frame, saved, ik, morphs);
        bool restart = reset || created;
        var plan = restart ? default : PlaybackStepPlan.Create(pmmSharedAccumulator, elapsed);
        double grid = restart ? frame : pmmSharedSampleFrame;
        int tick = 0;
        Dictionary<int, int>? skipped = null;

        // The display may be ahead of the solve grid. Only the time left on the actor's
        // clock plus the pending fraction can fund the last independent rigid step.
        bool TryTakeLocalStep(int id)
        {
            var actor = entries[id].Controller!;
            if (actor.SoftBodiesEnabled || frame <= actor.DurationFrames) return true;
            double localElapsed = LocalElapsed(elapsed, actor.DurationFrames);
            if (tick <= PlaybackStepPlan.Create(pmmSharedAccumulator, localElapsed).Steps) return true;
            skipped ??= [];
            skipped[id] = skipped.GetValueOrDefault(id) + 1;
            return false;
        }

        Func<int, bool>? takeStep = !useSharedPhysics && !coupledSoftBodies && !saved ? TryTakeLocalStep : null;
        try
        {
            if (restart)
                EvaluatePmmSharedBoundary(new(frame, frame, BoundaryAction.Reset), ik, morphs, saved);
            else
                grid = plan.Execute(grid, frame, PlaybackTiming.ExplicitFrame, entries.Values, static entry => entry.Controller,
                    clock =>
                    {
                        if (clock.Step) tick++;
                        EvaluatePmmSharedBoundary(clock, ik, morphs, saved, clock.Step ? takeStep : null);
                    });
            PublishPlayback(frame, saved);
            pmmSharedAccumulator = plan.RemainderSeconds;
            pmmSharedSampleFrame = grid;
            var status = pmmSharedStatus!;
            status.IsFaulted = false;
            status.LastStepCount = plan.Steps;
            status.DiscardedSeconds = restart ? 0 : status.DiscardedSeconds + plan.DiscardedSeconds;
            foreach (var (id, independent) in pmmIndependentStatuses)
            {
                independent.LastStepCount = status.LastStepCount - (skipped?.GetValueOrDefault(id) ?? 0);
                independent.DiscardedSeconds = status.DiscardedSeconds;
                independent.IsFaulted = false;
            }
        }
        catch { pmmSharedStatus!.IsFaulted = true; foreach (var status in PmmStatuses()) status.IsFaulted = true; throw; }
    }

    private Dictionary<int, Matrix4x4> BuildPmmBoundaryOutsideParents(Entry entry, Dictionary<int, PmmOutsideParent> actorBindings,
        Func<Entry, int, IReadOnlyList<Matrix4x4>> resolveParentWorlds)
    {
        var outside = new Dictionary<int, Matrix4x4>(actorBindings.Count);
        foreach (var pair in actorBindings)
        {
            int sourceBone = MapBone(entry.Source, pair.Key);
            if (pair.Value.ModelIndex == -2)
            {
                if (sourceBone >= 0) outside.Add(sourceBone, Matrix4x4.CreateTranslation(entry.Source.Model.Bones[sourceBone].Position));
                continue;
            }
            var parent = entries[pair.Value.ModelIndex];
            int targetBone = MapBone(parent.Source, pair.Value.BoneIndex);
            var parentWorlds = resolveParentWorlds(parent, targetBone);
            outside.Add(sourceBone, parentWorlds[targetBone]);
        }
        return outside;
    }

    private void EvaluatePmmSharedBoundary(BoundaryClock clock, bool ik, bool morphs, bool saved,
        Func<int, bool>? takeLocalStep = null)
    {
        double frame = clock.Frame;
        bool reset = clock.Reset;
        bool Frozen(CharacterAnimationController actor) => !saved && clock.CanFreeze(actor);
        uint integer = (uint)Math.Floor(frame);
        var bindings = entries.ToDictionary(pair => pair.Key, pair => ParentsAt(pair.Value.Source.Source, integer, saved));
        var order = new List<int>(); var visiting = new HashSet<int>(); var done = new HashSet<int>();
        void Visit(int id)
        {
            if (done.Contains(id)) return;
            if (!visiting.Add(id)) throw new InvalidDataException("PMM outside-parent model dependency cycle.");
            foreach (var parent in bindings[id].Values.Where(p => p.ModelIndex >= 0)) Visit(parent.ModelIndex);
            visiting.Remove(id); done.Add(id); order.Add(id);
        }
        foreach (int id in entries.OrderBy(pair => pair.Value.Source.Source.TransformOrderIndex).Select(pair => pair.Key)) Visit(id);
        if (coupledSoftBodies)
        {
            var preview = new Dictionary<int, Matrix4x4[]>();
            foreach (int id in order)
            {
                var entry = entries[id]; var controller = entry.Controller!;
                var outside = BuildPmmBoundaryOutsideParents(entry, bindings[id], (parent, _) => preview[parent.Source.Source.Index]);
                var disabled = physicsControls.DisabledBonesAt(id, frame, saved).Select(bone => sharedBoneMapping[(id, bone)]).ToHashSet();
                preview.Add(id, controller.PreviewCoupledBoundary(saved ? 0 : Math.Min(frame, controller.DurationFrames), ik, morphs,
                    outside, disabled, Frozen(controller),
                    TrackWindowsAt(id, entry.Source, saved ? 0 : frame, saved)));
            }
        }
        var pending = new List<PendingPmmActor>();
        var pendingById = new Dictionary<int, PendingPmmActor>();
        var softOnlyById = new Dictionary<int, (CharacterAnimationController.SharedPreparedPhysicsSample Pose, bool Frozen)>();
        var phase1Outside = new Dictionary<int, Dictionary<int, Matrix4x4>>();
        var nonPhysicalAttached = new Dictionary<int, (double Local, bool SampleFrozen)>();
        try
        {
            foreach (int id in order)
            {
                var entry = entries[id]; var controller = entry.Controller!;
                var outside = BuildPmmBoundaryOutsideParents(entry, bindings[id], (parent, targetBone) =>
                {
                    int parentId = parent.Source.Source.Index;
                    if (pendingById.TryGetValue(parentId, out var physical))
                        return physical.Pose.WorldsForChild(targetBone, reset);
                    return softOnlyById.TryGetValue(parentId, out var soft)
                        ? soft.Pose.BeforePhysicsBoneWorlds : parent.Controller!.BoneWorldMatrices;
                });
                phase1Outside[id] = outside;
                controller.HasOutsideParentTrack = entry.Source.Source.OutsideParentSubjectBoneIndices.Count != 0;
                bool frozen = Frozen(controller);
                bool projectCoupled = clock.Action == BoundaryAction.CompleteEnd && frozen && controller.UsesCoupledSoftBodies;
                var windows = TrackWindowsAt(id, entry.Source, saved ? 0 : frame, saved);
                bool trackWindowChanged = !projectCoupled && controller.SetOutsideParentTrackWindows(windows);
                double local = saved ? 0 : Math.Min(frame, controller.DurationFrames);
                bool hasBindings = bindings[id].Values.Any(p => p.ModelIndex >= 0);
                if (!(controller.SupportsPhysics || coupledSoftBodies && controller.SupportsSoftBodies))
                {
                    bool sampleFrozen = frozen && !controller.RequiresFullEvaluationForFrozenOutsideParents(outside, trackWindowChanged);
                    if (sampleFrozen) controller.RefreshSharedFrozenOutsideParents(outside);
                    else controller.SetOutsideParents(outside);
                    if (controller.SoftBodiesEnabled)
                    {
                        controller.AttachSharedPhysics(pmmSharedStatus!);
                        var softPreparation = controller.BeginSharedPhysicsSample(local, ik, morphs, frozen: sampleFrozen);
                        softOnlyById[id] = (softPreparation, frozen);
                    }
                    else
                    {
                        var pose = controller.SampleAt(local, ik, morphs); entry.Frame = PmmSharedLocalFrame(entry, pose);
                        if (hasBindings) nonPhysicalAttached[id] = (local, sampleFrozen);
                    }
                    continue;
                }
                var disabled = physicsControls!.DisabledBonesAt(id, frame, saved).Select(bone => sharedBoneMapping[(id, bone)]).ToHashSet();
                var preparation = projectCoupled
                    ? controller.ProjectCoupledParent(ik, morphs, disabled, outside, windows)
                    : controller.BeginWorldSample(local, ik, morphs, disabled, frozen, outside, trackWindowChanged);
                // Complete the terminal pose without integrating a partial tick. Already frozen
                // actors keep the usual kinematic step so moving attachments still propagate.
                var actorClock = !frozen && takeLocalStep?.Invoke(id) == false
                    ? clock with { Action = BoundaryAction.Reflect, StoppedThrough = controller.DurationFrames }
                    : clock;
                var input = preparation.CreateActorSample(SharedActorId(id), disabled,
                    applyImpulses: actorClock.Step, displayOnly: actorClock.IsDisplayOnly(frozen, controller.DurationFrames));
                var actor = new PendingPmmActor(id, preparation, input, actorClock);
                pending.Add(actor);
                pendingById[id] = actor;
                var world = PmmWorld(id);
                if (!world.ContainsActor(input.ActorId))
                    world.AddActor(input.ActorId, PmxCharacterPhysicsAdapter.Convert(entry.Source.Model).Definition, Matrix4x4.Identity, input.BeforePhysicsBoneWorlds);
                controller.AttachSharedPhysics(PmmStatus(id));
            }
            var results = ResolvePmmWorlds(pending, clock, saved);
            var updatedInPhase3 = new HashSet<int>();
            foreach (int id in order)
            {
                var entry = entries[id]; var controller = entry.Controller!;
                bool hasPhase3Parent = bindings[id].Values.Any(p => p.ModelIndex >= 0
                    && (updatedInPhase3.Contains(p.ModelIndex)
                        || (pendingById.ContainsKey(p.ModelIndex)
                            && entries[p.ModelIndex].Controller!.IsBoneAffectedByAfterPhysics(MapBone(entries[p.ModelIndex].Source, p.BoneIndex)))));
                Dictionary<int, Matrix4x4>? afterOutside = null;
                if (hasPhase3Parent)
                {
                    var postOutside = BuildPmmBoundaryOutsideParents(entry, bindings[id], (parent, _) =>
                        pendingById.TryGetValue(parent.Source.Source.Index, out var physical)
                            ? physical.Pose.CompletedWorlds : parent.Controller!.BoneWorldMatrices);
                    if (!CharacterAnimationController.OutsideParentsEqual(phase1Outside[id], postOutside))
                        afterOutside = postOutside;
                }
                if (pendingById.TryGetValue(id, out var item))
                {
                    entry.Frame = PmmSharedLocalFrame(entry, item.Pose.Complete(results[item.Input.ActorId],
                        PmmSoftRigidWorlds(id), item.Clock.SoftElapsed(item.Input.Frozen), afterOutside));
                    if (item.Clock.Reset || item.Clock.Step) controller.CommitSharedSolve();
                    if (!saved && !item.Input.Frozen)
                        controller.AnchorStoppedActor(PmmWorld(id), item.Input.ActorId);
                    if (afterOutside is not null) updatedInPhase3.Add(id);
                }
                else if (softOnlyById.TryGetValue(id, out var softItem))
                {
                    entry.Frame = PmmSharedLocalFrame(entry, softItem.Pose.Complete(softItem.Pose.BeforePhysicsBoneWorlds, [],
                        clock.SoftElapsed(softItem.Frozen), afterOutside));
                    if (afterOutside is not null) updatedInPhase3.Add(id);
                }
                else if (afterOutside is not null && nonPhysicalAttached.TryGetValue(id, out var info))
                {
                    bool fullAfter = info.SampleFrozen
                        && controller.RequiresFullEvaluationForFrozenOutsideParents(afterOutside, trackWindowChanged: false);
                    if (info.SampleFrozen && !fullAfter) controller.RefreshSharedFrozenOutsideParents(afterOutside);
                    else controller.SetOutsideParents(afterOutside);
                    entry.Frame = PmmSharedLocalFrame(entry, controller.SampleAt(info.Local, ik, morphs));
                    updatedInPhase3.Add(id);
                }
            }
        }
        finally
        {
            foreach (var item in pending) item.Pose.Dispose();
            foreach (var item in softOnlyById.Values) item.Pose.Dispose();
        }
    }

    private readonly record struct PendingPmmActor(int Id, CharacterAnimationController.SharedPreparedPhysicsSample Pose,
        SharedPhysicsActorSample Input, BoundaryClock Clock);

    private Dictionary<Guid, Matrix4x4[]> ResolvePmmWorlds(List<PendingPmmActor> pending, BoundaryClock clock, bool saved)
    {
        Vector3? gravity = null;
        if (!clock.DisplayOnly)
        {
            var gravityPose = SharedGravityPose(clock.Frame, saved);
            if (clock.Reset) pmmGravityNoise.Reset(gravityPose);
            gravity = clock.Reset ? pmmGravityNoise.Current : pmmGravityNoise.Advance(gravityPose, clock.Step ? CharacterPhysicsSession.FixedStepSeconds : 0);
            foreach (var entry in entries.Values)
                if (entry.Controller!.SoftBodiesEnabled) entry.Controller.SetSoftBodyGravity(gravity.Value);
        }
        var results = new Dictionary<Guid, Matrix4x4[]>();
        // A group's samples can only reach its own world. Noise is sampled once for the scene,
        // not once per actor; separate worlds therefore receive the identical acceleration.
        (SharedCharacterPhysicsSession World, SharedPhysicsActorSample[] Samples, BoundaryClock Clock)[] batches = useSharedPhysics
            ? [(pmmSharedWorld!, pending.Select(item => item.Input).ToArray(), clock)]
            : pending.Select(item => (PmmWorld(item.Id), new[] { item.Input }, item.Clock)).ToArray();
        foreach (var batch in batches)
        {
            var world = batch.World; var samples = batch.Samples;
            var cloth = coupledSoftBodies && !clock.DisplayOnly
                ? pending.Where(item => ReferenceEquals(PmmWorld(item.Id), world) && entries[item.Id].Controller!.SupportsSoftBodies).ToArray()
                : [];
            var targets = !clock.Reset && cloth.Length != 0
                ? cloth.Select(item => entries[item.Id].Controller!.PrepareCoupledTargets(item.Pose)).ToArray() : null;
            if (clock.Reset) world.ResetAll(samples);
            for (int i = 0; i < cloth.Length; i++)
            {
                var item = cloth[i];
                var controller = entries[item.Id].Controller!;
                if (clock.Reset)
                    controller.ResetSharedCoupledSoftBodies(world, item.Input.ActorId, Matrix4x4.Identity, item.Pose);
                var pins = clock.Reset ? controller.PrepareCoupledTargets(item.Pose) : targets![i];
                controller.PublishCoupledTargets(pins, item.Input.Frozen, clock.Step || clock.Reset);
            }
            foreach (var result in batch.Clock.Resolve(world, samples, gravity)) results.Add(result.Key, result.Value);
        }
        return results;
    }

    private OriginalFrameScene PmmSharedLocalFrame(Entry entry, (OriginalStyleScene Surface, OriginalOutlineData Outline) pose)
        => new(pose.Surface, pose.Outline, entry.Rest.OutlineOptions, materials: PmxOriginalFrameAdapter.FromEvaluatedMaterials(entry.Source.Model, pose.Surface, pose.Outline)
            .Select(flags => flags with { CastSelfShadow = flags.CastSelfShadow && (Plan.Document.Version == 1 || entry.Source.Source.SelfShadowEnabled), ReceiveSelfShadow = flags.ReceiveSelfShadow && (Plan.Document.Version == 1 || entry.Source.Source.SelfShadowEnabled) }));
}
