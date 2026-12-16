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

/// <summary>High-quality resample pass for per-view RenderScale (0.5x–1.5x):
/// 4x4 Lanczos-2 downsampling (>1.0x) and neighborhood-clamped Catmull-Rom upsampling (<1.0x),
/// supporting both Linear FP16 HDR and sRGB RGBA8 with zero StaticSamplers.</summary>
internal sealed class D3D12RenderScalePass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private (byte[] Vertex, byte[] Pixel)? shaders;

    internal D3D12GpuTarget Record(D3D12RecordingContext context, D3D12GpuTarget input, int displayWidth, int displayHeight)
    {
        if (!ReferenceEquals(context.Runtime, runtime) || !runtime.IsRecording || !input.Initialized || input.Depth)
            throw new InvalidOperationException("RenderScale requires this runtime's recording frame and an initialized color target.");
        if (input.Width == displayWidth && input.Height == displayHeight)
            return input;

        var device = context.Device;
        var commands = context.Commands;
        var compiled = GetShaders();
        // Zero StaticSamplerDescription (uses integer Load) -> full ID3D12PipelineLibrary caching.
        var root = cache.Get("render-scale:root-v2", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                    new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
                ]), RootSignatureVersion.Version10));

        var resource = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Texture2D(input.Format, (uint)displayWidth, (uint)displayHeight, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);
        var rtv = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
        var srv = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible));
        device.CreateRenderTargetView(resource, null, rtv.GetCPUDescriptorHandleForHeapStart());
        device.CreateShaderResourceView(input.Resource, null, srv.GetCPUDescriptorHandleForHeapStart());
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, 1);

        var output = runtime.Transients.Track(new D3D12GpuTarget("$render-scale", resource, rtv.GetCPUDescriptorHandleForHeapStart(),
            displayWidth, displayHeight, input.Format, false));

        var pipeline = cache.Get($"render-scale:pso-v2:{input.Format}", () =>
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
                RenderTargetFormats = [input.Format],
                SampleDescription = new(1, 0)
            });
            runtime.PipelineCreations++;
            return pso;
        });

        bool isDownsample = input.Width > displayWidth || input.Height > displayHeight;
        bool isLinearHdr = input.Format == Format.R16G16B16A16_Float;
        Span<Vector4> constants =
        [
            new(input.Width, input.Height, 1f / input.Width, 1f / input.Height),
            new(displayWidth, displayHeight, 1f / displayWidth, 1f / displayHeight),
            new(isDownsample ? 1f : 0f, isLinearHdr ? 1f : 0f, (float)input.Width / displayWidth, (float)input.Height / displayHeight),
        ];

        commands.UnsetRenderTargets();
        context.Transition(input, ResourceStates.PixelShaderResource);
        commands.SetDescriptorHeaps(srv);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.RSSetViewport(0, 0, displayWidth, displayHeight, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, displayWidth, displayHeight));
        commands.SetGraphicsRootSignature(root);
        commands.SetPipelineState(pipeline);
        commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(MemoryMarshal.AsBytes(constants)));
        commands.SetGraphicsRootDescriptorTable(1, srv.GetGPUDescriptorHandleForHeapStart());
        commands.OMSetRenderTargets(output.Handle);
        commands.DrawInstanced(3, 1, 0, 0);
        commands.UnsetRenderTargets();
        output.Initialized = true;
        return output;
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests()
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        yield return new(FilterSource, "VSMain", "render-scale-filter.hlsl", "vs_5_1", flags);
        yield return new(FilterSource, "PSMain", "render-scale-filter.hlsl", "ps_5_1", flags);
    }

    private (byte[] Vertex, byte[] Pixel) GetShaders()
    {
        if (shaders is { } value) return value;
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        value = (D3D12FxcShaderCache.Compile(FilterSource, "VSMain", "render-scale-filter.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(FilterSource, "PSMain", "render-scale-filter.hlsl", "ps_5_1", flags));
        runtime.ShaderCompilations += 2;
        shaders = value;
        return value;
    }

    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("RenderScale.hlsl");
    internal static string FilterSource => ModernV2.ModernV2ShaderLibrary.ReadEmbedded("RenderScaleFilter.hlsl");
}
