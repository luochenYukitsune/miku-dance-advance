// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

static float2 StarMcBodyUv = 0;
static float3 StarMcBodyAlbedoValue = 0;
static float3 StarMcBodyGeometric = 0;
cbuffer PluginStyleConstants : register(b0, space2) {
    float4 BodyDetailMetalHighlight; // detail, saturation, coefficient, strength
    float4 BodyShadowWarm;           // coefficient, softness, color strength, warm strength
    float4 BodyShadowColor;          // xyz shadow color
    float4 BodyRimColorStrength;     // xyz rim color, rim strength
    float4 BodyRimShape;             // size, direction, normalStrength, rotationRadians
    float4 BodyColorOptions;         // x: matcapIsBgr
};
Texture2D<float4> BodyNormalMap : register(t0, space2);
Texture2D<float4> BodyDetailMap : register(t1, space2);
Texture2D<float4> BodyMaskMap : register(t2, space2);
Texture2D<float4> BodyMatcapMap : register(t3, space2);
StructuredBuffer<MdaTangentCorner> BodyCorners : register(t12, space2);

float3 MdaSafeNormalize(float3 value, float3 fallback) {
    float scale = max(abs(value.x), max(abs(value.y), abs(value.z)));
    return scale > 0 ? normalize(value / scale) : fallback;
}
void MdaExtractCameraBasis(out float3 camRight, out float3 camUp, out float3 camForward, out float3 camBackward, out bool isOrtho) {
    float3 c0 = float3(ViewProjection[0].x, ViewProjection[1].x, ViewProjection[2].x);
    float3 c1 = float3(ViewProjection[0].y, ViewProjection[1].y, ViewProjection[2].y);
    float3 c2 = float3(ViewProjection[0].z, ViewProjection[1].z, ViewProjection[2].z);
    float3 c3 = float3(ViewProjection[0].w, ViewProjection[1].w, ViewProjection[2].w);
    isOrtho = dot(c3, c3) < 1e-6;
    if (isOrtho) {
        camRight = MdaSafeNormalize(c0, float3(1, 0, 0));
        camUp = MdaSafeNormalize(c1, float3(0, 1, 0));
        camForward = cross(camRight, camUp);
        camBackward = MdaSafeNormalize(-c2, -camForward);
    } else {
        float3 viewDir = MdaSafeNormalize(c3, float3(0, 0, 1));
        float3 r = c0 - viewDir * dot(c0, viewDir);
        float3 u = c1 - viewDir * dot(c1, viewDir);
        camRight = MdaSafeNormalize(r, float3(1, 0, 0));
        camUp = MdaSafeNormalize(u, float3(0, 1, 0));
        camForward = cross(camRight, camUp);
        camBackward = -viewDir;
    }
}
bool BodyMappedNormal(SurfaceOutput v, uint primitive, bool front, out float3 mapped, out float2 uv) {
    mapped = 0;
    uv = 0;
    MdaTangentCorner a = BodyCorners[primitive * 3];
    MdaTangentCorner b = BodyCorners[primitive * 3 + 1];
    MdaTangentCorner c = BodyCorners[primitive * 3 + 2];
    float3 e0 = b.WorldPosition.xyz - a.WorldPosition.xyz;
    float3 e1 = c.WorldPosition.xyz - a.WorldPosition.xyz;
    float3 offset = v.WorldPosition - a.WorldPosition.xyz;
    float aa = dot(e0, e0), ab = dot(e0, e1), bb = dot(e1, e1);
    float denominator = aa * bb - ab * ab;
    if (denominator == 0 || !isfinite(denominator)) return false;
    float d = dot(offset, e0), e = dot(offset, e1);
    float w1 = (bb * d - ab * e) / denominator;
    float w2 = (aa * e - ab * d) / denominator;
    float w0 = 1 - w1 - w2;
    float3 ni = (a.WorldNormal.xyz * w0 + b.WorldNormal.xyz * w1 + c.WorldNormal.xyz * w2) * (front ? 1 : -1);
    float4 tangent = a.Tangent * w0 + b.Tangent * w1 + c.Tangent * w2;
    uv = a.UvParity.xy * w0 + b.UvParity.xy * w1 + c.UvParity.xy * w2;
    float nScale = max(abs(ni.x), max(abs(ni.y), abs(ni.z)));
    if (nScale == 0 || !all(isfinite(ni)) || !all(isfinite(tangent)) || !all(isfinite(uv))) return false;
    float3 geometric = normalize(ni / nScale);
    float2 rg = BodyNormalMap.SampleLevel(MdaLinearWrapSampler, uv, 0).rg;
    float2 xy = rg * 2 - 1;
    float z = sqrt(max(1 - dot(xy, xy), 0));
    float3 perturbed;
    if (all(tangent == float4(0, 0, 0, 1))) perturbed = ni;
    else {
        tangent *= front ? 1 : -1;
        float3 bitangent = tangent.w * cross(ni, tangent.xyz) * a.UvParity.z;
        perturbed = xy.x * tangent.xyz + xy.y * bitangent + z * ni;
        float mappedScale = max(abs(perturbed.x), max(abs(perturbed.y), abs(perturbed.z)));
        if (mappedScale == 0 || !all(isfinite(perturbed))) return false;
        perturbed = normalize(perturbed / mappedScale);
    }
    float3 mixed = geometric + (perturbed - geometric) * max(BodyRimShape.z, 0);
    float mixedScale = max(abs(mixed.x), max(abs(mixed.y), abs(mixed.z)));
    if (mixedScale == 0 || !all(isfinite(mixed))) return false;
    mapped = normalize(mixed / mixedScale);
    return true;
}
float3 MdaStyleAlbedoTransform(SurfaceOutput v, float3 baseColor) {
    if (BodyDetailMetalHighlight.x == 0) return baseColor;
    float g = BodyDetailMap.SampleLevel(MdaLinearWrapSampler, StarMcBodyUv, 0).g;
    return baseColor + (.5 * BodyDetailMetalHighlight.x * (2 * g - 1)) * baseColor * (1 - baseColor);
}
float BodyLightResponseCore(float nDotL, float visibility) {
    float r = BodyMaskMap.SampleLevel(MdaLinearWrapSampler, StarMcBodyUv, 0).r;
    float edge = 1 - BodyShadowWarm.x * r;
    float q = .05 + .95 * saturate((.5 + .5 * nDotL - (edge - BodyShadowWarm.y)) / BodyShadowWarm.y);
    float band = saturate(q * 3.333333969116211 - 2.000000476837158);
    return band * visibility;
}
float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    return BodyLightResponseCore(dot(n, l), visibility);
}
float3 MdaStylePaletteFactor(SurfaceOutput v, float blend, float nDotL, float visibility) {
    float3 c = max(StarMcBodyAlbedoValue, 0);
    float value = saturate(max(c.x, max(c.y, c.z)));
    float3 squared = lerp(c, c * c, saturate(value + .5));
    float donorValue = max(squared.x, max(squared.y, squared.z));
    float3 recomposed = lerp(squared, donorValue.xxx, value * (1 - value) + .5);
    float3 ratio = float3(c.x > 0 ? recomposed.x / c.x : 0, c.y > 0 ? recomposed.y / c.y : 0, c.z > 0 ? recomposed.z / c.z : 0);
    float3 shadow = BodyShadowColor.rgb * lerp(1, saturate(ratio), .35);
    float3 factor = lerp(shadow, 1, blend);
    float t = saturate(blend);
    float3 bandA = t < .5 ? lerp(1, float3(1, .9, .75), t * 2) : lerp(float3(1, .9, .75), 1, (t - .5) * 2);
    float3 bandB = t < .803021 ? float3(.6, .6, .6) : t < .9 ? lerp(.6, float3(1, .85318, .681425), (t - .803021) / (.9 - .803021)) : lerp(float3(1, .85318, .681425), 1, (t - .9) / .1);
    factor *= lerp(1, bandA * bandB, BodyShadowWarm.w);
    return lerp(1, saturate(factor), BodyShadowWarm.z);
}
float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor) {
    return WutheringBoundedSpecular(n, h);
}
float3 BodyMatcapDelta(SurfaceOutput v, float3 camRight, float3 camUp, float3 camForward) {
    if (BodyDetailMetalHighlight.w == 0) return 0;
    float3 n = normalize(v.Normal);
    float3 nc = float3(dot(n, camRight), dot(n, camUp), -dot(n, camForward));
    float sn, cs;
    sincos(BodyRimShape.w, sn, cs);
    float2 uv = float2(.5 + .5 * (cs * nc.x + sn * nc.z), .5 - .5 * nc.y);
    float4 sampled = BodyMatcapMap.SampleLevel(MdaLinearWrapSampler, uv, 0);
    float3 cap = BodyColorOptions.x > 0 ? sampled.bgr : sampled.rgb;
    float3 c = StarMcBodyAlbedoValue;
    float value = max(c.x, max(c.y, c.z));
    float chroma = value - min(c.x, min(c.y, c.z));
    float scale = chroma > 0 ? min(BodyDetailMetalHighlight.y, value / chroma) : 1;
    float3 metal = value + (c - value) * scale;
    float3 changed = lerp(metal, metal * 1.5, cap);
    float k = saturate(BodyDetailMetalHighlight.z + BodyMaskMap.SampleLevel(MdaLinearWrapSampler, StarMcBodyUv, 0).b);
    float gate = saturate(BodyLightResponseCore(dot(n, IncomingLight.xyz), MdaPrimaryShadowVisibility(v)) * k) * BodyDetailMetalHighlight.w;
    return (changed - c) * gate;
}
float3 BodyRim(SurfaceOutput v, float3 c, float3 camRight, float3 camUp, float3 camBackward, bool isOrtho) {
    if (BodyRimColorStrength.w == 0) return c;
    float3 n = normalize(StarMcBodyGeometric);
    float3 eye = isOrtho ? camBackward : normalize(EyePosition.xyz - v.WorldPosition);
    float cosine = saturate(abs(dot(n, eye)));
    float transmitted = sqrt(max(1 - (1 - cosine * cosine) * .25, 0));
    float rs = (cosine - 2 * transmitted) / (cosine + 2 * transmitted);
    float rp = (2 * cosine - transmitted) / (2 * cosine + transmitted);
    float fresnel = .5 * (rs * rs + rp * rp);
    float2 nc = float2(dot(n, camRight), dot(n, camUp));
    float sn, cs;
    sincos(BodyRimShape.y, sn, cs);
    nc = float2(cs * nc.x - sn * nc.y, sn * nc.x + cs * nc.y) * .5 - .5;
    float gradient = frac(atan2(nc.y, nc.x) / 6.28318530718 + .5);
    float directional = saturate(gradient / .2);
    float r = smoothstep(.1, .2, (directional + BodyRimShape.x - 1) * fresnel) * BodyRimColorStrength.w;
    return lerp(c, BodyRimColorStrength.rgb, saturate(r));
}
void MdaStyleFinalEntryPre(inout SurfaceOutput v, uint mdaPrimitive, bool mdaFront) {
    StarMcBodyGeometric = normalize(v.Normal) * (mdaFront ? 1 : -1);
    StarMcBodyUv = v.Uv;
    float3 mapped;
    float2 uv;
    if (BodyMappedNormal(v, mdaPrimitive, mdaFront, mapped, uv)) {
        StarMcBodyUv = uv;
        v.Normal = mapped;
    }
    StarMcBodyAlbedoValue = MdaComputeAlbedo(v);
}
float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint mdaPrimitive, bool mdaFront, float4 color) {
    float3 camRight, camUp, camForward, camBackward;
    bool isOrtho;
    MdaExtractCameraBasis(camRight, camUp, camForward, camBackward, isOrtho);
    color.rgb += BodyMatcapDelta(v, camRight, camUp, camForward);
    color.rgb = BodyRim(v, color.rgb, camRight, camUp, camBackward, isOrtho);
    return color;
}