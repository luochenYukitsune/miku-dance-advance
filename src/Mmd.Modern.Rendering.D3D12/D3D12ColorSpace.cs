using System.Numerics;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Shared sRGB decoding for D3D12 material colors, sky lighting and backgrounds.</summary>
internal static class D3D12ColorSpace
{
    internal static float DecodeSrgb(float channel)
    {
        if (!float.IsFinite(channel) || channel <= 0f) return 0f;
        return channel <= 0.04045f ? channel / 12.92f : MathF.Pow((channel + 0.055f) / 1.055f, 2.4f);
    }

    private static float Unit(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    internal static Vector3 SrgbToLinear(Vector3 srgb) => new(
        DecodeSrgb(Unit(srgb.X)), DecodeSrgb(Unit(srgb.Y)), DecodeSrgb(Unit(srgb.Z)));

    internal static Vector4 SrgbToLinear(Vector4 srgba) => new(
        SrgbToLinear(new Vector3(srgba.X, srgba.Y, srgba.Z)), Unit(srgba.W));
}
