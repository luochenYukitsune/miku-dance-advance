// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// Real MSAA (2x/4x/8x) linear HDR + closest-depth G-Buffer & Depth resolve pass (SM6.0+ Global Root Signature 1.1).
// - ColorHdr: exact linear-space box average over all N samples (preserves premultiplied StraightAlpha edges accurately!).
// - WorldNormal / Velocity / SemanticMask / Depth: selects the closest-depth sample so SSAO, DepthRim,
//   TAA/upscalers, and BeforePostProcess depth hooks receive crisp, uncorrupted 1x geometry buffers.

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.Metrics:     width, height, 1/width, 1/height
// g_Post.Params0:     x = sampleCount (2, 4, or 8)
// g_Post.TexIndices0: x = msaaColorHdr, y = msaaNormal, z = msaaVelocity, w = msaaSemanticMask
// g_Post.TexIndices1: x = msaaDepth

struct ResolveMsaaOut
{
    float4 ColorHdr     : SV_Target0;
    float4 WorldNormal  : SV_Target1;
    float2 Velocity     : SV_Target2;
    float4 SemanticMask : SV_Target3;
    float  Depth        : SV_Depth;
};

ResolveMsaaOut PSResolveMsaa(FullscreenVSOut input)
{
    int2 maxCoord = max(int2(g_Post.Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    int sampleCount = clamp((int)round(g_Post.Params0.x), 1, 8);

    uint colorIdx = g_Post.TexIndices0.x;
    uint normIdx  = g_Post.TexIndices0.y;
    uint velIdx   = g_Post.TexIndices0.z;
    uint semIdx   = g_Post.TexIndices0.w;
    uint depthIdx = g_Post.TexIndices1.x;

    float3 sumRgb = float3(0.0, 0.0, 0.0);
    float sumAlpha = 0.0;
    float bestDepth = 0.0;
    int bestSample = 0;

    [loop]
    for (int s = 0; s < sampleCount; s++)
    {
        float4 c = LoadBindless2DMs(colorIdx, coord, s);
        sumRgb += SanitizeHdr(c.rgb);
        sumAlpha += (isnan(c.a) || isinf(c.a)) ? 1.0 : saturate(c.a);

        float d = LoadBindlessDepthMs(depthIdx, coord, s);
        if (d > bestDepth)
        {
            bestDepth = d;
            bestSample = s;
        }
    }

    float invN = 1.0 / (float)sampleCount;
    ResolveMsaaOut o;
    o.ColorHdr = float4(SanitizeHdr(sumRgb * invN), saturate(sumAlpha * invN));
    o.WorldNormal = LoadBindless2DMs(normIdx, coord, bestSample);
    o.Velocity = LoadBindless2DMs(velIdx, coord, bestSample).xy;
    o.SemanticMask = LoadBindless2DMs(semIdx, coord, bestSample);
    o.Depth = saturate(bestDepth);
    return o;
}
