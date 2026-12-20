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

/// <summary>MMD format-to-domain boundary. Owns no clock, controls, or GPU handles.</summary>
/// <remarks>Fresh backend inputs transfer ownership to the controller. A failed replacement leaves
/// the current solver in place. If cleanup also fails, the original exception carries the cleanup
/// exception in Data["Physics.CleanupException"] (with numeric suffixes for additional failures).
/// After a replacement or disable commits, see CleanupDiagnostics for retirement errors.
/// Dispose attempts every owner and rethrows the first close error.</remarks>
public sealed partial class CharacterAnimationController : IDisposable
{
    private static readonly IReadOnlyDictionary<int, bool> EmptyIkOverrides = new Dictionary<int, bool>();
    private readonly PmxModel model;
    private readonly CharacterAnimator animator;
    private readonly CharacterMorphPreparationCache morphPreparation;
    private readonly CharacterMotionMixer motionMixer;
    private readonly CharacterMarkerTracker markerTracker;
    private readonly CharacterDiagnosticsAggregator diagnostics;
    private readonly CharacterFrozenAttachmentReprojector frozenReprojector;
    private readonly int[] defaultDrivenBoneIndices;
    /// <summary>Cleanup failures after replacement or disable never invalidate the new solver.</summary>
    public IReadOnlyList<string> CleanupDiagnostics => diagnostics.CleanupDiagnostics;
    private CharacterPhysicsPlayback? physics;
    private ICharacterPhysicsBackend? physicsBackend;
    internal bool SupportsConcurrentIndependentPhysics => physicsBackend is null || physicsBackend.SupportsConcurrentIndependentWorlds;
    private CharacterSample? sampledPose;
    private bool disposed;
    private double? sampledFrame;
    // A completed display pose can include solver history, even when no full step ran.
    private bool sampledAtReset;
    private bool sampledIk=true;
    private bool sampledMorphs=true;
    private PreparedMorphs? sampledMorphsPreparation;
    private (OriginalStyleScene Surface,OriginalOutlineData Outline) sampled;
    private IReadOnlyDictionary<int,Matrix4x4>? outsideParents;
    private IReadOnlyDictionary<int,OutsideParentTrackWindow>? outsideParentTrackWindows;
    // A PMM slot can first become active after the last local key.
    internal bool HasOutsideParentTrack { get; set; }
    private bool NeedsAttachmentPose => HasOutsideParentTrack || outsideParents is not null;
    private FrozenAttachmentPose? attachmentPose;
    /// <summary>Worlds from the latest successful sample, including physics. Each snapshot remains stable.</summary>
    public IReadOnlyList<Matrix4x4> BoneWorldMatrices {get;private set;}=Array.Empty<Matrix4x4>();
    internal IReadOnlyDictionary<int, Matrix4x4>? OutsideParents => outsideParents;
    internal bool HasAnyOutsideParents => outsideParents is { Count: > 0 };
    internal IReadOnlyDictionary<int, bool> EvaluateIkOverridesAt(double frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateFrame(frame);
        frame = Math.Min(frame, DurationFrames);
        return motionMixer.IkAt(frame) ?? EmptyIkOverrides;
    }
    internal IReadOnlyDictionary<int, float> EvaluatedMorphWeights => morphPreparation.EvaluatedMorphWeights;
    internal double PreparedMorphsFrame => morphPreparation.PreparedFrame;
    public CharacterMorphChannels MorphChannels {get;private set;} = new(Array.Empty<PmxAdditionalUvVertex>(), Array.Empty<PmxMaterialTextureFactors>());
    public uint DurationFrames => motionMixer.DurationFrames;
    /// <summary>Latest successfully sampled model visibility. Hidden models continue animation and physics.</summary>
    public bool IsVisible {get;private set;}=true;
    public bool SupportsMorphs=>SupportedMorphCount>0;
    public int SupportedMorphCount {get;}
    public int MatchedMorphTrackCount => motionMixer.MatchedMorphTrackCount;
    public IReadOnlyList<string> Diagnostics
        => diagnostics.GetDiagnostics(
            physics,
            sharedPhysicsStatus,
            softBodies,
            CoupledSoftBodies,
            deferVertexSkinningRequested && model.SoftBodies.Count != 0);
    public bool SupportsPhysics=>model.RigidBodies.Count>0;
    internal const string SoftBodyCpuSkinningDiagnostic="This model has soft bodies; its vertices are skinned on the CPU, not by the renderer's GPU skinning.";
    private bool deferVertexSkinningRequested;
    /// <summary>Requested by the owning session for a renderer that skins on the GPU. Soft-body models keep CPU
    /// skinning explicitly (their solvers read skinned positions); see UsesDeferredVertexSkinning and Diagnostics.</summary>
    internal bool DeferVertexSkinning
    {
        get=>deferVertexSkinningRequested;
        set{ObjectDisposedException.ThrowIf(disposed,this);deferVertexSkinningRequested=value;animator.DeferVertexSkinning=value&&model.SoftBodies.Count==0;}
    }
    public bool UsesDeferredVertexSkinning=>animator.DeferVertexSkinning;
    public bool PhysicsEnabled=>physics is not null||sharedPhysicsStatus is not null||SoftBodiesEnabled;
    /// <summary>The last complete display is still readable. Use an absolute sample or reset before advancing.</summary>
    public bool PhysicsFaulted => sharedPhysicsStatus?.IsFaulted == true || physics?.IsFaulted == true || softBodies?.IsFaulted == true;
    public int PhysicsLastStepCount=>sharedPhysicsStatus?.LastStepCount??physics?.LastStepCount??0;
    public double PhysicsDiscardedSeconds=>sharedPhysicsStatus?.DiscardedSeconds??physics?.DiscardedSeconds??0;
    public string? PhysicsBackendName=>sharedPhysicsStatus?.BackendName??physics?.BackendName??softBackendName;

    public CharacterAnimationController(PmxModel model,VmdMotion motion,OriginalStyleScene surface,OriginalOutlineData outline,
        bool allowEmptyMotion = false)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(motion);
        this.model=model;
        var rig=PmxCharacterRigAdapter.Convert(model,surface.Snapshot);
        morphPreparation = new CharacterMorphPreparationCache(model, surface, outline, MorphWeightsAt);
        SupportedMorphCount = morphPreparation.SupportedMorphCount;
        (motionMixer, var clip) = CharacterMotionMixer.Create(model, motion, morphPreparation, allowEmptyMotion);
        markerTracker = new CharacterMarkerTracker(motionMixer);
        IsVisible = motionMixer.VisibleAt(0);
        animator = new(rig, clip);
        frozenReprojector = new CharacterFrozenAttachmentReprojector(model, animator);
        var initialDiagnostics = new List<string>(motion.Diagnostics);
        initialDiagnostics.AddRange(animator.Diagnostics);
        motionMixer.AppendBaseIkDiagnostics(initialDiagnostics);
        morphPreparation.AppendInitialDiagnostics(initialDiagnostics);
        motionMixer.AppendBaseMorphDiagnostics(initialDiagnostics);
        if (model.Bones.Any(b => (b.Flags & (PmxBoneFlags.FixedAxis | PmxBoneFlags.LocalAxis)) != 0))
        {
            initialDiagnostics.Add("固定轴IK约束与局部轴编辑已实现；原函数单骨VMD／骨表情采样已验证这些标志不附加旋转约束或基底变换，IK／追加／物理等组合的完整原版一致性仍未全验。");
        }
        diagnostics = new CharacterDiagnosticsAggregator(initialDiagnostics.AsReadOnly());
        if(model.RigidBodies.Count==0) defaultDrivenBoneIndices=[];
        else
        {
            var seenDriven=new HashSet<int>(); var drivenList=new List<int>();
            for(int i=0;i<model.RigidBodies.Count;i++)
            {
                var body=model.RigidBodies[i];
                if(body.BoneIndex>=0&&body.Operation!=Formats.PmxRigidBodyOperation.Static&&seenDriven.Add(body.BoneIndex))
                    drivenList.Add(body.BoneIndex);
            }
            defaultDrivenBoneIndices=drivenList.Count==0?[]:drivenList.ToArray();
        }
    }
    /// <summary>Reads the last complete pose without evaluating or resetting physics. Changing outside
    /// parents or disabling rigid or soft physics invalidates the next sample's cache, but leaves this
    /// display intact until a new pose is published. A failed advance also preserves the display.
    /// Sample an absolute frame to recover before advancing again.</summary>
    /// <exception cref="InvalidOperationException">No complete pose has been published.</exception>
    /// <exception cref="ObjectDisposedException">The controller has been disposed.</exception>
    public (OriginalStyleScene Surface, OriginalOutlineData Outline) CurrentSample
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sampledPose is null)
                throw new InvalidOperationException("A complete character sample is required.");
            return sampled;
        }
    }

    /// <summary>Experimental. Sets one local bone layer for subsequent samples, resets and advances.</summary>
    /// <remarks>Use a finite weight in [0, 1]. Both motions use the base motion's clamped frame.
    /// Weight 1 takes matching override tracks directly. BoneMotionLayer.CreateAdditive instead
    /// applies a weighted local difference to the current base, including during transitions.
    /// Both modes run before bone morphs, IK and physics. Visibility, IK switches, morphs and duration
    /// stay with the base motion. Pass null or weight zero to clear. The last display stays readable
    /// until the next evaluation. Changing the layer alone neither resets nor advances physics.</remarks>
    /// <example>
    /// <code>
    /// var wave = new BoneMotionLayer(MmdBoneMotionAdapter.Convert(motion), ["arm"]);
    /// actor.SetBoneLayer(wave, 0.5f);
    /// actor.SampleAt(2.25);
    /// </code>
    /// </example>
    public void SetBoneLayer(BoneMotionLayer? layer, float weight = 1)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ApplyMotionMixUpdate(motionMixer.SetBoneLayer(layer, weight, animator));
    }

    /// <summary>Experimental. Schedules one full-body transition from the originally loaded motion.
    /// All times are source frames. Pass null to return to the original motion.</summary>
    /// <remarks>
    /// At startFrame the incoming motion starts at targetStartFrame. The original keeps its own clock.
    /// A targetStartFrame beyond the target's final frame is rejected without replacing the schedule.
    /// Both hold their endpoints. The blend uses smoothstep over durationFrames, or cuts immediately for zero.
    /// DurationFrames ends when both the blend and the remaining target motion have finished.
    /// Missing base tracks fade to rest. The optional bone layer runs once on the resulting pose.
    /// IK switches, visibility and morph roots reaching a Flip or impulse change sides at the midpoint.
    /// Advance applies impulses only through the selected motion's last frame, even if its
    /// final pose and displayed impulse commands are held longer.
    /// Other morph roots blend before expansion. Diagnostics and MatchedMorphTrackCount describe the original binding.
    /// Replacing the schedule does not freeze an interrupted blend or change the current display.
    /// SampleAt seeks and resets physics. Advance keeps history and requires forward playback with rigid physics.
    /// </remarks>
    public void SetMotionTransition(VmdMotion? target, uint startFrame = 0, uint durationFrames = 0, uint targetStartFrame = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ApplyMotionMixUpdate(motionMixer.SetMotionTransition(target, startFrame, durationFrames, targetStartFrame));
    }

    /// <summary>Experimental. Fade from the current schedule's raw base at startFrame into a new motion.</summary>
    /// <remarks>
    /// The splice must lie within the current schedule, from its start through DurationFrames.
    /// Pass the original motion with targetStartFrame zero to restart it. A zero duration cuts immediately.
    /// Fractional splice times are allowed. DurationFrames rounds the new end up to a whole frame.
    /// Only one splice is retained. Seeking earlier evaluates the original motion, not the retired schedule.
    /// The held source preserves IK, visibility and base morphs but never replays impulses.
    /// Layers and constraints still run at evaluation time. Configuration does not seek or step physics.
    /// Use Advance to continue forward, or SampleAt to seek and reset physical history.
    /// </remarks>
    public void InterruptMotionTransition(VmdMotion target, double startFrame, uint durationFrames, uint targetStartFrame = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ApplyMotionMixUpdate(
            motionMixer.InterruptMotionTransition(
                target,
                startFrame,
                durationFrames,
                targetStartFrame,
                animator,
                outsideParentTrackWindows));
    }

    /// <summary>Experimental. Sets one independent layer of continuous VMD morph roots.</summary>
    /// <remarks>
    /// Pass null to clear. Otherwise supply an exact-name mask and a finite weight in [0, 1].
    /// Only selected morph tracks are read, at the same clamped absolute frame as the bone layer.
    /// Missing tracks pass through. Empty selections and zero weight clear the layer.
    /// By default the layer overrides the blended base. A reference frame within the selected
    /// tracks' duration instead adds the weighted difference from that frame, without clamping.
    /// A root reaching a Flip or impulse is invalid even if it has no keys.
    /// The layer runs before PMX expansion, respects enableMorphs and is never frozen at a splice.
    /// Changing it does not seek, advance physics, change duration or replace the last display.
    /// A missing base root starts at zero. Each call snapshots the selected keys.
    /// </remarks>
    /// <example>
    /// <code>
    /// actor.SetExpressionLayer(smile, ["smile"], .5f);
    /// actor.SampleAt(2.25);
    /// actor.SetExpressionLayer(null);
    /// </code>
    /// </example>
    public void SetExpressionLayer(VmdMotion? motion, IEnumerable<string>? morphMask = null,
        float weight = 1, double? referenceFrame = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ApplyMotionInvalidation(motionMixer.SetExpressionLayer(motion, morphMask, weight, referenceFrame));
    }

    /// <summary>Experimental. Sets absolute parent-space local rotations for one eye control
    /// or two independent eye bones, returning diagnostics for missing names.</summary>
    /// <remarks>
    /// Names are exact. An unmatched bone receives no override. Use null, an empty map or zero
    /// weight to clear. The finite weight in [0, 1] blends from the current raw bone animation,
    /// including the bone layer. Translation is preserved. Two targets must not inherit rotation
    /// from one another through the rig's parents or rotation grants.
    /// Interactive overrides take precedence. Bone morphs, grants, IK and physics can change
    /// the resulting directions. This does not solve for a world-space target.
    /// Setting a layer neither advances physics nor replaces the last published display.
    /// </remarks>
    public IReadOnlyList<string> SetGazeLayer(IReadOnlyDictionary<string, Quaternion>? rotations, float weight = 1)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var (gazeDiagnostics, invalidation) = motionMixer.SetGazeLayer(rotations, weight, animator);
        ApplyMotionInvalidation(invalidation);
        return gazeDiagnostics;
    }

    /// <summary>Experimental. Replace the single actor's in-memory marker table. Null clears it.</summary>
    /// <remarks>
    /// Supply only the selected markers for each source, for example original footsteps and
    /// bone-layer gestures. Ids are case sensitive. Ties retain input order.
    /// A target skips markers at or before its entry phase and takes ownership at the midpoint.
    /// Bind after configuring the sources. Replacing a transition retires its target markers.
    /// Removing or replacing the bone layer retires its markers, including removal by zero weight.
    /// Changing a positive weight on the same layer keeps them. No configuration change emits markers.
    /// </remarks>
    public void SetMotionMarkers(IEnumerable<MotionMarker>? markers)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        markerTracker.SetMarkers(markers);
    }

    /// <summary>Experimental. Advance this actor and return only markers crossed by this successful call.
    /// Read the resulting pose via CurrentSample.</summary>
    /// <remarks>
    /// The interval is (previous frame, frame], starting at zero. Source frames, not solver steps,
    /// determine crossings. A stationary frame emits nothing. SampleAt, reset and ordinary Advance
    /// move the cursor silently. Absolute seeks anchor at the clamped pose, continuous advances
    /// retain the requested frame even past the end. Seek before wrapping. Advance to a command boundary
    /// before changing sources. Frozen transition poses never emit markers.
    /// </remarks>
    public IReadOnlyList<MotionMarker> AdvanceWithMarkers(double frame, double elapsedSeconds,
        bool enableIk = true, bool enableMorphs = true, bool applyImpulses = true)
    {
        double previous = markerTracker.CursorFrame;
        Advance(frame, elapsedSeconds, enableIk, enableMorphs, applyImpulses);
        return markerTracker.CollectCrossed(previous, Math.Min(frame, DurationFrames));
    }

    private void ApplyMotionMixUpdate(MotionMixUpdate update)
    {
        if (update.RetiredMarkerSource is { } retiredSource)
        {
            markerTracker.RetireSource(retiredSource);
        }

        ApplyMotionInvalidation(update.Invalidation);
    }

    private void ApplyMotionInvalidation(MotionMixInvalidation invalidation)
    {
        if (invalidation == MotionMixInvalidation.None)
        {
            return;
        }

        sampledFrame = null;
        completedEnd = null;
        if (invalidation == MotionMixInvalidation.MorphInputs)
        {
            morphPreparation.Invalidate();
        }
    }

    private IReadOnlyDictionary<int, float> MorphWeightsAt(double frame)
        => motionMixer.MorphWeightsAt(frame);

    /// <summary>Samples an absolute integer frame. Use CurrentSample to read a paused pose.</summary>
    public (OriginalStyleScene Surface,OriginalOutlineData Outline) Sample(uint frame,bool enableIk=true,bool enableMorphs=true)
        =>SampleAt(frame,enableIk,enableMorphs);
    /// <summary>Absolute sampling preserves fractional morph time; physics restarts at the exact requested pose.</summary>
    public (OriginalStyleScene Surface,OriginalOutlineData Outline) SampleAt(double frame,bool enableIk=true,bool enableMorphs=true)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ValidateFrame(frame);
        frame=Math.Min(frame,DurationFrames);
        if(sampledFrame==frame&&sampledIk==enableIk&&sampledMorphs==enableMorphs
            && (!PhysicsEnabled || sampledAtReset && !PhysicsFaulted))
        {
            markerTracker.SetCursor(frame);
            return sampled;
        }
        return ResetAt(frame,enableIk,enableMorphs);
    }

    private (OriginalStyleScene Surface,OriginalOutlineData Outline) ResetAt(double frame,bool enableIk,bool enableMorphs)
    {
        var prepared=PrepareMorphs(frame,enableMorphs);
        var evaluation=Evaluation(frame,enableIk,enableMorphs);
        var pose=physics is null?animator.Sample(frame,evaluation):physics.ResetAt(frame,evaluation);
        return Store(pose,frame,enableIk,enableMorphs,prepared,atReset:true);
    }

    // A rigid-only scene's nonphysical actors may still supply moving outside-parent bones.
    // Retain their exact stateless sample route, without turning disabled rigid bodies into
    // physics-driven bones or constructing intermediate vertex/outline snapshots.
    internal void SampleRigidInitializationBoneWorlds(double frame,bool enableIk,bool enableMorphs)
    {
        ObjectDisposedException.ThrowIf(disposed,this);ValidateFrame(frame);
        if(physics is not null||SoftBodiesEnabled)
            throw new InvalidOperationException("A nonphysical rigid initialization sample cannot own an independent or soft solver.");
        frame=Math.Min(frame,DurationFrames);
        if(sampledFrame==frame&&sampledIk==enableIk&&sampledMorphs==enableMorphs)return;
        if(TryRetainCompleteRigidPlaybackPose(frame,enableIk,enableMorphs))return;
        var palette=animator.SampleWorldPalette(frame,Evaluation(frame,enableIk,enableMorphs));
        StoreBonePalette(frame,palette.World,palette.Attachments);
    }

    private void StoreBonePalette(double frame,Matrix4x4[] worlds,FrozenAttachmentPose? attachments)
    {
        attachmentPose=attachments;
        StoreCompletedBones(frame,worlds);
        sampledFrame=null;sampledPose=null;sampledMorphsPreparation=null;
        sharedRigidBoneFrame=frame;
        frozenReprojector.Clear();
    }

    // Only a full stateless pose with proven time-invariant bone input can move its
    // cache clock. SetOutsideParents invalidates sampledFrame whenever an effective
    // attachment changes. Any matched IK control track conservatively takes the
    // ordinary evaluator, even if its latest values happen to compare equal.
    internal bool TryRetainCompleteRigidPlaybackPose(double frame,bool enableIk,bool enableMorphs)
    {
        if(disposed||PhysicsEnabled||model.SoftBodies.Count!=0||!motionMixer.HasInvariantBoneInputs
            ||outsideParentTrackWindows is {Count:>0}||sampledFrame is null||sampledPose is null||sharedRigidBoneFrame is not null
            ||sampledIk!=enableIk||sampledMorphs!=enableMorphs||BoneWorldMatrices.Count!=model.Bones.Count
            ||frozenReprojector.HasAnyFrozenState)return false;
        ValidateFrame(frame);frame=Math.Min(frame,DurationFrames);
        var prepared=PrepareMorphs(frame,enableMorphs);
        if(!ReferenceEquals(sampledMorphsPreparation,prepared))return false;
        if(frame==DurationFrames && sampledFrame!=frame && NeedsAttachmentPose)return false;
        sampledFrame=frame;IsVisible=motionMixer.VisibleAt(frame);RecordCompletion(frame);
        return true;
    }
    internal static bool OutsideParentsEqual(IReadOnlyDictionary<int,Matrix4x4>? left,IReadOnlyDictionary<int,Matrix4x4>? right)
    {
        if((left?.Count??0)!=(right?.Count??0))return false;
        if(left is null or {Count:0})return true;
        foreach(var(key,value) in left)
            if(!right!.TryGetValue(key,out var other)||other!=value)return false;
        return true;
    }
    internal static bool TrackWindowsEqual(IReadOnlyDictionary<int,OutsideParentTrackWindow>? left,IReadOnlyDictionary<int,OutsideParentTrackWindow>? right)
    {
        if((left?.Count??0)!=(right?.Count??0))return false;
        if(left is null or {Count:0})return true;
        foreach(var(key,value) in left)
            if(!right!.TryGetValue(key,out var other)||other!=value)return false;
        return true;
    }
    /// <summary>Copies target bone-world transforms. -1 attaches all model roots; other keys attach individual bones.</summary>
    public void SetOutsideParents(IReadOnlyDictionary<int,Matrix4x4>? parents)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var copy=CopyOutsideParents(parents);
        if(OutsideParentsEqual(outsideParents,copy))return;
        outsideParents=copy;attachmentPose=null;completedEnd=null;sampledFrame=null;frozenReprojector.Clear();
    }
    internal bool SetOutsideParentTrackWindows(IReadOnlyDictionary<int,OutsideParentTrackWindow>? windows)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var copy=windows?.Count>0?new Dictionary<int,OutsideParentTrackWindow>(windows):null;
        if(copy is not null)
            foreach(var(index,_) in copy)
                if(index<0||index>=model.Bones.Count)
                    throw new ArgumentException("Outside-parent track window subject is outside the model.",nameof(windows));
        if(TrackWindowsEqual(outsideParentTrackWindows,copy))return false;
        outsideParentTrackWindows=copy;sampledFrame=null;frozenReprojector.Clear();
        return true;
    }
    private Dictionary<int,Matrix4x4>? CopyOutsideParents(IReadOnlyDictionary<int,Matrix4x4>? parents)
    {
        var copy=parents?.Count>0?new Dictionary<int,Matrix4x4>(parents):null;
        if(copy is not null)
            foreach(var (index,value) in copy)
            {
                if(index < -1 || index >= model.Bones.Count)
                    throw new ArgumentException("Outside-parent subject is outside the model.",nameof(parents));
                if(!float.IsFinite(value.M11)||!float.IsFinite(value.M12)||!float.IsFinite(value.M13)
                    ||!float.IsFinite(value.M21)||!float.IsFinite(value.M22)||!float.IsFinite(value.M23)
                    ||!float.IsFinite(value.M31)||!float.IsFinite(value.M32)||!float.IsFinite(value.M33)
                    ||!float.IsFinite(value.M41)||!float.IsFinite(value.M42)||!float.IsFinite(value.M43)
                    ||value.M14!=0||value.M24!=0||value.M34!=0||value.M44!=1||!Matrix4x4.Invert(value,out _))
                    throw new ArgumentException("Outside parents must be finite invertible affine transforms.",nameof(parents));
            }
        return copy;
    }

    /// <summary>Repositions the completed final pose with moving outside parents. The solver remains frozen;
    /// Seek/ResetPhysics is required before resuming simulation. Nested bindings replace inherited attachments.</summary>
    public (OriginalStyleScene Surface,OriginalOutlineData Outline) RefreshFrozenOutsideParents(IReadOnlyDictionary<int,Matrix4x4> parents)
    {
        ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(parents);
        RequireHealthyPhysics();
        if(sampledFrame!=DurationFrames || outsideParents is null || BoneWorldMatrices.Count!=model.Bones.Count)
            throw new InvalidOperationException("Frozen attachment refresh requires a successfully sampled final pose and existing outside parents.");
        var next=CopyOutsideParents(parents);
        if(next is null || next.Count!=outsideParents.Count || outsideParents.Keys.Any(key=>!next.ContainsKey(key)))
            throw new InvalidOperationException("Frozen attachment slots cannot change; rebuild or seek the actor first.");
        if(next.All(pair=>outsideParents[pair.Key]==pair.Value))return sampled;
        return RefreshFrozenPose(next);
    }

    private (OriginalStyleScene Surface, OriginalOutlineData Outline) RefreshFrozenPose(Dictionary<int, Matrix4x4>? next, CharacterSample? replacement = null)
    {
        var anchor = frozenReprojector.ResolveAnchor(BoneWorldMatrices, outsideParents);
        var worlds = replacement?.BoneWorldMatrices ?? frozenReprojector.FrozenWorlds(anchor, next, attachmentPose, DurationFrames);
        var coupledDelta = frozenReprojector.CoupledFrozenDelta(CoupledSoftBodies, BoneWorldMatrices, worlds);
        var prepared = PrepareMorphs(DurationFrames, sampledMorphs);
        var pose = replacement ?? SkinFrozenWorlds(worlds, prepared.Pose);
        var baseline = SoftBodiesEnabled ? frozenReprojector.ResolveSoftBaseline(sampled.Surface.Snapshot.Vertices) : null;
        var vertices = baseline is not null
            ? frozenReprojector.ReprojectFrozenSoftVertices(anchor.BoneWorlds, pose, baseline)
            : pose.Deformation is not null && !SoftBodiesEnabled && CoupledSoftBodies is null
                ? null
                : pose.Vertices;
        var collisionSurface = CoupledSoftBodies is { SupportsFrozenCollisionSurface: true } soft
            ? soft.PrepareFrozenSurface(vertices!) : ((SceneVertex[] Vertices, Vector3[] Targets)?)null;
        // Scene construction and all node maps must succeed before changing the borrowed solver history.
        var scene = CreateScene(pose, prepared, vertices);
        if (collisionSurface is { } surface) CoupledSoftBodies!.PublishFrozenSurface(surface);
        else if (coupledDelta is { } delta && delta != Matrix4x4.Identity) CoupledSoftBodies!.Rebase(delta);
        var result = StorePreparedScene(pose, DurationFrames, sampledIk, sampledMorphs, prepared, scene);
        outsideParents = next;
        // A new slot layout establishes a fresh palette and vertex baseline.
        if (replacement is null)
        {
            frozenReprojector.CommitAnchor(anchor, baseline);
        }
        return result;
    }

    private CharacterSample SkinFrozenWorlds(Matrix4x4[] worlds, MorphPose? morphs)
    {
        var sample = animator.SkinWorldPose(worlds, morphs);
        sample.Attachments = attachmentPose;
        return sample;
    }
    /// <summary>Transfers backend ownership. Prepare the physical pose before replacing a valid active timeline.</summary>
    public void EnablePhysics(ICharacterPhysicsBackend backend,uint frame,bool enableIk=true,bool enableMorphs=true)
        =>EnablePhysicsAt(backend,frame,enableIk,enableMorphs);
    public void EnablePhysicsAt(ICharacterPhysicsBackend backend,double frame,bool enableIk=true,bool enableMorphs=true)
    {
        ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(backend);
        // An active backend is still owned by the published solver. Reject aliases before
        // entering the candidate path, whose error cleanup takes ownership of fresh inputs.
        if(OwnsBackend(backend))throw new InvalidOperationException("A replacement rigid solver requires a newly owned backend.");
        CharacterPhysicsPlayback? candidate=null;bool transferred=false;
        try
        {
            ValidateFrame(frame);
            if(!SupportsPhysics)throw new NotSupportedException("模型没有刚体数据。");
            if(sharedPhysicsStatus is not null)throw new InvalidOperationException("Detach shared physics before enabling an independent rigid solver.");
            if(UsesCoupledSoftBodies)throw new InvalidOperationException("Replace coupled physics through EnableCoupledPhysicsAt to rebuild the complete graph.");
            frame=Math.Min(frame,DurationFrames);
            if(softBodies is not null)
            {
                if(!softBodies.SupportsRigidProxyUpdates)throw new NotSupportedException("The active soft backend cannot atomically replace rigid proxy poses while preserving soft history.");
                if(frozenReprojector.HasFrozenAnchor || sampledFrame!=frame || sampledIk!=enableIk || sampledMorphs!=enableMorphs)
                    throw new InvalidOperationException("Sample or reset the soft actor at the requested frame and options before replacing rigid physics.");
            }
            var prepared=PrepareMorphs(frame,enableMorphs);
            var evaluation=Evaluation(frame,enableIk,enableMorphs);
            var adapted=PmxCharacterPhysicsAdapter.Convert(model);
            transferred=true;candidate=new(animator,adapted.Definition,backend);
            var pose=candidate.ResetAt(frame,evaluation);
            // Prepare the complete scene before the only mutation of the existing soft world.
            var vertices=softBodies?.Apply(pose.Vertices);
            var scene=CreateScene(pose,prepared,vertices);
            softBodies?.UpdateRigidProxies(candidate.GetBodyWorldTransforms());
            var previous=physics;physics=candidate;physicsBackend=backend;candidate=null;diagnostics.SetPhysicsDiagnostics(adapted.Diagnostics);
            StorePreparedScene(pose,frame,enableIk,enableMorphs,prepared,scene,atReset:softBodies is null || sampledAtReset);
            diagnostics.Retire(previous, "Previous rigid backend cleanup failed after replacement");
        }
        catch (Exception error)
        {
            PhysicsCleanup.DisposeAfterFailure(transferred ? candidate : backend, error);
            throw;
        }
    }
    private bool OwnsBackend(object backend)
        => ReferenceEquals(physicsBackend, backend) || ReferenceEquals(softBackend, backend);

    public void DisablePhysics()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var old = physics;
        physics=null;physicsBackend=null;diagnostics.ClearPhysicsDiagnostics();sampledFrame=null;completedEnd=null;
        frozenReprojector.Clear();
        diagnostics.Retire(old, "Disabled rigid backend cleanup failed");
    }
    /// <summary>Changes live acceleration without resetting the physical pose or solver timeline.</summary>
    public void SetGravity(Vector3 acceleration)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(physics is null&&softBodies is null)throw new InvalidOperationException("Enable physics before changing its gravity.");
        if(!float.IsFinite(acceleration.X)||!float.IsFinite(acceleration.Y)||!float.IsFinite(acceleration.Z))throw new ArgumentOutOfRangeException(nameof(acceleration));
        physics?.SetGravity(acceleration);softBodies?.SetGravity(acceleration);
    }
    private void RequireHealthyPhysics()
    {
        if (PhysicsFaulted) throw new InvalidOperationException("Reset the faulted character before continuing physics.");
    }
    public (OriginalStyleScene Surface,OriginalOutlineData Outline) ResetPhysics(uint frame,bool enableIk=true,bool enableMorphs=true)
        => ResetPhysicsAt(frame,enableIk,enableMorphs);

    // A forced restart must discard solver history even when SampleAt could reuse the displayed pose.
    internal (OriginalStyleScene Surface,OriginalOutlineData Outline) ResetPhysicsAt(double frame,bool enableIk,bool enableMorphs)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ValidateFrame(frame);
        return ResetAt(Math.Min(frame,DurationFrames),enableIk,enableMorphs);
    }
    /// <summary>Continuous playback only. Explicit seeks use ResetPhysics/Sample to clear physical history.</summary>
    public (OriginalStyleScene Surface,OriginalOutlineData Outline) Advance(double frame,double elapsedSeconds,bool enableIk=true,bool enableMorphs=true,bool applyImpulses=true)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var scene = AdvanceCore(frame, elapsedSeconds, enableIk, enableMorphs, applyImpulses);
        // Preserve the requested time even past the end, in case a later plan extends it.
        markerTracker.SetCursor(frame);
        return scene;
    }

    private (OriginalStyleScene Surface, OriginalOutlineData Outline) AdvanceCore(double frame, double elapsedSeconds,
        bool enableIk, bool enableMorphs, bool applyImpulses)
    {
        if(!double.IsFinite(frame)||frame<0)throw new ArgumentOutOfRangeException(nameof(frame));
        if(!double.IsFinite(elapsedSeconds)||elapsedSeconds<0||elapsedSeconds>(softBodies is null?86400:10))throw new ArgumentOutOfRangeException(nameof(elapsedSeconds));
        RequireHealthyPhysics();
        if(frozenReprojector.HasFrozenAnchor)throw new InvalidOperationException("Seek or reset the actor before resuming physics after a frozen attachment refresh.");
        applyImpulses &= motionMixer.CanApplyImpulse(frame);
        double local=Math.Min(frame,DurationFrames);
        if(physics is null)
        {
            if(softBodies is not null)
            {
                var prepared=PrepareMorphs(local,enableMorphs);
                return Store(animator.Sample(local,Evaluation(local,enableIk,enableMorphs)),local,enableIk,enableMorphs,prepared,elapsedSeconds);
            }
            return SampleAt(local,enableIk,enableMorphs);
        }
        var physicalMorphs=PrepareMorphs(local,enableMorphs);
        CharacterBodyImpulse[] impulses=applyImpulses && physicalMorphs.Channels.Impulses.Count>0
            ? CreateBodyImpulses(physicalMorphs.Channels.Impulses)
            : Array.Empty<CharacterBodyImpulse>();
        var pose=physics.Advance(frame,local,elapsedSeconds,Evaluation(local,enableIk,enableMorphs),impulses);
        return Store(pose,local,enableIk,enableMorphs,physicalMorphs,elapsedSeconds);
    }

    internal RealtimeAdvance BeginRealtimeAdvance(double sourceFrame, double elapsedSeconds)
        => physics!.BeginRealtimeAdvance(sourceFrame, elapsedSeconds);

    internal void EvaluateRealtimeBoundary(RealtimeBoundary tick, bool enableIk, bool enableMorphs,
        bool suppliesParent, bool applyImpulses)
    {
        double local = Math.Min(tick.Frame, DurationFrames);
        using var prepared = PreparePhysicsSample(local, enableIk, enableMorphs);
        Action? publishTargets = null;
        if (tick.Step && CoupledSoftBodies is { } soft)
        {
            var targets = soft.PrepareTargets(prepared.BeforePhysicsVertices());
            publishTargets = () => soft.PublishTargets(targets, frozen: false);
        }
        var worlds = physics!.EvaluateBoundary(tick.Frame, tick.Step, prepared.BeforePhysicsBoneWorlds,
            applyImpulses ? prepared.Impulses : [], publishTargets, prepared.ReflectionDestination);
        if (tick.Display || SoftBodiesEnabled) prepared.Complete(worlds, softElapsed: tick.SoftElapsed);
        else if (suppliesParent) prepared.CompleteRigidBoneWorlds(worlds);
    }

    private static CharacterBodyImpulse[] CreateBodyImpulses(IReadOnlyList<PmxRigidBodyImpulse> impulses)
    {
        if (impulses.Count == 0) return Array.Empty<CharacterBodyImpulse>();
        var result = new CharacterBodyImpulse[impulses.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var value = impulses[i];
            result[i] = new CharacterBodyImpulse(value.RigidBodyIndex, value.Local, value.TranslationVelocity, value.RotationTorque);
        }
        return result;
    }
    private CharacterEvaluationOptions Evaluation(double frame,bool enableIk,bool enableMorphs)
    {
        return new(enableIk, motionMixer.IkAt(frame), PrepareMorphs(frame, enableMorphs).Pose,
            outsideParents, OutsideParentTrackWindows: outsideParentTrackWindows)
        {
            BaseTransition = motionMixer.BonesAt(frame),
            BoneLayer = motionMixer.BoneLayer,
            GazeLayer = motionMixer.GazeLayer,
            CaptureFrozenAttachments = frame == DurationFrames && NeedsAttachmentPose
        };
    }
    private static void ValidateFrame(double frame)
    {if(!double.IsFinite(frame)||frame<0||frame>uint.MaxValue)throw new ArgumentOutOfRangeException(nameof(frame));}
    private (OriginalStyleScene Surface,OriginalOutlineData Outline) Store(CharacterSample pose,double frame,bool enableIk,bool enableMorphs,PreparedMorphs prepared,
        double? softElapsed=null,bool atReset=false)
    {
        // A solver may already have changed. Keep the last display if soft evaluation or skinning fails,
        // but never reuse it as a reset of the current world.
        sampledAtReset=false;
        try
        {
            var vertices=pose.Deformation is not null&&softBodies is null&&CoupledSoftBodies is null
                ? null : ApplySoftBodies(pose.Vertices,pose.BoneWorldMatrices,softElapsed);
            return StoreVertices(pose,frame,enableIk,enableMorphs,prepared,vertices,atReset);
        }
        catch
        {
            // A later failure can leave both solvers ahead of the last complete display.
            physics?.MarkFaulted();
            softBodies?.MarkFaulted();
            throw;
        }
    }
    private (OriginalStyleScene Surface,OriginalOutlineData Outline) StoreVertices(CharacterSample pose,double frame,bool enableIk,bool enableMorphs,PreparedMorphs prepared,
        SceneVertex[]? vertices,bool atReset=false)
        =>StorePreparedScene(pose,frame,enableIk,enableMorphs,prepared,CreateScene(pose,prepared,vertices),atReset);
    private (OriginalStyleScene Surface,OriginalOutlineData Outline) StorePreparedScene(CharacterSample pose,double frame,bool enableIk,bool enableMorphs,PreparedMorphs prepared,
        (OriginalStyleScene Surface,OriginalOutlineData Outline) scene,bool atReset=false)
    {
        sampledAtReset=atReset;
        sampled=scene;MorphChannels=prepared.Channels;sampledFrame=frame;sampledIk=enableIk;sampledMorphs=enableMorphs;
        sampledMorphsPreparation=prepared;
        sharedRigidBoneFrame=null;
        IsVisible = motionMixer.VisibleAt(frame);
        frozenReprojector.Clear();
        attachmentPose=pose.Attachments;
        StoreCompletedBones(frame,pose.BoneWorldMatrices);
        sampledPose=pose;
        markerTracker.SetCursor(frame);
        return sampled;
    }
    internal sealed record PreparedMorphs(OriginalStyleScene Surface,OriginalOutlineData Outline,CharacterMorphChannels Channels,MorphPose? Pose);
    // Only SceneAnimationSession may supply the already accepted local boundary and prove that
    // an otherwise unprepared visual leaf belongs to it. This is not an arbitrary-frame evaluator.
    // Reading materials never completes a deferred pose, samples bones, skins or touches a solver.
    internal (PreparedMorphs Prepared, bool Visible) CaptureMaterialPreparation(double frame, bool enableMorphs,
        bool pendingPreviewLeaf)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ValidateFrame(frame);
        if (frame > DurationFrames) throw new ArgumentOutOfRangeException(nameof(frame));
        PreparedMorphs prepared;
        if (deferredRigidPose is { } deferred)
        {
            if (!pendingPreviewLeaf || deferred.Frame != frame || deferred.Morphs != enableMorphs
                || sharedRigidBoneFrame != frame || sampledFrame is not null || outsideParents is not null
                || !ReferenceEquals(BoneWorldMatrices, deferred.PublishedWorldView))
                throw new InvalidOperationException("Material inputs do not match the deferred physical boundary.");
            prepared = deferred.Prepared;
        }
        else if (sampledFrame == frame && sampledMorphs == enableMorphs && sampledPose is not null
            && sharedRigidBoneFrame is null && sampledMorphsPreparation is { } sampledPreparation)
            prepared = sampledPreparation;
        else
        {
            if (!pendingPreviewLeaf || sharedRigidBoneFrame is not null)
                throw new InvalidOperationException("Material inputs require a completed sample or the current deferred visual leaf.");
            prepared = PrepareMorphs(frame, enableMorphs);
        }
        return (prepared, motionMixer.VisibleAt(frame));
    }
    private PreparedMorphs PrepareMorphs(double frame, bool enabled)
        => morphPreparation.Prepare(frame, enabled);
    private (OriginalStyleScene Surface,OriginalOutlineData Outline) CreateScene(CharacterSample pose,PreparedMorphs prepared,SceneVertex[]? vertices=null)
    {
        if(vertices is null&&pose.Deformation is {} deformation)
        {
            // Equal palettes and the same morph instance reuse the published lineage, like equal CPU bytes.
            var prior=sampled.Surface?.Snapshot;
            var reused=prior is null?null:prepared.Surface.Snapshot.ReuseUnchangedDeferredDeformation(prior,deformation);
            if(reused is not null)
                return(new(reused,prepared.Surface.Materials,prepared.Surface.Profile),sampled.Outline.WithMaterials(prepared.Outline.Materials));
            var deferred=prepared.Surface.Snapshot.WithDeferredDeformation(deformation);
            return(new(deferred,prepared.Surface.Materials,prepared.Surface.Profile),prepared.Outline.WithDeferredSurface(deferred));
        }
        vertices??=pose.Vertices;
        var previous=sampled.Surface?.Snapshot;
        var snapshot=previous is null?null:prepared.Surface.Snapshot.ReuseUnchangedDeformation(previous,vertices);
        if(snapshot is not null)
            return(new(snapshot,prepared.Surface.Materials,prepared.Surface.Profile),sampled.Outline.WithMaterials(prepared.Outline.Materials));
        // Animator allocates a fresh vertex array per pose. Its retained sampledPose alias
        // stays private and is only read after publication. Soft-body models keep the copy
        // boundary even while disabled; projected or solver-owned output is never transferred.
        snapshot=model.SoftBodies.Count==0&&ReferenceEquals(vertices,pose.Vertices)
            ?prepared.Surface.Snapshot.WithOwnedDeformedVertices(vertices)
            :prepared.Surface.Snapshot.WithDeformedVertices(vertices);
        // Base UV animation changes the surface stream, but cannot alter the outline's
        // positions/normals. Its load-time mode, scale and selected material are fixed for
        // this controller. Preserve that independent immutable geometry and its GPU caches.
        if(sampled.Outline is not null&&HasUnchangedOutlineDeformation(sampled.Outline,vertices))
            return(new(snapshot,prepared.Surface.Materials,prepared.Surface.Profile),sampled.Outline.WithMaterials(prepared.Outline.Materials));
        if(snapshot.VertexCount==0)throw new ArgumentOutOfRangeException("vertexCount");
        // The surface already validated position/normal, and morph preparation retained the
        // load-time outline metadata. Reuse those checks and the exact current material bits.
        var outline=prepared.Outline.WithSurfaceVertexChunks(snapshot,[(0,snapshot.VertexCount)],prepared.Outline.Materials,1);
        return(new(snapshot,prepared.Surface.Materials,prepared.Surface.Profile),outline);
    }
    private static bool HasUnchangedOutlineDeformation(OriginalOutlineData previous,SceneVertex[] vertices)
    {
        if(previous.VertexCount!=vertices.Length)return false;
        static bool Bits(float a,float b)=>BitConverter.SingleToInt32Bits(a)==BitConverter.SingleToInt32Bits(b);
        static bool Same(Vector3 a,Vector3 b)=>Bits(a.X,b.X)&&Bits(a.Y,b.Y)&&Bits(a.Z,b.Z);
        int offset=0;
        for(int chunk=0;chunk<previous.VertexChunkCount;chunk++)
            foreach(var prior in previous.GetVertexChunk(chunk))
            {
                ref readonly var next=ref vertices[offset++];
                if(!Same(prior.Position,next.Position)||!Same(prior.Normal,next.Normal))return false;
            }
        return true;
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        markerTracker.Clear();
        motionMixer.ClearLayers();
        var shared = sharedCoupledSoftBodies;
        var rigid = physics;
        var soft = softBodies;
        sharedCoupledSoftBodies = null;
        physics = null; physicsBackend = null;
        softBodies = null; softBackend = null; softBackendName = null;
        PhysicsCleanup.DisposeAll(shared, rigid, soft);
    }
}
