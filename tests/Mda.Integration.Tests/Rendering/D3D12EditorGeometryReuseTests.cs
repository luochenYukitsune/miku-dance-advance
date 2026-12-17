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

[Trait("Category", "Gpu")]
public sealed class D3D12EditorGeometryReuseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedGeometrySurvivesThreeFlightSlotsAndHeldSmaaOutputs(bool modern)
    {
        var box=D3D12OriginalOutlineTests.Box();
        var frame=new OriginalFrameScene(box.Surface,box.Outline,box.OutlineOptions,
            D3D12OriginalFrameTests.Options() with {Antialiasing=FrameAntialiasing.Smaa1X,SpatialSamples=4,EnableFrustumCulling=true},
            box.Materials.Select(f=>modern?f with {CharacterOutlineStyle=new(2,new(1,0,0,.5f))}:f),
            editorOverlay:new([new(new(.1f,.5f),new(.9f,.5f),new(1,0,1,1),2,DeviceDepth:new(.99f))]));
        byte[] expected;
        using(var independent=new D3D12FrameSession())
        using(var output=independent.Render(frame,128,96))expected=ReadOutput(independent.Runtime,output);
        using var session=new D3D12FrameSession();
        using var held=session.Render(frame,128,96);
        var scene=frame.Surface.Snapshot;
        for(int i=1;i<=7;i++)
        {
            var delta=new Vector3(i*.1f,0,0);
            var movedScene=new SceneSnapshot(scene.Vertices.ToArray().Select(v=>v with {Position=v.Position+delta}).ToArray(),
                scene.Indices,scene.Materials,scene.Textures,scene.World,scene.Camera,scene.LightDirection);
            var moved=new OriginalFrameScene(new(movedScene,frame.Surface.Materials,frame.Surface.Profile),
                new(frame.Outline!.Vertices.Select(v=>v with {Position=v.Position+delta}),frame.Outline.Materials),
                frame.OutlineOptions,frame.Options,frame.Materials,frame.Lighting,frame.EditorOverlay);
            using var output=session.Render(moved,128,96);
            Assert.Equal(0,output.Statistics.ReadbackCount);
            Assert.InRange(output.Statistics.PendingFrames,0,3);
        }
        Assert.Equal(expected,ReadOutput(session.Runtime,held));
    }

    private static byte[] ReadOutput(D3D12GpuRuntime runtime,D3D12FrameOutput output)
    {
        var context=runtime.Begin();var layout=new PlacedSubresourceFootPrint[1];
        try
        {
            context.Device.GetCopyableFootprints(output.Resource.Description,0,1,0,layout,new int[1],new ulong[1],out ulong bytes);
            var buffer=context.Own(context.Device.CreateCommittedResource(HeapType.Readback,ResourceDescription.Buffer(bytes),ResourceStates.CopyDest));
            context.Commands.CopyTextureRegion(new TextureCopyLocation(buffer,layout[0]),0,0,0,new TextureCopyLocation(output.Resource,0));
            runtime.Wait(runtime.Submit());
            var rgba=new byte[output.Width*output.Height*4];var data=buffer.Map<byte>(0,checked((int)bytes));
            try{for(int y=0;y<output.Height;y++)data.Slice(y*layout[0].Footprint.RowPitch,output.Width*4).CopyTo(rgba.AsSpan(y*output.Width*4,output.Width*4));}
            finally{buffer.Unmap(0);}return rgba;
        }
        finally{runtime.Abort();}
    }
}
