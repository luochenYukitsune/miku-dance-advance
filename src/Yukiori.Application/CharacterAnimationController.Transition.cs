// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Animation;
using Yukiori.Formats;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    private sealed record BoundMotion(MmdIkMotionAdapter Ik, MmdModelVisibilityTrack Visibility,
        MmdMorphMotionAdapter Morphs, uint Duration, bool InvariantBones);

    private (BoundMotion Channels, MotionClip Clip) BindMotion(VmdMotion motion, bool allowEmptyMotion)
    {
        var controllers = model.Bones.Select((bone, index) => (bone, index))
            .Where(p => p.bone.Flags.HasFlag(PmxBoneFlags.Ik))
            .ToDictionary(p => p.bone.Name, p => p.index, StringComparer.Ordinal);
        var ik = new MmdIkMotionAdapter(controllers, motion);
        var visibility = new MmdModelVisibilityTrack(motion);
        var weights = BindMorphs(motion);
        var boneNames = model.Bones.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        bool isEmpty = motion.BoneKeyframes.Count == 0 && motion.MorphKeyframes.Count == 0 && motion.IkKeyframes.Count == 0
            && motion.CameraKeyframes.Count == 0 && motion.LightKeyframes.Count == 0 && motion.SelfShadowKeyframes.Count == 0;
        if (!(allowEmptyMotion && isEmpty) && !motion.BoneKeyframes.Any(k => boneNames.Contains(k.BoneName))
            && !ik.HasMatchedSwitches && !weights.HasMatchedTracks && !visibility.HasTrack)
            throw new NotSupportedException("VMD没有与模型匹配的骨骼轨道、IK开关或支持的顶点／骨／UV／材质／冲量表情轨道；仅镜头或未支持的表情动作不能播放。");

        var clip = MmdBoneMotionAdapter.Convert(motion);
        // Equal endpoints on a longer track can still produce different interpolation or normalization bits.
        bool invariant = clip.Tracks.Where(track => boneNames.Contains(track.BoneName))
            .All(track => track.Keys.Count == 1 && track.Keys[0].Frame == 0);
        uint duration = Math.Max(clip.DurationFrames, Math.Max(ik.DurationFrames, weights.DurationFrames));
        return (new(ik, visibility, weights, duration, invariant), clip);
    }

    private MmdMorphMotionAdapter BindMorphs(VmdMotion motion)
    {
        var morphNames = morphs.SupportedMorphIndices.Concat(materialMorphs.SupportedMorphIndices)
            .Concat(extendedMorphs.SupportedMorphIndices).Concat(impulseMorphs.SupportedMorphIndices)
            .DistinctBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        return new(morphNames, motion);
    }

    private sealed record FrozenBase(BoneLocalTransform[] Bones, bool WasBlending,
        IReadOnlyDictionary<int, float> Weights, IReadOnlyDictionary<int, bool>? Ik, bool Visible);

    private sealed record Transition(BoundMotion Target, BoneMotionLayer Bones, double Start, uint Duration, uint Phase,
        uint EndFrame, FrozenBase? Source = null)
    {
        // Compare frame with the exact sum Start + offset. Only a tie with the rounded
        // sum is ambiguous. Subtracting the larger nonnegative addend from that sum is
        // exact (Sterbenz's lemma), so the smaller addend decides which side we are on.
        internal int CompareBoundary(double frame, double offset)
        {
            double boundary = Start + offset;
            if (frame != boundary) return frame.CompareTo(boundary);
            return Start >= offset
                ? (frame - Start).CompareTo(offset)
                : (frame - offset).CompareTo(Start);
        }

        // Select by time: the float weight may round to 0.5 just before the midpoint.
        internal bool UsesTarget(double frame) => CompareBoundary(frame, Duration * 0.5) >= 0;

        // Compare on the original timeline. Adding Phase to a fractional sample can round
        // the first instant past the end back onto the last key.
        internal bool CanApplyImpulse(double frame, BoundMotion source)
            => UsesTarget(frame) ? CompareBoundary(frame, Target.Duration - Phase) <= 0
                : (Source is null || frame < Start) && frame <= source.Duration;

        internal FrozenBase? HeldAt(double frame) => frame >= Start && !UsesTarget(frame) ? Source : null;

        private double TargetFrame(double frame) => Math.Min(Phase + (frame - Start), Target.Duration);

        internal uint TargetKey(double frame)
        {
            // Count whole frames from the splice. Compare the absolute key boundary before
            // adding Phase so rounding cannot promote the instant just before a switch.
            double whole = Math.Floor(frame) - Math.Floor(Start);
            if (CompareBoundary(frame, whole) < 0) whole--;
            return (uint)Math.Min(Phase + whole, Target.Duration);
        }

        internal BaseMotionBlend? BonesAt(double frame)
        {
            if (frame < Start) return null;
            var (local, weight) = Sample(frame);
            // Preserve the old layer interpolation path at the exact splice.
            if (weight == 0)
                return Source is null ? null : new(Bones, local, weight, Source.Bones, Source.WasBlending);
            return new(Bones, local, weight, Source?.Bones, weight < 1);
        }

        internal (double Frame, float Weight) Sample(double frame)
        {
            double u = Duration == 0 ? 1 : Math.Min((frame - Start) / Duration, 1);
            return (TargetFrame(frame), (float)(u * u * (3 - 2 * u)));
        }
    }

    private Transition? transition;
    private bool[]? discreteMorphRoots;
    private bool[] DiscreteMorphRoots => discreteMorphRoots ??= morphs.DiscreteRoots();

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
        if (target is null && transition is null) return;
        ReplaceTransition(target is null ? null : BindTransition(target, startFrame, durationFrames, targetStartFrame));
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
        ArgumentNullException.ThrowIfNull(target);
        if (transition is not { } current)
            throw new InvalidOperationException("Schedule a motion transition before interrupting it.");
        if (!double.IsFinite(startFrame) || startFrame < current.Start || startFrame > current.EndFrame)
            throw new ArgumentOutOfRangeException(nameof(startFrame));

        var next = BindTransition(target, startFrame, durationFrames, targetStartFrame);
        if (durationFrames != 0)
        {
            var blend = current.BonesAt(startFrame);
            var bones = animator.CaptureBasePose(startFrame, blend, outsideParentTrackWindows);
            var source = new FrozenBase(bones, blend is { IsBlending: true }, BaseMorphWeightsAt(startFrame),
                IkAt(startFrame), VisibleAt(startFrame));
            next = next with { Source = source };
        }
        ReplaceTransition(next);
    }

    private Transition BindTransition(VmdMotion target, double startFrame, uint durationFrames, uint targetStartFrame)
    {
        var (motion, clip) = BindMotion(target, allowEmptyMotion: true);
        if (targetStartFrame > motion.Duration)
            throw new ArgumentOutOfRangeException(nameof(targetStartFrame));
        uint length = Math.Max(durationFrames, motion.Duration - targetStartFrame);
        if (startFrame > uint.MaxValue - length)
            throw new ArgumentOutOfRangeException(nameof(startFrame), "The transition timeline exceeds the source frame range.");
        // The length is integral. Round up before adding it so a fractional start cannot disappear.
        uint endFrame = (uint)Math.Ceiling(startFrame) + length;
        return new(motion, new(clip), startFrame, durationFrames, targetStartFrame, endFrame);
    }

    private void ReplaceTransition(Transition? next)
    {
        motionMarkers?.RemoveAll(m => m.Source == MotionMarkerSource.Target);
        transition = next;
        InvalidateMorphInputs();
    }

    private void InvalidateMorphInputs()
    {
        sampledFrame = null;
        completedEnd = null;
        preparedMorphsCache = null;
        preparedMorphsWeights = null;
    }

    private (BoundMotion Motion, uint Frame) DiscreteAt(double frame)
    {
        return transition is { } change && change.UsesTarget(frame)
            ? (change.Target, change.TargetKey(frame))
            : (baseMotion, (uint)Math.Min(frame, baseMotion.Duration));
    }

    private bool VisibleAt(double frame)
    {
        if (transition?.HeldAt(frame) is { } held) return held.Visible;
        var (motion, local) = DiscreteAt(frame);
        return motion.Visibility.Evaluate(local);
    }

    private IReadOnlyDictionary<int, bool>? IkAt(double frame)
    {
        if (transition?.HeldAt(frame) is { } held) return held.Ik;
        var (motion, local) = DiscreteAt(frame);
        return motion.Ik.HasMatchedSwitches ? motion.Ik.Evaluate(local) : null;
    }

    private IReadOnlyDictionary<int, float> BaseMorphWeightsAt(double frame)
    {
        if (transition is not { } change || frame < change.Start)
            return baseMotion.Morphs.Evaluate(frame);
        var (targetFrame, weight) = change.Sample(frame);
        if (weight == 1) return change.Target.Morphs.Evaluate(targetFrame);
        var a = change.Source?.Weights ?? baseMotion.Morphs.Evaluate(Math.Min(frame, baseMotion.Duration));
        if (weight == 0) return a;
        var b = change.Target.Morphs.Evaluate(targetFrame);
        if (a.Count == 0 && b.Count == 0) return EmptyMorphWeights;

        var discrete = DiscreteMorphRoots;
        bool incoming = change.UsesTarget(frame);
        var result = new Dictionary<int, float>();
        foreach (int root in a.Keys.Union(b.Keys))
        {
            float source = a.GetValueOrDefault(root), target = b.GetValueOrDefault(root);
            result[root] = discrete[root]
                ? (incoming ? target : source)
                : BlendMorphWeight(source, target, weight);
        }
        return result;
    }
}
