// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F08")]
public sealed class T2_F08_IsolationNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("gi")]
    [InlineData("aa")]
    [InlineData("ssaa")]
    [InlineData("upscaling")]
    [InlineData("temporal")]
    [InlineData("diffusion")]
    public async Task T2_F08_01_ClassicD3D9ExplicitlyRejectsModernOnlyOptions(string optionKind)
    {
        using var scope = new E2ETempScope();
        var quality = optionKind switch
        {
            "gi" => new ViewQualityOptions(Gi: new(Mode: LightingMode.SoftwareRayTracing)),
            "aa" => new ViewQualityOptions(Antialiasing: FrameAntialiasing.Smaa1X),
            "ssaa" => new ViewQualityOptions(SpatialSamples: 2),
            "upscaling" => new ViewQualityOptions(Upscaling: new() { Mode = ViewUpscalingMode.Fsr1 }),
            "temporal" => new ViewQualityOptions(TemporalUpscaling: new() { Mode = ViewTemporalUpscalingMode.Fsr }),
            "diffusion" => new ViewQualityOptions(Diffusion: new(true)),
            _ => throw new ArgumentOutOfRangeException(nameof(optionKind))
        };

        var request = new ViewRenderRequest(64, 64, quality);
        await Assert.ThrowsAsync<NotSupportedException>(() => ExperimentalD3D9SurfaceViewRenderer.CreateAsync(
            request,
            scope.FilePath("nonexistent-native-d3d9.dll"),
            [],
            Vector4.One,
            D3D9SurfaceIsolation.NoConfiguredMmeOrEmm,
            Token));
    }

    [Fact]
    public void T2_F08_02_ClassicD3D9AssembliesHaveZeroPluginOrD3D12References()
    {
        RepoGateRunner.VerifyClassicIsolation();
    }

    [Fact]
    public void T2_F08_03_PmaToPmcConversionStripsModernOnlyFieldsAndExtensions()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            includeNativeLights: true,
            role: ModelRole.Environment,
            cancellationToken: Token);

        string pmaPath = scope.FilePath("pkg/modern.pma");
        using var modernBinding = JsonDocument.Parse("{\"mode\":\"modern-only\"}");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                OptionalExtensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["org.mda.model-material-bindings"] = modernBinding.RootElement.Clone()
                }
            },
            Token);

        string pmcPath = scope.FilePath("pkg/converted.pmc");
        var report = PmaProjectStore.ConvertPackage(pmaPath, pmcPath, scope.Subdir("conv-cache"), Token);
        Assert.Equal(1, report.OmittedLights);
        Assert.Equal(1, report.OmittedModelPurposes);
        Assert.Contains("org.mda.model-material-bindings", report.OmittedExtensions);

        string[] pmcExtensions = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmcPath);
        Assert.DoesNotContain("org.mda.model-material-bindings", pmcExtensions);
        Assert.Contains(PmaProjectStore.ConversionExtensionName, pmcExtensions);

        using var loadedPmc = PmcProjectStore.Load(
            pmcPath,
            scope.Subdir("load-pmc"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);
        Assert.Empty(loadedPmc.Session.Lighting.Lights);
        Assert.Equal(ModelRole.Unspecified, loadedPmc.Session.GetModelPurpose(loadedPmc.Session.Objects[0].Id).Role);
    }

    [Fact]
    public async Task T2_F08_04_ClassicStoreAndPreflightIgnoreFaultyPluginsDirectory()
    {
        using var scope = new E2ETempScope();

        // Populate a hostile/corrupt plugins folder on disk.
        string badPlugin = scope.Subdir("plugins/corrupt.plugin");
        File.WriteAllText(Path.Combine(badPlugin, "mda-plugin.json"), "{ invalid json !!!");

        // Classic store save/load operates purely on neutral PMC contracts regardless of plugins folder.
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            includeNativeLights: false,
            role: ModelRole.Unspecified,
            cancellationToken: Token);

        string pmcPath = scope.FilePath("out/classic.pmc");
        D3D9ClassicProjectStore.Save(
            pmcPath,
            session,
            new PmaSaveOptions { CacheDirectory = scope.Subdir("save-cache") },
            Token);

        using var loaded = D3D9ClassicProjectStore.Load(
            pmcPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);

        Assert.Single(loaded.Session.Objects);

        // Classic capability rejection remains deterministic.
        await Assert.ThrowsAsync<NotSupportedException>(() => ExperimentalD3D9SurfaceViewRenderer.CreateAsync(
            new ViewRenderRequest(32, 32, new ViewQualityOptions(Diffusion: new(true))),
            scope.FilePath("missing-classic.dll"),
            [],
            Vector4.One,
            D3D9SurfaceIsolation.NoConfiguredMmeOrEmm,
            Token));
    }

    [Fact]
    public void T2_F08_05_CorePublicSurfaceAndTransitiveClosureExposeZeroUiOrGpuOrPluginTypes()
    {
        RepoGateRunner.VerifyCoreNeutrality();
    }
}
