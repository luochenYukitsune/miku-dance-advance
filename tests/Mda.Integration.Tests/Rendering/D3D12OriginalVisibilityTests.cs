// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category","Gpu")]
public sealed class D3D12OriginalVisibilityTests
{
    [Fact]
    public void OffscreenMaterialIsNotDrawnWithFrustumCulling()
    {
        using var session=new D3D12FrameSession();
        var visible=D3D12OriginalFrameTests.Alpha(false,0,0);
        var f=AppendOffscreenQuad(visible);
        var off=session.Capture(Toggle(f,false),257,191);var offDraws=session.Statistics!.SceneDrawCalls;
        var on=session.Capture(f,257,191);
        Assert.Equal(off.Rgba,on.Rgba);
        Assert.Equal(offDraws-1,session.Statistics!.SceneDrawCalls);
        for(int i=0;i<3;i++) {using var output=session.Render(f,257,191);Assert.Equal(offDraws-1,output.Statistics.SceneDrawCalls);}
        Assert.Equal(0,session.Statistics!.ReadbackCount);
    }

    [Fact]
    public void CameraOutsideCasterStillShadowsVisibleReceiver()
    {
        using var session=new D3D12FrameSession();
        var original=D3D12OriginalFrameTests.Shadow(true);var s=original.Surface.Snapshot;var vertices=s.Vertices.ToArray();
        for(int i=4;i<8;i++)vertices[i]=vertices[i] with {Position=vertices[i].Position+new Vector3(4,0,0)};
        var lightDir=Vector3.Normalize(new Vector3(4,0,-1));
        var shadowedSnap=new SceneSnapshot(vertices,s.Indices,s.Materials,camera:s.Camera,lightDirection:lightDir);
        var surface=new OriginalStyleScene(shadowedSnap,original.Surface.Materials,original.Surface.Profile);
        var light=ModernDirectionalShadowProjection.Fit(shadowedSnap);
        var frame=new OriginalFrameScene(surface,options:original.Options! with {SelfShadow=original.Options.SelfShadow! with {LightViewProjection=light}},
            materials:[original.Materials[0],original.Materials[1] with {SurfaceEnabled=true}]);
        var off=session.Capture(Toggle(frame,false),257,191);var offDraws=session.Statistics!.SceneDrawCalls;
        var on=session.Capture(frame,257,191);Assert.Equal(off.Rgba,on.Rgba);
        Assert.True(session.Statistics!.SceneDrawCalls<offDraws);
        var noCast=new OriginalFrameScene(surface,options:frame.Options,materials:[frame.Materials[0],frame.Materials[1] with {CastSelfShadow=false}]);
        var noShadow=session.Capture(noCast,257,191);
        Assert.NotEqual(on.Rgba,noShadow.Rgba);
    }

    [Fact]
    public void CameraOutsideGroundCasterRetainsProjectionInsideImage()
    {
        using var session=new D3D12FrameSession();var f=D3D12OriginalFrameTests.Ground(true);var s=f.Surface.Snapshot;
        var vertices=s.Vertices.ToArray().Select(v=>v with {Position=v.Position+new Vector3(4,0,0)}).ToArray();
        var surface=new OriginalStyleScene(new(vertices,s.Indices,s.Materials,camera:s.Camera),f.Surface.Materials,f.Surface.Profile);
        var outline=new OriginalOutlineData(f.Outline!.Vertices.Select(v=>v with {Position=v.Position+new Vector3(4,0,0)}),f.Outline.Materials);
        var frame=new OriginalFrameScene(surface,outline,f.OutlineOptions,f.Options! with {GroundShadow=f.Options.GroundShadow! with {ProjectionDirection=new(-4,-1,0)}},
            f.Materials.Select(m=>m with {SurfaceEnabled=true}));
        var off=session.Capture(Toggle(frame,false),257,191);var offDraws=session.Statistics!.SceneDrawCalls;
        var on=session.Capture(frame,257,191);Assert.Equal(off.Rgba,on.Rgba);
        Assert.Equal(offDraws-2,session.Statistics!.SceneDrawCalls);
        var noGround=session.Capture(new OriginalFrameScene(surface,outline,f.OutlineOptions,frame.Options! with {GroundShadow=null},frame.Materials),257,191);
        Assert.NotEqual(on.Rgba,noGround.Rgba);
    }

    [Fact]
    public void TransparentDoubleSidedSourceOrderAndNonidentityWorldAreUnchanged()
    {
        using var session=new D3D12FrameSession();var f=AppendOffscreenQuad(D3D12OriginalFrameTests.Alpha(false,0,0,false));var s=f.Surface.Snapshot;
        var indices=s.Indices.ToArray();for(int i=6;i<12;i+=3)(indices[i+1],indices[i+2])=(indices[i+2],indices[i+1]);
        var world=Matrix4x4.CreateScale(1.25f,.75f,1)*Matrix4x4.CreateTranslation(7,2,0);
        var camera=s.Camera with {Eye=s.Camera.Eye+new Vector3(7,2,0),Target=s.Camera.Target+new Vector3(7,2,0)};
        var surface=new OriginalStyleScene(new(s.Vertices,indices,s.Materials,world:world,camera:camera,lightDirection:s.LightDirection),
            f.Surface.Materials.Select(m=>m with {DoubleSided=true}),f.Surface.Profile);
        var frame=new OriginalFrameScene(surface,options:f.Options);
        var off=session.Capture(Toggle(frame,false),257,191);var offDraws=session.Statistics!.SceneDrawCalls;
        var on=session.Capture(frame,257,191);Assert.Equal(off.Rgba,on.Rgba);
        Assert.True(session.Statistics!.SceneDrawCalls<offDraws);
    }

    private static OriginalFrameScene Toggle(OriginalFrameScene frame,bool on)=>new(frame.Surface,frame.Outline,frame.OutlineOptions,frame.Options! with {EnableFrustumCulling=on},frame.Materials);
    private static OriginalFrameScene AppendOffscreenQuad(OriginalFrameScene frame)
    {
        var s=frame.Surface.Snapshot;int n=s.Vertices.Length;
        var vertices=s.Vertices.ToArray().Concat(s.Vertices[..4].ToArray().Select(v=>v with {Position=v.Position+new Vector3(20,0,0)})).ToArray();
        uint[] indices=[..s.Indices.ToArray(),(uint)n,(uint)n+2,(uint)n+1,(uint)n,(uint)n+3,(uint)n+2];
        SceneMaterial[] materials=[..s.Materials,s.Materials[0] with {Name="outside",StartIndex=s.Indices.Length}];
        var surface=new OriginalStyleScene(new(vertices,indices,materials,camera:s.Camera,lightDirection:s.LightDirection),[..frame.Surface.Materials,frame.Surface.Materials[0]],frame.Surface.Profile);
        return new(surface,options:frame.Options);
    }
    private static void Save(string name,RenderedFrame off,RenderedFrame on,D3D12FrameSession session,int offDraws)
    {
        string? path=Environment.GetEnvironmentVariable("MMD_VISIBILITY_ARTIFACTS");if(path is null)return;
        Directory.CreateDirectory(path);File.WriteAllBytes(Path.Combine(path,name+"-off.rgba"),off.Rgba);File.WriteAllBytes(Path.Combine(path,name+"-on.rgba"),on.Rgba);
        D3D12OriginalFrameTests.Save(name,on);
        using(var output=File.Create(Path.Combine(path,name+"-on.ppm")))
        {
            output.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{on.Width} {on.Height}\n255\n"));
            for(int i=0;i<on.Rgba.Length;i+=4)output.Write(on.Rgba,i,3);
        }
        File.WriteAllText(Path.Combine(path,name+".json"),JsonSerializer.Serialize(new {session.AdapterName,session.IsWarp,session.DebugLayerEnabled,session.DebugInfoQueueAvailable,
            offDraws,onDraws=session.Statistics!.SceneDrawCalls,modernV2=session.ModernV2Statistics,offSha=Convert.ToHexString(SHA256.HashData(off.Rgba)),onSha=Convert.ToHexString(SHA256.HashData(on.Rgba))},new JsonSerializerOptions{WriteIndented=true}));
    }
}
