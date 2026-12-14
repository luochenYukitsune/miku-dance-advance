namespace Yukiori.Animation;

/// <summary>Experimental immutable selection of local bone tracks for one override layer.</summary>
/// <remarks>Names match the rig exactly. The selection is copied, and the original clip is unchanged.
/// Empty tracks and missing names leave the base motion intact. Descendants and IK chains may still move.</remarks>
public sealed class BoneMotionLayer
{
    private readonly Dictionary<string, BoneTrack> tracks;
    internal SegmentCurveOwnership CurveOwnership { get; }

    public BoneMotionLayer(MotionClip motion, IEnumerable<string> boneMask)
    {
        ArgumentNullException.ThrowIfNull(motion);
        ArgumentNullException.ThrowIfNull(boneMask);
        var selected = new HashSet<string>(boneMask, StringComparer.Ordinal);
        CurveOwnership = motion.CurveOwnership;
        tracks = motion.Tracks.Where(t => t.Keys.Count != 0 && selected.Contains(t.BoneName))
            .ToDictionary(t => t.BoneName, StringComparer.Ordinal);
    }

    internal BoneTrack? Track(string name) => tracks.GetValueOrDefault(name);
}
