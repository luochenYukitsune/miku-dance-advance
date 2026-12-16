// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

public sealed class T1_F08_IsolationBaselineTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void T1_F08_01_CoreAssemblyAndPublicSurfaceRemainNeutral()
    {
        RepoGateRunner.VerifyCoreNeutrality();
    }

    [Fact]
    public void T1_F08_02_D3D12RenderingClosureAndPublicSurfaceRemainPluginFree()
    {
        RepoGateRunner.VerifyD3D12RenderingDecoupling();
    }

    [Fact]
    public void T1_F08_03_ViewOutputD3D12AndAppDepsJsonEnforcePluginIsolation()
    {
        RepoGateRunner.VerifyD3D12ViewOutputBoundary();
        RepoGateRunner.VerifyAppDepsJsonZeroPluginCoupling();
    }

    [Fact]
    public async Task T1_F08_04_ClassicValidatorAndPmcStoreRejectModernOptionsAndExcludeModernExtensions()
    {
        using var scope = new E2ETempScope();

        // 1. Classic D3D9 preflight rejects modern-only quality options before opening any native session.
        string dummyDll = scope.FilePath("dummy-d3d9.dll");
        var giRequest = new ViewRenderRequest(64, 64, new ViewQualityOptions(Gi: new(Mode: LightingMode.HardwareRayTracing)));
        await Assert.ThrowsAsync<NotSupportedException>(() => ExperimentalD3D9SurfaceViewRenderer.CreateAsync(
            giRequest,
            dummyDll,
            [],
            Vector4.One,
            D3D9SurfaceIsolation.NoConfiguredMmeOrEmm,
            Token));

        // 2. Classic .pmc store excludes modern-only extensions while preserving neutral scene content.
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            includeNativeLights: true,
            role: ModelRole.Environment,
            cancellationToken: Token);

        string modernPma = scope.FilePath("out/modern.pma");
        using var modernBindingExt = JsonDocument.Parse("{\"opaqueModern\":true}");
        PmaProjectStore.Save(
            modernPma,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-pma-cache"),
                OptionalExtensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["org.mda.model-material-bindings"] = modernBindingExt.RootElement.Clone(),
                    ["org.example.neutral"] = JsonDocument.Parse("{\"kept\":42}").RootElement.Clone()
                }
            },
            Token);

        string classicPmc = scope.FilePath("out/classic.pmc");
        D3D9ClassicProjectStore.Save(
            classicPmc,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-pmc-cache"),
                OptionalExtensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["org.mda.model-material-bindings"] = modernBindingExt.RootElement.Clone(),
                    ["plugin.example.neutral.state"] = JsonDocument.Parse("{\"kept\":42}").RootElement.Clone(),
                    ["org.example.unknown"] = JsonDocument.Parse("{\"dropped\":true}").RootElement.Clone()
                }
            },
            Token);

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(classicPmc));
        string[] pmcOptionalKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(classicPmc);
        Assert.DoesNotContain("org.mda.model-material-bindings", pmcOptionalKeys);
        Assert.DoesNotContain("org.example.unknown", pmcOptionalKeys);
        Assert.Contains("plugin.example.neutral.state", pmcOptionalKeys);

        using var loadedClassic = D3D9ClassicProjectStore.Load(
            classicPmc,
            scope.Subdir("load-pmc-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);
        Assert.Equal(PmcProjectStore.Format, loadedClassic.Format);
        Assert.Empty(loadedClassic.Session.Lighting.Lights);
    }
}

[Collection(E2EGpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class T1_F08_IsolationGpuBaselineTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F08_05_ModernEngineMmdBaselineLightingPreserved()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("StagedPlugins");
        string[] bundledIds =
        [
            "mda.style.star-rail",
            "mda.style.wuthering-waves",
            "mda.style.endfield"
        ];
        foreach (string id in bundledIds)
            PluginPackageBuilder.CopyStagedPlugin("plugins", id, pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        string[] pluginIds = [.. bundledIds, "mda.examples.api2-showcase"];
        await using var pluginService = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => pluginIds.Contains(plugin.Id),
            settingsDirectory: scope.Subdir("PluginSettings"));
        await pluginService.InitializeAsync(Token);
        Assert.Equal(4, pluginService.Manager.Plugins.Count);
        Assert.NotEmpty(pluginService.Styles);

        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var plan = new OfflineFramePlan(width, height, new(30), 0, 2);
        var frame0 = new OfflineFrame(plan.GetSample(0), width, height, scene, null, null, null);
        var frame1 = new OfflineFrame(plan.GetSample(1), width, height, scene, null, null, null);

        byte[] cleanPixels;
        byte[] withIdlePluginsPixels;

        await using (var cleanRenderer = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease0 = await cleanRenderer.CaptureAsync(frame0, Token);
            cleanPixels = lease0.Pixels.ToArray();
        }

        await using (var withIdlePlugins = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            stylePresets: pluginService.CurrentStyleCatalog.ToD3D12PresetCatalog(),
            styleCatalog: pluginService.CurrentStyleCatalog,
            postProcessCatalog: pluginService.CurrentPostProcessCatalog,
            postProcessStack: [],
            skyCatalog: pluginService.CurrentSkyCatalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: null)))
        {
            using var lease1 = await withIdlePlugins.CaptureAsync(frame1, Token);
            withIdlePluginsPixels = lease1.Pixels.ToArray();
        }

        D3D12GpuHarness.AssertPixelsMatch(cleanPixels, withIdlePluginsPixels, maxChannelTolerance: 1);
    }
}
