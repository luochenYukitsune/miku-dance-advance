// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EndfieldSourceInputsShaderTests
{
    [Fact]
    public void OneCapturedPackedSampleFeedsIndependentSourceNormalsAndSingleCpre()
    {
        byte[] shader=T8dTestHelpers.CompileEndfieldV2Pixel("hair-rim-matcap-palette-base");
        Assert.Equal(new byte[]{68,88,66,67},shader[..4]);
        string source=T8dTestHelpers.GetEndfieldV2Source("hair-rim-matcap-palette-base");
        Assert.Contains("MdaV2EvaluateSurface",source);
        Assert.Contains("EndfieldV2PerturbNormal",source);
        Assert.Contains("EndfieldV2SharedNormal",source);
        Assert.Contains("MdaV2LoadPluginFloat4",source);
    }

    [Fact]
    public void EightVectorBaseImageAbiKeepsExplicitWorldDirectionAndFacingBlend()
    {
        var matcap=T8dTestHelpers.EndfieldMatcap(coupleEndfieldPalette:true);
        var palette=new EndfieldPaletteSpec(Vector3.Zero).ToBinding();
        var baseImg=new EndfieldBaseImageSpec(new(.2f),new(.3f),Vector3.One,Vector3.One,
            FacingBase:new(.65f),DirectionalShadow:new(Vector3.UnitX,.45f,3)).ToBinding();
        var draw=T8dTestHelpers.BuildEndfieldDrawData([matcap,palette,baseImg])!;
        var vecs=T8dTestHelpers.ReadCbvVectors(draw);
        Assert.Equal(25, vecs.Length);
        Assert.Equal(new Vector4(1,0,0,.45f),vecs[23]);
        Assert.Equal(new Vector4(1,.65f,1,3),vecs[24]);
    }

    private static int Count(string source,string text)=>source.Split(text,StringSplitOptions.None).Length-1;
}
