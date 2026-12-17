// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EndfieldPaletteShaderTests
{
    public static IEnumerable<object[]> Variants()
    {
        foreach (bool hair in new[] { false, true })
        foreach (bool rim in new[] { false, true })
            yield return [hair, rim];
    }

    [Theory, MemberData(nameof(Variants)), Trait("Category", "SlowShaderCompile")]
    public void AllHairRimVariantsCompileInModernV2(bool hair, bool rim)
    {
        string moduleId = T8dTestHelpers.ResolveEndfieldModuleId(hair, rim, matcap: true, palette: true, baseImage: false);
        byte[] bytes = T8dTestHelpers.CompileEndfieldV2Pixel(moduleId);
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, bytes[..4]);
        string source = T8dTestHelpers.GetEndfieldV2Source(moduleId);
        Assert.Contains("MdaV2EvaluateSurface", source, StringComparison.Ordinal);
        var spec = T8dTestHelpers.GetEndfieldV2Spec(moduleId);
        Assert.Equal(hair, spec.ExtraDefines is not null && spec.ExtraDefines.ContainsKey("ENDFIELD_HAIR"));
    }

    [Fact]
    public void HostConstantAbiMatchesThreeShaderVectors()
    {
        var matcap = T8dTestHelpers.EndfieldMatcap(coupleEndfieldPalette: true);
        var palette = new EndfieldPaletteSpec(new(.2f, .3f, .4f), .6f, .7f, .8f, .9f).ToBinding();
        var draw = T8dTestHelpers.BuildEndfieldDrawData([matcap, palette])!;
        var vecs = T8dTestHelpers.ReadCbvVectors(draw);
        Assert.Equal(10, vecs.Length); // 7 matcap vectors + 3 palette vectors
        Assert.Equal(new Vector4(.6f, .7f, .9f, 0), vecs[7]);
        Assert.Equal(new Vector4(.2f, .3f, .4f, .8f), vecs[8]);
        Assert.Equal(Vector4.Zero, vecs[9]);
    }

    [Fact]
    public void MissingModuleFailsBeforeCompilation()
        => Assert.Throws<InvalidOperationException>(() =>
            T8dTestHelpers.GetEndfieldV2Spec("nonexistent-endfield-module"));
}
