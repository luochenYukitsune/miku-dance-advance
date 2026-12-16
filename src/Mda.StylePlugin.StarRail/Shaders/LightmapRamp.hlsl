// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer PluginStyleConstants : register(b0, space2) {
    float4 StarRampParams0;  // stripCount, rampMix, shadowSoftness, shadowStrength
    float4 StarRampParams1;  // specularStrength, specularPower, hasCoolRamp, rampIsSrgb
    float4 StarRampChannels; // shadowIsRed (0=G, 1=R), specularIsAlpha (0=B, 1=A), 0, 0
};
Texture2D<float4> StarRampLightmap : register(t0, space2);
Texture2D<float4> StarWarmRampMap : register(t1, space2);
Texture2D<float4> StarCoolRampMap : register(t2, space2);

float StarRampProgress(float nDotL, float shadowMask, float visibility) {
    float halfLambert = saturate(nDotL * .5 + .5);
    float scaled = halfLambert * 2 * shadowMask;
    float halfWidth = max(StarRampParams0.z * .2, 0);
    float band;
    if (halfWidth <= 1e-5) band = scaled >= .4 ? 1 : 0;
    else band = saturate((scaled - (.4 - halfWidth)) / (2 * halfWidth));
    if (EyePosition.w < 1) band = lerp(1, band, EyePosition.w);
    if (GroundDirection.w < 1) visibility = lerp(1, visibility, GroundDirection.w);
    return band * visibility;
}

float3 StarRampDecode(float3 rgb) {
    if (StarRampParams1.w <= .5) return rgb;
    float3 low = rgb / 12.92;
    float3 high = pow(max((rgb + .055) / 1.055, 0), 2.4);
    return float3(rgb.x <= .04045 ? low.x : high.x, rgb.y <= .04045 ? low.y : high.y, rgb.z <= .04045 ? low.z : high.z);
}

float3 StarRampSampleClosestClamp(Texture2D<float4> tex, float2 uv) {
    uint width, height;
    tex.GetDimensions(width, height);
    int2 pixel = min((int2)floor(saturate(uv) * float2(width, height)), int2(width - 1, height - 1));
    return StarRampDecode(tex.Load(int3(pixel, 0)).rgb);
}

float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    float4 lm = StarRampLightmap.SampleLevel(MdaLinearWrapSampler, v.Uv, 0);
    float shadowMask = StarRampChannels.x > .5 ? lm.r : lm.g;
    return StarRampProgress(dot(n, l), shadowMask, visibility);
}

float3 MdaStylePaletteFactor(SurfaceOutput v, float blend, float nDotL, float visibility) {
    float4 lm = StarRampLightmap.SampleLevel(MdaLinearWrapSampler, v.Uv, 0);
    float shadowMask = StarRampChannels.x > .5 ? lm.r : lm.g;
    float rampU = saturate(.5 * blend + (max(shadowMask, .001) * .85 + .15));
    float strips = max(StarRampParams0.x, 1);
    float row = fmod(floor(saturate(lm.a) * strips), strips);
    float blenderY = (row + .5) / strips;
    float rampV = 1 - blenderY;
    float3 warm = StarRampSampleClosestClamp(StarWarmRampMap, float2(rampU, rampV));
    float3 rampColor = warm;
    if (StarRampParams1.z > .5) {
        float3 cool = StarRampSampleClosestClamp(StarCoolRampMap, float2(rampU, rampV));
        rampColor = lerp(cool, warm, saturate(StarRampParams0.y));
    }
    float gamma = max(StarRampParams0.w, 0);
    return gamma == 0 ? float3(1, 1, 1) : pow(max(rampColor, 0), gamma);
}

float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor) {
    if (StarRampParams1.x <= 0) return 0;
    float4 lm = StarRampLightmap.SampleLevel(MdaLinearWrapSampler, v.Uv, 0);
    float shadowMask = StarRampChannels.x > .5 ? lm.r : lm.g;
    float specMask = StarRampChannels.y > .5 ? lm.a : lm.b;
    float3 toEye = EyePosition.xyz - v.WorldPosition;
    float eyeLen2 = dot(toEye, toEye);
    float3 view = eyeLen2 > 1e-8 ? toEye * rsqrt(eyeLen2) : float3(0, 0, -1);
    float3 alignedView = dot(n, view) < 0 ? -view : view;
    float3 halfSum = l + alignedView;
    float halfLen2 = dot(halfSum, halfSum);
    float3 halfVec = halfLen2 > 1e-8 ? halfSum * rsqrt(halfLen2) : n;
    float lobe = pow(max(dot(n, halfVec), .001), StarRampParams1.y);
    float litGate = StarRampProgress(dot(n, l), shadowMask, 1);
    float spec = saturate(lobe * specMask) * litGate * StarRampParams1.x;
    return saturate(spec.xxx);
}