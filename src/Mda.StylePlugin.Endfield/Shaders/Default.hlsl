// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    return EndfieldLightResponseCore(dot(n, l), visibility);
}
float4 MdaStylePrimarySurfacePost(SurfaceOutput v, float4 color) {
    if (StylizedGradeParams.z <= 0 || StylizedShadeParams.x <= 0) return color;
    float nLen2 = dot(v.Normal, v.Normal);
    float3 n = nLen2 > 1e-8 ? v.Normal * rsqrt(nLen2) : float3(0, 0, -1);
    float3 toEye = EyePosition.xyz - v.WorldPosition;
    float eyeLen2 = dot(toEye, toEye);
    float3 view = eyeLen2 > 1e-8 ? toEye * rsqrt(eyeLen2) : float3(0, 0, -1);
    float ndotv = saturate(abs(dot(n, view)));
    float facing = 1 - pow(max(ndotv, 1e-4), .4);
    float nonFace = 1 - StylizedShadeParams.w;
    float thickWeight = facing * .40 * nonFace;
    if (thickWeight > 0) {
        float peak = saturate(max(color.r, max(color.g, color.b)));
        color.rgb = saturate(color.rgb * lerp(1, peak, thickWeight));
    }
    if (StylizedExtraParams.z > 0) {
        precise float waveX = (v.Uv.x * 200 + 1e-6) * .999999;
        float wave = .5 + .5 * sin(20 * waveX - 1.5707963267948966);
        float cyclesPerPixel = fwidth(v.Uv.x) * (200 * .999999 * 20 / 6.283185307179586);
        float aa = 1 - smoothstep(.25, .75, cyclesPerPixel);
        float filteredWave = lerp(.5, wave, aa);
        color.rgb *= lerp(1, .84, filteredWave * .65);
    }
    return color;
}
float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint mdaPrimitive, bool mdaFront, float4 color) {
    if (StylizedGradeParams.z <= 0 || StylizedShadeParams.x <= 0) return color;
    if (!mdaFront) color.rgb *= .72;
    return color;
}