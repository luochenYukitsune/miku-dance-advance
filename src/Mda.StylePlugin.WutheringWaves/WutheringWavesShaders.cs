// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using Yukiori.Plugins.Contracts;

namespace Mda.StylePlugin.WutheringWaves;

internal static class WutheringWavesShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";
    internal const string HairModuleId = "hair";
    internal const string BodyModuleId = "body";
    internal const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "WutheringV2Common.hlsli";

    private static string LoadWithLineDirective(string resourceName)
    {
        using var stream = typeof(WutheringWavesShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return $"#line 1 \"Shaders/{resourceName}\"\n{reader.ReadToEnd().ReplaceLineEndings("\n")}";
    }

    private static string LoadV2Embedded(string fileName)
    {
        string resourceName = "V2." + fileName;
        using var stream = typeof(WutheringWavesShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded V2 shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static readonly string WutheringLightHelper = LoadWithLineDirective("WutheringLightHelper.hlsl");
    private static readonly string WutheringCommonHlsl = WutheringLightHelper + "\n" + LoadWithLineDirective("WutheringCommon.hlsl");
    private static readonly string DefaultHlsl = WutheringCommonHlsl + "\n" + LoadWithLineDirective("Default.hlsl");
    private static readonly string FaceSdfHlsl = WutheringCommonHlsl + "\n" + LoadWithLineDirective("FaceSdf.hlsl");
    private static readonly string HairHlsl = WutheringLightHelper + "\n" + LoadWithLineDirective("Hair.hlsl");
    private static readonly string BodyHlsl = WutheringCommonHlsl + "\n" + LoadWithLineDirective("Body.hlsl");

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
            Defines: new Dictionary<string, string> { ["MDA_TOON_PRESERVE_CHROMA"] = "1" }.AsReadOnly(),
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
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2Embedded("WutheringV2Common.hlsli")),
        ];

        return
        [
            new StyleV2ShaderModule(
                ModuleId: DefaultModuleId,
                HlslSource: LoadV2Embedded("WutheringV2Default.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval
                    | StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow
                    | StyleV2SurfaceFeatures.EyeOverHairStencil
                    | StyleV2SurfaceFeatures.ExplicitReactiveMask
                    | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.SmoothNormal | StyleV2GeometryInputs.VertexColor,
                IncludeFiles: commonIncludes),
            new StyleV2ShaderModule(
                ModuleId: FaceSdfModuleId,
                HlslSource: LoadV2Embedded("WutheringV2FaceSdf.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval
                    | StyleV2SurfaceFeatures.FaceSdf
                    | StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow
                    | StyleV2SurfaceFeatures.ExplicitReactiveMask
                    | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.VertexColor,
                IncludeFiles: commonIncludes),
            new StyleV2ShaderModule(
                ModuleId: HairModuleId,
                HlslSource: LoadV2Embedded("WutheringV2Hair.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval
                    | StyleV2SurfaceFeatures.CustomHairSpecular
                    | StyleV2SurfaceFeatures.ExplicitReactiveMask
                    | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.VertexColor,
                IncludeFiles: commonIncludes),
            new StyleV2ShaderModule(
                ModuleId: BodyModuleId,
                HlslSource: LoadV2Embedded("WutheringV2Body.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval
                    | StyleV2SurfaceFeatures.CustomRimLight
                    | StyleV2SurfaceFeatures.ExplicitReactiveMask
                    | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.VertexColor,
                IncludeFiles: commonIncludes),
            new StyleV2ShaderModule(
                ModuleId: OutlineModuleId,
                HlslSource: LoadV2Embedded("WutheringV2Outline.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultOutlineColorEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomOutlineColor,
                GeometryInputs: StyleV2GeometryInputs.SmoothNormal | StyleV2GeometryInputs.VertexColor),
        ];
    }
}
