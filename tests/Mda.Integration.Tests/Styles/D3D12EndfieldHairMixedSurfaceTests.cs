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

// Supplemental actual-draw fixtures; root copies into tests only after the active run.
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12EndfieldHairMixedSurfaceTests
{
    private const int W=129,H=161;
    [Fact,Trait("Category","Gpu")]
    public void EndfieldResourcesAreIsolatedFromMmdFaceEyeAndOtherDedicatedHairInOneFrame()
    {
        const int count=8;
        var vertices=new List<SceneVertex>();var indices=new List<int>();var materials=new List<SceneMaterial>();
        for(int row=0;row<count;row++)
        {
            float y=.7f-row*.2f;int start=vertices.Count;
            vertices.AddRange([new(new(-.7f,y-.075f,0),-Vector3.UnitZ,new(.25f)),new(new(.7f,y-.075f,0),-Vector3.UnitZ,new(.25f)),
                new(new(.7f,y+.075f,0),-Vector3.UnitZ,new(.25f)),new(new(-.7f,y+.075f,0),-Vector3.UnitZ,new(.25f))]);
            indices.AddRange([start,start+2,start+1,start,start+3,start+2]);
            materials.Add(new("explicit row",row*6,6,new(.08f,.06f,.04f,1),new(.12f),Vector3.Zero,4));
        }
        var scene=new SceneSnapshot(vertices.ToArray(),indices.Select(index=>checked((uint)index)).ToArray(),materials,
            [new SceneTexture("green packed",1,1,[128,255,255,64]),new SceneTexture("shadow red",1,1,[255,0,0,0]),
                new SceneTexture("face RGB",1,1,[255,255,255,0]),new SceneTexture("face GA",1,1,[0,255,0,255])],
            camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,2,.1f,20),lightDirection:-Vector3.UnitZ,
            rawRadialSeeds:new(Enumerable.Repeat(Vector3.UnitY,vertices.Count).ToArray()));
        var frame=Create(scene,Enumerable.Repeat(new OriginalStyleMaterialBinding(new(.2f),DoubleSided:true),count).ToArray());
        string[] families=["endfield","mmd","endfield",
            "endfield","star-rail","star-rail",
            "wuthering-waves","endfield"];
        D3D12CharacterMaterialStyle[] roles=[new(D3D12CharacterMaterialRole.Hair),new(),
            new(D3D12CharacterMaterialRole.Face),
            new(D3D12CharacterMaterialRole.Eye),new(D3D12CharacterMaterialRole.Hair),
            new(D3D12CharacterMaterialRole.Hair),new(D3D12CharacterMaterialRole.Hair),new()];
        IReadOnlyList<StyleMaterialBindingData>?[] beforeBindings=[
            null, null,
            [TestStylePlugins.FaceSdf("endfield",2,3,"EndfieldRgbCmM",worldForward:-Vector3.UnitZ,worldRight:Vector3.UnitX)],
            null,
            [TestStylePlugins.StarMcHair("star-rail",0,1)],
            [TestStylePlugins.StarMcHair("star-rail",0,1)],
            [TestStylePlugins.StarMcHair("wuthering-waves",0,1)],
            null];
        var afterBindings=beforeBindings.ToArray();
        afterBindings[0]=[T8dTestHelpers.EndfieldHair(0,new(.1f,.07f,.04f))];
        using var session=new D3D12FrameSession();
        var beforeMap=T8dTestHelpers.CreateDirectSurfaceStyleMap(frame,families,roles,beforeBindings);
        var afterMap=T8dTestHelpers.CreateDirectSurfaceStyleMap(frame,families,roles,afterBindings);
        var baseline=session.Capture(frame,W,H,surfaceStyles:beforeMap);
        var selected=session.Capture(frame,W,H,surfaceStyles:afterMap);
        for(int row=0;row<count;row++)
        {
            var clip=Vector4.Transform(new Vector4(0,.7f-row*.2f,0,1),scene.Camera.ViewProjection(W,H));
            int y=(int)((.5f-.5f*clip.Y/clip.W)*H);
            var a=Pixel(baseline,W/2,y);var b=Pixel(selected,W/2,y);
            if(row==0)Assert.NotEqual(a,b);else Assert.Equal(a,b);
        }
        for(int i=3;i<baseline.Rgba.Length;i+=4)Assert.Equal(baseline.Rgba[i],selected.Rgba[i]);
        Assert.Equal(baseline.Rgba,session.Capture(frame,W,H,surfaceStyles:beforeMap).Rgba);
    }

    [Fact,Trait("Category","Gpu")]
    public void Uv1SubTextureAndTextureMorphRemainIndependentFromRawSeedSlotTwoAndUv0Green()
    {
        using var session=new D3D12FrameSession();
        var normal=-Vector3.UnitZ;Vector3[] points=[new(-.7f,-.7f,0),new(.7f,-.7f,0),new(.7f,.7f,0),new(-.7f,.7f,0)];
        var vertices=points.Select(p=>new SceneVertex(p,normal,new(.25f))).ToArray();
        var palette=new Vector3(.06f,.035f,.02f);byte[]? previous=null;
        foreach(float uv1 in new[]{.25f,.75f})
        {
            var uv=new SceneAdditionalUvs(1,Enumerable.Repeat(new SceneAdditionalUvVertex(new(uv1,.5f,0,0),default,default,default),4).ToArray());
            var scene=new SceneSnapshot(vertices,[0,2,1,0,3,2],[new("opaque subtexture hair",0,6,new(.24f,.2f,.16f,1),Vector3.Zero,Vector3.Zero,4)],
                [new SceneTexture("numerical G only",1,1,[17,255,81,0]),new SceneTexture("independent sphere UV1",2,1,[60,180,240,255,240,80,40,255])],
                camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,2,.1f,20),lightDirection:normal,
                additionalUvs:uv,rawRadialSeeds:new(Enumerable.Repeat(Vector3.UnitY,4).ToArray()));
            var material=new OriginalStyleMaterialBinding(new(.2f),1,OriginalSphereMode.SubTexture,true)
            {TextureFactors=OriginalMaterialTextureFactors.Identity with {Sphere=new(new(.8f,.6f,.4f,1),new(.03f,.02f,.01f,0))}};
            var frame=Create(scene,[material]);
            var zero=session.Capture(frame,W,H,surfaceStyles:D3D12EndfieldHairSurfaceTests.Map(T8dTestHelpers.EndfieldHair(0,Vector3.Zero),frame));
            var actual=session.Capture(frame,W,H,surfaceStyles:D3D12EndfieldHairSurfaceTests.Map(T8dTestHelpers.EndfieldHair(0,palette),frame));
            var a=Pixel(zero,W/2,H/2);var b=Pixel(actual,W/2,H/2);
            if(previous is not null)Assert.NotEqual(previous,a);previous=a;
            for(int c=0;c<3;c++)
            {
                static float SrgbToLinear(float s)=>s<=0.04045f?s/12.92f:MathF.Pow((s+0.055f)/1.055f,2.4f);
                static float LinearToSrgb(float l)=>l<=0.0031308f?l*12.92f:1.055f*MathF.Pow(MathF.Max(l,0f),1f/2.4f)-0.055f;
                double aLin=SrgbToLinear(a[c]/255f);
                double pLin=SrgbToLinear(palette[c]);
                double expected=LinearToSrgb((float)Math.Clamp(aLin+pLin*1.5001001358032227,0,1))*255;
                Assert.True(Math.Abs(b[c]-expected)<=1.6, $"uv1={uv1} c={c} a={string.Join(",",a)} b={string.Join(",",b)} exp={expected}");
            }
            for(int i=3;i<zero.Rgba.Length;i+=4)Assert.Equal(zero.Rgba[i],actual.Rgba[i]);
            var noMorph=Create(scene,[material with {TextureFactors=OriginalMaterialTextureFactors.Identity}]);
            var unmodified=session.Capture(noMorph,W,H,surfaceStyles:D3D12EndfieldHairSurfaceTests.Map(T8dTestHelpers.EndfieldHair(0,Vector3.Zero),noMorph));
            Assert.NotEqual(a,Pixel(unmodified,W/2,H/2));
        }
    }
    private static byte[] Pixel(RenderedFrame frame,int x,int y)=>frame.Rgba.AsSpan((y*W+x)*4,4).ToArray();
    private static OriginalFrameScene Create(SceneSnapshot scene,OriginalStyleMaterialBinding[] materials)
        =>new(new(scene,materials,new(new(.602f),new(.602f),Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
            options:new(OriginalAlphaBlendMode.Normal,true,false,BackgroundColor:Vector4.Zero)
            {
                ModernV2=new(ToneMapping:ModernV2ToneMappingMode.None,
                    LightingFeedback:ModernV2TestOptions.NeutralFeedback,
                    Shadow:new(EnablePerCharacterShadow:false,EnableSceneCsm:false,EnableContactShadow:false))
            });
}
