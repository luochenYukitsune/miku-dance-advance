// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Plugins.Contracts;

namespace Mda.ShowcasePlugin;

internal sealed class ShowcasePostProcessProvider : IPostProcessEffectProvider
{
    private static readonly IPostProcessEffectDefinition[] Effects = [new ShowcaseWarmVignetteEffect()];
    public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => Effects;
}

internal sealed class ShowcaseWarmVignetteEffect : IPostProcessEffectDefinition
{
    public const string CanonicalEffectId = "api2-showcase-warm-vignette";
    public const string TintColorKey = "tintColor";
    public const string TintStrengthKey = "tintStrength";
    public const string VignetteStrengthKey = "vignetteStrength";

    private static readonly Vector3 DefaultTint = new(1.0f, 0.90f, 0.78f);

    private static readonly IReadOnlyList<StyleParameterDescriptor> ParameterList =
    [
        new(
            Key: TintColorKey,
            DisplayName: LocalizedText.From("Warm Tint", zhCn: "暖色色调", en: "Warm Tint", ja: "暖色ティント"),
            Kind: StyleParameterKind.Color3,
            DefaultVector: [DefaultTint.X, DefaultTint.Y, DefaultTint.Z]),
        new(
            Key: TintStrengthKey,
            DisplayName: LocalizedText.From("Tint Strength", zhCn: "染色强度", en: "Tint Strength", ja: "ティント強度"),
            Kind: StyleParameterKind.Float,
            DefaultNumber: 0.22,
            MinNumber: 0.0,
            MaxNumber: 1.0,
            Step: 0.02),
        new(
            Key: VignetteStrengthKey,
            DisplayName: LocalizedText.From("Vignette Strength", zhCn: "暗角强度", en: "Vignette Strength", ja: "ビネット強度"),
            Kind: StyleParameterKind.Float,
            DefaultNumber: 0.25,
            MinNumber: 0.0,
            MaxNumber: 1.0,
            Step: 0.02)
    ];

    private const string PassTintHlsl = """
        cbuffer ShowcasePostProcessConstants : register(b0, space2) {
            float4 TintAndStrength;
            float4 VignetteParams;
        };

        float4 PSMain(MdaPostProcessVSOut input) : SV_Target {
            float4 scene = MdaSampleSceneColor(input.Uv);
            float3 tinted = scene.rgb * TintAndStrength.rgb;
            float3 outRgb = lerp(scene.rgb, tinted, saturate(TintAndStrength.w));
            return float4(max(outRgb, 0.0), scene.a);
        }
        """;

    private const string PassVignetteHlsl = """
        cbuffer ShowcasePostProcessConstants : register(b0, space2) {
            float4 TintAndStrength;
            float4 VignetteParams;
        };

        float4 PSMain(MdaPostProcessVSOut input) : SV_Target {
            float4 prev = MdaSamplePrevPassColor(input.Uv);
            float2 centered = input.Uv - float2(0.5, 0.5);
            float dist = length(centered) * 1.41421356;
            float falloff = smoothstep(0.35, 1.0, dist);
            float factor = 1.0 - saturate(VignetteParams.x) * falloff * 0.65;
            return float4(max(prev.rgb * factor, 0.0), prev.a);
        }
        """;

    private static readonly IReadOnlyList<PostProcessSubPassDefinition> SubPasses =
    [
        new("pass-tint", PassTintHlsl),
        new("pass-vignette", PassVignetteHlsl)
    ];

    public string EffectId => CanonicalEffectId;
    public LocalizedText DisplayName { get; } = LocalizedText.From(
        "Showcase Warm Vignette",
        zhCn: "展示暖色暗角",
        en: "Showcase Warm Vignette",
        ja: "ショーケース暖色ビネット");
    public LocalizedText Description { get; } = LocalizedText.From(
        "Two-pass AfterToneCurve post-process applying a warm tint and radial vignette via space2.",
        zhCn: "基于 space2 ABI 的双 Pass 色调映射后处理（暖色染色 + 径向暗角）。",
        en: "Two-pass AfterToneCurve post-process applying a warm tint and radial vignette via space2.",
        ja: "space2 ABI を用いた 2 パス AfterToneCurve ポストプロセス（暖色ティント＋放射ビネット）。");
    public string Author => "MDA";
    public Version Version { get; } = new(1, 0, 0);
    public PostProcessHookPoint HookPoint => PostProcessHookPoint.AfterToneCurve;
    public bool NeedsSceneDepth => false;
    public IReadOnlyList<StyleParameterDescriptor> Parameters => ParameterList;

    public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() => SubPasses;

    public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        float tintStrength = ReadFloat(context.Parameters, TintStrengthKey, 0.22f, 0f, 1f);
        float vignetteStrength = ReadFloat(context.Parameters, VignetteStrengthKey, 0.25f, 0f, 1f);
        Vector3 tintColor = ReadVec3(context.Parameters, TintColorKey, DefaultTint);

        byte[] cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(tintColor, tintStrength))
            .Write(new Vector4(vignetteStrength, 0f, 0f, 0f))
            .PadTo16()
            .ToArray();

        return new PostProcessRenderData(
        [
            new PostProcessSubPassDrawData("pass-tint", ConstantBufferData: cb),
            new PostProcessSubPassDrawData("pass-vignette", ConstantBufferData: cb)
        ]);
    }

    private static float ReadFloat(StyleMaterialBindingData? data, string key, float fallback, float min, float max)
    {
        if (data?.NumberValues is not null && data.NumberValues.TryGetValue(key, out double v) && double.IsFinite(v))
            return Math.Clamp((float)v, min, max);
        return fallback;
    }

    private static Vector3 ReadVec3(StyleMaterialBindingData? data, string key, Vector3 fallback)
    {
        if (data?.VectorValues is null || !data.VectorValues.TryGetValue(key, out float[]? vec) || vec.Length < 3)
            return fallback;
        return new Vector3(
            float.IsFinite(vec[0]) ? Math.Clamp(vec[0], 0f, 2f) : fallback.X,
            float.IsFinite(vec[1]) ? Math.Clamp(vec[1], 0f, 2f) : fallback.Y,
            float.IsFinite(vec[2]) ? Math.Clamp(vec[2], 0f, 2f) : fallback.Z);
    }
}

internal sealed class ShowcaseSkyEnvironmentProvider : ISkyEnvironmentProvider
{
    private static readonly ISkyEnvironmentDefinition[] Environments = [new ShowcaseStudioSkyDefinition()];
    public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => Environments;
}

internal sealed class ShowcaseStudioSkyDefinition : ISkyEnvironmentDefinition
{
    public const string CanonicalEnvironmentId = "api2-showcase-studio-sky";
    public const string ZenithColorKey = "zenithColor";
    public const string HorizonColorKey = "horizonColor";
    public const string SunGlowKey = "sunGlow";

    private static readonly Vector3 DefaultZenith = new(0.24f, 0.42f, 0.72f);
    private static readonly Vector3 DefaultHorizon = new(0.78f, 0.84f, 0.92f);

    private static readonly IReadOnlyList<StyleParameterDescriptor> ParameterList =
    [
        new(
            Key: ZenithColorKey,
            DisplayName: LocalizedText.From("Zenith Color", zhCn: "天顶颜色", en: "Zenith Color", ja: "天頂カラー"),
            Kind: StyleParameterKind.Color3,
            DefaultVector: [DefaultZenith.X, DefaultZenith.Y, DefaultZenith.Z]),
        new(
            Key: HorizonColorKey,
            DisplayName: LocalizedText.From("Horizon Color", zhCn: "地平线颜色", en: "Horizon Color", ja: "地平線カラー"),
            Kind: StyleParameterKind.Color3,
            DefaultVector: [DefaultHorizon.X, DefaultHorizon.Y, DefaultHorizon.Z]),
        new(
            Key: SunGlowKey,
            DisplayName: LocalizedText.From("Sun Glow", zhCn: "太阳辉光", en: "Sun Glow", ja: "太陽グロー"),
            Kind: StyleParameterKind.Float,
            DefaultNumber: 0.35,
            MinNumber: 0.0,
            MaxNumber: 2.0,
            Step: 0.05)
    ];

    private const string ProceduralHlsl = """
        cbuffer ShowcaseSkyConstants : register(b0, space2) {
            float4 ZenithAndGlow;
            float4 HorizonAndPad;
        };

        float3 MdaSampleProceduralSky(float3 dir) {
            float3 d = normalize(dir);
            float up = saturate(d.y * 0.5 + 0.5);
            float3 baseSky = lerp(HorizonAndPad.rgb, ZenithAndGlow.rgb, pow(up, 0.65));
            float3 sunDir = normalize(-MdaPrimaryLightDirection.xyz);
            float sunDot = saturate(dot(d, sunDir));
            float sunLobe = pow(sunDot, 24.0) * max(ZenithAndGlow.w, 0.0);
            return max(baseSky + MdaPrimaryLightColor.rgb * sunLobe, 0.0);
        }
        """;

    public string EnvironmentId => CanonicalEnvironmentId;
    public LocalizedText DisplayName { get; } = LocalizedText.From(
        "Showcase Studio Sky",
        zhCn: "展示程序化棚拍天空",
        en: "Showcase Studio Sky",
        ja: "ショーケース・スタジオ空");
    public LocalizedText Description { get; } = LocalizedText.From(
        "Opt-in procedural gradient sky with primary light sun lobe.",
        zhCn: "可选程序化渐变天空预设，带主光源太阳方向辉光。",
        en: "Opt-in procedural gradient sky with primary light sun lobe.",
        ja: "主光源方向の太陽グローを備えた選択式プロシージャル空プリセットです。");
    public string Author => "MDA";
    public Version Version { get; } = new(1, 0, 0);
    public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
    public IReadOnlyList<StyleParameterDescriptor> Parameters => ParameterList;

    public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Vector3 zenith = ReadVec3(context.Parameters, ZenithColorKey, DefaultZenith);
        Vector3 horizon = ReadVec3(context.Parameters, HorizonColorKey, DefaultHorizon);
        float glow = 0.35f;
        if (context.Parameters?.NumberValues is not null
            && context.Parameters.NumberValues.TryGetValue(SunGlowKey, out double v)
            && double.IsFinite(v))
        {
            glow = Math.Clamp((float)v, 0f, 2f);
        }

        byte[] cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(zenith, glow))
            .Write(new Vector4(horizon, 0f))
            .PadTo16()
            .ToArray();

        return new SkyEnvironmentBuildResult(
            SourceKind: SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: ProceduralHlsl,
            ConstantBufferData: cb,
            Intensity: 1.0f,
            RotationRadians: 0f,
            AllowCharacterDiffuseAmbient: false);
    }

    private static Vector3 ReadVec3(StyleMaterialBindingData? data, string key, Vector3 fallback)
    {
        if (data?.VectorValues is null || !data.VectorValues.TryGetValue(key, out float[]? vec) || vec.Length < 3)
            return fallback;
        return new Vector3(
            float.IsFinite(vec[0]) ? Math.Clamp(vec[0], 0f, 4f) : fallback.X,
            float.IsFinite(vec[1]) ? Math.Clamp(vec[1], 0f, 4f) : fallback.Y,
            float.IsFinite(vec[2]) ? Math.Clamp(vec[2], 0f, 4f) : fallback.Z);
    }
}
