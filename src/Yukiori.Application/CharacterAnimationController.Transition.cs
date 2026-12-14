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
        var morphNames = morphs.SupportedMorphIndices.Concat(materialMorphs.SupportedMorphIndices)
            .Concat(extendedMorphs.SupportedMorphIndices).Concat(impulseMorphs.SupportedMorphIndices)
            .DistinctBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var weights = new MmdMorphMotionAdapter(morphNames, motion);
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

    private sealed record Transition(BoundMotion Target, BoneMotionLayer Bones, uint Start, uint Duration, uint Phase, uint EndFrame)
    {

        // Select by time: the float weight may round to 0.5 just before the midpoint.
        internal bool UsesTarget(double frame) => frame >= Start + Duration * 0.5;

        // Compare on the original timeline. Adding Phase to a fractional sample can round
        // the first instant past the end back onto the last key.
        internal bool CanApplyImpulse(double frame, BoundMotion source)
            => frame <= (UsesTarget(frame) ? (double)Start + (Target.Duration - Phase) : source.Duration);

        internal double TargetFrame(double frame) => Math.Min(Phase + (frame - Start), Target.Duration);

        internal (BoneMotionLayer, double, float)? BonesAt(double frame)
        {
            var (local, weight) = Sample(frame);
            return weight == 0 ? null : (Bones, local, weight);
        }

        internal (double Frame, float Weight) Sample(double frame)
        {
            if (frame < Start) return default;
            double u = Duration == 0 ? 1 : Math.Min((frame - Start) / Duration, 1);
            return (TargetFrame(frame), (float)(u * u * (3 - 2 * u)));
        }
    }

    private Transition? transition;
    private bool[]? discreteMorphRoots;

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
        Transition? next = null;
        if (target is not null)
        {
            var (motion, clip) = BindMotion(target, allowEmptyMotion: true);
            if (targetStartFrame > motion.Duration)
                throw new ArgumentOutOfRangeException(nameof(targetStartFrame));
            uint remaining = motion.Duration - targetStartFrame;
            uint length = Math.Max(durationFrames, remaining);
            if (length > uint.MaxValue - startFrame)
                throw new ArgumentOutOfRangeException(nameof(startFrame), "The transition timeline exceeds the source frame range.");
            next = new(motion, new(clip), startFrame, durationFrames, targetStartFrame, startFrame + length);
        }
        else if (transition is null) return;

        transition = next;
        sampledFrame = null;
        completedEnd = null;
        preparedMorphsCache = null;
        preparedMorphsWeights = null;
    }

    private (BoundMotion Motion, uint Frame) DiscreteAt(double frame)
    {
        // The phase offset is integral. Floor first so adding it cannot round a time just below a key up to that key.
        double whole = Math.Floor(frame);
        return transition is { } change && change.UsesTarget(frame)
            ? (change.Target, (uint)change.TargetFrame(whole))
            : (baseMotion, (uint)Math.Min(whole, baseMotion.Duration));
    }

    private bool VisibleAt(double frame)
    {
        var (motion, local) = DiscreteAt(frame);
        return motion.Visibility.Evaluate(local);
    }

    private IReadOnlyDictionary<int, bool>? IkAt(double frame)
    {
        var (motion, local) = DiscreteAt(frame);
        return motion.Ik.HasMatchedSwitches ? motion.Ik.Evaluate(local) : null;
    }

    private IReadOnlyDictionary<int, float> MorphWeightsAt(double frame)
    {
        if (transition is not { } change || frame < change.Start)
            return baseMotion.Morphs.Evaluate(frame);
        var (targetFrame, weight) = change.Sample(frame);
        if (weight == 1) return change.Target.Morphs.Evaluate(targetFrame);
        var a = baseMotion.Morphs.Evaluate(Math.Min(frame, baseMotion.Duration));
        if (weight == 0) return a;
        var b = change.Target.Morphs.Evaluate(targetFrame);
        if (a.Count == 0 && b.Count == 0) return EmptyMorphWeights;

        discreteMorphRoots ??= morphs.DiscreteRoots();
        bool incoming = change.UsesTarget(frame);
        var result = new Dictionary<int, float>();
        foreach (int root in a.Keys.Union(b.Keys))
        {
            float source = a.GetValueOrDefault(root), target = b.GetValueOrDefault(root);
            result[root] = discreteMorphRoots[root]
                ? (incoming ? target : source)
                : (float)((1d - weight) * source + (double)weight * target);
        }
        return result;
    }
}
