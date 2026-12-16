// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>Single-pass FXAA 3.11 (PC Quality 29) post-antialiasing pass.
/// Supports both opaque RGBA8 and straight-alpha premultiplied RGBA16F targets.</summary>
internal sealed class D3D12FxaaPass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private (byte[] Vertex, byte[] Pixel)? opaqueShaders;
    private (byte[] Vertex, byte[] Pixel)? alphaShaders;

    internal D3D12GpuTarget Record(D3D12RecordingContext context, D3D12GpuTarget input, bool alphaCoverage = false)
    {
        if (!ReferenceEquals(context.Runtime, runtime) || !runtime.IsRecording)
            throw new InvalidOperationException("FXAA requires an open recording frame on the owning runtime.");
        if (input.Depth || input.Format is not (Format.R8G8B8A8_UNorm or Format.R16G16B16A16_Float) || !input.Initialized)
            throw new InvalidOperationException("FXAA requires initialized RGBA8 or RGBA16F frame color.");

        int width = input.Width, height = input.Height;
        var device = context.Device;
        var commands = context.Commands;
        var compiled = GetShaders(alphaCoverage);

        var root = cache.Get("fxaa:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                 new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel)],
                [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                {
                    Filter = Filter.MinMagLinearMipPoint,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                }]),
            RootSignatureVersion.Version10));

        var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
        var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible));
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, 1);

        var resource = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Texture2D(input.Format, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);
        var rtvHandle = rtvHeap.GetCPUDescriptorHandleForHeapStart();
        device.CreateRenderTargetView(resource, null, rtvHandle);
        device.CreateShaderResourceView(input.Resource, null, srvHeap.GetCPUDescriptorHandleForHeapStart());
        var output = runtime.Transients.Track(new D3D12GpuTarget("$fxaa-output", resource, rtvHandle, width, height, input.Format, false));

        string psoKey = $"fxaa:pso:{(alphaCoverage ? "alpha" : "opaque")}:{input.Format}";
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
                RenderTargetFormats = [input.Format],
                SampleDescription = new(1, 0),
            });
            runtime.PipelineCreations++;
            return pso;
        });

        ulong cbAddress = context.UploadConstants(new Vector4(1f / width, 1f / height, width, height));

        commands.UnsetRenderTargets();
        context.Transition(input, ResourceStates.PixelShaderResource);
        commands.SetDescriptorHeaps(srvHeap);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.OMSetRenderTargets(output.Handle);
        commands.SetGraphicsRootSignature(root);
        commands.SetPipelineState(pipeline);
        commands.SetGraphicsRootConstantBufferView(0, cbAddress);
        commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());
        commands.DrawInstanced(3, 1, 0, 0);
        output.Initialized = true;
        commands.UnsetRenderTargets();
        return output;
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests(bool alphaCoverage)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        string entry = alphaCoverage ? "PSFxaaAlpha" : "PSFxaa";
        yield return new(Source, "VSMain", "fxaa311.hlsl", "vs_5_1", flags);
        yield return new(Source, entry, "fxaa311.hlsl", "ps_5_1", flags);
    }

    private (byte[] Vertex, byte[] Pixel) GetShaders(bool alphaCoverage)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        if (alphaCoverage)
        {
            if (alphaShaders is { } existing) return existing;
            var created = (
                D3D12FxcShaderCache.Compile(Source, "VSMain", "fxaa311.hlsl", "vs_5_1", flags),
                D3D12FxcShaderCache.Compile(Source, "PSFxaaAlpha", "fxaa311.hlsl", "ps_5_1", flags));
            alphaShaders = created;
            runtime.ShaderCompilations += 2;
            return created;
        }
        if (opaqueShaders is { } compiled) return compiled;
        compiled = (
            D3D12FxcShaderCache.Compile(Source, "VSMain", "fxaa311.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(Source, "PSFxaa", "fxaa311.hlsl", "ps_5_1", flags));
        opaqueShaders = compiled;
        runtime.ShaderCompilations += 2;
        return compiled;
    }

    // FXAA 3.11 PC Quality (12-step tangent search, subpixel quality 0.75).
    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("Fxaa311.hlsl");
}
