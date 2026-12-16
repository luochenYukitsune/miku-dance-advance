// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Xunit;

using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

// Independently calculated synthetic signals. Tests the MDA live-light adapter,
// not Blender's renderer or source-game assets.
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class EndfieldLiveMaterialGpuTests
{
    private const int W=97,H=97;
    private static readonly Vector3 C=new(.20f,.14f,.10f);
    private static readonly Vector3 CLin=SrgbToLinear(C);
    private static readonly EndfieldPaletteSpec Live=new(Vector3.Zero,LightInfluence:.8f,
        ReceivedLightInputMode:T8dTestHelpers.ModeRendererDiffuse);
    private static readonly EndfieldMatcapSpec Matcap=new(0,1,2,T8dTestHelpers.EncodingLinearRgb,0,C,Vector3.One,
        NormalStrength:0,HighlightCoefficient:0,BaselineStrength:1,CoupleEndfieldPalette:true);

    [Fact,Trait("Category","Gpu")]
    public void PrimaryDirectionCurrentPackedNormalAndRadianceProduceNumericalLiveDiffuse()
    {
        using var session=new D3D12FrameSession();
        foreach(byte red in new byte[]{160,217}) foreach(Vector3 direction in new[]{Vector3.UnitX,-Vector3.UnitX})
        {
            var frame=Frame(direction,red:red);
            var old=session.Capture(frame,W,H,surfaceStyles:Map(Live with {LightInfluence=0},frame:frame));
            var actual=session.Capture(frame,W,H,surfaceStyles:Map(Live,frame:frame));
            Vector3 n=Normal(frame.Surface.Snapshot,red);
            Vector3 delta=CLin*(Live.LightInfluence*Math.Max(Vector3.Dot(n,direction),0));
            AssertDelta(old,actual,delta);
            var n02=Matcap with {NormalStrength=.05f};
            AssertDelta(session.Capture(frame,W,H,surfaceStyles:Map(Live with {LightInfluence=0},n02,frame:frame)),
                session.Capture(frame,W,H,surfaceStyles:Map(Live,n02,frame:frame)),delta);
            var changedRadiance=new OriginalFrameScene(new(frame.Surface.Snapshot,frame.Surface.Materials,
                frame.Surface.Profile with {LightAmbient=new(.5f,.8f,.3f)}),options:frame.Options);
            AssertDelta(session.Capture(changedRadiance,W,H,surfaceStyles:Map(Live with {LightInfluence=0},frame:changedRadiance)),
                session.Capture(changedRadiance,W,H,surfaceStyles:Map(Live,frame:changedRadiance)),delta*new Vector3(.5f,.8f,.3f));
            AssertCoverage(old,actual);
        }
    }

    [Fact,Trait("Category","Gpu")]
    public void CurrentDeformedNormalsFeedLiveLightAndZeroInfluenceRestoresExactOldPixels()
    {
        using var session=new D3D12FrameSession();
        var source=Frame(Vector3.UnitX);
        var deformed=source.Surface.Snapshot.WithDeformedVertices(source.Surface.Snapshot.Vertices.ToArray()
            .Select(v=>v with {Position=v.Position+new Vector3(.08f,0,0),Normal=Vector3.Normalize(new(-.2f,0,1))}).ToArray());
        var frame=new OriginalFrameScene(new(deformed,source.Surface.Materials,source.Surface.Profile),options:source.Options);
        var old=session.Capture(frame,W,H,surfaceStyles:Map(Live with {LightInfluence=0},frame:frame));
        var live=session.Capture(frame,W,H,surfaceStyles:Map(Live,frame:frame));
        AssertDelta(old,live,CLin*(Live.LightInfluence*Math.Max(Vector3.Dot(Normal(deformed,217),Vector3.UnitX),0)));
        Assert.NotEqual(session.Capture(source,W,H,surfaceStyles:Map(Live,frame:source)).Rgba,live.Rgba);
        Assert.Equal(old.Rgba,session.Capture(frame,W,H,surfaceStyles:Map(new EndfieldPaletteSpec(Vector3.Zero),frame:frame)).Rgba);
    }

    [Theory,InlineData(SceneLightKind.Directional,false),InlineData(SceneLightKind.Directional,true),
        InlineData(SceneLightKind.Point,false),InlineData(SceneLightKind.Point,true),
        InlineData(SceneLightKind.Spot,false),InlineData(SceneLightKind.Spot,true)]
    [Trait("Category","Gpu")]
    public void NativeLiveSignalIsNumericalAndSharesRemainingEndpointWithGi(SceneLightKind kind,bool gi)
    {
        using var session=new D3D12FrameSession();
        var input=Frame(-Vector3.UnitZ);
        var light=new NativeSceneLight(Guid.NewGuid(),"explicit live light",kind,new(2,0,0),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI/2),new(.8f,.6f,.4f),kind==SceneLightKind.Directional?.1f:.4f,10,CastShadows:false);
        var frame=new OriginalFrameScene(input.Surface,options:input.Options,lighting:new([light]));
        var options=gi?new RayGiOptions(LightingMode.SoftwareRayTracing,SamplesPerPixel:4,Seed:17,Composition:RayGiComposition.ToonPalette):null;
        var old=session.Capture(frame,W,H,options,surfaceStyles:Map(Live with {LightInfluence=0},frame:frame));
        var actual=session.Capture(frame,W,H,options,surfaceStyles:Map(Live,frame:frame));
        var incoming=kind==SceneLightKind.Directional?-light.Direction:Vector3.UnitX;
        // The shared aim-normalized falloff at the receiver distance 2 (SceneLightFalloff).
        float attenuation=kind==SceneLightKind.Directional?1:SceneLightFalloff.RenderScale(light)*SceneLightFalloff.Window(2,light.Range);
        var delta=CLin*light.Color*(Live.LightInfluence*light.Intensity*attenuation*Math.Max(Vector3.Dot(Normal(frame.Surface.Snapshot,217),incoming),0));
        AssertDelta(old,actual,delta);
        var strong=light with {Intensity=100};
        var bright=new OriginalFrameScene(input.Surface,options:input.Options,lighting:new([strong]));
        // Native light has already consumed every available PMX contrast channel.
        var brightOld=session.Capture(bright,W,H,options,surfaceStyles:Map(Live with {LightInfluence=0},frame:bright));
        var brightLive=session.Capture(bright,W,H,options,surfaceStyles:Map(Live,frame:bright));
        AssertDelta(brightOld,brightLive,Vector3.Zero);
        AssertCoverage(old,actual);
    }

    [Fact,Trait("Category","Gpu")]
    public void LivePaletteZeroAutomaticBudgetExcludesStageLampsButKeepsExplicitLinks()
    {
        using var session=new D3D12FrameSession();
        var input=Frame(-Vector3.UnitZ);
        var actor=Guid.NewGuid();
        var stage=Guid.NewGuid();
        var receiver=input.Materials[0] with {LightReceiverObjectId=actor};
        // Grazing light reaches the packed normal while the unperturbed surface receives no diffuse light.
        var automatic=new NativeSceneLight(Guid.NewGuid(),"stage lamp",SceneLightKind.Directional,Vector3.Zero,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI/2),Vector3.One,.2f,CastShadows:false,
            Receivers:new(SceneLightReceiverMode.StageAndCharacters,[stage]));
        var linked=automatic with {Id=Guid.NewGuid(),Receivers=new(SceneLightReceiverMode.StageAndCharacters,[stage,actor])};
        var binding=Matcap with {BaseColor=new Vector3(.65f)};
        var baseOptions=input.Options!;
        var modern=baseOptions.ModernV2!;
        RenderedFrame Capture(float budget,params NativeSceneLight[] lights)
        {
            var feedback=modern.EffectiveLightingFeedback with {MultiLightMaxContribution=budget};
            var options=baseOptions with {ModernV2=modern with {LightingFeedback=feedback}};
            var frame=new OriginalFrameScene(input.Surface,options:options,materials:[receiver],lighting:new(lights));
            return session.Capture(frame,W,H,surfaceStyles:Map(Live,binding,frame:frame));
        }

        var excluded=Capture(0f,automatic with {Receivers=new(SceneLightReceiverMode.Include,[stage])});
        var zero=Capture(0f,automatic);
        var lit=Capture(.85f,automatic);
        var explicitOnly=Capture(.85f,linked);
        var mixed=Capture(0f,linked,automatic);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Endfield R excluded={excluded.Rgba[At]} zero={zero.Rgba[At]} auto={lit.Rgba[At]} explicit={explicitOnly.Rgba[At]} mixed={mixed.Rgba[At]}");
        Assert.Equal(excluded.Rgba,zero.Rgba);
        Assert.True(lit.Rgba[At]>zero.Rgba[At]+3);
        Assert.True(explicitOnly.Rgba[At]>zero.Rgba[At]+3);
        Assert.Equal(explicitOnly.Rgba,mixed.Rgba);
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact,Trait("Category","Gpu")]
    public void NativeShadowAtlasOccludesLiveDiffuseWithoutChangingCoverage()
    {
        using var session=new D3D12FrameSession();
        var input=Frame(Vector3.UnitZ,normal:-Vector3.UnitZ,red:128,casterPosition:new(0,0,-1));
        var light=new NativeSceneLight(Guid.NewGuid(),"shadowed live",SceneLightKind.Directional,Vector3.Zero,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI),Vector3.One,.8f,10);
        var frame=new OriginalFrameScene(input.Surface,options:input.Options,materials:input.Materials,lighting:new([light]));
        var old=session.Capture(frame,W,H,surfaceStyles:Map(Live with {LightInfluence=0},count:2,frame:frame));
        var actual=session.Capture(frame,W,H,surfaceStyles:Map(Live,count:2,frame:frame));
        AssertDelta(old,actual,Vector3.Zero);
        var lit=new OriginalFrameScene(input.Surface,options:input.Options,materials:input.Materials,
            lighting:new([light with {CastShadows=false}]));
        var litOld=session.Capture(lit,W,H,surfaceStyles:Map(Live with {LightInfluence=0},count:2,frame:lit));
        var litLive=session.Capture(lit,W,H,surfaceStyles:Map(Live,count:2,frame:lit));
        AssertDelta(litOld,litLive,CLin*(.8f*.8f*Math.Max(Vector3.Dot(Normal(input.Surface.Snapshot,128),-light.Direction),0)));
        Assert.True(litLive.Rgba[At]-litOld.Rgba[At]>4,"Fixture must receive visible native live light when the caster is disabled.");
        AssertCoverage(old,actual);
    }

    [Fact,Trait("Category","Gpu")]
    public void PrimaryGeometryShadowOccludesLiveMappedNormalSignal()
    {
        using var session=new D3D12FrameSession();
        var incoming=Vector3.Normalize(new Vector3(1,0,-.2f));
        var input=Frame(incoming,casterPosition:incoming*2);
        var projection=ModernDirectionalShadowProjection.Fit(input.Surface.Snapshot);
        var options=input.Options! with {SelfShadow=new(projection,256,256,true,false,OriginalTextureSampling.LinearClamp,OriginalDepthComparison.LessEqual),
            ModernV2=NeutralModernV2(enableSceneCsm:true)};
        var frame=new OriginalFrameScene(input.Surface,options:options,materials:input.Materials);
        var old=session.Capture(frame,W,H,surfaceStyles:Map(Live with {LightInfluence=0},count:2,frame:frame));
        var actual=session.Capture(frame,W,H,surfaceStyles:Map(Live,count:2,frame:frame));
        Vector3 fullDelta=CLin*(.8f*Math.Max(Vector3.Dot(Normal(input.Surface.Snapshot,217),incoming),0));
        AssertDelta(old,actual,fullDelta*.22f);
        var noCaster=new OriginalFrameScene(input.Surface,options:options,
            materials:[input.Materials[0],input.Materials[1] with {CastSelfShadow=false}]);
        var litOld=session.Capture(noCaster,W,H,surfaceStyles:Map(Live with {LightInfluence=0},count:2,frame:noCaster));
        var litLive=session.Capture(noCaster,W,H,surfaceStyles:Map(Live,count:2,frame:noCaster));
        AssertDelta(litOld,litLive,fullDelta);
        Assert.True(litLive.Rgba[At]-litOld.Rgba[At]>4);
        Assert.True(litLive.Rgba[At]>actual.Rgba[At]);
    }

    [Theory,InlineData(false),InlineData(true)]
    [Trait("Category","Gpu")]
    public void FragmentRangeUsesNumericalRedAlphaAndDirectionalQ(bool coupled)
    {
        using var session=new D3D12FrameSession();
        var frame=Frame(Vector3.UnitX,lightAmbient:new(.602f));
        var baseline=Matcap with {CoupleEndfieldPalette=coupled,BaselineStrength=.4f};
        var palette=coupled?new EndfieldPaletteSpec(Vector3.Zero):null;
        var old=session.Capture(frame,W,H,surfaceStyles:Map(palette,baseline,frame:frame));
        foreach(float coefficient in new[]{-.1f,.15f}) foreach(Vector3 direction in new[]{Vector3.UnitX,-Vector3.UnitX})
        {
            var range=new EndfieldHighlightRangeSpec(.3f,.7f,new(direction,.4f,1));
            var binding=baseline with {HighlightCoefficient=coefficient,HighlightRange=range};
            var actual=session.Capture(frame,W,H,surfaceStyles:Map(palette,binding,frame:frame));
            float k=Math.Clamp(coefficient+Math.Clamp((64+32)/255f,0,1),0,1);
            float q=Q(Normal(frame.Surface.Snapshot,217),direction,.4f);
            float strength=.3f+(.7f*k)*Math.Clamp(q*k,0,1);
            AssertDelta(old,actual,CLin*(strength-.4f));
            AssertCoverage(old,actual);
        }
        Assert.Equal(old.Rgba,session.Capture(frame,W,H,surfaceStyles:Map(palette,baseline with {HighlightRange=null},frame:frame)).Rgba);
    }

    [Fact,Trait("Category","Gpu")]
    public void FragmentRangeReplacesOnlyBaselineBeforeExistingRimOverlayAndRange()
    {
        using var session=new D3D12FrameSession();
        var frame=Frame(Vector3.UnitX,lightAmbient:new(.602f));
        var rim=new EndfieldRimSpec(C,new(.8f,.7f,.6f),EdgeSize:4,EdgeStrength:.16f,RangeStrength:.4f);
        var range=new EndfieldHighlightRangeSpec(.3f,.7f,new(Vector3.UnitX,.4f,1));
        D3D12SurfaceStyleMap Styles(bool enabled)=>T8dTestHelpers.CreateDirectSurfaceStyleMap(
            frame,["endfield"],[new()],
            [[rim.ToBinding(),(Matcap with {BaselineStrength=.4f,Palette=new EndfieldPaletteSpec(Vector3.Zero),HighlightRange=enabled?range:null}).ToBinding()]]);
        var old=session.Capture(frame,W,H,surfaceStyles:Styles(false));
        var actual=session.Capture(frame,W,H,surfaceStyles:Styles(true));
        float k=(64+32)/255f,q=Q(Normal(frame.Surface.Snapshot,217),Vector3.UnitX,.4f);
        float strength=.3f+(.7f*k)*Math.Clamp(q*k,0,1);
        AssertDelta(old,actual,MatcapOracle.Overlay(CLin,SrgbToLinear(rim.RimColor),.16f)*(strength-.4f));
        AssertCoverage(old,actual);
    }

    private const int At=(48*W+48)*4;
    private static float Q(Vector3 n,Vector3 direction,float width)
    {
        float maximum=1-(width-.5f),minimum=maximum*width;
        return Math.Clamp(((Vector3.Dot(n,direction)*.5f+.5f-minimum)/(maximum-minimum))*1.5f,0,1.5f);
    }
    private static Vector3 Normal(SceneSnapshot scene,byte red)
    {
        var geoN=Vector3.Normalize(scene.Vertices[0].Normal);
        Vector3 dp1=-Vector3.UnitX,dp2=-Vector3.UnitY;
        Vector2 duv1=new(-1,0),duv2=new(0,-1);
        Vector3 dp2perp=Vector3.Cross(dp2,geoN),dp1perp=Vector3.Cross(geoN,dp1);
        Vector3 tangent=dp2perp*duv1.X+dp1perp*duv2.X,bitangent=dp2perp*duv1.Y+dp1perp*duv2.Y;
        float scale=1f/MathF.Sqrt(MathF.Max(tangent.LengthSquared(),bitangent.LengthSquared()));
        tangent*=scale; bitangent*=scale;
        Vector2 xy=new Vector2(red/255f,128f/255f)*2f-Vector2.One;
        float z=MathF.Sqrt(MathF.Max(1f-Vector2.Dot(xy,xy),0f));
        return Vector3.Normalize(tangent*xy.X+bitangent*xy.Y+geoN*z);
    }
    private static D3D12SurfaceStyleMap Map(EndfieldPaletteSpec? palette,EndfieldMatcapSpec? binding=null,int count=1,OriginalFrameScene? frame=null)
        =>T8dTestHelpers.CreateDirectSurfaceStyleMap(frame??Frame(Vector3.UnitX),
            Enumerable.Repeat("endfield",count).ToArray(),
            Enumerable.Repeat(new D3D12CharacterMaterialStyle(),count).ToArray(),
            Enumerable.Range(0,count).Select(i=>i==0?(IReadOnlyList<StyleMaterialBindingData>)[((binding??Matcap) with {Palette=palette}).ToBinding()]:null).ToArray());

    private static OriginalFrameScene Frame(Vector3 incoming,byte red=217,Vector3? normal=null,Vector3? casterPosition=null,Vector3? lightAmbient=null)
    {
        var vertices=new List<SceneVertex>(); var indices=new List<uint>();
        void Quad(Vector3 offset,float half) {
            uint start=(uint)vertices.Count;
            foreach(var p in new[]{new Vector2(-half,-half),new(half,-half),new(half,half),new(-half,half)})
                vertices.Add(new(offset+new Vector3(p,0),normal??Vector3.UnitZ,new((p.X/half+1)*.5f,(p.Y/half+1)*.5f)));
            indices.AddRange([start,start+2,start+1,start,start+3,start+2]);
        }
        Quad(Vector3.Zero,.8f);
        if(casterPosition is {} caster) Quad(caster,.6f);
        var materials=new List<SceneMaterial>{new("explicit receiver",0,6,new(.6f,.6f,.6f,1),Vector3.Zero,Vector3.Zero,1)};
        if(casterPosition is not null) materials.Add(new("invisible caster",6,6,Vector4.One,Vector3.Zero,Vector3.Zero,1));
        var scene=new SceneSnapshot(vertices.ToArray(),indices.ToArray(),materials,
            [new("numerical packed normal",1,1,[red,128,0,0]),new("numerical P",1,1,[64,0,0,32]),new("constant white MatCap",1,1,[255,255,255,255])],
            camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,2.6f,.1f,30),lightDirection:incoming);
        return new(new(scene,materials.Select(_=>new OriginalStyleMaterialBinding(new(.2f),DoubleSided:true)),
            new(lightAmbient??Vector3.One,Vector3.Zero,Matrix4x4.Identity)),options:new(OriginalAlphaBlendMode.Normal,true,false,
                BackgroundColor:Vector4.Zero,AlphaOutput:FrameAlphaOutput.Straight){ModernV2=NeutralModernV2()},
            materials:materials.Select((_,i)=>new OriginalFrameMaterialFlags(i>0,i==0,false,SurfaceEnabled:i==0,ShadowDoubleSided:true)));
    }
    private static ModernV2Options NeutralModernV2(bool enableSceneCsm=false)=>new(ToneMapping:ModernV2ToneMappingMode.None,
        LightingFeedback:ModernV2TestOptions.NeutralFeedback,
        Shadow:new(EnablePerCharacterShadow:false,EnableSceneCsm:enableSceneCsm,EnableContactShadow:false));
    private static void AssertDelta(RenderedFrame old,RenderedFrame actual,Vector3 deltaLin)
    {
        var oldLin=SrgbToLinear(new Vector3(old.Rgba[At],old.Rgba[At+1],old.Rgba[At+2])/255f);
        var expectedSrgb=LinearToSrgb(Vector3.Max(oldLin+deltaLin,Vector3.Zero));
        for(int c=0;c<3;c++) Assert.InRange(Math.Abs(actual.Rgba[At+c]-Math.Clamp(expectedSrgb[c],0f,1f)*255f),0,1.8f);
    }
    private static float SrgbToLinear(float s)=>s<=0.04045f?s/12.92f:MathF.Pow((s+.055f)/1.055f,2.4f);
    private static Vector3 SrgbToLinear(Vector3 v)=>new(SrgbToLinear(v.X),SrgbToLinear(v.Y),SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l)=>l<=0.0031308f?l*12.92f:1.055f*MathF.Pow(MathF.Max(l,0f),1f/2.4f)-.055f;
    private static Vector3 LinearToSrgb(Vector3 v)=>new(LinearToSrgb(v.X),LinearToSrgb(v.Y),LinearToSrgb(v.Z));
    private static void AssertCoverage(RenderedFrame old,RenderedFrame actual)
    {
        for(int i=3;i<old.Rgba.Length;i+=4) Assert.Equal(old.Rgba[i],actual.Rgba[i]);
    }
}
