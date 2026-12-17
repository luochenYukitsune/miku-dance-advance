// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

// Verified scope and execution evidence: docs/stages/2026-10-24-native-diffusion.md.
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12DiffusionGpuTests
{
    [Theory]
    [InlineData("PostBloom.hlsl", "PSDiffusionBlur", "ps_6_0")]
    [InlineData("PostToneMap.hlsl", "PSToneMap", "ps_6_0")]
    public void NativeStagesCompile(string fileName, string entry, string target)
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = dxc.CompilePixel(
            ModernV2ShaderLibrary.ReadEmbedded(fileName),
            entry,
            target,
            ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: $"ModernV2/{fileName}");
        Assert.NotEmpty(compiled.Dxil);
    }

    [Theory, Trait("Category","Gpu")]
    [InlineData(1,1,.7f,.002f)]
    [InlineData(1,17,1f,.01f)]
    [InlineData(23,1,.7f,.01f)]
    [InlineData(65,49,.7f,.01f)]
    [InlineData(129,97,1f,.002f)]
    [InlineData(65,49,.7f,0f)]
    public void BothUnormStoresMatchIndependentBilinearClampOracle(int width,int height,float strength,float extent)
    {
        using var session=new D3D12FrameSession();
        var frame=Frame();
        var baseline=session.Capture(frame,width,height);
        int baselineRgPasses=session.ModernV2Statistics!.RenderGraph!.ExecutedPasses;
        var actual=session.Capture(frame,width,height,diffusion:new(true,strength,extent));
        var expected=DiffusionReferenceImage.Apply(baseline.Rgba,width,height,strength,extent);
        for(int i=0;i<actual.Rgba.Length;i++)
        {
            if(i%4==3)Assert.Equal(255,actual.Rgba[i]);
            // Hardware bilinear sampler has finite subtexel precision and both real
            // UNorm8 stores round. Investigate measured residuals before changing this.
            else Assert.InRange(Math.Abs(actual.Rgba[i]-expected[i]),0,2);
        }
        Assert.Equal(baseline.DrawCalls+2,actual.DrawCalls);
        Assert.Equal(baselineRgPasses+2,session.ModernV2Statistics!.RenderGraph!.ExecutedPasses);
        Assert.Contains(session.LastRecordings,r=>r.Channel=="modern-v2:tonemap-srgb");
        Assert.Equal(baseline.Rgba,session.Capture(frame,width,height).Rgba);
    }

    [Fact, Trait("Category","Gpu")]
    public void NullDisabledAndZeroStrengthAreExactBypassWithNoNewPassOrPipeline()
    {
        using var session=new D3D12FrameSession();
        var frame=Frame();var baseline=session.Capture(frame,65,49);
        // The first frame includes immutable geometry/texture staging uploads.
        // Compare bypass modes to the established warm path, not cold staging.
        Assert.Equal(baseline.Rgba,session.Capture(frame,65,49).Rgba);
        var warm=session.Statistics!;
        int warmGraphPasses=session.ModernV2Statistics!.RenderGraph!.ExecutedPasses;
        foreach(var options in new D3D12DiffusionOptions[]{D3D12DiffusionOptions.Off,new(false,1,.01f),new(true,0,.01f)})
        {
            Assert.Equal(baseline.Rgba,session.Capture(frame,65,49,diffusion:options).Rgba);
            Assert.Equal(warm.ShaderCompilations,session.Statistics!.ShaderCompilations);
            Assert.Equal(warm.PipelineCreations,session.Statistics!.PipelineCreations);
            Assert.Equal(warmGraphPasses,session.ModernV2Statistics!.RenderGraph!.ExecutedPasses);
            Assert.Equal(warm.FrameOwnedAllocations,session.Statistics!.FrameOwnedAllocations);
        }
        Assert.True(session.ModernV2Statistics!.Active);
    }

    [Fact, Trait("Category","Gpu")]
    public void SlidersStayWarmAndGpuOnlyOutputDoesNotReadBackOrAddSubmissions()
    {
        using var session=new D3D12FrameSession();var frame=Frame();
        session.Capture(frame,65,49,diffusion:new(true));var warm=session.Statistics!;
        long reads=session.Runtime.Readbacks;
        for(int i=0;i<7;i++)
        {
            using var output=session.Render(frame,65,49,diffusion:new(true,.1f+i*.1f,i*.001f));
            Assert.Equal(0,output.Statistics.ReadbackCount);
            Assert.Equal(1,output.Statistics.SubmissionCount);
            Assert.Equal(warm.ShaderCompilations,output.Statistics.ShaderCompilations);
            Assert.Equal(warm.PipelineCreations,output.Statistics.PipelineCreations);
            Assert.Equal(warm.CachedResources,output.Statistics.CachedResources);
            Assert.InRange(output.Statistics.PendingFrames,0,3);
        }
        Assert.Equal(reads,session.Runtime.Readbacks);
        session.Capture(frame,79,53,diffusion:new(true));
        Assert.Equal(warm.PipelineCreations,session.Statistics!.PipelineCreations);
    }

    [Fact, Trait("Category","Gpu")]
    public void BadAlphaOrDisabledInvalidScalarFailsBeforeRecordingAndGoodFrameStillWorks()
    {
        using var session=new D3D12FrameSession();var frame=Frame();
        var baseline=session.Capture(frame,65,49);long submissions=session.Runtime.Submissions;
        var transparent=new OriginalFrameScene(frame.Surface,options:frame.Options! with{BackgroundColor=new(0,0,0,0)});
        Assert.Throws<NotSupportedException>(()=>session.Capture(transparent,65,49,diffusion:new(true)));
        Assert.Throws<ArgumentOutOfRangeException>(()=>session.Capture(frame,65,49,diffusion:new(false,float.NaN)));
        Assert.Equal(submissions,session.Runtime.Submissions);
        Assert.Equal(baseline.Rgba,session.Capture(frame,65,49).Rgba);
    }

    [Fact, Trait("Category","Gpu")]
    public void SmaaAndSsaaResolveBeforeOneDisplaySizedFilter()
    {
        using var session=new D3D12FrameSession();var source=Frame();
        var frame=new OriginalFrameScene(source.Surface,options:source.Options! with
            {Antialiasing=FrameAntialiasing.Smaa1X,SpatialSamples=2});
        var baseline=session.Capture(frame,65,49);
        int baselinePasses=session.ModernV2Statistics!.RenderGraph!.ExecutedPasses;
        var actual=session.Capture(frame,65,49,diffusion:new(true,.7f,.01f));
        var expected=DiffusionReferenceImage.Apply(baseline.Rgba,65,49,.7,.01);
        for(int i=0;i<actual.Rgba.Length;i++)Assert.InRange(Math.Abs(actual.Rgba[i]-expected[i]),0,2);
        Assert.Equal(baselinePasses+2,session.ModernV2Statistics!.RenderGraph!.ExecutedPasses);
        var channels=session.LastRecordings.Select(r=>r.Channel).ToList();
        int tonemapIdx=channels.IndexOf("modern-v2:tonemap-srgb");
        int smaaIdx=channels.IndexOf("smaa:neighborhood");
        Assert.True(tonemapIdx>=0 && smaaIdx>tonemapIdx,$"Expected modern-v2:tonemap-srgb before smaa:neighborhood, got {string.Join(" -> ",channels)}");
    }

    private static OriginalFrameScene Frame()
    {
        var pixels=new byte[8*8*4];
        for(int y=0;y<8;y++)for(int x=0;x<8;x++)
        {int p=(y*8+x)*4;pixels[p]=(byte)(x*35);pixels[p+1]=(byte)(y*35);pixels[p+2]=(byte)((x+y)%2==0?240:20);pixels[p+3]=255;}
        SceneVertex[] vertices=[new(new(-1.5f,-1.5f,0),-Vector3.UnitZ,new(0,1)),
            new(new(1.5f,-1.5f,0),-Vector3.UnitZ,new(1,1)),new(new(1.5f,1.5f,0),-Vector3.UnitZ,new(1,0)),
            new(new(-1.5f,1.5f,0),-Vector3.UnitZ,new(0,0))];
        var scene=new SceneSnapshot(vertices,[0,2,1,0,3,2],
            [new("explicit filter witness",0,6,Vector4.One,Vector3.Zero,Vector3.Zero,1,0)],
            [new("authored test pattern",8,8,pixels)],camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,3,.1f,30),
            lightDirection:-Vector3.UnitZ);
        return new(new(scene,[new(Vector3.One)],new(Vector3.One,Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
            options:new(OriginalAlphaBlendMode.Normal,true,false)
            {
                ModernV2=new ModernV2Options(ExposureEv:-1.5f,ToneMapping:ModernV2ToneMappingMode.None,Shadow:new ModernV2ShadowOptions(EnableContactShadow:false))
            });
    }
}
