// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.WutheringWaves;

internal static class WutheringWavesShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";
    internal const string HairModuleId = "hair";
    internal const string BodyModuleId = "body";
    internal const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "WutheringV2Common.hlsli";
    private static readonly Assembly ShaderAssembly = typeof(WutheringWavesShaders).Assembly;

    private static string Load(string resourceName) => LoadWithLineDirective(ShaderAssembly, resourceName);
    private static string LoadV2(string fileName) => LoadV2Embedded(ShaderAssembly, fileName);

    private static readonly string WutheringLightHelper = Load("WutheringLightHelper.hlsl");
    private static readonly string WutheringCommonHlsl = WutheringLightHelper + "\n" + Load("WutheringCommon.hlsl");
    private static readonly string DefaultHlsl = WutheringCommonHlsl + "\n" + Load("Default.hlsl");
    private static readonly string FaceSdfHlsl = WutheringCommonHlsl + "\n" + Load("FaceSdf.hlsl");
    private static readonly string HairHlsl = WutheringLightHelper + "\n" + Load("Hair.hlsl");
    private static readonly string BodyHlsl = WutheringCommonHlsl + "\n" + Load("Body.hlsl");

    internal static IReadOnlyList<StyleShaderModule> CreateModules() =>
    [
        new StyleShaderModule(
            ModuleId: DefaultModuleId,
            HlslSource: DefaultHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.PrimarySurfacePost
                | StyleShaderHookMask.FinalEntryPost
                | StyleShaderHookMask.AllowStylizedShadingWrapper
                | StyleShaderHookMask.DisableStylizedSphereMaps
                | StyleShaderHookMask.RequiresOutlineColorScale
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.FrontFace,
            Defines: CreateV1DefaultDefines(),
            DisableStylizedSphereMaps: true),
        new StyleShaderModule(
            ModuleId: FaceSdfModuleId,
            HlslSource: FaceSdfHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.None),
        new StyleShaderModule(
            ModuleId: HairModuleId,
            HlslSource: HairHlsl,
            Hooks: StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.None),
        new StyleShaderModule(
            ModuleId: BodyModuleId,
            HlslSource: BodyHlsl,
            Hooks: StyleShaderHookMask.AlbedoTransform
                | StyleShaderHookMask.LightResponse
                | StyleShaderHookMask.PaletteFactor
                | StyleShaderHookMask.Specular
                | StyleShaderHookMask.FinalEntryPre
                | StyleShaderHookMask.FinalEntryPost
                | StyleShaderHookMask.RequiresSkinShadeBlend,
            GeometryRequirements: StyleGeometryRequirements.FrontFace
                | StyleGeometryRequirements.PrimitiveId
                | StyleGeometryRequirements.MikkTangentCorners)
    ];

    internal static IReadOnlyList<StyleV2ShaderModule> CreateV2Modules()
    {
        IReadOnlyList<StyleV2ShaderIncludeFile> commonIncludes =
        [
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2("WutheringV2Common.hlsli")),
        ];

        return
        [
            CreateV2DefaultModule(DefaultModuleId, LoadV2("WutheringV2Default.hlsli"), commonIncludes),
            CreateV2FaceSdfModule(FaceSdfModuleId, LoadV2("WutheringV2FaceSdf.hlsli"), commonIncludes),
            CreateV2HairModule(HairModuleId, LoadV2("WutheringV2Hair.hlsli"), commonIncludes),
            CreateV2BodyModule(BodyModuleId, LoadV2("WutheringV2Body.hlsli"), commonIncludes),
            CreateV2OutlineModule(OutlineModuleId, LoadV2("WutheringV2Outline.hlsli")),
        ];
    }
}
