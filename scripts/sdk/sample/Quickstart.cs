using System.IO;
using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;

namespace CpuSample;

internal static class Quickstart
{
    // F.pmx 和 A.vmd 有一根骨、一个材质。宿主借出流，按自己的时钟推进一次。
    public static (Vector3 Root, bool Visible, float Tint) ReadPose(Stream pmx, Stream vmd)
    {
        using var actor = PmxCharacterLoader.Load(pmx, vmd);
        const double start = 1;
        actor.SampleAt(start);

        const double seconds = 1d / 60;
        double target = start + seconds * FramePlaybackClock.FramesPerSecond; // VMD 每秒 30 帧
        actor.Advance(target, seconds, applyImpulses: false);
        var root = actor.BoneWorldMatrices[0].Translation;
        var tint = actor.MorphChannels.TextureFactors[0].Diffuse.Add.X;
        return (root, actor.IsVisible, tint);
    }
}
