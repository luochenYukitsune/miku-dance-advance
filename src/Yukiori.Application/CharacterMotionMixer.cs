// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;

namespace Yukiori.Application;

internal enum MotionMixInvalidation
{
    None = 0,
    BoneInputs = 1,
    MorphInputs = 2,
}

internal readonly record struct MotionMixUpdate(
    MotionMixInvalidation Invalidation,
    MotionMarkerSource? RetiredMarkerSource = null);

internal sealed class CharacterMotionMixer
{
    private readonly PmxModel model;
    private readonly CharacterMorphPreparationCache morphPreparation;
    private readonly BoundMotion baseMotion;

    private Transition? transition;
    private (BoneMotionLayer Layer, float Weight)? boneLayer;
    private ExpressionLayer? expressionLayer;
    private LocalRotationLayer? gazeLayer;
    private bool[]? discreteMorphRoots;

    private CharacterMotionMixer(
        PmxModel model,
        CharacterMorphPreparationCache morphPreparation,
        BoundMotion baseMotion)
    {
        this.model = model;
        this.morphPreparation = morphPreparation;
        this.baseMotion = baseMotion;
    }

    public static (CharacterMotionMixer Mixer, MotionClip BaseClip) Create(
        PmxModel model,
        VmdMotion motion,
        CharacterMorphPreparationCache morphPreparation,
        bool allowEmptyMotion)
    {
        var (channels, clip) = BindMotion(model, morphPreparation, motion, allowEmptyMotion);
        return (new CharacterMotionMixer(model, morphPreparation, channels), clip);
    }

    public uint DurationFrames => transition?.EndFrame ?? baseMotion.Duration;

    public int MatchedMorphTrackCount => baseMotion.Morphs.MatchedTrackCount;

    public (BoneMotionLayer Layer, float Weight)? BoneLayer => boneLayer;

    public LocalRotationLayer? GazeLayer => gazeLayer;

    public bool HasInvariantBoneInputs
        => boneLayer is null
        && gazeLayer is null
        && transition is null
        && baseMotion.InvariantBones
        && !baseMotion.Ik.HasMatchedSwitches;

    private bool[] DiscreteMorphRoots => discreteMorphRoots ??= morphPreparation.CreateDiscreteRoots();

    public void AppendBaseIkDiagnostics(List<string> diagnostics)
    {
        diagnostics.AddRange(
            baseMotion.Ik.Diagnostics.Where(d =>
                !d.StartsWith("VMD model visibility is retained", StringComparison.Ordinal)));
    }

    public void AppendBaseMorphDiagnostics(List<string> diagnostics)
    {
        diagnostics.AddRange(baseMotion.Morphs.Diagnostics);
    }

    public void ClearLayers()
    {
        boneLayer = null;
        gazeLayer = null;
        expressionLayer = null;
        transition = null;
    }

    public MotionMixUpdate SetBoneLayer(BoneMotionLayer? layer, float weight, CharacterAnimator animator)
    {
        ValidateLayerWeight(weight);

        (BoneMotionLayer Layer, float Weight)? next = null;
        if (layer is not null && weight > 0 && (layer == boneLayer?.Layer || animator.HasMatchingTrack(layer)))
        {
            next = (layer, weight);
        }

        if (next == boneLayer)
        {
            return new(MotionMixInvalidation.None);
        }

        MotionMarkerSource? retired = next?.Layer != boneLayer?.Layer
            ? MotionMarkerSource.BoneLayer
            : null;
        boneLayer = next;
        return new(MotionMixInvalidation.BoneInputs, retired);
    }

    public MotionMixUpdate SetMotionTransition(
        VmdMotion? target,
        uint startFrame,
        uint durationFrames,
        uint targetStartFrame)
    {
        if (target is null && transition is null)
        {
            return new(MotionMixInvalidation.None);
        }

        transition = target is null
            ? null
            : BindTransition(target, startFrame, durationFrames, targetStartFrame);
        return new(MotionMixInvalidation.MorphInputs, MotionMarkerSource.Target);
    }

    public MotionMixUpdate InterruptMotionTransition(
        VmdMotion target,
        double startFrame,
        uint durationFrames,
        uint targetStartFrame,
        CharacterAnimator animator,
        IReadOnlyDictionary<int, OutsideParentTrackWindow>? outsideParentTrackWindows)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (transition is not { } current)
        {
            throw new InvalidOperationException("Schedule a motion transition before interrupting it.");
        }

        if (!double.IsFinite(startFrame) || startFrame < current.Start || startFrame > current.EndFrame)
        {
            throw new ArgumentOutOfRangeException(nameof(startFrame));
        }

        var next = BindTransition(target, startFrame, durationFrames, targetStartFrame);
        if (durationFrames != 0)
        {
            var blend = current.BonesAt(startFrame);
            var bones = animator.CaptureBasePose(startFrame, blend, outsideParentTrackWindows);
            var source = new FrozenBase(
                bones,
                blend is { IsBlending: true },
                BaseMorphWeightsAt(startFrame),
                IkAt(startFrame),
                VisibleAt(startFrame));
            next = next with { Source = source };
        }

        transition = next;
        return new(MotionMixInvalidation.MorphInputs, MotionMarkerSource.Target);
    }

    public MotionMixInvalidation SetExpressionLayer(
        VmdMotion? motion,
        IEnumerable<string>? morphMask,
        float weight,
        double? referenceFrame)
    {
        ValidateLayerWeight(weight);
        if (motion is null && referenceFrame is not null)
        {
            throw new ArgumentException("A reference frame requires an expression motion.", nameof(referenceFrame));
        }

        ExpressionLayer? next = null;
        if (motion is not null)
        {
            ArgumentNullException.ThrowIfNull(morphMask);
            var mask = new HashSet<string>(morphMask, StringComparer.Ordinal);
            foreach (string name in mask)
            {
                if (name is null)
                {
                    throw new ArgumentException("Morph names cannot be null.", nameof(morphMask));
                }

                if (morphPreparation.FindDiscretePath(name, DiscreteMorphRoots) is { } path)
                {
                    throw new ArgumentException($"Expression root '{name}' reaches a discrete channel: {path}.", nameof(morphMask));
                }
            }

            var tracks = morphPreparation.BindMorphs(new VmdMotion
            {
                MorphKeyframes = motion.MorphKeyframes.Where(key => mask.Contains(key.MorphName)).ToArray()
            });
            if (referenceFrame is double frame && (!double.IsFinite(frame) || frame < 0 || frame > tracks.DurationFrames))
            {
                throw new ArgumentOutOfRangeException(nameof(referenceFrame));
            }

            if (weight > 0 && tracks.HasMatchedTracks)
            {
                next = new(tracks, weight, referenceFrame is double origin ? tracks.Evaluate(origin) : null);
            }
        }

        if (next is null && expressionLayer is null)
        {
            return MotionMixInvalidation.None;
        }

        expressionLayer = next;
        return MotionMixInvalidation.MorphInputs;
    }

    public (IReadOnlyList<string> Diagnostics, MotionMixInvalidation Invalidation) SetGazeLayer(
        IReadOnlyDictionary<string, Quaternion>? rotations,
        float weight,
        CharacterAnimator animator)
    {
        ValidateLayerWeight(weight);
        if (rotations is { Count: > 2 })
        {
            throw new ArgumentException("Choose one eye control or a pair of independent eye bones.", nameof(rotations));
        }

        List<string>? diagnostics = null;
        LocalRotationLayer? next = null;
        if (rotations is { Count: > 0 })
        {
            var targets = new Dictionary<int, Quaternion>(rotations.Count);
            foreach (var (name, rotation) in rotations)
            {
                var normalized = CharacterAnimator.NormalizeLocalRotation(rotation, nameof(rotations));
                if (!animator.TryGetBoneIndex(name, out int index))
                {
                    (diagnostics ??= []).Add($"Gaze bone '{name}' has no matching rig bone.");
                    continue;
                }

                targets.Add(index, normalized);
            }

            if (targets.Count == 2)
            {
                int first = targets.Keys.First();
                int second = targets.Keys.Last();
                if (animator.InheritsRotation(first, second) || animator.InheritsRotation(second, first))
                {
                    throw new ArgumentException("Gaze bones must not inherit rotation from each other.", nameof(rotations));
                }
            }

            if (targets.Count != 0 && weight > 0)
            {
                next = new(targets, weight);
            }
        }

        var invalidation = MotionMixInvalidation.None;
        if (next is not null || gazeLayer is not null)
        {
            gazeLayer = next;
            invalidation = MotionMixInvalidation.BoneInputs;
        }

        IReadOnlyList<string> resultDiagnostics = diagnostics is null ? Array.Empty<string>() : diagnostics.AsReadOnly();
        return (resultDiagnostics, invalidation);
    }

    public bool VisibleAt(double frame)
    {
        if (transition?.HeldAt(frame) is { } held)
        {
            return held.Visible;
        }

        var (motion, local) = DiscreteAt(frame);
        return motion.Visibility.Evaluate(local);
    }

    public IReadOnlyDictionary<int, bool>? IkAt(double frame)
    {
        if (transition?.HeldAt(frame) is { } held)
        {
            return held.Ik;
        }

        var (motion, local) = DiscreteAt(frame);
        return motion.Ik.HasMatchedSwitches ? motion.Ik.Evaluate(local) : null;
    }

    public BaseMotionBlend? BonesAt(double frame) => transition?.BonesAt(frame);

    public bool CanApplyImpulse(double frame)
        => transition?.CanApplyImpulse(frame, baseMotion) ?? true;

    public IReadOnlyDictionary<int, float> MorphWeightsAt(double frame)
    {
        var source = BaseMorphWeightsAt(frame);
        if (expressionLayer is not { } layer)
        {
            return source;
        }

        // The base may be a frozen splice. Never write layer values into that dictionary.
        var result = new Dictionary<int, float>(source);
        foreach (var (root, value) in layer.Tracks.Evaluate(frame))
        {
            float current = source.GetValueOrDefault(root);
            float combined = layer.Reference is { } reference
                ? CharacterAnimator.AddWeightedDifference(current, value, reference[root], layer.Weight)
                : layer.Weight == 1 ? value : BlendMorphWeight(current, value, layer.Weight);
            if (!float.IsFinite(combined))
            {
                throw new InvalidOperationException("The expression layer produced a non-finite morph weight.");
            }

            result[root] = combined;
        }

        return result;
    }

    public bool TryGetMarkerSourceDuration(MotionMarkerSource source, out uint duration)
    {
        switch (source)
        {
            case MotionMarkerSource.Original:
                duration = baseMotion.Duration;
                return true;
            case MotionMarkerSource.Target when transition is { } activeTransition:
                duration = activeTransition.Target.Duration;
                return true;
            case MotionMarkerSource.BoneLayer when boneLayer is { } activeLayer:
                duration = activeLayer.Layer.DurationFrames;
                return true;
            default:
                duration = 0;
                return false;
        }
    }

    public bool ShouldSkipTargetMarker(double targetFrame)
        => transition is { } change
        && (targetFrame <= change.Phase || targetFrame - change.Phase < change.Duration * 0.5);

    public int CompareTargetMarkerBoundary(double frame, double targetFrame)
        => transition!.CompareBoundary(frame, targetFrame - transition.Phase);

    public bool IsOriginalMarkerSuppressed(double frame)
        => transition is { } change
        && (change.UsesTarget(frame) || change.HeldAt(frame) is not null);

    private static void ValidateLayerWeight(float weight)
    {
        if (!float.IsFinite(weight) || weight < 0 || weight > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(weight));
        }
    }

    private static (BoundMotion Channels, MotionClip Clip) BindMotion(
        PmxModel model,
        CharacterMorphPreparationCache morphPreparation,
        VmdMotion motion,
        bool allowEmptyMotion)
    {
        var controllers = model.Bones.Select((bone, index) => (bone, index))
            .Where(p => p.bone.Flags.HasFlag(PmxBoneFlags.Ik))
            .ToDictionary(p => p.bone.Name, p => p.index, StringComparer.Ordinal);
        var ik = new MmdIkMotionAdapter(controllers, motion);
        var visibility = new MmdModelVisibilityTrack(motion);
        var weights = morphPreparation.BindMorphs(motion);
        var boneNames = model.Bones.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        bool isEmpty = motion.BoneKeyframes.Count == 0
            && motion.MorphKeyframes.Count == 0
            && motion.IkKeyframes.Count == 0
            && motion.CameraKeyframes.Count == 0
            && motion.LightKeyframes.Count == 0
            && motion.SelfShadowKeyframes.Count == 0;
        if (!(allowEmptyMotion && isEmpty)
            && !motion.BoneKeyframes.Any(k => boneNames.Contains(k.BoneName))
            && !ik.HasMatchedSwitches
            && !weights.HasMatchedTracks
            && !visibility.HasTrack)
        {
            throw new NotSupportedException("VMD没有与模型匹配的骨骼轨道、IK开关或支持的顶点／骨／UV／材质／冲量表情轨道；仅镜头或未支持的表情动作不能播放。");
        }

        var clip = MmdBoneMotionAdapter.Convert(motion);
        // Equal endpoints on a longer track can still produce different interpolation or normalization bits.
        bool invariant = clip.Tracks.Where(track => boneNames.Contains(track.BoneName))
            .All(track => track.Keys.Count == 1 && track.Keys[0].Frame == 0);
        uint duration = Math.Max(clip.DurationFrames, Math.Max(ik.DurationFrames, weights.DurationFrames));
        return (new(ik, visibility, weights, duration, invariant), clip);
    }

    private Transition BindTransition(VmdMotion target, double startFrame, uint durationFrames, uint targetStartFrame)
    {
        var (motion, clip) = BindMotion(model, morphPreparation, target, allowEmptyMotion: true);
        if (targetStartFrame > motion.Duration)
        {
            throw new ArgumentOutOfRangeException(nameof(targetStartFrame));
        }

        uint length = Math.Max(durationFrames, motion.Duration - targetStartFrame);
        if (startFrame > uint.MaxValue - length)
        {
            throw new ArgumentOutOfRangeException(nameof(startFrame), "The transition timeline exceeds the source frame range.");
        }

        // The length is integral. Round up before adding it so a fractional start cannot disappear.
        uint endFrame = (uint)Math.Ceiling(startFrame) + length;
        return new(motion, new(clip), startFrame, durationFrames, targetStartFrame, endFrame);
    }

    private (BoundMotion Motion, uint Frame) DiscreteAt(double frame)
    {
        return transition is { } change && change.UsesTarget(frame)
            ? (change.Target, change.TargetKey(frame))
            : (baseMotion, (uint)Math.Min(frame, baseMotion.Duration));
    }

    private IReadOnlyDictionary<int, float> BaseMorphWeightsAt(double frame)
    {
        if (transition is not { } change || frame < change.Start)
        {
            return baseMotion.Morphs.Evaluate(frame);
        }

        var (targetFrame, weight) = change.Sample(frame);
        if (weight == 1)
        {
            return change.Target.Morphs.Evaluate(targetFrame);
        }

        var a = change.Source?.Weights ?? baseMotion.Morphs.Evaluate(Math.Min(frame, baseMotion.Duration));
        if (weight == 0)
        {
            return a;
        }

        var b = change.Target.Morphs.Evaluate(targetFrame);
        if (a.Count == 0 && b.Count == 0)
        {
            return CharacterMorphPreparationCache.EmptyMorphWeights;
        }

        var discrete = DiscreteMorphRoots;
        bool incoming = change.UsesTarget(frame);
        var result = new Dictionary<int, float>();
        foreach (int root in a.Keys.Union(b.Keys))
        {
            float source = a.GetValueOrDefault(root);
            float target = b.GetValueOrDefault(root);
            result[root] = discrete[root]
                ? (incoming ? target : source)
                : BlendMorphWeight(source, target, weight);
        }

        return result;
    }

    private static float BlendMorphWeight(float source, float target, float weight)
        => (float)((1d - weight) * source + (double)weight * target);

    private sealed record BoundMotion(
        MmdIkMotionAdapter Ik,
        MmdModelVisibilityTrack Visibility,
        MmdMorphMotionAdapter Morphs,
        uint Duration,
        bool InvariantBones);

    private sealed record FrozenBase(
        BoneLocalTransform[] Bones,
        bool WasBlending,
        IReadOnlyDictionary<int, float> Weights,
        IReadOnlyDictionary<int, bool>? Ik,
        bool Visible);

    private sealed record ExpressionLayer(
        MmdMorphMotionAdapter Tracks,
        float Weight,
        IReadOnlyDictionary<int, float>? Reference);

    private sealed record Transition(
        BoundMotion Target,
        BoneMotionLayer Bones,
        double Start,
        uint Duration,
        uint Phase,
        uint EndFrame,
        FrozenBase? Source = null)
    {
        // Compare frame with the exact sum Start + offset. Only a tie with the rounded
        // sum is ambiguous. Subtracting the larger nonnegative addend from that sum is
        // exact (Sterbenz's lemma), so the smaller addend decides which side we are on.
        internal int CompareBoundary(double frame, double offset)
        {
            double boundary = Start + offset;
            if (frame != boundary)
            {
                return frame.CompareTo(boundary);
            }

            return Start >= offset
                ? (frame - Start).CompareTo(offset)
                : (frame - offset).CompareTo(Start);
        }

        // Select by time: the float weight may round to 0.5 just before the midpoint.
        internal bool UsesTarget(double frame) => CompareBoundary(frame, Duration * 0.5) >= 0;

        // Compare on the original timeline. Adding Phase to a fractional sample can round
        // the first instant past the end back onto the last key.
        internal bool CanApplyImpulse(double frame, BoundMotion source)
            => UsesTarget(frame)
                ? CompareBoundary(frame, Target.Duration - Phase) <= 0
                : (Source is null || frame < Start) && frame <= source.Duration;

        internal FrozenBase? HeldAt(double frame) => frame >= Start && !UsesTarget(frame) ? Source : null;

        private double TargetFrame(double frame) => Math.Min(Phase + (frame - Start), Target.Duration);

        internal uint TargetKey(double frame)
        {
            // Count whole frames from the splice. Compare the absolute key boundary before
            // adding Phase so rounding cannot promote the instant just before a switch.
            double whole = Math.Floor(frame) - Math.Floor(Start);
            if (CompareBoundary(frame, whole) < 0)
            {
                whole--;
            }

            return (uint)Math.Min(Phase + whole, Target.Duration);
        }

        internal BaseMotionBlend? BonesAt(double frame)
        {
            if (frame < Start)
            {
                return null;
            }

            var (local, weight) = Sample(frame);
            // Preserve the old layer interpolation path at the exact splice.
            if (weight == 0)
            {
                return Source is null ? null : new(Bones, local, weight, Source.Bones, Source.WasBlending);
            }

            return new(Bones, local, weight, Source?.Bones, weight < 1);
        }

        internal (double Frame, float Weight) Sample(double frame)
        {
            double u = Duration == 0 ? 1 : Math.Min((frame - Start) / Duration, 1);
            return (TargetFrame(frame), (float)(u * u * (3 - 2 * u)));
        }
    }
}
