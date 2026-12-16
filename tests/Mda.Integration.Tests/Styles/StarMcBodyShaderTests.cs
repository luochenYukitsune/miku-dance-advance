// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class StarMcBodyShaderTests
{
    [Theory]
    [InlineData(T8cTestHelpers.StarRailStyleId)]
    [InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "SlowShaderCompile")]
    public void MappedBodyAndSharedHairCompileInModernV2(string family)
    {
        var code = T8cTestHelpers.CompilePluginV2Surface(family, "body");
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, code[..4]);
        var vertexCode = T8cTestHelpers.CompileCoreV2Vertex();
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, vertexCode[..4]);
    }

    [Fact]
    public void UnsupportedFamilyFailsBeforeCompilation()
    {
        Assert.Throws<KeyNotFoundException>(() => T8cTestHelpers.GetV2ShaderSpec(T8cTestHelpers.MmdStyleId, "body"));
        Assert.Throws<InvalidOperationException>(() => T8cTestHelpers.CompilePluginV2Surface(T8cTestHelpers.EndfieldStyleId, "body"));
    }
}
