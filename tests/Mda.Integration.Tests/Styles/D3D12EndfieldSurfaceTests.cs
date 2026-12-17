// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>Declared three-knot ordinary-PMX adaptation, not a numerical recreation of Endfield assets.</summary>
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12EndfieldSurfaceTests
{
    private const int Width=129,Height=97;

    public static IEnumerable<object[]> SurfaceVariants()
    {
        foreach(bool native in new[]{false,true})
        foreach(bool gi in new[]{false,true})
        foreach(var variant in new[]{(Morph:false,Sub:false),(Morph:true,Sub:false),(Morph:true,Sub:true)})
            yield return [native?(gi?"PSSurfaceGiNative":"PSSurfaceNative"):(gi?"PSSurfaceGi":"PSSurface"),native,gi,variant.Morph,variant.Sub];
    }

    [Fact,Trait("Category","SlowShaderCompile")]
    public void EveryActualSurfaceVariantCompilesWithOneCanonicalThreeKnotResponse()
    {
        var shader=T8dTestHelpers.CompileEndfieldV2Pixel("default");
        var mmd=T8cTestHelpers.CompileCoreV2Pixel();
        var starRail=T8cTestHelpers.CompilePluginV2Surface(T8cTestHelpers.StarRailStyleId,"default");
        Assert.Equal(new byte[]{(byte)'D',(byte)'X',(byte)'B',(byte)'C'},shader[..4]);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(mmd)),Convert.ToHexString(SHA256.HashData(shader)));
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(starRail)),Convert.ToHexString(SHA256.HashData(shader)));
        var source=T8dTestHelpers.GetEndfieldV2Source("default");
        Assert.Contains("MdaV2EvaluateSurface",source);
    }

    [Fact,Trait("Category","Gpu")]
    public void FourFamiliesShareOneFrameAndKeepUnselectedPixelsAndCoverageExactWithBoundedCaches()
    {
        using var session=new D3D12FrameSession();
        var frame=Rows();
        var previous=new D3D12SurfaceStyleMap(["wuthering-waves","wuthering-waves","star-rail","mmd"],registeredStyles:TestStylePlugins.AllPresetCatalog.Plugins.Values);
        var map=new D3D12SurfaceStyleMap(["endfield","wuthering-waves","star-rail","mmd"],registeredStyles:TestStylePlugins.AllPresetCatalog.Plugins.Values);
        var baseline=session.Capture(frame,Width,Height);
        var existing=session.Capture(frame,Width,Height,surfaceStyles:previous);
        var mixed=session.Capture(frame,Width,Height,surfaceStyles:map);
        var centers=new[]{1.2f,.4f,-.4f,-1.2f}.Select(y=>Project(frame,new(0,y,0))).ToArray();
        var selected=centers[0];
        Assert.NotEqual(Pixel(existing,selected.X,selected.Y),Pixel(mixed,selected.X,selected.Y));
        for(int i=1;i<centers.Length;i++)
            Assert.Equal(Pixel(existing,centers[i].X,centers[i].Y),Pixel(mixed,centers[i].X,centers[i].Y));
        Assert.Equal(Pixel(baseline,centers[3].X,centers[3].Y),Pixel(mixed,centers[3].X,centers[3].Y));
        Assert.Equal(4,centers.Select(p=>Convert.ToHexString(Pixel(mixed,p.X,p.Y))).Distinct().Count());
        int edge1=Project(frame,new(0,.95f,0)).Y,edge2=Project(frame,new(0,1.45f,0)).Y;
        int low=Math.Min(edge1,edge2)-1,high=Math.Max(edge1,edge2)+1,changed=0,untouched=0;
        for(int y=0;y<Height;y++)for(int x=0;x<Width;x++)
        {
            int offset=(y*Width+x)*4;
            Assert.Equal(existing.Rgba[offset+3],mixed.Rgba[offset+3]);
            if(y<low||y>high)
            {
                Assert.Equal(Pixel(existing,x,y),Pixel(mixed,x,y));
                if(mixed.Rgba[offset+3]!=0)untouched++;
            }
            else if(!Pixel(existing,x,y).SequenceEqual(Pixel(mixed,x,y)))changed++;
        }
        Assert.True(changed>100);Assert.True(untouched>300);
        Assert.Single(session.LastRecordings.Select(record=>record.DeviceIdentity).Distinct());
        Assert.Single(session.LastRecordings.Select(record=>record.CommandListIdentity).Distinct());
        Assert.Equal(existing.Rgba,session.Capture(frame,Width,Height,surfaceStyles:previous).Rgba);
        Assert.Equal(baseline.Rgba,session.Capture(frame,Width,Height).Rgba);
        var warm=session.Statistics!;long readbacks=session.Runtime.Readbacks;
        for(int i=0;i<12;i++)
        {
            using var output=session.Render(frame,Width,Height,surfaceStyles:i%3==0?map:i%3==1?previous:null);
            Assert.Equal(0,output.Statistics.ReadbackCount);
            Assert.Equal(warm.ShaderCompilations,output.Statistics.ShaderCompilations);
            Assert.Equal(warm.PipelineCreations,output.Statistics.PipelineCreations);
            Assert.InRange(output.Statistics.CachedResources,0,warm.CachedResources+2);
        }
        Assert.Equal(readbacks,session.Runtime.Readbacks);
    }

    [Theory,InlineData(false),InlineData(true)]
    [Trait("Category","Gpu")]
    public void NumericGpuSamplesKeepDarkMidLitPlateausAndExplicitFaceLiftInsideAndOutsideProjection(bool outside)
    {
        using var session=new D3D12FrameSession();
        var body=T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId]);
        var face=T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId],
            [new(D3D12CharacterMaterialRole.Face,.35f,.35f)]);
        // Default threshold .5, transitionWidth .06: transitions cover half-Lambert
        // [.425,.455] and [.545,.575]. Several interior samples share exactly
        // the same .5 plateau; the two separate shoulders reach .25 and .75.
        foreach(var sample in new[]{(Dot:-1f,Blend:0f),(Dot:-.4f,Blend:0f),(Dot:-.16f,Blend:0f),
            (Dot:-.12f,Blend:.25f),(Dot:-.08f,Blend:.5f),(Dot:-.04f,Blend:.5f),(Dot:0f,Blend:.5f),
            (Dot:.04f,Blend:.5f),(Dot:.08f,Blend:.5f),(Dot:.12f,Blend:.75f),(Dot:.16f,Blend:1f),
            (Dot:.4f,Blend:1f),(Dot:1f,Blend:1f)})
        {
            var normal=new Vector3(sample.Dot,0,-MathF.Sqrt(MathF.Max(0,1-sample.Dot*sample.Dot)));
            var material=new SceneMaterial("explicit three-knot signal",0,6,new(.6f,.4f,.2f,1),Vector3.Zero,Vector3.Zero,1);
            var scene=new SceneSnapshot(Quad(0,normal),[0,2,1,0,3,2],[material],
                camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,3,.1f,20),lightDirection:Vector3.UnitX);
            var shadow=new OriginalSelfShadowOptions(outside?Matrix4x4.CreateTranslation(3,0,0):Matrix4x4.CreateScale(.2f),
                32,32,false,false,OriginalTextureSampling.PointClamp,OriginalDepthComparison.LessEqual);
            var frame=new OriginalFrameScene(new(scene,[new(new(.2f))],
                new(new(.602f),Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
                options:Options() with {ModernV2=NeutralModernV2(),SelfShadow=shadow},materials:[new(false,true,false)]);
            var rendered=session.Capture(frame,Width,Height,surfaceStyles:body);
            var selected=session.Capture(frame,Width,Height,surfaceStyles:face);
            var color=Pixel(rendered,Width/2,Height/2);var lifted=Pixel(selected,Width/2,Height/2);
            var diffLin=SrgbToLinear(new Vector3(.6f,.4f,.2f));
            var celLin=diffLin*float.Lerp(SrgbToLinear(.2f)*.92f,1.05f,sample.Blend);
            var expected=LinearToSrgb(celLin);
            for(int channel=0;channel<3;channel++)
                Assert.InRange(Math.Abs(color[channel]-expected[channel]*255),0,1.1f);
            Assert.True(lifted[0]>lifted[1]&&lifted[1]>lifted[2]&&lifted[2]>0,
                $"Expected warm 3-channel diffuse hue on face, got ({lifted[0]},{lifted[1]},{lifted[2]})");
            Assert.True(lifted[0]>=24&&lifted[1]>=12&&lifted[2]>=2,
                $"Expected face luminance at or above shadow floor (25,13,3), got ({lifted[0]},{lifted[1]},{lifted[2]})");
            Assert.Equal((byte)255,color[3]);Assert.Equal(color[3],lifted[3]);
        }
    }

    [Fact,Trait("Category","Gpu")]
    public void ExplicitFaceKeepsTheRealCastShadowShapeAndReducesItsContrastWithoutChangingTheBody()
    {
        using var session=new D3D12FrameSession();
        SceneVertex[] Box(float left,float right,float z)=>
            [new(new(left,-.8f,z),-Vector3.UnitZ,Vector2.Zero),new(new(right,-.8f,z),-Vector3.UnitZ,Vector2.Zero),
                new(new(right,.8f,z),-Vector3.UnitZ,Vector2.Zero),new(new(left,.8f,z),-Vector3.UnitZ,Vector2.Zero)];
        // A narrower real occluder leaves both shadowed and sunlit face regions,
        // so lifting a flat whole material cannot satisfy the footprint checks.
        var vertices=Box(-1.8f,-.2f,0).Concat(Box(.2f,1.8f,0)).Concat(Box(-1.8f,-.1f,-4)).ToArray();
        var scene=new SceneSnapshot(vertices,[0,2,1,0,3,2,4,6,5,4,7,6,8,10,9,8,11,10],
            Enumerable.Range(0,3).Select(i=>new SceneMaterial(i==2?"stage occluder":"explicit receiver "+i,i*6,6,Vector4.One,Vector3.Zero,Vector3.Zero,1)).ToArray(),
            camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,3.6f,.1f,20),lightDirection:-Vector3.UnitZ);
        var projection=Matrix4x4.CreateLookAt(new(0,0,-5),Vector3.Zero,Vector3.UnitY)*Matrix4x4.CreateOrthographic(4,4,.1f,20);
        var frame=new OriginalFrameScene(new(scene,[new(new(.2f)),new(new(.2f)),new(new(.2f))],
                new(new(.602f),Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
            options:Options() with {ModernV2=NeutralModernV2(enableSceneCsm:true),
                SelfShadow=new(projection,64,64,true,false,OriginalTextureSampling.PointClamp,OriginalDepthComparison.LessEqual)},
            materials:[new(false,true,false),new(false,true,false),new(true,false,false,SurfaceEnabled:false,ShadowDoubleSided:true)]);
        string[] families=[T8cTestHelpers.EndfieldStyleId,T8cTestHelpers.EndfieldStyleId,T8cTestHelpers.MmdStyleId];
        var plain=T8cTestHelpers.CreateDirectMap(families);
        var selected=T8cTestHelpers.CreateDirectMap(families,[new(D3D12CharacterMaterialRole.Face,.35f,.35f),new(),new()]);
        var before=session.Capture(frame,Width,Height,surfaceStyles:plain);
        var after=session.Capture(frame,Width,Height,surfaceStyles:selected);
        var face=Project(frame,new(-.9f,0,0));var body=Project(frame,new(.9f,0,0));
        var beforeFaceExp=LinearToSrgb(new Vector3(float.Lerp(SrgbToLinear(.2f)*.92f,1.05f,.22f)));
        var afterFaceExp=LinearToSrgb(new Vector3(float.Lerp(SrgbToLinear(.2f)*.92f,1.05f,.26f)));
        D3D12OriginalFrameTests.AssertPixel(before,face.X,face.Y,new(beforeFaceExp,1));
        D3D12OriginalFrameTests.AssertPixel(after,face.X,face.Y,new(afterFaceExp,1));
        Assert.Equal(Pixel(before,body.X,body.Y),Pixel(after,body.X,body.Y));
        int changedShadow=0;
        for(int offset=0;offset<before.Rgba.Length;offset+=4)
        {
            if(before.Rgba[offset]==after.Rgba[offset])continue;
            Assert.True(before.Rgba[offset]<254,"Originally fully sunlit fragments must stay outside the changed shadow footprint.");
            Assert.True(after.Rgba[offset]>before.Rgba[offset]);
            changedShadow++;
        }
        Assert.True(changedShadow>40);
        for(int offset=3;offset<before.Rgba.Length;offset+=4)Assert.Equal(before.Rgba[offset],after.Rgba[offset]);
        Assert.Equal(before.Rgba,session.Capture(frame,Width,Height,surfaceStyles:plain).Rgba);
    }

    public static IEnumerable<object[]> CoverageVariants()
    {
        foreach(bool straight in new[]{false,true})
        foreach(bool both in new[]{false,true})
        foreach(var variant in new[]{(Sphere:false,Sub:false),(Sphere:true,Sub:false),(Sphere:true,Sub:true)})
            yield return [straight,both,variant.Sphere,variant.Sub];
    }

    [Theory,MemberData(nameof(CoverageVariants)),Trait("Category","Gpu")]
    public void BothCullVariantsKeepRawAlphaTransparentSourceOrderMorphSphereAndSubTexture(bool straight,bool both,bool sphere,bool sub)
    {
        using var session=new D3D12FrameSession();
        var frame=Layers(straight,both,sphere,sub);
        var baseline=session.Capture(frame,Width,Height);
        var map=T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId,T8cTestHelpers.MmdStyleId]);
        var mixed=session.Capture(frame,Width,Height,surfaceStyles:map);
        for(int offset=3;offset<baseline.Rgba.Length;offset+=4)Assert.Equal(baseline.Rgba[offset],mixed.Rgba[offset]);
        float mmdBlend=Smoothstep(-.04f,.58f,.025f);
        float mmdToon=float.Lerp(SrgbToLinear(.2f),1f,Smoothstep(.45f,.55f,mmdBlend));
        const float blend=.5f,c=.15f;
        float rawAlpha=.8f*(192/255f)*(sub?(192/255f)*(c+.2f*(1-c)):1f);
        var first=SrgbToLinear(new Vector3(.6f,0,0))*new Vector3(.8f,.7f,.6f)*float.Lerp(SrgbToLinear(.2f)*.92f,1.05f,blend);
        var second=SrgbToLinear(new Vector3(0,.6f,0))*new Vector3(.8f,.7f,.6f)*float.Lerp(SrgbToLinear(.2f)*.92f,1.05f*mmdToon,mmdBlend);
        if(sphere){first*=SrgbToLinear(192/255f);second*=SrgbToLinear(192/255f);}
        var expectedLin=first*(rawAlpha*(1-rawAlpha))+second*rawAlpha;
        float composedAlpha=rawAlpha*(2-rawAlpha);
        if(straight)expectedLin/=composedAlpha;
        var expected=LinearToSrgb(expectedLin);
        float redDelta=MathF.Abs(first.X-SrgbToLinear(.6f)*.8f*(sphere?SrgbToLinear(192/255f):1f)*float.Lerp(SrgbToLinear(.2f)*.92f,1.05f*mmdToon,mmdBlend));
        float expectedByteDifference=redDelta*rawAlpha*(1-rawAlpha)*255/(straight?composedAlpha:1);
        Assert.True(expectedByteDifference>1.5f,"The CPU reference must establish an observable selected-style difference.");
        var pixel=Pixel(mixed,Width/2,Height/2);
        for(int channel=0;channel<3;channel++)Assert.InRange(Math.Abs(pixel[channel]-expected[channel]*255),0,2f);
        Assert.InRange(Math.Abs(pixel[3]-composedAlpha*255),0,2f);
        Assert.NotEqual(Pixel(baseline,Width/2,Height/2),pixel);
        Assert.Equal(baseline.Rgba,session.Capture(frame,Width,Height).Rgba);
    }

    [Theory,InlineData(false),InlineData(true),Trait("Category","Gpu")]
    public void GiSpendsItsThreeKnotPaletteBudgetAndNativeDirectAddsItsFullBrightness(bool native)
    {
        using var session=new D3D12FrameSession();
        var frame=GiReceiver(native);
        var map=new D3D12SurfaceStyleMap(["endfield","mmd"],registeredStyles:TestStylePlugins.AllPresetCatalog.Plugins.Values);
        var options=new RayGiOptions(LightingMode.SoftwareRayTracing,Strength:20,SamplesPerPixel:32,Seed:17,
            MaxRayDistance:50,RayEpsilon:.001f,DirectionalLightDirection:Vector3.UnitZ,DirectionalIrradiance:new(3),
            Composition:RayGiComposition.ToonPalette);
        var off=session.Capture(frame,Width,Height,surfaceStyles:map);
        var on=session.Capture(frame,Width,Height,options,surfaceStyles:map);
        var before=Pixel(off,Width/2,Height/2);var after=Pixel(on,Width/2,Height/2);
        // NdotL=-.05 lies on the neutral midpoint. Traced neutral illumination spends
        // the remaining half of the original palette; additional direct light adds in full.
        const float blend=.5f;
        var diffLin=SrgbToLinear(new Vector3(.6f));
        float cel=float.Lerp(SrgbToLinear(.2f)*.92f,1.05f,blend);
        float nativeAdd=native?diffLin.X*(.1f*.5f):0f;
        float expected=LinearToSrgb(diffLin.X*cel+nativeAdd)*255;
        float budget=diffLin.X*(1.05f-cel)*255;
        for(int channel=0;channel<3;channel++)Assert.InRange(Math.Abs(before[channel]-expected),0,1.1f);
        for(int channel=0;channel<3;channel++)Assert.InRange(after[channel]-before[channel],0,budget+1.1f);
        Assert.True(after[0]>before[0],"The receiver must contain actual traced neutral fill.");
        Assert.InRange(Math.Abs((after[0]-before[0])-(after[1]-before[1])),0,1);
        Assert.InRange(Math.Abs((after[1]-before[1])-(after[2]-before[2])),0,1);
        Assert.Equal(before[3],after[3]);
        if(native)Assert.True(session.NativeLightStatistics!.NativeLightsContributeToGi);
        using var rendered=session.Render(frame,Width,Height,options,surfaceStyles:map);
        Assert.Equal(0,rendered.Statistics.ReadbackCount);
    }

    [Theory,InlineData(false,4f),InlineData(true,4f),InlineData(false,0f),InlineData(true,0f),Trait("Category","Gpu")]
    public void IndependentAuthoredBlinnStaysExactInsideAndOutsideAndWithTheHostZeroExponentRule(bool outside,float shininess)
    {
        using var session=new D3D12FrameSession();
        const float d=.26f;
        var normal=new Vector3(d,0,-MathF.Sqrt(1-d*d));
        var authoredSpecular=new Vector3(.4f,.25f,.125f);
        OriginalFrameScene Fixture(Vector3 specular)
        {
            var material=new SceneMaterial("separated authored PMX highlight",0,6,new(.25f,.125f,.0625f,1),specular,Vector3.Zero,shininess);
            var scene=new SceneSnapshot(Quad(0,normal),[0,2,1,0,3,2],[material],
                camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,3,.1f,20),lightDirection:Vector3.UnitX);
            // Matching palette endpoints isolate the independent authored specular
            // from the new three-knot diffuse transfer.
            return new(new(scene,[new(Vector3.One)],new(new(.602f),Vector3.One,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
                options:Options() with {ModernV2=NeutralModernV2(),SelfShadow=new(outside?Matrix4x4.CreateTranslation(3,0,0):Matrix4x4.CreateScale(.2f),
                    32,32,false,false,OriginalTextureSampling.PointClamp,OriginalDepthComparison.LessEqual)},
                materials:[new(false,true,false){CharacterToonResponse=new()}]);
        }
        var withoutSpecular=Fixture(Vector3.Zero);var withSpecular=Fixture(authoredSpecular);
        var map=T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId]);
        var mmdBase=session.Capture(withoutSpecular,Width,Height);
        var newBase=session.Capture(withoutSpecular,Width,Height,surfaceStyles:map);
        var newLit=session.Capture(withSpecular,Width,Height,surfaceStyles:map);
        var zeroPixel=Pixel(newBase,Width/2,Height/2);var litPixel=Pixel(newLit,Width/2,Height/2);
        var mmdZero=Pixel(mmdBase,Width/2,Height/2);
        for(int channel=0;channel<3;channel++)Assert.InRange(Math.Abs(zeroPixel[channel]-mmdZero[channel]),0,1);
        Assert.Equal(mmdZero[3],zeroPixel[3]);
        var host=OriginalStyleMath.ResolveHostColors(withSpecular.Surface.Snapshot.Materials[0],withSpecular.Surface.Profile);
        Assert.Equal(shininess==0?.1f:shininess,host.SpecularPower.W);
        var halfVector=Vector3.Normalize(Vector3.UnitX-Vector3.UnitZ);
        float noH=MathF.Max(0,Vector3.Dot(normal,halfVector));
        Assert.InRange(noH,.8f,.9f);
        float lobe=MathF.Pow(noH,MathF.Max(shininess,1f));
        float satin=Smoothstep(.16f,.56f,lobe)*.16f,core=Smoothstep(.40f,.78f,lobe)*.36f;
        var baseLin=SrgbToLinear(new Vector3(.25f,.125f,.0625f))*1.05f;
        float directPeak=MathF.Max(baseLin.X,MathF.Max(baseLin.Y,baseLin.Z));
        float headroom=float.Lerp(.28f,1f,Math.Clamp(1.14f-directPeak,0f,1f));
        var expectedLit=LinearToSrgb(baseLin+SrgbToLinear(authoredSpecular)*((satin+core)*headroom));
        for(int channel=0;channel<3;channel++)
        {
            int increment=litPixel[channel]-zeroPixel[channel];
            Assert.True(increment>2,"Nonzero authored specular must retain a measurable GPU highlight.");
            Assert.InRange(Math.Abs(litPixel[channel]-expectedLit[channel]*255),0,1.1f);
        }
        Assert.Equal((byte)255,zeroPixel[3]);Assert.Equal(zeroPixel[3],litPixel[3]);
    }

    private static OriginalFrameScene Rows()
    {
        var vertices=new List<SceneVertex>();
        const float d=-.025f;var normal=new Vector3(d,0,-MathF.Sqrt(1-d*d));
        foreach(float y in new[]{1.2f,.4f,-.4f,-1.2f})vertices.AddRange(Quad(y,normal,.25f));
        uint[] indices=Enumerable.Range(0,4).SelectMany(i=>new[]{i*4,i*4+2,i*4+1,i*4,i*4+3,i*4+2})
            .Select(index=>(uint)index).ToArray();
        var scene=new SceneSnapshot(vertices.ToArray(),indices,
            Enumerable.Range(0,4).Select(i=>new SceneMaterial("explicit family "+i,i*6,6,new(.6f,.4f,.2f,1),Vector3.Zero,Vector3.Zero,1)).ToArray(),
            camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,3.6f,.1f,20),lightDirection:Vector3.UnitX);
        return new(new(scene,Enumerable.Repeat(new OriginalStyleMaterialBinding(new(.2f)),4),
            new(new(.602f),Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),options:Options() with {ModernV2=NeutralModernV2()});
    }

    private static OriginalFrameScene Layers(bool straight,bool both,bool sphere,bool sub)
    {
        const float d=.05f;var normal=new Vector3(d,0,-MathF.Sqrt(1-d*d));
        var vertices=Quad(0,normal).Concat(Quad(0,normal)).ToArray();
        var textureFactors=OriginalMaterialTextureFactors.Identity with
        {Diffuse=new(new(.8f,.7f,.6f,1),Vector4.Zero),Toon=new(new(1,1,1,.2f),Vector4.Zero)};
        var binding=new OriginalStyleMaterialBinding(new(.2f),sphere?1:-1,
            sub?OriginalSphereMode.SubTexture:sphere?OriginalSphereMode.Multiply:OriginalSphereMode.None,both){TextureFactors=textureFactors};
        var additional=sub?new SceneAdditionalUvs(1,Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f,.25f,0,0),default,default,default),8).ToArray()):null;
        var scene=new SceneSnapshot(vertices,[0,2,1,0,3,2,4,6,5,4,7,6],
            [new("red first",0,6,new(.6f,0,0,.8f),Vector3.Zero,Vector3.Zero,1,0),new("green second",6,6,new(0,.6f,0,.8f),Vector3.Zero,Vector3.Zero,1,0)],
            [new("raw diffuse alpha",1,1,[255,255,255,192]),new("sphere",1,1,[192,192,192,192])],
            camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,3,.1f,20),lightDirection:Vector3.UnitX,additionalUvs:additional);
        return new(new(scene,[binding,binding],new(new(.602f),Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
            options:Options() with {WriteDepth=false,AlphaOutput=straight?FrameAlphaOutput.Straight:FrameAlphaOutput.LegacyMax,ModernV2=NeutralModernV2()});
    }

    private static OriginalFrameScene GiReceiver(bool native)
    {
        var old=D3D12RayGiTests.Bounce();var source=old.Surface.Snapshot;var vertices=source.Vertices.ToArray();
        const float d=-.05f;var normal=new Vector3(d,0,-MathF.Sqrt(1-d*d));
        for(int i=0;i<4;i++)vertices[i]=vertices[i] with {Normal=normal};
        var materials=source.Materials.ToArray();materials[0]=materials[0] with {Diffuse=new(.6f,.6f,.6f,1)};
        var scene=new SceneSnapshot(vertices,source.Indices,materials,source.Textures,source.World,source.Camera,Vector3.UnitX);
        var flags=old.Materials.ToArray();flags[0]=flags[0] with {GiToonResponseOverride=RayGiToonResponse.PreservePaletteBands};
        return new(new(scene,[new(new(.2f)),old.Surface.Materials[1]],new(new(.602f),Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
            options:Options() with {ModernV2=NeutralModernV2()},materials:flags,lighting:native?new([new NativeSceneLight(Guid.NewGuid(),"neutral fill",SceneLightKind.Directional,
                Vector3.Zero,Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI),new(.1f),.5f,30,CastShadows:false)]):null);
    }

    private static ModernV2Options NeutralModernV2(bool enablePerCharacterShadow=false,bool enableSceneCsm=false)=>new(ToneMapping:ModernV2ToneMappingMode.None,
        LightingFeedback:ModernV2TestOptions.NeutralFeedback,
        Shadow:new(EnablePerCharacterShadow:enablePerCharacterShadow,EnableSceneCsm:enableSceneCsm,EnableContactShadow:false));
    private static float SrgbToLinear(float s)=>s<=0.04045f?s/12.92f:MathF.Pow((s+0.055f)/1.055f,2.4f);
    private static Vector3 SrgbToLinear(Vector3 v)=>new(SrgbToLinear(v.X),SrgbToLinear(v.Y),SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l)=>l<=0.0031308f?l*12.92f:1.055f*MathF.Pow(MathF.Max(l,0f),1f/2.4f)-0.055f;
    private static Vector3 LinearToSrgb(Vector3 v)=>new(LinearToSrgb(v.X),LinearToSrgb(v.Y),LinearToSrgb(v.Z));
    private static float Smoothstep(float e0,float e1,float x){float t=Math.Clamp((x-e0)/(e1-e0),0f,1f);return t*t*(3f-2f*t);}

    private static SceneVertex[] Quad(float y,Vector3 normal,float halfHeight=.4f)=>[new(new(-.8f,y-halfHeight,0),normal,Vector2.Zero),new(new(.8f,y-halfHeight,0),normal,Vector2.Zero),
        new(new(.8f,y+halfHeight,0),normal,Vector2.Zero),new(new(-.8f,y+halfHeight,0),normal,Vector2.Zero)];
    private static OriginalFrameOptions Options()=>new(OriginalAlphaBlendMode.Normal,true,false,BackgroundColor:Vector4.Zero);
    private static (int X,int Y) Project(OriginalFrameScene frame,Vector3 point)
    {
        var clip=Vector4.Transform(new Vector4(point,1),frame.Surface.Snapshot.Camera.ViewProjection(Width,Height));
        return ((int)((clip.X/clip.W*.5f+.5f)*Width),(int)((.5f-clip.Y/clip.W*.5f)*Height));
    }
    private static byte[] Pixel(RenderedFrame frame,int x,int y)=>frame.Rgba.AsSpan((y*Width+x)*4,4).ToArray();
}
