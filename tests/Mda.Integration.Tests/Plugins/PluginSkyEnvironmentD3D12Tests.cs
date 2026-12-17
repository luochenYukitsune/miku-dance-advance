// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class PluginSkyEnvironmentD3D12Tests
{
    [Fact, Trait("Category", "Gpu")]
    public void DefaultOff_IsBitExactToBaselineAcrossForwardPathTracingAndRayGi()
    {
        using var session = new D3D12FrameSession();
        var fwd = TwoMaterialFrame(charSpecular: 64f);
        var fwdBase = session.Capture(fwd, 48, 48);
        var fwdOff = session.Capture(fwd, 48, 48, skyEnvironment: D3D12SkyEnvironmentDescriptor.Off);
        Assert.Equal(fwdBase.Rgba, fwdOff.Rgba);
        Assert.Equal(0, session.Statistics!.SkyBackgroundDrawCalls);

        var giOpts = new RayGiOptions(Mode: LightingMode.SoftwareRayTracing, SamplesPerPixel: 4, Denoiser: RayGiDenoiser.Off);
        var giBase = session.Capture(fwd, 48, 48, rayGiOptions: giOpts);
        var giOff = session.Capture(fwd, 48, 48, rayGiOptions: giOpts, skyEnvironment: D3D12SkyEnvironmentDescriptor.Off);
        Assert.Equal(giBase.Rgba, giOff.Rgba);

        var ptOpts = PathTracingOptions.Default with { ShadingMode = PathTracingShadingMode.Physical, SamplesPerFrame = 2, MaxAccumulatedFrames = 2, Denoiser = RayGiDenoiser.Off, ResetHistory = true };
        var ptFrame = new OriginalFrameScene(fwd.Surface, options: fwd.Options! with { PipelineMode = RenderPipelineMode.PathTracing, PathTracing = ptOpts }, materials: fwd.Materials);
        var ptBase = session.Capture(ptFrame, 48, 48);
        var ptOff = session.Capture(ptFrame, 48, 48, skyEnvironment: D3D12SkyEnvironmentDescriptor.Off);
        Assert.Equal(ptBase.Rgba, ptOff.Rgba);
    }

    [Fact, Trait("Category", "Gpu")]
    public void EquirectangularCubemapAndProcedural_RenderSkyBackgroundAndBakeIrradiance()
    {
        using var session = new D3D12FrameSession();
        var frame = TwoMaterialFrame();

        // 1. Equirectangular bright cyan sky
        byte[] eqPx = [0, 220, 240, 255, 0, 220, 240, 255, 0, 220, 240, 255, 0, 220, 240, 255];
        var eqSky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "eq-cyan",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("eq-cyan-tex", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, eqPx),
            RenderBackground: true);
        var eqOut = session.Capture(frame, 48, 48, skyEnvironment: eqSky);
        Assert.Equal(1, session.Statistics!.SkyBackgroundDrawCalls);
        Assert.True(eqOut.Rgba[2] > 200 && eqOut.Rgba[0] < 30);

        // 2. Cubemap warm orange sky (6 faces)
        byte[] facePx = [255, 140, 0, 255, 255, 140, 0, 255, 255, 140, 0, 255, 255, 140, 0, 255];
        var faces = Enumerable.Range(0, 6)
            .Select(i => new D3D12PluginInlineTexture($"cube-face-{i}", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, facePx))
            .ToArray();
        var cubeSky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "cube-orange",
            SourceKind: D3D12SkyEnvironmentSourceKind.Cubemap,
            CubemapFaces: faces,
            RenderBackground: true);
        var cubeOut = session.Capture(frame, 48, 48, skyEnvironment: cubeSky);
        Assert.True(cubeOut.Rgba[0] > 220 && cubeOut.Rgba[2] < 30);

        // 3. Procedural green sky
        var procSky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "proc-green",
            SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.05, 0.9, 0.05); }",
            RenderBackground: true);
        var procOut = session.Capture(frame, 48, 48, skyEnvironment: procSky);
        Assert.True(procOut.Rgba[1] > 210 && procOut.Rgba[0] < 100);
    }

    [Fact, Trait("Category", "Gpu")]
    public void CharacterMaterialGuardrail_HostShadingNeverAppliesAutomaticSkySpecularOrDiffuse()
    {
        using var session = new D3D12FrameSession();
        var frame = TwoMaterialFrame(charSpecular: 2f); // high specular power, low diffuse so any automatic sky IBL stands out clearly

        byte[] whiteEq = new byte[4 * 4];
        for (int i = 0; i < 4; i++) { whiteEq[i * 4 + 0] = 0; whiteEq[i * 4 + 1] = 255; whiteEq[i * 4 + 2] = 0; whiteEq[i * 4 + 3] = 255; }

        var skyNoBg = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "bright-green",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("green-eq", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, whiteEq),
            Intensity: 4f,
            AllowCharacterDiffuseAmbient: false,
            RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Environment]);

        var baseRes = session.Capture(frame, 64, 64);
        var skyRes = session.Capture(frame, 64, 64, skyEnvironment: skyNoBg);

        // Left quad = material 0 (Character): MUST be bit-exact to baseline (0 automatic sky specular or diffuse)!
        int charIdx = (32 * 64 + 48) * 4; // RH camera mirrors X: -X is screen right, +X is screen left
        Assert.Equal(baseRes.Rgba[charIdx + 0], skyRes.Rgba[charIdx + 0]);
        Assert.Equal(baseRes.Rgba[charIdx + 1], skyRes.Rgba[charIdx + 1]);
        Assert.Equal(baseRes.Rgba[charIdx + 2], skyRes.Rgba[charIdx + 2]);

        // Right quad = material 1 (Environment): MUST receive bright green sky diffuse!
        int envIdx = (32 * 64 + 16) * 4;
        Assert.True(skyRes.Rgba[envIdx + 1] > baseRes.Rgba[envIdx + 1] + 30,
            $"Environment material should receive sky diffuse: baseG={baseRes.Rgba[envIdx + 1]}, skyG={skyRes.Rgba[envIdx + 1]}");
    }

    [Fact, Trait("Category", "Gpu")]
    public void CharacterDiffuseAmbientOptIn_SamplesMdaSampleSkyDiffuseOnlyWhenExplicitlyAllowed()
    {
        const string styleHlsl = """
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color) {
                float3 skyAmb = MdaSampleSkyDiffuse(normalize(v.Normal));
                return float4(saturate(color.rgb + skyAmb), color.a);
            }
            """;
        var module = new D3D12PluginShaderModule("sky-optin-mod", styleHlsl, D3D12StyleShaderHookMask.FinalEntryPost);
        var reg = new D3D12PluginStyleRegistration("sky-optin-style", "Sky Opt-In Style",
            ShaderModules: new Dictionary<string, D3D12PluginShaderModule> { [module.ModuleId] = module });
        var styleMap = new D3D12SurfaceStyleMap(["sky-optin-style", "mmd"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: new D3D12PluginDrawData("sky-optin-mod")), new()],
            registeredStyles: [reg]);

        using var session = new D3D12FrameSession();
        var frame = TwoMaterialFrame();
        byte[] blueEq = [0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255];

        var skyBlocked = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "blue-eq",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("blue-eq-tex", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, blueEq),
            Intensity: 2f,
            AllowCharacterDiffuseAmbient: false,
            RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Environment]);
        var skyAllowed = skyBlocked with { AllowCharacterDiffuseAmbient = true };

        var blockedRes = session.Capture(frame, 64, 64, surfaceStyles: styleMap, skyEnvironment: skyBlocked);
        var allowedRes = session.Capture(frame, 64, 64, surfaceStyles: styleMap, skyEnvironment: skyAllowed);

        int charIdx = (32 * 64 + 48) * 4;
        Assert.True(allowedRes.Rgba[charIdx + 2] > blockedRes.Rgba[charIdx + 2] + 15,
            $"Allowed character diffuse ambient should brighten blue channel: blockedB={blockedRes.Rgba[charIdx + 2]}, allowedB={allowedRes.Rgba[charIdx + 2]}");
        Assert.True(allowedRes.Rgba[charIdx + 2] > allowedRes.Rgba[charIdx],
            $"Expected blue channel dominance after blue sky opt-in: R={allowedRes.Rgba[charIdx]}, B={allowedRes.Rgba[charIdx + 2]}");
    }

    [Fact]
    public void SkyIdentity_SeparatesSourceChangesFromPresentationAndPreservesRecordEquality()
    {
        var sky = new D3D12SkyEnvironmentDescriptor(true, "mutable", D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return 1.0; }");
        Assert.Equal(new Vector3(2f, 1f, 0f), (sky with { AmbientTint = new(2f, 1f, 0f) }).LinearAmbientTint);
        var copy = sky with { };
        var source = sky.ComputeSourceHash();
        var full = sky.ComputeFullIdentityHash();
        Assert.Equal(copy, sky);
        Assert.Equal(copy.GetHashCode(), sky.GetHashCode());
        var rotated = sky with { RotationRadians = 1f };
        Assert.Equal(source, rotated.ComputeSourceHash());
        Assert.NotEqual(full, rotated.ComputeFullIdentityHash());
        var changed = sky with { ProceduralHlslSource = "float3 MdaSampleProceduralSky(float3 d) { return 0.0; }" };
        Assert.NotEqual(source, changed.ComputeSourceHash());
        Assert.NotEqual(full, changed.ComputeFullIdentityHash());
    }

    [Fact, Trait("Category", "Gpu")]
    public void PathTracingSkyCopy_ResetsProgressiveHistoryOnlyWhenLightingChanges()
    {
        using var session = new D3D12FrameSession();
        var source = TwoMaterialFrame();
        var frame = new OriginalFrameScene(source.Surface, options: source.Options! with
        {
            PipelineMode = RenderPipelineMode.PathTracing,
            PathTracing = PathTracingOptions.Default with
            {
                ShadingMode = PathTracingShadingMode.Physical, SamplesPerFrame = 1, MaxAccumulatedFrames = 4,
                ProgressiveAccumulation = true, UseHardwareRayTracing = false, Denoiser = RayGiDenoiser.Off,
            }
        }, materials: source.Materials);
        var sky = new D3D12SkyEnvironmentDescriptor(true, "progressive", D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return 1.0; }");
        var bright = session.Capture(frame, 64, 64, skyEnvironment: sky);
        session.Capture(frame, 64, 64, skyEnvironment: sky with { });
        Assert.Equal(2, session.PathTracingStatistics!.AccumulatedFrames);
        var dark = session.Capture(frame, 64, 64, skyEnvironment: sky with { Intensity = 0f });
        Assert.Equal("LightingChanged", session.PathTracingStatistics!.HistoryResetReason);
        Assert.Equal(1, session.PathTracingStatistics.AccumulatedFrames);
        Assert.True(bright.Rgba[0] > dark.Rgba[0] + 100);
    }

    [Theory, Trait("Category", "Gpu")]
    [InlineData(false)]
    [InlineData(true)]
    public void SkyTint_UsesTheSameLinearRadianceInRayGiAndPathTracing(bool pathTracing)
    {
        var frame = TwoMaterialFrame();
        var sky = new D3D12SkyEnvironmentDescriptor(true, "white", D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return 1.0; }",
            MaterialRoles: [D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Environment]);
        var gi = pathTracing ? null : new RayGiOptions(Mode: LightingMode.SoftwareRayTracing,
            SamplesPerPixel: 8, Denoiser: RayGiDenoiser.Off, Strength: 1f);
        if (pathTracing)
        {
            frame = new OriginalFrameScene(frame.Surface, options: frame.Options! with
            {
                PipelineMode = RenderPipelineMode.PathTracing,
                PathTracing = PathTracingOptions.Default with
                {
                    ShadingMode = PathTracingShadingMode.Physical, SamplesPerFrame = 4, MaxBounces = 2,
                    ProgressiveAccumulation = false, UseHardwareRayTracing = false, Denoiser = RayGiDenoiser.Off,
                }
            }, materials: frame.Materials);
        }
        else
        {
            // The stylized fill floor depends on intensity independently of radiance.
            // Isolate the ray contribution while keeping the raster sky and receiver active.
            frame = new OriginalFrameScene(frame.Surface, options: frame.Options, materials: frame.Materials,
                lighting: new SceneLightingSnapshot([], settings: new(EnvironmentStrength: 0f)));
        }

        using var session = new D3D12FrameSession();
        var gray = sky with { AmbientTint = new Vector3(0.5f) };
        var tinted = session.Capture(frame, 64, 64, rayGiOptions: gi, skyEnvironment: gray);
        // IEC 61966-2-1 midpoint, same reference as the raster background and metal reflection.
        var reference = session.Capture(frame, 64, 64, rayGiOptions: gi,
            skyEnvironment: sky with { AmbientTint = Vector3.One, Intensity = 0.21404114f });
        Assert.Equal(reference.Rgba, tinted.Rgba);
        if (!pathTracing)
        {
            var raster = session.Capture(frame, 64, 64, skyEnvironment: gray);
            const int receiver = (32 * 64 + 16) * 4;
            Assert.True(tinted.Rgba[receiver] > raster.Rgba[receiver]);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public void PathTracingAndRayGi_ApplySkyToEnvironmentMaterialsAndIsolateCharacter()
    {
        using var session = new D3D12FrameSession();
        var frame = TwoMaterialFrame();
        byte[] eqGreen = [0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255];
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "pt-gi-green",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("pt-gi-eq", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, eqGreen),
            Intensity: 2f,
            AllowCharacterDiffuseAmbient: false,
            RenderBackground: true,
            MaterialRoles: [D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Environment]);

        // RayGI check
        var giOpts = new RayGiOptions(Mode: LightingMode.SoftwareRayTracing, SamplesPerPixel: 8, Denoiser: RayGiDenoiser.Off, Strength: 1f);
        var giBase = session.Capture(frame, 64, 64, rayGiOptions: giOpts);
        var giSky = session.Capture(frame, 64, 64, rayGiOptions: giOpts, skyEnvironment: sky);
        int bgIdx = 0;
        int charIdx = (32 * 64 + 48) * 4;
        int envIdx = (32 * 64 + 16) * 4;
        Assert.True(giSky.Rgba[bgIdx + 1] > 200);
        Assert.Equal(giBase.Rgba[charIdx + 1], giSky.Rgba[charIdx + 1]);
        Assert.True(giSky.Rgba[envIdx + 1] > giBase.Rgba[envIdx + 1] + 20);

        // PathTracing Physical check
        var ptOpts = PathTracingOptions.Default with { ShadingMode = PathTracingShadingMode.Physical, SamplesPerFrame = 4, MaxAccumulatedFrames = 4, MaxBounces = 2, Denoiser = RayGiDenoiser.Off };
        var ptFrame = new OriginalFrameScene(frame.Surface, options: frame.Options! with { PipelineMode = RenderPipelineMode.PathTracing, PathTracing = ptOpts }, materials: frame.Materials);
        var ptSky = session.Capture(ptFrame, 64, 64, skyEnvironment: sky);
        Assert.True(ptSky.Rgba[bgIdx + 1] > 200);
        Assert.True(ptSky.Rgba[envIdx + 1] > 100);
    }

    [Fact]
    public void SkyPluginAdapter_MissingProviderFallsBackSafelyToOff()
    {
        var frame = TwoMaterialFrame();
        var missingState = new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "non-existent");
        var desc = D3D12SkyPluginAdapter.BuildDescriptor(frame, 0f, 0u, D3D12ViewSkyCatalog.Empty, missingState);
        Assert.False(desc.Enabled);
        Assert.Equal(D3D12SkyEnvironmentDescriptor.Off, desc);
    }

    [Theory, Trait("Category", "Gpu")]
    [InlineData(RayGiDenoiser.Spatial, false)]
    [InlineData(RayGiDenoiser.TemporalSpatial, false)]
    [InlineData(RayGiDenoiser.Spatial, true)]
    [InlineData(RayGiDenoiser.TemporalSpatial, true)]
    public void RayGiWithDenoisersAndPreviewAcceleration_WorksWithSkyEnvironmentAndIsolatesCharacter(
        RayGiDenoiser denoiser,
        bool previewAcceleration)
    {
        using var session = new D3D12FrameSession();
        var frame = TwoMaterialFrame();
        byte[] eqGreen = [0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255];
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "gi-denoiser-green",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("gi-denoiser-eq", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, eqGreen),
            Intensity: 2f,
            AllowCharacterDiffuseAmbient: false,
            RenderBackground: true,
            MaterialRoles: [D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Environment]);

        var giOpts = new RayGiOptions(
            Mode: LightingMode.SoftwareRayTracing,
            SamplesPerPixel: 4,
            Composition: RayGiComposition.ToonPalette,
            Denoiser: denoiser,
            Strength: 1f)
        {
            PreviewAcceleration = previewAcceleration,
        };

        var giBase = session.Capture(frame, 64, 64, rayGiOptions: giOpts);
        var giSky = session.Capture(frame, 64, 64, rayGiOptions: giOpts, skyEnvironment: sky);

        int bgIdx = 0;
        int charIdx = (32 * 64 + 48) * 4;
        int envIdx = (32 * 64 + 16) * 4;
        Assert.True(giSky.Rgba[bgIdx + 1] > 200, $"Expected green sky background > 200, got {giSky.Rgba[bgIdx + 1]}");
        Assert.Equal(giBase.Rgba[charIdx + 1], giSky.Rgba[charIdx + 1]);
        Assert.True(giSky.Rgba[envIdx + 1] > giBase.Rgba[envIdx + 1] + 20,
            $"Expected denoised RayGI sky to illuminate Environment: baseG={giBase.Rgba[envIdx + 1]}, skyG={giSky.Rgba[envIdx + 1]}");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task SkyPluginAdapter_ViewRendererUpdateSkyEnvironmentRebuildsDescriptorAsync()
    {
        var frame = TwoMaterialFrame();
        var plan = new OfflineFramePlan(64, 64, new(30), 0, 2);
        var offline = new OfflineFrame(plan.GetSample(0), 64, 64, frame, null, null, null);
        var ct = TestContext.Current.CancellationToken;

        var skyDef = new StubProceduralSkyDef("proc-green", "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.0, 0.9, 0.0); }");
        var skyCatalog = new D3D12ViewSkyCatalog([skyDef]);

        await using var renderer = new D3D12ViewRenderer(
            new ViewRenderRequest(64, 64),
            skyCatalog: skyCatalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: "proc-green"));

        using var baseImg = await renderer.CaptureAsync(offline, ct);
        Assert.True(baseImg.Pixels.Span[1] < 40);

        await renderer.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "proc-green"), ct);
        using var skyImg = await renderer.CaptureAsync(offline, ct);
        Assert.True(skyImg.Pixels.Span[1] > 200, $"Expected procedural green sky background > 200, got {skyImg.Pixels.Span[1]}");

        await renderer.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: "proc-green"), ct);
        using var offImg = await renderer.CaptureAsync(offline, ct);
        Assert.Equal(baseImg.Pixels.ToArray(), offImg.Pixels.ToArray());
    }

    private sealed class StubProceduralSkyDef(string id, string hlsl) : ISkyEnvironmentDefinition
    {
        public string EnvironmentId => id;
        public LocalizedText DisplayName => new(id);
        public LocalizedText? Description => null;
        public string? Author => null;
        public Version Version => new(1, 0, 0);
        public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context)
            => new(SkyEnvironmentSourceKind.Procedural, ProceduralHlslSource: hlsl);
    }

    private static OriginalFrameScene TwoMaterialFrame(float charSpecular = 10f)
    {
        // Material 0: left/char quad (x in [-1.8, -0.2]); Material 1: right/env quad (x in [0.2, 1.8])
        SceneVertex[] vertices =
        [
            new(new(-1.8f, -0.8f, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(-0.2f, -0.8f, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(-0.2f,  0.8f, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.8f,  0.8f, 0), -Vector3.UnitZ, new(0, 0)),

            new(new(0.2f, -0.8f, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(1.8f, -0.8f, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(1.8f,  0.8f, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(0.2f,  0.8f, 0), -Vector3.UnitZ, new(0, 0)),
        ];
        byte[] gray = [120, 120, 120, 255];
        var scene = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6],
            [
                new("char-mat", 0, 6, Vector4.One, new(0.2f), Vector3.Zero, charSpecular, 0),
                new("env-mat", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, 0),
            ],
            [new("gray", 1, 1, gray)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);

        var profile = new OriginalStyleProfile(new(0.1f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        var flags = new OriginalFrameMaterialFlags[]
        {
            new(true, true, false) { UseSceneLighting = false },
            new(true, true, false) { UseSceneLighting = true },
        };
        return new(
            new(scene, [new(Vector3.One, DoubleSided: true), new(Vector3.One, DoubleSided: true)], profile),
            options: new(OriginalAlphaBlendMode.Normal, true, false),
            materials: flags);
    }
}
