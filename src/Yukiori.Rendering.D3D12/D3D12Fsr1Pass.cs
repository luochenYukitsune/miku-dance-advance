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

/// <summary>AMD FSR1 FP32 EASU and optional RCAS. All image/descriptor allocations retire with the recording fence.</summary>
internal sealed class D3D12Fsr1Pass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    internal sealed record Result(D3D12GpuTarget Easu, D3D12GpuTarget? Rcas)
    { internal D3D12GpuTarget Output => Rcas ?? Easu; }
    private (byte[] Vertex, byte[] Easu, byte[] Rcas)? shaders;

    internal Result Record(D3D12RecordingContext context, D3D12GpuTarget input, int width, int height, D3D12SpatialUpscalingOptions options)
    {
        if (input.Depth || input.Format is not (Format.R8G8B8A8_UNorm or Format.R16G16B16A16_Float) || !input.Initialized)
            throw new InvalidOperationException("FSR1 requires initialized RGBA8 or RGBA16F scene color.");
        var device = context.Device; var commands = context.Commands;
        var compiled = GetShaders();
        var root = cache.Get("fsr1:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                 new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel)],
                [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                { Filter = Filter.MinMagLinearMipPoint, AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp }]), RootSignatureVersion.Version10));
        var rtv = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 2));
        var srv = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 2, DescriptorHeapFlags.ShaderVisible));
        int rtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        int srvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, 2);
        D3D12GpuTarget Allocate(string name, int index, Format format)
        {
            // Each opaque full-target draw overwrites every texel of its pooled image.
            var resource = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(format, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget), ResourceStates.RenderTarget);
            var handle = rtv.GetCPUDescriptorHandleForHeapStart().Offset(index, rtvStride);
            device.CreateRenderTargetView(resource, null, handle);
            return runtime.Transients.Track(new(name, resource, handle, width, height, format, false));
        }
        Format outputFormat = input.Format == Format.R16G16B16A16_Float
            ? Format.R16G16B16A16_Float
            : Format.R8G8B8A8_UNorm;
        // Keep reconstructed samples at float precision between filters. Final output follows the input precision contract.
        var easu = Allocate("$fsr1-easu", 0, options.EnableRcas ? Format.R32G32B32A32_Float : outputFormat);
        var rcas = options.EnableRcas ? Allocate("$fsr1-rcas", 1, outputFormat) : null;
        device.CreateShaderResourceView(input.Resource, null, srv.GetCPUDescriptorHandleForHeapStart());
        if (rcas is not null) device.CreateShaderResourceView(easu.Resource, null, srv.GetCPUDescriptorHandleForHeapStart().Offset(1, srvStride));
        commands.UnsetRenderTargets(); context.Transition(input, ResourceStates.PixelShaderResource);
        commands.SetDescriptorHeaps(srv);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        bool preserveAlpha = input.Format == Format.R16G16B16A16_Float;
        Vector4[] constants = [new(input.Width, input.Height, width, height), new(options.RcasSharpness, preserveAlpha ? 1f : 0f, 0, 0)];
        ulong address = context.UploadConstants(MemoryMarshal.AsBytes(constants.AsSpan()));
        void Draw(string pass, D3D12GpuTarget target, int descriptor, byte[] pixel)
        {
            var pipeline = cache.Get($"fsr1:pso:{pass}:{target.Format}", () =>
            {
                var pso = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
                {
                    RootSignature = root, VertexShader = compiled.Vertex, PixelShader = pixel,
                    BlendState = BlendDescription.Opaque, SampleMask = uint.MaxValue,
                    RasterizerState = RasterizerDescription.CullNone, DepthStencilState = DepthStencilDescription.None,
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle, RenderTargetFormats = [target.Format], SampleDescription = new(1, 0)
                }); runtime.PipelineCreations++; return pso;
            });
            commands.OMSetRenderTargets(target.Handle);
            commands.SetGraphicsRootSignature(root); commands.SetPipelineState(pipeline);
            commands.SetGraphicsRootConstantBufferView(0, address);
            commands.SetGraphicsRootDescriptorTable(1, srv.GetGPUDescriptorHandleForHeapStart().Offset(descriptor, srvStride));
            commands.DrawInstanced(3, 1, 0, 0); target.Initialized = true; commands.UnsetRenderTargets();
        }
        Draw("easu", easu, 0, compiled.Easu);
        if (rcas is not null) { context.Transition(easu, ResourceStates.PixelShaderResource); Draw("rcas", rcas, 1, compiled.Rcas); }
        return new(easu, rcas);
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests()
    {
        string source = Prefix + Read("ffx_a.h") + Read("ffx_fsr1.h") + Entries;
        var flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        yield return new(source, "VSMain", "fsr1-wrapper.hlsl", "vs_5_1", flags);
        yield return new(source, "PSEasu", "fsr1-wrapper.hlsl", "ps_5_1", flags);
        yield return new(source, "PSRcas", "fsr1-wrapper.hlsl", "ps_5_1", flags);
    }

    private (byte[] Vertex, byte[] Easu, byte[] Rcas) GetShaders()
    {
        if (shaders is { } compiled) return compiled;
        string source = Prefix + Read("ffx_a.h") + Read("ffx_fsr1.h") + Entries;
        var flags = ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3;
        compiled = (D3D12FxcShaderCache.Compile(source, "VSMain", "fsr1-wrapper.hlsl", "vs_5_1", flags),
            D3D12FxcShaderCache.Compile(source, "PSEasu", "fsr1-wrapper.hlsl", "ps_5_1", flags),
            D3D12FxcShaderCache.Compile(source, "PSRcas", "fsr1-wrapper.hlsl", "ps_5_1", flags));
        shaders = compiled; runtime.ShaderCompilations += 3; return compiled;
    }
    private static string Read(string name)
    {
        using var stream = typeof(D3D12Fsr1Pass).Assembly.GetManifestResourceStream("Fsr1." + name)
            ?? throw new InvalidOperationException("Missing embedded FSR1 resource: " + name);
        using var reader = new StreamReader(stream);
        return $"#line 1 \"third_party/fsr1/{name}\"\n" + reader.ReadToEnd() + "\n";
    }
    private static readonly string Prefix = D3D12EmbeddedShaders.ReadWithLineDirective("Fsr1Prefix.hlsl") + "\n";
    private static readonly string Entries = D3D12EmbeddedShaders.ReadWithLineDirective("Fsr1Entries.hlsl");
}
