// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class NativeLightShaderTests
{
    [Theory]
    [InlineData("ShadowDepth.hlsl", "VSDepth", "vs_6_0")]
    [InlineData("ShadowDepth.hlsl", "PSDepthCutout", "ps_6_0")]
    [InlineData("BasePass.hlsl", "VSMainV2", "vs_6_0")]
    [InlineData("BasePass.hlsl", "PSMainV2", "ps_6_0")]
    public void NativeLightAndDepthShadersCompileCleanlyViaDxc(string fileName, string entry, string profile)
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var source = ModernV2ShaderLibrary.ReadEmbedded(fileName);
        var compiled = profile.StartsWith("vs_", StringComparison.Ordinal)
            ? dxc.CompileVertex(source, entry, profile, ModernV2ShaderLibrary.SharedIncludeSource, sourceName: $"ModernV2/{fileName}")
            : dxc.CompilePixel(source, entry, profile, ModernV2ShaderLibrary.SharedIncludeSource, sourceName: $"ModernV2/{fileName}");
        Assert.Equal("DXBC"u8.ToArray(), compiled.Dxil[..4]);
    }
}
