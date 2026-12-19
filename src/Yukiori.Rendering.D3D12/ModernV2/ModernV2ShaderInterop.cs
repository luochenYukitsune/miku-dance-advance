// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Semantic role IDs encoded into SemanticMask.R (role / 255.0) shared with ShaderInterop.hlsli.
/// Values 1..11 correspond 1:1 to (byte)MaterialSemanticRole + 1.</summary>
internal enum ModernV2SemanticRole : byte
{
    Empty = 0,
    Body = 1,
    Face = 2,
    Eye = 3,
    Eyebrow = 4,
    Eyelash = 5,
    Hair = 6,
    Skin = 7,
    Cloth = 8,
    Metal = 9,
    Stage = 10,
    Translucent = 11,
    Outline = 12,
}

[Flags]
internal enum ModernV2SemanticFlags : byte
{
    None = 0,
    IsCharacter = 1 << 0,
    ShieldSsao = 1 << 1,
    AllowRimLight = 1 << 2,
    AllowContactShadow = 1 << 3,
    IsOutline = 1 << 4,
    IsTranslucent = 1 << 5,
    IsHair = 1 << 6,
    IsFaceOrEye = 1 << 7,
}

/// <summary>Stencil bit allocation for Modern V2 D32_Float_S8X24_UInt buffer.</summary>
internal static class ModernV2StencilBits
{
    internal const byte GroundShadowBit = 0x01;
    internal const byte HairMaskBit = 0x02;
    internal const byte FaceMaskBit = 0x04;
    internal const byte CharacterStencilIdMask = 0xF8;
    internal const int CharacterStencilIdShift = 3;
    internal const int MaxActiveCharacterStencilIds = 31;
    internal const byte NonHairOpaqueWriteMask = 0xFE;
}

/// <summary>Color-preserving tone mapping modes mirroring ShaderInterop.hlsli.</summary>
internal enum ModernV2ToneMapperKind : uint
{
    None = 0,
    GtUchimura = 1,
    PbrNeutral = 2,
    AgX = 3,
}

/// <summary>16-DWORD root constants bound to b0, space0 for per-draw / per-pass bindless indices.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModernV2RootConstants
{
    public uint U0, U1, U2, U3;
    public uint U4, U5, U6, U7;
    public uint U8, U9, U10, U11;
    public float F0, F1, F2, F3;
}

/// <summary>Per-frame global constant buffer bound to b1, space0 (matches ShaderInterop.hlsli FrameConstants).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModernV2FrameConstants
{
    public Matrix4x4 ViewProjection;
    public Matrix4x4 InvViewProjection;
    public Matrix4x4 PrevViewProjection;
    public Matrix4x4 View;
    public Matrix4x4 Projection;
    public Matrix4x4 SphereRotation;

    public Vector4 CameraEyeAndOrtho;         // xyz = eye, w = 1 if ortho
    public Vector4 CameraForwardAndNear;      // xyz = forward, w = near
    public Vector4 CameraUpAndFar;            // xyz = up, w = far
    public Vector4 ViewportMetrics;           // width, height, 1/width, 1/height
    public Vector4 JitterParams;              // jitterX, jitterY, prevJitterX, prevJitterY

    public Vector4 PrimaryLightDirAndStrength;// xyz = direction toward light, w = strength
    public Vector4 PrimaryLightColorAndFloor; // rgb = linear light color, w = dark scene ambient floor
    public Vector4 AmbientTintAndStrength;    // rgb = low-freq chromatic ambient tint, w = tint strength
    public Vector4 SkyGroundAndIntensity;     // rgb = lower hemisphere bounce tint, w = sky intensity

    public Matrix4x4 PcsmLightViewProj;
    public Vector4 PcsmMetrics;               // 1/width, 1/height, zRange, active (0/1)

    public Matrix4x4 CsmLightViewProj0;
    public Matrix4x4 CsmLightViewProj1;
    public Matrix4x4 CsmLightViewProj2;
    public Vector4 CsmSplitDepths;            // split0, split1, split2, cascadeCount
    public Vector4 CsmTexelSizes;             // 1/w0, 1/w1, 1/w2, active (0/1)
    public Vector4 PcsmWorldMetrics;          // texelWorldX, texelWorldY, depthRange, active (0/1)
    public Vector4 CsmWorldTexelSizes;        // texelWorld0, texelWorld1, texelWorld2, active (0/1)
    public Vector4 CsmDepthRanges;            // depthRange0, depthRange1, depthRange2, 0

    public Vector4 ShadowTuning;              // pcsmSoftness, csmSoftness, normalOffsetBias, hairShadowThickness
    public Vector4 ShadowTuning2;             // hairShadowOffsetPixels, hairShadowStrength, contactShadowStrength, contactShadowRadius
    public Vector4 LightingFeedback;          // ambientConvergence, terminatorWidth, shadowHueShift, hairSpecStrength
    public Vector4 LightingFeedback2;         // rimStrength, toonMultiLightBanding, multiLightClamp, eyeOverHairOpacity
    public Vector4 AmbientClampParams;        // maxBrightness, maxSaturation, rimEdge, rayGiStrength
    public Vector4 ToneMapParams;             // exposureMultiplier, toneMapMode, contrast, saturation
    public Vector4 ToneMapTints;              // shadowTintScale, highlightTintScale, straightAlpha, pad
    public Vector4 OutlineGlobal;             // baseWidth, minClipW, maxClipW, distanceScale

    public UInt4 GlobalTexIndices;            // x=whiteTex, y=flatNormalTex, z=skyIrradianceCube, w=skyRadianceCube
    public UInt4 ShadowTexIndices;            // x=pcsmTex, y=csmTex0, z=csmTex1, w=csmTex2
    public UInt4 AuxResourceIndices;          // x=hairDepthTex, y=rayGiTex, z=nativeLightsBuf, w=nativeLightCount
    public UInt4 FrameFeatureFlags;           // x=sky:1, character sky:2, env fill:4, physical stage:8, y=GI flags, z=hasHairDepth, w=bit0:hasVertexExtras | bit1:useWorldSpaceSphereMap
    public UInt4 NativeShadowMeta;            // x=nativeShadowAtlasSrv, y=nativeShadowMatricesBufSrv, z=atlasColumns, w=atlasRows
    public Vector4 PbrIblParams;              // x=prefilterMaxMip, y=charSpecularIblStrength, z=hasPrefilterCube (0/1), w=surface response
    public UInt4 PbrResourceIndices;          // x=skyPrefilterCubeSrv, y=0, z=0, w=0
    public Vector4 CharacterAmbient;          // rgb = permitted upper hemisphere, w = permitted environment intensity
    public Vector4 SkyTintAndRotation;        // rgb = linear sky tint, w = sky rotation radians
}

internal static class ModernV2FrameFeatureFlags
{
    public const uint HasSkyEnv        = 1u << 0;
    public const uint AllowCharacterSky = 1u << 1;
    public const uint HasEnvFill       = 1u << 2;
    public const uint HasPhysicalStage = 1u << 3;

    // FrameFeatureFlags.Y
    public const uint GiEnabled       = 1u << 0;
    public const uint GiAdditive      = 1u << 1;
    public const uint GiPreserveBands = 1u << 2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct UInt4(uint x, uint y, uint z, uint w)
{
    public uint X = x;
    public uint Y = y;
    public uint Z = z;
    public uint W = w;
}

/// <summary>Per-draw / per-material constant buffer bound to b2, space0 (matches ShaderInterop.hlsli DrawConstants).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModernV2DrawConstants
{
    public Matrix4x4 World;
    public Matrix4x4 PrevWorld;
    public Matrix4x4 NormalWorld;

    public Vector4 BaseColor;                 // linear RGBA
    public Vector4 AmbientAndConvergence;     // linear PMX material ambient RGB, w = convergence [0..1]
    public Vector4 SpecularAndPower;          // linear specular RGB, w = shininess
    public Vector4 EmissionAndCutoff;         // linear emission RGB, w = alphaCutoff
    public Vector4 ToonShadowColorAndSharp;   // linear toon shadow RGB, w = toon ramp sharpness
    public Vector4 RimColorAndWeight;         // linear rim RGB, w = per-role rim weight
    public Vector4 OutlineColorAndWidth;      // linear outline RGB, w = per-material outline width
    public Vector4 OutlineParams;             // x = outlineAlpha [0..1], y/z/w = 0

    public Vector4 FaceBasisForward;          // xyz = world head forward, w = sphereNormalBlend [0..1]
    public Vector4 FaceBasisRight;            // xyz = world head right, w = hasFaceSdf (0/1)
    public Vector4 FaceCenterWorld;           // xyz = world head center, w = hairShadowReceiveWeight [0..1]

    public Vector4 ToonUvTransform;           // scaleX, scaleY, offsetX, offsetY
    public Vector4 DiffuseMulFactor;          // PMX texture morph multiply
    public Vector4 DiffuseAddFactor;          // PMX texture morph add
    public Vector4 SphereMulFactor;           // PMX sphere/sub-texture morph multiply
    public Vector4 SphereAddFactor;           // PMX sphere/sub-texture morph add
    public Vector4 ToonMulFactor;             // PMX toon texture morph multiply
    public Vector4 ToonAddFactor;             // PMX toon texture morph add

    public UInt4 TexIndices0;                 // x=diffuseTex, y=toonTex, z=sphereTex, w=faceSdfTex
    public UInt4 TexIndices1;                 // x=normalTex, y=maskTex, z=diffuseSampler, w=toonSampler
    public UInt4 MaterialMeta;                // x=semanticRole, y=semanticFlags, z=materialFlags, w=materialIndex
    public Vector4 ReactiveAndPolicy;         // x=reactiveWeight, y=aoWeight, z=stageLightResponse, w=isDoubleSided
    public UInt4 PluginTexIndices0;           // Up to 8 bindless plugin Texture2D slots (0..3)
    public UInt4 PluginTexIndices1;           // Up to 8 bindless plugin Texture2D slots (4..7)
    public UInt4 PluginBufferMeta;            // x=pluginRawBufSrv, y=pluginBufBytes, z=pluginTexCount, w=pluginFeatureFlags
    public UInt4 LightReceiverMeta;           // x=receiverMask, y=autoCharLightMask, z=ambientFeedbackScaleBits, w=additionalUvBufSrv
    public UInt4 PluginBufferIndices;         // Up to 4 bindless ByteAddressBuffer SRVs for plugin buffer slots (0..3)
    public UInt4 PluginGeometryMeta;          // x=rawRadialSeedsBufSrv, y=materialStartIndex, z=geometryInputFlags, w=0
    public Vector4 StylizedLightParams;       // x=castShadowStrength [0..1], y=faceLightStrength [0..1], z=hasStylizedLightControl (0/1), w=0
    public Vector4 StylizedFaceLightDir;      // xyz=normalized face light direction, w=hasDir (0/1)
    public UInt4 TranslucentRemapMeta;        // x=primIdMapBufSrv (MDA_INVALID_RESOURCE if none), y=runTriangleBase, z=0, w=0
    public Vector4 SurfacePbrParams0;         // x=metallic, y=roughness, z=specularIblWeight, w=anisotropy
    public Vector4 SurfacePbrParams1;         // x=sheen, y=clearCoat, z=translucency, w=sphereAddToIblBlend
    public UInt4 SurfacePbrMeta;              // x=surfaceClassId (0..11 matching MaterialSurfaceClass), y=0, z=0, w=0
}

/// <summary>Bit flags stored in DrawConstants.MaterialMeta.z.</summary>
[Flags]
internal enum ModernV2MaterialFlags : uint
{
    None = 0,
    HasDiffuseTex = 1 << 0,
    HasToonTex = 1 << 1,
    SphereMultiply = 1 << 2,
    SphereAdd = 1 << 3,
    ReceiveSelfShadow = 1 << 4,
    CastSelfShadow = 1 << 5,
    UseSceneLighting = 1 << 6,
    PhysicalStage = 1 << 7,
    HasSmoothNormalStream = 1 << 8,
    HasVertexColor = 1 << 9,
    IsAlphaTest = 1 << 10,
    IsTranslucent = 1 << 11,
    UsePmxToonRampTex = 1 << 12,
    HasFaceSdfTex = 1 << 13,
    HasTextureMorph = 1 << 14,
    ExplicitOutlineColor = 1 << 15,
    SubTextureMultiply = 1 << 16,
    SubTextureAdd = 1 << 17,
    PreserveGiPaletteBands = 1 << 18,
    ForceContinuousGi = 1 << 19,
    PreserveDirectLightPalette = 1 << 20,
    OutOfDomainPalette = 1 << 21,
    UseSmoothNormalOutline = 1 << 22,
    SkyCharacter = 1 << 23,
    GeneratedCommonToon = 1 << 24,
    SingleSampleOutline = 1 << 25,
}

/// <summary>Native additional scene light packed in ByteAddressBuffer (80 bytes per light).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModernV2NativeLightGpu
{
    public Vector4 PositionAndKind;    // xyz = pos, w = kind (0=Dir, 1=Point, 2=Spot, 3=Area)
    public Vector4 DirectionAndRange;  // xyz = dir, w = range
    public Vector4 ColorAndIntensity;  // rgb = linear color, w = intensity
    public Vector4 ConeAndFlags;       // x = innerCos, y = outerCos, z = logicalLightBitIndex, w = isAutoStageAndChar
    public Vector4 ShadowMeta;         // x = firstMatrixIndex (-1 if unshadowed), y = firstAtlasTile, z = worldBias, w = areaSampleIndex
}

/// <summary>Post-process pass constant buffer bound to b2, space0 for SSAO/ContactShadow/DepthRim/Bloom/ToneMapping.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModernV2PostConstants
{
    public Vector4 Metrics;            // width, height, 1/width, 1/height
    public Vector4 Params0;
    public Vector4 Params1;
    public Vector4 Params2;
    public Vector4 Color0;
    public Vector4 Color1;
    public UInt4 TexIndices0;
    public UInt4 TexIndices1;
}

/// <summary>Optional extended per-vertex stream (SmoothNormal + VertexColor) for Modern V2 geometry & outline passes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModernV2VertexExtra
{
    public Vector3 SmoothNormal;
    public float OutlineWeight;
    public Vector4 VertexColor;
}
