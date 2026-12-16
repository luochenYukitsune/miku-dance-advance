// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class SubTextureGiRasterShaderTests
{
    [Fact]
    public void ModernV2BasePassIncludesSubTextureAndMorphContractsViaDxc()
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var vs = dxc.CompileVertex(
            ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl"),
            "VSMainV2",
            "vs_6_0",
            ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: "ModernV2/BasePass.hlsl");
        var ps = dxc.CompilePixel(
            ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl"),
            "PSMainV2",
            "ps_6_0",
            ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: "ModernV2/BasePass.hlsl");
        Assert.NotEmpty(vs.Dxil);
        Assert.NotEmpty(ps.Dxil);

        string materialCommon = ModernV2ShaderLibrary.ReadEmbedded("MaterialCommon.hlsli");
        Assert.Contains("MdaV2MorphSphereColor", materialCommon, StringComparison.Ordinal);
        Assert.Contains("MDA_MAT_SUB_TEXTURE_ADD", materialCommon, StringComparison.Ordinal);
    }
}
