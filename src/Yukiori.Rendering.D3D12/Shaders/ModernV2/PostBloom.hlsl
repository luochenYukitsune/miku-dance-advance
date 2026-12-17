// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// M2 Linear FP16 HDR Bloom (Karis firefly-suppressed prefilter + soft knee, 13-tap downsample, 9-tap tent upsample, additive linear composite).
// Operates strictly in Linear FP16 HDR (NO sRGB squaring hacks!).

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.Metrics:     dstW, dstH, 1/srcW, 1/srcH
// g_Post.Params0:     x=threshold, y=softKnee, z=intensity, w=filterRadius
// g_Post.TexIndices0: x=srcTex0, y=srcTex1 (for upsample/composite)

float3 SoftThreshold(float3 hdr, float threshold, float knee)
{
    float luma = max(hdr.r, max(hdr.g, hdr.b));
    float soft = luma - threshold + knee;
    soft = clamp(soft, 0.0, 2.0 * knee);
    soft = soft * soft / max(4.0 * knee, 1e-5);
    float contribution = max(soft, luma - threshold) / max(luma, 1e-5);
    return max(hdr * max(contribution, 0.0), 0.0);
}

float KarisWeight(float3 c)
{
    return 1.0 / (1.0 + LuminanceRec709(max(c, 0.0)));
}

float3 PrefilterTap(uint src, uint semIdx, float2 uv, float threshold, float knee)
{
    float3 hdr = SanitizeHdr(SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv, 0.0).rgb);
    float3 extracted = SoftThreshold(hdr, threshold, knee);
    // Semantic mask attenuation protects anime Face/Skin/Eye from bloom haze washout
    // while still permitting intentional strong HDR emissives (> 2.0 linear).
    if (semIdx != MDA_INVALID_RESOURCE && any(extracted > 1e-5))
    {
        float4 semRaw = SampleBindless2DLevel(semIdx, MDA_SAMPLER_POINT_CLAMP, uv, 0.0);
        // Uncovered sky / clear background carries SemanticMask = 0; suppress sky bleed over foreground characters.
        if (dot(semRaw, semRaw) < 1e-6)
            return float3(0.0, 0.0, 0.0);
        uint role, semFlags;
        float reactive, aoW;
        DecodeSemanticMask(semRaw, role, semFlags, reactive, aoW);
        if (role == MDA_ROLE_FACE || role == MDA_ROLE_SKIN || (semFlags & MDA_SEM_IS_FACE_OR_EYE) != 0u)
        {
            float peak = max(hdr.r, max(hdr.g, hdr.b));
            float emissiveBypass = smoothstep(1.8, 2.8, peak);
            extracted *= lerp(0.25, 1.0, emissiveBypass);
        }
    }
    return extracted;
}

float4 PSBloomPrefilter(FullscreenVSOut input) : SV_Target0
{
    float2 texel = g_Post.Metrics.zw;
    uint src = g_Post.TexIndices0.x;
    uint semIdx = g_Post.TexIndices0.y;
    float threshold = max(g_Post.Params0.x, 0.0);
    float knee = max(g_Post.Params0.y, 0.02);

    // 4-sample box with Karis luminance weighting suppresses single-pixel HDR fireflies cleanly.
    float3 s0 = PrefilterTap(src, semIdx, input.Uv + texel * float2(-0.5, -0.5), threshold, knee);
    float3 s1 = PrefilterTap(src, semIdx, input.Uv + texel * float2( 0.5, -0.5), threshold, knee);
    float3 s2 = PrefilterTap(src, semIdx, input.Uv + texel * float2(-0.5,  0.5), threshold, knee);
    float3 s3 = PrefilterTap(src, semIdx, input.Uv + texel * float2( 0.5,  0.5), threshold, knee);

    float w0 = KarisWeight(s0);
    float w1 = KarisWeight(s1);
    float w2 = KarisWeight(s2);
    float w3 = KarisWeight(s3);
    float3 avg = (s0 * w0 + s1 * w1 + s2 * w2 + s3 * w3) / max(w0 + w1 + w2 + w3, 1e-5);
    return float4(SanitizeHdr(avg), 1.0);
}

float4 PSBloomDownsample(FullscreenVSOut input) : SV_Target0
{
    // Jimenez (Call of Duty: Advanced Warfare) 13-tap energy-preserving downsample filter.
    float2 t = g_Post.Metrics.zw;
    uint src = g_Post.TexIndices0.x;
    float2 uv = input.Uv;

    float3 a = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-2.0, -2.0), 0.0).rgb;
    float3 b = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 0.0, -2.0), 0.0).rgb;
    float3 c = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 2.0, -2.0), 0.0).rgb;
    float3 d = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-1.0, -1.0), 0.0).rgb;
    float3 e = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 1.0, -1.0), 0.0).rgb;
    float3 f = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-2.0,  0.0), 0.0).rgb;
    float3 g = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv, 0.0).rgb;
    float3 h = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 2.0,  0.0), 0.0).rgb;
    float3 i = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-1.0,  1.0), 0.0).rgb;
    float3 j = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 1.0,  1.0), 0.0).rgb;
    float3 k = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-2.0,  2.0), 0.0).rgb;
    float3 l = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 0.0,  2.0), 0.0).rgb;
    float3 m = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 2.0,  2.0), 0.0).rgb;

    float3 sum = g * 0.125;
    sum += (a + c + k + m) * 0.03125;
    sum += (b + f + h + l) * 0.0625;
    sum += (d + e + i + j) * 0.125;
    return float4(max(sum, 0.0), 1.0);
}

float4 PSBloomUpsample(FullscreenVSOut input) : SV_Target0
{
    // 9-tap tent filter upsample combined with current mip level.
    float2 t = g_Post.Metrics.zw * max(g_Post.Params0.w, 0.25);
    uint lowMip = g_Post.TexIndices0.x;
    uint highMip = g_Post.TexIndices0.y;
    float2 uv = input.Uv;

    float3 tent = 0.0;
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-1.0, -1.0), 0.0).rgb * (1.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 0.0, -1.0), 0.0).rgb * (2.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 1.0, -1.0), 0.0).rgb * (1.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-1.0,  0.0), 0.0).rgb * (2.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv, 0.0).rgb * (4.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 1.0,  0.0), 0.0).rgb * (2.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2(-1.0,  1.0), 0.0).rgb * (1.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 0.0,  1.0), 0.0).rgb * (2.0 / 16.0);
    tent += SampleBindless2DLevel(lowMip, MDA_SAMPLER_LINEAR_CLAMP, uv + t * float2( 1.0,  1.0), 0.0).rgb * (1.0 / 16.0);

    float3 baseMip = SampleBindless2DLevel(highMip, MDA_SAMPLER_LINEAR_CLAMP, uv, 0.0).rgb;
    return float4(max(baseMip + tent * 0.85, 0.0), 1.0);
}

float4 PSBloomComposite(FullscreenVSOut input) : SV_Target0
{
    float4 scene = SampleBindless2DLevel(g_Post.TexIndices0.x, MDA_SAMPLER_LINEAR_CLAMP, input.Uv, 0.0);
    float3 bloom = SanitizeHdr(SampleBindless2DLevel(g_Post.TexIndices0.y, MDA_SAMPLER_LINEAR_CLAMP, input.Uv, 0.0).rgb);
    float intensity = max(g_Post.Params0.z, 0.0);
    float sceneAlpha = saturate(scene.a);
    return float4(SanitizeHdr(SanitizeHdr(scene.rgb) + bloom * (intensity * sceneAlpha)), sceneAlpha);
}

// Linear FP16 HDR separable anime Diffusion (soft atmospheric glow without sRGB squaring corruption).
// g_Post.Params0: x=strength, y=extent, z=isVertical (0=H, 1=V), w=pad
// g_Post.TexIndices0: x=blurSrcTex, y=originalHdrTex (vertical composite pass)
float4 PSDiffusionBlur(FullscreenVSOut input) : SV_Target0
{
    static const float weights[5] = { 0.227027, 0.1945946, 0.1216216, 0.054054, 0.016216 };
    bool vertical = g_Post.Params0.z > 0.5;
    float extent = max(g_Post.Params0.y, 0.0);
    float stepScale = extent * 1.75;
    float2 stepUv = vertical
        ? float2(0.0, stepScale)
        : float2(stepScale * g_Post.Metrics.y * g_Post.Metrics.z, 0.0);
    uint src = g_Post.TexIndices0.x;

    float4 center = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, input.Uv, 0.0);
    float4 sum = float4(SanitizeHdr(center.rgb), saturate(center.a)) * weights[0];
    if (extent > 1e-6)
    {
        [unroll] for (int k = 1; k < 5; k++)
        {
            float2 off = stepUv * float(k);
            float4 sp = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, saturate(input.Uv + off), 0.0);
            float4 sm = SampleBindless2DLevel(src, MDA_SAMPLER_LINEAR_CLAMP, saturate(input.Uv - off), 0.0);
            sum += float4(SanitizeHdr(sp.rgb), saturate(sp.a)) * weights[k];
            sum += float4(SanitizeHdr(sm.rgb), saturate(sm.a)) * weights[k];
        }
    }
    else
    {
        sum = float4(SanitizeHdr(center.rgb), saturate(center.a));
    }

    if (!vertical)
        return float4(SanitizeHdr(sum.rgb), saturate(sum.a));

    float4 orig = SampleBindless2DLevel(g_Post.TexIndices0.y, MDA_SAMPLER_LINEAR_CLAMP, input.Uv, 0.0);
    float origAlpha = saturate(orig.a);
    float3 origRgb = SanitizeHdr(orig.rgb);
    float strength = saturate(g_Post.Params0.x);
    // Energy-conserving soft screen-like linear HDR lift (avoids clipping >1.0 highlights to grey or squaring strength)
    float3 softLift = origRgb + max(sum.rgb - origRgb * 0.25, 0.0) * (0.45 * origAlpha);
    float3 mixed = lerp(origRgb, max(softLift, origRgb), strength);
    return float4(SanitizeHdr(mixed), origAlpha);
}
