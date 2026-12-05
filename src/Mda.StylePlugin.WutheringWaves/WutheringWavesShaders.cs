using System.Text;
using Mmd.Modern.Plugins.Contracts;

namespace Mda.StylePlugin.WutheringWaves;

internal static class WutheringWavesShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";
    internal const string HairModuleId = "hair";
    internal const string BodyModuleId = "body";

    private static string LoadWithLineDirective(string resourceName)
    {
        using var stream = typeof(WutheringWavesShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return $"#line 1 \"Shaders/{resourceName}\"\n{reader.ReadToEnd().ReplaceLineEndings("\n")}";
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
}
