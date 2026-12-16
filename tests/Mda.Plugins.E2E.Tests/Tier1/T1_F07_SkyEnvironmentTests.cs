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

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F07")]
[Collection(E2EGpuCollection.Name)]
public sealed class T1_F07_SkyEnvironmentTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class FixtureSkyDefinition(
        string id,
        SkyEnvironmentSourceKind kind,
        Func<SkyEnvironmentBuildContext, SkyEnvironmentBuildResult> builder) : ISkyEnvironmentDefinition
    {
        public string EnvironmentId => id;
        public LocalizedText DisplayName => LocalizedText.From(id);
        public LocalizedText? Description => null;
        public string? Author => "E2E";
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
    public async Task T1_F07_01_DefaultSkyDisabledMatchesMmdBaselineBitForBit()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var sky = new FixtureSkyDefinition(
            "e2e.sky.bright",
            SkyEnvironmentSourceKind.Equirectangular,
            _ => new SkyEnvironmentBuildResult(SkyEnvironmentSourceKind.Equirectangular, EquirectangularTexture: SolidTexture("eq", 255, 40, 220), Intensity: 3.0f));

        byte[] baselinePixels;
        await using (var baseline = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await baseline.CaptureAsync(frame, Token);
            baselinePixels = lease.Pixels.ToArray();
        }

        byte[] withSkyDisabled;
        var skyCatalog = new D3D12ViewSkyCatalog([sky]);
        await using (var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: skyCatalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: "e2e.sky.bright")))
        {
            using var lease = await renderer.CaptureAsync(frame, Token);
            withSkyDisabled = lease.Pixels.ToArray();
        }

        D3D12GpuHarness.AssertPixelsMatch(baselinePixels, withSkyDisabled, maxChannelTolerance: 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F07_02_EquirectangularSkyRendersBackgroundAndSceneDiffuseTint()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene(useSceneLighting: true);
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var sky = new FixtureSkyDefinition(
            "e2e.sky.equirect",
            SkyEnvironmentSourceKind.Equirectangular,
            _ => new SkyEnvironmentBuildResult(
                SkyEnvironmentSourceKind.Equirectangular,
                EquirectangularTexture: SolidTexture("equirect-cyan", 30, 210, 240),
                Intensity: 1.5f));

        byte[] baseline = await RenderSkyAsync(width, height, frame, sky, new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: null));
        byte[] enabled = await RenderSkyAsync(width, height, frame, sky, new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.equirect"));

        D3D12GpuHarness.AssertPixelsDiffer(baseline, enabled, minMeanAbsDiff: 10.0);
        // Corner background pixel picks up cyan sky color (B > R).
        Assert.True(enabled[2] > enabled[0] + 40);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F07_03_CubemapSkySamplesDistinctPerFaceColorsAcrossCameraOrientations()
    {
        const int width = 96, height = 96;
        var sky = new FixtureSkyDefinition(
            "e2e.sky.cubemap",
            SkyEnvironmentSourceKind.Cubemap,
            _ => new SkyEnvironmentBuildResult(
                SkyEnvironmentSourceKind.Cubemap,
                CubemapFaces:
                [
                    SolidTexture("px", 240, 20, 20),
                    SolidTexture("nx", 20, 240, 20),
                    SolidTexture("py", 20, 20, 240),
                    SolidTexture("ny", 240, 240, 20),
                    SolidTexture("pz", 240, 20, 240),
                    SolidTexture("nz", 20, 240, 240)
                ]));

        async Task<byte[]> RenderYawAsync(Vector3 lookAt)
        {
            var cam = new SceneCamera(Vector3.Zero, lookAt, Vector3.UnitY, 2.2f, 0.1f, 20f, VerticalFovDegrees: 60f);
            var frameScene = D3D12GpuHarness.CreateSphereScene(camera: cam);
            var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, frameScene);
            return await RenderSkyAsync(width, height, frame, sky, new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.cubemap"));
        }

        byte[] pxPixels = await RenderYawAsync(Vector3.UnitX * 5f);
        byte[] nxPixels = await RenderYawAsync(-Vector3.UnitX * 5f);
        byte[] pzPixels = await RenderYawAsync(Vector3.UnitZ * 5f);

        D3D12GpuHarness.AssertPixelsDiffer(pxPixels, nxPixels, minMeanAbsDiff: 30.0);
        D3D12GpuHarness.AssertPixelsDiffer(pxPixels, pzPixels, minMeanAbsDiff: 30.0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F07_04_ProceduralSkySuppliesBackgroundAndRayGiDiffuseEnvironment()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene(diffuse: new Vector4(0.45f, 0.45f, 0.45f, 1f), useSceneLighting: true);
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var sky = new FixtureSkyDefinition(
            "e2e.sky.procedural",
            SkyEnvironmentSourceKind.Procedural,
            _ => new SkyEnvironmentBuildResult(
                SkyEnvironmentSourceKind.Procedural,
                ProceduralHlslSource: """
                    float3 MdaSampleProceduralSky(float3 dir)
                    {
                        return lerp(float3(0.15, 0.25, 0.8), float3(0.95, 0.65, 0.3), saturate(dir.y * 0.5 + 0.5));
                    }
                    """,
                Intensity: 1.2f));

        var giQuality = new ViewQualityOptions(Gi: new RayGiOptions(
            Mode: LightingMode.SoftwareRayTracing,
            SamplesPerPixel: 8,
            Denoiser: RayGiDenoiser.Off,
            Strength: 1f));
        byte[] offPixels = await RenderSkyAsync(width, height, frame, sky, new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: null), giQuality);
        byte[] onPixels = await RenderSkyAsync(width, height, frame, sky, new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.procedural"), giQuality);

        D3D12GpuHarness.AssertPixelsDiffer(offPixels, onPixels, minMeanAbsDiff: 5.0);

        // Sample the matte Scene sphere interior patch (around center) and verify RayGI diffuse bounce shifts sphere tint.
        double sphereDiffSum = 0;
        int sphereSamples = 0;
        int cx = width / 2;
        int cy = height / 2;
        for (int dy = -6; dy <= 6; dy++)
        {
            for (int dx = -6; dx <= 6; dx++)
            {
                int idx = ((cy + dy) * width + (cx + dx)) * 4;
                sphereDiffSum += Math.Abs(onPixels[idx] - offPixels[idx])
                               + Math.Abs(onPixels[idx + 1] - offPixels[idx + 1])
                               + Math.Abs(onPixels[idx + 2] - offPixels[idx + 2]);
                sphereSamples++;
            }
        }
        double sphereMeanDiff = sphereDiffSum / (3.0 * sphereSamples);
        Assert.True(sphereMeanDiff >= 3.0, $"Expected RayGI procedural sky diffuse bounce on matte Scene sphere >= 3.0, actual {sphereMeanDiff:F2}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F07_05_CharacterMaterialExcludesRealisticEnvSpecularWhileSceneMaterialSamplesIbl()
    {
        const int width = 128, height = 96;
        var charScene = D3D12GpuHarness.CreateSphereScene(diffuse: new Vector4(0.8f, 0.8f, 0.8f, 1f), useSceneLighting: false);
        var envScene = D3D12GpuHarness.WithUseSceneLighting(charScene, useSceneLighting: true);
        var charFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, charScene);
        var envFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, envScene);

        var sky = new FixtureSkyDefinition(
            "e2e.sky.hdr-contrast",
            SkyEnvironmentSourceKind.Equirectangular,
            _ => new SkyEnvironmentBuildResult(
                SkyEnvironmentSourceKind.Equirectangular,
                EquirectangularTexture: SolidTexture("hdr-gold", 255, 220, 40),
                Intensity: 2.5f));

        byte[] charSkyOff = await RenderSkyAsync(
            width, height, charFrame, sky,
            new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: null));

        byte[] charSkyOn = await RenderSkyAsync(
            width, height, charFrame, sky,
            new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.hdr-contrast"));

        byte[] envSkyOn = await RenderSkyAsync(
            width, height, envFrame, sky,
            new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.sky.hdr-contrast"));

        int centerIdx = ((height / 2) * width + (width / 2)) * 4;
        int charDelta = Math.Abs(charSkyOn[centerIdx] - charSkyOff[centerIdx])
                        + Math.Abs(charSkyOn[centerIdx + 1] - charSkyOff[centerIdx + 1])
                        + Math.Abs(charSkyOn[centerIdx + 2] - charSkyOff[centerIdx + 2]);
        int sceneDelta = Math.Abs(envSkyOn[centerIdx] - charSkyOff[centerIdx])
                         + Math.Abs(envSkyOn[centerIdx + 1] - charSkyOff[centerIdx + 1])
                         + Math.Abs(envSkyOn[centerIdx + 2] - charSkyOff[centerIdx + 2]);

        Assert.True(charDelta <= 2, $"Expected zero realistic sky specular/IBL on Character (delta={charDelta}).");
        Assert.True(sceneDelta > charDelta + 15, $"Expected Scene surface IBL delta ({sceneDelta}) > Character delta ({charDelta}).");
    }

    private async Task<byte[]> RenderSkyAsync(
        int width,
        int height,
        OfflineFrame frame,
        ISkyEnvironmentDefinition sky,
        SkyEnvironmentStateSnapshot state,
        ViewQualityOptions? quality = null)
    {
        var skyCatalog = new D3D12ViewSkyCatalog([sky]);
        await using var renderer = new D3D12ViewRenderer(
            new ViewRenderRequest(width, height, quality),
            skyCatalog: skyCatalog,
            skyEnvironment: state);
        Assert.False(renderer.IsWarp);
        using var lease = await renderer.CaptureAsync(frame, Token);
        return lease.Pixels.ToArray();
    }
}
