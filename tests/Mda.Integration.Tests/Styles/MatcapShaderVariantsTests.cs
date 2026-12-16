// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;

namespace Mda.Integration.Tests;

public sealed class MatcapShaderVariantsTests
{
    public static IEnumerable<object[]> Variants()
    {
        foreach (bool hair in new[] { false, true })
        foreach (bool rim in new[] { false, true })
            yield return [hair, rim];
    }

    [Theory, MemberData(nameof(Variants)), Trait("Category", "SlowShaderCompile")]
    public void EveryMatcapVariantCompilesInModernV2(bool hair, bool rim)
    {
        string moduleId = T8dTestHelpers.ResolveEndfieldModuleId(hair, rim, matcap: true, palette: false, baseImage: false);
        var bytes = T8dTestHelpers.CompileEndfieldV2Pixel(moduleId);
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, bytes[..4]);
        string source = T8dTestHelpers.GetEndfieldV2Source(moduleId);
        Assert.Contains("MdaV2EvaluateSurface", source, StringComparison.Ordinal);
        var spec = T8dTestHelpers.GetEndfieldV2Spec(moduleId);
        Assert.Equal(hair, spec.ExtraDefines is not null && spec.ExtraDefines.ContainsKey("ENDFIELD_HAIR"));
    }

    [Fact]
    public void MissingModuleFailsExplicitlyBeforeShaderCompilation()
        => Assert.Throws<InvalidOperationException>(() =>
            T8dTestHelpers.GetEndfieldV2Spec("nonexistent-endfield-module"));
}
