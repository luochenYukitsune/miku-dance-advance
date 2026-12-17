// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json.Nodes;
using Yukiori.Core;
using Xunit;

namespace Yukiori.ViewOutput.Tests;

public sealed class ViewQualityPresetsAndCompatibilityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(512)]
    [InlineData(1024)]
    [InlineData(2048)]
    [InlineData(4096)]
    public void ViewShadowOptionsAcceptsSupportedResolutionsAndSampling(int resolution)
    {
        new ViewShadowOptions(resolution, OriginalTextureSampling.LinearClamp).Validate();
        new ViewShadowOptions(resolution, OriginalTextureSampling.PointClamp).Validate();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(256)]
    [InlineData(3000)]
    [InlineData(8192)]
    public void ViewShadowOptionsRejectsUnsupportedResolutions(int resolution)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ViewShadowOptions(resolution).Validate());
    }

    [Fact]
    public void ViewShadowOptionsRejectsWrapSampling()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ViewShadowOptions(2048, OriginalTextureSampling.LinearWrap).Validate());
    }

    [Fact]
    public void RenderScaleMutualExclusionAndRangesAreEnforced()
    {
        new ViewQualityOptions { RenderScale = 0.5f }.Validate();
        new ViewQualityOptions { RenderScale = 1.5f }.Validate();
        new ViewQualityOptions { PreviewOutlineWidthScale = 0f }.Validate();
        new ViewQualityOptions { PreviewOutlineWidthScale = 4f }.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => new ViewQualityOptions { RenderScale = 0.49f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ViewQualityOptions { RenderScale = 1.51f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ViewQualityOptions { RenderScale = float.NaN }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ViewQualityOptions { PreviewOutlineWidthScale = -0.1f }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ViewQualityOptions { PreviewOutlineWidthScale = 4.1f }.Validate());

        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Upscaling: new() { Mode = ViewUpscalingMode.Fsr1 }) { RenderScale = 0.8f }.Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Fsr }) { RenderScale = 0.8f }.Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            SpatialSamples: 2) { RenderScale = 1.25f }.Validate());
    }

    [Fact]
    public void CompatibilityEvaluatorReportsAllConflictsWithLocalizationKeys()
    {
        var conflicted = new ViewQualityOptions(
            Gi: new RayGiOptions(
                Mode: LightingMode.SoftwareRayTracing,
                MaxRayDistance: 10f,
                RayEpsilon: 1f,
                OcclusionStrength: 0.5f,
                OcclusionRadius: 0.5f,
                Composition: RayGiComposition.Additive,
                Denoiser: RayGiDenoiser.Spatial)
            {
                ToonResponse = RayGiToonResponse.PreservePaletteBands
            },
            Antialiasing: FrameAntialiasing.Smaa1X,
            SpatialSamples: 2,
            TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Fsr })
        {
            RenderScale = 1.2f,
            Shadow = new ViewShadowOptions(123, OriginalTextureSampling.LinearWrap),
            PreviewOutlineWidthScale = 5f
        };

        var report = ViewQualityCompatibility.Evaluate(conflicted);
        Assert.False(report.IsValid);
        var codes = report.Issues.Select(i => i.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("ShadowResolution", codes);
        Assert.Contains("ShadowSampling", codes);
        Assert.Contains("OutlineScaleRange", codes);
        Assert.Contains("TemporalWithSpatial", codes);
        Assert.Contains("RenderScaleWithUpscaling", codes);
        Assert.Contains("RenderScaleWithSsaa", codes);
        Assert.Contains("GiToonResponseRequiresPalette", codes);
        Assert.Contains("GiDenoiserRequiresPalette", codes);
        Assert.Contains("GiOcclusionRadius", codes);
        Assert.All(report.Issues, issue => Assert.StartsWith("Mda.Text.Preview.Conflict.", issue.LocalizationKey, StringComparison.Ordinal));
    }

    [Fact]
    public void CompatibilityEvaluatorCoversPr2AndPr3Conflicts()
    {
        var pr2Conflict = new ViewQualityOptions(
            Gi: new RayGiOptions(LightingMode.SoftwareRayTracing, OcclusionStrength: 0.4f),
            Antialiasing: FrameAntialiasing.Taa,
            SpatialSamples: 2,
            Upscaling: new ViewUpscalingOptions { Mode = ViewUpscalingMode.Fsr1 })
        {
            AnisotropicFiltering = 3,
            ShadowFilter = (ShadowFilterMode)99,
            ShadowSoftness = 5.0f,
            Sharpening = new ViewSharpeningOptions(true, 3.0f),
            ScreenSpaceAo = new ScreenSpaceAoOptions(true, 0.5f, 1.5f, 8)
        };
        var pr2Report = ViewQualityCompatibility.Evaluate(pr2Conflict);
        var pr2Codes = pr2Report.Issues.Select(i => i.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("AnisotropicFiltering", pr2Codes);
        Assert.Contains("ShadowFilter", pr2Codes);
        Assert.Contains("ShadowSoftness", pr2Codes);
        Assert.Contains("SharpeningRange", pr2Codes);
        Assert.Contains("TaaConflict", pr2Codes);
        Assert.Contains("SsaoWithRayGiOcclusion", pr2Codes);

        var msaaConflict = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Msaa4X,
            SpatialSamples: 4);
        Assert.Contains("MsaaConflict", ViewQualityCompatibility.Evaluate(msaaConflict).Issues.Select(i => i.Code));

        var ptConflict = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Fxaa,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(SamplesPerFrame: 0, MaxBounces: 12, FireflyClamp: 2000f));
        var ptCodes = ViewQualityCompatibility.Evaluate(ptConflict).Issues.Select(i => i.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("PathTracingRange", ptCodes);
        Assert.Contains("PathTracingExcludesRasterAaAndUpscaling", ptCodes);
    }

    [Fact]
    public void BuiltInPresetsMatchSpecAndAlwaysDisableDiffusion()
    {
        foreach (var kind in Enum.GetValues<BuiltInPreviewPresetKind>())
        {
            var preset = ViewQualityPresets.Create(kind);
            preset.Validate();
            Assert.False(preset.EffectiveDiffusion.Enabled);
            Assert.True(preset.AdaptiveVramSampling);
            Assert.Equal(1f, preset.RenderScale);
            Assert.True(preset.PreviewOutlineEnabled);
            Assert.Equal(1f, preset.PreviewOutlineWidthScale);
            Assert.True(ViewQualityPresets.TryMatchBuiltIn(preset, out var matched));
            Assert.Equal(kind, matched);
        }

        var perf = ViewQualityPresets.Create(BuiltInPreviewPresetKind.Performance);
        Assert.Equal(RenderPipelineMode.ModernV2, perf.PipelineMode);
        Assert.Equal(LightingMode.Legacy, perf.EffectiveGi.Mode);
        Assert.Equal(FrameAntialiasing.Fxaa, perf.Antialiasing);
        Assert.Equal(SmaaQuality.Low, perf.SmaaQuality);
        Assert.Equal(4, perf.EffectiveAnisotropicFiltering);
        Assert.Equal(1024, perf.EffectiveShadow.Resolution);
        Assert.Equal(ShadowFilterMode.Linear, perf.ShadowFilter);
        Assert.False(perf.EffectiveModernV2.ContactShadow);
        Assert.False(perf.UseEnvironmentMipmaps);

        var balanced = ViewQualityPresets.Create(BuiltInPreviewPresetKind.Balanced);
        Assert.Equal(RenderPipelineMode.ModernV2, balanced.PipelineMode);
        Assert.Equal(FrameAntialiasing.Smaa1X, balanced.Antialiasing);
        Assert.Equal(SmaaQuality.High, balanced.SmaaQuality);
        Assert.Equal(8, balanced.EffectiveAnisotropicFiltering);
        Assert.Equal(2048, balanced.EffectiveShadow.Resolution);
        Assert.Equal(ShadowFilterMode.Linear, balanced.ShadowFilter);
        Assert.Equal(ViewModernV2Options.Default, balanced.EffectiveModernV2);
        Assert.False(balanced.UseEnvironmentMipmaps);

        var high = ViewQualityPresets.Create(BuiltInPreviewPresetKind.High);
        Assert.Equal(RenderPipelineMode.ModernV2, high.PipelineMode);
        Assert.Equal(FrameAntialiasing.Taa, high.Antialiasing);
        Assert.Equal(SmaaQuality.Ultra, high.SmaaQuality);
        Assert.Equal(1, high.SpatialSamples);
        Assert.Equal(16, high.EffectiveAnisotropicFiltering);
        Assert.Equal(4096, high.EffectiveShadow.Resolution);
        Assert.Equal(ShadowFilterMode.PcfSoft, high.ShadowFilter);
        Assert.Equal(1.25f, high.EffectiveShadowSoftness);
        Assert.True(high.UseEnvironmentMipmaps);

        var ultraDxr = ViewQualityPresets.Create(BuiltInPreviewPresetKind.UltraRayTraced, hardwareGiAvailable: true, softwareGiAvailable: true);
        Assert.Equal(RenderPipelineMode.ModernV2, ultraDxr.PipelineMode);
        Assert.Equal(LightingMode.HardwareRayTracing, ultraDxr.EffectiveGi.Mode);
        Assert.True(ultraDxr.EffectiveGi.PreviewAcceleration);
        Assert.Equal(RayGiComposition.ToonPalette, ultraDxr.EffectiveGi.Composition);
        Assert.Equal(RayGiToonResponse.PreservePaletteBands, ultraDxr.EffectiveGi.ToonResponse);
        Assert.Equal(RayGiDenoiser.TemporalSpatial, ultraDxr.EffectiveGi.Denoiser);
        Assert.Equal(0.35f, ultraDxr.EffectiveGi.OcclusionStrength);
        Assert.Equal(1.0f, ultraDxr.EffectiveGi.OcclusionRadius);
        Assert.Equal(4096, ultraDxr.EffectiveShadow.Resolution);
        Assert.Equal(ShadowFilterMode.PcfSoft, ultraDxr.ShadowFilter);
        Assert.Equal(16, ultraDxr.EffectiveAnisotropicFiltering);
        Assert.True(ultraDxr.UseEnvironmentMipmaps);

        // Altering PR2/PR3 fields breaks built-in preset matching.
        Assert.False(ViewQualityPresets.TryMatchBuiltIn(balanced with { PipelineMode = RenderPipelineMode.PathTracing, Antialiasing = FrameAntialiasing.Off }, out _));
        Assert.False(ViewQualityPresets.TryMatchBuiltIn(balanced with { ModernV2 = new ViewModernV2Options(ToneMapping: ModernV2ToneMappingMode.AgX) }, out _));
        Assert.False(ViewQualityPresets.TryMatchBuiltIn(balanced with { AnisotropicFiltering = 16 }, out _));
        Assert.False(ViewQualityPresets.TryMatchBuiltIn(balanced with { ScreenSpaceAo = new ScreenSpaceAoOptions(true) }, out _));
        Assert.False(ViewQualityPresets.TryMatchBuiltIn(balanced with { Sharpening = new ViewSharpeningOptions(true, 0.2f) }, out _));
        Assert.False(ViewQualityPresets.TryMatchBuiltIn(high with { ShadowSoftness = 2.0f }, out _));

        var ultraSw = ViewQualityPresets.Create(BuiltInPreviewPresetKind.UltraRayTraced, hardwareGiAvailable: false, softwareGiAvailable: true);
        Assert.Equal(LightingMode.SoftwareRayTracing, ultraSw.EffectiveGi.Mode);
        Assert.True(ViewQualityPresets.TryMatchBuiltIn(ultraSw, out var matchedSw));
        Assert.Equal(BuiltInPreviewPresetKind.UltraRayTraced, matchedSw);

        var ultraLegacy = ViewQualityPresets.Create(BuiltInPreviewPresetKind.UltraRayTraced, hardwareGiAvailable: false, softwareGiAvailable: false);
        Assert.Equal(LightingMode.Legacy, ultraLegacy.EffectiveGi.Mode);
        Assert.True(ViewQualityPresets.TryMatchBuiltIn(ultraLegacy, out var matchedLegacy));
        Assert.Equal(BuiltInPreviewPresetKind.UltraRayTraced, matchedLegacy);

        // Null Shadow (inherit scene) must stay distinct from explicit ViewShadowOptions.Default.
        Assert.False(ViewQualityPresets.AreEquivalent(new ViewQualityOptions(), new ViewQualityOptions { Shadow = ViewShadowOptions.Default }));
    }

    [Fact]
    public void PresetJsonRoundTripsNewFieldsAndKeepsLegacyCompatibility()
    {
        var rich = new ViewQualityOptions(
            Gi: new RayGiOptions(LightingMode.SoftwareRayTracing, 5.5f, 12, 42, 750f, 0.005f,
                null, null, 1.5f, 0.4f, 1.25f, RayGiComposition.ToonPalette, RayGiDenoiser.TemporalSpatial)
            {
                ToonResponse = RayGiToonResponse.PreservePaletteBands,
                PreviewAcceleration = true
            },
            Antialiasing: FrameAntialiasing.Smaa1X,
            SmaaQuality: SmaaQuality.Ultra,
            SpatialSamples: 1,
            SurfaceOrder: SurfaceDrawOrder.Original)
        {
            Shadow = new ViewShadowOptions(512, OriginalTextureSampling.PointClamp),
            UseEnvironmentMipmaps = true,
            AdaptiveVramSampling = false,
            RenderScale = 0.75f,
            PreviewOutlineEnabled = false,
            PreviewOutlineWidthScale = 2.25f
        };

        var def = new ViewOutputPresetDefinition("pr1.rich", "PR1 Rich",
            new(1280, 720, rich), new(1920, 1080, new(30), rich));
        var roundTripped = ViewOutputPresetJson.Deserialize(ViewOutputPresetJson.Serialize(def));
        Assert.Equal(rich, roundTripped.Preview.Quality);
        Assert.Equal(rich, roundTripped.Export.Quality);

        // Strip all PR1 new fields to verify legacy JSON deserialization defaults.
        var root = JsonNode.Parse(ViewOutputPresetJson.Serialize(def))!.AsObject();
        foreach (string key in new[] { "shadow", "useEnvironmentMipmaps", "adaptiveVramSampling",
            "renderScale", "previewOutlineEnabled", "previewOutlineWidthScale" })
        {
            root["preview"]!["quality"]!.AsObject().Remove(key);
            root["export"]!["quality"]!.AsObject().Remove(key);
        }
        var legacy = ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var legacyQuality = legacy.Preview.EffectiveQuality;
        Assert.Null(legacyQuality.Shadow);
        Assert.Equal(2048, legacyQuality.EffectiveShadow.Resolution);
        Assert.Equal(OriginalTextureSampling.LinearClamp, legacyQuality.EffectiveShadow.Sampling);
        Assert.False(legacyQuality.UseEnvironmentMipmaps);
        Assert.True(legacyQuality.AdaptiveVramSampling);
        Assert.Equal(1f, legacyQuality.RenderScale);
        Assert.True(legacyQuality.PreviewOutlineEnabled);
        Assert.Equal(1f, legacyQuality.PreviewOutlineWidthScale);

        // Invalid shadow sampling enum in JSON is rejected.
        var bad = JsonNode.Parse(ViewOutputPresetJson.Serialize(def))!.AsObject();
        bad["preview"]!["quality"]!["shadow"]!["sampling"] = "LinearWrap";
        Assert.Throws<InvalidDataException>(() => ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(bad.ToJsonString())));
    }

    [Fact]
    public void PathTracingIgnoresInvalidLegacyGiOnEvaluateValidateAndApply()
    {
        var staleGiPt = new ViewQualityOptions(
            Gi: new RayGiOptions(
                Mode: LightingMode.SoftwareRayTracing,
                MaxRayDistance: 1f,
                RayEpsilon: 2f,
                OcclusionStrength: 0.5f,
                OcclusionRadius: 0.1f,
                Composition: RayGiComposition.Additive,
                Denoiser: RayGiDenoiser.Spatial)
            {
                ToonResponse = RayGiToonResponse.PreservePaletteBands
            },
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: PathTracingOptions.Default);

        Assert.True(ViewQualityCompatibility.Evaluate(staleGiPt).IsValid);
        staleGiPt.Validate();
        var applied = staleGiPt.ApplyTo(new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false));
        Assert.Equal(RenderPipelineMode.PathTracing, applied.PipelineMode);
        Assert.Equal(RayGiOptions.Off, applied.RayGi);
    }

    [Fact]
    public void PresetsNormalizePreservesNullInheritanceWhileStrippingRuntimeState()
    {
        var inherited = new ViewQualityOptions();
        Assert.False(ViewQualityPresets.AreEquivalent(inherited, inherited with { ScreenSpaceAo = ScreenSpaceAoOptions.Off }));
        Assert.False(ViewQualityPresets.AreEquivalent(inherited, inherited with { AnisotropicFiltering = 1 }));
        Assert.False(ViewQualityPresets.AreEquivalent(inherited, inherited with { ShadowFilter = ShadowFilterMode.Linear }));
        Assert.False(ViewQualityPresets.AreEquivalent(inherited, inherited with { ShadowSoftness = 1f }));
        Assert.False(ViewQualityPresets.AreEquivalent(inherited, inherited with { PathTracing = PathTracingOptions.Default }));

        var ptA = new ViewQualityOptions(
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: PathTracingOptions.Default with
            {
                HistoryGeneration = 1,
                CameraCutKey = 2,
                ResetHistory = true,
                Interactive = true
            });
        var ptB = new ViewQualityOptions(
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: PathTracingOptions.Default);
        Assert.True(ViewQualityPresets.AreEquivalent(ptA, ptB));
    }

    [Fact]
    public void Fsr1RcasWithSharpeningConflictIsReportedAndRejected()
    {
        var conflicted = new ViewQualityOptions(
            PipelineMode: RenderPipelineMode.ModernV2,
            Upscaling: new() { Mode = ViewUpscalingMode.Fsr1, EnableRcas = true })
        {
            Sharpening = new(Enabled: true, Sharpness: 0.25f)
        };

        var report = ViewQualityCompatibility.Evaluate(conflicted);
        Assert.False(report.IsValid);
        var issue = Assert.Single(report.Issues, i => i.Code == "Fsr1RcasWithSharpening");
        Assert.Equal("Mda.Text.Preview.Conflict.Fsr1RcasWithSharpening", issue.LocalizationKey);
        Assert.Throws<NotSupportedException>(() => conflicted.Validate());

        var compatible = conflicted with { Upscaling = new() { Mode = ViewUpscalingMode.Fsr1, EnableRcas = false } };
        var cleanReport = ViewQualityCompatibility.Evaluate(compatible);
        Assert.True(cleanReport.IsValid);
        compatible.Validate();
    }

    [Fact]
    public void PhysicalStageConflict_EvaluatesInheritedSceneQualityAndResolvesMultiConflictExplicitly()
    {
        var inheritScene = new ViewQualityOptions(
            Antialiasing: null,
            SpatialSamples: null,
            Upscaling: ViewUpscalingOptions.Off,
            TemporalUpscaling: ViewTemporalUpscalingOptions.Off,
            PipelineMode: RenderPipelineMode.ModernV2);

        // 1. Inheriting clean scene AA/SSAA reports no conflict.
        var cleanEval = ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            inheritScene,
            hasPhysicalStageMaterial: true,
            pathTracingSoftwareAvailable: true,
            inheritedAntialiasing: FrameAntialiasing.Smaa1X,
            inheritedSpatialSamples: 1);
        Assert.False(cleanEval.HasConflict);
        Assert.True(cleanEval.PhysicalStageActive);

        // 2. Single inherited conflict (TAA, MSAA, or SSAA > 1) flags conflict and writes explicit override.
        var inheritedTaa = ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            inheritScene, true, true, FrameAntialiasing.Taa, 1);
        Assert.True(inheritedTaa.HasConflict);
        Assert.Equal(PhysicalStageConflictReasonKind.Taa, inheritedTaa.ConflictReasonKind);
        var resolvedTaa = inheritedTaa.CreateResolvedQuality(inheritScene);
        Assert.Equal(FrameAntialiasing.Off, resolvedTaa.Antialiasing);
        Assert.Null(resolvedTaa.SpatialSamples);
        Assert.False(ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            resolvedTaa, true, true, FrameAntialiasing.Taa, 1).HasConflict);

        var inheritedMsaa = ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            inheritScene, true, true, FrameAntialiasing.Msaa4X, 1);
        Assert.True(inheritedMsaa.HasConflict);
        Assert.Equal(PhysicalStageConflictReasonKind.Msaa, inheritedMsaa.ConflictReasonKind);
        var resolvedMsaa = inheritedMsaa.CreateResolvedQuality(inheritScene);
        Assert.Equal(FrameAntialiasing.Off, resolvedMsaa.Antialiasing);
        Assert.False(ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            resolvedMsaa, true, true, FrameAntialiasing.Msaa4X, 1).HasConflict);

        var inheritedSsaa = ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            inheritScene, true, true, FrameAntialiasing.Fxaa, 4);
        Assert.True(inheritedSsaa.HasConflict);
        Assert.Equal(PhysicalStageConflictReasonKind.SpatialSupersampling, inheritedSsaa.ConflictReasonKind);
        var resolvedSsaa = inheritedSsaa.CreateResolvedQuality(inheritScene);
        Assert.Null(resolvedSsaa.Antialiasing);
        Assert.Equal(1, resolvedSsaa.SpatialSamples);
        Assert.False(ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            resolvedSsaa, true, true, FrameAntialiasing.Fxaa, 4).HasConflict);

        // 3. Multi-conflict with inherited null ("沿用场景") AA + SSAA + spatial/temporal upscaling:
        //    one-click fix must resolve ALL conflicting features simultaneously.
        var multiInherited = inheritScene with
        {
            Upscaling = new ViewUpscalingOptions { Mode = ViewUpscalingMode.Fsr1 },
            TemporalUpscaling = new ViewTemporalUpscalingOptions { Mode = ViewTemporalUpscalingMode.Fsr }
        };
        var multiEval = ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            multiInherited,
            hasPhysicalStageMaterial: true,
            pathTracingSoftwareAvailable: true,
            inheritedAntialiasing: FrameAntialiasing.Msaa4X,
            inheritedSpatialSamples: 4);
        Assert.True(multiEval.HasConflict);
        Assert.True(multiEval.CanAutoResolveByDisablingIncompatibleFeatures);
        var multiResolved = multiEval.CreateResolvedQuality(multiInherited);
        Assert.Equal(FrameAntialiasing.Off, multiResolved.Antialiasing);
        Assert.Equal(1, multiResolved.SpatialSamples);
        Assert.Equal(ViewUpscalingMode.Off, multiResolved.EffectiveUpscaling.Mode);
        Assert.Equal(ViewTemporalUpscalingMode.Off, multiResolved.EffectiveTemporalUpscaling.Mode);
        var afterMulti = ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            multiResolved, true, true, FrameAntialiasing.Msaa4X, 4);
        Assert.False(afterMulti.HasConflict);
        Assert.True(afterMulti.PhysicalStageActive);

        // 4. Multi-conflict with explicit TAA + SSAA > 1 (no upscaling) resolves both AA and SSAA in one pass.
        var explicitMulti = inheritScene with { Antialiasing = FrameAntialiasing.Taa, SpatialSamples = 2 };
        var explicitMultiEval = ViewQualityCompatibility.EvaluatePhysicalStageConflict(explicitMulti, true, true);
        Assert.True(explicitMultiEval.HasConflict);
        var explicitMultiResolved = explicitMultiEval.CreateResolvedQuality(explicitMulti);
        Assert.Equal(FrameAntialiasing.Off, explicitMultiResolved.Antialiasing);
        Assert.Equal(1, explicitMultiResolved.SpatialSamples);
        Assert.False(ViewQualityCompatibility.EvaluatePhysicalStageConflict(explicitMultiResolved, true, true).HasConflict);
    }
}
