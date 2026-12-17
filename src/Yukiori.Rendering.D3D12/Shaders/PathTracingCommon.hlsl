// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

struct GiTriangle { float4 P0; float4 P1; float4 P2; float4 N0U0; float4 N1U1; float4 N2U2; float4 V012; float4 SphereUv01; float4 SphereUv2; uint4 Meta; };
struct GiMaterial { float4 DiffuseFactor; float4 Emission; uint4 DiffuseTexture; uint4 SphereTexture; float4 Parameters; uint4 Flags; };
struct GiBvhNode { float4 BoundsMin; float4 BoundsMax; uint4 Data; };
struct GiRay { float3 Origin; float TMin; float3 Direction; float TMax; bool PhysicalStageOnly; };
struct GiHit { uint TriangleIndex; float T; float2 Barycentrics; uint FrontFace; };
struct PtMaterialExtra {
    float4 EgColor;
    float4 ToonShadowColor;
    float4 SpecularPower;
    float4 Flags;             // x=useSceneLighting, y=sphereMode, z=receiveSelfShadow, w=hasDiffuseTex
    float4 RoughnessMetallic; // x=roughness, y=metallic, z=sky character response, w=physical stage
    float4 SphereMultiply;
    float4 SphereAdd;
};
struct PtNativeLight { float4 PositionKind; float4 DirectionRange; float4 ColorIntensity; float4 ConeShadow; float4 AreaRightTile; };
struct PtDiffuseTextureFactor { float4 Multiply; float4 Add; };
struct PtSubTextureUv { float4 Uv01; float4 Uv2; };

cbuffer PtConstants : register(b0) {
    uint4 PtDispatch;        // x=width, y=height, z=samplesPerFrame, w=frameSeed
    uint4 GiCounts;          // x=triangleCount, y=materialCount, z=bvhNodeCount, w=nativeLightCount
    uint4 PtConfig;          // x=maxBounces, y=shadingMode(0=ToonHybrid,1=Physical,2=mixed), z=accumulatedIndex, w=flags
    float4 PtLightDirDist;   // xyz=lightDir (toward light), w=maxRayDistance
    float4 PtLightColorEnv;  // xyz=primaryLightColor, w=environmentStrength
    float4 PtTuning;         // x=rayEpsilon, y=fireflyClamp, z=sunConeSin, w=maxAccumulatedFrames
    float4 PtBackground;     // rgba
    float4 PtCameraEye;      // xyz=eye, w=isOrthographic
    row_major float4x4 PtInvViewProj;
    row_major float4x4 PtViewProj;
    row_major float4x4 GiCamera;
};

StructuredBuffer<GiTriangle> GiTriangles : register(t0);
StructuredBuffer<GiMaterial> GiMaterials : register(t1);
StructuredBuffer<uint> GiTexels : register(t2);
StructuredBuffer<GiBvhNode> GiBvhNodes : register(t3);
StructuredBuffer<uint> GiTriangleOrder : register(t4);
StructuredBuffer<PtMaterialExtra> PtMaterials : register(t5);
StructuredBuffer<PtNativeLight> PtNativeLights : register(t6);
StructuredBuffer<PtDiffuseTextureFactor> PtDiffuseFactors : register(t7);
StructuredBuffer<PtSubTextureUv> PtSubTextureUvs : register(t8);
#ifdef PT_HARDWARE
RaytracingAccelerationStructure GiHardwareScene : register(t9);
#endif
#ifdef PT_SKY_ENV
cbuffer PtSkyConstants : register(b0, space2) {
    float4 PtSkyTintIntensity; // rgb=ambientTint, w=intensity
    float4 PtSkyParams;        // x=rotationRadians, y=renderBackground, z=allowCharacterDiffuseAmbient, w=0
};
TextureCube<float4> PtSkyRadianceCube : register(t0, space2);
SamplerState PtSkySampler : register(s0, space2);
float3 PtSampleSky(float3 dir) {
    float s = sin(PtSkyParams.x), c = cos(PtSkyParams.x);
    float3 d = float3(dir.x * c - dir.z * s, dir.y, dir.x * s + dir.z * c);
    return max(PtSkyRadianceCube.SampleLevel(PtSkySampler, normalize(d), 0).rgb, 0.0) * PtSkyTintIntensity.rgb * PtSkyTintIntensity.w;
}
#endif

RWStructuredBuffer<float4> PtAccumulation : register(u0);
RWStructuredBuffer<float4> PtGuidePosDepth : register(u1);
RWStructuredBuffer<float4> PtGuideNormalMat : register(u2);
RWStructuredBuffer<float4> PtGuideAlbedo : register(u3);
RWStructuredBuffer<uint> PtDiagnostics : register(u4);

static const float PT_PI = 3.14159265359;
static const float PT_INV_PI = 0.31830988618;

void ReportTraversalOverflow() { InterlockedAdd(PtDiagnostics[0], 1); }

float4 UnpackPtTexel(uint value) { return float4(value & 255u, (value >> 8u) & 255u, (value >> 16u) & 255u, value >> 24u) / 255.0; }
int PtCoord(int value, int size, bool wrap) { return wrap ? ((value % size) + size) % size : clamp(value, 0, size - 1); }
float4 PtReadTexel(uint4 tex, int2 p, bool wrap) {
    p = int2(PtCoord(p.x, (int)tex.y, wrap), PtCoord(p.y, (int)tex.z, wrap));
    return UnpackPtTexel(GiTexels[tex.x + p.y * tex.y + p.x]);
}
float4 PtSampleTexture(uint4 tex, float2 uv, uint sampling) {
    bool wrap = sampling == 2u || sampling == 3u;
    uv = wrap ? frac(uv) : saturate(uv);
    if (sampling == 0u || sampling == 2u) return PtReadTexel(tex, (int2)floor(uv * tex.yz), wrap);
    float2 coord = uv * tex.yz - 0.5;
    int2 p = (int2)floor(coord);
    float2 f = frac(coord);
    return lerp(
        lerp(PtReadTexel(tex, p, wrap), PtReadTexel(tex, p + int2(1, 0), wrap), f.x),
        lerp(PtReadTexel(tex, p + int2(0, 1), wrap), PtReadTexel(tex, p + int2(1, 1), wrap), f.x),
        f.y);
}
float3 PtWeights(float2 bary) { return float3(1.0 - bary.x - bary.y, bary.x, bary.y); }
float2 PtDiffuseUv(GiTriangle tri, float2 bary) {
    float3 w = PtWeights(bary);
    return float2(dot(w, float3(tri.N0U0.w, tri.N1U1.w, tri.N2U2.w)), dot(w, tri.V012.xyz));
}
float2 PtSphereUv(GiTriangle tri, float2 bary) {
    float3 w = PtWeights(bary);
    if (tri.Meta.z == 1u) {
        float3 n0 = tri.SphereUv01.xyz, n1 = float3(tri.SphereUv01.w, tri.SphereUv2.xy), n2 = float3(tri.SphereUv2.zw, tri.V012.w);
        float2 a = mul(float4(n0, 0), GiCamera).xy, b = mul(float4(n1, 0), GiCamera).xy, c = mul(float4(n2, 0), GiCamera).xy;
        float2 proj = a * w.x + b * w.y + c * w.z;
        return float2(0.5 * proj.x + 0.5, -0.5 * proj.y + 0.5);
    }
    return tri.SphereUv01.xy * w.x + tri.SphereUv01.zw * w.y + tri.SphereUv2.xy * w.z;
}
// PT_SUBTEXTURE_HOOK
// PT_DIFFUSE_ALBEDO_HOOK
#define PT_SKIP_STYLED_HIT(ray, index) ((ray).PhysicalStageOnly && PtMaterials[GiTriangles[index].Meta.x].RoughnessMetallic.w == 0.0)
bool AcceptCandidate(uint triangleIndex, float2 bary, float3 rayDirection) {
    GiTriangle tri = GiTriangles[triangleIndex];
    GiMaterial material = GiMaterials[tri.Meta.x];
    if (material.Parameters.z == 0.0) return false;
    bool front = dot(cross(tri.P1.xyz - tri.P0.xyz, tri.P2.xyz - tri.P0.xyz), rayDirection) < 0.0;
    if (material.Parameters.y == 0.0 && !front) return false;
    float2 uv = PtDiffuseUv(tri, bary);
    uint cutoffBits = asuint(material.Parameters.x);
    float alpha;
    if ((material.Flags.x == 1u || material.Flags.x == 2u) && cutoffBits >= 0x00800000u && cutoffBits < 0x7f800000u && all(isfinite(uv))) {
        float constantAlpha = UnpackPtTexel(GiTexels[material.DiffuseTexture.x]).a;
        alpha = min(material.DiffuseFactor.a, 1.0) * constantAlpha;
    } else {
        alpha = min(material.DiffuseFactor.a, 1.0) * PtSampleTexture(material.DiffuseTexture, uv, material.DiffuseTexture.w).a;
    }
    if (material.SphereTexture.w != 0u) {
        float2 sUv = material.SphereTexture.w == 3u ? PtSubTextureUvAt(triangleIndex, bary) : PtSphereUv(tri, bary);
        alpha *= PtSampleTexture(material.SphereTexture, sUv, material.DiffuseTexture.w).a;
    }
    return alpha >= material.Parameters.x;
}
float3 PtGeometricNormal(GiTriangle tri) {
    float3 g = cross(tri.P1.xyz - tri.P0.xyz, tri.P2.xyz - tri.P0.xyz);
    float lenSq = dot(g, g);
    return lenSq > 1e-20 ? g * rsqrt(lenSq) : float3(0, 1, 0);
}
float3 PtShadingNormal(GiTriangle tri, float2 bary, float3 incoming) {
    float3 w = PtWeights(bary);
    float3 n = tri.N0U0.xyz * w.x + tri.N1U1.xyz * w.y + tri.N2U2.xyz * w.z;
    float lenSq = dot(n, n);
    n = lenSq > 1e-20 ? n * rsqrt(lenSq) : PtGeometricNormal(tri);
    if (dot(n, incoming) > 0.0) n = -n;
    return n;
}
float3 PtHitPosition(GiTriangle tri, float2 bary) {
    float3 w = PtWeights(bary);
    return tri.P0.xyz * w.x + tri.P1.xyz * w.y + tri.P2.xyz * w.z;
}
float3 PtOffset(float3 p, float3 geometric, float3 direction) {
    float scale = max(1.0, max(abs(p.x), max(abs(p.y), abs(p.z))) * 1e-3);
    return p + geometric * ((dot(geometric, direction) >= 0.0 ? PtTuning.x : -PtTuning.x) * scale);
}