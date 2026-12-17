// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// High-quality RenderScale filter:
// - >1.0x downsampling: 4x4 Lanczos-2 (windowed sinc) filter to prevent moire & shimmer.
// - <1.0x upsampling: neighborhood-clamped 4x4 Catmull-Rom bicubic for crisp anime edges.
// - Supports both Linear FP16 HDR (ModeFlags.y > 0.5) and sRGB RGBA8 (linearized during filter).
// - Uses integer Texture2D.Load() so ZERO StaticSamplers are needed (full ID3D12PipelineLibrary caching).

cbuffer RenderScaleConstants : register(b0)
{
    float4 SrcSize;    // srcW, srcH, 1/srcW, 1/srcH
    float4 DstSize;    // dstW, dstH, 1/dstW, 1/dstH
    float4 ModeFlags;  // x=isDownsample (0/1), y=isLinearHdr (0/1), z=scaleRatioX, w=scaleRatioY
};

Texture2D<float4> InputTexture : register(t0);

struct VSOut
{
    float4 Pos : SV_Position;
    float2 Uv  : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.Pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    o.Uv = uv;
    return o;
}

float3 SrgbToLinear(float3 c)
{
    c = max(c, 0.0);
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, 1e-7), 2.4);
    return lerp(hi, lo, step(c, 0.04045));
}

float3 LinearToSrgb(float3 c)
{
    c = max(c, 0.0);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 1e-7), 1.0 / 2.4) - 0.055;
    return saturate(lerp(hi, lo, step(c, 0.0031308)));
}

float Lanczos2(float x)
{
    float ax = abs(x);
    if (ax < 1e-4) return 1.0;
    if (ax >= 2.0) return 0.0;
    float pix = 3.14159265 * ax;
    return (sin(pix) / pix) * (sin(0.5 * pix) / (0.5 * pix));
}

float CatmullRomWeight(float x)
{
    float ax = abs(x);
    if (ax < 1.0) return 1.5 * ax * ax * ax - 2.5 * ax * ax + 1.0;
    if (ax < 2.0) return -0.5 * ax * ax * ax + 2.5 * ax * ax - 4.0 * ax + 2.0;
    return 0.0;
}

float4 LoadLinear(int2 coord, int2 maxCoord, bool isLinearHdr)
{
    float4 s = InputTexture.Load(int3(clamp(coord, int2(0, 0), maxCoord), 0));
    if (!isLinearHdr)
        s.rgb = SrgbToLinear(s.rgb);
    return s;
}

float4 PSMain(VSOut i) : SV_Target
{
    bool isDownsample = ModeFlags.x > 0.5;
    bool isLinearHdr = ModeFlags.y > 0.5;
    int2 maxCoord = max(int2(SrcSize.xy) - 1, int2(0, 0));

    float2 srcPos = i.Uv * SrcSize.xy - 0.5;
    int2 baseCoord = int2(floor(srcPos));
    float2 fracPos = srcPos - float2(baseCoord);

    float4 sum = 0.0;
    float weightSum = 0.0;
    float4 minNeighbor = float4(1e6, 1e6, 1e6, 1e6);
    float4 maxNeighbor = float4(-1e6, -1e6, -1e6, -1e6);

    float2 filterScale = isDownsample ? max(ModeFlags.zw, 1.0) : float2(1.0, 1.0);
    float2 invFilterScale = 1.0 / filterScale;

    [unroll] for (int dy = -1; dy <= 2; dy++)
    {
        float dyDist = (float(dy) - fracPos.y) * invFilterScale.y;
        float wy = isDownsample ? Lanczos2(dyDist) : CatmullRomWeight(dyDist);
        [unroll] for (int dx = -1; dx <= 2; dx++)
        {
            float dxDist = (float(dx) - fracPos.x) * invFilterScale.x;
            float wx = isDownsample ? Lanczos2(dxDist) : CatmullRomWeight(dxDist);
            float w = wx * wy;
            float4 texel = LoadLinear(baseCoord + int2(dx, dy), maxCoord, isLinearHdr);
            sum += texel * w;
            weightSum += w;
            if (dx >= 0 && dx <= 1 && dy >= 0 && dy <= 1)
            {
                minNeighbor = min(minNeighbor, texel);
                maxNeighbor = max(maxNeighbor, texel);
            }
        }
    }

    float4 filtered = sum / max(weightSum, 1e-5);
    // Prevent Lanczos/Catmull-Rom negative ringing halos around crisp anime edges.
    filtered = clamp(filtered, minNeighbor, maxNeighbor);
    if (!isLinearHdr)
        filtered.rgb = LinearToSrgb(filtered.rgb);
    else
        filtered.rgb = max(filtered.rgb, 0.0);
    filtered.a = saturate(filtered.a);
    return filtered;
}
