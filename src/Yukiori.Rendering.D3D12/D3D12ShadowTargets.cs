// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>Shadow attachments return to PSR/DepthWrite at submission boundaries.</summary>
internal sealed class D3D12ShadowTargets:IDisposable
{
    internal ID3D12Resource Color {get;}
    internal ID3D12Resource Depth {get;}
    internal CpuDescriptorHandle Rtv {get;}
    internal CpuDescriptorHandle Dsv {get;}
    private readonly ID3D12DescriptorHeap rtvHeap,dsvHeap;

    private D3D12ShadowTargets(ID3D12Device device,int width,int height,Format depthFormat)
    {
        ID3D12Resource? color=null,depth=null;ID3D12DescriptorHeap? rtv=null,dsv=null;
        try
        {
            color=device.CreateCommittedResource(HeapType.Default,
                ResourceDescription.Texture2D(Format.R32_Float,(uint)width,(uint)height,mipLevels:1,flags:ResourceFlags.AllowRenderTarget),ResourceStates.PixelShaderResource);
            depth=device.CreateCommittedResource(HeapType.Default,
                ResourceDescription.Texture2D(depthFormat,(uint)width,(uint)height,mipLevels:1,flags:ResourceFlags.AllowDepthStencil),ResourceStates.DepthWrite);
            rtv=device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView,1));
            dsv=device.CreateDescriptorHeap(new(DescriptorHeapType.DepthStencilView,1));
            Rtv=rtv.GetCPUDescriptorHandleForHeapStart();Dsv=dsv.GetCPUDescriptorHandleForHeapStart();
            device.CreateRenderTargetView(color,null,Rtv);device.CreateDepthStencilView(depth,null,Dsv);
            Color=color;Depth=depth;rtvHeap=rtv;dsvHeap=dsv;
        }
        catch{dsv?.Dispose();rtv?.Dispose();depth?.Dispose();color?.Dispose();throw;}
    }

    internal static D3D12ShadowTargets GetNativeAtlas(D3D12RecordingContext context, D3D12GpuCache cache, int width, int height)
    {
        // All atlas writes and samples are ordered on the runtime's single direct queue. Each
        // frame leases the atlas through its fence, including across a subsequent resize.
        const string stream = "original-native-shadow";
        var identity = (width, height);
        cache.RemoveReplaceable(stream, identity);
        return cache.GetReplaceable(stream, identity, () =>
        {
            var budget = D3D12SsaaGiMemoryBudget.Query(context.Runtime);
            if (budget.FromDxgi)
            {
                var color = ResourceDescription.Texture2D(Format.R32_Float, (uint)width, (uint)height,
                    mipLevels: 1, flags: ResourceFlags.AllowRenderTarget);
                var depth = ResourceDescription.Texture2D(Format.D32_Float, (uint)width, (uint)height,
                    mipLevels: 1, flags: ResourceFlags.AllowDepthStencil);
                ulong bytes = context.Device.GetResourceAllocationInfo(0, [color, depth]).SizeInBytes;
                RequireNativeAtlasBudget(bytes, budget);
            }
            return new D3D12ShadowTargets(context.Device, width, height, Format.D32_Float);
        });
    }

    internal static void RequireNativeAtlasBudget(ulong bytes, D3D12SsaaGiMemoryBudget.Budget budget)
    {
        if (bytes is 0 or ulong.MaxValue)
            throw new NotSupportedException("The device could not size the native shadow atlas.");
        ulong available = budget.BudgetBytes - Math.Min(budget.CurrentUsageBytes, budget.BudgetBytes);
        if (bytes > available) throw new D3D12ShadowAtlasMemoryException(bytes, available);
    }

    internal static D3D12ShadowTargets Get(D3D12RecordingContext context,D3D12GpuCache cache,string stream,int width,int height,Format depthFormat)
    {
        // Begin waits this slot's fence before any recording. Fixed stream names keep resize history bounded;
        // GetReplaceable leases both replaced and current attachments through their actual reader's fence.
        object identity=(width,height,depthFormat);
        // Other slots may still own larger images after a shrink. Release those owners immediately;
        // their submitted work remains protected by its own leases, even if no further frame arrives.
        ReleaseSlots(cache,stream,identity);
        return cache.GetReplaceable(stream+":"+context.Runtime.SlotIndex,identity,()=>new D3D12ShadowTargets(context.Device,width,height,depthFormat));
    }

    internal static void ReleaseInactive(D3D12GpuCache cache,Yukiori.Core.OriginalFrameScene frame)
    {
        bool scene=!frame.Surface.Snapshot.IsEmpty&&frame.Options is not null;
        if(!scene||frame.Options?.SelfShadow is not {Generate:true})ReleaseSlots(cache,"original-primary-shadow");
        if(!scene||frame.Lighting?.EffectiveLights.Any(light=>light.Enabled&&light.Intensity>0
            &&light.Color!=System.Numerics.Vector3.Zero&&light.CastShadows)!=true)cache.RemoveReplaceable("original-native-shadow");
    }

    internal static void ReleaseSlots(D3D12GpuCache cache,string stream,object? keepIdentity=null)
    {
        for(int slot=0;slot<D3D12SsaaGiMemoryBudget.MaximumInFlightFrames;slot++)
            cache.RemoveReplaceable(stream+":"+slot,keepIdentity);
    }

    /// <summary>Null clears everything; otherwise only the listed rectangles (possibly none) are cleared.</summary>
    internal void Begin(D3D12RecordingContext context,RawRect[]? clear=null)
    {
        context.Commands.ResourceBarrierTransition(Color,ResourceStates.PixelShaderResource,ResourceStates.RenderTarget);
        context.Commands.OMSetRenderTargets(Rtv,Dsv);
        if(clear is null)
        {
            context.Commands.ClearRenderTargetView(Rtv,new Color4(1f,1f,1f,1f));
            context.Commands.ClearDepthStencilView(Dsv,ClearFlags.Depth,1,0);
        }
        else if(clear.Length>0)
        {
            context.Commands.ClearRenderTargetView(Rtv,new Color4(1f,1f,1f,1f),clear);
            context.Commands.ClearDepthStencilView(Dsv,ClearFlags.Depth,1,0,clear);
        }
    }
    internal void End(D3D12RecordingContext context)
    {
        context.Commands.UnsetRenderTargets();
        context.Commands.ResourceBarrierTransition(Color,ResourceStates.RenderTarget,ResourceStates.PixelShaderResource);
    }

    // Shared immutable fallback is initialized once. Cache.Get removes a newly recorded initialization
    // on abort; a reused white texture receives no GPU writes and can be read by all three slots.
    internal static ID3D12Resource White(D3D12RecordingContext context,D3D12GpuCache cache)
        =>cache.Get("original-shadow-white",()=>
        {
            var white=context.Device.CreateCommittedResource(HeapType.Default,
                ResourceDescription.Texture2D(Format.R32_Float,1,1,mipLevels:1,flags:ResourceFlags.AllowRenderTarget),ResourceStates.PixelShaderResource);
            try
            {
                var heap=context.Own(context.Device.CreateDescriptorHeap(new(DescriptorHeapType.RenderTargetView,1)));
                var rtv=heap.GetCPUDescriptorHandleForHeapStart();context.Device.CreateRenderTargetView(white,null,rtv);
                context.Commands.ResourceBarrierTransition(white,ResourceStates.PixelShaderResource,ResourceStates.RenderTarget);
                context.Commands.ClearRenderTargetView(rtv,new Color4(1f,1f,1f,1f));
                context.Commands.ResourceBarrierTransition(white,ResourceStates.RenderTarget,ResourceStates.PixelShaderResource);return white;
            }
            catch{white.Dispose();throw;}
        });

    public void Dispose(){dsvHeap.Dispose();rtvHeap.Dispose();Depth.Dispose();Color.Dispose();}
}
