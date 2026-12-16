// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Vortice.Direct3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category","Gpu")]
public sealed class D3D12GeometryStorageCacheTests
{
    [Fact]
    public void ReusedLocalGeometryStillUsesCurrentLightingCameraAndWorldDrawConstants()
    {
        var frame=Frame();var s=frame.Surface.Snapshot;
        var variants=new[] {s,s.WithLighting(Vector3.UnitZ),
            s.WithCamera(s.Camera with {Eye=s.Camera.Eye+new Vector3(1.5f,0,0)}),
            s.WithWorld(Matrix4x4.CreateTranslation(100,0,0))};
        using var session=new D3D12FrameSession();
        for(int warm=0;warm<3;warm++)session.Capture(frame,128,96);
        long uploads=session.Statistics!.BufferUploads;
        var results=new List<byte[]>();
        foreach(var scene in variants)
        {
            var input=Copy(frame,scene);var actual=session.Capture(input,128,96).Rgba;
            using var independent=new D3D12FrameSession();
            Assert.Equal(independent.Capture(input,128,96).Rgba,actual);
            Assert.Equal(uploads,session.Statistics!.BufferUploads);
            results.Add(actual);
        }
        Assert.NotEqual(results[0],results[1]);Assert.NotEqual(results[0],results[2]);Assert.NotEqual(results[0],results[3]);
    }

    private static OriginalFrameScene Frame()
    {
        var box=D3D12OriginalOutlineTests.Box();var source=box.Surface.Snapshot;
        var uv=new SceneAdditionalUvs(1,Enumerable.Repeat(new SceneAdditionalUvVertex(new(.5f,.5f,0,0),Vector4.Zero,Vector4.Zero,Vector4.Zero),source.Vertices.Length).ToArray());
        var scene=source.WithAdditionalUvs(uv);
        return new(new(scene,[box.Surface.Materials[0] with {ToonShadowColor=new(.1f)}],box.Surface.Profile),
            box.Outline,box.OutlineOptions,D3D12OriginalFrameTests.Options() with {EnableFrustumCulling=true},
            box.Materials.Select(f=>f with {CharacterOutlineStyle=new(2,new(1,0,0,.5f))}));
    }

    private static OriginalFrameScene Copy(OriginalFrameScene frame,SceneSnapshot scene)
        =>new(new(scene,frame.Surface.Materials,frame.Surface.Profile),frame.Outline,frame.OutlineOptions,frame.Options,frame.Materials,frame.Lighting,frame.EditorOverlay);
}
