// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EndfieldBaseImageShaderTests
{
    public static IEnumerable<object[]> Variants()=>EndfieldPaletteShaderTests.Variants();

    [Theory,MemberData(nameof(Variants)),Trait("Category","SlowShaderCompile")]
    public void AllHairRimVariantsCompileInModernV2(bool hair,bool rim)
    {
        string moduleId=T8dTestHelpers.ResolveEndfieldModuleId(hair,rim,matcap:true,palette:true,baseImage:true);
        byte[] shader=T8dTestHelpers.CompileEndfieldV2Pixel(moduleId);
        Assert.Equal(new byte[]{68,88,66,67},shader[..4]);
        string source=T8dTestHelpers.GetEndfieldV2Source(moduleId);
        Assert.Contains("MdaV2EvaluateSurface",source);
    }

    [Fact]
    public void EightVectorHostAbiMatchesExplicitShaderInputs()
    {
        var matcap=T8dTestHelpers.EndfieldMatcap(coupleEndfieldPalette:true);
        var palette=new EndfieldPaletteSpec(Vector3.Zero).ToBinding();
        static float Linear(float c) => MathF.Pow((c + .055f) / 1.055f, 2.4f);
        var baseImg=new EndfieldBaseImageSpec(new(.1f,.2f,.3f),new(.4f,.5f,.6f),new(.7f,.8f,.9f),new(1,2,3),
            ShadowFactor:.2f,WarmTint:.3f,Contrast:.4f,Saturation:.5f,DetailBlue:.6f,ShadowStrength:.7f).ToBinding();
        var draw=T8dTestHelpers.BuildEndfieldDrawData([matcap,palette,baseImg])!;
        var vecs=T8dTestHelpers.ReadCbvVectors(draw);
        Assert.Equal(25, vecs.Length);
        Assert.Equal(new Vector4(.1f,.2f,.3f,.4f),vecs[17]);
        Assert.Equal(new Vector4(Linear(.4f), Linear(.5f), Linear(.6f), .2f),vecs[18]);
        Assert.Equal(new Vector4(Linear(.7f), Linear(.8f), Linear(.9f), .3f),vecs[19]);
        Assert.Equal(new Vector4(1,2,3,.5f),vecs[20]);
        Assert.Equal(new Vector4(.6f,.7f,0,0),vecs[21]);
        Assert.Equal(Vector4.Zero,vecs[22]);
    }

    [Fact]
    public void MissingModuleFailsBeforeCompilation()=>Assert.Throws<InvalidOperationException>(()=>
        T8dTestHelpers.GetEndfieldV2Spec("nonexistent-endfield-module"));
}
