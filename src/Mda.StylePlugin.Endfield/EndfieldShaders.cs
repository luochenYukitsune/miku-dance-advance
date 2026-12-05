using System.Collections.ObjectModel;
using System.Text;
using Mmd.Modern.Plugins.Contracts;

namespace Mda.StylePlugin.Endfield;

internal static class EndfieldShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";

    private static string LoadWithLineDirective(string resourceName)
    {
        using var stream = typeof(EndfieldShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return $"#line 1 \"Shaders/{resourceName}\"\n{reader.ReadToEnd().ReplaceLineEndings("\n")}";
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
}
