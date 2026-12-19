// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Yukiori.Core;
using Xunit;

namespace Yukiori.ViewOutput.Tests;

public sealed class RenderPipelineAndPathTracingTests
{
    [Fact]
    public void EnumNumericContractsMatchSpecDefaults()
    {
        Assert.Equal(2, (int)RenderPipelineMode.PathTracing);
        Assert.Equal(3, (int)RenderPipelineMode.ModernV2);
        Assert.Equal(RenderPipelineMode.ModernV2, new ViewQualityOptions().PipelineMode);
        Assert.Equal(RenderPipelineMode.ModernV2, new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false).PipelineMode);

        Assert.Equal(0, (int)PathTracingShadingMode.ToonHybrid);
        Assert.Equal(1, (int)PathTracingShadingMode.Physical);

        var defaults = PathTracingOptions.Default;
        Assert.Equal(PathTracingShadingMode.ToonHybrid, defaults.ShadingMode);
        Assert.Equal(1, defaults.SamplesPerFrame);
        Assert.Equal(4, defaults.MaxBounces);
        Assert.True(defaults.ProgressiveAccumulation);
        Assert.Equal(256, defaults.MaxAccumulatedFrames);
        Assert.Equal(1, defaults.InteractiveSamplesPerFrame);
        Assert.Equal(10f, defaults.FireflyClamp);
        Assert.Equal(RayGiDenoiser.TemporalSpatial, defaults.Denoiser);
        Assert.True(defaults.UseHardwareRayTracing);
        defaults.Validate();
    }

    [Fact]
    public void PathTracingOptionsValidatesBoundariesAndInteractiveDownsampling()
    {
        new PathTracingOptions(PathTracingShadingMode.ToonHybrid, 1, 1, false, 1, 1, 1f, RayGiDenoiser.Off, false).Validate();
        new PathTracingOptions(PathTracingShadingMode.Physical, 64, 8, true, 4096, 16, 1000f, RayGiDenoiser.Spatial, true).Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { ShadingMode = (PathTracingShadingMode)99 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { SamplesPerFrame = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { SamplesPerFrame = 65 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { MaxBounces = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { MaxBounces = 9 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { MaxAccumulatedFrames = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { MaxAccumulatedFrames = 4097 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { InteractiveSamplesPerFrame = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { InteractiveSamplesPerFrame = 17 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { FireflyClamp = 0.99f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { FireflyClamp = 1000.1f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { FireflyClamp = float.NaN }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { FireflyClamp = float.PositiveInfinity }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new PathTracingOptions { Denoiser = (RayGiDenoiser)99 }).Validate());

        var highSpp = new PathTracingOptions(SamplesPerFrame: 16, InteractiveSamplesPerFrame: 2);
        Assert.Equal(16, highSpp.EffectiveSamplesPerFrame);
        Assert.Equal(2, (highSpp with { Interactive = true }).EffectiveSamplesPerFrame);
        var lowSpp = new PathTracingOptions(SamplesPerFrame: 1, InteractiveSamplesPerFrame: 4) { Interactive = true };
        Assert.Equal(1, lowSpp.EffectiveSamplesPerFrame);
    }

    [Fact]
    public void PathTracingHistoryKeyResetsWhenUpgradingFromInteractiveDownsamplingOnly()
    {
        var camera = new SceneCamera(new(0, 10, -45), new(0, 10, 0), Vector3.UnitY, 20f, 0.1f, 500f, VerticalFovDegrees: 30f, LeftHanded: true);
        SceneVertex[] vertices =
        [
            new(new(-1f, 0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new(1f, 0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new(0f, 2f, 0f), -Vector3.UnitZ, new(0.5f, 0)),
        ];
        var mesh = new SceneSnapshot(vertices, [0u, 1u, 2u],
            [new SceneMaterial("tri", 0, 3, Vector4.One, Vector3.One * 0.2f, Vector3.One * 0.4f, 16f)], [], camera: camera);
        var frame = new OriginalFrameScene(
            new(mesh, [new(new(0.5f))]),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false),
            materials: [new OriginalFrameMaterialFlags(true, true, false)]);

        var fullOptions = new PathTracingOptions(
            SamplesPerFrame: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 1,
            InteractiveSamplesPerFrame: 1);
        var interactiveOptions = fullOptions with { Interactive = true };

        var interactiveKey = PathTracingHistoryKey.Create(frame, 320, 180, interactiveOptions);
        var fullKey = PathTracingHistoryKey.Create(frame, 320, 180, fullOptions);

        Assert.True(interactiveKey.InteractiveDownsampled);
        Assert.False(fullKey.InteractiveDownsampled);

        // Switching from interactive downsampling to non-interactive full sampling must reset history.
        Assert.Equal(
            PathTracingHistoryKey.InteractiveSampleUpgradeResetReason,
            PathTracingHistoryKey.EvaluateResetReason(interactiveKey, fullKey, explicitReset: false));

        // Staying in the same interactive budget or full budget does not spuriously reset.
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(interactiveKey, interactiveKey, explicitReset: false));
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(fullKey, fullKey, explicitReset: false));

        // Entering stationary interactive mode over clean full-sample history does not discard history.
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(fullKey, interactiveKey, explicitReset: false));

        // Equal interactive and full budgets are never marked downsampled and do not reset on release.
        var matchedFull = fullOptions with { InteractiveSamplesPerFrame = 4 };
        var matchedInteractive = matchedFull with { Interactive = true };
        var matchedInteractiveKey = PathTracingHistoryKey.Create(frame, 320, 180, matchedInteractive);
        var matchedFullKey = PathTracingHistoryKey.Create(frame, 320, 180, matchedFull);
        Assert.False(matchedInteractiveKey.InteractiveDownsampled);
        Assert.False(matchedFullKey.InteractiveDownsampled);
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(matchedInteractiveKey, matchedFullKey, explicitReset: false));
    }

    [Fact]
    public void ModernV2RetainsFullPostAndAaCompatibility()
    {
        new ViewQualityOptions(
            Gi: new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: 2f, SamplesPerPixel: 4),
            Antialiasing: FrameAntialiasing.Smaa1X,
            SmaaQuality: SmaaQuality.Ultra,
            SpatialSamples: 4,
            Upscaling: new() { Mode = ViewUpscalingMode.Fsr1 },
            Diffusion: new(true, 0.5f, 0.002f),
            PipelineMode: RenderPipelineMode.ModernV2).Validate();

        new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Fsr },
            PipelineMode: RenderPipelineMode.ModernV2).Validate();

        var applied = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Smaa1X,
            SpatialSamples: 2,
            PipelineMode: RenderPipelineMode.ModernV2).ApplyTo(null);
        Assert.Equal(RenderPipelineMode.ModernV2, applied.PipelineMode);
        Assert.Equal(FrameAntialiasing.Smaa1X, applied.Antialiasing);
        Assert.Equal(2, applied.SpatialSamples);
        OriginalFrameMath.Validate(applied);

        // ModernV2 composes cleanly with PR1/PR2 features: MSAA, TAA, FXAA, PCF, AF, SSAO, RenderScale, RCAS.
        var v2Pr12 = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Msaa4X,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            Shadow = new(2048, OriginalTextureSampling.LinearClamp),
            UseEnvironmentMipmaps = true,
            RenderScale = 0.75f,
            PreviewOutlineWidthScale = 1.25f,
            Sharpening = new(true, 0.35f),
            AnisotropicFiltering = 16,
            ShadowFilter = ShadowFilterMode.PcfSoft,
            ShadowSoftness = 1.5f,
            ScreenSpaceAo = new(true, 0.6f, 0.5f, 8),
        };
        v2Pr12.Validate();
        var v2Applied = v2Pr12.ApplyTo(null);
        Assert.Equal(RenderPipelineMode.ModernV2, v2Applied.PipelineMode);
        Assert.Equal(FrameAntialiasing.Msaa4X, v2Applied.Antialiasing);
        Assert.Equal(0.75f, v2Applied.RenderScale);
        Assert.Equal(16, v2Applied.AnisotropicFiltering);
        Assert.Equal(ShadowFilterMode.PcfSoft, v2Applied.ShadowFilter);
        Assert.Equal(1.5f, v2Applied.ShadowSoftness);
        Assert.True(v2Applied.ScreenSpaceAo?.IsActive);
        OriginalFrameMath.Validate(v2Applied);

        new ViewQualityOptions(Antialiasing: FrameAntialiasing.Taa, PipelineMode: RenderPipelineMode.ModernV2).Validate();
        new ViewQualityOptions(Antialiasing: FrameAntialiasing.Fxaa, PipelineMode: RenderPipelineMode.ModernV2).Validate();

        // PathTracing composes with RenderScale/Sharpening and takes over RayGi, ScreenSpaceAo, and raster SelfShadow.
        var ptPr12 = new ViewQualityOptions(
            Gi: new RayGiOptions(LightingMode.HardwareRayTracing, Strength: 3f, SamplesPerPixel: 4, OcclusionStrength: 0.5f),
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(PathTracingShadingMode.Physical, SamplesPerFrame: 2, MaxBounces: 4))
        {
            RenderScale = 0.75f,
            Sharpening = new(true, 0.25f),
            ScreenSpaceAo = new(true, 0.5f, 0.4f, 8),
        };
        ptPr12.Validate();
        var ptApplied = ptPr12.ApplyTo(null);
        Assert.Equal(RenderPipelineMode.PathTracing, ptApplied.PipelineMode);
        Assert.Equal(0.75f, ptApplied.RenderScale);
        Assert.Equal(RayGiOptions.Off, ptApplied.RayGi);
        Assert.Equal(ScreenSpaceAoOptions.Off, ptApplied.ScreenSpaceAo);
        Assert.Null(ptApplied.SelfShadow);
        OriginalFrameMath.Validate(ptApplied);

        // Combined PR1+PR2+PR3 JSON round-trip preserves all fields cleanly.
        var preset = new ViewOutputPresetDefinition(
            "pr123-combined",
            "PR123 Combined",
            new ViewRenderRequest(1280, 720, v2Pr12),
            new ViewExportPreset(1920, 1080, new(60), ptPr12));
        var roundTripped = ViewOutputPresetJson.Deserialize(ViewOutputPresetJson.Serialize(preset));
        Assert.Equal(RenderPipelineMode.ModernV2, roundTripped.Preview.EffectiveQuality.PipelineMode);
        Assert.Equal(FrameAntialiasing.Msaa4X, roundTripped.Preview.EffectiveQuality.Antialiasing);
        Assert.Equal(ShadowFilterMode.PcfSoft, roundTripped.Preview.EffectiveQuality.ShadowFilter);
        Assert.Equal(16, roundTripped.Preview.EffectiveQuality.AnisotropicFiltering);
        Assert.Equal(0.75f, roundTripped.Preview.EffectiveQuality.RenderScale);
        Assert.True(roundTripped.Preview.EffectiveQuality.EffectiveScreenSpaceAo.Enabled);
        Assert.Equal(RenderPipelineMode.PathTracing, roundTripped.Export.Quality!.PipelineMode);
        Assert.Equal(PathTracingShadingMode.Physical, roundTripped.Export.Quality.PathTracing!.ShadingMode);
        Assert.Equal(0.75f, roundTripped.Export.Quality.RenderScale);
        Assert.True(roundTripped.Export.Quality.EffectiveSharpening.Enabled);
    }

    [Fact]
    public void PathTracingCompatibilityMatrixEnforcesHardExclusionsAndTakesOverGi()
    {
        var validPt = new ViewQualityOptions(
            Gi: new RayGiOptions(LightingMode.HardwareRayTracing, Strength: 4f, SamplesPerPixel: 8),
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            Upscaling: ViewUpscalingOptions.Off,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(PathTracingShadingMode.Physical, SamplesPerFrame: 4, MaxBounces: 6));
        validPt.Validate();

        // Standalone RayGi is taken over by PathTracing rather than rejected.
        var applied = validPt.ApplyTo(null);
        Assert.Equal(RenderPipelineMode.PathTracing, applied.PipelineMode);
        Assert.Equal(RayGiOptions.Off, applied.RayGi);
        Assert.Equal(PathTracingShadingMode.Physical, applied.PathTracing!.ShadingMode);
        OriginalFrameMath.Validate(applied);

        // PathTracing rejects raster AA (SMAA/FXAA/TAA/MSAA), spatial supersampling, spatial upscaling, and temporal upscaling.
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Smaa1X,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Fxaa,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Taa,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Msaa2X,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Msaa4X,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Msaa8X,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            SpatialSamples: 2,
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            Upscaling: new() { Mode = ViewUpscalingMode.Fsr1 },
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Fsr },
            PipelineMode: RenderPipelineMode.PathTracing).Validate());
        Assert.Throws<NotSupportedException>(() => new ViewQualityOptions(
            TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.XeSs },
            PipelineMode: RenderPipelineMode.PathTracing).Validate());

        // Inherited scene SMAA / SSAA must also be rejected when PathTracing leaves overrides null.
        var sceneWithSmaa = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            Antialiasing: FrameAntialiasing.Smaa1X);
        Assert.Throws<NotSupportedException>(() =>
            new ViewQualityOptions(PipelineMode: RenderPipelineMode.PathTracing).ApplyTo(sceneWithSmaa));

        var sceneWithSsaa = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            SpatialSamples: 4);
        Assert.Throws<NotSupportedException>(() =>
            new ViewQualityOptions(PipelineMode: RenderPipelineMode.PathTracing).ApplyTo(sceneWithSsaa));

        // Explicit Off / 1 override resolves cleanly against inherited scene AA/SSAA.
        var explicitOff = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing).ApplyTo(sceneWithSmaa with { SpatialSamples = 4 });
        Assert.Equal(FrameAntialiasing.Off, explicitOff.Antialiasing);
        Assert.Equal(1, explicitOff.SpatialSamples);

        // OriginalFrameMath.Validate enforces the same contract directly.
        Assert.Throws<NotSupportedException>(() => OriginalFrameMath.Validate(
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                Antialiasing: FrameAntialiasing.Smaa1X, PipelineMode: RenderPipelineMode.PathTracing)));
        Assert.Throws<NotSupportedException>(() => OriginalFrameMath.Validate(
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                SpatialSamples: 2, PipelineMode: RenderPipelineMode.PathTracing)));
        Assert.Throws<ArgumentException>(() => OriginalFrameMath.Validate(
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                PipelineMode: (RenderPipelineMode)99)));
    }

    [Fact]
    public void PresetJsonRoundTripsModernV2AndPathTracingWithStrictBackwardsCompatibility()
    {
        // 1. Default ModernV2 omits pathTracing and defaults missing pipelineMode to ModernV2.
        var v2Preset = new ViewOutputPresetDefinition("v2", "ModernV2",
            new(1280, 720, new ViewQualityOptions()),
            new(1920, 1080, new(30), new ViewQualityOptions()));
        string v2Json = Encoding.UTF8.GetString(ViewOutputPresetJson.Serialize(v2Preset));
        Assert.DoesNotContain("pathTracing", v2Json, StringComparison.Ordinal);
        var v2Copy = ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(v2Json));
        Assert.Equal(RenderPipelineMode.ModernV2, v2Copy.Preview.Quality!.PipelineMode);
        Assert.Null(v2Copy.Preview.Quality.PathTracing);

        // Omitting pipelineMode explicitly still defaults to ModernV2.
        var noModeNode = JsonNode.Parse(v2Json)!.AsObject();
        noModeNode["preview"]!["quality"]!.AsObject().Remove("pipelineMode");
        noModeNode["export"]!["quality"]!.AsObject().Remove("pipelineMode");
        var omittedModeCopy = ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(noModeNode.ToJsonString()));
        Assert.Equal(RenderPipelineMode.ModernV2, omittedModeCopy.Preview.Quality!.PipelineMode);
        Assert.Equal(RenderPipelineMode.ModernV2, omittedModeCopy.Export.Quality!.PipelineMode);

        // 2. ModernV2 & PathTracing round-trip cleanly and strip transient runtime properties.
        var pt = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 8,
            MaxBounces: 6,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 512,
            InteractiveSamplesPerFrame: 2,
            FireflyClamp: 25f,
            Denoiser: RayGiDenoiser.Spatial,
            UseHardwareRayTracing: false)
        {
            HistoryGeneration = 9,
            CameraCutKey = 14,
            ResetHistory = true,
            Interactive = true,
        };

        var richPreset = new ViewOutputPresetDefinition("pt-and-v2", "PT & ModernV2",
            new(1280, 720, new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                PipelineMode: RenderPipelineMode.PathTracing,
                PathTracing: pt)),
            new(1920, 1080, new(60), new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Smaa1X,
                SpatialSamples: 2,
                PipelineMode: RenderPipelineMode.ModernV2)));

        byte[] bytes = ViewOutputPresetJson.Serialize(richPreset);
        string richJson = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("historyGeneration", richJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cameraCutKey", richJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("resetHistory", richJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("effective", richJson, StringComparison.OrdinalIgnoreCase);

        var copy = ViewOutputPresetJson.Deserialize(bytes);
        Assert.Equal(RenderPipelineMode.PathTracing, copy.Preview.Quality!.PipelineMode);
        Assert.Equal(pt.StripRuntimeState(), copy.Preview.Quality.PathTracing);
        Assert.Equal(RenderPipelineMode.ModernV2, copy.Export.Quality!.PipelineMode);
        Assert.Null(copy.Export.Quality.PathTracing);

        // 3. Reject unknown fields, numeric enums, and incompatible combinations in JSON.
        var root = JsonNode.Parse(richJson)!.AsObject();
        root["preview"]!["quality"]!["pathTracing"]!["unknownField"] = 1;
        Assert.Throws<InvalidDataException>(() => ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString())));

        root = JsonNode.Parse(richJson)!.AsObject();
        root["preview"]!["quality"]!["pipelineMode"] = 2;
        Assert.Throws<InvalidDataException>(() => ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString())));

        root = JsonNode.Parse(richJson)!.AsObject();
        root["preview"]!["quality"]!["pathTracing"]!["shadingMode"] = 1;
        Assert.Throws<InvalidDataException>(() => ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString())));

        root = JsonNode.Parse(richJson)!.AsObject();
        root["preview"]!["quality"]!["antialiasing"] = "Smaa1X";
        var incompatible = Assert.Throws<InvalidDataException>(() => ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString())));
        Assert.IsType<NotSupportedException>(incompatible.InnerException);
    }

    [Fact]
    public void ModernV2OptionsValidateApplyAndRoundTripThroughPresetJson()
    {
        var customV2 = new ViewModernV2Options(
            ToneMapping: ModernV2ToneMappingMode.AgX,
            ExposureEv: 0.75f,
            LightingFeedbackStrength: 1.4f,
            HairOnFaceShadow: true,
            HairOnFaceShadowStrength: 0.9f,
            EyeOverHairStencil: true,
            EyeOverHairOpacity: 0.6f,
            ContactShadow: false,
            ContactShadowStrength: 0.25f,
            PerCharacterShadow: true,
            SceneCsm: true,
            SphereNormalFace: false,
            SmoothNormalOutline: true,
            CharacterMipmaps: false);

        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Taa,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            Shadow = new ViewShadowOptions(4096, OriginalTextureSampling.LinearClamp),
            ShadowFilter = ShadowFilterMode.PcfSoft,
            ShadowSoftness = 1.5f,
            ModernV2 = customV2,
        };
        quality.Validate();
        Assert.True(ViewQualityCompatibility.Evaluate(quality).IsValid);

        var applied = quality.ApplyTo(null);
        Assert.Equal(RenderPipelineMode.ModernV2, applied.PipelineMode);
        Assert.NotNull(applied.ModernV2);
        Assert.Equal(ModernV2ToneMappingMode.AgX, applied.ModernV2!.ToneMapping);
        Assert.Equal(0.75f, applied.ModernV2.ExposureEv);
        Assert.Equal(4096, applied.ModernV2.EffectiveShadow.PerCharacterShadowResolution);
        Assert.Equal(1.5f, applied.ModernV2.EffectiveShadow.ShadowSoftness);
        Assert.True(applied.ModernV2.EffectiveShadow.EnableHairOnFaceShadow);
        Assert.Equal(0.9f, applied.ModernV2.EffectiveShadow.HairOnFaceShadowStrength);
        Assert.False(applied.ModernV2.EffectiveShadow.EnableContactShadow);
        Assert.False(applied.ModernV2.EffectiveShadow.EnableSphereNormalFace);
        Assert.True(applied.ModernV2.EffectiveFeatures.EnableEyeOverHairStencil);
        Assert.Equal(0.6f, applied.ModernV2.EffectiveFeatures.EyeOverHairOpacity);
        Assert.False(applied.ModernV2.EffectiveFeatures.EnableCharacterMipmaps);
        Assert.Equal(1.4f, applied.ModernV2.EffectiveLightingFeedback.CharacterSpecularIblStrength);
        Assert.Equal(1f, applied.ModernV2.EffectiveLightingFeedback.SurfaceResponse);
        var half = new ViewModernV2Options(LightingFeedbackStrength: 0.5f, ChromaticAmbientTintStrength: 0f);
        Assert.Equal(0.5f, half.ToCoreOptions().EffectiveLightingFeedback.SurfaceResponse);
        Assert.Equal(1f, half.ToCoreOptions().EffectiveLightingFeedback.CharacterSpecularIblStrength);
        Assert.Equal(0f, (half with { LightingFeedbackStrength = 0f }).ToCoreOptions().EffectiveLightingFeedback.SurfaceResponse);
        Assert.Equal(0f, new ViewModernV2Options(LightingFeedbackStrength: 0f).ToCoreOptions().EffectiveLightingFeedback.CharacterSpecularIblStrength);
        OriginalFrameMath.Validate(applied);

        var def = new ViewOutputPresetDefinition(
            "modern-v2.custom",
            "Modern V2 Custom",
            new ViewRenderRequest(1280, 720, quality),
            new ViewExportPreset(1920, 1080, new(30), quality));
        var roundTripped = ViewOutputPresetJson.Deserialize(ViewOutputPresetJson.Serialize(def));
        Assert.Equal(quality, roundTripped.Preview.Quality);
        Assert.Equal(quality, roundTripped.Export.Quality);

        // Omitting optional ModernV2 fields in preset JSON must deserialize to ViewModernV2Options.Default (including ContactShadowStrength == 0.48f).
        var minimalRoot = JsonNode.Parse(ViewOutputPresetJson.Serialize(def))!.AsObject();
        minimalRoot["preview"]!["quality"]!["modernV2"] = new JsonObject();
        var minimalRoundTrip = ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(minimalRoot.ToJsonString()));
        Assert.Equal(ViewModernV2Options.Default, minimalRoundTrip.Preview.Quality!.ModernV2);

        var invalidEv = quality with { ModernV2 = customV2 with { ExposureEv = 12f } };
        Assert.Throws<ArgumentOutOfRangeException>(() => invalidEv.Validate());
        Assert.Contains("ModernV2Range", ViewQualityCompatibility.Evaluate(invalidEv).Issues.Select(i => i.Code));
    }

    [Theory]
    [InlineData("\"ClusteredForward\"", true)]
    [InlineData("\"ClusteredForward\"", false)]
    [InlineData("\"Forward\"", true)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    public void LegacySchema1PresetsMigrateAllowV1FallbackAndRetiredPipelineModesCleanly(
        string legacyPipelineModeJson, bool allowV1Fallback)
    {
        var baseline = new ViewOutputPresetDefinition(
            "legacy.v1",
            "Legacy Schema 1",
            new ViewRenderRequest(1280, 720, new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = ViewModernV2Options.Default with { ExposureEv = 0.25f }
            }),
            new ViewExportPreset(1920, 1080, new(30), new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = ViewModernV2Options.Default
            }));

        var root = JsonNode.Parse(ViewOutputPresetJson.Serialize(baseline))!.AsObject();
        foreach (string section in new[] { "preview", "export" })
        {
            var qualityObj = root[section]!["quality"]!.AsObject();
            qualityObj["pipelineMode"] = JsonNode.Parse(legacyPipelineModeJson);
            qualityObj["modernV2"]!.AsObject()["allowV1FallbackOnUnsupportedHardware"] = allowV1Fallback;
        }

        var migrated = ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString()));
        Assert.Equal(1, migrated.SchemaVersion);
        Assert.Equal(RenderPipelineMode.ModernV2, migrated.Preview.EffectiveQuality.PipelineMode);
        Assert.Equal(RenderPipelineMode.ModernV2, migrated.Export.Quality!.PipelineMode);
        Assert.Equal(0.25f, migrated.Preview.EffectiveQuality.EffectiveModernV2.ExposureEv);

        byte[] reserialized = ViewOutputPresetJson.Serialize(migrated);
        string reserializedJson = Encoding.UTF8.GetString(reserialized);
        Assert.DoesNotContain("allowV1FallbackOnUnsupportedHardware", reserializedJson, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\":1", reserializedJson, StringComparison.Ordinal);
        Assert.Contains("\"ModernV2\"", reserializedJson, StringComparison.Ordinal);

        var roundTripped = ViewOutputPresetJson.Deserialize(reserialized);
        Assert.Equal(migrated.SchemaVersion, roundTripped.SchemaVersion);
        Assert.Equal(migrated.StableId, roundTripped.StableId);
        Assert.Equal(migrated.Name, roundTripped.Name);
        Assert.Equal(migrated.Preview, roundTripped.Preview);
        Assert.Equal(migrated.Export, roundTripped.Export);
        Assert.Equal(reserialized, ViewOutputPresetJson.Serialize(roundTripped));
    }

    [Fact]
    public void LegacySchema1PresetMigrationPreservesStrictValidationAndVersionRejection()
    {
        var baseline = new ViewOutputPresetDefinition(
            "legacy.strict",
            "Legacy Strict",
            new ViewRenderRequest(1280, 720, new ViewQualityOptions
            {
                ModernV2 = ViewModernV2Options.Default
            }),
            new ViewExportPreset(1920, 1080, new(30), new ViewQualityOptions
            {
                ModernV2 = ViewModernV2Options.Default
            }));
        string cleanJson = Encoding.UTF8.GetString(ViewOutputPresetJson.Serialize(baseline));

        // 1. Non-boolean allowV1FallbackOnUnsupportedHardware is rejected.
        foreach (string invalidFallback in new[] { "\"true\"", "1", "null", "{}" })
        {
            var badFallback = JsonNode.Parse(cleanJson)!.AsObject();
            badFallback["preview"]!["quality"]!["modernV2"]!.AsObject()["allowV1FallbackOnUnsupportedHardware"] =
                JsonNode.Parse(invalidFallback);
            Assert.Throws<InvalidDataException>(() =>
                ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(badFallback.ToJsonString())));
        }

        // 2. Genuine unknown fields still fail (JsonUnmappedMemberHandling.Disallow), even during migration.
        foreach (Action<JsonObject> mutate in new Action<JsonObject>[]
        {
            r => r["unknownRoot"] = 1,
            r => r["preview"]!["quality"]!.AsObject()["unknownQuality"] = true,
            r => r["preview"]!["quality"]!["modernV2"]!.AsObject()["unknownModernV2"] = "nope"
        })
        {
            var withUnknown = JsonNode.Parse(cleanJson)!.AsObject();
            withUnknown["preview"]!["quality"]!.AsObject()["pipelineMode"] = "ClusteredForward";
            withUnknown["preview"]!["quality"]!["modernV2"]!.AsObject()["allowV1FallbackOnUnsupportedHardware"] = false;
            mutate(withUnknown);
            Assert.Throws<InvalidDataException>(() =>
                ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(withUnknown.ToJsonString())));
        }

        // 3. schemaVersion != 1 still throws NotSupportedException, even when legacy fields exist.
        foreach (int unsupportedVersion in new[] { 0, 2, 99 })
        {
            var wrongSchema = JsonNode.Parse(cleanJson)!.AsObject();
            wrongSchema["schemaVersion"] = unsupportedVersion;
            wrongSchema["preview"]!["quality"]!.AsObject()["pipelineMode"] = "ClusteredForward";
            wrongSchema["preview"]!["quality"]!["modernV2"]!.AsObject()["allowV1FallbackOnUnsupportedHardware"] = true;
            Assert.Throws<NotSupportedException>(() =>
                ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(wrongSchema.ToJsonString())));
        }
    }

    [Fact]
    public void LegacySchema1CombinedPipelineAndRetiredDlssMigrateTogetherCleanly()
    {
        var baseline = new ViewOutputPresetDefinition(
            "legacy.combined-dlss",
            "Legacy Combined DLSS",
            new ViewRenderRequest(1280, 720, new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Off, QualityPreset = ViewTemporalQualityPreset.Balanced, XeSsQuality = ViewXeSsQuality.UltraQuality },
                PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = ViewModernV2Options.Default with { ExposureEv = 0.5f }
            }),
            new ViewExportPreset(1920, 1080, new(30), new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Off },
                PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = ViewModernV2Options.Default
            }));

        var root = JsonNode.Parse(ViewOutputPresetJson.Serialize(baseline))!.AsObject();
        var previewQuality = root["preview"]!["quality"]!.AsObject();
        previewQuality["pipelineMode"] = "ClusteredForward";
        previewQuality["modernV2"]!.AsObject()["allowV1FallbackOnUnsupportedHardware"] = true;
        var previewTemporal = previewQuality["temporalUpscaling"]!.AsObject();
        previewTemporal["mode"] = "Dlss";
        previewTemporal["dlssQuality"] = "Quality";

        var migrated = ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(root.ToJsonString()), out var migration);
        Assert.Equal(RenderPipelineMode.ModernV2, migrated.Preview.EffectiveQuality.PipelineMode);
        Assert.Equal(0.5f, migrated.Preview.EffectiveQuality.EffectiveModernV2.ExposureEv);
        Assert.Equal(ViewTemporalUpscalingMode.Off, migrated.Preview.EffectiveQuality.EffectiveTemporalUpscaling.Mode);
        Assert.Equal(ViewTemporalQualityPreset.Balanced, migrated.Preview.EffectiveQuality.EffectiveTemporalUpscaling.QualityPreset);
        Assert.Equal(ViewXeSsQuality.UltraQuality, migrated.Preview.EffectiveQuality.EffectiveTemporalUpscaling.XeSsQuality);
        Assert.True(migration.RetiredDlssInPreview);
        Assert.False(migration.RetiredDlssInExport);
        Assert.Equal("Quality", migration.LegacyPreviewDlssQuality);
        Assert.True(migration.StrippedLegacyDlssFields);
    }

    [Fact]
    public void LegacyDlssMigrationStillRejectsUnknownFieldsAndUnsupportedSchemas()
    {
        var baseline = new ViewOutputPresetDefinition(
            "legacy.dlss-strict",
            "Legacy DLSS Strict",
            new ViewRenderRequest(1280, 720, new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                TemporalUpscaling: ViewTemporalUpscalingOptions.Off)),
            new ViewExportPreset(1920, 1080, new(30), new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                TemporalUpscaling: ViewTemporalUpscalingOptions.Off)));
        string cleanJson = Encoding.UTF8.GetString(ViewOutputPresetJson.Serialize(baseline));

        var withUnknownTemporal = JsonNode.Parse(cleanJson)!.AsObject();
        var temporal = withUnknownTemporal["preview"]!["quality"]!["temporalUpscaling"]!.AsObject();
        temporal["mode"] = "Dlss";
        temporal["dlssQuality"] = "Quality";
        temporal["unknownField"] = 123;
        Assert.Throws<InvalidDataException>(() =>
            ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(withUnknownTemporal.ToJsonString())));

        foreach (int unsupportedVersion in new[] { 0, 2, 99 })
        {
            var wrongSchema = JsonNode.Parse(cleanJson)!.AsObject();
            wrongSchema["schemaVersion"] = unsupportedVersion;
            var t = wrongSchema["preview"]!["quality"]!["temporalUpscaling"]!.AsObject();
            t["mode"] = "Dlss";
            t["dlssQuality"] = "Quality";
            Assert.Throws<NotSupportedException>(() =>
                ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(wrongSchema.ToJsonString())));
        }
    }
}
