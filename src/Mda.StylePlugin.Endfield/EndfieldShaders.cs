// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Text;
using Yukiori.Plugins.Contracts;

namespace Mda.StylePlugin.Endfield;

internal static class EndfieldShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";
    internal const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "EndfieldV2Common.hlsli";

    private static string LoadWithLineDirective(string resourceName)
    {
        using var stream = typeof(EndfieldShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return $"#line 1 \"Shaders/{resourceName}\"\n{reader.ReadToEnd().ReplaceLineEndings("\n")}";
    }

    private static string LoadV2Embedded(string fileName)
    {
        string resourceName = "V2." + fileName;
        using var stream = typeof(EndfieldShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded V2 shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static readonly string EndfieldLightCommonHlsl = LoadWithLineDirective("EndfieldLightCommon.hlsl");
    private static readonly string DefaultHlsl = EndfieldLightCommonHlsl + "\n" + LoadWithLineDirective("Default.hlsl");
    private static readonly string FaceSdfHlsl = EndfieldLightCommonHlsl + "\n" + LoadWithLineDirective("FaceSdf.hlsl");
    private static readonly string ComposableSurfaceHlsl = EndfieldLightCommonHlsl + "\n" + LoadWithLineDirective("ComposableSurface.hlsl");

    internal static string ResolveModuleId(bool hair, bool rim, bool matcap, bool palette, bool baseImage)
    {
        if (!hair && !rim && !matcap)
            return DefaultModuleId;

        var parts = new List<string>(5);
        if (hair) parts.Add("hair");
        if (rim) parts.Add("rim");
        if (matcap) parts.Add("matcap");
        if (palette) parts.Add("palette");
        if (baseImage) parts.Add("base");
        return string.Join('-', parts);
    }

    internal static IReadOnlyList<StyleShaderModule> CreateModules()
    {
        var modules = new List<StyleShaderModule>
        {
            new(
                ModuleId: DefaultModuleId,
                HlslSource: DefaultHlsl,
                Hooks: StyleShaderHookMask.LightResponse
                    | StyleShaderHookMask.PrimarySurfacePost
                    | StyleShaderHookMask.FinalEntryPost
                    | StyleShaderHookMask.AllowStylizedShadingWrapper
                    | StyleShaderHookMask.DisableStylizedSphereMaps
                    | StyleShaderHookMask.RequiresOutlineColorScale
                    | StyleShaderHookMask.RequiresSkinShadeBlend,
                GeometryRequirements: StyleGeometryRequirements.FrontFace,
                Defines: new Dictionary<string, string> { ["MDA_TOON_PRESERVE_CHROMA"] = "1" }.AsReadOnly(),
                DisableStylizedSphereMaps: true),
            new(
                ModuleId: FaceSdfModuleId,
                HlslSource: FaceSdfHlsl,
                Hooks: StyleShaderHookMask.LightResponse
                    | StyleShaderHookMask.RequiresSkinShadeBlend,
                GeometryRequirements: StyleGeometryRequirements.None)
        };

        (bool Matcap, bool Palette, bool BaseImage)[] matcapStages =
        [
            (false, false, false),
            (true, false, false),
            (true, true, false),
            (true, true, true)
        ];

        foreach (bool hair in new[] { false, true })
        foreach (bool rim in new[] { false, true })
        foreach (var (matcap, palette, baseImage) in matcapStages)
        {
            if (!hair && !rim && !matcap)
                continue;

            string moduleId = ResolveModuleId(hair, rim, matcap, palette, baseImage);
            var defines = new Dictionary<string, string>(StringComparer.Ordinal);
            if (hair) defines["ENDFIELD_HAIR"] = "1";
            if (rim) defines["ENDFIELD_RIM"] = "1";
            if (matcap) defines["ENDFIELD_MATCAP"] = "1";
            if (palette) defines["ENDFIELD_PALETTE"] = "1";
            if (baseImage) defines["ENDFIELD_BASE_IMAGE"] = "1";

            var hooks = StyleShaderHookMask.LightResponse | StyleShaderHookMask.RequiresSkinShadeBlend;
            if (hair) hooks |= StyleShaderHookMask.PrimarySurfacePost;
            if (rim || matcap) hooks |= StyleShaderHookMask.FinalEntryPost;

            var geom = StyleGeometryRequirements.None;
            if (hair) geom |= StyleGeometryRequirements.RawRadialSeeds;
            if (rim) geom |= StyleGeometryRequirements.FrontFace;
            if (matcap) geom |= StyleGeometryRequirements.FrontFace | StyleGeometryRequirements.PrimitiveId | StyleGeometryRequirements.MikkTangentCorners;

            modules.Add(new StyleShaderModule(
                ModuleId: moduleId,
                HlslSource: ComposableSurfaceHlsl,
                Hooks: hooks,
                GeometryRequirements: geom,
                Defines: new ReadOnlyDictionary<string, string>(defines)));
        }

        return modules;
    }

    internal static IReadOnlyList<StyleV2ShaderModule> CreateV2Modules()
    {
        IReadOnlyList<StyleV2ShaderIncludeFile> commonIncludes =
        [
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2Embedded("EndfieldV2Common.hlsli")),
        ];
        string composableV2Source = LoadV2Embedded("EndfieldV2Composable.hlsli");

        var modules = new List<StyleV2ShaderModule>
        {
            new(
                ModuleId: DefaultModuleId,
                HlslSource: LoadV2Embedded("EndfieldV2Default.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval
                    | StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow
                    | StyleV2SurfaceFeatures.EyeOverHairStencil
                    | StyleV2SurfaceFeatures.ExplicitReactiveMask
                    | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.SmoothNormal | StyleV2GeometryInputs.VertexColor,
                IncludeFiles: commonIncludes),
            new(
                ModuleId: FaceSdfModuleId,
                HlslSource: LoadV2Embedded("EndfieldV2FaceSdf.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval
                    | StyleV2SurfaceFeatures.FaceSdf
                    | StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow
                    | StyleV2SurfaceFeatures.ExplicitReactiveMask
                    | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.VertexColor,
                IncludeFiles: commonIncludes),
            new(
                ModuleId: OutlineModuleId,
                HlslSource: LoadV2Embedded("EndfieldV2Outline.hlsli"),
                EntryPoint: StyleV2ShaderAbi.DefaultOutlineColorEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomOutlineColor,
                GeometryInputs: StyleV2GeometryInputs.SmoothNormal | StyleV2GeometryInputs.VertexColor),
        };

        (bool Matcap, bool Palette, bool BaseImage)[] matcapStages =
        [
            (false, false, false),
            (true, false, false),
            (true, true, false),
            (true, true, true)
        ];

        foreach (bool hair in new[] { false, true })
        foreach (bool rim in new[] { false, true })
        foreach (var (matcap, palette, baseImage) in matcapStages)
        {
            if (!hair && !rim && !matcap)
                continue;

            string moduleId = ResolveModuleId(hair, rim, matcap, palette, baseImage);
            var defines = new Dictionary<string, string>(StringComparer.Ordinal);
            if (hair) defines["ENDFIELD_HAIR"] = "1";
            if (rim) defines["ENDFIELD_RIM"] = "1";
            if (matcap) defines["ENDFIELD_MATCAP"] = "1";
            if (palette) defines["ENDFIELD_PALETTE"] = "1";
            if (baseImage) defines["ENDFIELD_BASE_IMAGE"] = "1";

            var features = StyleV2SurfaceFeatures.CustomSurfaceEval
                | StyleV2SurfaceFeatures.ExplicitReactiveMask
                | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback;
            if (hair) features |= StyleV2SurfaceFeatures.CustomHairSpecular;
            if (rim) features |= StyleV2SurfaceFeatures.CustomRimLight;

            var geom = StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.VertexColor;
            if (matcap)
                geom |= StyleV2GeometryInputs.Uv1 | StyleV2GeometryInputs.Uv2 | StyleV2GeometryInputs.Uv3 | StyleV2GeometryInputs.Uv4;

            modules.Add(new StyleV2ShaderModule(
                ModuleId: moduleId,
                HlslSource: composableV2Source,
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: features,
                GeometryInputs: geom,
                IncludeFiles: commonIncludes,
                Defines: new ReadOnlyDictionary<string, string>(defines)));
        }

        return modules;
    }
}
