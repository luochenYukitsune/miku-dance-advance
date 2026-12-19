// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    private SharedPhysicsStatus? sharedPhysicsStatus;
    // Only an unpublished rigid boundary may own this bone-only clock. The final complete sample
    // replaces its stale skin before SceneAnimationSession publishes; failures retire that owner.
    private double? sharedRigidBoneFrame;
    internal bool HasUnpublishedRigidBonePose => sharedRigidBoneFrame.HasValue;

    // Completion belongs to this controller and its immutable palette. A skin cache miss
    // or a new track window does not erase the solved locals needed for reprojection.
    private IReadOnlyList<Matrix4x4>? completedEnd;
    internal bool HasFinalBonePose => ReferenceEquals(completedEnd, BoneWorldMatrices);

    private void StoreCompletedBones(double frame, Matrix4x4[] worlds)
    {
        BoneWorldMatrices = Array.AsReadOnly(worlds);
        RecordCompletion(frame);
    }

    private void RecordCompletion(double frame)
        => completedEnd = frame == DurationFrames ? BoneWorldMatrices : null;

    internal bool CanFreezeAt(double through, bool realtime = false)
        => through >= DurationFrames && HasFinalBonePose && !(realtime && PhysicsEnabled);

    // A frozen IK chain can reuse completed bones or reevaluate them against a moving
    // parent. Only the attachment has the same meaning on both sides of the IK solve.
    private Matrix4x4? RootAttachment => animator.FrozenRootAttachment(outsideParents, attachmentPose);

    internal void AnchorStoppedActor(SharedCharacterPhysicsSession world, Guid id)
    {
        if (HasFinalBonePose && RootAttachment is { } attachment)
            world.SetFrozenRoot(id, attachment);
    }

    private sealed record DeferredRigidPose(double Frame, bool Ik, bool Morphs, PreparedMorphs Prepared,
        Matrix4x4[] Worlds, IReadOnlyList<Matrix4x4> PublishedWorldView);
    private DeferredRigidPose? deferredRigidPose;
    private Matrix4x4[]? sharedReflectionBuffer;
    private Matrix4x4[]? sharedBeforeBuffer;
    internal bool HasDeferredRigidPose => deferredRigidPose is not null;
    internal double? DeferredRigidPoseFrame => deferredRigidPose?.Frame;

    // The scene must flush before changing controls/attachments or discard the entire
    // controller on seek/reset/fault. Discarding this record is not a physics replay.
    internal void DiscardDeferredRigidPose() => deferredRigidPose = null;

    internal (OriginalStyleScene Surface, OriginalOutlineData Outline) CompleteDeferredRigidPose(double expectedFrame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var deferred = deferredRigidPose ?? throw new InvalidOperationException("No deferred physical pose is available.");
        if (expectedFrame != deferred.Frame || sharedRigidBoneFrame != deferred.Frame || sampledFrame is not null
            || outsideParents is not null || !ReferenceEquals(BoneWorldMatrices, deferred.PublishedWorldView))
            throw new InvalidOperationException("The deferred physical pose no longer matches the current boundary.");
        // This does not evaluate animation, replay impulses, or touch the solver. Store owns
        // all normal morph, visibility, scene and cache publication, just as full completion.
        var sample = animator.SkinCompletedPhysicsWorlds(deferred.Worlds, deferred.Prepared.Pose);
        var result = Store(sample, deferred.Frame, deferred.Ik, deferred.Morphs, deferred.Prepared);
        deferredRigidPose = null;
        return result;
    }
    internal sealed class SharedPhysicsStatus(string backendName, IReadOnlyList<string> diagnostics)
    {
        public string BackendName { get; } = backendName + " (shared world)";
        public IReadOnlyList<string> Diagnostics { get; } = diagnostics;
        public int LastStepCount { get; set; }
        public double DiscardedSeconds { get; set; }
        public bool IsFaulted { get; set; }
    }
    internal void AttachSharedPhysics(SharedPhysicsStatus status)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(status);
        if (physics is not null) throw new InvalidOperationException("Disable independent physics before joining a shared world.");
        sharedPhysicsStatus = status;
    }
    internal void DetachSharedPhysics()
    {
        sharedPhysicsStatus = null;
        lastSolvedWorlds = null;
    }

    // Phase one reads the last solved post-physics parent. Completions replace the
    // immutable bone palette, so multiple display samples can retain it without a copy.
    private IReadOnlyList<Matrix4x4>? lastSolvedWorlds;
    internal void CommitSharedSolve() => lastSolvedWorlds = BoneWorldMatrices;

    // A stopped, unattached, nonphysical actor cannot change during another actor's gesture.
    // Keep only a fully completed pose: partial bone work and old attachment anchors must still
    // pass through the established boundary so a stale display cannot be mistaken for a full sample.
    internal bool CanRetainCompleteRigidInteractivePose(double frame, bool ik, bool morphs)
        => !disposed && physics is null && !SoftBodiesEnabled && model.SoftBodies.Count == 0
        && frame == DurationFrames && sampledFrame == frame && sampledIk == ik && sampledMorphs == morphs
        && sampledPose is not null && BoneWorldMatrices.Count == model.Bones.Count
        && sharedRigidBoneFrame is null && outsideParents is null && outsideParentTrackWindows is null
        && !frozenReprojector.HasAnyFrozenState;

    // Called only after the ordered boundary refreshed this stopped attachment. A changed
    // parent invalidates sampledFrame/sampledPose; a bones-only completion cannot satisfy
    // this proof. Keep the existing complete local scene and its frozen anchor together.
    internal bool HasCompleteRigidFrozenAttachmentPose(double frame, bool ik, bool morphs,
        IReadOnlyDictionary<int, Matrix4x4> parents)
        => !disposed && !PhysicsEnabled && model.SoftBodies.Count == 0
        && frame == DurationFrames && sampledFrame == frame && sampledIk == ik && sampledMorphs == morphs
        && sampledPose is not null && sharedRigidBoneFrame is null && BoneWorldMatrices.Count == model.Bones.Count
        && parents.Count != 0 && OutsideParentsEqual(outsideParents, parents);

    /// <summary>PMM can change outside-parent slots on a stopped actor. Rebase its completed physical
    /// pose through old/new attachment frames, then keep that pose as the new frozen anchor.</summary>
    internal bool RefreshSharedFrozenOutsideParents(IReadOnlyDictionary<int, Matrix4x4> parents, bool deferSkinning = false)
    {
        var next = CopyOutsideParents(parents);
        var previous = outsideParents;
        if (deferSkinning)
        {
            if (SoftBodiesEnabled || !HasFinalBonePose)
                throw new InvalidOperationException("Deferred frozen attachment refresh requires a completed rigid final pose.");
            if (OutsideParentsEqual(previous, next)) return false;
            var anchor = frozenReprojector.ResolveAnchor(BoneWorldMatrices, outsideParents);
            StoreCompletedBones(DurationFrames, frozenReprojector.FrozenWorlds(anchor, next, attachmentPose, DurationFrames));
            outsideParents = next; frozenReprojector.CommitBoneAnchor(anchor);
            sharedRigidBoneFrame = DurationFrames; sampledFrame = null; sampledPose = null;
            return false;
        }
        if ((next?.Count ?? 0) == (previous?.Count ?? 0)
            && (next is null || next.Keys.All(key => previous!.ContainsKey(key))))
        {
            var before=sampled.Surface;
            if (next is not null) RefreshFrozenOutsideParents(next);
            return !ReferenceEquals(before,sampled.Surface);
        }
        if (!HasFinalBonePose || sampledFrame != DurationFrames || BoneWorldMatrices.Count != model.Bones.Count)
            throw new InvalidOperationException("Changing frozen attachment slots needs a completed final pose.");
        RefreshFrozenPose(next);
        return true;
    }

    internal bool CanDeferFrozenAttachmentBoundary(
        IReadOnlyList<SceneOutsideParentBinding> bindings,
        IReadOnlyList<ScenePmmGroundOutsideParent> groundParents,
        bool trackWindowChanged)
        => frozenReprojector.CanDeferFrozenAttachmentBoundary(
            outsideParents, attachmentPose, SoftBodiesEnabled, HasFinalBonePose, bindings, groundParents, trackWindowChanged);

    internal bool RequiresFullEvaluationForFrozenOutsideParents(IReadOnlyDictionary<int, Matrix4x4>? next, bool trackWindowChanged)
        => CharacterFrozenAttachmentReprojector.RequiresFullEvaluationForFrozenOutsideParents(outsideParents, next, trackWindowChanged);

    private HashSet<int>? afterPhysicsIkAffectedBones;
    private HashSet<int> AfterPhysicsIkAffectedBones => afterPhysicsIkAffectedBones ??= BuildAfterPhysicsIkAffectedBones();
    private HashSet<int> BuildAfterPhysicsIkAffectedBones()
    {
        var set = new HashSet<int>();
        for (int i = 0; i < model.Bones.Count; i++)
        {
            var bone = model.Bones[i];
            if (!bone.Flags.HasFlag(PmxBoneFlags.Ik) || !bone.Flags.HasFlag(PmxBoneFlags.DeformAfterPhysics)) continue;
            if ((uint)bone.IkTargetBoneIndex < (uint)model.Bones.Count) set.Add(bone.IkTargetBoneIndex);
            foreach (var link in bone.IkLinks)
                if ((uint)link.BoneIndex < (uint)model.Bones.Count) set.Add(link.BoneIndex);
        }
        return set;
    }

    internal bool IsBoneAffectedByAfterPhysics(int boneIndex)
    {
        if ((uint)boneIndex >= (uint)model.Bones.Count) return false;
        var visited = new HashSet<int>();
        var stack = new Stack<int>();
        stack.Push(boneIndex);
        while (stack.Count > 0)
        {
            int current = stack.Pop();
            if (!visited.Add(current)) continue;
            var bone = model.Bones[current];
            if (bone.Flags.HasFlag(PmxBoneFlags.DeformAfterPhysics)) return true;
            if ((uint)bone.ParentIndex < (uint)model.Bones.Count) stack.Push(bone.ParentIndex);
            if ((bone.Flags & (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate)) != 0
                && (uint)bone.AppendBoneIndex < (uint)model.Bones.Count)
                stack.Push(bone.AppendBoneIndex);
        }
        return AfterPhysicsIkAffectedBones.Count > 0 && AfterPhysicsIkAffectedBones.Overlaps(visited);
    }

    private int[] FilterDrivenBones(IReadOnlySet<int>? disabledBoneIndices)
    {
        if (disabledBoneIndices is null || disabledBoneIndices.Count == 0) return defaultDrivenBoneIndices;
        foreach (int index in disabledBoneIndices)
            if ((uint)index >= (uint)model.Bones.Count)
                throw new ArgumentException("Invalid disabled physics bone.", nameof(disabledBoneIndices));
        var filtered = new List<int>(defaultDrivenBoneIndices.Length);
        for (int i = 0; i < defaultDrivenBoneIndices.Length; i++)
        {
            int bone = defaultDrivenBoneIndices[i];
            if (!disabledBoneIndices.Contains(bone)) filtered.Add(bone);
        }
        return filtered.Count == 0 ? [] : filtered.ToArray();
    }

    private static readonly IReadOnlySet<int> EmptyIntSet = new HashSet<int>();

    private (Matrix4x4[] World, FrozenAttachmentPose? Attachments, MorphPose? Morphs) RebuildFrozenPalette(
        bool ik, bool morphs, IReadOnlySet<int> disabled, IReadOnlyDictionary<int, Matrix4x4>? parents,
        IReadOnlyDictionary<int, OutsideParentTrackWindow>? windows, bool capture)
    {
        var options = Evaluation(DurationFrames, ik, morphs) with
        {
            OutsideParents = parents, OutsideParentTrackWindows = windows,
            PhysicsDrivenBoneIndices = FilterDrivenBones(disabled), CaptureFrozenAttachments = capture
        };
        var palette = animator.SampleWorldPalette(DurationFrames, options, attachmentPose);
        return (palette.World, palette.Attachments, options.Morphs);
    }

    // Active bodies need animation before physics. Stopped bodies are kinematic targets
    // and must start the tick with the completed pose, including any changed PMM window.
    internal SharedPreparedPhysicsSample BeginWorldSample(double frame, bool ik, bool morphs,
        IReadOnlySet<int> disabled, bool frozen, Dictionary<int, Matrix4x4>? parents, bool trackWindowChanged,
        IReadOnlyDictionary<int, BoneLocalTransform>? overrides = null)
    {
        if (!frozen) SetOutsideParents(parents);
        else if (RequiresFullEvaluationForFrozenOutsideParents(parents, trackWindowChanged))
        {
            var next = CopyOutsideParents(parents);
            var palette = RebuildFrozenPalette(ik, morphs, disabled, next, outsideParentTrackWindows, capture: true);
            if (SoftBodiesEnabled)
            {
                var sample = animator.SkinWorldPose(palette.World, palette.Morphs);
                sample.Attachments = palette.Attachments;
                RefreshFrozenPose(next, sample);
            }
            else StoreBonePalette(DurationFrames, palette.World, palette.Attachments);
            outsideParents = next;
        }
        else if (parents is not null || outsideParents is not null)
            RefreshSharedFrozenOutsideParents(parents ?? [], deferSkinning: !SoftBodiesEnabled);
        return BeginSharedPhysicsSample(frame, ik, morphs, disabled, frozen, overrides);
    }

    /// <summary>Prepares all morph channels and animation-before-physics before the world can mutate.</summary>
    internal SharedPreparedPhysicsSample BeginSharedPhysicsSample(double frame, bool enableIk, bool enableMorphs,
        IReadOnlySet<int>? disabledBoneIndices = null, bool frozen = false,
        IReadOnlyDictionary<int, BoneLocalTransform>? localBoneOverrides = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ValidateFrame(frame); frame = Math.Min(frame, DurationFrames);
        if (physics is not null) throw new InvalidOperationException("An independent solver is already attached.");
        return PreparePhysicsSample(frame, enableIk, enableMorphs, disabledBoneIndices, frozen, localBoneOverrides);
    }

    // Independent realtime ticks and shared worlds use the same animation phases and scratch buffers.
    private SharedPreparedPhysicsSample PreparePhysicsSample(double frame, bool enableIk, bool enableMorphs,
        IReadOnlySet<int>? disabledBoneIndices = null, bool frozen = false,
        IReadOnlyDictionary<int, BoneLocalTransform>? localBoneOverrides = null)
    {
        disabledBoneIndices ??= EmptyIntSet;
        int[] driven = FilterDrivenBones(disabledBoneIndices);
        PreparedMorphs prepared;
        using (PoseEvaluationMetrics.Measure("actor.prepare.morphs"))
            prepared = PrepareMorphs(frame, enableMorphs);
        var options = Evaluation(frame, enableIk, enableMorphs) with
            { PhysicsDrivenBoneIndices = driven, LocalBoneOverrides = localBoneOverrides };
        bool canDeferPreview = !frozen && localBoneOverrides is null && outsideParents is null
            && frame < DurationFrames && model.RigidBodies.Count != 0 && model.SoftBodies.Count == 0 && !SoftBodiesEnabled;
        if (frozen)
        {
            if (!HasFinalBonePose || frame != DurationFrames || BoneWorldMatrices.Count != model.Bones.Count) throw new InvalidOperationException("A frozen actor needs a previously completed pose.");
            return new(this, frame, enableIk, enableMorphs, prepared, null, BoneWorldMatrices.ToArray(), driven, null, false);
        }
        // Phase-one parents and soft targets can still read this snapshot while other
        // actors complete. Keep it separate from the evaluator's mutable world until disposal.
        var before = Interlocked.Exchange(ref sharedBeforeBuffer, null) ?? new Matrix4x4[model.Bones.Count];
        CharacterPhysicsSample? evaluation = null;
        try
        {
            using (PoseEvaluationMetrics.Measure("actor.prepare.bones"))
                evaluation = animator.BeginPhysicsSampleCore(frame, options, before);
            return new(this, frame, enableIk, enableMorphs, prepared, evaluation, evaluation.BeforePhysicsSnapshot, driven, options, canDeferPreview);
        }
        catch
        {
            evaluation?.Dispose();
            Interlocked.CompareExchange(ref sharedBeforeBuffer, before, null);
            throw;
        }
    }

    internal sealed class SharedPreparedPhysicsSample(CharacterAnimationController owner, double frame, bool ik, bool morphs,
        PreparedMorphs prepared, CharacterPhysicsSample? evaluation, Matrix4x4[] before, int[] driven, CharacterEvaluationOptions? activeOptions,
        bool canDeferPreview) : IDisposable
    {
        // A frozen coupled actor can supply a parent on another actor's intermediate
        // end. Keep its projection on this boundary, away from the live collision skin.
        internal Func<IReadOnlyDictionary<int, Matrix4x4>, Matrix4x4[]>? ProjectFrozen { get; init; }
        private Matrix4x4[]? projectedWorlds;
        internal IReadOnlyList<Matrix4x4> CompletedWorlds => projectedWorlds ?? owner.BoneWorldMatrices;
        private bool completed;
        private Matrix4x4[]? reflectionBuffer;
        private Matrix4x4[]? borrowedBefore = evaluation is null ? null : before;

        // The evaluator consumes these matrices before the boundary releases this sample.
        // A nested preparation borrows a separate buffer and public snapshots keep ownership.
        internal Matrix4x4[]? ReflectionDestination => evaluation is null ? null : reflectionBuffer ??=
            Interlocked.Exchange(ref owner.sharedReflectionBuffer, null) ?? new Matrix4x4[BeforePhysicsBoneWorlds.Length];
        public Matrix4x4[] BeforePhysicsBoneWorlds { get; } = before;
        // A completed target has no pending post-physics evaluation. The world must
        // never freeze a still-pending palette, even on a slot transition.
        internal bool IsFrozen => evaluation is null;

        private Matrix4x4[]? initialWorlds;

        // Called in dependency order, after this sample is prepared and before the solve.
        // A frozen palette already includes post-physics work, even for a temporary
        // coupled projection. Only an active late bone has to look back one solve.
        internal IReadOnlyList<Matrix4x4> WorldsForChild(int bone, bool reset)
        {
            if (IsFrozen || !owner.IsBoneAffectedByAfterPhysics(bone)) return BeforePhysicsBoneWorlds;
            if (!reset && owner.lastSolvedWorlds is { } solved) return solved;
            // A reset or newly attached controller has no usable previous solve.
            // Evaluate the initial late bones once with this exact sample's inputs.
            return initialWorlds ??= owner.animator.SampleBoneWorldMatrices(frame, activeOptions);
        }

        internal SharedPhysicsActorSample CreateActorSample(Guid id, IReadOnlySet<int> disabled,
            bool applyImpulses, bool displayOnly) => new(id, BeforePhysicsBoneWorlds)
        {
            ReflectionDestination = ReflectionDestination,
            RootAttachment = IsFrozen ? owner.RootAttachment : null,
            DisplayOnly = displayOnly, Frozen = IsFrozen, DisabledBoneIndices = disabled,
            Impulses = applyImpulses && !IsFrozen && !displayOnly ? Impulses : []
        };

        public SceneVertex[] BeforePhysicsVertices() => owner.animator.SkinWorldPose(BeforePhysicsBoneWorlds, prepared.Pose).Vertices;
        public CharacterBodyImpulse[] Impulses => CreateBodyImpulses(prepared.Channels.Impulses);
        /// <summary>Unpublished rigid intermediate boundary. Retain the completed bone snapshot for
        /// outside parents while deferring the rigid skin, scene and outline until the final boundary.</summary>
        public void CompleteRigidBoneWorlds(Matrix4x4[] worlds, IReadOnlyDictionary<int, Matrix4x4>? afterPhysicsOutsideParents = null)
            => CompleteRigidBoneWorldsCore(worlds, deferPreview: false, afterPhysicsOutsideParents);

        // Only a non-frozen, unattached physical leaf may remain incomplete across preview
        // advances. The caller proves leaf status and scene-wide rigid-only status.
        public void CompleteRigidBoneWorldsAndDefer(Matrix4x4[] worlds, IReadOnlyDictionary<int, Matrix4x4>? afterPhysicsOutsideParents = null)
        {
            if (!canDeferPreview || evaluation is null)
                throw new InvalidOperationException("Deferred preview requires an active unattached rigid physical sample before its end.");
            CompleteRigidBoneWorldsCore(worlds, deferPreview: true, afterPhysicsOutsideParents);
        }

        private void CompleteRigidBoneWorldsCore(Matrix4x4[] worlds, bool deferPreview,
            IReadOnlyDictionary<int, Matrix4x4>? afterPhysicsOutsideParents = null)
        {
            if (completed) throw new InvalidOperationException("A shared animation sample can only be completed once.");
            if (owner.SoftBodiesEnabled)
                throw new InvalidOperationException("Deferred skinning requires a rigid-only sample.");
            completed = true;
            Dictionary<int, Matrix4x4>? nextParents = null;
            bool updatedParents = false;
            if (afterPhysicsOutsideParents is not null)
            {
                nextParents = owner.CopyOutsideParents(afterPhysicsOutsideParents);
                updatedParents = !OutsideParentsEqual(owner.outsideParents, nextParents);
            }
            if (evaluation is null && updatedParents)
            {
                var anchor = owner.frozenReprojector.ResolveAnchor(owner.BoneWorldMatrices, owner.outsideParents);
                owner.StoreCompletedBones(frame, owner.frozenReprojector.FrozenWorlds(anchor, nextParents, owner.attachmentPose, owner.DurationFrames));
                owner.outsideParents = nextParents; owner.frozenReprojector.CommitBoneAnchor(anchor);
                owner.sampledFrame = null; owner.sampledPose = null; owner.sampledMorphsPreparation = null;
                owner.sharedRigidBoneFrame = frame;
                owner.deferredRigidPose = deferPreview
                    ? new(frame, ik, morphs, prepared, owner.BoneWorldMatrices.ToArray(), owner.BoneWorldMatrices) : null;
                return;
            }
            // Frozen actors retain their already completed pose, including attachment rebasing.
            // Re-running animation/IK would replace the immutable physical anchor with authored data.
            var finalWorlds = evaluation is null ? worlds.ToArray()
                : evaluation.CompleteBoneWorldMatrices(worlds, driven, updatedParents ? nextParents : null);
            if (evaluation is not null) owner.attachmentPose = evaluation.Attachments;
            owner.StoreCompletedBones(frame, finalWorlds);
            if (updatedParents) owner.outsideParents = nextParents;
            // A partial completion has no matching skin cache. No caller may reuse the previous
            // sampled scene at this clock if the surrounding initialization fails or is interrupted.
            owner.sampledFrame = null; owner.sampledPose = null; owner.sampledMorphsPreparation = null;
            owner.sharedRigidBoneFrame = frame;
            owner.deferredRigidPose = deferPreview
                ? new(frame, ik, morphs, prepared, finalWorlds, owner.BoneWorldMatrices) : null;
            if (evaluation is not null) owner.frozenReprojector.Clear();
        }
        public (OriginalStyleScene Surface, OriginalOutlineData Outline) Complete(Matrix4x4[] worlds,
            Matrix4x4[]? rigidWorlds = null, double? softElapsed = null,
            IReadOnlyDictionary<int, Matrix4x4>? afterPhysicsOutsideParents = null)
        {
            if (completed) throw new InvalidOperationException("A shared animation sample can only be completed once.");
            completed = true;
            if (ProjectFrozen is not null)
            {
                projectedWorlds = afterPhysicsOutsideParents is null ? BeforePhysicsBoneWorlds : ProjectFrozen(afterPhysicsOutsideParents);
                return owner.sampled;
            }
            Dictionary<int, Matrix4x4>? nextParents = null;
            bool updatedParents = false;
            if (afterPhysicsOutsideParents is not null)
            {
                nextParents = owner.CopyOutsideParents(afterPhysicsOutsideParents);
                updatedParents = !OutsideParentsEqual(owner.outsideParents, nextParents);
            }
            if (evaluation is null && updatedParents)
            {
                if (owner.SoftBodiesEnabled && nextParents is not null)
                {
                    var softPrevious = owner.sharedSoftRigidWorlds;
                    owner.sharedSoftRigidWorlds = rigidWorlds;
                    try
                    {
                        var softResult = owner.RefreshSharedFrozenOutsideParents(nextParents, deferSkinning: false)
                            ? owner.sampled
                            : owner.StoreVertices(
                                owner.SkinFrozenWorlds(owner.BoneWorldMatrices.ToArray(), prepared.Pose),
                                frame, ik, morphs, prepared,
                                owner.frozenReprojector.RetainFrozenSoftVertices(
                                    owner.animator.SkinWorldPose(owner.BoneWorldMatrices.ToArray(), prepared.Pose),
                                    owner.sampled.Surface.Snapshot.Vertices));
                        owner.sharedRigidBoneFrame = null; owner.deferredRigidPose = null;
                        return softResult;
                    }
                    finally { owner.sharedSoftRigidWorlds = softPrevious; }
                }
                if (nextParents is not null)
                {
                    var anchor = owner.frozenReprojector.ResolveAnchor(owner.BoneWorldMatrices, owner.outsideParents);
                    var frozenSample = owner.SkinFrozenWorlds(owner.frozenReprojector.FrozenWorlds(anchor, nextParents, owner.attachmentPose, owner.DurationFrames), prepared.Pose);
                    var frozenResult = owner.Store(frozenSample, frame, ik, morphs, prepared, softElapsed);
                    owner.outsideParents = nextParents; owner.frozenReprojector.CommitBoneAnchor(anchor);
                    owner.sharedRigidBoneFrame = null; owner.deferredRigidPose = null;
                    return frozenResult;
                }
            }
            var sample = evaluation is null ? owner.SkinFrozenWorlds(worlds, prepared.Pose)
                : evaluation.Complete(worlds, driven, updatedParents ? nextParents : null);
            var savedAnchor = owner.frozenReprojector.CaptureState();
            var previousRigids = owner.sharedSoftRigidWorlds;
            owner.sharedSoftRigidWorlds = rigidWorlds;
            try
            {
                var result = evaluation is null && owner.softBodies is not null
                    ? owner.StoreVertices(sample, frame, ik, morphs, prepared, owner.frozenReprojector.RetainFrozenSoftVertices(sample, owner.sampled.Surface.Snapshot.Vertices))
                    : owner.Store(sample, frame, ik, morphs, prepared, softElapsed);
                if (evaluation is null) owner.frozenReprojector.RestoreState(savedAnchor);
                else if (updatedParents) owner.outsideParents = nextParents;
                owner.sharedRigidBoneFrame = null;
                owner.deferredRigidPose = null;
                return result;
            }
            finally { owner.sharedSoftRigidWorlds = previousRigids; }
        }
        public void Dispose()
        {
            evaluation?.Dispose();
            if (Interlocked.Exchange(ref borrowedBefore, null) is { } snapshot)
                Interlocked.CompareExchange(ref owner.sharedBeforeBuffer, snapshot, null);
            if (Interlocked.Exchange(ref reflectionBuffer, null) is { } returned)
                Interlocked.CompareExchange(ref owner.sharedReflectionBuffer, returned, null);
        }
    }
}
