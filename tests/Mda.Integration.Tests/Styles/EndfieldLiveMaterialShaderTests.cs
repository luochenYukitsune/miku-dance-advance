// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EndfieldLiveMaterialShaderTests
{
    [Theory, MemberData(nameof(EndfieldPaletteShaderTests.Variants), MemberType=typeof(EndfieldPaletteShaderTests))]
    public void DynamicConsumersCompileInModernV2(bool hair,bool rim)
    {
        string moduleId=T8dTestHelpers.ResolveEndfieldModuleId(hair,rim,matcap:true,palette:true,baseImage:true);
        byte[] shader=T8dTestHelpers.CompileEndfieldV2Pixel(moduleId);
        Assert.Equal(new byte[]{68,88,66,67},shader[..4]);
        string source=T8dTestHelpers.GetEndfieldV2Source(moduleId);
        Assert.Contains("MdaV2EvaluateSurface",source);
    }

    [Fact]
    public void SevenVectorMatcapAbiCarriesOptionalNumericalRange()
    {
        var binding=T8dTestHelpers.EndfieldMatcap(0,1,2,T8dTestHelpers.EncodingLinearRgb,0,new(.2f),Vector3.One,
            highlightRange:new(.3f,.8f,new(Vector3.UnitX,.35f,1.5f)));
        var draw=T8dTestHelpers.BuildEndfieldDrawData([binding])!;
        var vecs=T8dTestHelpers.ReadCbvVectors(draw);
        Assert.Equal(25, vecs.Length);
        Assert.Equal(new Vector4(1,.3f,.8f,1.5f),vecs[11]);
        Assert.Equal(new Vector4(1,0,0,.35f),vecs[12]);
    }

    [Fact]
    public void LiveEnumIsRejectedByAllNonReceivedBaseImageInputs()
    {
        var matcap=T8dTestHelpers.EndfieldMatcap(coupleEndfieldPalette:true);
        var palette=new EndfieldPaletteSpec(Vector3.Zero).ToBinding();
        var binding=new EndfieldBaseImageSpec(Vector3.One,Vector3.One,Vector3.One,Vector3.One);
        Assert.False(T8dTestHelpers.ValidateEndfield([matcap,palette,(binding with {BaseInputMode=T8dTestHelpers.ModeRendererDiffuse}).ToBinding()]).IsValid);
        Assert.False(T8dTestHelpers.ValidateEndfield([matcap,palette,(binding with {DetailInputMode=T8dTestHelpers.ModeRendererDiffuse}).ToBinding()]).IsValid);
        Assert.False(T8dTestHelpers.ValidateEndfield([matcap,palette,(binding with {ShadowInputMode=T8dTestHelpers.ModeRendererDiffuse}).ToBinding()]).IsValid);
    }

    private static int Count(string source,string text)=>source.Split(text,StringSplitOptions.None).Length-1;
}
