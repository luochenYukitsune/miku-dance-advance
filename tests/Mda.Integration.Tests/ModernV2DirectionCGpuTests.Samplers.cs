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

public sealed partial class ModernV2DirectionCGpuTests
{
    [Fact]
    public void BindlessSamplers_ResolveEachPrefilteredSkyMipAndPreserveBorderColors()
    {
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-sampler-peak",
            SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return pow(saturate(-d.z), 32.0); }",
            RenderBackground: false);

        using var session = new D3D12FrameSession();
        var pixels = CaptureSkyMipProbes(session, sky);
        var peaks = pixels.Select(pixel => pixel[0]).ToArray();
        TestContext.Current.TestOutputHelper?.WriteLine($"Sky peak by mip: {string.Join(",", peaks)}");

        // Broadening the GGX lobe averages progressively more of the dark surroundings.
        Assert.True(peaks[0] > 240 && peaks[^1] < 100);
        for (int i = 1; i < peaks.Length; i++)
            Assert.True(peaks[i] < peaks[i - 1], $"Sky peak did not decrease from mip {i - 1} to {i}.");
        Assert.All(pixels, pixel =>
        {
            Assert.Equal(255, pixel[1]);
            Assert.Equal(0, pixel[2]);
        });
    }

    private static byte[][] CaptureSkyMipProbes(D3D12FrameSession session, D3D12SkyEnvironmentDescriptor sky)
    {
        const int mipCount = 6;
        var quad = new QuadMaterialSpec("Sky probe", MaterialSemanticRole.Stage, Vector4.One, Vector3.Zero, 1f);
        var frame = CreateQuadScene(Enumerable.Repeat(quad, mipCount).ToArray(), Vector3.UnitZ, Vector3.Zero);
        var options = frame.Options! with
        {
            ModernV2 = frame.Options.ModernV2! with { ToneMapping = ModernV2ToneMappingMode.None }
        };
        var scene = new OriginalFrameScene(frame.Surface, options: options, materials: frame.Materials);

        // Each quad requests a different LOD at the same direction. The other channels
        // check the entire RGBA border outside the flat normal texture.
        var probe = new ModernV2PluginSurfaceShaderSpec("test.sky.sampler", """
            #include "ModernV2/SurfaceContract.hlsli"
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                if (g_PbrResourceIndices.x == MDA_INVALID_RESOURCE)
                    return o;
                float mip = (float)drawData.MaterialMeta.w;
                float peak = MdaV2SampleSkyRadiance(g_PbrResourceIndices.x, float3(0, 0, -1), mip).r;
                float2 outside = float2(-2, -2);
                float4 white = SampleBindless2DLevel(g_GlobalTexIndices.y, MDA_SAMPLER_LINEAR_BORDER_WHITE, outside, 0);
                float4 black = SampleBindless2DLevel(g_GlobalTexIndices.y, MDA_SAMPLER_LINEAR_BORDER_BLACK, outside, 0);
                o.ColorLinear = float3(peak, all(white == 1.0) ? 1.0 : 0.0, all(black == 0.0) ? 0.0 : 1.0);
                return o;
            }
            """);
        session.ModernV2PluginStyles = new RoleOverrideStyle(new(SurfaceShader: probe));
        var image = CaptureChecked(session, scene, sky);
        return Enumerable.Range(0, mipCount).Select(i => SampleQuadCenter(image, i, mipCount)).ToArray();
    }
}
