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
using Vortice.DXGI;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category","Gpu")]
public sealed class D3D12EditorTextureReuseTests
{
    [Fact]
    public void EnablingWorldGuidesAddsNoSecondTextureUploadsToPrimaryFrameOwner()
    {
        var frame=Fixture(255,true);
        using var session=new D3D12FrameSession();
        using var initial=session.Render(frame,128,96);
        long uploads=initial.Statistics.TextureUploads;
        var overlay=new ViewportOverlaySnapshot([new(new(.1f,.5f),new(.9f,.5f),new(1,0,1,1),2,DeviceDepth:new(.5f))]);
        var editing=new OriginalFrameScene(frame.Surface,frame.Outline,frame.OutlineOptions,frame.Options,frame.Materials,frame.Lighting,overlay);
        using var shown=session.Render(editing,128,96);
        Assert.Equal(uploads,shown.Statistics.TextureUploads);
        Assert.Contains(session.LastRecordings,r=>r.Channel=="editor:world-guide-depth");
    }

    private static OriginalFrameScene Fixture(int alpha,bool subTexture)
    {
        var source=D3D12SubTextureTemporalCoverageTests.Fixture(new(.75f,.25f));
        var scene=source.Surface.Snapshot;
        var textures=scene.Textures.ToArray();
        textures[0]=new("different diffuse slot",1,1,[32,192,224,(byte)(subTexture?255:alpha)]);
        textures[1]=new("different sphere UV1 slot",2,1,[224,32,96,255,16,224,32,(byte)alpha]);
        var mesh=new SceneSnapshot(scene.Vertices,scene.Indices,scene.Materials,textures,scene.World,scene.Camera,scene.LightDirection,additionalUvs:scene.AdditionalUvs);
        var binding=source.Surface.Materials[0] with {SphereMode=subTexture?OriginalSphereMode.SubTexture:OriginalSphereMode.None,
            SphereTexture=subTexture?1:-1};
        return D3D12SubTextureTemporalCoverageTests.Copy(source,new(mesh,[binding],source.Surface.Profile));
    }
}
