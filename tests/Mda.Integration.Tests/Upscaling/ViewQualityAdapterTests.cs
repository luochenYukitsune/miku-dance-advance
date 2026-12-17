// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ViewQualityAdapterTests
{
    [Theory]
    [InlineData(ViewFsr1QualityPreset.UltraQuality, D3D12Fsr1QualityPreset.UltraQuality, 1476, 830)]
    [InlineData(ViewFsr1QualityPreset.Quality, D3D12Fsr1QualityPreset.Quality, 1280, 720)]
    [InlineData(ViewFsr1QualityPreset.Balanced, D3D12Fsr1QualityPreset.Balanced, 1129, 635)]
    [InlineData(ViewFsr1QualityPreset.Performance, D3D12Fsr1QualityPreset.Performance, 960, 540)]
    public void SpatialFallbackMapsSettingsAndKeepsRenderAndDisplayDimensionsSeparate(
        ViewFsr1QualityPreset neutral, D3D12Fsr1QualityPreset backend, int width, int height)
    {
        var options = D3D12ViewQuality.Upscaling(new(Upscaling: new()
        { Mode = ViewUpscalingMode.Fsr1, QualityPreset = neutral, EnableRcas = false, RcasSharpness = 1.75f }));
        Assert.Equal(D3D12SpatialUpscalingMode.Fsr1, options.Mode); Assert.Equal(backend, options.QualityPreset);
        Assert.False(options.EnableRcas); Assert.Equal(1.75f, options.RcasSharpness);
        Assert.Equal(new D3D12SpatialUpscalingDimensions(width, height, 1920, 1080), options.GetDimensions(1920, 1080));
    }

    [Fact]
    public void DefaultMappingUsesNativeDimensions()
    {
        var options = D3D12ViewQuality.Upscaling(new());
        Assert.Equal(D3D12SpatialUpscalingMode.Off, options.Mode);
        Assert.Equal(new D3D12SpatialUpscalingDimensions(1920, 1080, 1920, 1080), options.GetDimensions(1920, 1080));
    }
}
