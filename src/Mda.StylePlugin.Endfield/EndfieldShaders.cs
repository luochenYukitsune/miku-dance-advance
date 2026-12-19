// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Reflection;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.Endfield;

internal static class EndfieldShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";
    internal const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "EndfieldV2Common.hlsli";
    private static readonly Assembly ShaderAssembly = typeof(EndfieldShaders).Assembly;

    private static readonly (bool Matcap, bool Palette, bool BaseImage)[] MatcapStages =
    [
        (false, false, false),
        (true, false, false),
        (true, true, false),
        (true, true, true)
    ];

    private static string Load(string resourceName) => LoadWithLineDirective(ShaderAssembly, resourceName);
    private static string LoadV2(string fileName) => LoadV2Embedded(ShaderAssembly, fileName);

    private static readonly string EndfieldLightCommonHlsl = Load("EndfieldLightCommon.hlsl");
    private static readonly string DefaultHlsl = EndfieldLightCommonHlsl + "\n" + Load("Default.hlsl");
    private static readonly string FaceSdfHlsl = EndfieldLightCommonHlsl + "\n" + Load("FaceSdf.hlsl");
    private static readonly string ComposableSurfaceHlsl = EndfieldLightCommonHlsl + "\n" + Load("ComposableSurface.hlsl");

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

    private static ReadOnlyDictionary<string, string> BuildComposableDefines(
        bool hair, bool rim, bool matcap, bool palette, bool baseImage)
    {
        var defines = new Dictionary<string, string>(StringComparer.Ordinal);
        if (hair) defines["ENDFIELD_HAIR"] = "1";
        if (rim) defines["ENDFIELD_RIM"] = "1";
        if (matcap) defines["ENDFIELD_MATCAP"] = "1";
        if (palette) defines["ENDFIELD_PALETTE"] = "1";
        if (baseImage) defines["ENDFIELD_BASE_IMAGE"] = "1";
        return new ReadOnlyDictionary<string, string>(defines);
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
                Defines: CreateV1DefaultDefines(),
                DisableStylizedSphereMaps: true),
            new(
                ModuleId: FaceSdfModuleId,
                HlslSource: FaceSdfHlsl,
                Hooks: StyleShaderHookMask.LightResponse
                    | StyleShaderHookMask.RequiresSkinShadeBlend,
                GeometryRequirements: StyleGeometryRequirements.None)
        };

        foreach (bool hair in new[] { false, true })
        foreach (bool rim in new[] { false, true })
        foreach (var (matcap, palette, baseImage) in MatcapStages)
        {
            if (!hair && !rim && !matcap)
                continue;

            var hooks = StyleShaderHookMask.LightResponse | StyleShaderHookMask.RequiresSkinShadeBlend;
            if (hair) hooks |= StyleShaderHookMask.PrimarySurfacePost;
            if (rim || matcap) hooks |= StyleShaderHookMask.FinalEntryPost;

            var geom = StyleGeometryRequirements.None;
            if (hair) geom |= StyleGeometryRequirements.RawRadialSeeds;
            if (rim) geom |= StyleGeometryRequirements.FrontFace;
            if (matcap) geom |= StyleGeometryRequirements.FrontFace | StyleGeometryRequirements.PrimitiveId | StyleGeometryRequirements.MikkTangentCorners;

            modules.Add(new StyleShaderModule(
                ModuleId: ResolveModuleId(hair, rim, matcap, palette, baseImage),
                HlslSource: ComposableSurfaceHlsl,
                Hooks: hooks,
                GeometryRequirements: geom,
                Defines: BuildComposableDefines(hair, rim, matcap, palette, baseImage)));
        }

        return modules;
    }

    internal static IReadOnlyList<StyleV2ShaderModule> CreateV2Modules()
    {
        IReadOnlyList<StyleV2ShaderIncludeFile> commonIncludes =
        [
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2("EndfieldV2Common.hlsli")),
        ];
        string composableV2Source = LoadV2("EndfieldV2Composable.hlsli");

        var modules = new List<StyleV2ShaderModule>
        {
            CreateV2DefaultModule(DefaultModuleId, LoadV2("EndfieldV2Default.hlsli"), commonIncludes),
            CreateV2FaceSdfModule(FaceSdfModuleId, LoadV2("EndfieldV2FaceSdf.hlsli"), commonIncludes),
            CreateV2OutlineModule(OutlineModuleId, LoadV2("EndfieldV2Outline.hlsli")),
        };

        foreach (bool hair in new[] { false, true })
        foreach (bool rim in new[] { false, true })
        foreach (var (matcap, palette, baseImage) in MatcapStages)
        {
            if (!hair && !rim && !matcap)
                continue;

            var extraFeatures = StyleV2SurfaceFeatures.None;
            if (hair) extraFeatures |= StyleV2SurfaceFeatures.CustomHairSpecular;
            if (rim) extraFeatures |= StyleV2SurfaceFeatures.CustomRimLight;

            var extraGeom = matcap
                ? StyleV2GeometryInputs.Uv1 | StyleV2GeometryInputs.Uv2 | StyleV2GeometryInputs.Uv3 | StyleV2GeometryInputs.Uv4
                : StyleV2GeometryInputs.None;

            modules.Add(CreateV2SurfaceModule(
                ResolveModuleId(hair, rim, matcap, palette, baseImage),
                composableV2Source,
                commonIncludes,
                extraFeatures,
                extraGeom,
                BuildComposableDefines(hair, rim, matcap, palette, baseImage)));
        }

        return modules;
    }
}
