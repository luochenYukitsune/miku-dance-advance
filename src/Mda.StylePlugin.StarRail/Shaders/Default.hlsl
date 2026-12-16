// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    return StarRailLightResponse(dot(n, l), visibility);
}
float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor) {
    return StarRailAuthoredSpecular(n, h);
}
float4 MdaStylePrimarySurfacePost(SurfaceOutput v, float4 color) {
    if (StylizedGradeParams.z <= 0 || StylizedShadeParams.x <= 0) return color;
    float3 n = normalize(v.Normal);
    float3 l = IncomingLight.xyz;
    float c = MdaStyleLightResponse(v, n, l, 1);
    if (StylizedExtraParams.x > 0) {
        float vis = MdaPrimaryShadowVisibility(v);
        c *= lerp(1, smoothstep(.42, .58, vis), StylizedExtraParams.x);
    }
    if (StylizedShadeParams.w > .5) {
        float3 faceBase = saturate(MdaComputeBaseColor(v, false));
        float vMax = max(faceBase.r, max(faceBase.g, faceBase.b));
        float gain = StylizedGradeParams.z;
        float gradedVal = vMax > 1e-4 ? (vMax * gain / (1 + (gain - 1) * vMax)) : 0;
        float3 faceLit = vMax > 1e-4 ? faceBase * (gradedVal / vMax) : faceBase;
        float3 faceSoftFloor = faceLit * float3(.86, .84, .83);
        color.rgb = saturate(lerp(color.rgb, max(color.rgb, faceSoftFloor), .35));
        return color;
    }
    float toonPeak = max(ToonShadowColor.r, max(ToonShadowColor.g, ToonShadowColor.b));
    if (toonPeak > 1e-4) {
        float3 toonHue = saturate(ToonShadowColor.rgb / toonPeak);
        float warmSkin = saturate((toonHue.r - toonHue.b - .025) / .06);
        float3 warmSkinLift = float3(1.16, 1.03, .95);
        float3 coolClothShift = pow(max(toonHue, 1e-4), 2.10) * float3(.86, .91, 1.07);
        float3 targetShift = lerp(coolClothShift, warmSkinLift, warmSkin);
        float shadowWeight = (1 - c) * StylizedShadeParams.x;
        color.rgb = saturate(color.rgb * lerp(float3(1, 1, 1), targetShift, saturate(shadowWeight * .94)));
    }
    if (Options.y == 2) {
        float3 sph = max(MorphSphere(SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)).rgb, true), 0);
        float sphLuma = dot(sph, float3(.2126, .7152, .0722));
        if (sphLuma > .015) {
            float celGain = lerp(.45, 1.25, smoothstep(.08, .38, sphLuma));
            float litGate = smoothstep(.15, .62, c);
            float3 toEye = EyePosition.xyz - v.WorldPosition;
            float eyeLen2 = dot(toEye, toEye);
            float3 view = eyeLen2 > 1e-8 ? toEye * rsqrt(eyeLen2) : float3(0, 0, -1);
            float3 halfSum = l + view;
            float halfLen2 = dot(halfSum, halfSum);
            float3 halfVec = halfLen2 > 1e-8 ? halfSum * rsqrt(halfLen2) : n;
            float specPow = pow(max(dot(n, halfVec), 0), 28);
            float specBroad = smoothstep(.36, .48, specPow);
            float specCore = smoothstep(.58, .72, specPow);
            float metalRim = pow(1 - saturate(abs(dot(n, view))), 3.0) * smoothstep(.05, .20, sphLuma) * .10;
            float3 specTint = lerp(float3(1, 1, 1), normalize(max(sph, 1e-3)), .35)
                * ((specBroad * .12 + specCore * .38 + metalRim) * litGate * saturate(sphLuma * 2.2));
            float peak = max(color.r, max(color.g, color.b));
            float headroom = saturate(1.04 - peak);
            color.rgb = saturate(color.rgb + (sph * (celGain * litGate * .68) + specTint) * headroom);
        }
    }
    return color;
}
float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primitive, bool front, float4 color) {
    if (StylizedGradeParams.z > 0 && StylizedShadeParams.x > 0 && !front)
        color.rgb *= .72;
    return color;
}