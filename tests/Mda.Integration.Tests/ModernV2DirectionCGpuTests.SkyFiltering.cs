// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class ModernV2DirectionCGpuTests
{
    [Fact]
    public void SkyPrefilterCubemap_ReplacingFacesOnUsedDescriptorUpdatesEveryMip()
    {
        using var session = new D3D12FrameSession();
        static D3D12SkyEnvironmentDescriptor Sky(byte red) => new(
            Enabled: true, SourceKind: D3D12SkyEnvironmentSourceKind.Cubemap,
            CubemapFaces: Enumerable.Range(0, 6).Select(face => new D3D12PluginInlineTexture(
                $"face-{face}", 1, 1, D3D12PluginTexturePixelFormat.R8Unorm, new byte[] { red })).ToArray(),
            RenderBackground: false);

        var dark = Sky(0);
        Assert.All(CaptureSkyMipProbes(session, dark), pixel => Assert.Equal(0, pixel[0]));
        var white = Sky(255);
        var changed = dark with { CubemapFaces = white.CubemapFaces };
        var samples = CaptureSkyMipProbes(session, changed);
        Assert.All(samples, pixel => Assert.Equal(255, pixel[0]));
        Assert.Equal(CaptureSkyMipProbes(session, white), samples);
        Assert.All(CaptureSkyMipProbes(session, dark), pixel => Assert.Equal(0, pixel[0]));
    }

    [Fact]
    public void SkyPrefilterCubemap_PreservesTileEnergyAcrossPhasesAndFractionalFootprints()
    {
        using var session = new D3D12FrameSession();

        // Every 4x4 source footprint contains four white texels. Shifting the
        // block away from the tap at its center must preserve 1/4 linear (sRGB 137).
        var centered = CaptureTiles(512, (x, y) => IsWhite(x) && IsWhite(y));
        var shifted = CaptureTiles(512, (x, y) => IsWhite(x + 2) && IsWhite(y));
        Assert.All(centered, value => Assert.Equal(137, value));
        Assert.Equal(centered, shifted);

        // At 320/128 = 2.5, one white texel straddles four footprints. Each
        // receives 1/4 of that texel over area 6.25, i.e. 0.04 linear (sRGB 56).
        var fractional = CaptureTiles(320, (x, y) => x % 5 == 2 && y % 5 == 2);
        Assert.All(fractional, value => Assert.InRange((int)value, 55, 57));

        static bool IsWhite(int coordinate) => coordinate % 4 is 1 or 2;

        byte[] CaptureTiles(int size, Func<int, int, bool> white)
        {
            byte[] pixels = new byte[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    pixels[y * size + x] = white(x, y) ? byte.MaxValue : (byte)0;

            var sky = new D3D12SkyEnvironmentDescriptor(
                Enabled: true,
                SourceKind: D3D12SkyEnvironmentSourceKind.Cubemap,
                CubemapFaces: Enumerable.Range(0, 6).Select(face => new D3D12PluginInlineTexture(
                    $"tile-{face}", size, size, D3D12PluginTexturePixelFormat.R8Unorm, pixels)).ToArray(),
                RenderBackground: false);
            var values = CaptureSkyMipProbes(session, sky).Select(pixel => pixel[0]).ToArray();
            TestContext.Current.TestOutputHelper?.WriteLine($"Tile size {size}, sRGB by mip {string.Join(",", values)}");
            return values;
        }
    }
}
