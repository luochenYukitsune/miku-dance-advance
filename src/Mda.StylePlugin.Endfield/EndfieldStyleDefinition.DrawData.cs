using System.Numerics;
using Mmd.Modern.Plugins.Contracts;

namespace Mda.StylePlugin.Endfield;

public sealed partial class EndfieldStyleDefinition
{
    public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings);
        if (active.Count == 0)
        {
            var stylizedOverride = ResolveGlobalStylizedOverride(context);
            return stylizedOverride is null
                ? null
                : new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: stylizedOverride);
        }

        if (!TryParseBindings(active, out var parsed, out _))
            return new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context));

        if (parsed.FaceSdf is { } face)
            return BuildFaceSdfDrawData(context, face);

        bool hasHair = parsed.Hair is not null;
        bool hasRim = parsed.Rim is { EdgeStrength: not 0f };
        bool hasMatcap = parsed.Matcap is not null;
        bool hasPalette = hasMatcap && parsed.Palette is not null;
        bool hasBaseImage = hasPalette && parsed.BaseImage is not null;

        if (!hasHair && !hasRim && !hasMatcap)
            return new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context));

        string moduleId = EndfieldShaders.ResolveModuleId(hasHair, hasRim, hasMatcap, hasPalette, hasBaseImage);
        var cb = new StyleConstantBufferBuilder();
        var textures = new List<StyleTextureBinding>();
        var buffers = new List<StyleBufferBinding>();

        if (hasHair)
        {
            var h = parsed.Hair!;
            cb.Write(new Vector4(h.PaletteColor, h.Brightness));
            textures.Add(new StyleTextureBinding(
                0,
                ResolveComposedTextureIndex(context, h.TextureSlot),
                Encoding: StyleTextureEncoding.Linear,
                MipRule: StyleTextureMipRule.PointNoMip));
        }

        if (hasRim)
        {
            var r = parsed.Rim!;
            cb.Write(new Vector4(r.BaseColor, r.RangeStrength));
            cb.Write(new Vector4(r.RimColor, r.RadialStrength));
            cb.Write(new Vector4(r.EdgeSize, r.EdgeStrength, r.DirectionRadians, 0f));
        }

        if (hasMatcap)
        {
            var m = parsed.Matcap!;
            var hr = parsed.HighlightRange;
            var lightCtrl = m.LightControlDirection is { } dir ? Vector3.Normalize(dir) : Vector3.UnitZ;
            var matcapEncoding = ParseColorEncoding(m.MatcapEncoding, out bool matcapIsBgr);

            cb.Write(new Vector4(m.BaseColor, m.BaselineStrength));
            cb.Write(new Vector4(m.HighlightColor, m.NormalStrength));
            cb.Write(new Vector4(m.RotationRadians, m.HighlightCoefficient, m.ShadowHardness, m.CoupleEndfieldPalette ? 1f : 0f));
            cb.Write(new Vector4(lightCtrl, 0f));
            cb.Write(hr is not null
                ? new Vector4(1f, hr.OverallBrightness, hr.HighlightBrightness, hr.DirectionalShadowNormalStrength)
                : Vector4.Zero);
            cb.Write(hr is not null
                ? new Vector4(hr.DirectionalShadowWorldDirection, hr.DirectionalShadowWidth)
                : Vector4.Zero);
            cb.Write(new Vector4(matcapIsBgr ? 1f : 0f, 0f, 0f, 0f));

            textures.Add(new StyleTextureBinding(1, ResolveComposedTextureIndex(context, m.NormalSlot), Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip));
            textures.Add(new StyleTextureBinding(2, ResolveComposedTextureIndex(context, m.PSlot), Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip));
            textures.Add(new StyleTextureBinding(3, ResolveComposedTextureIndex(context, m.MatcapSlot), Encoding: matcapEncoding, MipRule: StyleTextureMipRule.PointNoMip));
            buffers.Add(new StyleBufferBinding(0, StyleBufferKind.MikkTangentCorners, $"uv{m.UvChannel}"));
        }

        if (hasPalette)
        {
            var p = parsed.Palette!;
            float emissionMode = InputModeCode(p.EmissionInputMode);
            float receivedMode = InputModeCode(p.ReceivedLightInputMode);
            var primaryRadiance = string.Equals(p.ReceivedLightInputMode, "RendererDiffuse", StringComparison.Ordinal)
                ? context.PrimaryLightColor
                : Vector3.Zero;

            cb.Write(new Vector4(p.EmissionStrength, p.UniformEmissionBlue, p.Density, emissionMode));
            cb.Write(new Vector4(p.ReceivedLightLinearRgb, p.LightInfluence));
            cb.Write(new Vector4(receivedMode, primaryRadiance.X, primaryRadiance.Y, primaryRadiance.Z));

            if (p.ConsumesEmissionTexture)
                textures.Add(new StyleTextureBinding(4, ResolveComposedTextureIndex(context, p.EmissionSlot!.Value), Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip));
            if (p.ConsumesReceivedLightTexture)
                textures.Add(new StyleTextureBinding(5, ResolveComposedTextureIndex(context, p.ReceivedLightSlot!.Value), Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip));
        }

        if (hasBaseImage)
        {
            var b = parsed.BaseImage!;
            var baseEncoding = ParseColorEncoding(b.BaseEncoding, out bool baseIsBgr);

            cb.Write(new Vector4(b.BaseImageLinearRgb, b.Contrast));
            cb.Write(new Vector4(b.ModelColor, b.ShadowFactor));
            cb.Write(new Vector4(b.ShadowColor, b.WarmTint));
            cb.Write(new Vector4(b.ColorMultiplier, b.Saturation));
            cb.Write(new Vector4(b.DetailBlue, b.ShadowStrength, InputModeCode(b.BaseInputMode), InputModeCode(b.DetailInputMode)));
            cb.Write(new Vector4(InputModeCode(b.ShadowInputMode), baseIsBgr ? 1f : 0f, 0f, 0f));
            cb.Write(new Vector4(b.DirectionalShadowWorldDirection ?? Vector3.UnitZ, b.DirectionalShadowWidth ?? 0.3f));
            cb.Write(new Vector4(b.HasFacingBase ? 1f : 0f, b.FacingBaseBlend, b.HasDirectionalShadow ? 1f : 0f, b.DirectionalShadowNormalStrength ?? 2f));

            if (b.ConsumesBaseTexture)
                textures.Add(new StyleTextureBinding(6, ResolveComposedTextureIndex(context, b.BaseSlot!.Value), Encoding: baseEncoding, MipRule: StyleTextureMipRule.PointNoMip));
            if (b.ConsumesDetailTexture)
                textures.Add(new StyleTextureBinding(7, ResolveComposedTextureIndex(context, b.DetailSlot!.Value), Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip));
            if (b.ConsumesShadowTexture)
                textures.Add(new StyleTextureBinding(8, ResolveComposedTextureIndex(context, b.ShadowSlot!.Value), Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip));

            buffers.Add(new StyleBufferBinding(
                SlotIndex: 1,
                Kind: StyleBufferKind.CustomStructured,
                DataKey: EndfieldShadowLut.DataKey,
                ElementStrideBytes: EndfieldShadowLut.ElementStrideBytes,
                ElementCount: EndfieldShadowLut.ElementCount,
                Data: EndfieldShadowLut.Bytes));
        }

        return new StyleDrawData(
            ShaderModuleId: moduleId,
            ConstantBufferData: cb.ToArray(),
            TextureBindings: textures,
            BufferBindings: buffers.Count == 0 ? null : buffers);
    }

    private static StyleDrawData BuildFaceSdfDrawData(StyleDrawContext context, ParsedFaceSdf face)
    {
        if (context.FaceEyeDefaults is { FaceNormalShadeStrength: 0f })
            return new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context));

        int primaryComposed = ResolveComposedTextureIndex(context, face.PrimarySlot);
        int secondaryComposed = ResolveComposedTextureIndex(context, face.SecondarySlot);
        var (forward, right) = ResolveFaceBasis(context, face.BoneBinding);

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(forward, 0f))
            .Write(new Vector4(right, 0f))
            .Write(new Vector4(face.Transition, face.Offset, 0f, 0f))
            .ToArray();

        return new StyleDrawData(
            ShaderModuleId: EndfieldShaders.FaceSdfModuleId,
            ConstantBufferData: cb,
            TextureBindings:
            [
                new StyleTextureBinding(0, primaryComposed, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureBinding(1, secondaryComposed, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ]);
    }

    private static (Vector3 Forward, Vector3 Right) ResolveFaceBasis(StyleDrawContext context, StyleBoneAxisBinding? bone)
    {
        if (bone is { Mode: StyleBoneTrackingMode.SelectedBone })
        {
            if (context.EvaluatedBone is { } evaluated && TryOrthonormalize(evaluated.WorldForward, evaluated.WorldRight, out var ef, out var er))
                return (ef, er);
            if (bone.FixedWorldForward is { } fwf && bone.FixedWorldRight is { } fwr && TryOrthonormalize(fwf, fwr, out var ff, out var fr))
                return (ff, fr);
            return (new Vector3(0f, 0f, -1f), new Vector3(1f, 0f, 0f));
        }

        if (bone is { FixedWorldForward: { } wf, FixedWorldRight: { } wr } && TryOrthonormalize(wf, wr, out var outF, out var outR))
            return (outF, outR);

        return (new Vector3(0f, 0f, -1f), new Vector3(1f, 0f, 0f));
    }

    private static float InputModeCode(string mode) => mode switch
    {
        "Texture" => 1f,
        "RendererDiffuse" => 2f,
        _ => 0f
    };

    private static int ResolveComposedTextureIndex(StyleDrawContext context, int localTextureIndex)
    {
        if (context.ResolvedTextures is { Count: > 0 } resolved)
        {
            for (int i = 0; i < resolved.Count; i++)
            {
                if (resolved[i].LocalTextureIndex == localTextureIndex)
                    return resolved[i].ComposedTextureIndex;
            }
        }
        return localTextureIndex;
    }

    private static StyleStylizedShadingParameters? ResolveGlobalStylizedOverride(StyleDrawContext context)
    {
        var global = context.StyleGlobalParameters;
        if (global is null)
            return null;

        bool hasNums = global.NumberValues is { Count: > 0 };
        bool hasVecs = global.VectorValues is { Count: > 0 };
        if (!hasNums && !hasVecs)
            return null;

        var b = context.StylizedShading ?? ResolveDefaultShadingForRole(context.ResolvedRole);
        float shadowStrength = b.ShadowStrength;
        float shadowValue = b.ShadowValue;
        float shadowHue = b.ShadowHue;
        Vector3 shadowTint = b.ShadowTint;
        float faceFlatten = b.FaceFlatten;
        Vector3 warmColor = b.WarmColor;
        float warmStrength = b.WarmStrength;
        float rimEdge = b.RimEdge;
        float rimStrength = b.RimStrength;
        float saturation = b.Saturation;
        float contrast = b.Contrast;
        float brightness = b.Brightness;
        float outlineValue = b.OutlineValue;
        float outlineSaturation = b.OutlineSaturation;

        bool changed = false;
        changed |= TryApplyClamped(global, "shadowStrength", 0f, 1f, ref shadowStrength);
        changed |= TryApplyClamped(global, "shadowValue", 0f, 1f, ref shadowValue);
        changed |= TryApplyClamped(global, "shadowHue", 0f, 1f, ref shadowHue);
        changed |= TryApplyClamped(global, "faceFlatten", 0f, 1f, ref faceFlatten);
        changed |= TryApplyClamped(global, "warmStrength", 0f, 1f, ref warmStrength);
        changed |= TryApplyClamped(global, "rimEdge", 0f, 1f, ref rimEdge);
        changed |= TryApplyClamped(global, "rimStrength", 0f, 1f, ref rimStrength);
        changed |= TryApplyClamped(global, "saturation", 0f, 2f, ref saturation);
        changed |= TryApplyClamped(global, "contrast", -0.5f, 0.5f, ref contrast);
        changed |= TryApplyClamped(global, "brightness", 0.5f, 2f, ref brightness);
        changed |= TryApplyClamped(global, "outlineValue", 0.05f, 1f, ref outlineValue);
        changed |= TryApplyClamped(global, "outlineSaturation", 0f, 2f, ref outlineSaturation);
        changed |= TryApplyColor01(global, "shadowTint", ref shadowTint);
        changed |= TryApplyColor01(global, "warmColor", ref warmColor);

        if (!changed)
            return null;

        return new StyleStylizedShadingParameters(
            shadowStrength, shadowValue, shadowHue, shadowTint, faceFlatten,
            warmColor, warmStrength, rimEdge, rimStrength, saturation, contrast, brightness,
            outlineValue, outlineSaturation);
    }

    private static StyleStylizedShadingParameters ResolveDefaultShadingForRole(StyleMaterialRole role) => role switch
    {
        StyleMaterialRole.Face => StylizedDefaults with { FaceFlatten = 0.85f, RimStrength = 0f, WarmStrength = StylizedDefaults.WarmStrength * 0.5f },
        StyleMaterialRole.Eye => StylizedDefaults with { ShadowStrength = 0f, RimStrength = 0f, WarmStrength = 0f },
        _ => StylizedDefaults,
    };

    private static bool TryApplyClamped(StyleMaterialBindingData global, string key, float min, float max, ref float target)
    {
        if (global.NumberValues is null || !global.NumberValues.TryGetValue(key, out double val) || !double.IsFinite(val))
            return false;
        target = Math.Clamp((float)val, min, max);
        return true;
    }

    private static bool TryApplyColor01(StyleMaterialBindingData global, string key, ref Vector3 target)
    {
        if (global.VectorValues is null || !global.VectorValues.TryGetValue(key, out float[]? arr) || arr is not { Length: >= 3 })
            return false;
        if (!float.IsFinite(arr[0]) || !float.IsFinite(arr[1]) || !float.IsFinite(arr[2]))
            return false;
        target = Vector3.Clamp(new Vector3(arr[0], arr[1], arr[2]), Vector3.Zero, Vector3.One);
        return true;
    }
}
