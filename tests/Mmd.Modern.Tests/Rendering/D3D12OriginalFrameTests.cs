using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Xunit;
namespace Mmd.Modern.Tests;

[Trait("Category","Gpu")]
public sealed class D3D12OriginalFrameTests
{
    internal static OriginalFrameOptions Options(bool depth=true,bool transp=false,OriginalSelfShadowOptions? shadow=null,OriginalGroundShadowOptions? ground=null)
        =>new(OriginalAlphaBlendMode.Normal,depth,transp,shadow,ground);

    private static readonly ModernV2LightingFeedbackOptions NeutralFeedback=new(
        ChromaticAmbientTintStrength:0f,
        AmbientFloorConvergence:0f,
        DarkSceneAmbientFloor:0f,
        RimStrength:0f,
        TerminatorWarmBandStrength:0f,
        ShadowHueShift:0f,
        HairAnisotropicSpecularStrength:0f,
        EnableToonMultiLightBanding:false);

    private static OriginalFrameScene FlatV2(OriginalFrameScene frame)
        => new(
            frame.Surface,
            frame.Outline,
            frame.OutlineOptions,
            (frame.Options ?? Options()) with
            {
                ModernV2 = new ModernV2Options(
                    ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: NeutralFeedback,
                    Shadow: new ModernV2ShadowOptions(EnableContactShadow: false))
            },
            frame.Materials,
            frame.Lighting,
            frame.EditorOverlay);

    [Fact] public void AlphaUsesSourceOrderDepthWriteAndSeparateMaxAlpha()
    {
        using var r=new D3D12FrameSession();
        float SrgbToLin(float c)=>c<=.04045f?c/12.92f:MathF.Pow((c+.055f)/1.055f,2.4f);
        float LinToSrgb(float c){c=Math.Clamp(c,0,1);return c<=.0031308f?c*12.92f:1.055f*MathF.Pow(c,1f/2.4f)-.055f;}
        Vector3 bgLin=new(SrgbToLin(20f/255f),SrgbToLin(24f/255f),SrgbToLin(32f/255f));
        float lit=(1f/0.602f)*1.05f;
        Vector4 BlendSrgb(Vector3 over,Vector3 under){
            Vector3 c=over*.5f+under*.25f+bgLin*.25f;
            return new(LinToSrgb(c.X),LinToSrgb(c.Y),LinToSrgb(c.Z),1);
        }
        var redBlue=FlatV2(Alpha(false,0,0)); var a=r.Capture(redBlue,257,191);
        AssertPixel(a,128,95,BlendSrgb(new(0,0,lit),new(lit,0,0)));
        var blueRed=r.Capture(FlatV2(Alpha(true,0,0)),257,191);
        AssertPixel(blueRed,128,95,BlendSrgb(new(lit,0,0),new(0,0,lit)));
        Assert.NotEqual(a.Rgba,blueRed.Rgba);
        // Modern V2 translucent passes disable depth writes so source-order blending stays intact across intersecting planes;
        // WriteDepth gating applies to opaque draws (tested below with opaque red/blue).
        var opaqueRedFirst=FlatV2(Alpha(false,-.2f,.2f));
        var opSnap=opaqueRedFirst.Surface.Snapshot;
        var opMats=opSnap.Materials.Select(m=>m with {Diffuse=new(m.Diffuse.X,m.Diffuse.Y,m.Diffuse.Z,1f)}).ToArray();
        var opaqueScene=new OriginalFrameScene(new OriginalStyleScene(new(opSnap.Vertices,opSnap.Indices,opMats,opSnap.Textures,opSnap.World,opSnap.Camera,opSnap.LightDirection),opaqueRedFirst.Surface.Materials,opaqueRedFirst.Surface.Profile),opaqueRedFirst.Outline,opaqueRedFirst.OutlineOptions,opaqueRedFirst.Options,opaqueRedFirst.Materials,opaqueRedFirst.Lighting,opaqueRedFirst.EditorOverlay);
        var depth=r.Capture(opaqueScene,257,191);
        AssertPixel(depth,128,95,new(LinToSrgb(lit),0,0,1));
        // Modern V2 sorts translucent draws back-to-front by view depth: blue (z=+0.2, farther) draws before red (z=-0.2, closer),
        // even with WriteDepth=false, so red ends up on top of blue.
        var noDepth=FlatV2(Alpha(false,-.2f,.2f,false));
        var noDepthImg=r.Capture(noDepth,257,191);
        AssertPixel(noDepthImg,128,95,BlendSrgb(new(lit,0,0),new(0,0,lit)));
        Assert.Equal(a.Rgba,r.Capture(redBlue,257,191).Rgba);
        using var fresh=new D3D12FrameSession(); Assert.Equal(a.Rgba,fresh.Capture(redBlue,257,191).Rgba);
        Save("alpha-source-order",a); Save("alpha-reverse-order",blueRed); Save("alpha-depth-write",depth);
    }
    [Fact] public void GeneratedShadowDarkensReceiverAndDisabledReceiverUsesWhiteDepth()
    {
        using var r=new D3D12FrameSession();
        var fixture=FlatV2(Shadow(true)); var on=r.Capture(fixture,257,191);
        var off=r.Capture(FlatV2(Shadow(false)),257,191);
        Save("shadow-generated",on); Save("shadow-white-receiver",off);
        Assert.True(on.Rgba[(95*257+128)*4]<off.Rgba[(95*257+128)*4]-100,$"shadow={on.Rgba[(95*257+128)*4]},white={off.Rgba[(95*257+128)*4]}");
        AssertPixel(off,128,95,Vector4.One);
        Assert.Equal(on.Rgba,r.Capture(fixture,257,191).Rgba);
        using var fresh=new D3D12FrameSession(); Assert.Equal(on.Rgba,fresh.Capture(fixture,257,191).Rgba);
        Save("shadow-generated",on); Save("shadow-white-receiver",off);
    }
    [Fact] public void AdditiveModelModeAndCrossingAlphaPlanesPreserveSourceOrderDepth()
    {
        using var r=new D3D12FrameSession();var f=FlatV2(Alpha(false,0,0));
        float SrgbToLin(float c)=>c<=.04045f?c/12.92f:MathF.Pow((c+.055f)/1.055f,2.4f);
        float LinToSrgb(float c){c=Math.Clamp(c,0,1);return c<=.0031308f?c*12.92f:1.055f*MathF.Pow(c,1f/2.4f)-.055f;}
        Vector3 bgLin=new(SrgbToLin(20f/255f),SrgbToLin(24f/255f),SrgbToLin(32f/255f));
        float lit=(1f/0.602f)*1.05f;
        var add=r.Capture(new OriginalFrameScene(f.Surface,options:f.Options! with {BlendMode=OriginalAlphaBlendMode.Additive}),257,191);
        Vector3 addLin=bgLin+new Vector3(lit*.5f,0,lit*.5f);
        AssertPixel(add,128,95,new(LinToSrgb(addLin.X),LinToSrgb(addLin.Y),LinToSrgb(addLin.Z),1));
        var s=f.Surface.Snapshot;var vertices=s.Vertices.ToArray();
        for(int i=0;i<4;i++)vertices[i]=vertices[i] with {Position=vertices[i].Position+new Vector3(0,0,vertices[i].Position.X*.5f)};
        var crossingSurface=new OriginalStyleScene(new(vertices,s.Indices,s.Materials,camera:s.Camera,lightDirection:s.LightDirection),f.Surface.Materials,f.Surface.Profile);
        // Modern V2 per-triangle translucent back-to-front sorting: red is behind blue on screen-left (x=100),
        // and in front of blue on screen-right (x=156) under the RH camera.
        var crossing=r.Capture(new OriginalFrameScene(crossingSurface,options:f.Options),257,191);
        Vector4 BlendSrgb(Vector3 over,Vector3 under){
            Vector3 c=over*.5f+under*.25f+bgLin*.25f;
            return new(LinToSrgb(c.X),LinToSrgb(c.Y),LinToSrgb(c.Z),1);
        }
        AssertPixel(crossing,100,95,BlendSrgb(new(0,0,lit),new(lit,0,0)));
        AssertPixel(crossing,156,95,BlendSrgb(new(lit,0,0),new(0,0,lit)));
        Assert.Empty(r.LastDebugMessages);
        var crossOpaqueMats=s.Materials.Select(m=>m with {Diffuse=new(m.Diffuse.X,m.Diffuse.Y,m.Diffuse.Z,1f)}).ToArray();
        var crossingOpaqueSurface=new OriginalStyleScene(new(vertices,s.Indices,crossOpaqueMats,camera:s.Camera,lightDirection:s.LightDirection),f.Surface.Materials,f.Surface.Profile);
        var crossingOpaque=r.Capture(new OriginalFrameScene(crossingOpaqueSurface,options:f.Options),257,191);
        // Selected RH camera mirrors X: red is behind on screen-left, in front on screen-right.
        AssertPixel(crossingOpaque,100,95,new(0,0,LinToSrgb(lit),1));
        AssertPixel(crossingOpaque,156,95,new(LinToSrgb(lit),0,0,1));
        Save("alpha-additive",add);Save("alpha-crossing-depth",crossing);
    }
    [Fact] public void GroundStencilBlendsOverlappingEdgeGeometryOnlyOnceAndUsesProjectionBeforeWorld()
    {
        using var r=new D3D12FrameSession();
        float SrgbToLin(float c)=>c<=.04045f?c/12.92f:MathF.Pow((c+.055f)/1.055f,2.4f);
        float LinToSrgb(float c){c=Math.Clamp(c,0,1);return c<=.0031308f?c*12.92f:1.055f*MathF.Pow(c,1f/2.4f)-.055f;}
        Vector3 bgLin=new(SrgbToLin(20f/255f),SrgbToLin(24f/255f),SrgbToLin(32f/255f));
        var scene=FlatV2(Ground(true)); var once=r.Capture(scene,257,191); var twice=r.Capture(FlatV2(Ground(false)),257,191);
        AssertPixel(once,128,95,new(LinToSrgb(bgLin.X*.5f),LinToSrgb(bgLin.Y*.5f),LinToSrgb(bgLin.Z*.5f),1));
        AssertPixel(twice,128,95,new(LinToSrgb(bgLin.X*.25f),LinToSrgb(bgLin.Y*.25f),LinToSrgb(bgLin.Z*.25f),1));
        Assert.Equal(once.Rgba,r.Capture(scene,257,191).Rgba);
        using var fresh=new D3D12FrameSession(); Assert.Equal(once.Rgba,fresh.Capture(scene,257,191).Rgba);
        var moved=FlatV2(Ground(true,Matrix4x4.CreateTranslation(0,1,0),true));
        Assert.Equal(once.Rgba,r.Capture(moved,257,191).Rgba);
        Save("ground-stencil-on",once); Save("ground-stencil-off-overlap",twice);
    }
    [Fact] public void WorldTranslationPreservesConsistentShadowAndAppearance()
    {
        using var r=new D3D12FrameSession();
        var fixture=Shadow(true);
        var mesh=fixture.Surface.Snapshot;var world=Matrix4x4.CreateTranslation(10,0,0);
        var movedCamera=mesh.Camera with {Eye=mesh.Camera.Eye+new Vector3(10,0,0),Target=mesh.Camera.Target+new Vector3(10,0,0)};
        var movedSurface=new OriginalStyleScene(new(mesh.Vertices,mesh.Indices,mesh.Materials,mesh.Textures,world,movedCamera,mesh.LightDirection),fixture.Surface.Materials,fixture.Surface.Profile);
        var lvp=world*Matrix4x4.CreateTranslation(-10,0,0)*fixture.Options!.SelfShadow!.LightViewProjection;
        var moved=new OriginalFrameScene(movedSurface,options:fixture.Options with {SelfShadow=fixture.Options.SelfShadow with {LightViewProjection=lvp}},materials:fixture.Materials);
        Assert.Equal(r.Capture(fixture,257,191).Rgba,r.Capture(moved,257,191).Rgba);
        Save("shadow-world-once",r.Capture(moved,257,191));
    }
    [Fact] public void ModernV2ShadowCasterRespectsCutoutAndSkipsExactlyPoint98AndExplicitGate()
    {
        using var r=new D3D12FrameSession();
        var fixture=FlatV2(Shadow(true));var s=fixture.Surface.Snapshot;
        OriginalFrameScene Changed(float alpha,bool cast=true,byte textureAlpha=255) {
            var mats=s.Materials.ToArray();mats[1]=mats[1] with {Diffuse=new(1,1,1,alpha),DiffuseTexture=0};
            var surface=new OriginalStyleScene(new(s.Vertices,s.Indices,mats,[new("caster coverage",1,1,[255,255,255,textureAlpha])],s.World,s.Camera,s.LightDirection),fixture.Surface.Materials,fixture.Surface.Profile);
            return new(surface,options:fixture.Options,materials:[fixture.Materials[0],fixture.Materials[1] with {CastSelfShadow=cast}]);
        }
        var cast=r.Capture(Changed(.5f),257,191);
        var skipped98=r.Capture(Changed(.98f),257,191);
        var skippedGate=r.Capture(Changed(.5f,false),257,191);
        Assert.True(cast.Rgba[(95*257+128)*4]<skipped98.Rgba[(95*257+128)*4]-100,$"cast={cast.Rgba[(95*257+128)*4]}, skipped={skipped98.Rgba[(95*257+128)*4]}");
        AssertPixel(skipped98,128,95,Vector4.One);
        Assert.Equal(skipped98.Rgba,skippedGate.Rgba);
        Assert.Equal(skippedGate.Rgba,r.Capture(Changed(.5f,textureAlpha:0),257,191).Rgba);
        var adjacent=MathF.BitIncrement(.98f);Assert.Equal(cast.Rgba,r.Capture(Changed(adjacent),257,191).Rgba);
        Save("shadow-covered-caster",cast);Save("shadow-exact-point98-excluded",skipped98);
    }
    [Fact] public void FullFrameOutlineUsesAlphaBlendAndActualDepthFormatAndCameraOverride()
    {
        using var r=new D3D12FrameSession();var box=D3D12OriginalOutlineTests.Box();
        var data=new OriginalOutlineData(box.Outline!.Vertices,[box.Outline.Materials[0] with {Color=new(0,0,0,.5f)}]);
        var frame=FlatV2(new OriginalFrameScene(box.Surface,data,box.OutlineOptions,Options()));
        var d32=r.Capture(frame,257,191);
        // Modern V2 OutlinePass without CharacterOutlineStyle.Color blends outlineColor with 25% darkened albedo linear (SrgbToLinear(0.44)*0.25*0.5 + bgLin*0.5 -> sRGB ~46).
        Assert.InRange(d32.Rgba[(95*257+78)*4+2], 45, 48);
        var d24=r.Capture(FlatV2(new OriginalFrameScene(frame.Surface,data,frame.OutlineOptions,Options(ground:new(new(0,-1,0),Vector4.Zero,true,true)))),257,191);
        Assert.Equal(d32.Rgba,d24.Rgba);
        var camera=box.Surface.Snapshot.Camera with {Eye=new(1,0,-5),Target=new(1,0,0)};
        var moved=FlatV2(new OriginalFrameScene(frame.Surface,data,frame.OutlineOptions! with {CameraPosition=camera.Eye},frame.Options! with {CameraOverride=camera}));
        Assert.NotEqual(d32.Rgba,r.Capture(moved,257,191).Rgba);
        Save("full-outline-d32",d32);Save("full-outline-d24s8",d24);Save("full-camera-override",r.Capture(moved,257,191));
    }
    internal static OriginalFrameScene Ground(bool stencil,Matrix4x4? world=null,bool moveCamera=false)
    {
        SceneVertex[] quad=[new(new(-1,1,-1),Vector3.UnitY,Vector2.Zero),new(new(1,1,-1),Vector3.UnitY,Vector2.Zero),new(new(1,1,1),Vector3.UnitY,Vector2.Zero),new(new(-1,1,1),Vector3.UnitY,Vector2.Zero)];
        var vertices=quad.Concat(quad).ToArray();var shift=moveCamera?Vector3.UnitY:Vector3.Zero;
        var mesh=new SceneSnapshot(vertices,[0,1,2,0,2,3,4,5,6,4,6,7],[new("one",0,6,Vector4.One,Vector3.Zero,Vector3.Zero,1),new("two",6,6,Vector4.One,Vector3.Zero,Vector3.Zero,1)],world:world,camera:new(new Vector3(0,4,-5)+shift,new Vector3(0,.1f,0)+shift,Vector3.UnitY,4,.1f,20));
        var surface=new OriginalStyleScene(mesh,[new(Vector3.One),new(Vector3.One)]);
        var outline=new OriginalOutlineData(vertices.Select((v,i)=>new OriginalOutlineVertex(v.Position,v.Normal,OriginalOutlineVertexMode.Expand,1,i/4)),[new(0,Vector4.One,false),new(0,Vector4.One,false)]);
        return new(surface,outline,new(new(0,0,0,1),Matrix4x4.Identity,mesh.Camera.Eye,30,0,false),Options(false,ground:new(new(0,-1,0),new(0,0,0,.5f),true,stencil)),[new(false,false,true,SurfaceEnabled:false),new(false,false,true,SurfaceEnabled:false)]);
    }
    internal static OriginalFrameScene Alpha(bool reverse,float redZ,float blueZ,bool writeDepth=true)
    {
        SceneVertex[] Quad(float z)=>[new(new(-1,-1,z),-Vector3.UnitZ,Vector2.Zero),new(new(1,-1,z),-Vector3.UnitZ,Vector2.Zero),new(new(1,1,z),-Vector3.UnitZ,Vector2.Zero),new(new(-1,1,z),-Vector3.UnitZ,Vector2.Zero)];
        var vertices=Quad(reverse?blueZ:redZ).Concat(Quad(reverse?redZ:blueZ)).ToArray();
        var first=reverse?new Vector4(0,0,1,.5f):new Vector4(1,0,0,.5f); var second=reverse?new Vector4(1,0,0,.5f):new Vector4(0,0,1,.5f);
        var mesh=new SceneSnapshot(vertices,[0,2,1,0,3,2,4,6,5,4,7,6],[new("first",0,6,first,Vector3.Zero,Vector3.Zero,1),new("second",6,6,second,Vector3.Zero,Vector3.Zero,1)],camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,4,.1f,20),lightDirection:-Vector3.UnitZ);
        var s=new OriginalStyleScene(mesh,[new(Vector3.One),new(Vector3.One)],new(Vector3.One,Vector3.Zero,Matrix4x4.Identity,OriginalTextureSampling.PointClamp));
        return new(s,options:Options(writeDepth));
    }
    internal static OriginalFrameScene Shadow(bool receive,float casterZ=-1f)
    {
        // Receiver at z=0; by default caster sits at z=-1 (SurfaceEnabled=false) between light (-Z) and receiver.
        var alpha=Alpha(false,0,casterZ); var mesh=alpha.Surface.Snapshot;
        var materials=mesh.Materials.Select(m=>m with {Diffuse=Vector4.One}).ToArray();
        var s=new OriginalStyleScene(new(mesh.Vertices,mesh.Indices,materials,camera:mesh.Camera,lightDirection:-Vector3.UnitZ),[new(new(.2f)),new(new(.2f))],alpha.Surface.Profile);
        float lightZ=casterZ<0?-5f:5f;
        var light=Matrix4x4.CreateLookAt(new(0,0,lightZ),Vector3.Zero,Vector3.UnitY)*Matrix4x4.CreateOrthographic(4,4,.1f,20);
        return new(s,options:Options(shadow:new(light,64,64,true,false,OriginalTextureSampling.LinearClamp,OriginalDepthComparison.LessEqual)),materials:[new(false,receive,false),new(true,false,false,SurfaceEnabled:casterZ>=0,ShadowDoubleSided:true)]);
    }
    internal static void AssertPixel(RenderedFrame f,int x,int y,Vector4 expected)
    { int p=(y*f.Width+x)*4; for(int c=0;c<4;c++) Assert.InRange(Math.Abs(f.Rgba[p+c]-Math.Clamp(expected[c],0,1)*255),0,1.2f); }
    internal static void Save(string name,RenderedFrame frame)
    {
        var path=Environment.GetEnvironmentVariable("MMD_FRAME_ARTIFACTS"); if(path is null) return;
        Directory.CreateDirectory(path); File.WriteAllBytes(Path.Combine(path,name+".rgba"),frame.Rgba);
        using var output=File.Create(Path.Combine(path,name+".ppm")); output.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{frame.Width} {frame.Height}\n255\n"));
        for(int i=0;i<frame.Rgba.Length;i+=4) output.Write(frame.Rgba,i,3);
    }
}
