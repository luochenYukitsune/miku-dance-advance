// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class CharacterDirectLightPaletteShaderTests
{
    [Fact]
    public void ModernV2SurfaceAndMaterialCommonCompileCleanlyViaDxc()
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = dxc.CompilePixel(
            ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl"),
            "PSMainV2",
            "ps_6_0",
            ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: "ModernV2/BasePass.hlsl");

        Assert.True(compiled.Dxil.Length > 32);
        Assert.Equal("DXBC"u8.ToArray(), compiled.Dxil[..4]);
        string materialCommon = ModernV2ShaderLibrary.ReadEmbedded("MaterialCommon.hlsli");
        Assert.Contains("MdaV2MorphDiffuseColor", materialCommon, StringComparison.Ordinal);
        Assert.Contains("MdaV2MorphToonColor", materialCommon, StringComparison.Ordinal);
    }
}
