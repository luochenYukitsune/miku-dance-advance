// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>Built-in zero-external-dependency Native TAA pass reusing D3D12TemporalInputs
/// (depth, motion vectors, reactive mask) with 3x3 closest-depth velocity dilation,
/// 5-tap Catmull-Rom history reprojection, YCoCg variance clipping, and Karis-weighted blend.</summary>
internal sealed class D3D12NativeTaaPass(D3D12GpuRuntime runtime, D3D12GpuCache cache) : IDisposable
{
    internal sealed record Result(D3D12GpuTarget Output, bool EffectiveReset);

    private const int HistoryRingCount = D3D12SsaaGiMemoryBudget.MaximumInFlightFrames + 1;
    private readonly ID3D12Resource?[] historyRing = new ID3D12Resource?[HistoryRingCount];
    private readonly ResourceStates[] historyStates = new ResourceStates[HistoryRingCount];
    private int historyWidth, historyHeight;
    private int committedIndex, pendingIndex;
    private ulong lastSubmittedFence;
    private bool hasCommittedHistory, hasPendingCommit, pendingWasReset;
    private ID3D12Resource? zeroReactiveFallback;
    private (byte[] Vertex, byte[] Pixel)? shaders;
    private (byte[] Vertex, byte[] Pixel)? hdrShaders;
    private bool disposed;

    internal bool LastReset { get; private set; }

    internal Result Record(
        D3D12RecordingContext context,
        D3D12GpuTarget currentColor,
        D3D12TemporalInputs temporalInputs,
        Vector2 jitterPixels,
        bool resetHistory)
    {
        if (temporalInputs.Width != currentColor.Width || temporalInputs.Height != currentColor.Height)
            throw new InvalidOperationException("Native TAA requires render-resolution temporal inputs matching scene color.");
        return RecordCore(
            context,
            currentColor,
            temporalInputs.Depth,
            Format.R32_Float,
            temporalInputs.MotionVectors,
            temporalInputs.ReactiveMask,
            jitterPixels,
            resetHistory);
    }

    /// <summary>Linear FP16 HDR / unified GBuffer overload accepting arbitrary depth/velocity/reactive SRV resources
    /// (avoids redundant temporal geometry re-rasterization in Modern V2).</summary>
    internal Result RecordDirect(
        D3D12RecordingContext context,
        D3D12GpuTarget currentColor,
        ID3D12Resource depthResource,
        Format depthSrvFormat,
        ID3D12Resource motionVectorsResource,
        ID3D12Resource? reactiveMaskResource,
        Vector2 jitterPixels,
        bool resetHistory)
        => RecordCore(context, currentColor, depthResource, depthSrvFormat, motionVectorsResource, reactiveMaskResource, jitterPixels, resetHistory);

    private Result RecordCore(
        D3D12RecordingContext context,
        D3D12GpuTarget currentColor,
        ID3D12Resource depthResource,
        Format depthSrvFormat,
        ID3D12Resource motionVectorsResource,
        ID3D12Resource? reactiveMaskResource,
        Vector2 jitterPixels,
        bool resetHistory)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ReferenceEquals(context.Runtime, runtime) || !runtime.IsRecording)
            throw new InvalidOperationException("Native TAA requires an open recording frame on the owning runtime.");
        bool isLinearHdr = currentColor.Format == Format.R16G16B16A16_Float;
        if (currentColor.Depth || (!isLinearHdr && currentColor.Format != Format.R8G8B8A8_UNorm) || !currentColor.Initialized)
            throw new InvalidOperationException("Native TAA requires initialized RGBA8 or linear HDR RGBA16F scene color.");

        int width = currentColor.Width, height = currentColor.Height;
        var device = context.Device;
        var commands = context.Commands;

        bool sizeChanged = historyRing[0] is null || historyWidth != width || historyHeight != height;
        if (sizeChanged)
        {
            RetireHistoryRing();
            for (int i = 0; i < HistoryRingCount; i++)
            {
                historyRing[i] = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                    ResourceStates.PixelShaderResource);
                historyStates[i] = ResourceStates.PixelShaderResource;
            }
            historyWidth = width;
            historyHeight = height;
            committedIndex = 0;
            hasCommittedHistory = false;
        }

        bool effectiveReset = resetHistory || sizeChanged || !hasCommittedHistory;
        int readIdx = committedIndex;
        int writeIdx = (committedIndex + 1) % HistoryRingCount;
        var historyRead = historyRing[readIdx]!;
        var historyWrite = historyRing[writeIdx]!;

        var reactiveResource = reactiveMaskResource ?? GetZeroReactiveFallback(context);

        var compiled = isLinearHdr ? GetHdrShaders() : GetShaders();
        var root = cache.Get("native-taa:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                 new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 5, 0)), ShaderVisibility.Pixel)],
                [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                {
                    Filter = Filter.MinMagLinearMipPoint,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                }]),
            RootSignatureVersion.Version10));

        var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 2));
        var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 5, DescriptorHeapFlags.ShaderVisible));
        int rtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        int srvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, 5);

        Format outputFormat = isLinearHdr ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
        var outputResource = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Texture2D(outputFormat, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);
        var outputRtv = rtvHeap.GetCPUDescriptorHandleForHeapStart();
        var historyRtv = outputRtv;
        historyRtv.Offset(1, rtvStride);
        device.CreateRenderTargetView(outputResource, null, outputRtv);
        device.CreateRenderTargetView(historyWrite, null, historyRtv);
        var output = runtime.Transients.Track(new D3D12GpuTarget(isLinearHdr ? "$taa-hdr-output" : "$taa-output", outputResource, outputRtv, width, height, outputFormat, false));

        device.CreateShaderResourceView(currentColor.Resource, null, srvHeap.GetCPUDescriptorHandleForHeapStart());
        device.CreateShaderResourceView(historyRead, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(1, srvStride));
        var depthSrvDesc = new ShaderResourceViewDescription
        {
            Format = depthSrvFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };
        device.CreateShaderResourceView(depthResource, depthSrvDesc, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(2, srvStride));
        device.CreateShaderResourceView(motionVectorsResource, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(3, srvStride));
        device.CreateShaderResourceView(reactiveResource, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(4, srvStride));

        string psoKey = isLinearHdr ? "native-taa:pso:hdr16f" : "native-taa:pso";
        var pipeline = cache.Get(psoKey, () =>
        {
            var pso = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = compiled.Vertex,
                PixelShader = compiled.Pixel,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [outputFormat, Format.R16G16B16A16_Float],
                SampleDescription = new(1, 0),
            });
            runtime.PipelineCreations++;
            return pso;
        });

        var readStateBefore = historyStates[readIdx];
        var writeStateBefore = historyStates[writeIdx];
        runtime.OnAbort(() =>
        {
            historyStates[readIdx] = readStateBefore;
            historyStates[writeIdx] = writeStateBefore;
        });

        commands.UnsetRenderTargets();
        context.Transition(currentColor, ResourceStates.PixelShaderResource);
        TransitionHistory(commands, readIdx, ResourceStates.PixelShaderResource);
        TransitionHistory(commands, writeIdx, ResourceStates.RenderTarget);

        Vector4[] constants =
        [
            new(width, height, 1f / width, 1f / height),
            new(jitterPixels.X, jitterPixels.Y, effectiveReset ? 1f : 0f, 0.1f),
        ];
        ulong cbAddress = context.UploadConstants(MemoryMarshal.AsBytes(constants.AsSpan()));

        commands.SetDescriptorHeaps(srvHeap);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.OMSetRenderTargets([outputRtv, historyRtv]);
        commands.SetGraphicsRootSignature(root);
        commands.SetPipelineState(pipeline);
        commands.SetGraphicsRootConstantBufferView(0, cbAddress);
        commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());
        commands.DrawInstanced(3, 1, 0, 0);
        output.Initialized = true;
        commands.UnsetRenderTargets();
        TransitionHistory(commands, writeIdx, ResourceStates.PixelShaderResource);

        pendingIndex = writeIdx;
        hasPendingCommit = true;
        pendingWasReset = effectiveReset;
        LastReset = effectiveReset;
        return new(output, effectiveReset);
    }

    internal void CommitHistory(ulong submittedFence)
    {
        if (!hasPendingCommit) return;
        committedIndex = pendingIndex;
        lastSubmittedFence = Math.Max(lastSubmittedFence, submittedFence);
        hasCommittedHistory = true;
        hasPendingCommit = false;
    }

    internal void AbortPending()
    {
        hasPendingCommit = false;
        if (pendingWasReset) hasCommittedHistory = false;
    }

    internal void InvalidateHistory()
    {
        hasCommittedHistory = false;
        hasPendingCommit = false;
    }

    private void TransitionHistory(ID3D12GraphicsCommandList commands, int index, ResourceStates targetState)
    {
        if (historyStates[index] == targetState) return;
        commands.ResourceBarrierTransition(historyRing[index]!, historyStates[index], targetState);
        historyStates[index] = targetState;
    }

    private void RetireHistoryRing()
    {
        ulong fence = lastSubmittedFence;
        for (int i = 0; i < HistoryRingCount; i++)
        {
            if (historyRing[i] is { } existing)
            {
                runtime.RetireAfterFence(existing, fence);
                historyRing[i] = null;
                historyStates[i] = ResourceStates.Common;
            }
        }
    }

    private ID3D12Resource GetZeroReactiveFallback(D3D12RecordingContext context)
    {
        if (zeroReactiveFallback is not null) return zeroReactiveFallback;
        var device = context.Device;
        var desc = ResourceDescription.Texture2D(Format.R8_UNorm, 1, 1, mipLevels: 1);
        var resource = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest);
        try
        {
            var footprint = new PlacedSubresourceFootPrint[1];
            device.GetCopyableFootprints(desc, 0, 1, 0, footprint, new int[1], new ulong[1], out ulong bytes);
            var staging = context.Own(device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(bytes), ResourceStates.GenericRead));
            var mapped = staging.Map<byte>(0, checked((int)bytes));
            try { mapped.Clear(); }
            finally { staging.Unmap(0); }
            context.Commands.CopyTextureRegion(new TextureCopyLocation(resource, 0), 0, 0, 0, new TextureCopyLocation(staging, footprint[0]));
            context.Commands.ResourceBarrierTransition(resource, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            runtime.TextureUploads++;
            zeroReactiveFallback = resource;
            runtime.OnAbort(() =>
            {
                if (ReferenceEquals(zeroReactiveFallback, resource))
                {
                    zeroReactiveFallback = null;
                    resource.Dispose();
                }
            });
            return resource;
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests()
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        yield return new(Source, "VSMain", "native-taa.hlsl", "vs_5_1", flags);
        yield return new(Source, "PSTaa", "native-taa.hlsl", "ps_5_1", flags);
        yield return new(HdrSource, "VSMain", "native-taa-hdr.hlsl", "vs_5_1", flags);
        yield return new(HdrSource, "PSTaaHdr", "native-taa-hdr.hlsl", "ps_5_1", flags);
    }

    private (byte[] Vertex, byte[] Pixel) GetShaders()
    {
        if (shaders is { } compiled) return compiled;
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        compiled = (
            D3D12FxcShaderCache.Compile(Source, "VSMain", "native-taa.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSTaa", "native-taa.hlsl", "ps_5_1", flags));
        shaders = compiled;
        runtime.ShaderCompilations += 2;
        return compiled;
    }

    private (byte[] Vertex, byte[] Pixel) GetHdrShaders()
    {
        if (hdrShaders is { } compiled) return compiled;
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        compiled = (
            D3D12FxcShaderCache.Compile(HdrSource, "VSMain", "native-taa-hdr.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(HdrSource, "PSTaaHdr", "native-taa-hdr.hlsl", "ps_5_1", flags));
        hdrShaders = compiled;
        runtime.ShaderCompilations += 2;
        return compiled;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (int i = 0; i < HistoryRingCount; i++)
        {
            historyRing[i]?.Dispose();
            historyRing[i] = null;
        }
        zeroReactiveFallback?.Dispose();
        zeroReactiveFallback = null;
    }

    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("NativeTaa.hlsl");
    internal static readonly string HdrSource = ModernV2.ModernV2ShaderLibrary.ReadEmbedded("NativeTaaHdr.hlsl");
}
