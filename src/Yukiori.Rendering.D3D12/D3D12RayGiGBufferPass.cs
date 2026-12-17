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

/// <summary>Standalone RayGI receiver G-Buffer pass writing world position+depth and world normal+triangleId
/// directly from <see cref="OriginalFrameScene"/> without V1 surface pipelines.</summary>
internal sealed class D3D12RayGiGBufferPass(D3D12GpuRuntime runtime, D3D12GpuCache cache) : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Constants(
        Matrix4x4 World,
        Matrix4x4 NormalWorld,
        Matrix4x4 ViewProjection,
        Matrix4x4 SphereRotation,
        Vector4 EgColor,
        Vector4 Options, // x=alphaCutoff, y=sphereMode, z=hasDiffuse, w=triangleBase
        Vector4 DiffuseMulFactor,
        Vector4 DiffuseAddFactor,
        Vector4 SphereMulFactor,
        Vector4 SphereAddFactor,
        Vector4 ToonAlphaScale, // x=toonAlpha, y=hasVertexColor, z=shadow cutoff flag, w=receiver coverage class (0 opaque, 1 alpha test, 2 translucent)
        Matrix4x4 ShadowViewProjection,
        Vector4 LightDirAndReceive); // xyz=lightDir (toward light), w=1 if receiveSelfShadow & shadowMap active

    private sealed record PipelineSet(
        ID3D12RootSignature Root,
        ID3D12PipelineState Back,
        ID3D12PipelineState Both,
        ID3D12PipelineState? ShadowCw = null,
        ID3D12PipelineState? ShadowCcw = null,
        ID3D12PipelineState? ShadowBoth = null);

    private readonly Dictionary<(OriginalTextureSampling Sampling, bool SubTexture, bool VertexColors, bool FrontCounterClockwise), PipelineSet> pipelines = [];
    private readonly Dictionary<(bool SubTexture, bool VertexColors), (byte[] Vertex, byte[] Pixel, byte[]? ShadowVertex, byte[]? ShadowPixel)> shaderCache = [];
    private bool disposed;

    internal int Record(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        int width,
        int height,
        ID3D12Resource vb,
        ID3D12Resource ib,
        ID3D12DescriptorHeap srvHeap,
        int srvStride,
        int slotBase,
        int targetShadowSrvSlot,
        CpuDescriptorHandle position,
        CpuDescriptorHandle normal,
        CpuDescriptorHandle depth)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var scene = frame.Surface.Snapshot;
        var style = frame.Surface;
        var options = frame.Options;
        var camera = options?.CameraOverride ?? scene.Camera;
        bool subTexture = OriginalStyleHelpers.HasSubTexture(frame);
        bool hasVertexColors = scene.VertexColors is { } vc && vc.Vertices.Length == scene.VertexCount;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);
        var pipe = GetPipeline(style.Profile.TextureSampling, subTexture, hasVertexColors, fcc);

        Matrix4x4.Invert(scene.World, out var inverse);
        var normalWorld = Matrix4x4.Transpose(inverse);
        var viewProj = camera.ViewProjection(width, height);
        var sphereRotation = options?.SphereRotationOverride ?? style.Profile.SphereRotation;
        Vector3 lightDir = Vector3.Normalize(scene.LightDirection);
        if (!float.IsFinite(lightDir.X) || lightDir.LengthSquared() < 1e-6f)
            lightDir = Vector3.Normalize(new Vector3(-0.3f, 0.7f, -1f));

        bool needsPrimaryShadow = false;
        if (subTexture)
        {
            for (int i = 0; i < scene.Materials.Count; i++)
            {
                var mat = scene.Materials[i];
                var binding = style.Materials[i];
                var flags = frame.Materials[i];
                if (!flags.SurfaceEnabled || mat.IndexCount == 0 || mat.DiffuseTexture < 0 || !flags.ReceiveSelfShadow)
                    continue;
                if (binding.SphereMode != OriginalSphereMode.SubTexture)
                    continue;
                float ta = binding.TextureFactors.Toon.Multiply.W + binding.TextureFactors.Toon.Add.W;
                if (!float.IsFinite(ta) || ta < 0.999f)
                {
                    needsPrimaryShadow = true;
                    break;
                }
            }
        }

        ID3D12Resource? vertexColorBuffer = hasVertexColors
            ? cache.BufferByIdentity("raygi-gbuffer-vertex-color", MemoryMarshal.AsBytes(scene.VertexColors!.Vertices), ResourceStates.VertexAndConstantBuffer, scene.VertexColors)
            : null;
        ID3D12Resource? additionalUvBuffer = subTexture
            ? cache.BufferByIdentity("raygi-gbuffer-additional-uv", MemoryMarshal.AsBytes((scene.AdditionalUvs ?? throw new ArgumentException("SubTexture requires UV1.")).Vertices), ResourceStates.VertexAndConstantBuffer, scene.AdditionalUvs)
            : null;

        var commands = context.Commands;
        Matrix4x4 shadowProj = Matrix4x4.Identity;
        int shadowSrvSlot = slotBase;
        bool hasShadowMap = false;
        if (needsPrimaryShadow)
        {
            bool hasCasters = false;
            for (int i = 0; i < scene.Materials.Count; i++)
            {
                var mat = scene.Materials[i];
                if (frame.Materials[i].CastSelfShadow && mat.IndexCount > 0 && mat.Diffuse.W != 0.98f)
                {
                    hasCasters = true;
                    break;
                }
            }
            if (hasCasters)
            {
                int shadowW, shadowH;
                if (options?.SelfShadow is { Generate: true } selfShadow
                    && PerCharacterShadowProjection.Finite(selfShadow.LightViewProjection))
                {
                    shadowProj = selfShadow.LightViewProjection;
                    shadowW = Math.Clamp(selfShadow.Width, 64, 2048);
                    shadowH = Math.Clamp(selfShadow.Height, 64, 2048);
                }
                else
                {
                    shadowProj = ModernDirectionalShadowProjection.Fit(scene);
                    shadowW = 512;
                    shadowH = 512;
                }
                bool shadowFcc = shadowProj.GetDeterminant() < 0f;

                var shadowTex = runtime.Transients.Resource(
                    context,
                    HeapType.Default,
                    ResourceDescription.Texture2D(Format.R32_Typeless, (uint)shadowW, (uint)shadowH, mipLevels: 1, flags: ResourceFlags.AllowDepthStencil),
                    ResourceStates.DepthWrite);
                var shadowDsvHeap = runtime.Transients.Heap(new DescriptorHeapDescription(DescriptorHeapType.DepthStencilView, 1));
                var shadowDsv = shadowDsvHeap.GetCPUDescriptorHandleForHeapStart();
                var shadowTarget = runtime.Transients.Track(new D3D12GpuTarget("RayGi.PrimaryShadow", shadowTex, shadowDsv,
                    shadowW, shadowH, Format.D32_Float, depth: true));
                runtime.Device.CreateDepthStencilView(shadowTex, new DepthStencilViewDescription
                {
                    Format = Format.D32_Float,
                    ViewDimension = DepthStencilViewDimension.Texture2D,
                }, shadowDsv);

                commands.UnsetRenderTargets();
                commands.OMSetRenderTargets(Array.Empty<CpuDescriptorHandle>(), shadowDsv);
                commands.ClearDepthStencilView(shadowDsv, ClearFlags.Depth, 1f, 0);
                commands.RSSetViewport(0, 0, shadowW, shadowH, 0, 1);
                commands.RSSetScissorRect(new RawRect(0, 0, shadowW, shadowH));
                commands.SetDescriptorHeaps(srvHeap);
                commands.SetGraphicsRootSignature(pipe.Root);
                commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                commands.IASetVertexBuffers(0, new VertexBufferView(vb.GPUVirtualAddress, checked(scene.VertexCount * 32), 32));
                if (additionalUvBuffer is not null)
                    commands.IASetVertexBuffers(1, new VertexBufferView(additionalUvBuffer.GPUVirtualAddress, checked(scene.VertexCount * 64), 64));
                if (vertexColorBuffer is not null)
                    commands.IASetVertexBuffers(2, new VertexBufferView(vertexColorBuffer.GPUVirtualAddress, checked(scene.VertexCount * 16), 16));
                commands.IASetIndexBuffer(new IndexBufferView(ib.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));
                commands.SetGraphicsRootDescriptorTable(3, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase, srvStride));

                for (int i = 0; i < scene.Materials.Count; i++)
                {
                    var mat = scene.Materials[i];
                    var binding = style.Materials[i];
                    var flags = frame.Materials[i];
                    if (!flags.CastSelfShadow || mat.IndexCount == 0 || mat.Diffuse.W == 0.98f)
                        continue;
                    var host = OriginalStyleMath.ResolveHostColors(mat, style.Profile, flags.UseSceneLighting);
                    float shadowToonAlpha = binding.SphereMode == OriginalSphereMode.SubTexture
                        ? binding.TextureFactors.Toon.Multiply.W + binding.TextureFactors.Toon.Add.W
                        : 1f;
                    var casterCb = new Constants(
                        scene.World,
                        normalWorld,
                        viewProj,
                        sphereRotation,
                        host.EgColor,
                        new Vector4(mat.AlphaCutoff, OriginalStyleHelpers.SurfaceMode(binding), mat.DiffuseTexture >= 0 && mat.DiffuseTexture < scene.Textures.Count ? 1f : 0f, mat.StartIndex / 3),
                        binding.TextureFactors.Diffuse.Multiply,
                        binding.TextureFactors.Diffuse.Add,
                        binding.TextureFactors.Sphere.Multiply,
                        binding.TextureFactors.Sphere.Add,
                        new Vector4(shadowToonAlpha, (mat.UseVertexColor && hasVertexColors) ? 1f : 0f, mat.AlphaCutoff > 0.01f ? 1f : 0f, 0f),
                        shadowProj,
                        new Vector4(lightDir, 0f));
                    commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(casterCb));
                    commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (mat.DiffuseTexture < 0 ? 0 : mat.DiffuseTexture + 2), srvStride));
                    commands.SetGraphicsRootDescriptorTable(2, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (binding.SphereTexture < 0 ? 1 : binding.SphereTexture + 2), srvStride));
                    commands.SetPipelineState(flags.ShadowDoubleSided ? pipe.ShadowBoth! : (shadowFcc ? pipe.ShadowCcw! : pipe.ShadowCw!));
                    commands.DrawIndexedInstanced(mat.IndexCount, 1, mat.StartIndex, 0, 0);
                }

                commands.UnsetRenderTargets();
                context.Transition(shadowTarget, ResourceStates.PixelShaderResource);
                shadowSrvSlot = targetShadowSrvSlot;
                runtime.Device.CreateShaderResourceView(shadowTex, new ShaderResourceViewDescription
                {
                    Format = Format.R32_Float,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
                }, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(shadowSrvSlot, srvStride));
                hasShadowMap = true;
            }
        }

        commands.UnsetRenderTargets();
        commands.OMSetRenderTargets([position, normal], depth);
        commands.ClearRenderTargetView(position, new Color4(0f, 0f, 0f, 0f));
        commands.ClearRenderTargetView(normal, new Color4(0f, 0f, 0f, 0f));
        commands.ClearDepthStencilView(depth, ClearFlags.Depth, 1f, 0);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.SetDescriptorHeaps(srvHeap);
        commands.SetGraphicsRootSignature(pipe.Root);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.IASetVertexBuffers(0, new VertexBufferView(vb.GPUVirtualAddress, checked(scene.VertexCount * 32), 32));
        if (additionalUvBuffer is not null)
            commands.IASetVertexBuffers(1, new VertexBufferView(additionalUvBuffer.GPUVirtualAddress, checked(scene.VertexCount * 64), 64));
        if (vertexColorBuffer is not null)
            commands.IASetVertexBuffers(2, new VertexBufferView(vertexColorBuffer.GPUVirtualAddress, checked(scene.VertexCount * 16), 16));
        commands.IASetIndexBuffer(new IndexBufferView(ib.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));

        int draws = 0;
        foreach (int i in SurfaceDrawOrderPlanner.Plan(frame))
        {
            var material = scene.Materials[i];
            var binding = style.Materials[i];
            var flags = frame.Materials[i];
            if (!flags.SurfaceEnabled || material.IndexCount == 0) continue;
            var host = OriginalStyleMath.ResolveHostColors(material, style.Profile, flags.UseSceneLighting);
            var coverage = OriginalStyleHelpers.ClassifyMaterialSurface(frame, i, flags.SemanticRole);
            float coverageClass = coverage.IsTranslucent ? 2f : coverage.IsAlphaTest ? 1f : 0f;
            commands.SetPipelineState(binding.DoubleSided || (flags.CullTransparentSurface && host.EgColor.W < 1f) ? pipe.Both : pipe.Back);

            float toonAlpha = binding.SphereMode == OriginalSphereMode.SubTexture
                ? binding.TextureFactors.Toon.Multiply.W + binding.TextureFactors.Toon.Add.W
                : 1f;
            var cb = new Constants(
                scene.World,
                normalWorld,
                viewProj,
                sphereRotation,
                host.EgColor,
                new Vector4(material.AlphaCutoff, OriginalStyleHelpers.SurfaceMode(binding), material.DiffuseTexture >= 0 && material.DiffuseTexture < scene.Textures.Count ? 1f : 0f, material.StartIndex / 3),
                binding.TextureFactors.Diffuse.Multiply,
                binding.TextureFactors.Diffuse.Add,
                binding.TextureFactors.Sphere.Multiply,
                binding.TextureFactors.Sphere.Add,
                new Vector4(toonAlpha, (material.UseVertexColor && hasVertexColors) ? 1f : 0f, 0f, coverageClass),
                shadowProj,
                new Vector4(lightDir, flags.ReceiveSelfShadow && hasShadowMap ? 1f : 0f));
            commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(cb));
            commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (material.DiffuseTexture < 0 ? 0 : material.DiffuseTexture + 2), srvStride));
            commands.SetGraphicsRootDescriptorTable(2, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (binding.SphereTexture < 0 ? 1 : binding.SphereTexture + 2), srvStride));
            commands.SetGraphicsRootDescriptorTable(3, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(shadowSrvSlot, srvStride));
            commands.DrawIndexedInstanced(material.IndexCount, 1, material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    private PipelineSet GetPipeline(OriginalTextureSampling sampling, bool subTexture, bool vertexColors, bool fcc)
    {
        var key = (sampling, subTexture, vertexColors, fcc);
        if (pipelines.TryGetValue(key, out var cached)) return cached;

        var shader = GetShaders(subTexture, vertexColors, out var shadowVs, out var shadowPs);
        bool linear = sampling is OriginalTextureSampling.LinearClamp or OriginalTextureSampling.LinearWrap;
        bool wrap = sampling is OriginalTextureSampling.LinearWrap or OriginalTextureSampling.PointWrap;
        var sampler = new StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0)
        {
            Filter = linear ? Filter.MinMagMipLinear : Filter.MinMagMipPoint,
            AddressU = wrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
            AddressV = wrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
            AddressW = wrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
        };
        var shadowSampler = new StaticSamplerDescription(ShaderVisibility.Pixel, 1, 0)
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
        };

        var root = runtime.CreateRootSignature(new RootSignatureDescription(
            RootSignatureFlags.AllowInputAssemblerInputLayout,
            [
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 1)), ShaderVisibility.Pixel),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 2)), ShaderVisibility.Pixel),
            ],
            [sampler, shadowSampler]), RootSignatureVersion.Version10);

        ID3D12PipelineState? both = null;
        ID3D12PipelineState? back = null;
        ID3D12PipelineState? shadowCw = null;
        ID3D12PipelineState? shadowCcw = null;
        ID3D12PipelineState? shadowBoth = null;
        try
        {
            var layoutList = new List<InputElementDescription>(5)
            {
                new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
            };
            if (subTexture)
                layoutList.Add(new("TEXCOORD", 1, Format.R32G32B32A32_Float, 0, 1));
            if (vertexColors)
                layoutList.Add(new("COLOR", 0, Format.R32G32B32A32_Float, 0, 2));
            InputElementDescription[] layout = [.. layoutList];

            ID3D12PipelineState Create(RasterizerDescription raster)
            {
                runtime.PipelineCreations++;
                return runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
                {
                    RootSignature = root,
                    VertexShader = shader.Vertex,
                    PixelShader = shader.Pixel,
                    InputLayout = new InputLayoutDescription(layout),
                    BlendState = BlendDescription.Opaque,
                    SampleMask = uint.MaxValue,
                    RasterizerState = raster,
                    DepthStencilState = DepthStencilDescription.Default with { DepthFunc = ComparisonFunction.LessEqual },
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    RenderTargetFormats = [Format.R32G32B32A32_Float, Format.R32G32B32A32_Float],
                    DepthStencilFormat = Format.D32_Float,
                    SampleDescription = new(1, 0),
                });
            }

            ID3D12PipelineState CreateShadow(RasterizerDescription raster)
            {
                runtime.PipelineCreations++;
                return runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
                {
                    RootSignature = root,
                    VertexShader = shadowVs!,
                    PixelShader = shadowPs!,
                    InputLayout = new InputLayoutDescription(layout),
                    BlendState = BlendDescription.Opaque,
                    SampleMask = uint.MaxValue,
                    RasterizerState = raster,
                    DepthStencilState = DepthStencilDescription.Default with { DepthFunc = ComparisonFunction.LessEqual },
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    RenderTargetFormats = [],
                    DepthStencilFormat = Format.D32_Float,
                    SampleDescription = new(1, 0),
                });
            }

            both = Create(RasterizerDescription.CullNone);
            var backRaster = RasterizerDescription.CullNone;
            backRaster.CullMode = CullMode.Back;
            backRaster.FrontCounterClockwise = fcc;
            back = Create(backRaster);
            if (shadowVs is not null)
            {
                shadowBoth = CreateShadow(RasterizerDescription.CullNone);
                var sCw = RasterizerDescription.CullNone;
                sCw.CullMode = CullMode.Back;
                sCw.FrontCounterClockwise = false;
                shadowCw = CreateShadow(sCw);
                var sCcw = RasterizerDescription.CullNone;
                sCcw.CullMode = CullMode.Back;
                sCcw.FrontCounterClockwise = true;
                shadowCcw = CreateShadow(sCcw);
            }
            var set = new PipelineSet(root, back, both, shadowCw, shadowCcw, shadowBoth);
            pipelines.Add(key, set);
            return set;
        }
        catch
        {
            shadowBoth?.Dispose();
            shadowCcw?.Dispose();
            shadowCw?.Dispose();
            back?.Dispose();
            both?.Dispose();
            root.Dispose();
            throw;
        }
    }

    private (byte[] Vertex, byte[] Pixel) GetShaders(bool subTexture, bool vertexColors, out byte[]? shadowVertex, out byte[]? shadowPixel)
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        var key = (subTexture, vertexColors);
        if (shaderCache.TryGetValue(key, out var cached))
        {
            shadowVertex = cached.ShadowVertex;
            shadowPixel = cached.ShadowPixel;
            return (cached.Vertex, cached.Pixel);
        }

        string prefix = (subTexture ? "#define HAS_SUBTEXTURE 1\n" : string.Empty)
            + (vertexColors ? "#define HAS_VERTEX_COLORS 1\n" : string.Empty);
        string src = prefix + ShaderSource;
        byte[] vs = D3D12FxcShaderCache.Compile(src, "VSGBuffer", "RayGiGBuffer.hlsl", "vs_5_1", flags);
        byte[] ps = D3D12FxcShaderCache.Compile(src, "PSGBuffer", "RayGiGBuffer.hlsl", "ps_5_1", flags);
        byte[]? svs = subTexture ? D3D12FxcShaderCache.Compile(src, "VSShadow", "RayGiGBuffer.hlsl", "vs_5_1", flags) : null;
        byte[]? sps = subTexture ? D3D12FxcShaderCache.Compile(src, "PSShadow", "RayGiGBuffer.hlsl", "ps_5_1", flags) : null;
        runtime.ShaderCompilations += subTexture ? 4 : 2;
        shaderCache[key] = (vs, ps, svs, sps);
        shadowVertex = svs;
        shadowPixel = sps;
        return (vs, ps);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var p in pipelines.Values)
        {
            p.ShadowBoth?.Dispose();
            p.ShadowCcw?.Dispose();
            p.ShadowCw?.Dispose();
            p.Back.Dispose();
            p.Both.Dispose();
            p.Root.Dispose();
        }
        pipelines.Clear();
    }

    private const string ShaderSource = """
        cbuffer GiGBufferConstants : register(b0)
        {
            row_major float4x4 World;
            row_major float4x4 NormalWorld;
            row_major float4x4 ViewProjection;
            row_major float4x4 SphereRotation;
            float4 EgColor;
            float4 Options; // x=alphaCutoff, y=sphereMode, z=hasDiffuse, w=triangleBase
            float4 DiffuseMulFactor;
            float4 DiffuseAddFactor;
            float4 SphereMulFactor;
            float4 SphereAddFactor;
            float4 ToonAlphaScale;
            row_major float4x4 ShadowViewProjection;
            float4 LightDirAndReceive;
        };
        Texture2D<float4> DiffuseMap : register(t0);
        Texture2D<float4> SphereMap : register(t1);
        Texture2D<float> ShadowMap : register(t2);
        SamplerState SelectedSampler : register(s0);
        SamplerState ShadowSampler : register(s1);

        struct VSIn
        {
            float3 Position : POSITION;
            float3 Normal : NORMAL;
            float2 Uv : TEXCOORD0;
        #ifdef HAS_SUBTEXTURE
            float4 Uv1 : TEXCOORD1;
        #endif
        #ifdef HAS_VERTEX_COLORS
            float4 VertexColor : COLOR0;
        #endif
        };

        struct VSOut
        {
            float4 Position : SV_Position;
            float3 WorldPosition : TEXCOORD0;
            float3 Normal : TEXCOORD1;
            float2 Uv : TEXCOORD2;
            float2 SphereUv : TEXCOORD3;
            float4 VertexColor : COLOR0;
        #ifdef HAS_SUBTEXTURE
            float2 SubUv : TEXCOORD4;
        #endif
        };

        struct ShadowVSOut
        {
            float4 Position : SV_Position;
            float3 WorldNormal : TEXCOORD0;
            float2 Uv : TEXCOORD1;
            float2 SubUv : TEXCOORD2;
            float4 VertexColor : COLOR0;
        };

        VSOut VSGBuffer(VSIn input)
        {
            VSOut o;
            float4 wp = mul(float4(input.Position, 1.0), World);
            o.Position = mul(wp, ViewProjection);
            o.WorldPosition = wp.xyz;
            o.Normal = mul(float4(input.Normal, 0.0), NormalWorld).xyz;
            o.Uv = input.Uv;
            float2 sp = mul(float4(o.Normal, 0.0), SphereRotation).xy;
            o.SphereUv = float2(0.5 * sp.x + 0.5, -0.5 * sp.y + 0.5);
        #ifdef HAS_VERTEX_COLORS
            o.VertexColor = input.VertexColor;
        #else
            o.VertexColor = float4(1.0, 1.0, 1.0, 1.0);
        #endif
        #ifdef HAS_SUBTEXTURE
            o.SubUv = input.Uv1.xy;
        #endif
            return o;
        }

        ShadowVSOut VSShadow(VSIn input)
        {
            ShadowVSOut o;
            float4 wp = mul(float4(input.Position, 1.0), World);
            o.Position = mul(wp, ShadowViewProjection);
            o.WorldNormal = mul(float4(input.Normal, 0.0), NormalWorld).xyz;
            o.Uv = input.Uv;
        #ifdef HAS_SUBTEXTURE
            o.SubUv = input.Uv1.xy;
        #else
            o.SubUv = input.Uv;
        #endif
        #ifdef HAS_VERTEX_COLORS
            o.VertexColor = input.VertexColor;
        #else
            o.VertexColor = float4(1.0, 1.0, 1.0, 1.0);
        #endif
            return o;
        }

        void PSShadow(ShadowVSOut v)
        {
            bool hasDiffuseMap = Options.z > 0.5;
            bool usesVertexAlpha = ToonAlphaScale.y > 0.5;
            bool hasSubTexMultiply = Options.y >= 2.5 && (Options.y < 3.5 || !hasDiffuseMap);
            bool hasSubTexToonAlpha = Options.y >= 2.5 && hasDiffuseMap;
            bool isAlphaTest = ToonAlphaScale.z > 0.5;
            // Alpha-bearing casters still need the geometric cutoff floor without an authored cutoff.
            if (!isAlphaTest && !hasSubTexMultiply && !hasSubTexToonAlpha &&
                !hasDiffuseMap && !usesVertexAlpha && EgColor.a >= 1.0)
                return;

            float diffuseSampleA = hasDiffuseMap ? DiffuseMap.Sample(SelectedSampler, v.Uv).a : 1.0;
            float vertexAlpha = usesVertexAlpha ? saturate(v.VertexColor.a) : 1.0;
            float sphereAlpha = 1.0;
            if (hasSubTexMultiply)
                sphereAlpha *= SphereMap.Sample(SelectedSampler, v.SubUv).a;
            if (hasSubTexToonAlpha)
            {
                float nLenSq = dot(v.WorldNormal, v.WorldNormal);
                float3 n = nLenSq > 1e-12 ? (v.WorldNormal * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);
                float subTexLit = saturate(dot(n, LightDirAndReceive.xyz) * 3.0);
                float toonWeight = saturate(ToonAlphaScale.x);
                if (subTexLit < 1.0 && toonWeight < 0.999)
                    sphereAlpha *= subTexLit + toonWeight * (1.0 - subTexLit);
            }
            float alpha = saturate(EgColor.a * diffuseSampleA * vertexAlpha * sphereAlpha);
            clip(alpha - max(Options.x, 0.004));
        }

        struct PSOut
        {
            float4 WorldDepth : SV_Target0;
            float4 NormalId : SV_Target1;
        };

        PSOut PSGBuffer(VSOut v, uint primitive : SV_PrimitiveID)
        {
            float diffuseSampleA = Options.z > 0.5 ? DiffuseMap.Sample(SelectedSampler, v.Uv).a : 1.0;
            float sphereAlpha = 1.0;
        #ifdef HAS_SUBTEXTURE
            if (Options.y >= 2.5)
            {
                // SubTextureMultiply (Options.y < 3.5, or no-diffuse fallback when Options.z <= 0.5) multiplies UV1 alpha;
                // SubTextureAdd with a diffuse texture never multiplies SphereMap.a.
                if (Options.y < 3.5 || Options.z <= 0.5)
                    sphereAlpha *= SphereMap.Sample(SelectedSampler, v.SubUv).a;

                // SubTexture Toon alpha modulation applies only when a diffuse texture is present and
                // matches BasePass.hlsl primary-light / shadow-map darkening toward ToonAlphaScale.x.
                if (Options.z > 0.5)
                {
                    float nLenSq = dot(v.Normal, v.Normal);
                    float3 n = nLenSq > 1e-12 ? (v.Normal * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);
                    float rawNdotL = dot(n, LightDirAndReceive.xyz);
                    float shadowVis = 1.0;
                    if (LightDirAndReceive.w > 0.5)
                    {
                        float4 lightClip = mul(float4(v.WorldPosition, 1.0), ShadowViewProjection);
                        if (abs(lightClip.w) > 1e-6)
                        {
                            float3 lndc = lightClip.xyz / lightClip.w;
                            float2 luv = float2(0.5 + 0.5 * lndc.x, 0.5 - 0.5 * lndc.y);
                            if (luv.x >= 0.0 && luv.x <= 1.0 && luv.y >= 0.0 && luv.y <= 1.0 && lndc.z >= 0.0 && lndc.z <= 1.0)
                            {
                                float stored = ShadowMap.SampleLevel(ShadowSampler, luv, 0.0).r;
                                shadowVis = (lndc.z - 0.002 <= stored) ? 1.0 : 0.0;
                            }
                        }
                    }
                    float subTexLit = saturate(rawNdotL * 3.0) * shadowVis;
                    float toonWeight = saturate(ToonAlphaScale.x);
                    if (subTexLit < 1.0 && toonWeight < 0.999)
                        sphereAlpha *= subTexLit + toonWeight * (1.0 - subTexLit);
                }
            }
        #endif
            float vertexAlpha = (ToonAlphaScale.y > 0.5) ? saturate(v.VertexColor.a) : 1.0;
            float alpha = saturate(EgColor.a * diffuseSampleA * vertexAlpha * sphereAlpha);
            bool translucent = ToonAlphaScale.w > 1.5;
            bool explicitCutout = ToonAlphaScale.w > 0.5 && Options.x > 0.01;
            // A partially transparent layer cannot normally act as a solid GI receiver.
            // Opaque draws can still contain binary holes, but near-one alpha factors are valid.
            float effectiveCutoff = translucent && !explicitCutout ? 0.999 : max(Options.x, 0.004);
            clip(alpha - effectiveCutoff);
            PSOut o;
            o.WorldDepth = float4(v.WorldPosition, v.Position.z);
            o.NormalId = float4(normalize(v.Normal), (float)((uint)Options.w + primitive + 1u));
            return o;
        }
        """;
}
