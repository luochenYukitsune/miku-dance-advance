using System.Text;
using Mmd.Modern.Plugins.Contracts;

namespace Mda.StylePlugin.StarRail;

internal static class StarRailShaders
{
    public const string DefaultModuleId = "default";
    public const string FaceSdfModuleId = "face-sdf";
    public const string HairModuleId = "hair";
    public const string BodyModuleId = "body";
    public const string LightmapRampModuleId = "lightmap-ramp";

    private static string LoadWithLineDirective(string resourceName)
    {
        using var stream = typeof(StarRailShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return $"#line 1 \"Shaders/{resourceName}\"\n{reader.ReadToEnd().ReplaceLineEndings("\n")}";
    }

    private static readonly string StarRailLightHelper = LoadWithLineDirective("StarRailLightHelper.hlsl");
    private static readonly string StarRailSurfaceHelper = StarRailLightHelper + "\n" + LoadWithLineDirective("StarRailSurfaceHelper.hlsl");
    private static readonly string DefaultHlsl = StarRailSurfaceHelper + "\n" + LoadWithLineDirective("Default.hlsl");
    private static readonly string FaceSdfHlsl = StarRailSurfaceHelper + "\n" + LoadWithLineDirective("FaceSdf.hlsl");
    private static readonly string HairHlsl = StarRailLightHelper + "\n" + LoadWithLineDirective("Hair.hlsl");
    private static readonly string BodyHlsl = LoadWithLineDirective("Body.hlsl");
    private static readonly string LightmapRampHlsl = LoadWithLineDirective("LightmapRamp.hlsl");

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
            Defines: new Dictionary<string, string> { ["MDA_TOON_PRESERVE_CHROMA"] = "1" }.AsReadOnly(),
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
}
