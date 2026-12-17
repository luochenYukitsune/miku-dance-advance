// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

uint PtPcg(inout uint state) {
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}
float PtRand(inout uint state) { return (PtPcg(state) >> 8u) * (1.0 / 16777216.0); }

void PtBuildBasis(float3 n, out float3 t, out float3 b) {
    float3 up = abs(n.z) < 0.999 ? float3(0, 0, 1) : float3(0, 1, 0);
    t = normalize(cross(up, n));
    b = cross(n, t);
}

float3 PtSampleCosineHemisphere(float3 n, float u1, float u2) {
    float r = sqrt(saturate(u1));
    float phi = 6.28318530718 * u2;
    float3 t, b;
    PtBuildBasis(n, t, b);
    return normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + n * sqrt(max(1.0 - u1, 0.0)));
}

float3 PtSampleConeDirection(float3 axis, float sinHalfAngle, float u1, float u2) {
    if (sinHalfAngle <= 1e-5) return axis;
    float r = sqrt(saturate(u1)) * sinHalfAngle;
    float phi = 6.28318530718 * u2;
    float3 t, b;
    PtBuildBasis(axis, t, b);
    float z = sqrt(max(1.0 - r * r, 0.0));
    return normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + axis * z);
}

float3 PtFresnelSchlick(float cosTheta, float3 f0) {
    float m = saturate(1.0 - cosTheta);
    float m2 = m * m;
    return f0 + (1.0 - f0) * (m2 * m2 * m);
}

float PtD_GGX(float nDotH, float alpha) {
    float a2 = alpha * alpha;
    float d = (nDotH * nDotH) * (a2 - 1.0) + 1.0;
    return a2 / max(PT_PI * d * d, 1e-12);
}

float PtG1_Schlick(float nDotX, float k) {
    return nDotX / max(nDotX * (1.0 - k) + k, 1e-6);
}

float3 PtEvalPbrBrdf(float3 n, float3 v, float3 l, float3 albedo, float roughness, float3 f0) {
    float nDotL = max(dot(n, l), 0.0);
    float nDotV = max(dot(n, v), 0.0);
    if (nDotL <= 0.0 || nDotV <= 0.0) return 0.0;
    float3 h = normalize(v + l);
    float nDotH = max(dot(n, h), 0.0);
    float vDotH = max(dot(v, h), 0.0);
    float alpha = max(roughness * roughness, 0.0025);
    float D = PtD_GGX(nDotH, alpha);
    float k = (roughness + 1.0);
    k = (k * k) * 0.125;
    float G = PtG1_Schlick(nDotL, k) * PtG1_Schlick(nDotV, k);
    float3 F = PtFresnelSchlick(vDotH, f0);
    float3 spec = (D * G * F) / max(4.0 * nDotL * nDotV, 1e-5);
    float3 diff = (1.0 - F) * albedo * PT_INV_PI;
    return diff + spec;
}

float3 PtSampleGgxHalfVector(float3 n, float roughness, float u1, float u2) {
    float alpha = max(roughness * roughness, 0.0025);
    float a2 = alpha * alpha;
    float phi = 6.28318530718 * u1;
    float cosTheta = sqrt(saturate((1.0 - u2) / max(1.0 + (a2 - 1.0) * u2, 1e-6)));
    float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
    float3 t, b;
    PtBuildBasis(n, t, b);
    return normalize(t * (sinTheta * cos(phi)) + b * (sinTheta * sin(phi)) + n * cosTheta);
}

float3 PtMorphSphere(float3 sampleColor, bool additive, float4 sphereMultiply, float4 sphereAdd) {
    precise float alpha = sphereMultiply.w + sphereAdd.w;
    precise float3 scaled = sampleColor * sphereMultiply.rgb;
    precise float3 biased = scaled + sphereAdd.rgb;
    precise float3 weighted = biased * alpha;
    if (additive) return weighted;
    return weighted + (1.0 - alpha);
}

float3 PtSkyRadiance(float3 dir) {
    float env = PtLightColorEnv.w;
    if (env <= 0.0) return 0.0;
    float up = saturate(dir.y * 0.5 + 0.5);
    float3 horizon = lerp(float3(0.45, 0.48, 0.55), PtBackground.rgb, 0.5);
    float3 zenith = lerp(float3(0.65, 0.78, 0.98), PtLightColorEnv.rgb, 0.25);
    return lerp(horizon, zenith, up) * env;
}

float3 PtSoftAdd(float3 color, float3 addition) {
    float3 room = max(1.0 - color, 0.0);
    if (!all(isfinite(room)) || !all(isfinite(addition)) || any(addition < 0.0)) return color + addition;
    float t = 0.0;
    if (room.x > 0.0) t = max(t, addition.x / room.x);
    if (room.y > 0.0) t = max(t, addition.y / room.y);
    if (room.z > 0.0) t = max(t, addition.z / room.z);
    if (t <= 0.6 || !isfinite(t)) return color + addition;
    float u = (t - 0.6) / 0.4;
    float shoulder = 0.6 + 0.4 * u / (1.0 + u);
    return color + (shoulder / t) * addition;
}

float3 PtEvaluateNativeDirect(
    uint matIndex,
    float3 p,
    float3 gN,
    float3 n,
    float3 v,
    float3 diffuseAlbedo,
    float roughness,
    float3 f0,
    bool toonMode,
    bool receiveShadow,
    inout uint rng)
{
    uint lightCount = GiCounts.w;
    float3 result = 0.0;
    // Only primary ToonHybrid hits retain Forward's flat EnvironmentStrength fill;
    // Physical mode and secondary bounces integrate environment illumination exclusively
    // via occluded PtSkyRadiance when bounce rays escape to the sky.
    if (toonMode && PtLightColorEnv.w > 0.0) result += diffuseAlbedo * PtLightColorEnv.w;
    if (lightCount == 0u) return result;
    uint receiverMask = 0xffffffffu;
    if ((PtConfig.w & 4u) != 0u)
        receiverMask = asuint(PtNativeLights[lightCount + matIndex].PositionKind.x);

    [loop] for (uint i = 0u; i < lightCount; i++) {
        if ((receiverMask & (1u << i)) == 0u) continue;
        PtNativeLight light = PtNativeLights[i];
        float3 lightPos = light.PositionKind.xyz;
        float kind = light.PositionKind.w;
        if (kind == 3.0) {
            // Stochastic sample on the area light rectangle for true soft shadows.
            float su = PtRand(rng) * 2.0 - 1.0;
            float sv = PtRand(rng) * 2.0 - 1.0;
            float3 areaUp = cross(light.AreaRightTile.xyz, light.DirectionRange.xyz);
            lightPos += light.AreaRightTile.xyz * (su * light.ConeShadow.x) + areaUp * (sv * light.ConeShadow.y);
        }
        float3 delta = lightPos - p;
        float rawDistSq = dot(delta, delta);
        if (kind != 0.0 && rawDistSq < 1e-12) continue;
        float distSq = max(rawDistSq, 0.0001);
        float dist = sqrt(rawDistSq);
        float3 l = kind == 0.0 ? -light.DirectionRange.xyz : delta / dist;
        float nDotL = max(dot(n, l), 0.0);
        if (nDotL <= 0.0) continue;
        float attenuation = NativeLightAttenuation(light.PositionKind, light.DirectionRange, light.ConeShadow, distSq, l);
        if (attenuation <= 0.0) continue;

        if (receiveShadow && light.ConeShadow.z > 0.0 && (kind == 0.0 || dist > PtTuning.x)) {
            GiRay shadowRay = (GiRay)0;
            shadowRay.Origin = PtOffset(p, gN, l);
            shadowRay.Direction = l;
            shadowRay.TMin = 0.0;
            shadowRay.TMax = kind == 0.0 ? PtLightDirDist.w : (dist - PtTuning.x);
            if (TraceAny(shadowRay)) continue;
        }

        float3 irradiance = light.ColorIntensity.rgb * (light.ColorIntensity.w * attenuation);
        if (toonMode) {
            float toon = saturate(nDotL * 3.0);
            result += diffuseAlbedo * irradiance * toon;
        } else {
            result += PtEvalPbrBrdf(n, v, l, diffuseAlbedo, roughness, f0) * irradiance * nDotL;
        }
    }
    return result;
}

GiRay PtCameraRay(float2 pixel, bool physicalStageOnly) {
    float ndcX = (pixel.x / (float)PtDispatch.x) * 2.0 - 1.0;
    float ndcY = 1.0 - (pixel.y / (float)PtDispatch.y) * 2.0;

    float4 nearClip = mul(float4(ndcX, ndcY, 0.0, 1.0), PtInvViewProj);
    float4 farClip = mul(float4(ndcX, ndcY, 1.0, 1.0), PtInvViewProj);
    float3 nearWorld = nearClip.xyz / nearClip.w;
    float3 farWorld = farClip.xyz / farClip.w;
    float3 rayVec = farWorld - nearWorld;
    float rayLen = length(rayVec);

    GiRay ray;
    ray.Origin = nearWorld;
    ray.Direction = rayLen > 1e-6 ? (rayVec / rayLen) : float3(0, 0, 1);
    ray.TMin = 0.0;
    ray.TMax = rayLen;
    ray.PhysicalStageOnly = physicalStageOnly;
    return ray;
}

void PtPrimaryGuide(GiRay ray, GiHit hit, out float4 posDepth, out float4 normalMat, out float4 albedo) {
    GiTriangle tri = GiTriangles[hit.TriangleIndex];
    uint id = tri.Meta.x;
    float3 position = PtHitPosition(tri, hit.Barycentrics);
    float4 clipPos = mul(float4(position, 1.0), PtViewProj);
    posDepth = float4(position, clipPos.w > 1e-6 ? saturate(clipPos.z / clipPos.w) : 1.0);
    normalMat = float4(PtShadingNormal(tri, hit.Barycentrics, ray.Direction), (float)(id + 1u));
    albedo = float4(saturate(GiMaterials[id].DiffuseFactor.rgb * PtDiffuseTexel(id, tri, hit.Barycentrics)), 1.0);
}

[numthreads(8, 8, 1)]
void CSPathTrace(uint3 thread : SV_DispatchThreadID) {
    if (any(thread.xy >= PtDispatch.xy)) return;
    uint pixelIndex = thread.y * PtDispatch.x + thread.x;

    uint spp = max(PtDispatch.z, 1u);
    uint maxBounces = max(PtConfig.x, 1u);
    bool physicalMode = PtConfig.y != 0u;
    bool mixed = PtConfig.y == 2u;
    bool progressive = (PtConfig.w & 1u) != 0u;
    bool resetHistory = (PtConfig.w & 2u) != 0u;
    bool hasPrimaryLight = (PtConfig.w & 32u) != 0u;

    uint baseSeed = thread.x * 1973u + thread.y * 9277u + PtDispatch.w * 26699u + 1u;
    uint rng = baseSeed;
    PtPcg(rng);

    // Per-pixel Cranley-Patterson offset for R2 low-discrepancy subpixel AA.
    float cpX = PtRand(rng);
    float cpY = PtRand(rng);

    float3 radianceSum = 0.0;
    float alphaSum = 0.0;
    float4 guidePosDepth = float4(0, 0, 0, 1.0);
    float4 guideNormalMat = float4(0, 0, 0, 0);
    float4 guideAlbedo = float4(0, 0, 0, 0);
    bool hasGuide = false;

    // The raster overlay tests depth at pixel centres. Keep a stable stage depth even
    // when a jittered radiance sample falls on the opposite side of a silhouette.
    if (mixed && (resetHistory || !progressive || PtConfig.z == 0u)) {
        GiRay centre = PtCameraRay(float2(thread.xy) + 0.5, true);
        GiHit centreHit;
        if (TraceClosest(centre, centreHit)) {
            PtPrimaryGuide(centre, centreHit, guidePosDepth, guideNormalMat, guideAlbedo);
            hasGuide = true;
        }
    }

    [loop] for (uint s = 0u; s < spp; s++) {
        uint totalSampleIdx = PtConfig.z * spp + s;
        float jx = frac(cpX + 0.7548776662 * (float)(totalSampleIdx + 1u));
        float jy = frac(cpY + 0.5698402910 * (float)(totalSampleIdx + 1u));

        GiRay ray = PtCameraRay(thread.xy + float2(jx, jy), mixed);

        GiHit primaryHit;
        if (!TraceClosest(ray, primaryHit)) {
            bool straightBg = (PtConfig.w & 8u) != 0u;
        #ifdef PT_SKY_ENV
            if (PtSkyParams.y > 0.5 && (!straightBg || PtBackground.a >= 0.999)) {
                radianceSum += PtSampleSky(ray.Direction);
                alphaSum += 1.0;
                continue;
            }
        #endif
            radianceSum += straightBg ? (PtBackground.rgb * PtBackground.a) : PtBackground.rgb;
            alphaSum += PtBackground.a;
            continue;
        }

        GiTriangle tri0 = GiTriangles[primaryHit.TriangleIndex];
        uint matIndex0 = tri0.Meta.x;
        GiMaterial mat0 = GiMaterials[matIndex0];
        PtMaterialExtra extra0 = PtMaterials[matIndex0];

        float3 p0 = PtHitPosition(tri0, primaryHit.Barycentrics);
        float3 gN0 = PtGeometricNormal(tri0);
        float3 n0 = PtShadingNormal(tri0, primaryHit.Barycentrics, ray.Direction);
        float3 v0 = -ray.Direction;

        float3 texel0 = PtDiffuseTexel(matIndex0, tri0, primaryHit.Barycentrics);
        float3 albedo0 = saturate(mat0.DiffuseFactor.rgb * texel0);

        if (!mixed && !hasGuide) {
            float4 clip0 = mul(float4(p0, 1.0), PtViewProj);
            float clipZ0 = clip0.w > 1e-6 ? saturate(clip0.z / clip0.w) : 1.0;
            guidePosDepth = float4(p0, clipZ0);
            guideNormalMat = float4(n0, (float)(matIndex0 + 1u));
            guideAlbedo = float4(albedo0, 1.0);
            hasGuide = true;
        }

        float3 sampleRadiance = 0.0;
        if (!physicalMode) {
            // --- ToonHybrid Mode ---
            // Preserves MMD original palette, toon shading and specular highlights,
            // upgraded with ray-traced soft shadows and multi-bounce indirect diffuse GI.
            float3 baseColor = extra0.EgColor.rgb * texel0;
            float sphereMode = extra0.Flags.y;
            if (sphereMode > 0.5) {
                float2 sUv = sphereMode >= 2.5 ? PtSubTextureUvAt(primaryHit.TriangleIndex, primaryHit.Barycentrics) : PtSphereUv(tri0, primaryHit.Barycentrics);
                float3 sp = PtSampleTexture(mat0.SphereTexture, sUv, mat0.DiffuseTexture.w).rgb;
                bool isMultiply = sphereMode == 1.0 || (sphereMode >= 3.0 && (sphereMode != 4.0 || extra0.Flags.w < 0.5));
                sp = PtMorphSphere(sp, !isMultiply, extra0.SphereMultiply, extra0.SphereAdd);
                if (isMultiply)
                    baseColor *= sp;
                else
                    baseColor += sp;
            }

            float3 lMain = normalize(PtLightDirDist.xyz);
            float3 hMain = normalize(lMain + v0);
            float3 highlight = saturate(pow(max(0.0, dot(n0, hMain)), max(extra0.SpecularPower.w, 1.0)) * extra0.SpecularPower.rgb);
            bool receiveShadow0 = extra0.Flags.z > 0.5;

            float shadowVis = 1.0;
            if (hasPrimaryLight && receiveShadow0 && dot(n0, lMain) > 0.0) {
                float3 jitteredSun = PtSampleConeDirection(lMain, PtTuning.z, PtRand(rng), PtRand(rng));
                GiRay sunRay = (GiRay)0;
                sunRay.Origin = PtOffset(p0, gN0, jitteredSun);
                sunRay.Direction = jitteredSun;
                sunRay.TMin = 0.0;
                sunRay.TMax = PtLightDirDist.w;
                if (TraceAny(sunRay)) shadowVis = 0.0;
            }

            float c = hasPrimaryLight ? min(saturate(dot(n0, lMain) * 3.0), shadowVis) : 0.0;
            float3 toonFactor = c + extra0.ToonShadowColor.rgb * (1.0 - c);
            float3 directToon = baseColor * toonFactor + highlight * c + mat0.Emission.rgb;

            float3 nativeDirect = PtEvaluateNativeDirect(
                matIndex0, p0, gN0, n0, v0, albedo0, extra0.RoughnessMetallic.x, float3(0.04, 0.04, 0.04),
                true, receiveShadow0, rng);
            sampleRadiance = PtSoftAdd(directToon, nativeDirect);

            // Multi-bounce indirect diffuse transport (bounces 1..MaxBounces-1)
            if (maxBounces > 1u) {
                float3 indirect = 0.0;
                float3 throughput = 1.0;
                float3 bounceDir = PtSampleCosineHemisphere(n0, PtRand(rng), PtRand(rng));
                GiRay bounceRay = (GiRay)0;
                bounceRay.Origin = PtOffset(p0, gN0, bounceDir);
                bounceRay.Direction = bounceDir;
                bounceRay.TMin = 0.0;
                bounceRay.TMax = PtLightDirDist.w;

                [loop] for (uint b = 1u; b < maxBounces; b++) {
                    GiHit hit;
                    if (!TraceClosest(bounceRay, hit)) {
                    #ifdef PT_SKY_ENV
                        bool charMat0 = extra0.RoughnessMetallic.z > 0.5;
                        if (!charMat0 || PtSkyParams.z > 0.5)
                            indirect += throughput * PtSampleSky(bounceRay.Direction);
                        else
                            indirect += throughput * PtSkyRadiance(bounceRay.Direction);
                    #else
                        indirect += throughput * PtSkyRadiance(bounceRay.Direction);
                    #endif
                        break;
                    }
                    GiTriangle tri = GiTriangles[hit.TriangleIndex];
                    uint mIdx = tri.Meta.x;
                    GiMaterial mat = GiMaterials[mIdx];
                    PtMaterialExtra extra = PtMaterials[mIdx];
                    float3 hp = PtHitPosition(tri, hit.Barycentrics);
                    float3 gN = PtGeometricNormal(tri);
                    float3 hn = PtShadingNormal(tri, hit.Barycentrics, bounceRay.Direction);
                    float3 halbedo = saturate(mat.DiffuseFactor.rgb * PtDiffuseTexel(mIdx, tri, hit.Barycentrics));

                    indirect += throughput * mat.Emission.rgb;

                    // NEE at secondary bounce: primary MMD sun + native lights
                    if (hasPrimaryLight) {
                        float nDotL = max(dot(hn, lMain), 0.0);
                        if (nDotL > 0.0) {
                            float3 jSun = PtSampleConeDirection(lMain, PtTuning.z, PtRand(rng), PtRand(rng));
                            GiRay sr = (GiRay)0;
                            sr.Origin = PtOffset(hp, gN, jSun);
                            sr.Direction = jSun;
                            sr.TMin = 0.0;
                            sr.TMax = PtLightDirDist.w;
                            if (!TraceAny(sr))
                                indirect += throughput * halbedo * PtLightColorEnv.rgb * (nDotL * PT_INV_PI);
                        }
                    }
                    float3 natSec = PtEvaluateNativeDirect(
                        mIdx, hp, gN, hn, -bounceRay.Direction, halbedo, 0.9, float3(0.04, 0.04, 0.04),
                        false, true, rng);
                    indirect += throughput * natSec;

                    throughput *= halbedo;
                    if (b >= 2u) {
                        float pSurvive = clamp(max(throughput.x, max(throughput.y, throughput.z)), 0.05, 0.95);
                        if (PtRand(rng) > pSurvive) break;
                        throughput /= pSurvive;
                    }
                    float3 nextDir = PtSampleCosineHemisphere(hn, PtRand(rng), PtRand(rng));
                    bounceRay.Origin = PtOffset(hp, gN, nextDir);
                    bounceRay.Direction = nextDir;
                    bounceRay.TMin = 0.0;
                    bounceRay.TMax = PtLightDirDist.w;
                }

                // Compose indirect diffuse bounce respecting MMD's toon palette budget + gentle color bleed.
                float indLum = dot(max(indirect, 0.0), float3(0.2126, 0.7152, 0.0722));
                float3 paletteLift = baseColor * max(1.0 - toonFactor, 0.0) * saturate(indLum * 0.65);
                float3 colorBounce = albedo0 * max(indirect, 0.0) * 0.35;
                sampleRadiance = PtSoftAdd(sampleRadiance, paletteLift + colorBounce);
            }
        } else {
            // --- Physical Mode (Energy-Conserving Multi-Bounce PBR Path Tracing) ---
            float3 throughput = 1.0;
            GiHit hit = primaryHit;
            GiRay curRay = ray;
            curRay.PhysicalStageOnly = false; // Reflections and bounced light see the entire scene.
            float3 lMain = normalize(PtLightDirDist.xyz);
            bool prevWasSpecular = false;
            bool prevIsCharacter = extra0.RoughnessMetallic.z > 0.5;

            [loop] for (uint b = 0u; b < maxBounces; b++) {
                if (b > 0u) {
                    if (!TraceClosest(curRay, hit)) {
                    #ifdef PT_SKY_ENV
                        bool allowEnv = !prevIsCharacter || (!prevWasSpecular && PtSkyParams.z > 0.5);
                        if (allowEnv)
                            sampleRadiance += throughput * PtSampleSky(curRay.Direction);
                    #else
                        sampleRadiance += throughput * PtSkyRadiance(curRay.Direction);
                    #endif
                        break;
                    }
                }
                GiTriangle tri = GiTriangles[hit.TriangleIndex];
                uint mIdx = tri.Meta.x;
                GiMaterial mat = GiMaterials[mIdx];
                PtMaterialExtra extra = PtMaterials[mIdx];
                prevIsCharacter = extra.RoughnessMetallic.z > 0.5;
                float3 hp = PtHitPosition(tri, hit.Barycentrics);
                float3 gN = PtGeometricNormal(tri);
                float3 hn = PtShadingNormal(tri, hit.Barycentrics, curRay.Direction);
                float3 hv = -curRay.Direction;
                float3 tex = PtDiffuseTexel(mIdx, tri, hit.Barycentrics);
                float3 halbedo = saturate(mat.DiffuseFactor.rgb * tex);
                float roughness = clamp(extra.RoughnessMetallic.x, 0.05, 1.0);
                float metallic = clamp(extra.RoughnessMetallic.y, 0.0, 1.0);
                float3 specHint = saturate(extra.SpecularPower.rgb * 0.08 + 0.04);
                float3 f0 = lerp(specHint, halbedo, metallic);

                sampleRadiance += throughput * mat.Emission.rgb;

                // NEE: MMD primary directional light
                if (hasPrimaryLight) {
                    float3 jSun = PtSampleConeDirection(lMain, PtTuning.z, PtRand(rng), PtRand(rng));
                    float nDotL = max(dot(hn, jSun), 0.0);
                    if (nDotL > 0.0) {
                        bool occluded = false;
                        if (extra.Flags.z > 0.5 || b > 0u) {
                            GiRay sr = (GiRay)0;
                            sr.Origin = PtOffset(hp, gN, jSun);
                            sr.Direction = jSun;
                            sr.TMin = 0.0;
                            sr.TMax = PtLightDirDist.w;
                            occluded = TraceAny(sr);
                        }
                        if (!occluded) {
                            float3 brdf = PtEvalPbrBrdf(hn, hv, jSun, halbedo, roughness, f0);
                            sampleRadiance += throughput * brdf * (PtLightColorEnv.rgb * 2.5) * nDotL;
                        }
                    }
                }

                // NEE: Native scene lights
                sampleRadiance += throughput * PtEvaluateNativeDirect(
                    mIdx, hp, gN, hn, hv, halbedo, roughness, f0,
                    false, extra.Flags.z > 0.5 || b > 0u, rng);

                if (b + 1u >= maxBounces) break;

                // Russian Roulette path termination starting at bounce 2
                if (b >= 2u) {
                    float pSurvive = clamp(max(throughput.x, max(throughput.y, throughput.z)), 0.05, 0.95);
                    if (PtRand(rng) > pSurvive) break;
                    throughput /= pSurvive;
                }

                // Importance-sample GGX specular or cosine-weighted diffuse lobe
                float3 F = PtFresnelSchlick(max(dot(hn, hv), 0.0), f0);
                float pSpec = clamp(max(F.x, max(F.y, F.z)), 0.05, 0.95);
                float3 nextDir;
                if (PtRand(rng) < pSpec) {
                    prevWasSpecular = true;
                    float3 h = PtSampleGgxHalfVector(hn, roughness, PtRand(rng), PtRand(rng));
                    nextDir = reflect(-hv, h);
                    float nDotL = dot(hn, nextDir);
                    float nDotV = max(dot(hn, hv), 1e-4);
                    float nDotH = max(dot(hn, h), 1e-4);
                    float vDotH = max(dot(hv, h), 1e-4);
                    if (nDotL <= 0.0) break;
                    float k = (roughness + 1.0);
                    k = (k * k) * 0.125;
                    float G = PtG1_Schlick(nDotL, k) * PtG1_Schlick(nDotV, k);
                    float3 Fh = PtFresnelSchlick(vDotH, f0);
                    throughput *= (Fh * G * vDotH) / max(nDotV * nDotH * pSpec, 1e-4);
                } else {
                    prevWasSpecular = false;
                    nextDir = PtSampleCosineHemisphere(hn, PtRand(rng), PtRand(rng));
                    float3 hSum = hv + nextDir;
                    float3 hDiff = dot(hSum, hSum) > 1e-12 ? normalize(hSum) : hn;
                    float3 FDiff = PtFresnelSchlick(max(dot(hv, hDiff), 0.0), f0);
                    float3 kD = (1.0 - FDiff) * (1.0 - metallic);
                    throughput *= (kD * halbedo) / max(1.0 - pSpec, 1e-4);
                }

                curRay.Origin = PtOffset(hp, gN, nextDir);
                curRay.Direction = nextDir;
                curRay.TMin = 0.0;
                curRay.TMax = PtLightDirDist.w;
            }
        }

        // Guard against NaN/Inf and apply hue-preserving firefly clamping
        if (!all(isfinite(sampleRadiance))) sampleRadiance = 0.0;
        sampleRadiance = max(sampleRadiance, 0.0);
        float lum = dot(sampleRadiance, float3(0.2126, 0.7152, 0.0722));
        if (lum > PtTuning.y) sampleRadiance *= (PtTuning.y / lum);

        radianceSum += sampleRadiance;
        alphaSum += 1.0;
    }

    float4 frameMean = float4(radianceSum / (float)spp, saturate(alphaSum / (float)spp));
    if (resetHistory || !progressive || PtConfig.z == 0u) {
        PtAccumulation[pixelIndex] = frameMean;
    } else {
        float4 prev = PtAccumulation[pixelIndex];
        float blend = 1.0 / (float)(PtConfig.z + 1u);
        PtAccumulation[pixelIndex] = lerp(prev, frameMean, blend);
    }

    // Preserve previous primary guides during progressive accumulation if jittered silhouette
    // samples miss on frame k > 0, preventing depth/outline/denoiser flicker.
    bool keepPreviousGuide = !hasGuide && !resetHistory && progressive && PtConfig.z > 0u;
    if (!keepPreviousGuide) {
        PtGuidePosDepth[pixelIndex] = guidePosDepth;
        PtGuideNormalMat[pixelIndex] = guideNormalMat;
        PtGuideAlbedo[pixelIndex] = guideAlbedo;
    }
}