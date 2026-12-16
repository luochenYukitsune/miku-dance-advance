// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer PluginStyleConstants : register(b0, space2) {
    float4 FaceSdfForward;
    float4 FaceSdfRight;
    float4 FaceSdfParameters;
};
Texture2D<float4> FaceSdfMap : register(t0, space2);
Texture2D<float4> FaceCombinedMap : register(t1, space2);
float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    float f = dot(FaceSdfForward.xyz, l);
    float r = dot(FaceSdfRight.xyz, l);
    float planeLengthSquared = f * f + r * r;
    if (planeLengthSquared <= 1e-8)
        return EndfieldLightResponseCore(dot(n, l), visibility);
    float inverseLength = rsqrt(planeLengthSquared);
    f *= inverseLength;
    r *= inverseLength;
    float2 faceUv = v.Uv;
    if (r <= 0) faceUv.x = 1 - faceUv.x;
    float3 sdf = FaceSdfMap.SampleLevel(MdaLinearWrapSampler, faceUv, 0).rgb;
    float2 combined = FaceCombinedMap.SampleLevel(MdaLinearWrapSampler, v.Uv, 0).rg;
    float value = saturate(saturate(sdf.r + sdf.b) * sdf.g - combined.g);
    float scale = combined.r > 0 ? combined.r : 1;
    float center = FaceSdfParameters.y - (f * .5 + .5);
    float lower = saturate(scale * (center - FaceSdfParameters.x));
    float upper = center + FaceSdfParameters.x;
    float band = upper == lower ? 0 : saturate((value - lower) / (upper - lower));
    if (EyePosition.w < 1) band = lerp(1, band, EyePosition.w);
    if (GroundDirection.w < 1) visibility = lerp(1, visibility, GroundDirection.w);
    return band * visibility;
}