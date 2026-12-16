using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>MMD import policy, kept separate from the format-neutral animation evaluator.</summary>
public static class MmdBoneMotionAdapter
{
    public static MotionClip Convert(VmdMotion motion)
    {
        ArgumentNullException.ThrowIfNull(motion);
        BoneTrack Track(IGrouping<string,VmdBoneKeyframe> group)
        {
            // Original import overwrites an existing frame in file order. Every bone starts at rest on frame zero.
            var keys=new Dictionary<uint,BoneKeyframe> { [0]=new(0,Vector3.Zero,Quaternion.Identity,BoneCurves.Linear) };
            foreach(var key in group)
            {
                keys[key.Frame]=new(key.Frame,key.Translation,key.Rotation,DecodeBoneCurves(key.Interpolation));
            }
            return new(group.Key,keys.Values);
        }
        return new(motion.BoneKeyframes.GroupBy(k=>k.BoneName,StringComparer.Ordinal).Select(Track),SegmentCurveOwnership.Next);
    }

    // Public VMD 64-byte bone interpolation layout: four 16-byte slices where slice c (0=X, 1=Y, 2=Z, 3=Rotation)
    // begins on channel c, placing its cubic Bezier controls (x1, y1, x2, y2) at offsets 16*c + {0, 4, 8, 12} in [0, 127].
    private static BoneCurves DecodeBoneCurves(IReadOnlyList<byte> interpolation)
    {
        const float ControlScale = 127f;
        BezierCurve ReadChannel(int channel)
        {
            int sliceStart = channel * 16;
            return new(
                interpolation[sliceStart] / ControlScale,
                interpolation[sliceStart + 4] / ControlScale,
                interpolation[sliceStart + 8] / ControlScale,
                interpolation[sliceStart + 12] / ControlScale);
        }
        return new(ReadChannel(0), ReadChannel(1), ReadChannel(2), ReadChannel(3));
    }
}
