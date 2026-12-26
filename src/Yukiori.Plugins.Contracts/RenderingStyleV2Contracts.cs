// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Plugins.Contracts;

/// <summary>
/// Shader ABI version targeted by a rendering style or shader module.
/// <see cref="V1"/> preserves legacy FXC SM 5.1 monolithic assembly compatibility;
/// <see cref="V2"/> targets Modern V2 DXC SM 6.0+ modular <c>#include</c> / <c>.hlsli</c> bindless shaders.
/// </summary>
public enum StyleShaderAbiVersion
{
    V1 = 1,
    V2 = 2,
}

/// <summary>
/// Expanded semantic material roles for Modern V2 style plugins.
/// Byte values match <c>Yukiori.Core.MaterialSemanticRole</c> (0..10) 1:1.
/// </summary>
public enum StyleV2SemanticRole : byte
{
    Body = 0,
    Face = 1,
    Eye = 2,
    Eyebrow = 3,
    Eyelash = 4,
    Hair = 5,
    Skin = 6,
    Cloth = 7,
    Metal = 8,
    Stage = 9,
    Translucent = 10,
}

/// <summary>Additional vertex/geometry streams requested by a V2 style shader module.</summary>
[Flags]
public enum StyleV2GeometryInputs
{
    None = 0,
    Uv1 = 1 << 0,
    Uv2 = 1 << 1,
    Uv3 = 1 << 2,
    Uv4 = 1 << 3,
    VertexColor = 1 << 4,
    SmoothNormal = 1 << 5,
    Tangent = 1 << 6,
    RawRadialSeeds = 1 << 7,
    FrontFace = 1 << 8,
    ModelSpacePosition = 1 << 9,
    ModelSpaceNormal = 1 << 10,
}

/// <summary>Surface, shadow, stencil, and outline capabilities opted into by a V2 style shader module.</summary>
[Flags]
public enum StyleV2SurfaceFeatures
{
    None = 0,
    CustomSurfaceEval = 1 << 0,
    CustomShadowAttenuation = 1 << 1,
    CustomRimLight = 1 << 2,
    CustomHairSpecular = 1 << 3,
    FaceSdf = 1 << 4,
    ReceivesHairOnFaceShadow = 1 << 5,
    EyeOverHairStencil = 1 << 6,
    CustomOutlineColor = 1 << 7,
    CustomOutlineWidth = 1 << 8,
    ExplicitReactiveMask = 1 << 9,
    TranslucentNoDepthWrite = 1 << 10,
    PreserveV2AmbientFeedback = 1 << 11,
}

/// <summary>A named virtual <c>.hlsli</c> header provided by a V2 style plugin for DXC <c>IDxcIncludeHandler</c>.</summary>
public sealed record StyleV2ShaderIncludeFile(
    string VirtualPath,
    string HlslSource);

/// <summary>
/// Standard virtual <c>.hlsli</c> include paths and entry-point identifiers defined by the Modern V2 host ABI.
/// Plugins <c>#include</c> these headers directly instead of relying on monolithic string concatenation.
/// </summary>
public static class StyleV2ShaderAbi
{
    public const string ShaderInteropHeader = "ModernV2/ShaderInterop.hlsli";
    public const string SurfaceContractHeader = "ModernV2/SurfaceContract.hlsli";
    public const string MaterialCommonHeader = "ModernV2/MaterialCommon.hlsli";
    public const string ShadowSamplingHeader = "ModernV2/ShadowSampling.hlsli";
    public const string LightingFeedbackHeader = "ModernV2/LightingFeedback.hlsli";
    public const string DefaultSurfaceEntryPoint = "MdaV2EvaluateSurface";
    public const string DefaultOutlineColorEntryPoint = "MdaV2EvaluateOutlineColor";
    public const string DefaultPixelEntryPoint = "PSMainV2";
    public const string DefaultVertexEntryPoint = "VSMainV2";
}

/// <summary>
/// Modular DXC SM 6.0+ shader module targeting <see cref="StyleShaderAbiVersion.V2"/>.
/// Uses virtual <c>.hlsli</c> includes and typed surface/material contracts without string patching.
/// </summary>
public sealed record StyleV2ShaderModule(
    string ModuleId,
    string HlslSource,
    string EntryPoint = StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
    StyleV2SurfaceFeatures Features = StyleV2SurfaceFeatures.CustomSurfaceEval | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
    StyleV2GeometryInputs GeometryInputs = StyleV2GeometryInputs.None,
    IReadOnlyList<StyleV2ShaderIncludeFile>? IncludeFiles = null,
    IReadOnlyDictionary<string, string>? Defines = null,
    string? CacheKeySuffix = null)
{
    public StyleShaderAbiVersion AbiVersion => StyleShaderAbiVersion.V2;
}

/// <summary>
/// Per-material V2 surface and post-process mask contract returned by a V2 style plugin.
/// Governs semantic-mask weights, hair-on-face shadow reception, eye-over-hair stencil, mip bias, and smooth-normal outlines.
/// </summary>
public sealed record StyleV2MaterialSurfaceContract(
    StyleV2SemanticRole SemanticRole = StyleV2SemanticRole.Body,
    float AmbientFeedbackStrength = 1f,
    float HairOnFaceShadowReceiveStrength = 1f,
    float SphereNormalBlendStrength = 0f,
    float RimMaskWeight = 1f,
    float SsaoMaskWeight = 1f,
    float ReactiveMaskWeight = 0f,
    bool EnableEyeOverHairStencil = false,
    bool UseSmoothNormalOutline = true,
    bool EnableCharacterMipmaps = true,
    float MipBias = -0.5f);

/// <summary>Per-draw binding payload for a Modern V2 style module.</summary>
public sealed record StyleV2DrawData(
    string ShaderModuleId,
    StyleV2MaterialSurfaceContract SurfaceContract,
    ReadOnlyMemory<byte> ConstantBufferData = default,
    IReadOnlyList<StyleTextureBinding>? TextureBindings = null,
    IReadOnlyList<StyleBufferBinding>? BufferBindings = null,
    StyleV2SurfaceFeatures? FeatureOverride = null)
{
    // Non-positional properties preserve the API 3 constructor and deconstruction signatures.
    public StyleStylizedShadingParameters? StylizedShadingOverride { get; init; }
    public StyleMaterialTreatmentParameters? TreatmentOverride { get; init; }
    public StyleFaceEyeDefaults? FaceEyeOverride { get; init; }
    public bool? PreserveDirectLightPalette { get; init; }
}

/// <summary>
/// Optional opt-in contract implemented alongside <see cref="IRenderingStyleDefinition"/> by plugins supporting
/// <see cref="StyleShaderAbiVersion.V2"/>. Legacy V1-only plugins do not implement this interface and remain
/// 100% binary- and runtime-compatible on V1.
/// </summary>
public interface IModernV2RenderingStyleDefinition : IRenderingStyleDefinition
{
    StyleShaderAbiVersion SupportedShaderAbi { get; }
    IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules();
    StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole);
}
