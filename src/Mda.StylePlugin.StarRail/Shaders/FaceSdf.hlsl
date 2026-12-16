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

float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    float f = dot(FaceSdfForward.xyz, l);
    float r = dot(FaceSdfRight.xyz, l);
    float planeLengthSquared = f * f + r * r;
    if (planeLengthSquared <= 1e-8)
        return StarRailLightResponse(dot(n, l), visibility);
    float inverseLength = rsqrt(planeLengthSquared);
    f *= inverseLength;
    r *= inverseLength;
    float2 faceUv = v.Uv;
    if (r > 0) faceUv.x = -faceUv.x;
    float4 sdfSample = FaceSdfMap.SampleLevel(MdaLinearWrapSampler, faceUv, 0);
    float sdf = FaceSdfParameters.z > .5 ? sdfSample.a : sdfSample.r;
    float center = FaceSdfParameters.y - (f * .5 + .5);
    float width = .15 / FaceSdfParameters.x;
    float q0 = saturate((sdf - center + width) / (2 * width));
    float band = saturate((q0 - .6) / .3);
    if (EyePosition.w < 1) band = lerp(1, band, EyePosition.w);
    if (GroundDirection.w < 1) visibility = lerp(1, visibility, GroundDirection.w);
    return band * visibility;
}
float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor) {
    return StarRailAuthoredSpecular(n, h);
}