// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.Endfield;

public sealed partial class EndfieldStyleDefinition
{
    public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
        if (active.Count == 0)
        {
            var stylizedOverride = ResolveGlobalStylizedOverride(context, StylizedDefaults);
            return stylizedOverride is null
                ? null
                : new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: stylizedOverride);
        }

        if (!TryParseBindings(active, out var parsed, out _))
            return new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context, StylizedDefaults));

        if (parsed.FaceSdf is { } face)
            return BuildFaceSdfDrawData(context, face);

        bool hasHair = parsed.Hair is not null;
        bool hasRim = parsed.Rim is { EdgeStrength: not 0f };
        bool hasMatcap = parsed.Matcap is not null;
        bool hasPalette = hasMatcap && parsed.Palette is not null;
        bool hasBaseImage = hasPalette && parsed.BaseImage is not null;

        if (!hasHair && !hasRim && !hasMatcap)
            return new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context, StylizedDefaults));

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
            return new StyleDrawData(EndfieldShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context, StylizedDefaults));

        int primaryComposed = ResolveComposedTextureIndex(context, face.PrimarySlot);
        int secondaryComposed = ResolveComposedTextureIndex(context, face.SecondarySlot);
        var (forward, right) = ResolveFaceBasisOrDefault(context, face.BoneBinding);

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
                PointTexture(0, primaryComposed),
                PointTexture(1, secondaryComposed)
            ]);
    }

    private static float InputModeCode(string mode) => mode switch
    {
        "Texture" => 1f,
        "RendererDiffuse" => 2f,
        _ => 0f
    };

    public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
    {
        ArgumentNullException.ThrowIfNull(context);
        var effectiveRole = ResolveEffectiveV2Role(context, semanticRole);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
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

    private static StyleV2DrawData BuildV2DefaultDrawData(StyleDrawContext context, StyleV2SemanticRole role)
    {
        var inputs = ResolveV2DefaultInputs(
            context, StylizedDefaults, RoleTreatments, ToonDefaults, fallbackTransitionWidthScale: 0.6f);
        float effectiveSaturation = inputs.Shading.Saturation * (inputs.Treatment?.Saturation ?? 1f);
        float packedRim = (MathF.Round(Math.Clamp(inputs.Shading.RimStrength, 0f, 1f) * 4095f) * 4096f)
            + MathF.Round(Math.Clamp(inputs.Shading.RimEdge, 0f, 1f) * 4095f);

        var cb = PackV2DefaultConstantBuffer(
            inputs.Shading,
            inputs.Treatment,
            effectiveSaturation,
            inputs.Shading.Contrast,
            inputs.TransitionWidth,
            inputs.Threshold,
            slot3W: packedRim,
            valueContrast: inputs.Treatment?.ValueContrast ?? 0f,
            fallbackHairHighlightWidth: 0.12f);

        bool allowDepthRim = (inputs.GlobalOverride?.RimStrength ?? context.StylizedShading?.RimStrength ?? 1f) > 1e-4f;
        return new StyleV2DrawData(
            ShaderModuleId: EndfieldShaders.DefaultModuleId,
            SurfaceContract: BuildEndfieldV2SurfaceContract(role, isFaceSdf: false, customRimStrength: 0f, allowDepthRim: allowDepthRim),
            ConstantBufferData: cb) { StylizedShadingOverride = inputs.GlobalOverride };
    }

    private static StyleV2DrawData BuildV2FaceSdfDrawData(StyleDrawContext context, ParsedFaceSdf face, StyleV2SemanticRole fallbackRole)
    {
        if (context.FaceEyeDefaults is { FaceNormalShadeStrength: 0f })
            return BuildV2DefaultDrawData(context, fallbackRole);

        int primaryComposed = ResolveComposedTextureIndex(context, face.PrimarySlot);
        int secondaryComposed = ResolveComposedTextureIndex(context, face.SecondarySlot);
        var (forward, right) = ResolveFaceBasisOrDefault(context, face.BoneBinding);

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(forward, 0f))
            .Write(new Vector4(right, 0f))
            .Write(new Vector4(face.Transition, face.Offset, 1f, 0f))
            .ToArray();

        return new StyleV2DrawData(
            ShaderModuleId: EndfieldShaders.FaceSdfModuleId,
            SurfaceContract: BuildEndfieldV2SurfaceContract(StyleV2SemanticRole.Face, isFaceSdf: true, customRimStrength: 0f),
            ConstantBufferData: cb,
            TextureBindings:
            [
                PointTexture(0, primaryComposed),
                PointTexture(1, secondaryComposed),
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
            SurfaceContract: BuildEndfieldV2SurfaceContract(hasHair && !hasMatcap ? StyleV2SemanticRole.Hair : role, isFaceSdf: false, customRimStrength: customRimStrength),
            ConstantBufferData: cb.ToArray(),
            TextureBindings: textures.Count > 0 ? textures : null);
    }

    private static StyleV2MaterialSurfaceContract BuildEndfieldV2SurfaceContract(
        StyleV2SemanticRole role, bool isFaceSdf, float customRimStrength, bool allowDepthRim = true)
        => BuildV2SurfaceContract(role, isFaceSdf, customRimStrength, faceRimWeight: 0.40f, baseRimWeight: 1.0f, maxCustomRimDeduction: 0.85f, allowDepthRim: allowDepthRim);
}
