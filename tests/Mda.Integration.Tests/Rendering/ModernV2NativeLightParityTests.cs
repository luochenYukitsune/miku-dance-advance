// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>
/// Verifies PR #49 physical-stage and auto-placed native light parity in RenderPipelineMode.ModernV2:
/// - Contributing-light bit indexing matches SceneLightingSnapshot.ReceiverMask (skipping disabled/black lights).
/// - Area lights expand into 4 Gauss-quadrature samples normalized via SceneLightFalloff.RenderIntensity.
/// - Per-object ReceiverMask isolates character-specific fill lights while StageAndCharacters auto-lights
///   illuminate stylized characters cleanly without crossing exclusive character bounds.
/// </summary>
public sealed class ModernV2NativeLightParityTests
{
    [Fact]
    public void PackContributingNativeLightsMatchesReceiverMaskOrderAndAreaQuadrature()
    {
        var charAId = Guid.NewGuid();
        var stageId = Guid.NewGuid();
        var towardPosZ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);

        var disabled = new NativeSceneLight(
            Guid.NewGuid(), "Disabled", SceneLightKind.Point, new(0f, 5f, 0f),
            Quaternion.Identity, Vector3.One, Intensity: 1.0f, Range: 10f, Enabled: false);
        var charAFill = new NativeSceneLight(
            Guid.NewGuid(), "CharAFill", SceneLightKind.Directional, Vector3.Zero,
            towardPosZ, new(1f, 0.5f, 0.3f), Intensity: 0.8f,
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.Include, [charAId]));
        var stageArea = new NativeSceneLight(
            Guid.NewGuid(), "CeilingArea", SceneLightKind.Area, new(0f, 8f, -2f),
            towardPosZ, Vector3.One, Intensity: 3.2f, Range: 40f,
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]),
            AreaSize: new Vector2(4f, 2f), AimDistance: 20f);

        var snapshot = new SceneLightingSnapshot([disabled, charAFill, stageArea]);
        var gpuLights = new List<ModernV2NativeLightGpu>();

        uint autoCharMask = ModernV2SceneAnalyzer.PackContributingNativeLights(snapshot, gpuLights);

        // 1 directional + 4 area quadrature samples = 5 entries (disabled light skipped).
        Assert.Equal(5, gpuLights.Count);
        // Logical bit 0 = charAFill, bit 1 = stageArea (StageAndCharacters).
        Assert.Equal(0b10u, autoCharMask);
        Assert.Equal(0b01u, snapshot.ReceiverMask(charAId));
        Assert.Equal(0b10u, snapshot.ReceiverMask(stageId));
        Assert.Equal(0u, snapshot.ReceiverMask(Guid.NewGuid()));

        Assert.Equal(0f, gpuLights[0].ConeAndFlags.Z);
        Assert.Equal(0f, gpuLights[0].ConeAndFlags.W);

        float expectedTotal = SceneLightFalloff.RenderIntensity(stageArea);
        float expectedPerSample = expectedTotal / 4f;
        for (int s = 1; s < 5; s++)
        {
            Assert.Equal(3f, gpuLights[s].PositionAndKind.W);
            Assert.Equal(1f, gpuLights[s].ConeAndFlags.Z);
            Assert.Equal(1f, gpuLights[s].ConeAndFlags.W);
            Assert.InRange(MathF.Abs(gpuLights[s].ColorAndIntensity.W - expectedPerSample), 0f, 1e-4f);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2RespectsPerObjectReceiverMasksAndStageAndCharactersAreaLights()
    {
        using var renderer = new D3D12FrameRenderer();
        var cam = new SceneCamera(new(0f, 0f, -6f), Vector3.Zero, Vector3.UnitY, 5f, 0.1f, 40f, VerticalFovDegrees: 40f, LeftHanded: true);

        var verts = new SceneVertex[]
        {
            new(new(-1.8f, -1.0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new(-0.2f, -1.0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new(-0.2f,  1.0f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.8f,  1.0f, 0f), -Vector3.UnitZ, new(0, 0)),

            new(new( 0.2f, -1.0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( 1.8f, -1.0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( 1.8f,  1.0f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new( 0.2f,  1.0f, 0f), -Vector3.UnitZ, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];

        var charAId = Guid.NewGuid();
        var charBId = Guid.NewGuid();
        var stageId = Guid.NewGuid();

        var mats = new[]
        {
            new SceneMaterial("CharA_Body", 0, 6, Vector4.One, Vector3.Zero, new(0.2f), 8f),
            new SceneMaterial("CharB_Body", 6, 6, Vector4.One, Vector3.Zero, new(0.2f), 8f),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(Vector3.One),
            new OriginalStyleMaterialBinding(Vector3.One),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, LightReceiverObjectId = charAId },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, LightReceiverObjectId = charBId },
        };

        var darkBackLight = Vector3.Normalize(new Vector3(0f, 0.1f, 1f));
        var snap = new SceneSnapshot(verts, idx, mats, [], Matrix4x4.Identity, cam, darkBackLight);
        var darkProfile = new OriginalStyleProfile(new(0.02f), new(0.02f), Matrix4x4.Identity);
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: false),
            LightingFeedback: new ModernV2LightingFeedbackOptions(DarkSceneAmbientFloor: 0.03f, EnableToonMultiLightBanding: false),
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));
        var frameOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };

        var towardPosZ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        var charAFill = new NativeSceneLight(
            Guid.NewGuid(), "CharAFill", SceneLightKind.Directional, Vector3.Zero,
            towardPosZ, new(1.0f, 0.25f, 0.25f), Intensity: 1.4f,
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.Include, [charAId]));
        var stageArea = new NativeSceneLight(
            Guid.NewGuid(), "StageArea", SceneLightKind.Area, new(1.0f, 0f, -4.0f),
            towardPosZ, new(0.35f, 1.0f, 0.45f), Intensity: 2.0f, Range: 40f,
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]),
            AreaSize: new Vector2(2f, 2f), AimDistance: 20f);

        var imgBaseline = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(snap, bindings, darkProfile), null, null, frameOpts, flags,
                new SceneLightingSnapshot([], settings: new SceneLightingSettings(EnvironmentStrength: 0.03f))), 160, 120);
        var imgFillOnly = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(snap, bindings, darkProfile), null, null, frameOpts, flags,
                new SceneLightingSnapshot([charAFill], settings: new SceneLightingSettings(EnvironmentStrength: 0.03f))), 160, 120);
        var imgFillAndArea = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(snap, bindings, darkProfile), null, null, frameOpts, flags,
                new SceneLightingSnapshot([charAFill, stageArea], settings: new SceneLightingSettings(EnvironmentStrength: 0.03f))), 160, 120);
        Assert.Empty(renderer.LastDebugMessages);

        int offA = (60 * 160 + 48) * 4;
        int offB = (60 * 160 + 112) * 4;

        // CharA receives its exclusive directional fill; CharB stays dark with ZERO bleed.
        Assert.True(imgFillOnly.Rgba[offA] > imgBaseline.Rgba[offA] + 50,
            $"CharA must receive its exclusive directional fill (base={imgBaseline.Rgba[offA]}, fill={imgFillOnly.Rgba[offA]}).");
        Assert.InRange(Math.Abs(imgFillOnly.Rgba[offB] - imgBaseline.Rgba[offB]), 0, 2);

        // StageAndCharacters Area light with AimDistance=20, Range=40 illuminates CharB cleanly at calibrated strength.
        Assert.True(imgFillAndArea.Rgba[offB + 1] > imgFillOnly.Rgba[offB + 1] + 25,
            $"CharB must receive StageAndCharacters Area ceiling light (beforeG={imgFillOnly.Rgba[offB + 1]}, afterG={imgFillAndArea.Rgba[offB + 1]}).");
    }

    [Fact]
    public void PackContributingNativeLightsHandlesNullEmptyAnd32LightLimit()
    {
        var gpuLights = new List<ModernV2NativeLightGpu>();

        Assert.Equal(0u, ModernV2SceneAnalyzer.PackContributingNativeLights(null, gpuLights));
        Assert.Empty(gpuLights);

        Assert.Equal(0u, ModernV2SceneAnalyzer.PackContributingNativeLights(SceneLightingSnapshot.Empty, gpuLights));
        Assert.Empty(gpuLights);

        // 32 contributing StageAndCharacters lights + 1 disabled light: bit 31 must be packed without aliasing.
        var lights = new List<NativeSceneLight>(33)
        {
            new(Guid.NewGuid(), "DisabledFirst", SceneLightKind.Point, Vector3.Zero, Quaternion.Identity, Vector3.One,
                Intensity: 1f, Range: 10f, Enabled: false),
        };
        for (int i = 0; i < SceneLightingSnapshot.MaxActiveLights; i++)
        {
            lights.Add(new(
                Guid.NewGuid(),
                $"Auto{i}",
                SceneLightKind.Point,
                new(i, 2f, 0f),
                Quaternion.Identity,
                Vector3.One,
                Intensity: 1f,
                Range: 10f,
                Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [])));
        }

        var snapshot = new SceneLightingSnapshot(lights);
        uint autoMask = ModernV2SceneAnalyzer.PackContributingNativeLights(snapshot, gpuLights);

        Assert.Equal(SceneLightingSnapshot.MaxActiveLights, gpuLights.Count);
        Assert.Equal(uint.MaxValue, autoMask);
        Assert.Equal(31f, gpuLights[31].ConeAndFlags.Z);
    }

    [Fact]
    public void PackContributingNativeLightsPreservesSmallRangesAndSpotConesAndSanitizesInputs()
    {
        var spot = new NativeSceneLight(
            Guid.NewGuid(),
            "TightSpot",
            SceneLightKind.Spot,
            new(1f, 2f, 3f),
            Quaternion.Identity,
            new(0.5f, 0.25f, 0.1f),
            Intensity: 1f,
            Range: 0.05f,
            InnerConeRadians: 0.499f,
            OuterConeRadians: 0.5f);

        var gpuLights = new List<ModernV2NativeLightGpu>();
        var snapshot = new SceneLightingSnapshot([spot]);
        ModernV2SceneAnalyzer.PackContributingNativeLights(snapshot, gpuLights);

        Assert.Single(gpuLights);
        Assert.Equal(2f, gpuLights[0].PositionAndKind.W);
        Assert.Equal(0.05f, gpuLights[0].DirectionAndRange.W, 5);
        Assert.True(gpuLights[0].ConeAndFlags.X > gpuLights[0].ConeAndFlags.Y);
        Assert.True(gpuLights[0].ConeAndFlags.Y > 0f);

        // Verify SrgbToLinear and SanitizeFiniteNonNegative never leak NaN/Inf/negative values.
        var sanitizedVec4 = D3D12ColorSpace.SrgbToLinear(new Vector4(float.NaN, float.PositiveInfinity, -0.5f, float.NaN));
        Assert.Equal(0f, sanitizedVec4.X);
        Assert.Equal(0f, sanitizedVec4.Y);
        Assert.Equal(0f, sanitizedVec4.Z);
        Assert.Equal(0f, sanitizedVec4.W);

        var sanitizedVec3 = ModernV2SceneAnalyzer.SanitizeFiniteNonNegative(new Vector3(float.NaN, -2f, float.PositiveInfinity));
        Assert.Equal(Vector3.Zero, sanitizedVec3);

        // Verify UseSceneLighting / PhysicalStage resolution isolates materials to Stage role.
        var mat = new SceneMaterial("CharBody", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 4f);
        var stageFlags = new OriginalFrameMaterialFlags(true, true, false) { UseSceneLighting = true };
        var physicalFlags = new OriginalFrameMaterialFlags(true, true, false) { PhysicalStage = true };
        Assert.Equal(MaterialSemanticRole.Stage, ModernV2SceneAnalyzer.ResolveSemanticRole(mat, stageFlags, null, 0));
        Assert.Equal(MaterialSemanticRole.Stage, ModernV2SceneAnalyzer.ResolveSemanticRole(mat, physicalFlags, null, 0));
    }

    [Fact]
    public void PackContributingNativeLightsPreservesLinearAndHdrColorsAndSanitizesNonFinite()
    {
        var hdrDir = new NativeSceneLight(
            Guid.NewGuid(),
            "HdrLinearDir",
            SceneLightKind.Directional,
            Vector3.Zero,
            Quaternion.Identity,
            new Vector3(2.5f, 0.25f, 0.5f),
            Intensity: 1f);
        var hdrArea = new NativeSceneLight(
            Guid.NewGuid(),
            "HdrLinearArea",
            SceneLightKind.Area,
            new(0f, 4f, 0f),
            Quaternion.Identity,
            new Vector3(1.75f, 0.125f, 0.75f),
            Intensity: 2f,
            Range: 20f,
            AreaSize: new Vector2(2f, 2f),
            AimDistance: 10f);

        var gpuLights = new List<ModernV2NativeLightGpu>();
        var snapshot = new SceneLightingSnapshot([hdrDir, hdrArea]);
        ModernV2SceneAnalyzer.PackContributingNativeLights(snapshot, gpuLights);

        Assert.Equal(5, gpuLights.Count);

        // NativeSceneLight.Color is already linear RGB: preserve 0.25f without sRGB decoding (~0.0508f)
        // and preserve HDR channels > 1.0f without clamping to 1.0f.
        Assert.Equal(2.5f, gpuLights[0].ColorAndIntensity.X);
        Assert.Equal(0.25f, gpuLights[0].ColorAndIntensity.Y);
        Assert.Equal(0.5f, gpuLights[0].ColorAndIntensity.Z);

        for (int s = 1; s < 5; s++)
        {
            Assert.Equal(1.75f, gpuLights[s].ColorAndIntensity.X);
            Assert.Equal(0.125f, gpuLights[s].ColorAndIntensity.Y);
            Assert.Equal(0.75f, gpuLights[s].ColorAndIntensity.Z);
        }

        // SanitizeFiniteNonNegative preserves HDR (>1.0f) and linear values while clamping NaN/Inf/negative to 0f.
        Assert.Equal(
            new Vector3(2.5f, 0.25f, 0f),
            ModernV2SceneAnalyzer.SanitizeFiniteNonNegative(new Vector3(2.5f, 0.25f, float.NaN)));
        Assert.Equal(
            Vector3.Zero,
            ModernV2SceneAnalyzer.SanitizeFiniteNonNegative(new Vector3(-0.5f, float.PositiveInfinity, float.NegativeInfinity)));
    }

    [Fact]
    public void ResolvePhysicalStageCompatibilityMatchesModernV2AntialiasingRules()
    {
        var verts = new SceneVertex[]
        {
            new(new(-1f, -1f, 0f), -Vector3.UnitZ, Vector2.Zero),
            new(new( 1f, -1f, 0f), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 0f,  1f, 0f), -Vector3.UnitZ, Vector2.UnitY),
        };
        var cam = new SceneCamera(new(0f, 0f, -4f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 20f, VerticalFovDegrees: 45f, LeftHanded: true);
        var snap = new SceneSnapshot(verts, [0, 1, 2], [new SceneMaterial("Stage", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 4f)],
            [], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var style = new OriginalStyleScene(snap, [new OriginalStyleMaterialBinding(Vector3.One)],
            new OriginalStyleProfile(Vector3.One, Vector3.One, Matrix4x4.Identity));
        var stageScene = new OriginalFrameScene(style,
            materials: [new OriginalFrameMaterialFlags(true, true, false) { PhysicalStage = true }]);
        var caps = new D3D12RayGiCapabilities(false, true, 60, 0, false, false, true, true, false, null);

        // ModernV2 + SMAA / FXAA promotes PhysicalStage scenes to PathTracing(PhysicalWithStyledCharacters).
        var balancedV2 = new global::Yukiori.ViewOutput.ViewQualityOptions(Antialiasing: FrameAntialiasing.Smaa1X, PipelineMode: RenderPipelineMode.ModernV2);
        var promotedSmaa = global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(balancedV2, stageScene, () => caps);
        Assert.Equal(RenderPipelineMode.PathTracing, promotedSmaa.PipelineMode);
        Assert.Equal(PathTracingShadingMode.PhysicalWithStyledCharacters, promotedSmaa.EffectivePathTracing.ShadingMode);
        Assert.Equal(FrameAntialiasing.Off, promotedSmaa.Antialiasing);

        var perfV2 = new global::Yukiori.ViewOutput.ViewQualityOptions(Antialiasing: FrameAntialiasing.Fxaa, PipelineMode: RenderPipelineMode.ModernV2);
        var promotedFxaa = global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(perfV2, stageScene, () => caps);
        Assert.Equal(RenderPipelineMode.PathTracing, promotedFxaa.PipelineMode);

        // ModernV2 + TAA / MSAA / SSAA keeps ModernV2 intact without promoting.
        foreach (var kept in new[]
        {
            balancedV2 with { Antialiasing = FrameAntialiasing.Taa },
            balancedV2 with { Antialiasing = FrameAntialiasing.Msaa4X },
            balancedV2 with { SpatialSamples = 4 },
        })
        {
            Assert.Same(kept, global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(kept, stageScene, () => throw new InvalidOperationException()));
        }
    }

    [Fact]
    public void PackContributingNativeLightsBuildsShadowAtlasProjectionsAndTilesWhenCastShadowsEnabled()
    {
        var verts = new SceneVertex[]
        {
            new(new(-2f, -2f, 2f), -Vector3.UnitZ, Vector2.Zero),
            new(new( 2f, -2f, 2f), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 0f,  2f, 2f), -Vector3.UnitZ, Vector2.UnitY),
        };
        var cam = new SceneCamera(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 5f, 0.1f, 30f, VerticalFovDegrees: 45f, LeftHanded: true);
        var scene = new SceneSnapshot(verts, [0, 1, 2], [new SceneMaterial("Stage", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 4f)],
            [], Matrix4x4.Identity, cam, -Vector3.UnitZ);

        var lights = new[]
        {
            new NativeSceneLight(Guid.NewGuid(), "Unshadowed", SceneLightKind.Point, new(0f, 2f, -2f), Quaternion.Identity, Vector3.One, 1f, 10f, CastShadows: false),
            new NativeSceneLight(Guid.NewGuid(), "SpotShadow", SceneLightKind.Spot, new(1f, 2f, -3f), Quaternion.Identity, Vector3.One, 2f, 12f, OuterConeRadians: 0.6f, CastShadows: true),
            new NativeSceneLight(Guid.NewGuid(), "PointShadow", SceneLightKind.Point, new(0f, 1f, -2f), Quaternion.Identity, Vector3.One, 2f, 15f, CastShadows: true),
            new NativeSceneLight(Guid.NewGuid(), "AreaShadow", SceneLightKind.Area, new(0f, 3f, -2f), Quaternion.Identity, Vector3.One, 2f, 15f, CastShadows: true, AreaSize: new Vector2(1.5f, 1.5f)),
        };

        var gpuLights = new List<ModernV2NativeLightGpu>();
        var shadowMatrices = new List<Matrix4x4>();
        var shadowFaces = new List<ModernV2NativeShadowFace>();
        ModernV2SceneAnalyzer.PackContributingNativeLights(new SceneLightingSnapshot(lights), scene, gpuLights, shadowMatrices, shadowFaces);

        // 1 unshadowed + 1 spot + 1 point + 4 area samples = 7 GPU entries;
        // 1 spot face + 6 point faces + 24 area sample faces = 31 shadow matrices/faces.
        Assert.Equal(7, gpuLights.Count);
        Assert.Equal(31, shadowMatrices.Count);
        Assert.Equal(31, shadowFaces.Count);

        Assert.Equal(-1f, gpuLights[0].ShadowMeta.X);
        Assert.Equal(0f, gpuLights[1].ShadowMeta.X);
        Assert.Equal(0f, gpuLights[1].ShadowMeta.Y);
        Assert.Equal(1f, gpuLights[2].ShadowMeta.X);
        Assert.Equal(1f, gpuLights[2].ShadowMeta.Y);

        for (int s = 0; s < 4; s++)
        {
            var areaMeta = gpuLights[3 + s].ShadowMeta;
            Assert.Equal(7 + s * 6, areaMeta.X);
            Assert.Equal(7f, areaMeta.Y);
            Assert.Equal(s, areaMeta.W);
        }

        // Verify Area quadrants use 256x256 half-tiles whereas Spot/Point use 512x512 tiles.
        Assert.Equal(NativeLightShadowAtlasLayout.TileSize, shadowFaces[0].Size);
        Assert.Equal(NativeLightShadowAtlasLayout.TileSize, shadowFaces[1].Size);
        Assert.Equal(NativeLightShadowAtlasLayout.TileSize / 2, shadowFaces[7].Size);
    }
}
