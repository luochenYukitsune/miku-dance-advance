// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Numerics;
using Yukiori.Core;
using Vortice.Direct3D12;

namespace Yukiori.Rendering.D3D12;

/// <summary>Realtime preview GI acceleration pass: downsamples full-resolution G-buffer guides to
/// half resolution with representative valid surface points, and upsamples traced/filtered incident
/// radiance back to full resolution via depth- and normal-aware joint-bilateral filtering.</summary>
internal sealed class D3D12RayGiHalfResPass(D3D12GpuRuntime runtime) : IDisposable
{
    private ID3D12RootSignature? downsampleRoot, upsampleRoot;
    private ID3D12PipelineState? downsamplePipeline, upsamplePipeline;
    private int cachedSrvStride;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DownsampleConstants(RayGiUInt4 Dimensions);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct UpsampleConstants(RayGiUInt4 Dimensions, Vector4 ViewGuide, Vector4 CameraEyeOrtho);

    internal static (int Width, int Height) HalfDimensions(int width, int height)
        => ((width + 1) / 2, (height + 1) / 2);

    internal static (Vector4 ViewGuide, Vector4 CameraEyeOrtho) CameraGuides(SceneCamera camera, int fullHeight)
    {
        double dx = (double)camera.Target.X - camera.Eye.X;
        double dy = (double)camera.Target.Y - camera.Eye.Y;
        double dz = (double)camera.Target.Z - camera.Eye.Z;
        double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        double pixel = camera.VerticalFovDegrees is { } fov
            ? 2.0 * Math.Tan(fov * Math.PI / 360.0) / fullHeight
            : (double)camera.OrthographicHeight / fullHeight;
        var eyeOrtho = new Vector4(camera.Eye, camera.VerticalFovDegrees is null ? 0f : 1f);
        if (fullHeight <= 0 || !double.IsFinite(length) || length <= 0 || !double.IsFinite(pixel) || pixel <= 0 || pixel > float.MaxValue)
            return (default, eyeOrtho);
        var guide = new Vector4((float)(dx / length), (float)(dy / length), (float)(dz / length), (float)pixel);
        return (guide.W > 0 ? guide : default, eyeOrtho);
    }

    internal ID3D12DescriptorHeap CreateDescriptorHeap(D3D12GpuRuntime ownerRuntime,
        ID3D12Resource fullPosition, ID3D12Resource fullNormal,
        ID3D12Resource halfPosition, ID3D12Resource halfNormal, out int stride)
    {
        var device = ownerRuntime.Device;
        var heap = ownerRuntime.Transients.Heap(new(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            6, DescriptorHeapFlags.ShaderVisible));
        stride = GetSrvStride(device);
        WriteDescriptors(device, heap, stride, fullPosition, fullNormal, halfPosition, halfNormal);
        ownerRuntime.DescriptorHighWater = Math.Max(ownerRuntime.DescriptorHighWater, 6);
        return heap;
    }

    internal ID3D12DescriptorHeap AcquireHalfResDescriptorHeap(D3D12GpuRuntime ownerRuntime,
        D3D12RayGiWorkspace workspace, D3D12RayGiWorkspace.HalfResWorkspace halfWorkspace, out int stride)
    {
        if (!workspace.IsSlotReusable)
        {
            return CreateDescriptorHeap(ownerRuntime, workspace.Position.Resource, workspace.Normal.Resource,
                halfWorkspace.Position.Resource, halfWorkspace.Normal.Resource, out stride);
        }

        var device = ownerRuntime.Device;
        stride = GetSrvStride(device);
        ownerRuntime.DescriptorHighWater = Math.Max(ownerRuntime.DescriptorHighWater, 6);
        if (halfWorkspace.DescriptorHeap is { } cached)
            return cached;

        var heap = device.CreateDescriptorHeap(new(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            6, DescriptorHeapFlags.ShaderVisible));
        try
        {
            WriteDescriptors(device, heap, stride, workspace.Position.Resource, workspace.Normal.Resource,
                halfWorkspace.Position.Resource, halfWorkspace.Normal.Resource);
            halfWorkspace.AttachDescriptorHeap(heap);
            return heap;
        }
        catch
        {
            heap.Dispose();
            throw;
        }
    }

    private int GetSrvStride(ID3D12Device device)
    {
        if (ReferenceEquals(device, runtime.Device))
        {
            return cachedSrvStride != 0 ? cachedSrvStride : (cachedSrvStride = device.GetDescriptorHandleIncrementSize(
                DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView));
        }
        return device.GetDescriptorHandleIncrementSize(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
    }

    private static void WriteDescriptors(ID3D12Device device, ID3D12DescriptorHeap heap, int stride,
        ID3D12Resource fullPosition, ID3D12Resource fullNormal,
        ID3D12Resource halfPosition, ID3D12Resource halfNormal)
    {
        var cpuStart = heap.GetCPUDescriptorHandleForHeapStart();
        device.CreateShaderResourceView(fullPosition, null, CpuSlot(cpuStart, 0, stride));
        device.CreateShaderResourceView(fullNormal, null, CpuSlot(cpuStart, 1, stride));
        device.CreateShaderResourceView(halfPosition, null, CpuSlot(cpuStart, 2, stride));
        device.CreateShaderResourceView(halfNormal, null, CpuSlot(cpuStart, 3, stride));
        device.CreateUnorderedAccessView(halfPosition, null, null, CpuSlot(cpuStart, 4, stride));
        device.CreateUnorderedAccessView(halfNormal, null, null, CpuSlot(cpuStart, 5, stride));
    }

    internal void Downsample(D3D12RecordingContext context, ID3D12DescriptorHeap heap, int stride,
        D3D12GiWorkspaceResource fullPosition, D3D12GiWorkspaceResource fullNormal,
        D3D12RayGiWorkspace.HalfResWorkspace half, int fullWidth, int fullHeight,
        DxcShaderCompiler compiler)
    {
        EnsureDownsamplePipeline(compiler);
        var shaderRead = ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource;
        fullPosition.Transition(context, shaderRead);
        fullNormal.Transition(context, shaderRead);
        half.Position.Transition(context, ResourceStates.UnorderedAccess);
        half.Normal.Transition(context, ResourceStates.UnorderedAccess);

        var commands = context.Commands;
        var gpuStart = heap.GetGPUDescriptorHandleForHeapStart();
        commands.SetDescriptorHeaps(heap);
        commands.SetComputeRootSignature(downsampleRoot!);
        commands.SetPipelineState(downsamplePipeline!);
        commands.SetComputeRootConstantBufferView(0, context.UploadConstants(
            new DownsampleConstants(new((uint)fullWidth, (uint)fullHeight, (uint)half.Width, (uint)half.Height))));
        commands.SetComputeRootDescriptorTable(1, GpuSlot(gpuStart, 0, stride));
        commands.SetComputeRootDescriptorTable(2, GpuSlot(gpuStart, 4, stride));
        commands.Dispatch((half.Width + 7) / 8, (half.Height + 7) / 8, 1);

        commands.ResourceBarrierUnorderedAccessView(half.Position.Resource);
        commands.ResourceBarrierUnorderedAccessView(half.Normal.Resource);
        half.Position.Transition(context, shaderRead);
        half.Normal.Transition(context, shaderRead);
    }

    internal ID3D12Resource Upsample(D3D12RecordingContext context, ID3D12DescriptorHeap heap, int stride,
        D3D12GiWorkspaceResource halfSignal, D3D12GiWorkspaceResource fullOutput,
        SceneCamera camera, int fullWidth, int fullHeight, int halfWidth, int halfHeight,
        DxcShaderCompiler compiler)
    {
        EnsureUpsamplePipeline(compiler);
        halfSignal.Transition(context, ResourceStates.NonPixelShaderResource);
        fullOutput.Transition(context, ResourceStates.UnorderedAccess);

        var (viewGuide, cameraEyeOrtho) = CameraGuides(camera, fullHeight);
        var commands = context.Commands;
        var gpuStart = heap.GetGPUDescriptorHandleForHeapStart();
        commands.SetDescriptorHeaps(heap);
        commands.SetComputeRootSignature(upsampleRoot!);
        commands.SetPipelineState(upsamplePipeline!);
        commands.SetComputeRootConstantBufferView(0, context.UploadConstants(
            new UpsampleConstants(new((uint)fullWidth, (uint)fullHeight, (uint)halfWidth, (uint)halfHeight),
                viewGuide, cameraEyeOrtho)));
        commands.SetComputeRootDescriptorTable(1, GpuSlot(gpuStart, 0, stride));
        commands.SetComputeRootDescriptorTable(2, GpuSlot(gpuStart, 2, stride));
        commands.SetComputeRootShaderResourceView(3, halfSignal.Resource.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(4, fullOutput.Resource.GPUVirtualAddress);
        commands.Dispatch((fullWidth + 7) / 8, (fullHeight + 7) / 8, 1);

        commands.ResourceBarrierUnorderedAccessView(fullOutput.Resource);
        fullOutput.Transition(context, ResourceStates.PixelShaderResource);
        return fullOutput.Resource;
    }

    private static CpuDescriptorHandle CpuSlot(CpuDescriptorHandle start, int slot, int stride)
    {
        var handle = start;
        handle.Offset(slot, stride);
        return handle;
    }

    private static GpuDescriptorHandle GpuSlot(GpuDescriptorHandle start, int slot, int stride)
    {
        var handle = start;
        handle.Offset(slot, stride);
        return handle;
    }

    internal static IEnumerable<DxcShaderWarmupRequest> GetPrewarmRequests() =>
    [
        new(DownsampleSource, "DownsampleCS", "cs_6_0"),
        new(UpsampleSource, "UpsampleCS", "cs_6_0")
    ];

    private void EnsureDownsamplePipeline(DxcShaderCompiler compiler)
    {
        if (downsamplePipeline is not null) return;
        var shader = compiler.CompileCompute(DownsampleSource, "DownsampleCS", "cs_6_0");
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 0)), ShaderVisibility.All),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.UnorderedAccessView, 2, 0)), ShaderVisibility.All)
        ];
        var signature = runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None, parameters), RootSignatureVersion.Version10);
        try
        {
            var state = runtime.CreateComputePipelineState(
                new ComputePipelineStateDescription { RootSignature = signature, ComputeShader = shader.Dxil });
            downsampleRoot = signature;
            downsamplePipeline = state;
            runtime.ShaderCompilations++;
            runtime.PipelineCreations++;
        }
        catch
        {
            signature.Dispose();
            throw;
        }
    }

    private void EnsureUpsamplePipeline(DxcShaderCompiler compiler)
    {
        if (upsamplePipeline is not null) return;
        var shader = compiler.CompileCompute(UpsampleSource, "UpsampleCS", "cs_6_0");
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 0)), ShaderVisibility.All),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 2)), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(4, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All)
        ];
        var signature = runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None, parameters), RootSignatureVersion.Version10);
        try
        {
            var state = runtime.CreateComputePipelineState(
                new ComputePipelineStateDescription { RootSignature = signature, ComputeShader = shader.Dxil });
            upsampleRoot = signature;
            upsamplePipeline = state;
            runtime.ShaderCompilations++;
            runtime.PipelineCreations++;
        }
        catch
        {
            signature.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        downsamplePipeline?.Dispose();
        downsampleRoot?.Dispose();
        downsamplePipeline = null;
        downsampleRoot = null;
        upsamplePipeline?.Dispose();
        upsampleRoot?.Dispose();
        upsamplePipeline = null;
        upsampleRoot = null;
    }

    internal static string DownsampleSource => D3D12EmbeddedShaders.ReadWithLineDirective("RayGiHalfResDownsample.hlsl");

    internal static string UpsampleSource => D3D12EmbeddedShaders.ReadWithLineDirective("RayGiHalfResUpsample.hlsl");
}
