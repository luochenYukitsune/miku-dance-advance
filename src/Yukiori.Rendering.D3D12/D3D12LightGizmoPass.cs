// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>GPU editor guides after scene filters. World segments test unjittered scene visibility;
/// selection helpers remain on top. Neither group enters shadows, GI, history or exported captures.</summary>
internal sealed class D3D12LightGizmoPass(D3D12GpuRuntime runtime,D3D12GpuCache cache)
{
    private (byte[] Vertex,byte[] Pixel)? shaders;
    internal int Record(D3D12RecordingContext context,D3D12GpuTarget output,ViewportOverlaySnapshot overlay,
        D3D12GpuTarget? visibilityDepth=null)
    {
        if(overlay.Lines.Count==0)return 0;
        if(overlay.Lines.Any(line=>line.DeviceDepth is not null)&&visibilityDepth is null)
            throw new ArgumentException("World guides require scene visibility depth.",nameof(visibilityDepth));
        if(shaders is null)
        {
            shaders=(D3D12FxcShaderCache.Compile(Source,"VSMain","EditorGizmo.hlsl","vs_5_1",ShaderFlags.OptimizationLevel3),
                D3D12FxcShaderCache.Compile(Source,"PSMain","EditorGizmo.hlsl","ps_5_1",ShaderFlags.OptimizationLevel3));
            runtime.ShaderCompilations+=2;
        }
        var device=runtime.Device;var commands=runtime.Commands;
        var root=cache.Get("editor-gizmo:root",()=>runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [new(RootParameterType.ConstantBufferView,new RootDescriptor(0,0),ShaderVisibility.All)]),RootSignatureVersion.Version10));
        int draws=0;
        Draw(overlay.Lines.Where(line=>line.DeviceDepth is not null).ToArray(),visibilityDepth);
        Draw(overlay.Lines.Where(line=>line.DeviceDepth is null).ToArray(),null);
        return draws;

        void Draw(ViewportOverlayLine[] lines,D3D12GpuTarget? depth)
        {
        if(lines.Length==0)return;
        bool depthTest=depth is not null;
        var pipeline=cache.Get("editor-gizmo:pso:"+(depth?.Format.ToString()??"overlay"),()=>
        {
            var depthState=depthTest?DepthStencilDescription.Default:DepthStencilDescription.None;
            if(depthTest){depthState.DepthFunc=ComparisonFunction.LessEqual;depthState.DepthWriteMask=DepthWriteMask.Zero;}
            var pso=runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature=root,VertexShader=shaders.Value.Vertex,PixelShader=shaders.Value.Pixel,
                BlendState=BlendDescription.Opaque,SampleMask=uint.MaxValue,
                RasterizerState=RasterizerDescription.CullNone,DepthStencilState=depthState,
                DepthStencilFormat=depth?.Format??Format.Unknown,
                PrimitiveTopologyType=PrimitiveTopologyType.Triangle,RenderTargetFormats=[Format.R8G8B8A8_UNorm],SampleDescription=new(1,0)
            });runtime.PipelineCreations++;return pso;
        });
        var values=new Vector4[1+ViewportOverlaySnapshot.MaxLines*3];values[0]=new(output.Width,output.Height,depthTest?1:0,0);
        for(int i=0;i<lines.Length;i++)
        {
            var l=lines[i];values[1+i*3]=new(l.Start.X,l.Start.Y,l.End.X,l.End.Y);
            values[2+i*3]=l.Color;values[3+i*3]=new(l.Width,(float)l.Shape,l.Radius,0);
            if(l.DeviceDepth is {} z)values[3+i*3]=new(l.Width,(float)l.Shape,z.X,z.Y);
        }
        context.Transition(output,ResourceStates.RenderTarget);
        if(depth is not null){context.Transition(depth,ResourceStates.DepthWrite);commands.OMSetRenderTargets(output.Handle,depth.Handle);}
        else commands.OMSetRenderTargets(output.Handle);
        commands.SetGraphicsRootSignature(root);commands.SetPipelineState(pipeline);
        commands.SetGraphicsRootConstantBufferView(0,context.UploadConstants(MemoryMarshal.AsBytes(values.AsSpan())));
        commands.RSSetViewport(0,0,output.Width,output.Height);commands.RSSetScissorRect(new RawRect(0,0,output.Width,output.Height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);commands.DrawInstanced(6,lines.Length,0,0);
        draws++;
        }
    }
    private static readonly string Source =
        $"#define MAX_GIZMO_LINE_VECTORS {ViewportOverlaySnapshot.MaxLines * 3}\n"
        + D3D12EmbeddedShaders.ReadWithLineDirective("EditorGizmo.hlsl");
    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests()
    {
        yield return new(Source, "VSMain", "EditorGizmo.hlsl", "vs_5_1", ShaderFlags.OptimizationLevel3);
        yield return new(Source, "PSMain", "EditorGizmo.hlsl", "ps_5_1", ShaderFlags.OptimizationLevel3);
    }
}
