// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Headless;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Rendering.D3D12;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class StageCAcceptanceAndDecouplingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static string FindRepoRoot([CallerFilePath] string sourceFilePath = "")
    {
        foreach (string? start in new[] { Path.GetDirectoryName(sourceFilePath), Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Yukiori.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException("Unable to locate repository root containing Yukiori.slnx.");
    }

    private static OriginalFrameScene CreateMinimalScene(
        Vector3? diffuse = null,
        Vector3? emission = null,
        OriginalFrameOptions? options = null,
        OriginalFrameMaterialFlags? materialFlags = null)
    {
        var diff = new Vector4(diffuse ?? new Vector3(0.8f, 0.8f, 0.8f), 1f);
        var vertices = new SceneVertex[]
        {
            new(new(-1f, -1f, 0f), -Vector3.UnitZ, new(0f, 0f)),
            new(new(0f, 1f, 0f), -Vector3.UnitZ, new(0.5f, 1f)),
            new(new(1f, -1f, 0f), -Vector3.UnitZ, new(1f, 0f)),
        };
        var indices = new uint[] { 0, 1, 2 };
        var mat = new SceneMaterial("mat0", 0, 3, diff, new Vector3(0.2f), new Vector3(0.3f), 8f)
        {
            Emission = emission ?? Vector3.Zero
        };
        var snapshot = new SceneSnapshot(vertices, indices, [mat], []);
        var flags = new[] { materialFlags ?? new OriginalFrameMaterialFlags(true, true, false) };
        return new OriginalFrameScene(new(snapshot, [new OriginalStyleMaterialBinding(Vector3.One)]), options: options ?? D3D12OriginalFrameTests.Options(), materials: flags);
    }

    [Fact]
    public void XAccessoryAdapter_ImportsNonZeroEmission_WhilePmxSceneAdapterDefaultsToZero()
    {
        const string xText =
            "xof 0303txt 0032\n" +
            "Mesh {\n" +
            "  3; 0.0;0.0;0.0;, 1.0;0.0;0.0;, 0.0;1.0;0.0;;\n" +
            "  1; 3;0,1,2;;\n" +
            "  MeshMaterialList {\n" +
            "    1; 1; 0;;\n" +
            "    Material glowing {\n" +
            "      0.8;0.6;0.4;1.0;; 10.0; 0.2;0.2;0.2;; 2.5;0.75;0.1;;\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        using var ms = new MemoryStream(Encoding.ASCII.GetBytes(xText));
        var doc = XTextReader.Read(ms);
        var adapted = XAccessoryAdapter.FromDocument(doc);
        Assert.Single(adapted.Frame.Surface.Snapshot.Materials);
        Assert.Equal(new Vector3(2.5f, 0.75f, 0.1f), adapted.Frame.Surface.Snapshot.Materials[0].Emission);

        var pmx = PmxReader.Read(Path.Combine(AppContext.BaseDirectory, "fixtures", "rich-w1-uv4.pmx"));
        var pmxAdapted = PmxSceneAdapter.FromRestPose(pmx);
        Assert.NotEmpty(pmxAdapted.Snapshot.Materials);
        Assert.All(pmxAdapted.Snapshot.Materials, m => Assert.Equal(Vector3.Zero, m.Emission));
    }

    [Fact]
    public void AutoEmissiveMath_ResolveEffectiveEmission_PreservesDarkAndMutatesNothing()
    {
        var dark = new SceneMaterial("dark", 0, 3, new Vector4(0.1f, 0.1f, 0.1f, 1f), Vector3.Zero, Vector3.Zero, 8f);
        var bright = new SceneMaterial("screen", 0, 3, new Vector4(0.9f, 0.85f, 0.8f, 1f), Vector3.Zero, Vector3.Zero, 8f);
        var authored = new SceneMaterial("led", 0, 3, new Vector4(0.1f, 0.1f, 0.1f, 1f), Vector3.Zero, Vector3.Zero, 8f)
        {
            Emission = new Vector3(3.0f, 1.5f, 0.5f)
        };

        // Disabled leaves dark and bright materials without authored emission untouched.
        var disabled = new AutoEmissiveOptions(Enabled: false, Intensity: 2.5f, Threshold: 0.4f);
        Assert.Equal(Vector3.Zero, AutoEmissiveMath.ResolveEffectiveEmission(dark, disabled));
        Assert.Equal(Vector3.Zero, AutoEmissiveMath.ResolveEffectiveEmission(bright, disabled));
        Assert.Equal(new Vector3(3.0f, 1.5f, 0.5f), AutoEmissiveMath.ResolveEffectiveEmission(authored, disabled));

        // Enabled promotes bright unmapped surface without mutating SceneMaterial.Emission, leaving dark untouched.
        var enabled = new AutoEmissiveOptions(Enabled: true, Intensity: 2.0f, Threshold: 0.65f);
        Assert.Equal(Vector3.Zero, AutoEmissiveMath.ResolveEffectiveEmission(dark, enabled));
        var resolvedBright = AutoEmissiveMath.ResolveEffectiveEmission(bright, enabled);
        Assert.Equal(new Vector3(1.8f, 1.7f, 1.6f), resolvedBright);
        Assert.Equal(Vector3.Zero, bright.Emission);
        Assert.Equal(new Vector3(3.0f, 1.5f, 0.5f), AutoEmissiveMath.ResolveEffectiveEmission(authored, enabled));
    }

    [Fact]
    public void D3D12ViewQuality_ResolveStylizedPolish_PropagatesExplicitBloomAndPreservesDefaultStylizedBloom()
    {
        var scene = CreateMinimalScene();
        var defaultMap = new D3D12SurfaceStyleMap(["mmd"]);
        var stylizedMap = new D3D12SurfaceStyleMap(["custom-stylized"]);

        // 1. Explicit Bloom works across both "mmd" and stylized presets and both ModernV2 & PathTracing.
        var explicitBloom = new BloomOptions(Enabled: true, Threshold: 1.4f, Intensity: 0.55f, Scatter: 0.75f);
        foreach (var mode in new[] { RenderPipelineMode.ModernV2, RenderPipelineMode.PathTracing })
        {
            foreach (var map in new[] { defaultMap, stylizedMap })
            {
                var q = new ViewQualityOptions(PipelineMode: mode) { Bloom = explicitBloom };
                var (_, bloom, _) = D3D12ViewQuality.ResolveStylizedPolish(true, scene, map, q);
                Assert.NotNull(bloom);
                Assert.True(bloom!.Enabled);
                Assert.Equal(1.4f, bloom.Threshold);
                Assert.Equal(0.55f, bloom.Intensity);
                Assert.Equal(0.75f, bloom.Scatter);
            }
        }

        // 2. Explicit Bloom disabled overrides even stylized preset default bloom.
        var offBloom = new BloomOptions(Enabled: false, Threshold: 1.0f, Intensity: 0.5f, Scatter: 0.5f);
        var (_, disabledBloom, _) = D3D12ViewQuality.ResolveStylizedPolish(
            true, scene, stylizedMap, new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2) { Bloom = offBloom });
        Assert.Null(disabledBloom);

        // 3. When quality.Bloom == null, !surfaceStyles.IsDefault in ModernV2 still uses D3D12StylizedPolishDefaults.Bloom,
        //    while "mmd" stays null.
        var (_, mmdDefaultBloom, _) = D3D12ViewQuality.ResolveStylizedPolish(
            true, scene, defaultMap, new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2));
        Assert.Null(mmdDefaultBloom);

        var (_, stylizedDefaultBloom, _) = D3D12ViewQuality.ResolveStylizedPolish(
            true, scene, stylizedMap, new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2));
        Assert.Equal(D3D12StylizedPolishDefaults.Bloom, stylizedDefaultBloom);
    }

    [Fact]
    public void PhysicalStageConflict_FlagsAllSixReasonsAndResolvesExplicitlyWithoutSilentDowngrade()
    {
        // Clean baseline has no conflict when PT is software-available.
        var clean = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            Upscaling: ViewUpscalingOptions.Off,
            TemporalUpscaling: ViewTemporalUpscalingOptions.Off,
            PipelineMode: RenderPipelineMode.ModernV2);
        var noConflict = ViewQualityCompatibility.EvaluatePhysicalStageConflict(clean, hasPhysicalStageMaterial: true, pathTracingSoftwareAvailable: true);
        Assert.False(noConflict.HasConflict);
        Assert.Equal(PhysicalStageConflictReasonKind.None, noConflict.ConflictReasonKind);

        var cases = new (ViewQualityOptions Quality, bool PtAvailable, PhysicalStageConflictReasonKind Expected, bool ExpectedAutoResolve)[]
        {
            (clean with { Antialiasing = FrameAntialiasing.Taa }, true, PhysicalStageConflictReasonKind.Taa, true),
            (clean with { Antialiasing = FrameAntialiasing.Msaa2X }, true, PhysicalStageConflictReasonKind.Msaa, true),
            (clean with { SpatialSamples = 2 }, true, PhysicalStageConflictReasonKind.SpatialSupersampling, true),
            (clean with { Upscaling = new ViewUpscalingOptions { Mode = ViewUpscalingMode.Fsr1 } }, true, PhysicalStageConflictReasonKind.SpatialUpscaling, true),
            (clean with { TemporalUpscaling = new ViewTemporalUpscalingOptions { Mode = ViewTemporalUpscalingMode.Fsr } }, true, PhysicalStageConflictReasonKind.TemporalUpscaling, true),
            (clean, false, PhysicalStageConflictReasonKind.PathTracingUnavailable, false),
        };

        foreach (var (quality, ptAvailable, expected, canAutoResolve) in cases)
        {
            var eval = ViewQualityCompatibility.EvaluatePhysicalStageConflict(quality, hasPhysicalStageMaterial: true, ptAvailable);
            Assert.True(eval.HasConflict);
            Assert.Equal(expected, eval.ConflictReasonKind);
            Assert.Equal(canAutoResolve, eval.CanAutoResolveByDisablingIncompatibleFeatures);
            Assert.False(string.IsNullOrWhiteSpace(eval.LocalizationKey));
            if (canAutoResolve)
            {
                var resolved = eval.CreateResolvedQuality(quality);
                var after = ViewQualityCompatibility.EvaluatePhysicalStageConflict(resolved, hasPhysicalStageMaterial: true, ptAvailable);
                Assert.False(after.HasConflict);
            }
        }

        // Absent PhysicalStage model, no conflict is reported.
        Assert.False(ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            clean with { Antialiasing = FrameAntialiasing.Taa }, hasPhysicalStageMaterial: false, pathTracingSoftwareAvailable: false).HasConflict);
    }

    [Fact]
    public void PresetJson_AndApplyTo_RoundTripBloomAutoEmissiveAndAllNineModernV2LightingFeedbackParams()
    {
        var modernV2 = new ViewModernV2Options(
            ToneMapping: ModernV2ToneMappingMode.AgX,
            ExposureEv: 0.75f,
            LightingFeedbackStrength: 1.25f,
            HairOnFaceShadow: false,
            HairOnFaceShadowStrength: 0.5f,
            EyeOverHairStencil: true,
            EyeOverHairOpacity: 0.7f,
            ContactShadow: false,
            ContactShadowStrength: 0.25f,
            PerCharacterShadow: true,
            SceneCsm: false,
            SphereNormalFace: false,
            SmoothNormalOutline: true,
            CharacterMipmaps: false,
            ChromaticAmbientTintStrength: 0.62f,
            AmbientFloorConvergence: 0.44f,
            DarkSceneAmbientFloor: 0.14f,
            RimStrength: 0.78f,
            TerminatorWarmBandStrength: 0.31f,
            ShadowHueShift: -0.15f,
            HairAnisotropicSpecularStrength: 0.88f,
            EnableToonMultiLightBanding: false,
            MultiLightMaxContribution: 1.75f);

        var bloom = new BloomOptions(Enabled: true, Threshold: 1.35f, Intensity: 0.48f, Scatter: 0.72f);
        var autoEmissive = new AutoEmissiveOptions(Enabled: true, Intensity: 2.75f, Threshold: 0.52f);
        var quality = new ViewQualityOptions(
            Gi: RayGiOptions.Off,
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = modernV2,
            Bloom = bloom,
            AutoEmissive = autoEmissive
        };

        var preset = new ViewOutputPresetDefinition(
            "stage-c-test",
            "Stage C Test",
            new ViewRenderRequest(1280, 720, quality),
            new ViewExportPreset(1920, 1080, new OfflineFrameRate(30), quality));

        byte[] json = ViewOutputPresetJson.Serialize(preset);
        var roundTripped = ViewOutputPresetJson.Deserialize(json);
        var rtQuality = roundTripped.Preview.Quality!;
        Assert.NotNull(rtQuality);

        Assert.Equal(bloom, rtQuality.Bloom);
        Assert.Equal(autoEmissive, rtQuality.AutoEmissive);
        Assert.Equal(modernV2, rtQuality.ModernV2);

        var applied = rtQuality.ApplyTo(null);
        Assert.Equal(bloom, applied.Bloom);
        Assert.Equal(autoEmissive, applied.AutoEmissive);
        Assert.NotNull(applied.ModernV2);
        Assert.Equal(bloom, applied.ModernV2!.Bloom);
        Assert.Equal(autoEmissive, applied.ModernV2.AutoEmissive);

        var fb = applied.ModernV2!.LightingFeedback;
        Assert.NotNull(fb);
        Assert.Equal(Math.Clamp(0.62f * 1.25f, 0f, 1f), fb!.ChromaticAmbientTintStrength, 4);
        Assert.Equal(0.44f, fb.AmbientFloorConvergence, 4);
        Assert.Equal(0.14f, fb.DarkSceneAmbientFloor, 4);
        Assert.Equal(Math.Clamp(0.78f * 1.25f, 0f, 2f), fb.RimStrength, 4);
        Assert.Equal(Math.Clamp(0.31f * 1.25f, 0f, 1f), fb.TerminatorWarmBandStrength, 4);
        Assert.Equal(-0.15f, fb.ShadowHueShift, 4);
        Assert.Equal(Math.Clamp(0.88f * 1.25f, 0f, 2f), fb.HairAnisotropicSpecularStrength, 4);
        Assert.False(fb.EnableToonMultiLightBanding);
        Assert.Equal(1.75f, fb.MultiLightMaxContribution, 4);
    }

    [Fact]
    public void EditorIndoorImportLighting_ForceRegenerate_ReplacesAutoLightsAndPreservesManualLights()
    {
        var scene = CreateMinimalScene();
        var stageId = Guid.NewGuid();
        var manualId = Guid.NewGuid();
        var autoOldId = Guid.NewGuid();

        var manualLight = new NativeSceneLight(
            manualId, "User Key Light", SceneLightKind.Point,
            new Vector3(0f, 5f, -5f), Quaternion.Identity, Vector3.One,
            Intensity: 2.0f, Range: 30f);

        var autoOldLight = new NativeSceneLight(
            autoOldId, "Old Auto Area Light", SceneLightKind.Area,
            new Vector3(0f, 4f, 0f), Quaternion.Identity, Vector3.One,
            Intensity: 3.2f, Range: 20f,
            Parent: new SceneLightParent(stageId, BoneIndex: null),
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]),
            AreaSize: new Vector2(2f, 2f),
            IsAutoGeneratedPhysicalStage: true);

        var snapshot = new SceneLightingSnapshot([manualLight, autoOldLight]);
        Assert.True(EditorIndoorImportLighting.IsAutoPhysicalStageLight(autoOldLight, stageId));
        Assert.False(EditorIndoorImportLighting.IsAutoPhysicalStageLight(manualLight, stageId));

        var cleaned = EditorIndoorImportLighting.RemoveAutoPhysicalStageLights(snapshot, stageId);
        Assert.Single(cleaned.Lights);
        Assert.Equal(manualId, cleaned.Lights[0].Id);

        var regenerated = EditorIndoorImportLighting.CreatePhysicalStageLights(
            scene, stageId, new Vector3(0f, 1f, 0f), snapshot, requestedCount: 2, intensity: 4.5f, forceRegenerate: true);
        Assert.Equal(2, regenerated.Count);
        Assert.All(regenerated, light =>
        {
            Assert.True(EditorIndoorImportLighting.IsAutoPhysicalStageLight(light, stageId));
            Assert.Equal(4.5f, light.Intensity, 3);
        });
    }

    [Fact]
    public void UiAxamlAndLocalization_ExposeExpectedStageCControlsAndKeysAcrossAllThreeLocales()
    {
        string root = FindRepoRoot();
        string appDir = Path.Combine(root, "src", "Mda.App");

        string previewAxaml = File.ReadAllText(Path.Combine(appDir, "EditorPreviewSettingsWindow.axaml"));
        foreach (string name in new[]
        {
            "PhysicalStageConflictBanner", "PhysicalStageConflictMessageText", "ResolvePhysicalStageConflictButton",
            "PreviewBloomEnabledBox", "PreviewBloomThresholdBox", "PreviewBloomIntensityBox", "PreviewBloomScatterBox",
            "PreviewAutoEmissiveEnabledBox", "PreviewAutoEmissiveIntensityBox", "PreviewAutoEmissiveThresholdBox",
            "V2ChromaticAmbientTintBox", "V2AmbientFloorConvergenceBox", "V2DarkSceneAmbientFloorBox",
            "V2RimStrengthBox", "V2TerminatorWarmBandBox", "V2ShadowHueShiftBox",
            "V2HairAnisotropicSpecularBox", "V2EnableToonMultiLightBandingCheckBox", "V2MultiLightMaxContributionBox"
        })
        {
            Assert.Contains($"Name=\"{name}\"", previewAxaml, StringComparison.Ordinal);
        }

        string lightAxaml = File.ReadAllText(Path.Combine(appDir, "EditorLightInspector.axaml"));
        foreach (string name in new[] { "GlobalEnvironmentInput", "GlobalExposureInput", "RegeneratePhysicalStageLightsButton" })
            Assert.Contains($"Name=\"{name}\"", lightAxaml, StringComparison.Ordinal);

        string outputAxaml = File.ReadAllText(Path.Combine(appDir, "OutputSettingsWindow.axaml"));
        foreach (string name in new[]
        {
            "OutputBloomBox", "OutputBloomThresholdBox", "OutputBloomIntensityBox", "OutputBloomScatterBox",
            "OutputAutoEmissiveBox", "OutputAutoEmissiveIntensityBox", "OutputAutoEmissiveThresholdBox"
        })
        {
            Assert.Contains($"Name=\"{name}\"", outputAxaml, StringComparison.Ordinal);
        }

        string modelPropsAxaml = File.ReadAllText(Path.Combine(appDir, "EditorModelPropertiesWindow.axaml"));
        Assert.Contains("Name=\"PhysicalStageEnvironment\"", modelPropsAxaml, StringComparison.Ordinal);

        string[] requiredKeys =
        [
            "Mda.Text.ModelProps.EmissionEnable",
            "Mda.Text.ModelProps.EmissionReset",
            "Mda.Text.ModelProps.EmissionRed",
            "Mda.Text.ModelProps.EmissionGreen",
            "Mda.Text.ModelProps.EmissionBlue",
            "Mda.Text.ModelProps.EmissionHint",
            "Mda.Text.Preview.PhysicalStageConflict.PathTracingUnavailable",
            "Mda.Text.Preview.PhysicalStageConflict.TemporalUpscaling",
            "Mda.Text.Preview.PhysicalStageConflict.SpatialUpscaling",
            "Mda.Text.Preview.PhysicalStageConflict.SpatialSupersampling",
            "Mda.Text.Preview.PhysicalStageConflict.Taa",
            "Mda.Text.Preview.PhysicalStageConflict.Msaa",
            "Mda.Text.Preview.PhysicalStageConflict.FixAction",
            "Mda.Text.Preview.PtShadingPhysicalWithStyledCharacters",
            "Mda.Text.Preview.BloomSection",
            "Mda.Text.Preview.BloomEnabledLabel",
            "Mda.Text.Preview.BloomThresholdLabel",
            "Mda.Text.Preview.BloomIntensityLabel",
            "Mda.Text.Preview.BloomScatterLabel",
            "Mda.Text.Preview.AutoEmissiveSection",
            "Mda.Text.Preview.AutoEmissiveEnabledLabel",
            "Mda.Text.Preview.AutoEmissiveIntensityLabel",
            "Mda.Text.Preview.AutoEmissiveThresholdLabel",
            "Mda.Text.Preview.V2ChromaticAmbientTintLabel",
            "Mda.Text.Preview.V2AmbientFloorConvergenceLabel",
            "Mda.Text.Preview.V2DarkSceneAmbientFloorLabel",
            "Mda.Text.Preview.V2RimStrengthLabel",
            "Mda.Text.Preview.V2TerminatorWarmBandLabel",
            "Mda.Text.Preview.V2ShadowHueShiftLabel",
            "Mda.Text.Preview.V2HairAnisotropicSpecularLabel",
            "Mda.Text.Preview.V2EnableToonMultiLightBandingLabel",
            "Mda.Text.Preview.V2MultiLightMaxContributionLabel",
            "Mda.Text.Context.Lighting.Global.EnvironmentStrength",
            "Mda.Text.Context.Lighting.Global.ExposureEv",
            "Mda.Text.Context.Lighting.Global.RegeneratePhysicalStageLights",
            "Mda.Text.Context.Lighting.Global.RegeneratePhysicalStageLightsHint"
        ];

        foreach (string locale in new[] { "zh-CN.json", "en.json", "ja.json" })
        {
            string locPath = Path.Combine(appDir, "Assets", "Localization", locale);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(locPath));
            var rootObj = doc.RootElement;
            foreach (string key in requiredKeys)
            {
                Assert.True(rootObj.TryGetProperty(key, out var val), $"Missing key '{key}' in {locale}");
                Assert.False(string.IsNullOrWhiteSpace(val.GetString()), $"Empty value for '{key}' in {locale}");
            }
        }
    }

    [Fact]
    public void Localization_PipelineHintsAndGiHelp_DoNotAdvertiseRetiredForwardOrClusteredPipelines()
    {
        string root = FindRepoRoot();
        string locDir = Path.Combine(root, "src", "Mda.App", "Assets", "Localization");

        string[] retiredLiterals =
        [
            "ClusteredForward",
            "Clustered Forward",
            "Clustered",
            "分簇前向",
            "经典前向",
            "フォワード",
            "クラスタード"
        ];
        var retiredForwardWord = new Regex(@"\bForward\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var localeExpectations = new (string FileName, string RequiredV2Token, string RequiredPtToken)[]
        {
            ("zh-CN.json", "V2", "路径追踪"),
            ("en.json", "V2", "Path Tracing"),
            ("ja.json", "V2", "パストレーシング"),
        };

        string[] targetKeys =
        [
            "Mda.Text.Preview.PipelineModeHint",
            "Mda.Text.Preview.Help.Cat.Gi.Body"
        ];

        foreach (var (fileName, requiredV2, requiredPt) in localeExpectations)
        {
            string locPath = Path.Combine(locDir, fileName);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(locPath));
            var rootObj = doc.RootElement;

            foreach (string key in targetKeys)
            {
                Assert.True(rootObj.TryGetProperty(key, out var val), $"Missing key '{key}' in {fileName}");
                string text = val.GetString() ?? "";
                Assert.False(string.IsNullOrWhiteSpace(text), $"Empty value for '{key}' in {fileName}");

                Assert.Contains(requiredV2, text, StringComparison.Ordinal);
                Assert.Contains(requiredPt, text, StringComparison.OrdinalIgnoreCase);

                foreach (string banned in retiredLiterals)
                {
                    Assert.DoesNotContain(banned, text, StringComparison.OrdinalIgnoreCase);
                }
                Assert.DoesNotMatch(retiredForwardWord, text);
            }
        }
    }

    [Fact]
    public void ModuleBoundaries_CoreHasZeroGpuGuiOrExternalDeps_AndNoD3D12InternalsVisibleTo()
    {
        string root = FindRepoRoot();
        string coreDir = Path.Combine(root, "src", "Yukiori.Core");
        var csproj = XDocument.Load(Path.Combine(coreDir, "Yukiori.Core.csproj"));

        Assert.Empty(csproj.Descendants("ProjectReference"));
        Assert.Empty(csproj.Descendants("PackageReference"));
        var ivtIncludes = csproj.Descendants("InternalsVisibleTo").Select(x => (string?)x.Attribute("Include") ?? "").ToArray();
        Assert.DoesNotContain(ivtIncludes, i => i.Contains("D3D12", StringComparison.OrdinalIgnoreCase)
            || i.Contains("D3D9", StringComparison.OrdinalIgnoreCase)
            || i.Contains("ViewOutput", StringComparison.OrdinalIgnoreCase)
            || string.Equals(i, "Mda.App", StringComparison.OrdinalIgnoreCase));

        foreach (string csFile in Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile);
            Assert.DoesNotContain("Vortice", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Avalonia", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Yukiori.Rendering.D3D12", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Mda.Rendering.D3D9", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Mda.ViewOutput", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Mmd.Modern.Rendering.D3D9", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Yukiori.ViewOutput", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Mda.App", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ModuleBoundaries_ModernAndClassicHaveZeroCrossReferences()
    {
        string root = FindRepoRoot();
        string[] modernDirs =
        [
            Path.Combine(root, "src", "Yukiori.Rendering.D3D12"),
            Path.Combine(root, "src", "Yukiori.ViewOutput.D3D12"),
        ];
        string[] classicDirs =
        [
            Path.Combine(root, "src", "Mda.Rendering.D3D9.Compatibility"),
            Path.Combine(root, "src", "Mda.ViewOutput.D3D9.Compatibility"),
        ];

        foreach (string dir in modernDirs)
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.csproj", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)))
            {
                string text = File.ReadAllText(file);
                Assert.DoesNotContain("D3D9.Compatibility", text, StringComparison.Ordinal);
            }
        }

        foreach (string dir in classicDirs)
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.csproj", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)))
            {
                string text = File.ReadAllText(file);
                Assert.DoesNotContain("Rendering.D3D12", text, StringComparison.Ordinal);
                Assert.DoesNotContain("ViewOutput.D3D12", text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ModuleBoundaries_AppHasZeroDirectD3D12DxgiOrClassicProjectReferences()
    {
        string root = FindRepoRoot();
        string appDir = Path.Combine(root, "src", "Mda.App");
        var csproj = XDocument.Load(Path.Combine(appDir, "Mda.App.csproj"));

        var projRefs = csproj.Descendants("ProjectReference").Select(x => (string?)x.Attribute("Include") ?? "").ToArray();
        Assert.DoesNotContain(projRefs, r => r.Contains("Rendering.D3D12", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projRefs, r => r.Contains("Rendering.D3D9.Compatibility", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projRefs, r => r.Contains("ViewOutput.D3D9.Compatibility", StringComparison.OrdinalIgnoreCase));

        var pkgRefs = csproj.Descendants("PackageReference").Select(x => (string?)x.Attribute("Include") ?? "").ToArray();
        Assert.DoesNotContain(pkgRefs, r => r.StartsWith("Vortice", StringComparison.OrdinalIgnoreCase));

        foreach (string csFile in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile);
            Assert.DoesNotContain("Yukiori.Rendering.D3D12", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Vortice.DXGI", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Mda.ViewOutput.D3D9.Compatibility", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Mda.Rendering.D3D9.Compatibility", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OutputSettingsWindow_SlidersHaveLocalizedAutomationNamesAndZeroEmptyNames()
    {
        string root = FindRepoRoot();
        string outputAxamlPath = Path.Combine(root, "src", "Mda.App", "OutputSettingsWindow.axaml");
        string raw = File.ReadAllText(outputAxamlPath);
        Assert.DoesNotContain("AutomationProperties.Name=\"\"", raw, StringComparison.Ordinal);

        var doc = XDocument.Load(outputAxamlPath);

        var sliders = doc.Descendants()
            .Where(e => e.Name.LocalName is "EditorValueSlider" or "Slider")
            .ToArray();
        Assert.True(sliders.Length >= 6, $"Expected at least 6 sliders in OutputSettingsWindow.axaml, found {sliders.Length}.");

        foreach (var slider in sliders)
        {
            Assert.False(string.IsNullOrWhiteSpace(AutomationName(slider)), $"Slider missing AutomationProperties.Name: {slider}");
        }

        Assert.Contains(sliders, slider => AutomationName(slider) == "{DynamicResource Mda.Text.a2846644a638}");
        foreach (var (name, resource) in new (string Name, string Resource)[]
        {
            ("OutputBloomThresholdBox", "BloomThresholdLabel"),
            ("OutputBloomIntensityBox", "BloomIntensityLabel"),
            ("OutputBloomScatterBox", "BloomScatterLabel"),
            ("OutputAutoEmissiveIntensityBox", "AutoEmissiveIntensityLabel"),
            ("OutputAutoEmissiveThresholdBox", "AutoEmissiveThresholdLabel")
        })
        {
            string expected = $"{{DynamicResource Mda.Text.Preview.{resource}}}";
            var input = Assert.Single(doc.Descendants(), e => (string?)e.Attribute("Name") == name);
            Assert.Equal(expected, AutomationName(input));
            Assert.Contains(sliders, slider => AutomationName(slider) == expected);
        }

        static string? AutomationName(XElement control) =>
            control.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value;
    }

    [Fact]
    public void Packaging_FormatsLicenseIsCopiedToBuildOutputAndListedInThirdPartyNotices()
    {
        string root = FindRepoRoot();
        string formatsDir = Path.Combine(root, "src", "Yukiori.Formats");
        string licensePath = Path.Combine(formatsDir, "LICENSE.MikuDanceStudio.txt");
        Assert.True(File.Exists(licensePath), $"Missing {licensePath}");
        string licenseText = File.ReadAllText(licensePath);
        Assert.Contains("MIT License", licenseText, StringComparison.Ordinal);
        Assert.Contains("MikuDanceStudio", licenseText, StringComparison.Ordinal);

        string notices = File.ReadAllText(Path.Combine(root, "THIRD_PARTY_NOTICES.md"));
        Assert.Contains("MikuDanceStudio", notices, StringComparison.Ordinal);
        Assert.Contains("LICENSE.MikuDanceStudio.txt", notices, StringComparison.Ordinal);

        string builtLicense = Path.Combine(AppContext.BaseDirectory, "LICENSE.MikuDanceStudio.txt");
        Assert.True(File.Exists(builtLicense), $"Expected LICENSE.MikuDanceStudio.txt in build output: {builtLicense}");
        Assert.Equal(licenseText, File.ReadAllText(builtLicense));
    }

    [Fact]
    public void Packaging_EditorClassicCompatHost_RejectsMislaidClassicDllsInRootAndNativeDir()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "mda-classic-host-neg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Valid classic-host/ layout resolves cleanly.
            string validDir = Path.Combine(tempRoot, "valid");
            string hostDir = Path.Combine(validDir, EditorClassicCompatHost.HostDirectory);
            Directory.CreateDirectory(hostDir);
            foreach (string file in EditorClassicCompatHost.RequiredManagedFiles)
                File.WriteAllBytes(Path.Combine(hostDir, file), [1]);
            Assert.Equal(Path.GetFullPath(hostDir), EditorClassicCompatHost.ResolveManagedHostDirectory(validDir, allowTestHostBaseFallback: false));

            // 2. Partial classic-host/ throws FileNotFoundException.
            string partialDir = Path.Combine(tempRoot, "partial");
            string partialHostDir = Path.Combine(partialDir, EditorClassicCompatHost.HostDirectory);
            Directory.CreateDirectory(partialHostDir);
            File.WriteAllBytes(Path.Combine(partialHostDir, EditorClassicCompatHost.ManagedViewOutputAssemblyFileName), [1]);
            Assert.Throws<FileNotFoundException>(() =>
                EditorClassicCompatHost.ResolveManagedHostDirectory(partialDir, allowTestHostBaseFallback: false));

            // 3. Misplaced Classic managed DLLs in runtimes/win-x64/native/ are rejected (both with and without classic-host/).
            foreach (string file in EditorClassicCompatHost.RequiredManagedFiles)
            {
                string badNativeDir = Path.Combine(tempRoot, "bad-native-" + file);
                string nativeRid = Path.Combine(badNativeDir, "runtimes", "win-x64", "native");
                Directory.CreateDirectory(nativeRid);
                File.WriteAllBytes(Path.Combine(nativeRid, file), [1]);
                var ex1 = Assert.Throws<InvalidDataException>(() =>
                    EditorClassicCompatHost.ResolveManagedHostDirectory(badNativeDir, allowTestHostBaseFallback: true));
                Assert.Contains("runtimes/win-x64/native/", ex1.Message, StringComparison.Ordinal);

                string badHostAndNative = Path.Combine(badNativeDir, EditorClassicCompatHost.HostDirectory);
                Directory.CreateDirectory(badHostAndNative);
                foreach (string h in EditorClassicCompatHost.RequiredManagedFiles)
                    File.WriteAllBytes(Path.Combine(badHostAndNative, h), [1]);
                Assert.Throws<InvalidDataException>(() =>
                    EditorClassicCompatHost.ResolveManagedHostDirectory(badNativeDir, allowTestHostBaseFallback: true));
            }

            // 4. Misplaced Classic managed DLLs at application root (outside test host) are rejected.
            foreach (string file in EditorClassicCompatHost.RequiredManagedFiles)
            {
                string badRootDir = Path.Combine(tempRoot, "bad-root-" + file);
                Directory.CreateDirectory(badRootDir);
                File.WriteAllBytes(Path.Combine(badRootDir, file), [1]);
                var ex2 = Assert.Throws<InvalidDataException>(() =>
                    EditorClassicCompatHost.ResolveManagedHostDirectory(badRootDir, allowTestHostBaseFallback: false));
                Assert.Contains("classic-host/", ex2.Message, StringComparison.Ordinal);

                string badRootWithHost = Path.Combine(badRootDir, EditorClassicCompatHost.HostDirectory);
                Directory.CreateDirectory(badRootWithHost);
                foreach (string h in EditorClassicCompatHost.RequiredManagedFiles)
                    File.WriteAllBytes(Path.Combine(badRootWithHost, h), [1]);
                Assert.Throws<InvalidDataException>(() =>
                    EditorClassicCompatHost.ResolveManagedHostDirectory(badRootDir, allowTestHostBaseFallback: false));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("Mda.ViewOutput.D3D9.Compatibility.dll")]
    [InlineData("runtimes/win-x64/native/Mda.Rendering.D3D9.Compatibility.dll")]
    public async Task Packaging_CiPackageInstallerScript_RejectsMislaidClassicDllsInRootAndNativeDir(string misplacedRelPath)
    {
        string root = FindRepoRoot();
        string scriptPath = Path.Combine(root, "scripts", "ci-package-installer.ps1");
        string tempRoot = Path.Combine(Path.GetTempPath(), "mda-ci-pkg-neg-" + Guid.NewGuid().ToString("N"));
        string publishDir = Path.Combine(tempRoot, "published");
        string stageDir = Path.Combine(tempRoot, "stage");
        string installerDir = Path.Combine(tempRoot, "installer");

        try
        {
            string[] exactFiles =
            [
                "Mda.App.exe", "Mda.App.dll", "Mda.App.deps.json",
                "Mda.App.runtimeconfig.json", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll",
                "System.Private.CoreLib.dll", "Yukiori.Rendering.D3D12.dll", "Yukiori.ViewOutput.D3D12.dll",
                "tools/dxc/dxc.exe", "tools/dxc/dxcompiler.dll", "tools/dxc/dxil.dll",
                "tools/ffmpeg/ffmpeg.exe", "tools/ffmpeg/ffprobe.exe",
                "tools/upscaling/installed.json",
                "mmd_bullet.dll", "mmd_bullet_soft.dll", "mmd_mikktspace.dll"
            ];
            foreach (string rel in exactFiles)
            {
                string full = Path.Combine(publishDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, [1]);
            }

            string misplacedFull = Path.Combine(publishDir, misplacedRelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(misplacedFull)!);
            File.WriteAllBytes(misplacedFull, [1]);

            var psi = new ProcessStartInfo("powershell")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-PublishedDirectory");
            psi.ArgumentList.Add(publishDir);
            psi.ArgumentList.Add("-Version");
            psi.ArgumentList.Add("1.0.0");
            psi.ArgumentList.Add("-StageDirectory");
            psi.ArgumentList.Add(stageDir);
            psi.ArgumentList.Add("-InstallerOutputDirectory");
            psi.ArgumentList.Add(installerDir);
            psi.ArgumentList.Add("-ModernOnly");

            using var process = Process.Start(psi)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            string combined = ((await stdout) + "\n" + (await stderr)).Replace('\\', '/');
            Assert.True(process.ExitCode != 0, combined);
            // Windows PowerShell wraps its error record at the console width, even with redirected streams.
            static string Unwrap(string text) => string.Concat(text.Where(ch => !char.IsWhiteSpace(ch)));
            Assert.Contains(Unwrap($"Classic managed assemblies must be under classic-host/; invalid path: {misplacedRelPath}"),
                Unwrap(combined), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ModernPmmAndPma_RejectOrdinaryXAccessoriesWithDiagnosticsAndWithoutWorkspaceCorruption()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "mda-modern-x-reject-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string priorLang = EditorLocalization.CurrentLanguage;
        try
        {
            EditorLocalization.SetLanguage("en");
            string pmxPath = Path.Combine(tempRoot, "actor.pmx");
            var rawTemplate = PmxReader.Read(Path.Combine(AppContext.BaseDirectory, "fixtures", "rich-w1-uv4.pmx"));
            var template = new PmxModel
            {
                Header = rawTemplate.Header,
                Name = "actor",
                EnglishName = "actor",
                Comment = "",
                EnglishComment = "",
                Vertices = rawTemplate.Vertices.Take(3).ToArray(),
                Faces = [new(0, 1, 2)],
                Textures = [],
                Materials =
                [
                    new()
                    {
                        Name = "mat0",
                        EnglishName = "mat0",
                        Diffuse = Vector4.One,
                        Specular = Vector3.Zero,
                        SpecularPower = 1f,
                        Ambient = Vector3.Zero,
                        EdgeColor = Vector4.Zero,
                        EdgeSize = 1f,
                        DrawMode = PmxDrawModeFlags.None,
                        TextureIndex = -1,
                        SphereTextureIndex = -1,
                        SphereMode = PmxSphereMode.None,
                        ToonMode = PmxToonMode.Common,
                        ToonTextureIndex = 0,
                        Memo = "",
                        FaceVertexCount = 3
                    }
                ],
                Bones = rawTemplate.Bones,
                Morphs = [],
                DisplayFrames = [],
                RigidBodies = [],
                Joints = [],
                SoftBodies = []
            };
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(template));

            string xPath = Path.Combine(tempRoot, "glow.x");
            File.WriteAllText(xPath,
                "xof 0303txt 0032\n" +
                "Mesh { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; " +
                "MeshMaterialList { 1; 1; 0;; Material { 0.8;0.8;0.8;1.0;; 1.0; 0;0;0;; 2.5;0.75;0.1;; } } }");

            static PmmString S(string text) => new(0, text, []);
            var pmm = new PmmDocument
            {
                AnsiCodePage = 932,
                PanelStates = new byte[7],
                OutputWidth = 640,
                OutputHeight = 480,
                CameraFov = 30f,
                Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
                Settings = new()
                {
                    PhysicsSimulationMode = 1,
                    EdgeColorRgb = [0, 0, 0],
                    UnknownMatrix = new byte[64],
                    CameraLookAtModelIndex = -1,
                    CameraLookAtBoneIndex = -1
                },
                Models =
                [
                    new()
                    {
                        Index = 0,
                        Name = S("actor"),
                        Path = S(pmxPath),
                        BoneNames = template.Bones.Select(b => S(b.Name)).ToArray(),
                        SelectedMorphIndices = [-1, -1, -1, -1],
                        Visible = true,
                        InitialBoneKeyframes = template.Bones.Select((_, i) => new PmmBoneKeyframe
                        {
                            ObjectIndex = i,
                            Rotation = Quaternion.Identity,
                            Interpolation = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(v => v).ToArray()
                        }).ToArray(),
                        InitialModelKeyframe = new() { Visible = true },
                        BoneStates = template.Bones.Select(_ => new PmmBoneState(0, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray()
                    }
                ],
                AccessoryNames = [S("glow")],
                Accessories =
                [
                    new()
                    {
                        Index = 0,
                        Name = S("glow"),
                        Path = S(xPath),
                        DrawOrderIndex = 0,
                        Scale = 1f,
                        OpacityAndVisibility = 1,
                        ParentModelIndex = -1,
                        ParentBoneIndex = -1,
                        InitialKeyframe = new() { Scale = 1f, OpacityAndVisibility = 1, ParentModelIndex = -1, ParentBoneIndex = -1 }
                    }
                ]
            };

            string pmmPath = Path.Combine(tempRoot, "with-accessory.pmm");
            File.WriteAllBytes(pmmPath, PmmWriter.ToBytes(pmm));

            // Create an active Modern workspace beforehand to prove rejection leaves it intact.
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(tempRoot, "cache") };
            var existingId = workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(template, pmxPath, Token), ModelRole.Character);
            string pmaPath = Path.Combine(tempRoot, "clean.pma");
            workspace.Save(pmaPath, Token);
            Assert.False(workspace.IsDirty);

            var plan = EditorProjectInterchange.PreparePmm(pmmPath, token: Token)
                .ConfirmRoles(new Dictionary<int, ModelPurpose> { [0] = new(ModelRole.Character) });
            var issues = EditorProjectInterchange.InspectPmmSupport(plan);
            string expectedDiag = EditorLocalization.Format("Mda.Text.PmmOrdinaryAccessoriesUnsupported", 1);
            Assert.Contains(expectedDiag, issues);

            var ex = Assert.Throws<NotSupportedException>(() =>
                EditorProjectInterchange.CreatePmmCandidate(
                    plan,
                    (m, t) => EditorProjectWorkspace.LoadModelAsset(m.Path, t),
                    EditorProjectWorkspace.CreatePhysicsProvider(),
                    token: Token));
            Assert.Contains(expectedDiag, ex.Message, StringComparison.Ordinal);

            // Active workspace remains clean and uncorrupted.
            Assert.False(workspace.IsDirty);
            Assert.Equal(existingId, Assert.Single(workspace.Session!.Objects).Id);
            Assert.Empty(workspace.Session.Accessories);

            // Modern .pma load rejects AccessoryPreparation explicitly without creating cache corruption.
            Assert.Throws<NotSupportedException>(() => PmaProjectStore.Load(
                pmaPath,
                Path.Combine(tempRoot, "pma-load-cache"),
                (p, t) => EditorProjectWorkspace.LoadModelAsset(p, t),
                EditorProjectWorkspace.CreatePhysicsProvider(),
                new PmaLoadOptions { AccessoryPreparation = (_, _) => null },
                Token));
        }
        finally
        {
            EditorLocalization.SetLanguage(priorLang);
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}

[Collection(QualityLoadingCollection.Name)]
public sealed class StageCEditorUiWiringTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "mda-stage-c-ui-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] CreateSolidPng2x2(byte r, byte g, byte b, byte a)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), 2);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR", ihdr);

        byte[] raw = [0, r, g, b, a, r, g, b, a, 0, r, g, b, a, r, g, b, a];
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();

        static void WriteChunk(Stream dst, string type, byte[] data)
        {
            Span<byte> buf4 = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buf4, data.Length);
            dst.Write(buf4);
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            dst.Write(typeBytes);
            dst.Write(data);
            uint crc = 0xFFFFFFFFu;
            foreach (byte val in typeBytes) crc = Step(crc, val);
            foreach (byte val in data) crc = Step(crc, val);
            BinaryPrimitives.WriteUInt32BigEndian(buf4, ~crc);
            dst.Write(buf4);

            static uint Step(uint c, byte v)
            {
                c ^= v;
                for (int bit = 0; bit < 8; bit++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
                return c;
            }
        }
    }

    private Guid AddPmxModel(EditorProjectWorkspace workspace, ModelRole role, bool? environmentIndoor = null, bool physicalStage = false)
    {
        string modelDir = Path.Combine(directory, "model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modelDir);
        File.WriteAllBytes(Path.Combine(modelDir, "tex0.png"), CreateSolidPng2x2(200, 180, 160, 255));
        var template = PmxReader.Read(Path.Combine(AppContext.BaseDirectory, "fixtures", "rich-w1-uv4.pmx"));
        PmxVertex MakeVertex(Vector3 pos, Vector2 uv) => new()
        {
            Position = pos,
            Normal = -Vector3.UnitZ,
            Uv = uv,
            AdditionalUvs = new Vector4[template.Header.AdditionalUvCount],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = 1f
        };
        var model = new PmxModel
        {
            Header = template.Header,
            Name = "stage-c-fixture",
            EnglishName = "stage-c-fixture",
            Comment = "",
            EnglishComment = "",
            Vertices = [MakeVertex(new(-1f, -1f, 0f), new(0f, 0f)), MakeVertex(new(0f, 1f, 0f), new(0.5f, 1f)), MakeVertex(new(1f, -1f, 0f), new(1f, 0f))],
            Faces = [new(0, 1, 2)],
            Textures = ["tex0.png"],
            Materials =
            [
                new()
                {
                    Name = "panel",
                    EnglishName = "panel",
                    Diffuse = new(0.8f, 0.8f, 0.8f, 1f),
                    Specular = new(0.2f),
                    SpecularPower = 8f,
                    Ambient = new(0.3f),
                    EdgeColor = new(0f, 0f, 0f, 1f),
                    EdgeSize = 1f,
                    DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
        string pmxPath = Path.Combine(modelDir, "model.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
        return workspace.AddModel(pmxPath, asset, new EditorModelImportOptions(
            new ModelPurpose(role, environmentIndoor, physicalStage),
            AddIndoorBasicLight: false,
            PhysicalStageLightCount: 0,
            AddCharacterFillLight: false));
    }

    [Fact]
    public async Task MaterialEmission_PersistsWithDefaultRole_AndResolvesHdrColorThroughJsonAndResolver()
        => await session.Dispatch(() =>
        {
            Directory.CreateDirectory(directory);
            string priorLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-emission") };
                Guid id = AddPmxModel(workspace, ModelRole.Prop);

                var vm = new EditorModelPropertiesViewModel(workspace, id);
                var mat = Assert.Single(vm.Materials);
                Assert.Equal(0, mat.RoleIndex);
                Assert.True(mat.SupportsEmission);
                Assert.False(mat.EmissionEnabled);

                mat.EmissionEnabled = true;
                mat.EmissionR = 4.5m;
                mat.EmissionG = 1.25m;
                mat.EmissionB = 0.5m;

                Assert.True(vm.TryCreate(out var draft), vm.ValidationMessage);
                Assert.NotNull(draft!.MaterialProfile);
                var row = Assert.Single(draft.MaterialProfile!.Materials);
                Assert.False(row.ExplicitRole);
                Assert.Equal(new Vector3(4.5f, 1.25f, 0.5f), row.EmissionColor);

                // Round-trip via JSON and resolve against OriginalFrameScene.
                byte[] encoded = D3D12MaterialBindingProfileJson.Encode(draft.MaterialProfile);
                var decoded = D3D12MaterialBindingProfileJson.Decode(encoded);
                var sourceObj = workspace.Session!.Objects.Single(o => o.Id == id);
                var resolved = D3D12MaterialBindingProfileResolver.Resolve(decoded, sourceObj.Source, id, "mmd", workspace.StyleCatalog);
                Assert.Single(resolved.MaterialEmissions);
                Assert.Equal(new Vector3(4.5f, 1.25f, 0.5f), resolved.MaterialEmissions[0].EmissionColor);

                var updatedScene = resolved.ApplyMaterialEmissions(sourceObj.Source);
                Assert.Equal(new Vector3(4.5f, 1.25f, 0.5f), updatedScene.Surface.Snapshot.Materials[0].Emission);

                // Apply to workspace and reopen VM: emission override persists.
                workspace.ApplyModelProperties(draft);
                var reopened = new EditorModelPropertiesViewModel(workspace, id);
                var reopenedMat = Assert.Single(reopened.Materials);
                Assert.Equal(0, reopenedMat.RoleIndex);
                Assert.True(reopenedMat.EmissionEnabled);
                Assert.Equal(4.5m, reopenedMat.EmissionR);
                Assert.Equal(1.25m, reopenedMat.EmissionG);
                Assert.Equal(0.5m, reopenedMat.EmissionB);

                // Disabling emission removes the override cleanly.
                reopenedMat.EmissionEnabled = false;
                Assert.True(reopened.TryCreate(out var clearedDraft), reopened.ValidationMessage);
                Assert.Null(clearedDraft!.MaterialProfile);
            }
            finally
            {
                EditorLocalization.SetLanguage(priorLang);
            }
        }, Token);

    [Fact]
    public async Task PostImportPhysicalStageToggle_PersistsWithoutIndoorStripping()
        => await session.Dispatch(() =>
        {
            Directory.CreateDirectory(directory);
            string priorLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-stage") };
                Guid id = AddPmxModel(workspace, ModelRole.Environment, environmentIndoor: true, physicalStage: false);

                var vm = new EditorModelPropertiesViewModel(workspace, id);
                Assert.True(vm.IsEnvironment);
                Assert.True(vm.SupportsPhysicalStage);
                Assert.True(vm.IsIndoorEnvironment);
                Assert.False(vm.IsPhysicalStage);

                // Toggling IsPhysicalStage clears IsIndoorEnvironment and persists cleanly.
                vm.IsPhysicalStage = true;
                Assert.False(vm.IsIndoorEnvironment);
                Assert.True(vm.TryCreate(out var draft), vm.ValidationMessage);
                workspace.ApplyModelProperties(draft!);

                var purpose = workspace.Session!.GetModelPurpose(id);
                Assert.True(purpose.PhysicalStage);
                Assert.Null(purpose.EnvironmentIndoor);

                // Editing unrelated properties afterwards preserves PhysicalStage.
                var vm2 = new EditorModelPropertiesViewModel(workspace, id);
                Assert.True(vm2.IsPhysicalStage);
                vm2.Scale = 2m;
                Assert.True(vm2.TryCreate(out var scaleDraft), vm2.ValidationMessage);
                workspace.ApplyModelProperties(scaleDraft!);
                Assert.True(workspace.Session.GetModelPurpose(id).PhysicalStage);

                // Toggling PhysicalStage off persists false.
                var vm3 = new EditorModelPropertiesViewModel(workspace, id);
                vm3.IsPhysicalStage = false;
                Assert.True(vm3.TryCreate(out var offDraft), vm3.ValidationMessage);
                workspace.ApplyModelProperties(offDraft!);
                Assert.False(workspace.Session.GetModelPurpose(id).PhysicalStage);
            }
            finally
            {
                EditorLocalization.SetLanguage(priorLang);
            }
        }, Token);

    [Fact]
    public async Task PreviewAndOutputViewModels_WireBloomAutoEmissiveConflictResolutionAndPtStyledMode()
        => await session.Dispatch(() =>
        {
            Directory.CreateDirectory(directory);
            string priorLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                var ptCapable = new EditorPreviewCapabilities(
                    Gi: new ViewRayGiCapabilitiesSnapshot(Compute: true, ShaderModel: 60, CompilerAvailable: true, SoftwareAvailable: true, HardwareAvailable: false));

                // 1. Preview ViewModel with PhysicalStage material + TAA shows conflict and resolves cleanly.
                var initialTaa = new ViewQualityOptions(
                    Antialiasing: FrameAntialiasing.Taa,
                    SpatialSamples: 1,
                    PipelineMode: RenderPipelineMode.ModernV2);
                var previewVm = new EditorPreviewSettingsViewModel(
                    initialTaa,
                    capabilities: ptCapable,
                    persistCustomPresets: false,
                    hasPhysicalStageMaterial: true);

                Assert.True(previewVm.HasPhysicalStageConflict);
                Assert.True(previewVm.CanResolvePhysicalStageConflict);
                Assert.False(string.IsNullOrWhiteSpace(previewVm.PhysicalStageConflictMessage));

                previewVm.ResolvePhysicalStageConflict();
                Assert.False(previewVm.HasPhysicalStageConflict);

                // 2. Preview ViewModel exposes PhysicalWithStyledCharacters + Bloom + AutoEmissive + 9 V2 feedback options.
                Assert.Equal(3, previewVm.PtShadingModeChoices.Count);
                previewVm.PtShadingModeIndex = 2; // PathTracingShadingMode.PhysicalWithStyledCharacters
                previewVm.BloomEnabled = true;
                previewVm.BloomThreshold = 1.4m;
                previewVm.BloomIntensity = 0.6m;
                previewVm.BloomScatter = 0.8m;
                previewVm.AutoEmissiveEnabled = true;
                previewVm.AutoEmissiveIntensity = 3.1m;
                previewVm.AutoEmissiveThreshold = 0.42m;
                previewVm.V2ChromaticAmbientTintStrength = 0.55m;
                previewVm.V2AmbientFloorConvergence = 0.4m;
                previewVm.V2DarkSceneAmbientFloor = 0.12m;
                previewVm.V2RimStrength = 0.65m;
                previewVm.V2TerminatorWarmBandStrength = 0.28m;
                previewVm.V2ShadowHueShift = -0.1m;
                previewVm.V2HairAnisotropicSpecularStrength = 0.72m;
                previewVm.V2EnableToonMultiLightBanding = false;
                previewVm.V2MultiLightMaxContribution = 1.5m;

                Assert.True(previewVm.TryCreate(out var builtPreview), previewVm.ValidationMessage);
                Assert.Equal(PathTracingShadingMode.PhysicalWithStyledCharacters, builtPreview!.EffectivePathTracing.ShadingMode);
                Assert.Equal(new BloomOptions(true, 1.4f, 0.6f, 0.8f), builtPreview.Bloom);
                Assert.Equal(new AutoEmissiveOptions(true, 3.1f, 0.42f), builtPreview.AutoEmissive);
                Assert.Equal(0.55f, builtPreview.EffectiveModernV2.ChromaticAmbientTintStrength, 4);
                Assert.Equal(0.4f, builtPreview.EffectiveModernV2.AmbientFloorConvergence, 4);
                Assert.Equal(0.12f, builtPreview.EffectiveModernV2.DarkSceneAmbientFloor, 4);
                Assert.Equal(0.65f, builtPreview.EffectiveModernV2.RimStrength, 4);
                Assert.Equal(0.28f, builtPreview.EffectiveModernV2.TerminatorWarmBandStrength, 4);
                Assert.Equal(-0.1f, builtPreview.EffectiveModernV2.ShadowHueShift, 4);
                Assert.Equal(0.72f, builtPreview.EffectiveModernV2.HairAnisotropicSpecularStrength, 4);
                Assert.False(builtPreview.EffectiveModernV2.EnableToonMultiLightBanding);
                Assert.Equal(1.5f, builtPreview.EffectiveModernV2.MultiLightMaxContribution, 4);

                // 3. When software PT is unavailable, PhysicalStage reports non-auto-resolvable conflict.
                var noPtCap = new EditorPreviewCapabilities(
                    Gi: new ViewRayGiCapabilitiesSnapshot(Compute: true, ShaderModel: 60, CompilerAvailable: true, SoftwareAvailable: false, HardwareAvailable: false));
                var noPtVm = new EditorPreviewSettingsViewModel(
                    new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, SpatialSamples: 1),
                    capabilities: noPtCap,
                    persistCustomPresets: false,
                    hasPhysicalStageMaterial: true);
                Assert.True(noPtVm.HasPhysicalStageConflict);
                Assert.False(noPtVm.CanResolvePhysicalStageConflict);

                // 4. OutputSettingsViewModel wires Bloom and AutoEmissive.
                var outputVm = new OutputSettingsViewModel(defaultQuality: new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, SpatialSamples: 1))
                {
                    Destination = Path.Combine(directory, "stage-c-out.mp4"),
                    BloomEnabled = true,
                    BloomThreshold = 1.25m,
                    BloomIntensity = 0.5m,
                    BloomScatter = 0.7m,
                    AutoEmissiveEnabled = true,
                    AutoEmissiveIntensity = 2.4m,
                    AutoEmissiveThreshold = 0.55m
                };
                Assert.True(outputVm.TryCreate(out var outputDraft), outputVm.ValidationMessage);
                Assert.Equal(new BloomOptions(true, 1.25f, 0.5f, 0.7f), outputDraft!.Preset.Export.Quality!.Bloom);
                Assert.Equal(new AutoEmissiveOptions(true, 2.4f, 0.55f), outputDraft.Preset.Export.Quality.AutoEmissive);
            }
            finally
            {
                EditorLocalization.SetLanguage(priorLang);
            }
        }, Token);

    [Fact]
    public async Task PreviewSettingsViewModel_PhysicalStageBannerDetectsAndResolvesInheritedSceneMultiConflict()
        => await session.Dispatch(() =>
        {
            string priorLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                var ptCapable = new EditorPreviewCapabilities(
                    Gi: new ViewRayGiCapabilitiesSnapshot(Compute: true, ShaderModel: 60, CompilerAvailable: true, SoftwareAvailable: true, HardwareAvailable: false),
                    SpatialUpscalingAvailable: true,
                    FsrStatus: ViewFsrRuntimeStatus.Executed);

                var cases = new (FrameAntialiasing InheritedAa, ViewUpscalingOptions? Upscaling, ViewTemporalUpscalingOptions? Temporal)[]
                {
                    (FrameAntialiasing.Taa, new ViewUpscalingOptions { Mode = ViewUpscalingMode.Fsr1 }, ViewTemporalUpscalingOptions.Off),
                    (FrameAntialiasing.Msaa4X, ViewUpscalingOptions.Off, new ViewTemporalUpscalingOptions { Mode = ViewTemporalUpscalingMode.Fsr }),
                };

                foreach (var (inheritedAa, upscaling, temporal) in cases)
                {
                    var inheritedQuality = new ViewQualityOptions(
                        Antialiasing: null,
                        SpatialSamples: null,
                        Upscaling: upscaling,
                        TemporalUpscaling: temporal,
                        PipelineMode: RenderPipelineMode.ModernV2);

                    var vm = new EditorPreviewSettingsViewModel(
                        inheritedQuality,
                        capabilities: ptCapable,
                        persistCustomPresets: false,
                        hasPhysicalStageMaterial: true)
                    {
                        InheritedAntialiasing = inheritedAa,
                        InheritedSpatialSamples = 4
                    };

                    Assert.True(vm.HasPhysicalStageConflict);
                    Assert.True(vm.CanResolvePhysicalStageConflict);
                    Assert.False(string.IsNullOrWhiteSpace(vm.PhysicalStageConflictMessage));

                    vm.ResolvePhysicalStageConflict();
                    Assert.False(vm.HasPhysicalStageConflict);
                    Assert.True(vm.TryCreate(out var resolved), vm.ValidationMessage);
                    Assert.Equal(FrameAntialiasing.Off, resolved!.Antialiasing);
                    Assert.Equal(1, resolved.SpatialSamples);
                    Assert.Equal(ViewUpscalingMode.Off, resolved.EffectiveUpscaling.Mode);
                    Assert.Equal(ViewTemporalUpscalingMode.Off, resolved.EffectiveTemporalUpscaling.Mode);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(priorLang);
            }
        }, Token);

    [Fact]
    public async Task DiskPmaRoundTrip_PreservesDarkSceneFloorBoundariesAndMaxEnvironmentStrength()
        => await session.Dispatch(() =>
        {
            Directory.CreateDirectory(directory);
            string pmaPath = Path.Combine(directory, "dark-floor-env4.pma");

            using (var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-env-save") })
            {
                var stageId = AddPmxModel(workspace, ModelRole.Environment, environmentIndoor: null, physicalStage: true);
                Assert.True(workspace.Session!.GetModelPurpose(stageId).PhysicalStage);
                workspace.SetSkyEnvironment(new Yukiori.Plugins.Contracts.SkyEnvironmentConfig(Enabled: true, EnvironmentId: "test-sky"));
                var lightVm = new EditorLightingViewModel(workspace.Session.Lighting);
                lightVm.EnvironmentStrength = 4m;
                Assert.True(lightVm.TryCreate(out var lightDraft), lightVm.ValidationMessage);
                workspace.EditLighting(lightDraft!);
                Assert.Equal(4f, workspace.Session.Lighting.Settings.EnvironmentStrength);

                workspace.Save(pmaPath, Token);
            }

            using (var reopened = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-env-open") })
            {
                reopened.Open(pmaPath, Token);
                Assert.Equal(4f, reopened.Session!.Lighting.Settings.EnvironmentStrength);
                Assert.True(reopened.SkyEnvironment.Enabled);
                Assert.Equal("test-sky", reopened.SkyEnvironment.EnvironmentId);

                foreach (float floor in new[] { 0.34f, 0.35f, 0.5f })
                {
                    var quality = new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2)
                    {
                        ModernV2 = ViewModernV2Options.Default with { DarkSceneAmbientFloor = floor }
                    };
                    var vm = new EditorPreviewSettingsViewModel(quality, persistCustomPresets: false);
                    Assert.True(vm.TryCreate(out var built), vm.ValidationMessage);
                    Assert.Equal(floor, built!.EffectiveModernV2.DarkSceneAmbientFloor, 4);

                    var applied = built.ApplyTo(reopened.Session.Objects[0].Source.Options);
                    Assert.Equal(floor, applied.ModernV2!.EffectiveLightingFeedback.DarkSceneAmbientFloor, 4);
                }
            }
        }, Token);

    [Fact]
    public async Task DiskPmaRoundTrip_AutoGeneratedStageLights_DuplicateClearsProvenance_AndRegeneratePreservesManualCopies()
        => await session.Dispatch(() =>
        {
            Directory.CreateDirectory(directory);
            string pma1 = Path.Combine(directory, "stage-lights-1.pma");
            string pma2 = Path.Combine(directory, "stage-lights-2.pma");

            Guid stageId;
            Guid[] initialAutoIds;
            using (var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-lights-1") })
            {
                stageId = AddStageRoomWithAutoLights(workspace);
                initialAutoIds = workspace.Session!.Lighting.Lights
                    .Where(l => EditorIndoorImportLighting.IsAutoPhysicalStageLight(l, stageId))
                    .Select(l => l.Id)
                    .ToArray();
                Assert.NotEmpty(initialAutoIds);
                workspace.Save(pma1, Token);
            }

            Guid copiedId;
            Guid manualPointId;
            using (var reopened1 = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-lights-2") })
            {
                reopened1.Open(pma1, Token);
                var loadedLights = reopened1.Session!.Lighting.Lights;
                Assert.Equal(initialAutoIds, loadedLights.Where(l => l.IsAutoGeneratedPhysicalStage).Select(l => l.Id));

                // Duplicate one auto-generated light -> copy must clear IsAutoGeneratedPhysicalStage.
                var lightingVm = new EditorLightingViewModel(reopened1.Session.Lighting, initialAutoIds[0])
                {
                    IsModernWorkspace = true,
                    HasPhysicalStageModels = true
                };
                Assert.True(lightingVm.DuplicateSelection(), lightingVm.ValidationMessage);
                Assert.True(lightingVm.TryCreate(out var dupDraft), lightingVm.ValidationMessage);
                reopened1.EditLighting(dupDraft!);

                var copied = reopened1.Session.Lighting.Lights.Single(l => !initialAutoIds.Contains(l.Id));
                copiedId = copied.Id;
                Assert.False(copied.IsAutoGeneratedPhysicalStage);

                // Also add an unrelated manual Point light targeting the stage (non-zero ReceiverMask(stageId)).
                var manualPoint = new NativeSceneLight(
                    Guid.NewGuid(), "Manual Stage Fill", SceneLightKind.Point,
                    new Vector3(1f, 2f, -2f), Quaternion.Identity, Vector3.One,
                    Intensity: 2.0f, Range: 25f,
                    Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]));
                manualPointId = manualPoint.Id;
                reopened1.Edit(edit => edit.Lighting.Add(manualPoint));
                reopened1.Save(pma2, Token);
            }

            using (var reopened2 = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-lights-3") })
            {
                reopened2.Open(pma2, Token);
                int regenCount = reopened2.RegeneratePhysicalStageLights();
                Assert.True(regenCount > 0, "Regenerate must still generate stageBudget lights even when manual lights target the stage.");

                var afterRegen = reopened2.Session!.Lighting.Lights;
                // Old auto lights are gone; manual copy and manual point light survive; new auto lights have provenance true.
                foreach (var oldAutoId in initialAutoIds)
                    Assert.DoesNotContain(afterRegen, l => l.Id == oldAutoId);

                var preservedCopy = Assert.Single(afterRegen, l => l.Id == copiedId);
                Assert.False(preservedCopy.IsAutoGeneratedPhysicalStage);
                var preservedManualPoint = Assert.Single(afterRegen, l => l.Id == manualPointId);
                Assert.False(preservedManualPoint.IsAutoGeneratedPhysicalStage);

                var newAutoLights = afterRegen.Where(l => EditorIndoorImportLighting.IsAutoPhysicalStageLight(l, stageId)).ToArray();
                Assert.Equal(regenCount, newAutoLights.Length);

                // Resave & reopen once more to confirm regenerated provenance persists on disk.
                reopened2.Save(pma2, Token);
            }

            using var reopened3 = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-lights-4") };
            reopened3.Open(pma2, Token);
            Assert.Contains(reopened3.Session!.Lighting.Lights, l => l.Id == copiedId && !l.IsAutoGeneratedPhysicalStage);
            Assert.Contains(reopened3.Session.Lighting.Lights, l => l.Id == manualPointId && !l.IsAutoGeneratedPhysicalStage);
            Assert.Contains(reopened3.Session.Lighting.Lights, l => l.IsAutoGeneratedPhysicalStage);
        }, Token);

    [Fact]
    public async Task DiskPmaRoundTrip_HdrEmissiveBounds_EditsZeroToHundredAndPreservesLegacyAboveHundred()
        => await session.Dispatch(() =>
        {
            Directory.CreateDirectory(directory);
            string priorLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string pmaPath = Path.Combine(directory, "hdr-emission.pma");
                Guid id;
                using (var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-hdr-1") })
                {
                    id = AddTwoMaterialPmxModel(workspace);
                    var source = workspace.Session!.Objects.Single(o => o.Id == id).Source;
                    var layout = D3D12MaterialBindingLayout.Capture(source);
                    var legacyProfile = new D3D12MaterialBindingProfile(
                        "legacy.hdr",
                        "Legacy HDR",
                        layout.Fingerprint,
                        [
                            D3D12MaterialBindingProfileRow.Create(0, ViewCharacterMaterialRole.Body, explicitRole: false,
                                emissionColor: new Vector3(250f, 150f, 50f))
                        ]);
                    workspace.MaterialBindings[id] = legacyProfile;
                    workspace.Save(pmaPath, Token);
                }

                // Reopen: legacy > 100 displays cleanly via EmissionUiMaximum and survives unrelated edits verbatim.
                using (var reopened = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-hdr-2") })
                {
                    reopened.Open(pmaPath, Token);
                    var vm = new EditorModelPropertiesViewModel(reopened, id);
                    var mat0 = vm.Materials[0];
                    var mat1 = vm.Materials[1];
                    Assert.Equal(250m, mat0.EmissionUiMaximum);
                    Assert.True(mat0.EmissionEnabled);
                    Assert.Equal(250m, mat0.EmissionR);
                    Assert.Equal(150m, mat0.EmissionG);
                    Assert.Equal(50m, mat0.EmissionB);

                    // Edit unrelated property + edit mat1 within [0..100] without editing mat0 emission.
                    vm.Scale = 1.5m;
                    mat1.EmissionEnabled = true;
                    mat1.EmissionR = 100m;
                    mat1.EmissionG = 42.5m;
                    mat1.EmissionB = 0m;
                    Assert.True(vm.TryCreate(out var draft), vm.ValidationMessage);
                    reopened.ApplyModelProperties(draft!);
                    reopened.Save(pmaPath, Token);
                }

                using (var reopened2 = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-hdr-3") })
                {
                    reopened2.Open(pmaPath, Token);
                    var profile = reopened2.MaterialBindings[id];
                    Assert.Equal(new Vector3(250f, 150f, 50f), profile.Materials.Single(r => r.LocalMaterialIndex == 0).EmissionColor);
                    Assert.Equal(new Vector3(100f, 42.5f, 0f), profile.Materials.Single(r => r.LocalMaterialIndex == 1).EmissionColor);

                    // Per-channel validation allows updating one channel cleanly while preserving unrelated >100 legacy channels.
                    var vm2 = new EditorModelPropertiesViewModel(reopened2, id);
                    vm2.Materials[0].EmissionR = 100.5m;
                    Assert.False(vm2.TryCreate(out _));
                    vm2.Materials[0].EmissionR = 99.5m;
                    Assert.True(vm2.TryCreate(out var singleEditedDraft), vm2.ValidationMessage);
                    Assert.Equal(new Vector3(99.5f, 150f, 50f), singleEditedDraft!.MaterialProfile!.Materials.Single(r => r.LocalMaterialIndex == 0).EmissionColor);

                    // Explicitly editing G above 100 still fails validation; bringing G within [0..100] succeeds.
                    vm2.Materials[0].EmissionG = 101m;
                    Assert.False(vm2.TryCreate(out _));
                    vm2.Materials[0].EmissionG = 80m;
                    Assert.True(vm2.TryCreate(out var boundedDraft), vm2.ValidationMessage);
                    reopened2.ApplyModelProperties(boundedDraft!);
                    reopened2.Save(pmaPath, Token);
                }

                using var reopened3 = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache-hdr-4") };
                reopened3.Open(pmaPath, Token);
                Assert.Equal(new Vector3(99.5f, 80f, 50f), reopened3.MaterialBindings[id].Materials.Single(r => r.LocalMaterialIndex == 0).EmissionColor);
            }
            finally
            {
                EditorLocalization.SetLanguage(priorLang);
            }
        }, Token);

    [Fact]
    public async Task DiskPmcRoundTrip_ClassicXAccessory_SaveReopenAndMaterialReloadPreservesNonZeroEmission()
        => await session.Dispatch(async () =>
        {
            Directory.CreateDirectory(directory);
            string classicDir = Path.Combine(directory, "classic-x");
            Directory.CreateDirectory(classicDir);

            string pmxPath = Path.Combine(classicDir, "actor.pmx");
            var template = PmxReader.Read(Path.Combine(AppContext.BaseDirectory, "fixtures", "rich-w1-uv4.pmx"));
            var actorModel = new PmxModel
            {
                Header = template.Header,
                Name = "classic actor",
                EnglishName = "",
                Comment = "",
                EnglishComment = "",
                Vertices = template.Vertices.Take(3).ToArray(),
                Faces = [new(0, 1, 2)],
                Textures = ["diffuse.png"],
                Materials =
                [
                    new()
                    {
                        Name = "mat0",
                        EnglishName = "",
                        Diffuse = Vector4.One,
                        Specular = Vector3.Zero,
                        SpecularPower = 1f,
                        Ambient = Vector3.Zero,
                        DrawMode = PmxDrawModeFlags.DrawEdge,
                        EdgeColor = Vector4.One,
                        EdgeSize = 1f,
                        TextureIndex = 0,
                        SphereTextureIndex = -1,
                        SphereMode = PmxSphereMode.None,
                        ToonMode = PmxToonMode.Common,
                        ToonTextureIndex = 0,
                        Memo = "",
                        FaceVertexCount = 3
                    }
                ],
                Bones = template.Bones,
                Morphs = [],
                DisplayFrames = [],
                RigidBodies = [],
                Joints = [],
                SoftBodies = []
            };
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(actorModel));
            File.WriteAllBytes(Path.Combine(classicDir, "diffuse.png"), CreateSolidPng2x2(200, 180, 160, 255));
            byte[] toonBytes = CreateSolidPng2x2(255, 255, 255, 255);

            string accDir = Path.Combine(classicDir, "acc");
            Directory.CreateDirectory(accDir);
            string accTexPath = Path.Combine(accDir, "tex.png");
            File.WriteAllBytes(accTexPath, CreateSolidPng2x2(40, 80, 120, 255));
            string xPath = Path.Combine(accDir, "glow.x");
            static string BuildXText(float r, float g, float b) =>
                $"xof 0303txt 0032\nMesh {{ 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; " +
                $"MeshMaterialList {{ 1; 1; 0;; Material {{ 1;1;1;1;; 1; 0;0;0;; {r.ToString(System.Globalization.CultureInfo.InvariantCulture)};{g.ToString(System.Globalization.CultureInfo.InvariantCulture)};{b.ToString(System.Globalization.CultureInfo.InvariantCulture)};; TextureFilename {{ \"tex.png\"; }} }} }} }}";
            File.WriteAllText(xPath, BuildXText(2.5f, 0.75f, 0.1f));

            var composition = new SceneCompositionEditor();
            var asset = EditorProjectWorkspace.CreateModelAsset(actorModel, pmxPath, Token);
            Guid actorId = composition.Add("actor", pmxPath, ModelRole.Character, asset.Source).Id;
            var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedPackageResources(actorId, toonBytes), Token)!;
            asset = seed.Apply(actorId, asset, pmxPath, Token);
            composition.ReplaceMaterialSource(actorId, asset.Source);
            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = actorModel.Name }, "motion.vmd");
            var acc = new SceneProjectAccessory(Guid.NewGuid(),
                PreparedPmmAccessory.FromOriginalBytes(1, xPath, File.ReadAllBytes(xPath), unitScale: 1f, cancellationToken: Token));

            static PmmString S(string text) => new(0, text, []);
            var pmmDoc = new PmmDocument
            {
                AnsiCodePage = 932,
                PanelStates = new byte[7],
                OutputWidth = 640,
                OutputHeight = 480,
                CameraFov = 30f,
                Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
                Settings = new() { PhysicsSimulationMode = 1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64], CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1 },
                Models =
                [
                    new()
                    {
                        Index = 0,
                        Name = S(actorModel.Name),
                        Path = S(pmxPath),
                        BoneNames = actorModel.Bones.Select(b => S(b.Name)).ToArray(),
                        SelectedMorphIndices = [-1, -1, -1, -1],
                        Visible = true,
                        InitialBoneKeyframes = actorModel.Bones.Select((_, i) => new PmmBoneKeyframe { ObjectIndex = i, Rotation = Quaternion.Identity, Interpolation = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(v => v).ToArray() }).ToArray(),
                        InitialModelKeyframe = new() { Visible = true },
                        BoneStates = actorModel.Bones.Select(_ => new PmmBoneState(0, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray()
                    }
                ],
                AccessoryNames = [S("glow")],
                Accessories =
                [
                    new()
                    {
                        Index = 1,
                        Name = S("glow"),
                        Path = S(xPath),
                        DrawOrderIndex = 0,
                        Scale = 1f,
                        OpacityAndVisibility = 1,
                        ParentModelIndex = -1,
                        ParentBoneIndex = -1,
                        InitialKeyframe = new() { Scale = 1f, OpacityAndVisibility = 1, ParentModelIndex = -1, ParentBoneIndex = -1 }
                    }
                ]
            };
            var controls = ScenePmmControlState.Create(pmmDoc, [new(actorId, 0, asset.Model)]);
            using var sessionObj = new SceneProjectSession(
                composition,
                new(),
                [new(actorId, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)],
                new NoPhysicsProvider(),
                pmmControls: controls,
                accessories: [acc],
                cancellationToken: Token);

            var accState = D3D9ClassicAccessoryAssets.Capture([acc], (bytes, tok) => EditorTextureLoader.Decode(bytes, tok, Token), cancellationToken: Token);
            string[] runtimePaths = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(classicDir, name), [1]);
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(classicDir, runtimePaths[0]), Path.Combine(classicDir, runtimePaths[1]), Path.Combine(classicDir, runtimePaths[2])),
                classicDir,
                CreateTestToonResources(classicDir, toonBytes));

            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(classicDir, "project.emm"),
                [new EmmObjectBinding(actorId, true, pmxPath, 0), new EmmObjectBinding(acc.ObjectId, false, xPath, 1)], classicDir);
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => null, new FixtureEffectInspector(), cancellationToken: Token).Preparation!;

            string pmc1 = Path.Combine(classicDir, "accessory-1.pmc");
            string pmc2 = Path.Combine(classicDir, "accessory-2.pmc");
            var saveOpts = effects.CreateSaveOptions(sessionObj, cancellationToken: Token);
            saveOpts = D3D9ClassicAccessoryAssets.CreateSaveOptions(sessionObj, accState, saveOpts);
            saveOpts = seed.CreateSaveOptions(sessionObj, saveOpts with { CacheDirectory = Path.Combine(classicDir, "save-cache") }, Token);
            D3D9ClassicProjectStore.Save(pmc1, sessionObj, saveOpts, Token);

            // Reopen .pmc -> verify initial non-zero Emission -> update .x Emission & texture -> reload -> save -> reopen.
            using (var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(classicDir, "open-cache-1") })
            {
                workspace.Open(pmc1, Token);
                var openedAcc = Assert.Single(workspace.Session!.Accessories);
                Assert.Equal(new Vector3(2.5f, 0.75f, 0.1f), openedAcc.Asset.Source.Surface.Snapshot.Materials[0].Emission);

                File.WriteAllBytes(accTexPath, CreateSolidPng2x2(211, 10, 20, 255));
                File.WriteAllText(xPath, BuildXText(4.0f, 1.25f, 0.25f));
                var reload = await workspace.ReloadAllMaterialsAsync(Token);
                Assert.Equal(1, reload.ReloadedAccessoryCount);
                Assert.Equal(new Vector3(4.0f, 1.25f, 0.25f), workspace.Session.Accessories[0].Asset.Source.Surface.Snapshot.Materials[0].Emission);
                var state = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
                Assert.Equal((byte)211, state.AccessoryAssets!.AccessoryTextures[acc.ObjectId]["tex.png"].Rgba[0]);

                workspace.Save(pmc2, Token);
            }

            using var reopened = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(classicDir, "open-cache-2") };
            reopened.Open(pmc2, Token);
            Assert.Equal(new Vector3(4.0f, 1.25f, 0.25f), Assert.Single(reopened.Session!.Accessories).Asset.Source.Surface.Snapshot.Materials[0].Emission);
            var reopenedState = Assert.IsType<EditorClassicDocumentState>(reopened.ProjectMetadata);
            Assert.Equal((byte)211, reopenedState.AccessoryAssets!.AccessoryTextures[acc.ObjectId]["tex.png"].Rgba[0]);
        }, Token);

    private Guid AddStageRoomWithAutoLights(EditorProjectWorkspace workspace)
    {
        string modelDir = Path.Combine(directory, "room-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modelDir);
        File.WriteAllBytes(Path.Combine(modelDir, "tex0.png"), CreateSolidPng2x2(200, 180, 160, 255));
        var template = PmxReader.Read(Path.Combine(AppContext.BaseDirectory, "fixtures", "rich-w1-uv4.pmx"));
        PmxVertex MakeVertex(Vector3 pos, Vector2 uv) => new()
        {
            Position = pos,
            Normal = Vector3.UnitY,
            Uv = uv,
            AdditionalUvs = new Vector4[template.Header.AdditionalUvCount],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = 1f
        };
        var model = new PmxModel
        {
            Header = template.Header,
            Name = "stage-room",
            EnglishName = "stage-room",
            Comment = "",
            EnglishComment = "",
            Vertices =
            [
                MakeVertex(new(-10f, 0f, -10f), new(0f, 0f)),
                MakeVertex(new(10f, 0f, -10f), new(1f, 0f)),
                MakeVertex(new(0f, 0f, 10f), new(0.5f, 1f)),
                MakeVertex(new(-10f, 8f, -10f), new(0f, 0f)),
                MakeVertex(new(10f, 8f, -10f), new(1f, 0f)),
                MakeVertex(new(0f, 8f, 10f), new(0.5f, 1f)),
            ],
            Faces = [new(0, 1, 2), new(3, 5, 4)],
            Textures = ["tex0.png"],
            Materials =
            [
                new()
                {
                    Name = "room",
                    EnglishName = "room",
                    Diffuse = new(0.8f, 0.8f, 0.8f, 1f),
                    Specular = new(0.2f),
                    SpecularPower = 8f,
                    Ambient = new(0.3f),
                    EdgeColor = new(0f, 0f, 0f, 1f),
                    EdgeSize = 1f,
                    DrawMode = PmxDrawModeFlags.BothFaces,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 6
                }
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
        string pmxPath = Path.Combine(modelDir, "room.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
        return workspace.AddModel(pmxPath, asset, new EditorModelImportOptions(
            new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true),
            AddIndoorBasicLight: false,
            PhysicalStageLightCount: null,
            AddCharacterFillLight: false));
    }

    private Guid AddTwoMaterialPmxModel(EditorProjectWorkspace workspace)
    {
        string modelDir = Path.Combine(directory, "model2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modelDir);
        File.WriteAllBytes(Path.Combine(modelDir, "tex0.png"), CreateSolidPng2x2(200, 180, 160, 255));
        var template = PmxReader.Read(Path.Combine(AppContext.BaseDirectory, "fixtures", "rich-w1-uv4.pmx"));
        PmxVertex MakeVertex(Vector3 pos, Vector2 uv) => new()
        {
            Position = pos,
            Normal = -Vector3.UnitZ,
            Uv = uv,
            AdditionalUvs = new Vector4[template.Header.AdditionalUvCount],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = 1f
        };
        static PmxMaterial MakeMat(string name) => new()
        {
            Name = name,
            EnglishName = name,
            Diffuse = new(0.8f, 0.8f, 0.8f, 1f),
            Specular = new(0.2f),
            SpecularPower = 8f,
            Ambient = new(0.3f),
            EdgeColor = new(0f, 0f, 0f, 1f),
            EdgeSize = 1f,
            DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge,
            TextureIndex = 0,
            SphereTextureIndex = -1,
            SphereMode = PmxSphereMode.None,
            ToonMode = PmxToonMode.Common,
            ToonTextureIndex = 0,
            Memo = "",
            FaceVertexCount = 3
        };
        var model = new PmxModel
        {
            Header = template.Header,
            Name = "two-mat-fixture",
            EnglishName = "two-mat-fixture",
            Comment = "",
            EnglishComment = "",
            Vertices = [MakeVertex(new(-1f, -1f, 0f), new(0f, 0f)), MakeVertex(new(0f, 1f, 0f), new(0.5f, 1f)), MakeVertex(new(1f, -1f, 0f), new(1f, 0f))],
            Faces = [new(0, 1, 2), new(0, 1, 2)],
            Textures = ["tex0.png"],
            Materials = [MakeMat("mat0"), MakeMat("mat1")],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
        string pmxPath = Path.Combine(modelDir, "model2.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
        return workspace.AddModel(pmxPath, asset, ModelRole.Prop);
    }

    private static EditorClassicToonResources CreateTestToonResources(string dir, byte[] imageBytes)
    {
        var resources = Enumerable.Range(0, 11).Select(slot =>
        {
            string name = slot == 0 ? "toon0.bmp" : $"toon{slot:00}.bmp";
            return new EditorClassicToonResources.Resource(slot, name, name, imageBytes,
                EditorTextureLoader.Decode(imageBytes, name, Token));
        }).ToArray();
        var toonCtor = typeof(EditorClassicToonResources).GetConstructors(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        return (EditorClassicToonResources)toonCtor.Invoke([dir, Path.Combine(dir, "MikuMikuDance.exe"), new string('a', 64), resources, Array.Empty<string>()]);
    }

    private sealed class ClassicSeedPackageResources : IPmaPackageResources
    {
        private readonly byte[] bytes;
        public ClassicSeedPackageResources(Guid id, byte[] bytes)
        {
            this.bytes = bytes;
            string sha = Convert.ToHexString(SHA256.HashData(bytes));
            string path = EditorClassicToonPackage.ResourcePrefix + sha.ToLowerInvariant() + ".bin";
            ResourcePaths = [path];
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [EditorClassicToonPackage.ExtensionName] = JsonSerializer.SerializeToElement(new
                {
                    schemaVersion = 2,
                    models = new[] { new { objectId = id, materials = new[] { new { materialIndex = 0, slot = 0, imageSha256 = sha } } } },
                    images = new[] { new { sha256 = sha, authoredToken = "toon01.bmp", resourcePath = path } }
                })
            };
        }
        public string Format => PmcProjectStore.Format;
        public Guid ProjectId => Guid.Empty;
        public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; }
        public IReadOnlyList<string> ResourcePaths { get; }
        public byte[] ReadResource(string path, long maxBytes = long.MaxValue) => bytes.ToArray();
    }

    private sealed class FixtureEffectInspector : ID3D9EffectDependencyInspector
    {
        public D3D9EffectDependencyInspection Inspect(D3D9EffectDependencySnapshot topFx,
            Func<D3D9EffectDependencyIncludeRequest, D3D9EffectDependencySnapshot> captureInclude, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = new D3D9EffectDependencyCompilerIdentity("fixture", new string('a', 64), 64, 936, new string('b', 64));
            D3D9EffectDependencyProfile[] profiles =
            [
                new("effect-mip-off", 0x1000, [new("_INDEX", "PSIZE15")]),
                new("effect-mip-on", 0x1000, [new("_INDEX", "PSIZE15"), new("MME_MIPMAP", "")])
            ];
            return new(D3D9EffectDependencyStatus.Complete, identity, profiles, []);
        }
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new InvalidOperationException();
    }

    [Fact]
    public void EditorMaterialPropertiesItem_RevertingLegacyChannelPreservesItsOriginalValue()
    {
        var v = new SceneVertex[] { new(Vector3.Zero, Vector3.UnitZ, Vector2.Zero), new(Vector3.UnitX, Vector3.UnitZ, Vector2.Zero), new(Vector3.UnitY, Vector3.UnitZ, Vector2.Zero) };
        var layoutScene = new OriginalFrameScene(new(new SceneSnapshot(v, [0u, 1u, 2u],
            [new SceneMaterial("revert-r", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f)], []),
            [new OriginalStyleMaterialBinding(Vector3.One)]));
        var layout = D3D12MaterialBindingLayout.Capture(layoutScene);
        var revertRow = D3D12MaterialBindingProfileRow.Create(0, ViewCharacterMaterialRole.Body, explicitRole: false,
            emissionColor: new Vector3(250f, 150f, 50f));
        var revertItem = new EditorMaterialPropertiesItem(0, "revert-r", revertRow, layout,
            Array.Empty<EditorSourceChoice>(), Array.Empty<EditorSourceChoice>());
        revertItem.EmissionR = 12m;
        revertItem.EmissionR = 250m;
        var reverted = revertItem.Build();
        Assert.NotNull(reverted);
        Assert.Equal(new Vector3(250f, 150f, 50f), reverted!.EmissionColor);
    }

    [Fact]
    public void OutputSettings_PhysicalStageConflictResolutionOnlyPinsConflictingInheritedOptions()
    {
        var outputVm = new OutputSettingsViewModel(
            current: null,
            currentFrame: 0,
            lastKeyframe: 0,
            hasPaletteReceiver: false,
            defaultQuality: new ViewQualityOptions(Antialiasing: null, SpatialSamples: null),
            supportsCaptureMemory: true,
            pluginService: null,
            hasPhysicalStageMaterial: true,
            inheritedAntialiasing: FrameAntialiasing.Off,
            inheritedSpatialSamples: 4);

        Assert.True(outputVm.HasPhysicalStageConflict);
        Assert.True(outputVm.CanResolvePhysicalStageConflict);
        outputVm.ResolvePhysicalStageConflict();
        Assert.False(outputVm.HasPhysicalStageConflict);
        Assert.Equal(0, outputVm.AntialiasingIndex); // Off inherited from scene has no AA conflict -> keeps Follow Scene
        Assert.Equal(1, outputVm.SpatialIndex); // SSAA=4 conflicted -> explicitly pinned to 1x

        // When inherited AA is TAA and inherited SSAA is 4, resolving clears both to Off (1) and 1x (1).
        var dualConflictVm = new OutputSettingsViewModel(
            current: null,
            currentFrame: 0,
            lastKeyframe: 0,
            hasPaletteReceiver: false,
            defaultQuality: new ViewQualityOptions(Antialiasing: null, SpatialSamples: null),
            supportsCaptureMemory: true,
            pluginService: null,
            hasPhysicalStageMaterial: true,
            inheritedAntialiasing: FrameAntialiasing.Taa,
            inheritedSpatialSamples: 4);
        Assert.True(dualConflictVm.HasPhysicalStageConflict);
        dualConflictVm.ResolvePhysicalStageConflict();
        Assert.False(dualConflictVm.HasPhysicalStageConflict);
        Assert.Equal(1, dualConflictVm.AntialiasingIndex);
        Assert.Equal(1, dualConflictVm.SpatialIndex);
    }

    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(false, 3, false)]
    [InlineData(true, 3, true)]
    public void EditorWindow_HasPhysicalStageMaterial_RequiresEnabledSurfaceWithIndices(
        bool surfaceEnabled, int indexCount, bool expected)
    {
        SceneVertex[] vertices =
        [
            new(Vector3.Zero, Vector3.UnitY, Vector2.Zero),
            new(Vector3.UnitX, Vector3.UnitY, Vector2.Zero),
            new(Vector3.UnitZ, Vector3.UnitY, Vector2.Zero)
        ];
        uint[] indices = indexCount == 0 ? [0u, 1u, 2u] : [0u, 1u, 2u, 0u, 1u, 2u];
        // The snapshot requires a nonempty mesh. A disabled filler provides geometry even when the candidate range is empty.
        var snapshot = new SceneSnapshot(vertices, indices,
        [
            new SceneMaterial("disabled filler", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f),
            new SceneMaterial("candidate", 3, indexCount, Vector4.One, Vector3.Zero, Vector3.Zero, 8f)
        ]);
        var outline = new OriginalOutlineData(
            vertices.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)),
            [new(1f, Vector4.One, DrawEnabled: false), new(1f, Vector4.One, DrawEnabled: false)]);
        var outlineOptions = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, SceneCamera.Default.Eye, 35f, 1f);
        var frame = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One), new(Vector3.One)]), outline, outlineOptions,
            materials:
            [
                new OriginalFrameMaterialFlags(true, true, false, SurfaceEnabled: false),
                new OriginalFrameMaterialFlags(true, true, false, SurfaceEnabled: surfaceEnabled)
            ]);
        var composition = new SceneCompositionEditor();
        var item = composition.Add("stage.pmx", "stage.pmx", ModelRole.Environment, frame);
        var lighting = new SceneLightingEditor();
        lighting.SetModelRole(item.Key, ModelRole.Environment, environmentIndoor: null, physicalStage: true);
        using var project = new SceneProjectSession(composition, lighting, [], new NoPhysicsProvider(), cancellationToken: Token);

        Assert.False(project.Frame.Materials[0].SurfaceEnabled);
        var candidate = project.Frame.Materials[1];
        Assert.True(candidate.PhysicalStage);
        Assert.Equal(surfaceEnabled, candidate.SurfaceEnabled);
        Assert.Equal(indexCount, project.Frame.Surface.Snapshot.Materials[1].IndexCount);
        Assert.Equal(expected, EditorWindow.HasPhysicalStageMaterial(project));
    }

    public async ValueTask DisposeAsync()
    {
        try { await Task.Run(session.Dispose).ConfigureAwait(false); }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class StageCGpuVerificationTests
{
    private const int Size = 32;

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2_AutoEmissiveToggleBrightensUnauthoredSurfaceWithoutBloom()
    {
        var surface = CreateQuad(new Vector3(0.9f, 0.85f, 0.8f), Vector3.Zero);
        var autoEmissive = new AutoEmissiveOptions(Enabled: true, Intensity: 2f, Threshold: 0.65f);
        var options = QuadOptions() with
        {
            // Leave headroom for the added emission in the display readback.
            ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None, ExposureEv: -2f),
            AutoEmissive = autoEmissive with { Enabled = false }
        };

        using var renderer = new D3D12FrameRenderer();
        var disabled = RenderQuad(renderer, surface, options);
        var enabled = RenderQuad(renderer, surface, options with { AutoEmissive = autoEmissive });

        int center = PixelOffset(Size / 2, Size / 2);
        int background = PixelOffset(2, 2);
        Assert.True(disabled.Rgba[center] > disabled.Rgba[background], "Expected the control surface to be drawn.");
        for (int channel = 0; channel < 3; channel++)
        {
            int before = disabled.Rgba[center + channel];
            int after = enabled.Rgba[center + channel];
            Assert.True(after > before + 16, $"Expected AutoEmissive to brighten center channel {channel}: off={before}, on={after}.");
            Assert.Equal(disabled.Rgba[background + channel], enabled.Rgba[background + channel]);
        }
        Assert.Equal(Vector3.Zero, Assert.Single(surface.Snapshot.Materials).Emission);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2_AuthoredEmissionCreatesBloomHaloWithAutoEmissiveDisabled()
    {
        var surface = CreateQuad(new Vector3(0.1f), new Vector3(1.5f, 0.8f, 0.3f));
        var options = QuadOptions();
        var bloom = new BloomOptions(Enabled: true, Threshold: 1.0f, Intensity: 0.35f, Scatter: 0.65f);

        using var renderer = new D3D12FrameRenderer();
        var unbloomed = RenderQuad(renderer, surface, options);
        var bloomed = RenderQuad(renderer, surface, options with { Bloom = bloom });

        // Emission must already be visible without bloom or automatic emission.
        int center = PixelOffset(Size / 2, Size / 2);
        Assert.True(unbloomed.Rgba[center] >= 200 && unbloomed.Rgba[center + 1] >= 150,
            $"Expected bright authored emission, got R={unbloomed.Rgba[center]}, G={unbloomed.Rgba[center + 1]}.");

        // With a 4-unit orthographic height, the quad covers x/y 8..23; this patch is outside its silhouette.
        int bloomOutsideSum = 0, noBloomOutsideSum = 0;
        for (int y = 2; y <= 6; y++)
        {
            for (int x = 2; x <= 6; x++)
            {
                int offset = PixelOffset(x, y);
                bloomOutsideSum += bloomed.Rgba[offset];
                noBloomOutsideSum += unbloomed.Rgba[offset];
            }
        }
        Assert.True(bloomOutsideSum > noBloomOutsideSum + 25,
            $"Expected HDR Bloom halo outside the quad: bloom={bloomOutsideSum}, unbloomed={noBloomOutsideSum}.");
    }

    private static OriginalFrameOptions QuadOptions() => D3D12OriginalFrameTests.Options() with
    {
        PipelineMode = RenderPipelineMode.ModernV2,
        BackgroundColor = new Vector4(0f, 0f, 0f, 1f),
        Bloom = BloomOptions.Default,
        AutoEmissive = AutoEmissiveOptions.Default
    };

    private static OriginalStyleScene CreateQuad(Vector3 diffuse, Vector3 emission)
    {
        var vertices = new SceneVertex[]
        {
            new(new(-1.0f, -1.0f, 0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.0f, -1.0f, 0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.0f,  1.0f, 0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.0f,  1.0f, 0f), -Vector3.UnitZ, new(0f, 0f)),
        };
        var indices = new uint[] { 0, 2, 1, 0, 3, 2 };
        var mat = new SceneMaterial("quad", 0, 6, new Vector4(diffuse, 1f), Vector3.Zero, Vector3.Zero, 8f)
        {
            Emission = emission
        };
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var snapshot = new SceneSnapshot(vertices, indices, [mat], [], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        return new OriginalStyleScene(snapshot, [new OriginalStyleMaterialBinding(Vector3.One)]);
    }

    private static RenderedFrame RenderQuad(D3D12FrameRenderer renderer, OriginalStyleScene surface, OriginalFrameOptions options)
    {
        var scene = new OriginalFrameScene(surface, options: options,
            materials: [new OriginalFrameMaterialFlags(false, false, false)]);
        var frame = renderer.Render(scene, Size, Size);
        var stats = renderer.ModernV2Statistics;
        Assert.NotNull(stats);
        Assert.True(stats.Active, stats.FallbackReason);
        Assert.Null(stats.FallbackReason);
        Assert.True(stats.SceneDrawCalls > 0, "Expected a Modern V2 draw of the test quad.");
        Assert.Equal(options.Bloom!.Enabled, stats.HdrBloomActive);
        Assert.Equal(Size, frame.Width);
        Assert.Equal(Size, frame.Height);
        Assert.Equal(Size * Size * 4, frame.Rgba.Length);
        Assert.Empty(renderer.LastDebugMessages);
        return frame;
    }

    private static int PixelOffset(int x, int y) => (y * Size + x) * 4;
}
