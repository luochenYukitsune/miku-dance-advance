// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Plugins.Contracts;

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
            cb.Write(new Vector4(matcapIsBgr ? 1f : 0f, m.UvChannel, 0f, 0f));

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

    public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
    {
        ArgumentNullException.ThrowIfNull(context);
        var effectiveRole = ResolveEffectiveV2Role(context, semanticRole);
        var active = FilterBindings(context.Bindings);
        if (active.Count == 0 || !TryParseBindings(active, out var parsed, out _))
            return BuildV2DefaultDrawData(context, effectiveRole);

        if (parsed.FaceSdf is { } face)
            return BuildV2FaceSdfDrawData(context, face, effectiveRole);

        bool hasHair = parsed.Hair is not null;
        bool hasRim = parsed.Rim is { EdgeStrength: not 0f };
        bool hasMatcap = parsed.Matcap is not null;
        bool hasPalette = hasMatcap && parsed.Palette is not null;
        bool hasBaseImage = hasPalette && parsed.BaseImage is not null;

        if (!hasHair && !hasRim && !hasMatcap)
            return BuildV2DefaultDrawData(context, effectiveRole);

        return BuildV2ComposableDrawData(context, parsed, effectiveRole, hasHair, hasRim, hasMatcap, hasPalette, hasBaseImage);
    }

    private static readonly StyleStylizedShadingParameters InertV2StylizedShading = new(
        0f, 1f, 0f, Vector3.One, 0f, Vector3.One, 0f, 0f, 0f, 1f, 0f, 1f, 1f, 1f);

    private static StyleV2DrawData BuildV2DefaultDrawData(StyleDrawContext context, StyleV2SemanticRole role)
    {
        var globalOverride = ResolveGlobalStylizedOverride(context);
        var activeShading = globalOverride ?? context.StylizedShading;
        bool hasActiveStylized = activeShading is not null;
        var shading = activeShading ?? InertV2StylizedShading;
        var defaultRoleTreatment = RoleTreatments.TryGetValue(context.ResolvedRole, out var defaultTreatment) ? defaultTreatment : null;
        var treatment = context.Treatment ?? (hasActiveStylized ? defaultRoleTreatment : null);
        float transitionWidth = context.CustomToonResponse?.TransitionWidth
            ?? (ToonDefaults.TransitionWidth * ((context.Treatment ?? defaultRoleTreatment)?.TransitionWidthScale ?? 0.6f));
        float threshold = context.CustomToonResponse?.Threshold ?? ToonDefaults.Threshold;
        float shadowValueLinear = SrgbToLinearScalarV2(shading.ShadowValue);
        float effectiveSaturation = shading.Saturation * (treatment?.Saturation ?? 1f);
        float packedRim = (MathF.Round(Math.Clamp(shading.RimStrength, 0f, 1f) * 4095f) * 4096f)
            + MathF.Round(Math.Clamp(shading.RimEdge, 0f, 1f) * 4095f);

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(shading.ShadowStrength, shadowValueLinear, shading.ShadowHue, shading.WarmStrength))
            .Write(new Vector4(effectiveSaturation, shading.Contrast, shading.Brightness, transitionWidth))
            .Write(new Vector4(SrgbToLinearV2(shading.ShadowTint), threshold))
            .Write(new Vector4(SrgbToLinearV2(shading.WarmColor), packedRim))
            .Write(new Vector4(
                treatment?.ValueContrast ?? 0f,
                treatment?.ShadeGamma ?? 1f,
                treatment?.HairHighlightStrength ?? 0f,
                treatment?.HairHighlightWidth ?? 0.12f))
            .ToArray();

        bool allowDepthRim = (globalOverride?.RimStrength ?? context.StylizedShading?.RimStrength ?? 1f) > 1e-4f;
        return new StyleV2DrawData(
            ShaderModuleId: EndfieldShaders.DefaultModuleId,
            SurfaceContract: BuildV2SurfaceContract(role, isFaceSdf: false, customRimStrength: 0f, allowDepthRim: allowDepthRim),
            ConstantBufferData: cb);
    }

    private static StyleV2DrawData BuildV2FaceSdfDrawData(StyleDrawContext context, ParsedFaceSdf face, StyleV2SemanticRole fallbackRole)
    {
        if (context.FaceEyeDefaults is { FaceNormalShadeStrength: 0f })
            return BuildV2DefaultDrawData(context, fallbackRole);

        int primaryComposed = ResolveComposedTextureIndex(context, face.PrimarySlot);
        int secondaryComposed = ResolveComposedTextureIndex(context, face.SecondarySlot);
        var (forward, right) = ResolveFaceBasis(context, face.BoneBinding);

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(forward, 0f))
            .Write(new Vector4(right, 0f))
            .Write(new Vector4(face.Transition, face.Offset, 1f, 0f))
            .ToArray();

        return new StyleV2DrawData(
            ShaderModuleId: EndfieldShaders.FaceSdfModuleId,
            SurfaceContract: BuildV2SurfaceContract(StyleV2SemanticRole.Face, isFaceSdf: true, customRimStrength: 0f),
            ConstantBufferData: cb,
            TextureBindings:
            [
                new StyleTextureBinding(0, primaryComposed, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureBinding(1, secondaryComposed, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
            ]);
    }

    private static StyleV2DrawData BuildV2ComposableDrawData(
        StyleDrawContext context,
        ParsedEndfieldBindings parsed,
        StyleV2SemanticRole role,
        bool hasHair,
        bool hasRim,
        bool hasMatcap,
        bool hasPalette,
        bool hasBaseImage)
    {
        string moduleId = EndfieldShaders.ResolveModuleId(hasHair, hasRim, hasMatcap, hasPalette, hasBaseImage);
        var textures = new List<StyleTextureBinding>(8);

        int AllocSlot(int composedIndex, StyleTextureEncoding encoding, bool allowDiffuseAlias = false)
        {
            if (composedIndex < 0)
                return -1;
            if (allowDiffuseAlias && composedIndex == context.BaseTextureIndex && encoding == StyleTextureEncoding.SrgbColor)
                return 8;
            for (int i = 0; i < textures.Count; i++)
            {
                if (textures[i].SceneTextureIndex == composedIndex && textures[i].Encoding == encoding)
                    return textures[i].SlotIndex;
            }
            if (textures.Count < 8)
            {
                int slot = textures.Count;
                textures.Add(new StyleTextureBinding(slot, composedIndex, Encoding: encoding, MipRule: StyleTextureMipRule.PointNoMip));
                return slot;
            }
            if (composedIndex == context.BaseTextureIndex)
                return 8;
            return -1;
        }

        int hairGreenSlot = -1;
        int matcapNormalSlot = -1, matcapPSlot = -1, matcapColorSlot = -1;
        int paletteEmissionSlot = -1, paletteReceivedSlot = -1;
        int baseImageColorSlot = -1, baseImageDetailSlot = -1, baseImageShadowSlot = -1;

        var blocks = new Vector4[25];
        float transitionWidth = ToonDefaults.TransitionWidth * (context.Treatment?.TransitionWidthScale ?? 0.6f);

        if (hasHair)
        {
            var h = parsed.Hair!;
            hairGreenSlot = AllocSlot(ResolveComposedTextureIndex(context, h.TextureSlot), StyleTextureEncoding.Linear);
            blocks[3] = new Vector4(SrgbToLinearV2(h.PaletteColor), h.Brightness);
        }

        float customRimStrength = 0f;
        if (hasRim)
        {
            var r = parsed.Rim!;
            customRimStrength = r.EdgeStrength;
            blocks[4] = new Vector4(SrgbToLinearV2(r.BaseColor), r.RangeStrength);
            blocks[5] = new Vector4(SrgbToLinearV2(r.RimColor), r.RadialStrength);
            blocks[6] = new Vector4(r.EdgeSize, r.EdgeStrength, r.DirectionRadians, 0f);
        }

        if (hasMatcap)
        {
            var m = parsed.Matcap!;
            var hr = parsed.HighlightRange;
            var lightCtrl = m.LightControlDirection is { } dir && float.IsFinite(dir.X) && float.IsFinite(dir.Y) && float.IsFinite(dir.Z) && dir.LengthSquared() > 1e-12f
                ? Vector3.Normalize(dir)
                : Vector3.UnitZ;
            var matcapEncoding = ParseColorEncoding(m.MatcapEncoding, out bool matcapIsBgr);

            matcapNormalSlot = AllocSlot(ResolveComposedTextureIndex(context, m.NormalSlot), StyleTextureEncoding.Linear);
            matcapPSlot = AllocSlot(ResolveComposedTextureIndex(context, m.PSlot), StyleTextureEncoding.Linear);
            matcapColorSlot = AllocSlot(ResolveComposedTextureIndex(context, m.MatcapSlot), matcapEncoding);

            blocks[7] = new Vector4(SrgbToLinearV2(m.BaseColor), m.BaselineStrength);
            blocks[8] = new Vector4(SrgbToLinearV2(m.HighlightColor), m.NormalStrength);
            blocks[9] = new Vector4(m.RotationRadians, m.HighlightCoefficient, m.ShadowHardness, m.CoupleEndfieldPalette ? 1f : 0f);
            blocks[10] = new Vector4(lightCtrl, 0f);
            blocks[11] = hr is not null
                ? new Vector4(1f, hr.OverallBrightness, hr.HighlightBrightness, hr.DirectionalShadowNormalStrength)
                : Vector4.Zero;
            blocks[12] = hr is not null
                ? new Vector4(hr.DirectionalShadowWorldDirection, hr.DirectionalShadowWidth)
                : Vector4.Zero;
            blocks[13] = new Vector4(matcapIsBgr ? 1f : 0f, m.UvChannel, 0f, 0f);
        }

        if (hasPalette)
        {
            var p = parsed.Palette!;
            float emissionMode = InputModeCode(p.EmissionInputMode);
            float receivedMode = InputModeCode(p.ReceivedLightInputMode);
            var primaryRadiance = string.Equals(p.ReceivedLightInputMode, "RendererDiffuse", StringComparison.Ordinal)
                ? SrgbToLinearV2(context.PrimaryLightColor)
                : Vector3.Zero;

            if (p.ConsumesEmissionTexture && p.EmissionSlot is { } emSlot)
                paletteEmissionSlot = AllocSlot(ResolveComposedTextureIndex(context, emSlot), StyleTextureEncoding.Linear);
            if (p.ConsumesReceivedLightTexture && p.ReceivedLightSlot is { } rlSlot)
                paletteReceivedSlot = AllocSlot(ResolveComposedTextureIndex(context, rlSlot), StyleTextureEncoding.Linear);

            blocks[14] = new Vector4(p.EmissionStrength, p.UniformEmissionBlue, p.Density, emissionMode);
            blocks[15] = new Vector4(p.ReceivedLightLinearRgb, p.LightInfluence);
            blocks[16] = new Vector4(receivedMode, primaryRadiance.X, primaryRadiance.Y, primaryRadiance.Z);
        }

        if (hasBaseImage)
        {
            var b = parsed.BaseImage!;
            var baseEncoding = ParseColorEncoding(b.BaseEncoding, out bool baseIsBgr);

            if (b.ConsumesBaseTexture && b.BaseSlot is { } baseSlot)
                baseImageColorSlot = AllocSlot(ResolveComposedTextureIndex(context, baseSlot), baseEncoding, allowDiffuseAlias: true);
            if (b.ConsumesDetailTexture && b.DetailSlot is { } detailSlot)
                baseImageDetailSlot = AllocSlot(ResolveComposedTextureIndex(context, detailSlot), StyleTextureEncoding.Linear);
            if (b.ConsumesShadowTexture && b.ShadowSlot is { } shadowSlot)
                baseImageShadowSlot = AllocSlot(ResolveComposedTextureIndex(context, shadowSlot), StyleTextureEncoding.Linear);

            blocks[17] = new Vector4(b.BaseImageLinearRgb, b.Contrast);
            blocks[18] = new Vector4(SrgbToLinearV2(b.ModelColor), b.ShadowFactor);
            blocks[19] = new Vector4(SrgbToLinearV2(b.ShadowColor), b.WarmTint);
            blocks[20] = new Vector4(b.ColorMultiplier, b.Saturation);
            blocks[21] = new Vector4(b.DetailBlue, b.ShadowStrength, InputModeCode(b.BaseInputMode), InputModeCode(b.DetailInputMode));
            blocks[22] = new Vector4(InputModeCode(b.ShadowInputMode), baseIsBgr ? 1f : 0f, 0f, 0f);
            blocks[23] = new Vector4(b.DirectionalShadowWorldDirection ?? Vector3.UnitZ, b.DirectionalShadowWidth ?? 0.3f);
            blocks[24] = new Vector4(b.HasFacingBase ? 1f : 0f, b.FacingBaseBlend, b.HasDirectionalShadow ? 1f : 0f, b.DirectionalShadowNormalStrength ?? 2f);
        }

        blocks[0] = new Vector4(hairGreenSlot, matcapNormalSlot, matcapPSlot, matcapColorSlot);
        blocks[1] = new Vector4(paletteEmissionSlot, paletteReceivedSlot, baseImageColorSlot, baseImageDetailSlot);
        blocks[2] = new Vector4(baseImageShadowSlot, transitionWidth, ToonDefaults.Threshold, 0f);

        var cb = new StyleConstantBufferBuilder();
        for (int i = 0; i < blocks.Length; i++)
            cb.Write(blocks[i]);

        return new StyleV2DrawData(
            ShaderModuleId: moduleId,
            SurfaceContract: BuildV2SurfaceContract(hasHair && !hasMatcap ? StyleV2SemanticRole.Hair : role, isFaceSdf: false, customRimStrength: customRimStrength),
            ConstantBufferData: cb.ToArray(),
            TextureBindings: textures.Count > 0 ? textures : null);
    }

    private static StyleV2SemanticRole ResolveEffectiveV2Role(StyleDrawContext context, StyleV2SemanticRole analyzerRole)
    {
        if (analyzerRole == StyleV2SemanticRole.Stage)
            return StyleV2SemanticRole.Stage;
        return context.ResolvedRole switch
        {
            StyleMaterialRole.Face => analyzerRole is StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash ? analyzerRole : StyleV2SemanticRole.Face,
            StyleMaterialRole.Eye => analyzerRole is StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash ? analyzerRole : StyleV2SemanticRole.Eye,
            StyleMaterialRole.Hair => StyleV2SemanticRole.Hair,
            _ => analyzerRole,
        };
    }

    private static StyleV2MaterialSurfaceContract BuildV2SurfaceContract(
        StyleV2SemanticRole role, bool isFaceSdf, float customRimStrength, bool allowDepthRim = true)
    {
        bool isFace = role == StyleV2SemanticRole.Face;
        bool isEye = role == StyleV2SemanticRole.Eye;
        bool isBrowOrLash = role is StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash;
        bool isEyeDetail = isEye || isBrowOrLash;
        bool isHair = role == StyleV2SemanticRole.Hair;
        bool isStage = role == StyleV2SemanticRole.Stage;
        bool isTranslucent = role == StyleV2SemanticRole.Translucent;

        float hairReceive = isFace ? 1f : 0f;
        float sphereBlend = isFace && !isFaceSdf ? 0.94f : 0f;
        float rimWeight = (!allowDepthRim || isEyeDetail || isStage || isTranslucent)
            ? 0f
            : (isFace ? 0.40f : Math.Clamp(1.0f - Math.Clamp(customRimStrength, 0f, 0.85f), 0f, 1f));
        float ssaoWeight = (isFace || isEyeDetail) ? 0f : (isHair || role == StyleV2SemanticRole.Skin ? 0.55f : (isStage ? 1f : 0.75f));
        float reactive = isTranslucent ? 0.80f : (isEyeDetail ? 0.65f : (isHair ? 0.35f : 0.20f));

        return new StyleV2MaterialSurfaceContract(
            SemanticRole: role,
            AmbientFeedbackStrength: 1f,
            HairOnFaceShadowReceiveStrength: hairReceive,
            SphereNormalBlendStrength: sphereBlend,
            RimMaskWeight: rimWeight,
            SsaoMaskWeight: ssaoWeight,
            ReactiveMaskWeight: reactive,
            EnableEyeOverHairStencil: isBrowOrLash,
            UseSmoothNormalOutline: true,
            EnableCharacterMipmaps: true,
            MipBias: -0.5f);
    }

    private static float SrgbToLinearScalarV2(float c)
    {
        float v = Math.Clamp(c, 0f, 1f);
        return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    }

    private static Vector3 SrgbToLinearV2(Vector3 srgb)
        => new(SrgbToLinearScalarV2(srgb.X), SrgbToLinearScalarV2(srgb.Y), SrgbToLinearScalarV2(srgb.Z));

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
