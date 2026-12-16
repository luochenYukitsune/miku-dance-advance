// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class RayGiTemporalContractTests
{
    [Fact]
    public void TemporalIsOptInAndRequiresIncidentRadiance()
    {
        Assert.Equal(RayGiDenoiser.Off,new RayGiOptions().Denoiser);
        Assert.Equal(0,(int)RayGiDenoiser.Off);Assert.Equal(1,(int)RayGiDenoiser.Spatial);
        Assert.Throws<ArgumentException>(()=>new RayGiOptions(Denoiser:RayGiDenoiser.TemporalSpatial).Validate());
        var options=new RayGiOptions(LightingMode.SoftwareRayTracing,Composition:RayGiComposition.ToonPalette,Denoiser:RayGiDenoiser.TemporalSpatial);
        options.Validate();Assert.True(D3D12RayGiRenderer.IsTemporalEnabled(options));
        Assert.False(D3D12RayGiRenderer.IsTemporalEnabled(options with {Strength=0}));
        Assert.False(D3D12RayGiRenderer.IsTemporalEnabled(options with {Mode=LightingMode.Legacy}));
        Assert.False(D3D12RayGiRenderer.IsTemporalEnabled(null));
        Assert.True(D3D12RayGiDenoiser.IsEnabled(options));
    }

    [Fact]
    public void SoftwareCompatibleTemporalShaderCompilesWithoutGpuExecution()
    {
        var result=new DxcShaderCompiler().CompileCompute(D3D12RayGiTemporalPass.Source,"CSMain","cs_6_0");
        Assert.NotEmpty(result.Dxil);Assert.Equal("cs_6_0",result.Profile);
    }
}
