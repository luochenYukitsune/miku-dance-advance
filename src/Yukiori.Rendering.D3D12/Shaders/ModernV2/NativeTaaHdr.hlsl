// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// Linear FP16 HDR Native TAA (reversible Karis tonemap + YCoCg variance clipping + Catmull-Rom reprojection).
// Operates strictly in linear HDR without clamping >1.0 highlights to [0,1].

cbuffer TaaHdrConstants : register(b0)
{
    float4 Resolution; // width, height, 1/width, 1/height
    float4 Params;     // jitterX, jitterY, resetFlag, baseAlpha
};

Texture2D<float4> CurrentColor  : register(t0);
Texture2D<float4> HistoryColor  : register(t1);
Texture2D<float>  DepthTexture  : register(t2);
Texture2D<float2> MotionVectors : register(t3);
Texture2D<float>  ReactiveMask  : register(t4);
SamplerState      LinearClamp   : register(s0);

struct VSOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };
struct TaaOut { float4 Display : SV_Target0; float4 History : SV_Target1; };

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    o.Uv = float2((id << 1) & 2, id & 2);
    o.Position = float4(o.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float LumaHdr(float3 rgb)
{
    return dot(max(rgb, 0.0), float3(0.2126, 0.7152, 0.0722));
}

float3 SanitizeHdrTaa(float3 c)
{
    bool3 bad = isnan(c) | isinf(c);
    float3 finite = float3(bad.x ? 0.0 : c.x, bad.y ? 0.0 : c.y, bad.z ? 0.0 : c.z);
    return clamp(finite, 0.0, 64.0);
}

// Reversible Karis HDR tonemap keeps linear HDR highlights firefly-free during neighborhood clamping & blending.
float3 KarisCompress(float3 hdr)
{
    float3 c = SanitizeHdrTaa(hdr);
    return c / (1.0 + LumaHdr(c));
}

float3 KarisDecompress(float3 compressed)
{
    float3 c = max(compressed, 0.0);
    float l = min(LumaHdr(c), 0.999);
    float3 raw = c / max(1.0 - l, 1e-3);
    return all(isfinite(raw)) ? clamp(raw, 0.0, 64.0) : float3(0.0, 0.0, 0.0);
}

float3 RgbToYCoCg(float3 rgb)
{
    float y  = dot(rgb, float3( 0.25,  0.50,  0.25));
    float co = dot(rgb, float3( 0.50,  0.00, -0.50));
    float cg = dot(rgb, float3(-0.25,  0.50, -0.25));
    return float3(y, co, cg);
}

float3 YCoCgToRgb(float3 ycocg)
{
    float tmp = ycocg.x - ycocg.z;
    return max(float3(tmp + ycocg.y, ycocg.x + ycocg.z, tmp - ycocg.y), 0.0);
}

float3 ClipAabb(float3 aabbMin, float3 aabbMax, float3 history)
{
    float3 boxCenter = 0.5 * (aabbMax + aabbMin);
    float3 boxExtents = max(0.5 * (aabbMax - aabbMin), 1e-5);
    float3 offset = history - boxCenter;
    float3 unit = abs(offset / boxExtents);
    float maxUnit = max(unit.x, max(unit.y, unit.z));
    if (maxUnit > 1.0)
        return boxCenter + offset / maxUnit;
    return history;
}

float3 SampleHistoryCatmullRomHdr(float2 uv, float2 texSize, float2 invTexSize)
{
    float2 samplePos = uv * texSize;
    float2 texPos1 = floor(samplePos - 0.5) + 0.5;
    float2 f = samplePos - texPos1;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 offset12 = w2 / max(w12, 1e-5);
    float2 minUv = 0.5 * invTexSize;
    float2 maxUv = 1.0 - minUv;
    float2 texPos0 = clamp((texPos1 - 1.0) * invTexSize, minUv, maxUv);
    float2 texPos3 = clamp((texPos1 + 2.0) * invTexSize, minUv, maxUv);
    float2 texPos12 = clamp((texPos1 + offset12) * invTexSize, minUv, maxUv);

    float wA = w12.x * w0.y;
    float wB = w0.x * w12.y;
    float wC = w12.x * w12.y;
    float wD = w3.x * w12.y;
    float wE = w12.x * w3.y;

    float3 sA = KarisCompress(HistoryColor.SampleLevel(LinearClamp, float2(texPos12.x, texPos0.y), 0).rgb);
    float3 sB = KarisCompress(HistoryColor.SampleLevel(LinearClamp, float2(texPos0.x, texPos12.y), 0).rgb);
    float3 sC = KarisCompress(HistoryColor.SampleLevel(LinearClamp, float2(texPos12.x, texPos12.y), 0).rgb);
    float3 sD = KarisCompress(HistoryColor.SampleLevel(LinearClamp, float2(texPos3.x, texPos12.y), 0).rgb);
    float3 sE = KarisCompress(HistoryColor.SampleLevel(LinearClamp, float2(texPos12.x, texPos3.y), 0).rgb);
    float3 tapMin = min(sC, min(min(sA, sB), min(sD, sE)));
    float3 tapMax = max(sC, max(max(sA, sB), max(sD, sE)));
    float3 result = sA * wA + sB * wB + sC * wC + sD * wD + sE * wE;
    float totalW = wA + wB + wC + wD + wE;
    return clamp(result / max(totalW, 1e-5), tapMin, tapMax);
}

TaaOut PSTaaHdr(VSOut input)
{
    int2 maxCoord = max(int2(Resolution.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    float4 currentSample = CurrentColor.Load(int3(coord, 0));
    float3 currentHdr = SanitizeHdrTaa(currentSample.rgb);
    float currentAlpha = (isnan(currentSample.a) || isinf(currentSample.a)) ? 1.0 : saturate(currentSample.a);

    TaaOut output;
    if (Params.z > 0.5)
    {
        output.Display = float4(currentHdr, currentAlpha);
        output.History = float4(currentHdr, 1.0);
        return output;
    }

    float closestDepth = 2.0;
    int2 closestCoord = coord;
    float3 m1 = 0.0;
    float3 m2 = 0.0;
    float3 minYCoCg = float3(1e5, 1e5, 1e5);
    float3 maxYCoCg = float3(-1e5, -1e5, -1e5);

    [unroll] for (int dy = -1; dy <= 1; dy++)
    {
        [unroll] for (int dx = -1; dx <= 1; dx++)
        {
            int2 sc = clamp(coord + int2(dx, dy), int2(0, 0), maxCoord);
            float d = DepthTexture.Load(int3(sc, 0));
            if (d < closestDepth)
            {
                closestDepth = d;
                closestCoord = sc;
            }
            float3 compressed = KarisCompress(CurrentColor.Load(int3(sc, 0)).rgb);
            float3 c = RgbToYCoCg(compressed);
            m1 += c;
            m2 += c * c;
            minYCoCg = min(minYCoCg, c);
            maxYCoCg = max(maxYCoCg, c);
        }
    }

    float2 motionPixels = MotionVectors.Load(int3(closestCoord, 0));
    float2 prevUv = input.Uv + motionPixels * Resolution.zw;
    if (any(prevUv < 0.0) || any(prevUv > 1.0))
    {
        output.Display = float4(currentHdr, currentAlpha);
        output.History = float4(currentHdr, 1.0);
        return output;
    }

    float3 mean = m1 / 9.0;
    float3 stddev = sqrt(max(m2 / 9.0 - mean * mean, 0.0));
    float3 aabbMin = max(minYCoCg, mean - 1.15 * stddev);
    float3 aabbMax = min(maxYCoCg, mean + 1.15 * stddev);

    float3 currentCompressed = KarisCompress(currentHdr);
    float3 historyCompressed = SampleHistoryCatmullRomHdr(prevUv, Resolution.xy, Resolution.zw);
    float3 clampedHistoryCompressed = YCoCgToRgb(ClipAabb(aabbMin, aabbMax, RgbToYCoCg(historyCompressed)));

    float reactive = saturate(ReactiveMask.Load(int3(coord, 0)));
    float velocityWeight = saturate(length(motionPixels) * 0.015) * 0.14;
    float blendFactor = saturate(max(Params.w + velocityWeight, reactive * 0.88));

    float3 blendedCompressed = lerp(clampedHistoryCompressed, currentCompressed, blendFactor);
    float3 resolvedHdr = SanitizeHdrTaa(KarisDecompress(blendedCompressed));

    output.Display = float4(resolvedHdr, currentAlpha);
    output.History = float4(resolvedHdr, 1.0);
    return output;
}
