// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F07")]
[Collection(E2EGpuCollection.Name)]
public sealed class T2_F07_SkyEnvironmentNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class DelegateSkyDefinition(
        string id,
        SkyEnvironmentSourceKind kind,
        Func<SkyEnvironmentBuildContext, SkyEnvironmentBuildResult> builder) : ISkyEnvironmentDefinition
    {
        public string EnvironmentId => id;
        public LocalizedText DisplayName => LocalizedText.From(id);
        public LocalizedText? Description => null;
        public string? Author => null;
        public Version Version { get; } = new(1, 0, 0);
        public SkyEnvironmentSourceKind SourceKind => kind;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context) => builder(context);
    }

    private static StyleInlineTexture SolidTexture(string key, byte r, byte g, byte b)
    {
        byte[] rgba =
        [
            r, g, b, 255, r, g, b, 255,
            r, g, b, 255, r, g, b, 255
        ];
        return new StyleInlineTexture(key, 2, 2, StyleTexturePixelFormat.Rgba8UnormSrgb, rgba);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F07_01_HighIntensitySkyWhenDisabledLeaksZeroEnergyIntoScene()
    {
        const int width = 96, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene(useSceneLighting: true);
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var sky = new DelegateSkyDefinition(
            "e2e.sky.nuclear",
            SkyEnvironmentSourceKind.Equirectangular,
            _ => new SkyEnvironmentBuildResult(SkyEnvironmentSourceKind.Equirectangular, EquirectangularTexture: SolidTexture("hot", 255, 255, 255), Intensity: 10f));

        byte[] clean;
        await using (var r0 = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var l0 = await r0.CaptureAsync(frame, Token);
            clean = l0.Pixels.ToArray();
        }

        var skyCatalog = new D3D12ViewSkyCatalog([sky]);
        await using var r1 = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: skyCatalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: "e2e.sky.nuclear"));
        using var l1 = await r1.CaptureAsync(frame, Token);

        D3D12GpuHarness.AssertPixelsMatch(clean, l1.Pixels.Span, maxChannelTolerance: 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F07_02_CorruptOrIncompleteCubemapAndEmptyEquirectRejectCleanlyWithoutGpuCrash()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var badEquirect = new DelegateSkyDefinition(
            "e2e.sky.empty-eq",
            SkyEnvironmentSourceKind.Equirectangular,
            _ => new SkyEnvironmentBuildResult(SkyEnvironmentSourceKind.Equirectangular, EquirectangularTexture: new StyleInlineTexture("empty", 0, 0, StyleTexturePixelFormat.Rgba8Unorm, Array.Empty<byte>())));

        var badCubemap = new DelegateSkyDefinition(
            "e2e.sky.short-cube",
            SkyEnvironmentSourceKind.Cubemap,
            _ => new SkyEnvironmentBuildResult(SkyEnvironmentSourceKind.Cubemap, CubemapFaces: [SolidTexture("f0", 255, 0, 0), SolidTexture("f1", 0, 255, 0)]));

        var catalog = new D3D12ViewSkyCatalog([badEquirect, badCubemap]);

        foreach (string id in new[] { "e2e.sky.empty-eq", "e2e.sky.short-cube" })
        {
            await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
                width,
                height,
                skyCatalog: catalog,
                skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: id));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => renderer.CaptureAsync(frame, Token).AsTask());

            await renderer.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: null), Token);
            using var lease = await renderer.CaptureAsync(frame, Token);
            Assert.Equal(width * height * 4, lease.Pixels.Length);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F07_03_BrightHdrCubemapProducesZeroRealisticSpecularOnDefaultCharacterMaterial()
    {
        const int width = 96, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene(diffuse: new Vector4(0.8f, 0.8f, 0.8f, 1f), useSceneLighting: false);
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var sky = new DelegateSkyDefinition(
            "e2e.sky.spot-cube",
            SkyEnvironmentSourceKind.Cubemap,
            _ => new SkyEnvironmentBuildResult(
                SkyEnvironmentSourceKind.Cubemap,
                CubemapFaces:
                [
                    SolidTexture("0", 255, 255, 0), SolidTexture("1", 255, 0, 255),
                    SolidTexture("2", 0, 255, 255), SolidTexture("3", 255, 128, 0),
                    SolidTexture("4", 255, 255, 255), SolidTexture("5", 40, 200, 255)
                ],
                Intensity: 4.0f));

        var catalog = new D3D12ViewSkyCatalog([sky]);
        byte[] charOff;
        await using (var rOff = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var l = await rOff.CaptureAsync(frame, Token);
            charOff = l.Pixels.ToArray();
        }

        byte[] charOn;
        await using (var rChar = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: catalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.spot-cube")))
        {
            using var l = await rChar.CaptureAsync(frame, Token);
            charOn = l.Pixels.ToArray();
        }

        int center = ((height / 2) * width + (width / 2)) * 4;
        Assert.InRange(Math.Abs(charOn[center] - charOff[center]), 0, 2);
        Assert.InRange(Math.Abs(charOn[center + 1] - charOff[center + 1]), 0, 2);
        Assert.InRange(Math.Abs(charOn[center + 2] - charOff[center + 2]), 0, 2);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F07_04_ThrowingSkyProviderSurfacesErrorAndMissingProviderFallsBackToMmdBaseline()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var throwingSky = new DelegateSkyDefinition(
            "e2e.sky.throw",
            SkyEnvironmentSourceKind.Procedural,
            _ => throw new InvalidOperationException("Sky provider exploded"));

        byte[] clean;
        await using (var r0 = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var l0 = await r0.CaptureAsync(frame, Token);
            clean = l0.Pixels.ToArray();
        }

        var catalog = new D3D12ViewSkyCatalog([throwingSky]);
        await using var r1 = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: catalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.throw"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => r1.CaptureAsync(frame, Token).AsTask());

        // Missing provider ID falls back safely to MMD default sky without GPU error.
        await r1.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.missing"), Token);
        using var fallbackLease = await r1.CaptureAsync(frame, Token);
        D3D12GpuHarness.AssertPixelsMatch(clean, fallbackLease.Pixels.Span, maxChannelTolerance: 1);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F07_05_DisablingSkyMidSessionRevertsToMmdBaselineCleanly()
    {
        const int width = 96, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var plan = new OfflineFramePlan(width, height, new(30), 0, 2);

        var procSky = new DelegateSkyDefinition(
            "e2e.sky.proc",
            SkyEnvironmentSourceKind.Procedural,
            _ => new SkyEnvironmentBuildResult(
                SkyEnvironmentSourceKind.Procedural,
                ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return float3(0.2, 0.9, 0.8); }",
                Intensity: 2.0f));

        byte[] clean;
        await using (var r0 = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var l0 = await r0.CaptureAsync(new OfflineFrame(plan.GetSample(0), width, height, scene, null, null, null), Token);
            clean = l0.Pixels.ToArray();
        }

        var catalog = new D3D12ViewSkyCatalog([procSky]);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: catalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.proc"));

        using (var enabledLease = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(0), width, height, scene, null, null, null), Token))
        {
            D3D12GpuHarness.AssertPixelsDiffer(clean, enabledLease.Pixels.Span, minMeanAbsDiff: 10.0);
        }

        await renderer.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: null), Token);
        using (var disabledLease = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(1), width, height, scene, null, null, null), Token))
        {
            D3D12GpuHarness.AssertPixelsMatch(clean, disabledLease.Pixels.Span, maxChannelTolerance: 1);
        }
    }
}
