// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Vortice.Direct3D12;

namespace Yukiori.Rendering.D3D12;

/// <summary>A single geometry-guided pass over incident RGB. Every resource belongs to the current frame fence.</summary>
internal sealed class D3D12RayGiDenoiser(D3D12GpuRuntime runtime) : IDisposable
{
    private ID3D12RootSignature? root;
    private ID3D12PipelineState? pipeline;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Constants(RayGiUInt4 dimensions,Vector4 viewPixel)
    {
        public readonly RayGiUInt4 Dimensions=dimensions;
        public readonly Vector4 ViewPixel=viewPixel;
    }

    internal static bool IsEnabled(RayGiOptions options)
        =>options.Enabled&&options.Strength>0&&options.Denoiser is RayGiDenoiser.Spatial or RayGiDenoiser.TemporalSpatial;

    // Double intermediates keep finite camera coordinates from overflowing the direction subtraction/length.
    internal static Vector4 CameraGuide(SceneCamera camera,int height)
    {
        double x=(double)camera.Target.X-camera.Eye.X,y=(double)camera.Target.Y-camera.Eye.Y,z=(double)camera.Target.Z-camera.Eye.Z;
        double length=Math.Sqrt(x*x+y*y+z*z),pixel=(double)camera.OrthographicHeight/height;
        if(height<=0||!double.IsFinite(length)||length<=0||!double.IsFinite(pixel)||pixel<=0||pixel>float.MaxValue)return default;
        var guide=new Vector4((float)(x/length),(float)(y/length),(float)(z/length),(float)pixel);
        return guide.W>0?guide:default;
    }

    /// <summary>Input and triangle table must be NonPixelShaderResource. Guides are contiguous position/normal SRVs
    /// in the already-bound heap. The returned separate buffer is ready for pixel composition.</summary>
    internal ID3D12Resource Record(D3D12RecordingContext context,ID3D12Resource input,ID3D12Resource triangles,
        Vortice.Direct3D12.GpuDescriptorHandle guides,int width,int height,int triangleCount,int materialCount,
        SceneCamera camera,DxcShaderCompiler compiler,D3D12GiWorkspaceResource? reusableOutput=null)
    {
        EnsurePipeline(compiler);
        var trackedOutput=reusableOutput??new D3D12GiWorkspaceResource(context.Own(runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Buffer(checked((ulong)width*(ulong)height*16),ResourceFlags.AllowUnorderedAccess),ResourceStates.UnorderedAccess)),ResourceStates.UnorderedAccess);
        trackedOutput.Transition(context,ResourceStates.UnorderedAccess);
        var output=trackedOutput.Resource;
        var commands=context.Commands;
        commands.SetComputeRootSignature(root!);commands.SetPipelineState(pipeline!);
        commands.SetComputeRootConstantBufferView(0,context.UploadConstants(new Constants(new((uint)width,(uint)height,(uint)triangleCount,(uint)materialCount),CameraGuide(camera,height))));
        commands.SetComputeRootShaderResourceView(1,triangles.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(2,input.GPUVirtualAddress);
        commands.SetComputeRootDescriptorTable(3,guides);
        commands.SetComputeRootUnorderedAccessView(4,output.GPUVirtualAddress);
        commands.Dispatch((width+7)/8,(height+7)/8,1);
        commands.ResourceBarrierUnorderedAccessView(output);
        trackedOutput.Transition(context,ResourceStates.PixelShaderResource);
        return output;
    }

    internal static DxcShaderWarmupRequest GetPrewarmRequest() => new(Source, "CSMain", "cs_6_0");

    private void EnsurePipeline(DxcShaderCompiler compiler)
    {
        if(pipeline is not null)return;
        var shader=compiler.CompileCompute(Source,"CSMain","cs_6_0");
        RootParameter[] parameters=[
            new(RootParameterType.ConstantBufferView,new RootDescriptor(0,0),ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView,new RootDescriptor(0,0),ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView,new RootDescriptor(1,0),ShaderVisibility.All),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView,2,2)),ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView,new RootDescriptor(0,0),ShaderVisibility.All)];
        var signature=runtime.CreateRootSignature(new RootSignatureDescription(RootSignatureFlags.None,parameters),RootSignatureVersion.Version10);
        try
        {
            var state=runtime.CreateComputePipelineState(new ComputePipelineStateDescription{RootSignature=signature,ComputeShader=shader.Dxil});
            root=signature;pipeline=state;runtime.ShaderCompilations++;runtime.PipelineCreations++;
        }
        catch{signature.Dispose();throw;}
    }

    public void Dispose(){pipeline?.Dispose();root?.Dispose();pipeline=null;root=null;}

    // Authored for the current geometry/incident signal contract. No upstream shader is copied.
    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("RayGiDenoiser.hlsl");
}
