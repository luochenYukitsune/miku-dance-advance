// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// M2 HDR Exposure -> Color-Preserving ToneMapping -> Exact Linear-to-sRGB OETF (FP16 HDR -> R8G8B8A8_UNorm display sRGB).
// Modes:
//   0 = None (clamp + sRGB OETF)
//   1 = GT Uchimura (Default — preserves saturated anime colors cleanly without ACES hue shift)
//   2 = Khronos PBR Neutral (clean-room HLSL implementation of published specification)
//   3 = AgX (Troy Sobotka inset/outset + sigmoid filmic rolloff)

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.Params0:     x=exposureMultiplier, y=toneMapMode, z=contrastDelta (-0.5..0.5, 0=identity), w=saturation (1=identity)
// g_Post.Params1:     x=straightAlpha (0/1), y=hasGrading (0/1), z=shoulder (0..1), w=pad
// g_Post.Color0:      shadowTint (rgb)
// g_Post.Color1:      highlightTint (rgb)
// g_Post.TexIndices0: x=hdrInputTexIdx

float GtUchimuraChannel(float x)
{
    // Hajime Uchimura (Gran Turismo, SIGGRAPH Asia) tone curve tuned for crisp, bright anime linear HDR:
    // Gentle black toe (c=1.04) avoids gray shadow mud; 1:1 linear transparency up to 0.683 linear; silky >1.0 highlight rolloff.
    const float P = 1.0;   // max display brightness
    const float a = 1.0;   // linear contrast
    const float m = 0.12;  // linear section start
    const float l = 0.64;  // linear section length
    const float c = 1.04;  // black tightness
    const float b = 0.0;   // pedestal

    float l0 = ((P - m) * l) / a;
    float S0 = m + l0;
    float S1 = m + a * l0;
    float C2 = (a * P) / (P - S1);
    float CP = -C2 / P;

    float w0 = 1.0 - smoothstep(0.0, m, x);
    float w2 = step(m + l0, x);
    float w1 = 1.0 - w0 - w2;

    float T = x > 1e-6 ? (m * pow(x / m, c) + b) : b;
    float L = m + a * (x - m);
    float S = P - (P - S1) * exp(CP * (x - S0));
    return T * w0 + L * w1 + S * w2;
}

float3 ToneMapGtUchimura(float3 hdr)
{
    float3 x = max(hdr, 0.0);
    // Preserve hue cleanly by applying Uchimura curve per channel blended mildly with luminance-ratio scaling.
    float3 perChannel = float3(GtUchimuraChannel(x.r), GtUchimuraChannel(x.g), GtUchimuraChannel(x.b));
    float peak = max(x.r, max(x.g, x.b));
    if (peak <= 1e-5)
        return float3(0.0, 0.0, 0.0);
    float mappedPeak = GtUchimuraChannel(peak);
    float3 huePreserved = x * (mappedPeak / peak);
    // Mild desaturation only in bright highlights (peak > 1.0) so anime reds/pinks/blues stay vibrant!
    float highlightBlend = smoothstep(0.85, 2.5, peak) * 0.45;
    return saturate(lerp(huePreserved, perChannel, highlightBlend));
}

// Khronos PBR Neutral tone-mapping curve (clean-room HLSL implementation of the published
// KhronosGroup/ToneMapping mathematical specification; see THIRD_PARTY_NOTICES.md).
float3 ToneMapPbrNeutral(float3 color)
{
    color = max(color, 0.0);
    const float startCompression = 0.8 - 0.04;
    const float desaturation = 0.15;

    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
    color -= offset;

    float peak = max(color.r, max(color.g, color.b));
    if (peak < startCompression)
        return saturate(color);

    const float d = 1.0 - startCompression;
    float newPeak = 1.0 - d * d / (peak + d - startCompression);
    color *= newPeak / max(peak, 1e-5);

    float g = 1.0 - 1.0 / (desaturation * (peak - newPeak) + 1.0);
    return saturate(lerp(color, float3(newPeak, newPeak, newPeak), g));
}

// Troy Sobotka AgX approximation (inset matrix -> log2 -> 6th-order sigmoid -> outset matrix)
float3 AgxDefaultContrastApprox(float3 x)
{
    float3 x2 = x * x;
    float3 x4 = x2 * x2;
    return + 15.5     * x4 * x2
           - 40.14    * x4 * x
           + 31.96    * x4
           - 6.868    * x2 * x
           + 0.4298   * x2
           + 0.1191   * x
           - 0.00232;
}

float3 ToneMapAgX(float3 hdr)
{
    static const float3x3 agxInset = float3x3(
        0.842479062253094,  0.0423282422610123, 0.0423756549057051,
        0.0784335999999992, 0.878468636469772,  0.0784336,
        0.0792237451477643, 0.0791661274605434, 0.879142973793104);
    static const float3x3 agxOutset = float3x3(
         1.19687900512017,   -0.0528968517574562, -0.0529716355144438,
        -0.0980208811401368,  1.15190312990417,   -0.0980434501171241,
        -0.0990297440797205, -0.0989611768448433,  1.15107367264116);

    const float minEv = -12.47393;
    const float maxEv = 4.026069;

    float3 val = mul(max(hdr, 0.0), agxInset);
    val = clamp(log2(max(val, 1e-10)), minEv, maxEv);
    val = (val - minEv) / (maxEv - minEv);
    val = AgxDefaultContrastApprox(val);
    val = mul(val, agxOutset);
    // AgX sigmoid output is already display-encoded; decode exact IEC sRGB to linear before final OETF.
    return SrgbToLinearExact(saturate(val));
}

float ApplyDisplayToneCurve(float x, float contrastDelta, float shoulder)
{
    x = saturate(x);
    if (abs(contrastDelta) > 1e-5)
    {
        float s = x * x * (3.0 - 2.0 * x);
        x = saturate(lerp(x, s, contrastDelta));
    }
    if (shoulder > 1e-5)
    {
        float knee = 0.68;
        if (x > knee)
        {
            float t = (x - knee) / (1.0 - knee);
            float compressed = knee + (1.0 - knee) * (t / (1.0 + shoulder * t));
            x = saturate(compressed);
        }
    }
    return x;
}

float4 PSToneMap(FullscreenVSOut input) : SV_Target0
{
    int2 maxCoord = max(int2(g_Post.Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    float4 sampleHdr = LoadBindless2D(g_Post.TexIndices0.x, coord);
    float alpha = (isnan(sampleHdr.a) || isinf(sampleHdr.a)) ? 1.0 : saturate(sampleHdr.a);
    uint alphaMode = (uint)round(g_Post.Params1.x);
    bool hasPremulInput = alphaMode > 0u;
    float quantizedAlpha = alphaMode == 1u ? round(saturate(alpha) * 255.0) / 255.0 : alpha;

    float3 linearRgb = SanitizeHdr(sampleHdr.rgb);
    if (hasPremulInput)
    {
        if ((alphaMode == 1u && quantizedAlpha <= 0.0) || alpha <= 1e-4)
            return float4(0.0, 0.0, 0.0, 0.0);
        linearRgb = SanitizeHdr(linearRgb / alpha);
    }

    // Step 1: Linear HDR Exposure BEFORE ToneMapping!
    float exposureMul = max(g_Post.Params0.x, 0.0);
    linearRgb = SanitizeHdr(linearRgb * exposureMul);

    // Step 2: Color-Preserving Tone Mapping
    uint mode = (uint)round(g_Post.Params0.y);
    float3 mappedLinear;
    if (mode == MDA_TONEMAP_GT_UCHIMURA)
        mappedLinear = ToneMapGtUchimura(linearRgb);
    else if (mode == MDA_TONEMAP_PBR_NEUTRAL)
        mappedLinear = ToneMapPbrNeutral(linearRgb);
    else if (mode == MDA_TONEMAP_AGX)
        mappedLinear = ToneMapAgX(linearRgb);
    else
        mappedLinear = saturate(linearRgb);

    // Step 3: Exact IEC 61966-2-1 Linear-to-sRGB OETF encoding into display domain
    float3 srgb = LinearToSrgbExact(mappedLinear);

    // Step 4: Optional display-domain D3D12ToneCurveOptions grading (matches ToneCurve.hlsl 1:1:
    // 0-centered S-curve contrastDelta, highlight shoulder, peak-preserving chroma saturation, split tints).
    if (g_Post.Params1.y > 0.5 && !(alphaMode == 0u && alpha <= 1e-5))
    {
        float contrastDelta = g_Post.Params0.z;
        float saturation = g_Post.Params0.w;
        float shoulder = g_Post.Params1.z;
        float peak = max(srgb.r, max(srgb.g, srgb.b));
        if (peak > 1e-5)
        {
            float3 pigment = srgb / peak;
            float luma = LuminanceRec709(srgb);
            if (abs(saturation - 1.0) > 1e-5)
            {
                float chroma = 1.0 - min(pigment.r, min(pigment.g, pigment.b));
                if (chroma > 1e-5)
                    pigment = 1.0 + (pigment - 1.0) * min(saturation, 1.0 / chroma);
            }
            float curvedPeak = ApplyDisplayToneCurve(peak, contrastDelta, shoulder);
            srgb = pigment * curvedPeak;
            float3 split = lerp(g_Post.Color0.rgb, g_Post.Color1.rgb, smoothstep(0.15, 0.85, luma));
            srgb = saturate(srgb * split);
        }
    }

    srgb = saturate(srgb);
    if (alphaMode == 2u)
        srgb *= alpha;
    return float4(srgb, alphaMode == 1u ? quantizedAlpha : alpha);
}
