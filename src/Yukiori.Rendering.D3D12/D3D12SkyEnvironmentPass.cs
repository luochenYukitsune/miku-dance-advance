// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Yukiori.Core;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>
/// Manages GPU upload/baking of opt-in sky/IBL environments (Equirectangular, Cubemap, Procedural)
/// and background sky rendering. Zero overhead and zero allocations when disabled.
/// </summary>
internal sealed class D3D12SkyEnvironmentPass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private const ShaderFlags CompileFlags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
    private const int EquirectBakeSize = 256;
    private const int ProceduralBakeSize = 128;
    private const int IrradianceSize = 32;
    private const int PrefilterSize = 128;
    private const int PrefilterMipLevels = 6;

    internal sealed record PreparedSky(
        D3D12SkyEnvironmentDescriptor Descriptor,
        ID3D12Resource RadianceCube,
        ID3D12Resource IrradianceCube,
        Format RadianceFormat,
        ID3D12Resource? PrefilteredSpecularCube)
    {
        internal int PrefilteredMipLevels => PrefilteredSpecularCube is null ? 0 : PrefilterMipLevels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SkyBackgroundConstants(
        Matrix4x4 InvViewProjection,
        Vector4 TintAndIntensity, // xyz=tint, w=intensity
        Vector4 RotationAndOrtho); // x=rotationRadians, y=isOrtho, z=0, w=0

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SkyBakeHostConstants(
        Vector4 FaceAndSize,        // x=faceIndex(0..5), y=size, z=roughness, w=source face size for prefilter mip 0
        Vector4 PrimaryLightDir,    // xyz=dir, w=0
        Vector4 PrimaryLightColor); // xyz=color, w=0

    private byte[]? sharedFullscreenVs;
    private byte[]? equirectBakePs;
    private byte[]? irradianceBakePs;
    private byte[]? prefilterBakePs;
    private byte[]? backgroundPs;
    private readonly Dictionary<string, byte[]> proceduralShaders = new(StringComparer.Ordinal);

    private static ResourceDescription PrefilterDescription() =>
        ResourceDescription.Texture2D(Format.R16G16B16A16_Float, PrefilterSize, PrefilterSize,
            arraySize: 6, mipLevels: PrefilterMipLevels, flags: ResourceFlags.AllowRenderTarget);

    internal static ulong Measure(D3D12GpuRuntime runtime, D3D12SkyEnvironmentDescriptor? sky, bool needsSpecular)
    {
        if (sky is null || !sky.IsActive)
            return 0;

        ulong radDesc = sky.SourceKind switch
        {
            D3D12SkyEnvironmentSourceKind.Equirectangular => Allocation(runtime,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, EquirectBakeSize, EquirectBakeSize, arraySize: 6, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget)),
            D3D12SkyEnvironmentSourceKind.Procedural => Allocation(runtime,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, ProceduralBakeSize, ProceduralBakeSize, arraySize: 6, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget)),
            D3D12SkyEnvironmentSourceKind.Cubemap => Allocation(runtime,
                ResourceDescription.Texture2D(Format.R16G16B16A16_Float, (uint)(sky.CubemapFaces?[0].Width ?? 64), (uint)(sky.CubemapFaces?[0].Height ?? 64), arraySize: 6, mipLevels: 1)),
            _ => 0,
        };
        ulong irrDesc = Allocation(runtime,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, IrradianceSize, IrradianceSize, arraySize: 6, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget));
        ulong prefilterDesc = needsSpecular ? Allocation(runtime, PrefilterDescription()) : 0;
        return checked(radDesc + irrDesc + prefilterDesc);

        static ulong Allocation(D3D12GpuRuntime r, ResourceDescription desc)
        {
            ulong bytes = r.Device.GetResourceAllocationInfo(0, [desc]).SizeInBytes;
            return bytes is 0 or ulong.MaxValue ? 0 : bytes;
        }
    }

    internal PreparedSky? Prepare(D3D12RecordingContext context, OriginalFrameScene frame,
        D3D12SkyEnvironmentDescriptor? sky, bool needsSpecular)
    {
        if (sky is null || !sky.IsActive)
            return null;

        sky.Validate(frame.Materials.Count);
        string sourceHash = sky.ComputeSourceHash();

        ID3D12Resource? radianceCube;
        Format radianceFormat;

        if (sky.SourceKind == D3D12SkyEnvironmentSourceKind.Cubemap)
        {
            radianceCube = cache.PluginCubemapTexture(sky.CubemapFaces!);
            radianceFormat = radianceCube.Description.Format;
        }
        else
        {
            radianceFormat = Format.R16G16B16A16_Float;
            radianceCube = cache.GetReplaceable<ID3D12Resource>("sky:radiance-baked", sourceHash, _ =>
                (sky.SourceKind == D3D12SkyEnvironmentSourceKind.Equirectangular
                    ? BakeEquirectangular(context, sky.EquirectangularTexture!)
                    : BakeProcedural(context, sky))!);
        }

        var irradianceCube = cache.GetReplaceable<ID3D12Resource>("sky:irradiance", sourceHash, _ =>
            BakeIrradiance(context, radianceCube!, radianceFormat));
        // Physical PT samples the radiance cube directly. Only V2 surfaces need the GGX convolution.
        var specular = needsSpecular
            ? cache.GetReplaceable<ID3D12Resource>("sky:prefilter", sourceHash, _ =>
                BakePrefilteredSpecular(context, radianceCube!, radianceFormat))
            : null;

        return new PreparedSky(sky, radianceCube!, irradianceCube!, radianceFormat, specular);
    }

    internal void RecordBackground(
        D3D12RecordingContext context,
        D3D12GpuTarget target,
        OriginalFrameScene frame,
        PreparedSky sky)
    {
        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        var viewProj = camera.ViewProjection(target.Width, target.Height);
        if (!Matrix4x4.Invert(viewProj, out var invViewProj))
            return;

        var device = context.Device;
        var commands = context.Commands;
        var vs = GetFullscreenVs();
        var ps = backgroundPs ??= CompileBackgroundPs();

        var root = cache.Get("sky-background:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                    new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
                ],
                [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                {
                    Filter = Filter.MinMagMipLinear,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                }]),
            RootSignatureVersion.Version10));

        var pso = cache.Get($"sky-background:pso:{target.Format}:{target.SampleCount}", () =>
        {
            var created = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [target.Format],
                SampleDescription = new(target.SampleCount, 0),
            });
            runtime.PipelineCreations++;
            return created;
        });

        var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible));
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, 1);
        device.CreateShaderResourceView(sky.RadianceCube, new ShaderResourceViewDescription
        {
            Format = sky.RadianceFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.TextureCube,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            TextureCube = new TextureCubeShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        }, srvHeap.GetCPUDescriptorHandleForHeapStart());

        var cb = new SkyBackgroundConstants(
            invViewProj,
            new(sky.Descriptor.LinearAmbientTint, sky.Descriptor.Intensity),
            new(sky.Descriptor.RotationRadians, camera.VerticalFovDegrees is null ? 1f : 0f, 0f, 0f));

        context.Transition(target, ResourceStates.RenderTarget);
        commands.SetDescriptorHeaps(srvHeap);
        commands.OMSetRenderTargets(target.Handle);
        commands.RSSetViewport(0, 0, target.Width, target.Height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, target.Width, target.Height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.SetGraphicsRootSignature(root);
        commands.SetPipelineState(pso);
        commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(cb));
        commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());
        commands.DrawInstanced(3, 1, 0, 0);
        target.Initialized = true;
        commands.UnsetRenderTargets();
    }

    private ID3D12Resource BakeEquirectangular(D3D12RecordingContext context, D3D12PluginInlineTexture sourceTex)
    {
        var eqGpu = cache.PluginInlineTexture(sourceTex, D3D12PluginTextureEncoding.Linear, D3D12PluginTextureMipRule.FromSource);
        var cube = runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, EquirectBakeSize, EquirectBakeSize, arraySize: 6, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);

        try
        {
            var vs = GetFullscreenVs();
            var ps = equirectBakePs ??= CompileEquirectBakePs();
            var root = cache.Get("sky-bake-eq:root", () => runtime.CreateRootSignature(
                new RootSignatureDescription(RootSignatureFlags.None,
                    [
                        new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                        new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
                    ],
                    [new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
                    {
                        Filter = Filter.MinMagMipLinear,
                        AddressU = TextureAddressMode.Wrap,
                        AddressV = TextureAddressMode.Clamp,
                        AddressW = TextureAddressMode.Clamp,
                    }]),
                RootSignatureVersion.Version10));
            var pso = cache.Get("sky-bake-eq:pso", () =>
            {
                var created = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
                {
                    RootSignature = root,
                    VertexShader = vs,
                    PixelShader = ps,
                    BlendState = BlendDescription.Opaque,
                    SampleMask = uint.MaxValue,
                    RasterizerState = RasterizerDescription.CullNone,
                    DepthStencilState = DepthStencilDescription.None,
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    RenderTargetFormats = [Format.R16G16B16A16_Float],
                    SampleDescription = new(1, 0),
                });
                runtime.PipelineCreations++;
                return created;
            });

            var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible));
            context.Device.CreateShaderResourceView(eqGpu, new ShaderResourceViewDescription
            {
                Format = eqGpu.Description.Format,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = eqGpu.Description.MipLevels },
            }, srvHeap.GetCPUDescriptorHandleForHeapStart());

            var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 6));
            int rtvStride = context.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            var commands = context.Commands;
            commands.UnsetRenderTargets();
            commands.SetDescriptorHeaps(srvHeap);
            commands.RSSetViewport(0, 0, EquirectBakeSize, EquirectBakeSize, 0, 1);
            commands.RSSetScissorRect(new RawRect(0, 0, EquirectBakeSize, EquirectBakeSize));
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            commands.SetGraphicsRootSignature(root);
            commands.SetPipelineState(pso);
            commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());

            for (int face = 0; face < 6; face++)
            {
                var rtv = rtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(face, rtvStride);
                context.Device.CreateRenderTargetView(cube, new RenderTargetViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = RenderTargetViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayRenderTargetView { FirstArraySlice = face, ArraySize = 1, MipSlice = 0 },
                }, rtv);
                commands.OMSetRenderTargets(rtv);
                commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(new SkyBakeHostConstants(new(face, EquirectBakeSize, 0, 0), Vector4.Zero, Vector4.Zero)));
                commands.DrawInstanced(3, 1, 0, 0);
            }
            commands.UnsetRenderTargets();
            commands.ResourceBarrierTransition(cube, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            runtime.TextureUploads++;
            return cube;
        }
        catch
        {
            cube.Dispose();
            throw;
        }
    }

    private ID3D12Resource BakeProcedural(D3D12RecordingContext context, D3D12SkyEnvironmentDescriptor sky)
    {
        string shaderKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sky.ProceduralHlslSource!)));
        if (!proceduralShaders.TryGetValue(shaderKey, out var ps))
        {
            string source = ProceduralBakePreamble + "\n#line 1 \"PluginSky:ProceduralSky.hlsl\"\n" + sky.ProceduralHlslSource!.ReplaceLineEndings("\n") + "\n" + ProceduralBakeEntry;
            ps = D3D12FxcShaderCache.Compile(source, "PSBakeProceduralSky", "PluginProceduralSky.hlsl", "ps_5_1", CompileFlags);
            proceduralShaders.Add(shaderKey, ps);
            runtime.ShaderCompilations++;
        }

        var vs = GetFullscreenVs();
        var root = cache.Get("sky-bake-proc:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 2), ShaderVisibility.Pixel),
                ],
                [
                    StaticSampler(0, 2, Filter.MinMagMipLinear, TextureAddressMode.Wrap),
                    StaticSampler(1, 2, Filter.MinMagMipLinear, TextureAddressMode.Clamp),
                    StaticSampler(2, 2, Filter.MinMagMipPoint, TextureAddressMode.Wrap),
                    StaticSampler(3, 2, Filter.MinMagMipPoint, TextureAddressMode.Clamp),
                ]),
            RootSignatureVersion.Version10));

        var pso = cache.Get($"sky-bake-proc:pso:{shaderKey}", () =>
        {
            var created = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R16G16B16A16_Float],
                SampleDescription = new(1, 0),
            });
            runtime.PipelineCreations++;
            return created;
        });

        var cube = runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, ProceduralBakeSize, ProceduralBakeSize, arraySize: 6, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);

        try
        {
            ulong pluginCbvAddr;
            if (!sky.ConstantBufferData.IsEmpty)
            {
                int padded = (sky.ConstantBufferData.Length + 255) & ~255;
                Span<byte> staging = stackalloc byte[D3D12PluginResourceLimits.MaxConstantBufferBytes];
                var slice = staging[..padded];
                sky.ConstantBufferData.Span.CopyTo(slice);
                slice[sky.ConstantBufferData.Length..].Clear();
                pluginCbvAddr = context.UploadConstants(slice);
            }
            else
            {
                Span<byte> zero = stackalloc byte[256];
                zero.Clear();
                pluginCbvAddr = context.UploadConstants(zero);
            }

            var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 6));
            int rtvStride = context.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            var commands = context.Commands;
            commands.UnsetRenderTargets();
            commands.RSSetViewport(0, 0, ProceduralBakeSize, ProceduralBakeSize, 0, 1);
            commands.RSSetScissorRect(new RawRect(0, 0, ProceduralBakeSize, ProceduralBakeSize));
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            commands.SetGraphicsRootSignature(root);
            commands.SetPipelineState(pso);
            commands.SetGraphicsRootConstantBufferView(1, pluginCbvAddr);

            Vector3 lightDir = sky.PrimaryLightDirection.LengthSquared() > 1e-8f
                ? Vector3.Normalize(sky.PrimaryLightDirection)
                : Vector3.UnitY;

            for (int face = 0; face < 6; face++)
            {
                var rtv = rtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(face, rtvStride);
                context.Device.CreateRenderTargetView(cube, new RenderTargetViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = RenderTargetViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayRenderTargetView { FirstArraySlice = face, ArraySize = 1, MipSlice = 0 },
                }, rtv);
                commands.OMSetRenderTargets(rtv);
                commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(new SkyBakeHostConstants(
                    new(face, ProceduralBakeSize, 0, 0),
                    new(lightDir, 0),
                    new(sky.PrimaryLightColor, 0))));
                commands.DrawInstanced(3, 1, 0, 0);
            }
            commands.UnsetRenderTargets();
            commands.ResourceBarrierTransition(cube, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            runtime.TextureUploads++;
            return cube;
        }
        catch
        {
            cube.Dispose();
            throw;
        }
    }

    private void PrepareCubeBake(
        D3D12RecordingContext context, string keyPrefix, byte[] pixelShader, ID3D12Resource radianceCube, Format radianceFormat)
    {
        var vs = GetFullscreenVs();
        var root = cache.Get($"{keyPrefix}:root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
                [
                    new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
                    new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
                ],
                [StaticSampler(0, 0, Filter.MinMagMipLinear, TextureAddressMode.Clamp)]),
            RootSignatureVersion.Version10));
        var pso = cache.Get($"{keyPrefix}:pso", () =>
        {
            var created = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = vs,
                PixelShader = pixelShader,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R16G16B16A16_Float],
                SampleDescription = new(1, 0),
            });
            runtime.PipelineCreations++;
            return created;
        });

        var commands = context.Commands;
        commands.UnsetRenderTargets();
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.SetGraphicsRootSignature(root);
        commands.SetPipelineState(pso);
        BindCubeBakeSource(context, radianceCube, radianceFormat);
    }

    private void BindCubeBakeSource(D3D12RecordingContext context, ID3D12Resource radianceCube, Format radianceFormat)
    {
        var srvHeap = runtime.Transients.Heap(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible));
        context.Device.CreateShaderResourceView(radianceCube, new ShaderResourceViewDescription
        {
            Format = radianceFormat,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.TextureCube,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            TextureCube = new TextureCubeShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        }, srvHeap.GetCPUDescriptorHandleForHeapStart());

        context.Commands.SetDescriptorHeaps(srvHeap);
        context.Commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart());
    }

    private ID3D12Resource BakeIrradiance(D3D12RecordingContext context, ID3D12Resource radianceCube, Format radianceFormat)
    {
        var irrCube = runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Texture2D(Format.R16G16B16A16_Float, IrradianceSize, IrradianceSize, arraySize: 6, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);

        try
        {
            var ps = irradianceBakePs ??= CompileIrradianceBakePs();
            PrepareCubeBake(context, "sky-bake-irr", ps, radianceCube, radianceFormat);

            var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 6));
            int rtvStride = context.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            var commands = context.Commands;
            commands.RSSetViewport(0, 0, IrradianceSize, IrradianceSize, 0, 1);
            commands.RSSetScissorRect(new RawRect(0, 0, IrradianceSize, IrradianceSize));

            for (int face = 0; face < 6; face++)
            {
                var rtv = rtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(face, rtvStride);
                context.Device.CreateRenderTargetView(irrCube, new RenderTargetViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = RenderTargetViewDimension.Texture2DArray,
                    Texture2DArray = new Texture2DArrayRenderTargetView { FirstArraySlice = face, ArraySize = 1, MipSlice = 0 },
                }, rtv);
                commands.OMSetRenderTargets(rtv);
                commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(new SkyBakeHostConstants(new(face, IrradianceSize, 0, 0), Vector4.Zero, Vector4.Zero)));
                commands.DrawInstanced(3, 1, 0, 0);
            }
            commands.UnsetRenderTargets();
            commands.ResourceBarrierTransition(irrCube, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            return irrCube;
        }
        catch
        {
            irrCube.Dispose();
            throw;
        }
    }

    private ID3D12Resource BakePrefilteredSpecular(D3D12RecordingContext context, ID3D12Resource radianceCube, Format radianceFormat)
    {
        var prefilterCube = runtime.Device.CreateCommittedResource(
            HeapType.Default, PrefilterDescription(), ResourceStates.RenderTarget);

        try
        {
            var ps = prefilterBakePs ??= CompilePrefilterBakePs();
            PrepareCubeBake(context, "sky-bake-prefilter", ps, radianceCube, radianceFormat);

            var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, PrefilterMipLevels * 6));
            int rtvStride = context.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            var commands = context.Commands;
            ulong sourceSize = radianceCube.Description.Width;
            Span<ResourceBarrier> faceBarriers = stackalloc ResourceBarrier[6];

            for (int mip = 0; mip < PrefilterMipLevels; mip++)
            {
                int mipSize = Math.Max(1, PrefilterSize >> mip);
                float roughness = mip / (float)(PrefilterMipLevels - 1);
                commands.RSSetViewport(0, 0, mipSize, mipSize, 0, 1);
                commands.RSSetScissorRect(new RawRect(0, 0, mipSize, mipSize));

                for (int face = 0; face < 6; face++)
                {
                    var rtv = rtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(mip * 6 + face, rtvStride);
                    context.Device.CreateRenderTargetView(prefilterCube, new RenderTargetViewDescription
                    {
                        Format = Format.R16G16B16A16_Float,
                        ViewDimension = RenderTargetViewDimension.Texture2DArray,
                        Texture2DArray = new Texture2DArrayRenderTargetView { FirstArraySlice = face, ArraySize = 1, MipSlice = mip },
                    }, rtv);
                    commands.OMSetRenderTargets(rtv);
                    commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(new SkyBakeHostConstants(
                        new(face, mipSize, roughness, sourceSize), Vector4.Zero, Vector4.Zero)));
                    commands.DrawInstanced(3, 1, 0, 0);
                    faceBarriers[face] = ResourceBarrier.BarrierTransition(prefilterCube, ResourceStates.RenderTarget,
                        ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource, face * PrefilterMipLevels + mip);
                }
                commands.UnsetRenderTargets();
                commands.ResourceBarrier(faceBarriers);

                // GGX must integrate the same area-filtered signal as the mirror reflection.
                // The SRV exposes only mip 0, disjoint from the remaining render targets.
                if (mip == 0 && sourceSize > PrefilterSize)
                    BindCubeBakeSource(context, prefilterCube, Format.R16G16B16A16_Float);
            }
            return prefilterCube;
        }
        catch
        {
            prefilterCube.Dispose();
            throw;
        }
    }

    private static StaticSamplerDescription StaticSampler(int register, int space, Filter filter, TextureAddressMode mode)
        => new(ShaderVisibility.Pixel, register, space)
        {
            Filter = filter,
            AddressU = mode,
            AddressV = mode,
            AddressW = mode,
            MinLOD = 0f,
            MaxLOD = float.MaxValue,
        };

    private byte[] GetFullscreenVs()
    {
        if (sharedFullscreenVs is not null) return sharedFullscreenVs;
        sharedFullscreenVs = D3D12FxcShaderCache.Compile(FullscreenVsSource, "VSSky", "SkyFullscreen.hlsl", "vs_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        return sharedFullscreenVs;
    }

    private byte[] CompileEquirectBakePs()
    {
        var ps = D3D12FxcShaderCache.Compile(EquirectBakeSource, "PSBakeEquirect", "SkyBakeEquirect.hlsl", "ps_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        return ps;
    }

    private byte[] CompileIrradianceBakePs()
    {
        var ps = D3D12FxcShaderCache.Compile(IrradianceBakeSource, "PSBakeIrradiance", "SkyBakeIrradiance.hlsl", "ps_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        return ps;
    }

    private byte[] CompilePrefilterBakePs()
    {
        var ps = D3D12FxcShaderCache.Compile(PrefilterBakeSource, "PSBakePrefilter", "SkyBakePrefilter.hlsl", "ps_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        return ps;
    }

    private byte[] CompileBackgroundPs()
    {
        var ps = D3D12FxcShaderCache.Compile(BackgroundPsSource, "PSSkyBackground", "SkyBackground.hlsl", "ps_5_1", CompileFlags);
        runtime.ShaderCompilations++;
        return ps;
    }

    private static readonly string CubeDirectionHlsl = D3D12EmbeddedShaders.ReadWithLineDirective("SkyCubeDirection.hlsl");

    private static readonly string FullscreenVsSource = D3D12EmbeddedShaders.ReadWithLineDirective("SkyFullscreenVs.hlsl");

    private static readonly string EquirectBakeSource = CubeDirectionHlsl + "\n" + D3D12EmbeddedShaders.ReadWithLineDirective("SkyBakeEquirect.hlsl");

    private static readonly string ProceduralBakePreamble = CubeDirectionHlsl + "\n" + D3D12EmbeddedShaders.ReadWithLineDirective("SkyBakeProceduralPreamble.hlsl");

    private static readonly string ProceduralBakeEntry = D3D12EmbeddedShaders.ReadWithLineDirective("SkyBakeProceduralEntry.hlsl");

    private static readonly string IrradianceBakeSource = CubeDirectionHlsl + "\n" + D3D12EmbeddedShaders.ReadWithLineDirective("SkyBakeIrradiance.hlsl");

    private static readonly string PrefilterBakeSource = CubeDirectionHlsl + "\n" + D3D12EmbeddedShaders.ReadWithLineDirective("SkyBakePrefilter.hlsl");

    private static readonly string BackgroundPsSource = D3D12EmbeddedShaders.ReadWithLineDirective("SkyBackground.hlsl");
}
