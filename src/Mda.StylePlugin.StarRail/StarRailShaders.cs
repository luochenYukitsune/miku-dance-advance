// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.StarRail;

internal static class StarRailShaders
{
    public const string DefaultModuleId = "default";
    public const string FaceSdfModuleId = "face-sdf";
    public const string HairModuleId = "hair";
    public const string BodyModuleId = "body";
    public const string LightmapRampModuleId = "lightmap-ramp";
    public const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "StarRailV2Common.hlsli";
    private static readonly Assembly ShaderAssembly = typeof(StarRailShaders).Assembly;

    private static string Load(string resourceName) => LoadWithLineDirective(ShaderAssembly, resourceName);
    private static string LoadV2(string fileName) => LoadV2Embedded(ShaderAssembly, fileName);

    private static readonly string StarRailLightHelper = Load("StarRailLightHelper.hlsl");
    private static readonly string StarRailSurfaceHelper = StarRailLightHelper + "\n" + Load("StarRailSurfaceHelper.hlsl");
    private static readonly string DefaultHlsl = StarRailSurfaceHelper + "\n" + Load("Default.hlsl");
    private static readonly string FaceSdfHlsl = StarRailSurfaceHelper + "\n" + Load("FaceSdf.hlsl");
    private static readonly string HairHlsl = StarRailLightHelper + "\n" + Load("Hair.hlsl");
    private static readonly string BodyHlsl = Load("Body.hlsl");
    private static readonly string LightmapRampHlsl = Load("LightmapRamp.hlsl");

    public static IReadOnlyList<StyleShaderModule> CreateAllModules() =>
    [
        new(
            ModuleId: DefaultModuleId,
            HlslSource: DefaultHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.PrimarySurfacePost
                | StyleShaderHookMask.FinalEntryPost
                | StyleShaderHookMask.AllowStylizedShadingWrapper
                | StyleShaderHookMask.DisableStylizedSphereMaps
                | StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.RequiresOutlineColorScale
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.FrontFace,
            Defines: CreateV1DefaultDefines(),
            DisableStylizedSphereMaps: true),
        new(
            ModuleId: FaceSdfModuleId,
            HlslSource: FaceSdfHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.None),
        new(
            ModuleId: HairModuleId,
            HlslSource: HairHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.None),
        new(
            ModuleId: BodyModuleId,
            HlslSource: BodyHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.PaletteFactor
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.FinalEntryPre
                | StyleShaderHookMask.FinalEntryPost
                | StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.FrontFace
                | StyleGeometryRequirements.PrimitiveId
                | StyleGeometryRequirements.MikkTangentCorners),
        new(
            ModuleId: LightmapRampModuleId,
            HlslSource: LightmapRampHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.PaletteFactor
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.None),
    ];

    public static IReadOnlyList<StyleV2ShaderModule> CreateV2Modules()
    {
        IReadOnlyList<StyleV2ShaderIncludeFile> commonIncludes =
        [
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2("StarRailV2Common.hlsli")),
        ];

        return
        [
            CreateV2DefaultModule(DefaultModuleId, LoadV2("StarRailV2Default.hlsli"), commonIncludes),
            CreateV2FaceSdfModule(FaceSdfModuleId, LoadV2("StarRailV2FaceSdf.hlsli"), commonIncludes),
            CreateV2HairModule(HairModuleId, LoadV2("StarRailV2Hair.hlsli"), commonIncludes),
            CreateV2BodyModule(BodyModuleId, LoadV2("StarRailV2Body.hlsli"), commonIncludes),
            CreateV2SurfaceModule(LightmapRampModuleId, LoadV2("StarRailV2LightmapRamp.hlsli"), commonIncludes),
            CreateV2OutlineModule(OutlineModuleId, LoadV2("StarRailV2Outline.hlsli")),
        ];
    }
}
