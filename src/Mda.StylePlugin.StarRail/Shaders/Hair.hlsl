// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer PluginStyleConstants : register(b0, space2) {
    float4 StarMcHairParameters;
    float4 StarMcHairSelection;
};
Texture2D<float4> StarMcHighlightMap : register(t0, space2);
Texture2D<float4> StarMcShadowMap : register(t1, space2);

float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    return StarRailLightResponse(dot(n, l), visibility);
}
float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor) {
    float4 packed = StarMcHighlightMap.SampleLevel(MdaLinearWrapSampler, v.Uv, 0);
    float r = StarMcShadowMap.SampleLevel(MdaLinearWrapSampler, v.Uv, 0).r;
    float highlightChannel = StarMcHairSelection.y > 0 ? packed.a : packed.b;
    float k = saturate(highlightChannel + StarMcHairParameters.x);
    float edge = 1 - saturate(r * StarMcHairParameters.z);
    float x = dot(n, l) * .5 + .5;
    float u = saturate((x - (edge - StarMcHairParameters.w)) / StarMcHairParameters.w);
    float q = .05000000074505806 + (1 - .05000000074505806) * u;
    float f = saturate(q * 3.333333969116211 - 2.000000476837158);
    float response = dot(float3(f, f, f), float3(.2126, .7152, .0722));
    float gate = saturate(response * k);
    float addedBrightness = gate * (k + StarMcHairParameters.y);
    return saturate(SpecularPower.rgb * addedBrightness * StarMcHairSelection.x);
}