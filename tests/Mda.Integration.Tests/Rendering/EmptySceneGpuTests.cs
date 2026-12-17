// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category", "Gpu")]
public sealed class EmptySceneGpuTests
{
    [Theory]
    [InlineData(LightingMode.Legacy)]
    [InlineData(LightingMode.SoftwareRayTracing)]
    [InlineData(LightingMode.HardwareRayTracing)]
    public void AllHiddenClearsOnGpuWithoutGeometryOrGiAndCanReshow(LightingMode mode)
    {
        using var session = new D3D12FrameSession();
        var visible = D3D12OriginalFrameTests.Alpha(false, 0, 0);
        var before = session.Capture(visible, 65, 49);
        byte[] expectedVisibleBg = before.Rgba.AsSpan(0, 4).ToArray();
        var empty = new OriginalFrameScene(new OriginalStyleScene(SceneSnapshot.CreateEmpty(), []),
            options: new(OriginalAlphaBlendMode.Normal, true, false) { RayGi = new(Mode: mode) });
        var blank = session.Capture(empty, 65, 49);
        Assert.Equal(0, session.Statistics!.SceneDrawCalls);
        AssertBackground(blank, expectedVisibleBg, expectedDrawCalls: 1);
        using (var gpu = session.Render(empty, 65, 49))
        {
            Assert.Equal(0, gpu.Statistics.SceneDrawCalls);
            Assert.Equal(0, gpu.Statistics.ReadbackCount);
        }
        Assert.Equal(before.Rgba, session.Capture(visible, 65, 49).Rgba);

        var ungradedEmpty = new OriginalFrameScene(empty.Surface,
            options: empty.Options! with { ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None) });
        var fastBlank = session.Capture(ungradedEmpty, 65, 49);
        AssertBackground(fastBlank, [20, 24, 32, 255], expectedDrawCalls: 0);
    }

    [Fact]
    public void D3D12FrameRendererAcceptsExplicitEmptySnapshot()
    {
        using var d3d12 = new D3D12FrameRenderer();
        var frame = new OriginalFrameScene(new OriginalStyleScene(SceneSnapshot.CreateEmpty(), []));
        var graded = d3d12.Render(frame, 65, 49);
        Assert.Equal(0, d3d12.LastSceneDrawCalls);
        AssertBackground(graded, ComputeDefaultGtUchimuraBackground(), expectedDrawCalls: 1);

        var ungraded = new OriginalFrameScene(frame.Surface,
            options: new(OriginalAlphaBlendMode.Normal, true, false)
            {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None),
            });
        AssertBackground(d3d12.Render(ungraded, 65, 49), [20, 24, 32, 255], expectedDrawCalls: 0);
    }

    [Fact]
    public void HiddenSceneClearsPreviousNativeLightStatistics()
    {
        using var session = new D3D12FrameSession();
        var source = D3D12OriginalFrameTests.Alpha(false, 0, 0);
        var lights = new SceneLightingSnapshot([new(Guid.NewGuid(), "sun", SceneLightKind.Directional,
            Vector3.Zero, Quaternion.Identity, Vector3.One)]);
        var lit = session.Capture(new(source.Surface, source.Outline, source.OutlineOptions, source.Options,
            source.Materials, lights), 65, 49);
        Assert.NotNull(session.NativeLightStatistics);
        var hidden = new OriginalFrameScene(new OriginalStyleScene(SceneSnapshot.CreateEmpty(), []), lighting: lights);
        AssertBackground(session.Capture(hidden, 65, 49), lit.Rgba.AsSpan(0, 4).ToArray(), expectedDrawCalls: 1);
        Assert.Null(session.NativeLightStatistics);
        Assert.Null(session.RayGiStatistics);
    }

    private static byte[] ComputeDefaultGtUchimuraBackground()
    {
        static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        static float LinearToSrgb(float c) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(Math.Clamp(c, 0f, 1f), 1f / 2.4f) - 0.055f;
        const float M = 0.12f, C = 1.04f;
        Vector3 lin = new(SrgbToLinear(20f / 255f), SrgbToLinear(24f / 255f), SrgbToLinear(32f / 255f));
        float peak = MathF.Max(lin.X, MathF.Max(lin.Y, lin.Z));
        float mappedPeak = M * MathF.Pow(peak / M, C);
        Vector3 mapped = lin * (mappedPeak / peak);
        return
        [
            (byte)MathF.Round(LinearToSrgb(mapped.X) * 255f),
            (byte)MathF.Round(LinearToSrgb(mapped.Y) * 255f),
            (byte)MathF.Round(LinearToSrgb(mapped.Z) * 255f),
            255,
        ];
    }

    private static void AssertBackground(RenderedFrame frame, byte[] expectedRgba, int expectedDrawCalls)
    {
        Assert.Equal(expectedDrawCalls, frame.DrawCalls);
        for(int pixel = 0; pixel < frame.Width * frame.Height; pixel++)
            Assert.Equal(expectedRgba, frame.Rgba.AsSpan(pixel * 4, 4).ToArray());
    }
}
