// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    return WutheringRawLightResponse(dot(n, l), visibility);
}
float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor) {
    return WutheringBoundedSpecular(n, h);
}
float4 MdaStylePrimarySurfacePost(SurfaceOutput v, float4 color) {
    if (StylizedGradeParams.z <= 0 || StylizedShadeParams.x <= 0) return color;
    float nLen2 = dot(v.Normal, v.Normal);
    float3 n = nLen2 > 1e-12 ? normalize(v.Normal) : float3(0, 0, -1);
    float3 l = IncomingLight.xyz;
    float c = MdaStyleLightResponse(v, n, l, 1);
    if (StylizedExtraParams.x > 0) {
        float vis = MdaPrimaryShadowVisibility(v);
        c *= lerp(1, smoothstep(.42, .58, vis), StylizedExtraParams.x);
    }
    float nonFace = 1 - StylizedShadeParams.w;
    float shadowWeight = (1 - c) * nonFace * StylizedShadeParams.x;
    if (shadowWeight > 0) {
        float3 baseCol = saturate(MdaComputeBaseColor(v, false));
        float peak = max(baseCol.r, max(baseCol.g, baseCol.b));
        if (peak > 1e-4) {
            float3 squared = lerp(baseCol, baseCol * baseCol, saturate(peak + .5));
            float sqPeak = max(squared.r, max(squared.g, squared.b));
            float targetVal = lerp(sqPeak, peak, .35);
            float3 selfMul = sqPeak > 1e-4 ? squared * (targetVal / sqPeak) : squared;
            float3 selfMulRatio = float3(
                baseCol.r > 1e-4 ? selfMul.r / baseCol.r : 1,
                baseCol.g > 1e-4 ? selfMul.g / baseCol.g : 1,
                baseCol.b > 1e-4 ? selfMul.b / baseCol.b : 1);
            color.rgb = saturate(color.rgb * lerp(float3(1, 1, 1), saturate(selfMulRatio), shadowWeight * .50));
        }
    }
    float t = saturate(c);
    float warmGate = StylizedTintParams.w * nonFace * smoothstep(0, .15, t) * (1 - smoothstep(.92, 1, t));
    if (warmGate > 0) {
        float3 bandA = t < .5 ? lerp(1, float3(1, .9, .75), t * 2) : lerp(float3(1, .9, .75), 1, (t - .5) * 2);
        float3 warmBias = lerp(float3(1, 1, 1), StylizedWarmParams.rgb, .35);
        float warmOverlayGate = warmGate * smoothstep(.55, .75, t);
        if (warmOverlayGate > 0) {
            float3 bandB = t < .803021
                ? float3(.6, .6, .6)
                : t < .9
                    ? lerp(.6, float3(1, .85318, .681425), (t - .803021) / (.9 - .803021))
                    : lerp(float3(1, .85318, .681425), 1, (t - .9) / .1);
            bandB = saturate(bandB * warmBias);
            float3 lowOverlay = 2 * color.rgb * bandB;
            float3 highOverlay = 1 - 2 * (1 - color.rgb) * (1 - bandB);
            float3 overlaid = float3(
                color.r < .5 ? lowOverlay.r : highOverlay.r,
                color.g < .5 ? lowOverlay.g : highOverlay.g,
                color.b < .5 ? lowOverlay.b : highOverlay.b);
            color.rgb = lerp(color.rgb, saturate(overlaid), warmOverlayGate * .55);
        }
        color.rgb = saturate(color.rgb * lerp(float3(1, 1, 1), bandA * warmBias, warmGate));
    }
    return color;
}
float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primitive, bool front, float4 color) {
    if (StylizedGradeParams.z > 0 && StylizedShadeParams.x > 0 && !front)
        color.rgb *= .72;
    return color;
}