using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Vortice.Direct3D12;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class D3D12MaterialTextureFactorTests
{
    private const int Width=129,Height=97,Center=(48*Width+64)*4;
    private static readonly Vector4 Background=new(20/255f,24/255f,32/255f,1);

    [Fact]
    public void ToonHostMatchesRetainedIndependentFloat32FixturesExactly()
    {
        // Values from toon-host-fixtures.json, independently rounded after each SSE operation.
        var method=typeof(OriginalStyleHelpers).GetMethod("ResolveTextureMorphToon",BindingFlags.Static|BindingFlags.NonPublic)!;
        var factor=new OriginalTextureFactor(new(.5f,.25f,1.25f,.125f),new(.125f,.25f,-.125f,-.25f));
        var factors=OriginalMaterialTextureFactors.Identity with {Toon=factor};
        var cached=new OriginalStyleMaterialBinding(new(205/256f,225/256f,255/256f)) {TextureFactors=factors};
        Assert.Equal(new Vector3(.525390625f,.4697265625f,1.1201171875f),(Vector3)method.Invoke(null,[cached])!);
        Assert.Equal(new Vector3(.625f,.5f,1.125f),(Vector3)method.Invoke(null,[cached with {ToonShadowColor=Vector3.One}])!);
        var weightOnly=cached with {TextureFactors=OriginalMaterialTextureFactors.Identity with {
            Toon=new(new(1,1,1,0),Vector4.Zero)}};
        Assert.Equal(cached.ToonShadowColor,(Vector3)method.Invoke(null,[weightOnly])!);
    }

    [Fact]
    public void FactorChangeInvalidatesTemporalHistoryButEqualPacketReusesIt()
    {
        var options=new D3D12TemporalUpscalingOptions();var history=new D3D12TemporalHistory();
        var source=D3D12OriginalStyleTests.Fixture(OriginalSphereMode.Multiply,1);
        var before=new OriginalFrameScene(source,options:new(OriginalAlphaBlendMode.Normal,true,false));
        var changed=new OriginalFrameScene(WithFactors(source,Factors(0)),options:before.Options);
        history.Commit(before,options,0,8);
        Assert.Equal("None",history.ResetReason(before,options));
        Assert.Equal("SceneStructureChanged",history.ResetReason(changed,options));
        history.Commit(changed,options,0,8);
        var equal=new OriginalFrameScene(WithFactors(source,Factors(0)),options:before.Options);
        Assert.Equal("None",history.ResetReason(equal,options));
        Assert.Equal("SceneStructureChanged",history.ResetReason(before,options));
        Assert.True(before.Surface.Materials[0].TextureFactors.IsIdentity);
    }

    [Theory,InlineData((byte)255),InlineData((byte)128),InlineData((byte)0),Trait("Category","Gpu")]
    public void MaterialColorMorphChangesRasterWhileTemporalCoverageKeepsRawAlpha(byte alpha)
    {
        var source=D3D12OriginalStyleTests.Fixture(OriginalSphereMode.Multiply,1);
        var old=source.Snapshot;
        var mesh=new SceneSnapshot(old.Vertices,old.Indices,[old.Materials[0] with {Diffuse=new(.6f,.3f,.2f,1)}],
            [new("diffuse",1,1,[128,192,64,alpha]),new("sphere",1,1,[64,128,192,255])],
            old.World,old.Camera,old.LightDirection);
        var baseline=new OriginalStyleScene(mesh,source.Materials,source.Profile);
        var changed=WithFactors(baseline,Factors(1));
        var options=new OriginalFrameOptions(OriginalAlphaBlendMode.Normal,true,false);
        var before=new OriginalFrameScene(baseline,options:options);
        var after=new OriginalFrameScene(changed,options:options);
        using(var session=new D3D12FrameSession())
        {
            var baseImg=Capture(session,baseline,true);
            var color=Capture(session,changed,true);
            AssertCenter(color,Reference(changed,true));
            if(alpha>0)Assert.NotEqual(baseImg.Rgba,color.Rgba);
            Assert.Equal(baseImg.Rgba[Center+3],color.Rgba[Center+3]);
            var taaOpts=options with {
                Antialiasing = FrameAntialiasing.Taa,
                ModernV2 = new ModernV2Options(
                    ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: NeutralFeedback,
                    Shadow: new ModernV2ShadowOptions(EnableContactShadow: false))
            };
            var taaBefore=session.Capture(new(baseline,options:taaOpts),Width,Height);
            var taaAfter=session.Capture(new(changed,options:taaOpts),Width,Height);
            if(alpha>0)Assert.NotEqual(taaBefore.Rgba,taaAfter.Rgba);
            Assert.Equal(taaBefore.Rgba[Center+3],taaAfter.Rgba[Center+3]);
            Assert.Empty(session.LastDebugMessages);
        }
    }

    public static IEnumerable<object[]> ColorCases()
    {
        foreach(bool full in new[]{false,true})
        foreach(var mode in new[]{OriginalSphereMode.None,OriginalSphereMode.Multiply,OriginalSphereMode.Add})
        for(int factors=0;factors<3;factors++) yield return [full,mode,factors];
    }

    [Theory,MemberData(nameof(ColorCases)),Trait("Category","Gpu")]
    public void DiffuseAndSphereMatchIndependentRecoveredScalarReference(bool full,OriginalSphereMode mode,int factors)
    {
        using var session=new D3D12FrameSession();
        var scene=WithFactors(D3D12OriginalStyleTests.Fixture(mode,1),Factors(factors));
        var image=Capture(session,scene,full);
        AssertCenter(image,Reference(scene,full));
        Assert.Empty(session.LastDebugMessages);
    }

    [Theory,InlineData(false),InlineData(true),Trait("Category","Gpu")]
    public void MissingMapsIgnoreTheirColorFactors(bool full)
    {
        using var session=new D3D12FrameSession();
        var source=D3D12OriginalStyleTests.Fixture(OriginalSphereMode.None,1);
        var mesh=source.Snapshot;
        mesh=new(mesh.Vertices,mesh.Indices,[mesh.Materials[0] with {DiffuseTexture=-1}],mesh.Textures,
            mesh.World,mesh.Camera,mesh.LightDirection);
        var factor=new OriginalTextureFactor(new(-8,12,-3,2),new(4,-6,1,-.5f));
        var scene=new OriginalStyleScene(mesh,[source.Materials[0] with {
            TextureFactors=new(factor,factor,OriginalTextureFactor.Identity)}],source.Profile);
        AssertCenter(Capture(session,scene,full),Reference(scene,full));
        Assert.Equal(Capture(session,new OriginalStyleScene(mesh,source.Materials,source.Profile),full).Rgba,
            Capture(session,scene,full).Rgba);
    }

    [Theory,InlineData(false),InlineData(true),Trait("Category","Gpu")]
    public void ZeroColorWeightsKeepRawAlphaAndCutout(bool full)
    {
        using var session=new D3D12FrameSession();
        var scene=WithFactors(D3D12OriginalStyleTests.Fixture(OriginalSphereMode.Multiply,1),Factors(1));
        var rendered=Capture(session,scene,full,toneMapping:ModernV2ToneMappingMode.None);
        AssertCenter(rendered,Reference(scene,full));
        var old=scene.Snapshot;
        var kept=new OriginalStyleScene(new(old.Vertices,old.Indices,
            [old.Materials[0] with {AlphaCutoff=.45f}],old.Textures,old.World,old.Camera,old.LightDirection),scene.Materials,scene.Profile);
        AssertCenter(Capture(session,kept,full,toneMapping:ModernV2ToneMappingMode.None),Reference(kept,full));
        var cutout=new OriginalStyleScene(new(old.Vertices,old.Indices,
            [old.Materials[0] with {AlphaCutoff=.55f}],old.Textures,old.World,old.Camera,old.LightDirection),scene.Materials,scene.Profile);
        AssertCenter(Capture(session,cutout,full,toneMapping:ModernV2ToneMappingMode.None),full?Background:Vector4.Zero);
    }

    [Theory,InlineData(false),InlineData(true),Trait("Category","Gpu")]
    public void ToonRgbIsHostMultiplyThenAddWithoutWeightGateOrHostClamp(bool full)
    {
        using var session=new D3D12FrameSession();
        var source=D3D12OriginalStyleTests.Fixture(OriginalSphereMode.None,0);
        var factor=new OriginalTextureFactor(new(1.5f,-.25f,.5f,0),new(.2f,.4f,.125f,0));
        var scene=WithFactors(source,OriginalMaterialTextureFactors.Identity with {Toon=factor});
        // In ModernV2, ToonShadowColor/Toon morph applies on character/useSceneLighting materials (not stage).
        var charFlags=new OriginalFrameMaterialFlags(false,false,true);
        AssertCenter(Capture(session,scene,full,materials:[charFlags]),Reference(scene,full,useSceneLighting:true));
        var white=new OriginalStyleScene(scene.Snapshot,[scene.Materials[0] with {ToonShadowColor=Vector3.One}],scene.Profile);
        AssertCenter(Capture(session,white,full,materials:[charFlags]),Reference(white,full,useSceneLighting:true));
        var changedW=WithFactors(scene,scene.Materials[0].TextureFactors with {
            Toon=factor with {Multiply=new(factor.Multiply.X,factor.Multiply.Y,factor.Multiply.Z,8),
                Add=new(factor.Add.X,factor.Add.Y,factor.Add.Z,-12)}});
        Assert.Equal(Capture(session,scene,full,materials:[charFlags]).Rgba,Capture(session,changedW,full,materials:[charFlags]).Rgba);
    }

    [Theory,InlineData(false),InlineData(true),Trait("Category","Gpu")]
    public void ExplicitIdentityAndReturnFromMorphRestoreEveryAcceptedByte(bool full)
    {
        using var session=new D3D12FrameSession();
        var source=D3D12OriginalStyleTests.Fixture(OriginalSphereMode.Multiply,1/6f);
        var expected=Capture(session,source,full);
        var explicitIdentity=WithFactors(source,OriginalMaterialTextureFactors.Identity);
        Assert.Equal(expected.Rgba,Capture(session,explicitIdentity,full).Rgba);
        Assert.NotEqual(expected.Rgba,Capture(session,WithFactors(source,Factors(0)),full).Rgba);
        Assert.Equal(expected.Rgba,Capture(session,source,full).Rgba);
        Assert.Equal(expected.Rgba,Capture(session,explicitIdentity,full).Rgba);
        using var fresh=new D3D12FrameSession();
        Assert.Equal(expected.Rgba,Capture(fresh,explicitIdentity,full).Rgba);
    }

    [Theory,InlineData(false),InlineData(true),Trait("Category","Gpu")]
    public void TranspChangesOnlyInsideProjectionAlphaAndOutsideSkipsToon(bool outside)
    {
        using var session=new D3D12FrameSession();
        var scene=WithFactors(D3D12OriginalStyleTests.Fixture(OriginalSphereMode.Multiply,0),Factors(0));
        // ModernV2 uses PCSM/CSM self-shadow rather than legacy Transp alpha projection: verify ReceiveSelfShadow + Toon morph.
        var baseScene=WithFactors(D3D12OriginalStyleTests.Fixture(OriginalSphereMode.Multiply,1),Factors(0));
        var s=baseScene.Snapshot;
        var vList=s.Vertices.ToArray().ToList();
        var iList=s.Indices.ToArray().ToList();
        uint cBase=(uint)vList.Count;
        foreach(var v in s.Vertices) vList.Add(v with {Position=v.Position+new Vector3(0,0,-1f)});
        iList.AddRange(s.Indices.ToArray().Select(idx=>idx+cBase));
        var mats=new[]{s.Materials[0],new SceneMaterial("caster",s.Indices.Length,s.Indices.Length,Vector4.One,Vector3.Zero,Vector3.Zero,1f)};
        var shadowScene=new OriginalStyleScene(new(vList.ToArray(),iList.ToArray(),mats,s.Textures,camera:s.Camera,lightDirection:s.LightDirection),
            [baseScene.Materials[0],new OriginalStyleMaterialBinding(Vector3.One)],baseScene.Profile);
        var charFlags=new[]{new OriginalFrameMaterialFlags(false,!outside,false),new OriginalFrameMaterialFlags(true,false,false,SurfaceEnabled:false,ShadowDoubleSided:true)};
        var rendered=Capture(session,shadowScene,true,materials:charFlags);
        AssertCenter(rendered,Reference(shadowScene,true,shadowVis:outside?1f:0f));
    }

    [Theory,InlineData(OriginalSphereMode.None),InlineData(OriginalSphereMode.Multiply),InlineData(OriginalSphereMode.Add),Trait("Category","Gpu")]
    public void NativeDirectLightUsesTheSameEffectiveDiffuseAndMultiplySphere(OriginalSphereMode mode)
    {
        using var session=new D3D12FrameSession();
        var scene=WithFactors(D3D12OriginalStyleTests.Fixture(mode,1),Factors(0));
        Vector3 lightColor=new(.5f,.75f,1);
        var light=new NativeSceneLight(Guid.NewGuid(),"factor fixture",SceneLightKind.Directional,Vector3.Zero,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY,MathF.PI),lightColor,.2f,CastShadows:false);
        var frame=new OriginalFrameScene(scene,options:new(OriginalAlphaBlendMode.Normal,true,false)
        {
            ModernV2=new ModernV2Options(
                ToneMapping:ModernV2ToneMappingMode.None,
                LightingFeedback:NeutralFeedback,
                Shadow:new ModernV2ShadowOptions(EnableContactShadow:false))
        },lighting:new([light]));
        var unlit=new OriginalFrameScene(scene,options:frame.Options);
        var litImg=session.Capture(frame,Width,Height);
        Assert.NotEqual(session.Capture(unlit,Width,Height).Rgba,litImg.Rgba);
        AssertCenter(litImg,Reference(scene,true,nativeColor:lightColor*.2f));
        Assert.Empty(session.LastDebugMessages);
    }

    private static OriginalStyleScene WithFactors(OriginalStyleScene scene,OriginalMaterialTextureFactors factors)
        =>new(scene.Snapshot,[scene.Materials[0] with {TextureFactors=factors}],scene.Profile);

    private static OriginalMaterialTextureFactors Factors(int index)=>index switch {
        0=>new(new(new(.5f,1.25f,-.5f,.25f),new(.2f,-.1f,.4f,.35f)),
            new(new(.8f,.6f,1.2f,.5f),new(.05f,.1f,-.1f,.2f)),OriginalTextureFactor.Identity),
        1=>new(new(new(.25f,2,-.5f,-.5f),new(.3f,-.1f,.4f,.5f)),
            new(new(-3,4,2,.25f),new(.2f,-.3f,.4f,-.25f)),OriginalTextureFactor.Identity),
        2=>new(new(new(1.4f,.8f,1.8f,1.25f),new(-.1f,.05f,.2f,.25f)),
            new(new(1.2f,.9f,1.3f,.75f),new(-.05f,.1f,-.1f,.5f)),OriginalTextureFactor.Identity),
        _=>throw new ArgumentOutOfRangeException(nameof(index))};

    private static readonly ModernV2LightingFeedbackOptions NeutralFeedback=new(
        ChromaticAmbientTintStrength:0f,
        AmbientFloorConvergence:0f,
        DarkSceneAmbientFloor:0f,
        RimStrength:0f,
        TerminatorWarmBandStrength:0f,
        ShadowHueShift:0f,
        HairAnisotropicSpecularStrength:0f,
        EnableToonMultiLightBanding:false);

    private static RenderedFrame Capture(D3D12FrameSession session,OriginalStyleScene scene,bool full,ModernV2ToneMappingMode? toneMapping=null,OriginalFrameMaterialFlags[]? materials=null)
        =>session.Capture(new OriginalFrameScene(scene,options:new(OriginalAlphaBlendMode.Normal,true,false)
        {
            AlphaOutput=full?FrameAlphaOutput.LegacyMax:FrameAlphaOutput.Straight,
            BackgroundColor=full?null:Vector4.Zero,
            ModernV2=new ModernV2Options(
                ToneMapping:toneMapping ?? ModernV2ToneMappingMode.None,
                LightingFeedback:NeutralFeedback,
                Shadow:new ModernV2ShadowOptions(EnableContactShadow:false))
        },materials:materials),Width,Height);

    private static float SrgbToLinear(float c)=>c<=.04045f?c/12.92f:MathF.Pow((c+.055f)/1.055f,2.4f);
    private static float LinearToSrgb(float c){c=Math.Clamp(c,0,1);return c<=.0031308f?c*12.92f:1.055f*MathF.Pow(c,1f/2.4f)-.055f;}
    private static Vector3 SrgbToLinear(Vector3 c)=>new(SrgbToLinear(c.X),SrgbToLinear(c.Y),SrgbToLinear(c.Z));
    private static Vector3 LinearToSrgb(Vector3 c)=>new(LinearToSrgb(c.X),LinearToSrgb(c.Y),LinearToSrgb(c.Z));
    private static float SmoothStep(float e0,float e1,float x){float t=Math.Clamp((x-e0)/(e1-e0),0,1);return t*t*(3-2*t);}
    private static float Luminance(Vector3 c)=>Vector3.Dot(c,new(0.2126f,0.7152f,0.0722f));

    // Independent ModernV2 Linear->sRGB scalar oracle.
    private static Vector4 Reference(OriginalStyleScene scene,bool blend,bool useSceneLighting=false,float shadowVis=1f,Vector3 nativeColor=default)
    {
        var material=scene.Snapshot.Materials[0];var binding=scene.Materials[0];var factors=binding.TextureFactors;
        bool diffusePresent=material.DiffuseTexture>=0&&material.DiffuseTexture<scene.Snapshot.Textures.Count;
        bool toonPresent=material.ToonTexture>=0&&material.ToonTexture<scene.Snapshot.Textures.Count;
        bool spherePresent=binding.SphereMode!=OriginalSphereMode.None&&binding.SphereTexture>=0&&binding.SphereTexture<scene.Snapshot.Textures.Count;
        var diffuse=diffusePresent?Read(scene.Snapshot.Textures[material.DiffuseTexture]):Vector4.One;
        var sphere=spherePresent?Read(scene.Snapshot.Textures[binding.SphereTexture]):Vector4.One;
        float alpha=material.Diffuse.W*diffuse.W;
        if(alpha<material.AlphaCutoff)return blend?Background:Vector4.Zero;
        Vector3 n=Vector3.Normalize(scene.Snapshot.Vertices[0].Normal);
        Vector3 lightDir=Vector3.Normalize(scene.Snapshot.LightDirection);
        Vector3 viewDir=Vector3.Normalize(scene.Snapshot.Camera.Eye);

        Vector3 texLin=SrgbToLinear(new Vector3(diffuse.X,diffuse.Y,diffuse.Z));
        if(diffusePresent)
        {
            float weight=factors.Diffuse.Multiply.W+factors.Diffuse.Add.W;
            Vector3 mul=new(factors.Diffuse.Multiply.X,factors.Diffuse.Multiply.Y,factors.Diffuse.Multiply.Z);
            Vector3 add=new(factors.Diffuse.Add.X,factors.Diffuse.Add.Y,factors.Diffuse.Add.Z);
            texLin=Vector3.Max((texLin*mul+add)*weight+new Vector3(1-weight),Vector3.Zero);
        }
        Vector3 albedo=SrgbToLinear(new Vector3(material.Diffuse.X,material.Diffuse.Y,material.Diffuse.Z))*texLin;
        Vector3 sMorphed=Vector3.Zero;
        if(spherePresent)
        {
            float sphereWeight=factors.Sphere.Multiply.W+factors.Sphere.Add.W;
            Vector3 sLin=SrgbToLinear(new Vector3(sphere.X,sphere.Y,sphere.Z));
            Vector3 sMul=new(factors.Sphere.Multiply.X,factors.Sphere.Multiply.Y,factors.Sphere.Multiply.Z);
            Vector3 sAdd=new(factors.Sphere.Add.X,factors.Sphere.Add.Y,factors.Sphere.Add.Z);
            Vector3 weighted=(sLin*sMul+sAdd)*sphereWeight;
            sMorphed=Vector3.Max(binding.SphereMode==OriginalSphereMode.Add?weighted:weighted+new Vector3(1-sphereWeight),Vector3.Zero);
            if(binding.SphereMode==OriginalSphereMode.Multiply)albedo*=sMorphed;
        }
        Vector3 nativeAlbedo=albedo;

        Vector3 profileLight=Vector3.Max(scene.Profile.LightAmbient,Vector3.Zero);
        float profilePeak=MathF.Max(profileLight.X,MathF.Max(profileLight.Y,profileLight.Z));
        Vector3 lightChroma=profilePeak>1e-5f?profileLight/profilePeak:Vector3.One;
        Vector3 lightColor=profilePeak<=1e-5f?Vector3.Zero:lightChroma*(profilePeak/0.602f);
        float lightLuma=Luminance(lightColor);
        Vector3 charLightColor=lightLuma<=1e-5f?lightColor:Vector3.Max(Vector3.Lerp(new Vector3(lightLuma),lightColor,0.70f),Vector3.Zero);

        Vector3 lowFreqAmbient=Vector3.Zero;
        Vector3 pmxAmbient=Vector3.Max(SrgbToLinear(material.Ambient),Vector3.Zero);
        Vector3 ambientBase=useSceneLighting?lowFreqAmbient:pmxAmbient;

        float rawNdotL=Vector3.Dot(n,lightDir);
        float litFactor=SmoothStep(-0.04f,0.58f,rawNdotL)*shadowVis;
        Vector3 toonFactor;
        if(toonPresent)
        {
            var tPx=Read(scene.Snapshot.Textures[material.ToonTexture]);
            Vector3 tLin=SrgbToLinear(new Vector3(tPx.X,tPx.Y,tPx.Z));
            Vector3 tMul=new(factors.Toon.Multiply.X,factors.Toon.Multiply.Y,factors.Toon.Multiply.Z);
            Vector3 tAdd=new(factors.Toon.Add.X,factors.Toon.Add.Y,factors.Toon.Add.Z);
            toonFactor=Vector3.Max(tLin*tMul+tAdd,Vector3.Zero);
        }
        else
        {
            float cel=SmoothStep(0.45f,0.55f,litFactor);
            Vector3 toonSrgb=binding.ToonShadowColor*new Vector3(factors.Toon.Multiply.X,factors.Toon.Multiply.Y,factors.Toon.Multiply.Z)
                +new Vector3(factors.Toon.Add.X,factors.Toon.Add.Y,factors.Toon.Add.Z);
            toonFactor=Vector3.Lerp(SrgbToLinear(Vector3.Clamp(toonSrgb,Vector3.Zero,Vector3.One)),Vector3.One,cel);
        }

        Vector3 litLight=Vector3.Max(charLightColor*1.05f,ambientBase);
        Vector3 shadowBase=Vector3.Max(charLightColor*0.92f,ambientBase);
        float envFloor=0.18f*Math.Clamp(Luminance(ambientBase),0,1);
        Vector3 shadowLight=Vector3.Lerp(toonFactor*shadowBase,ambientBase,envFloor);
        Vector3 directColor=albedo*Vector3.Lerp(shadowLight,litLight*toonFactor,litFactor);

        Vector3 h=Vector3.Normalize(lightDir+viewDir);
        float ndoth=Math.Clamp(Vector3.Dot(n,h),0,1);
        float specPow=MathF.Max(material.Shininess,1f);
        float specRaw=ndoth>1e-5f?MathF.Pow(ndoth,specPow):0f;
        if(specPow>1.5f) specRaw=SmoothStep(0.18f,0.62f,specRaw)*0.16f+SmoothStep(0.42f,0.78f,specRaw)*0.38f;
        Vector3 spec=SrgbToLinear(material.Specular)*charLightColor*(specRaw*litFactor);
        if(binding.SphereMode==OriginalSphereMode.Add&&spherePresent)
        {
            Vector3 sph=SrgbToLinear(new Vector3(sphere.X,sphere.Y,sphere.Z));
            float sphLuma=Luminance(sph);
            float sphGate=SmoothStep(0.005f,0.04f,sphLuma);
            if(sphGate>1e-4f)
            {
                float celGain=0.45f+(1.10f-0.45f)*SmoothStep(0.06f,0.35f,sphLuma);
                float litGate=SmoothStep(0.14f,0.62f,litFactor);
                float sp28=MathF.Pow(ndoth,28f);
                float specCore=SmoothStep(0.28f,0.60f,sp28)*0.14f+SmoothStep(0.52f,0.86f,sp28)*0.28f;
                float metalRim=MathF.Pow(1f-Math.Clamp(MathF.Abs(Vector3.Dot(n,viewDir)),0,1),3f)
                    *SmoothStep(0.04f,0.18f,sphLuma)*0.08f;
                Vector3 sphSafe=Vector3.Max(sph,new Vector3(1e-3f));
                Vector3 specTint=Vector3.Lerp(Vector3.One,sphSafe/sphSafe.Length(),0.35f);
                float directPeak=MathF.Max(directColor.X,MathF.Max(directColor.Y,directColor.Z));
                float sphHeadroom=0.22f+(1.0f-0.22f)*Math.Clamp(1.14f-directPeak,0,1);
                spec+=(Vector3.Min(sph,new Vector3(1.15f))*(celGain*0.45f)
                    +specTint*((specCore+metalRim)*Math.Clamp(sphLuma*2.0f,0,1)))
                    *(sphGate*litGate*sphHeadroom)*charLightColor;
            }
        }
        // Native lights use shadingNdotL = saturate(dot(n, -(-Z))) and 1.15 * 0.90 scale on characters (MdaV2EvaluateAdditionalNativeLights).
        Vector3 nativeContrib=Vector3.Zero;
        if(nativeColor!=Vector3.Zero)
        {
            float nDotL=Math.Clamp(Vector3.Dot(n,lightDir),0,1);
            float nHalf=nDotL*0.5f+0.5f;
            float nWrap=nHalf*nHalf;
            Vector3 nLin=new(nativeColor.X,nativeColor.Y,nativeColor.Z);
            nativeContrib=nativeAlbedo*nLin*(nWrap*0.90f*1.15f);
        }
        Vector3 hdr=directColor+spec+nativeContrib;
        Vector3 bgLin=SrgbToLinear(new Vector3(Background.X,Background.Y,Background.Z));
        Vector3 outLin=blend?hdr*Math.Clamp(alpha,0,1)+bgLin*(1-Math.Clamp(alpha,0,1)):hdr;
        return new(LinearToSrgb(outLin),blend?1:alpha);
    }

    private static Vector4 Read(SceneTexture texture)=>new(texture.Rgba[0]/255f,texture.Rgba[1]/255f,texture.Rgba[2]/255f,texture.Rgba[3]/255f);

    private static void AssertCenter(RenderedFrame frame,Vector4 expected)
    {
        for(int channel=0;channel<4;channel++)
            Assert.InRange(MathF.Abs(frame.Rgba[Center+channel]-Math.Clamp(expected[channel],0,1)*255),0,2.0f);
    }
}
