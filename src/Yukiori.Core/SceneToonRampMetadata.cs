// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>Origin of a material's toon ramp metadata.</summary>
public enum SceneToonSourceKind : byte
{
    None = 0,
    CommonPreset = 1,
    AuthoredSeparate = 2,
}

/// <summary>
/// Full multi-band toon ramp metadata preserved for Modern V2 rendering while allowing V1 OriginalStyle
/// to keep <see cref="SceneMaterial.ToonTexture"/> at -1 when legacy behavior expects it.
/// </summary>
public sealed record SceneToonRampMetadata(
    SceneToonSourceKind SourceKind,
    int CommonToonIndex = -1,
    SceneTexture? Texture = null,
    Vector4? UvTransform = null,
    Vector3? ShadowColorOverride = null)
{
    private static readonly SceneTexture[] CachedProceduralCommonToons = BuildProceduralCache();

    public static SceneToonRampMetadata None { get; } = new(SceneToonSourceKind.None);

    /// <summary>Returns the authored toon ramp texture when present, or a cached procedural common toon
    /// texture for <see cref="SceneToonSourceKind.CommonPreset"/> (0..9); otherwise null.</summary>
    public SceneTexture? ResolveTexture()
    {
        if (Texture is not null)
            return Texture;
        if (SourceKind == SceneToonSourceKind.CommonPreset && CommonToonIndex is >= 0 and < 10)
            return CachedProceduralCommonToons[CommonToonIndex];
        return null;
    }

    /// <summary>Samples the full toon ramp curve at <paramref name="ndotl"/> in [0, 1] (0 = shadow, 1 = lit).
    /// Supports both horizontal procedural ramps (Width &gt; Height) and vertical MMD authored bitmaps (Height &gt;= Width).</summary>
    public Vector3 SampleRamp(float ndotl)
    {
        float t = Math.Clamp(float.IsFinite(ndotl) ? ndotl : 1f, 0f, 1f);
        var resolved = ResolveTexture();
        if (resolved is null)
            return ShadowColorOverride is { } shadow ? Vector3.Lerp(shadow, Vector3.One, t) : Vector3.One;

        var rgba = resolved.Rgba;
        int w = resolved.Width;
        int h = resolved.Height;

        if (w > h && h == 1)
        {
            // Horizontal 1D procedural ramp: u = 0 is dark (shadow), u = 1 is bright (lit).
            float fx = t * (w - 1);
            int x0 = Math.Clamp((int)MathF.Floor(fx), 0, w - 1);
            int x1 = Math.Clamp(x0 + 1, 0, w - 1);
            float frac = fx - x0;
            return Vector3.Lerp(ReadRgb(rgba, x0 * 4), ReadRgb(rgba, x1 * 4), frac);
        }

        // Vertical MMD toon ramp: v = 0 (top) is lit, v = 1 (bottom) is shadow (or transformed by UvTransform).
        float v = UvTransform is { } tr ? Math.Clamp(tr.Y * t + tr.W, 0f, 1f) : (1f - t);
        float fy = v * (h - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, h - 1);
        int y1 = Math.Clamp(y0 + 1, 0, h - 1);
        float yFrac = fy - y0;
        int xMid = w / 2;
        return Vector3.Lerp(ReadRgb(rgba, (y0 * w + xMid) * 4), ReadRgb(rgba, (y1 * w + xMid) * 4), yFrac);
    }

    public void Validate()
    {
        if (!Enum.IsDefined(SourceKind))
            throw new ArgumentOutOfRangeException(nameof(SourceKind), "Unknown toon source kind.");
        if (SourceKind == SceneToonSourceKind.CommonPreset && CommonToonIndex is < 0 or > 9)
            throw new ArgumentOutOfRangeException(nameof(CommonToonIndex), "Common toon preset index must be between 0 and 9.");
        if (SourceKind != SceneToonSourceKind.CommonPreset && CommonToonIndex != -1)
            throw new ArgumentOutOfRangeException(nameof(CommonToonIndex), "CommonToonIndex must be -1 when SourceKind is not CommonPreset.");
        if (UvTransform is { } uv && (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y) || !float.IsFinite(uv.Z) || !float.IsFinite(uv.W)))
            throw new ArgumentException("Toon UV transform must be finite.", nameof(UvTransform));
        if (ShadowColorOverride is { } shadow && (!float.IsFinite(shadow.X) || !float.IsFinite(shadow.Y) || !float.IsFinite(shadow.Z)))
            throw new ArgumentException("Toon shadow color override must be finite.", nameof(ShadowColorOverride));
    }

    private static Vector3 ReadRgb(ReadOnlySpan<byte> rgba, int offset) =>
        new(rgba[offset] / 255f, rgba[offset + 1] / 255f, rgba[offset + 2] / 255f);

    private static SceneTexture[] BuildProceduralCache()
    {
        var cache = new SceneTexture[10];
        for (int i = 0; i < cache.Length; i++)
            cache[i] = SceneTexture.ProceduralToon(i);
        return cache;
    }
}
