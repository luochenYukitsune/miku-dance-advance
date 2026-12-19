// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2.Passes;

/// <summary>
/// Records Modern V2 geometry & shadow passes using the single global Root Signature 1.1
/// and DXC SM6.0+ shaders (zero StaticSamplers -> full ID3D12PipelineLibrary disk caching).
/// </summary>
internal sealed partial class ModernV2GeometryPasses(ModernV2ShaderLibrary shaders, ModernV2Bindless bindless) : IDisposable
{
    internal static readonly Format[] BaseMrtFormats =
    [
        Format.R16G16B16A16_Float, // ColorHdr
        Format.R16G16B16A16_Float, // WorldNormal
        Format.R32G32_Float,       // Velocity
        Format.R8G8B8A8_UNorm,     // SemanticMask
    ];

    private sealed class TranslucentSlotIndexBuffer : IDisposable
    {
        public ID3D12Resource Resource = null!;
        public nint MappedPtr;
        public int CapacityIndices;
        public uint[]? LastUploadedData;
        public long LastFrameId = -1;

        public void Dispose()
        {
            if (MappedPtr != 0)
            {
                Resource.Unmap(0);
                MappedPtr = 0;
            }
            Resource?.Dispose();
        }
    }

    private readonly TranslucentSlotIndexBuffer?[] translucentSlotIbs =
        new TranslucentSlotIndexBuffer?[D3D12SsaaGiMemoryBudget.MaximumInFlightFrames];
    private readonly TranslucentSlotIndexBuffer?[] translucentSlotPrimIds =
        new TranslucentSlotIndexBuffer?[D3D12SsaaGiMemoryBudget.MaximumInFlightFrames];
    private bool disposed;

    private byte[]? shadowVsStd, shadowPsStd, shadowVsExt, shadowPsExt;
    private byte[]? groundShadowVs, groundShadowPs;
    private byte[]? baseVsStd, basePsStd;
    private byte[]? baseVsExt, basePsExt;
    private byte[]? eyeOverHairPsStd, eyeOverHairPsExt;
    private byte[]? outlineVsStd, outlineVsExt, outlinePs;
    private byte[]? outlineDepthVsStd, outlineDepthVsExt, outlineDepthPs;

    internal int RecordShadowDepthPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        IReadOnlyList<int> drawMaterialIndices,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        uint projectionMode,
        bool frontCounterClockwise,
        bool applyDepthBias,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        bool reverseZ = false)
    {
        if (drawMaterialIndices.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, projectionMode, 0);
        commands.OMSetRenderTargets(Array.Empty<CpuDescriptorHandle>(), dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindShadowVertexAndIndexBuffers(commands, scene, vertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingle = GetShadowPso(doubleSided: false, frontCounterClockwise, applyDepthBias, reverseZ, hasExtras);
        var psoDouble = GetShadowPso(doubleSided: true, frontCounterClockwise, applyDepthBias, reverseZ, hasExtras);
        ID3D12PipelineState? activePso = null;
        int draws = 0;

        for (int idx = 0; idx < drawMaterialIndices.Count; idx++)
        {
            var rm = prepared.Materials[drawMaterialIndices[idx]];
            bool doubleSided = projectionMode == 4u ? rm.IsDoubleSided : rm.IsShadowDoubleSided;
            var pso = doubleSided ? psoDouble : psoSingle;
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordNativeLightShadowAtlasPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle dsvHandle,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld)
    {
        if (prepared.NativeShadowFaces.Count == 0 || prepared.NativeShadowCasters.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, 5u, 0);
        commands.OMSetRenderTargets(Array.Empty<CpuDescriptorHandle>(), dsvHandle);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindShadowVertexAndIndexBuffers(commands, scene, vertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingleCcw = GetShadowPso(doubleSided: false, fcc: true, applyBias: false, hasExtras: hasExtras);
        var psoSingleCw = GetShadowPso(doubleSided: false, fcc: false, applyBias: false, hasExtras: hasExtras);
        var psoDoubleCcw = GetShadowPso(doubleSided: true, fcc: true, applyBias: false, hasExtras: hasExtras);
        var psoDoubleCw = GetShadowPso(doubleSided: true, fcc: false, applyBias: false, hasExtras: hasExtras);
        ID3D12PipelineState? activePso = null;

        var casterCbvs = new ulong[prepared.NativeShadowCasters.Count];
        for (int k = 0; k < prepared.NativeShadowCasters.Count; k++)
        {
            var rm = prepared.Materials[prepared.NativeShadowCasters[k]];
            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            casterCbvs[k] = context.UploadConstants(drawCb);
        }

        int draws = 0;
        for (int f = 0; f < prepared.NativeShadowFaces.Count; f++)
        {
            var face = prepared.NativeShadowFaces[f];
            bool faceFcc = (scene.World * face.Projection).GetDeterminant() < 0f;
            var facePsoSingle = faceFcc ? psoSingleCcw : psoSingleCw;
            var facePsoDouble = faceFcc ? psoDoubleCcw : psoDoubleCw;
            commands.RSSetViewport(face.X, face.Y, face.Size, face.Size, 0, 1);
            commands.RSSetScissorRect(new RawRect(face.X, face.Y, face.X + face.Size, face.Y + face.Size));
            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)face.MatrixIndex, 1);

            for (int k = 0; k < prepared.NativeShadowCasters.Count; k++)
            {
                var rm = prepared.Materials[prepared.NativeShadowCasters[k]];
                var pso = rm.IsShadowDoubleSided ? facePsoDouble : facePsoSingle;
                if (!ReferenceEquals(activePso, pso))
                {
                    commands.SetPipelineState(pso);
                    activePso = pso;
                }
                commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, casterCbvs[k]);
                commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
                draws++;
            }
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordOpaqueBasePass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.OpaqueDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);
        bool writeDepth = frame.Options?.WriteDepth ?? true;
        var blendMode = frame.Options?.BlendMode ?? OriginalAlphaBlendMode.Normal;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingle = GetOpaqueBasePso(doubleSided: false, fcc, hasExtras, isHair: false, writeDepth, blendMode, sampleCount);
        var psoDouble = GetOpaqueBasePso(doubleSided: true, fcc, hasExtras, isHair: false, writeDepth, blendMode, sampleCount);
        ID3D12PipelineState? activePso = null;
        uint activeStencil = uint.MaxValue;
        int draws = 0;

        for (int idx = 0; idx < prepared.OpaqueDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.OpaqueDraws[idx]];
            bool isHair = MaterialSemanticClassifier.CastsHairOnFaceShadow(rm.CoreRole) && rm.CharacterStencilId != 0;
            var pso = rm.PluginSurfaceShader is { } plugSpec
                ? GetOpaqueBasePso(rm.IsDoubleSided, fcc, hasExtras, isHair, writeDepth, blendMode, sampleCount, plugSpec)
                : (isHair
                    ? GetOpaqueBasePso(rm.IsDoubleSided, fcc, hasExtras, isHair: true, writeDepth, blendMode, sampleCount)
                    : (rm.IsDoubleSided ? psoDouble : psoSingle));
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            uint stencilRef = isHair
                ? (uint)(ModernV2StencilBits.HairMaskBit | (rm.CharacterStencilId << ModernV2StencilBits.CharacterStencilIdShift))
                : (rm.CoreRole == MaterialSemanticRole.Face ? ModernV2StencilBits.FaceMaskBit : 0u);
            if (activeStencil != stencilRef)
            {
                commands.OMSetStencilRef((int)stencilRef);
                activeStencil = stencilRef;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordGroundShadowPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle hdrRtvHandle,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        OriginalGroundShadowOptions ground,
        bool straightAlpha,
        int sampleCount = 1)
    {
        if (prepared.GroundShadowDraws.Count == 0 || ground.ProjectionDirection.Y >= 0f)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (!ground.AlphaBlend && straightAlpha) ? 1u : 0u, 0);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, BitConverter.SingleToUInt32Bits(ground.ProjectionDirection.X), 12);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, BitConverter.SingleToUInt32Bits(ground.ProjectionDirection.Y), 13);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, BitConverter.SingleToUInt32Bits(ground.ProjectionDirection.Z), 14);
        commands.OMSetRenderTargets(hdrRtvHandle, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.OMSetStencilRef(ModernV2StencilBits.GroundShadowBit);
        commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, checked(scene.VertexCount * 32), 32));
        commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));

        commands.SetPipelineState(GetGroundShadowPso(ground.AlphaBlend, ground.UseStencil, sampleCount));

        Vector3 linearGroundRgb = D3D12ColorSpace.SrgbToLinear(new Vector3(ground.Color.X, ground.Color.Y, ground.Color.Z));
        float groundAlpha = float.IsFinite(ground.Color.W) ? Math.Clamp(ground.Color.W, 0f, 1f) : 1f;
        var drawCb = new ModernV2DrawConstants
        {
            World = scene.World,
            BaseColor = new Vector4(linearGroundRgb, groundAlpha),
        };
        commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));

        int draws = 0;
        for (int idx = 0; idx < prepared.GroundShadowDraws.Count; idx++)
        {
            var mat = scene.Materials[prepared.GroundShadowDraws[idx]];
            commands.DrawIndexedInstanced(mat.IndexCount, 1, mat.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordEyeOverHairPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.EyeOverHairDraws.Count == 0 || prepared.HairDepthDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingle = GetEyeOverHairPso(doubleSided: false, fcc, hasExtras, sampleCount);
        var psoDouble = GetEyeOverHairPso(doubleSided: true, fcc, hasExtras, sampleCount);
        ID3D12PipelineState? activePso = null;
        uint activeStencil = uint.MaxValue;
        int draws = 0;

        for (int idx = 0; idx < prepared.EyeOverHairDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.EyeOverHairDraws[idx]];
            if (rm.CharacterStencilId == 0)
                continue;
            var pso = rm.PluginSurfaceShader is { } plugSpec
                ? GetEyeOverHairPso(rm.IsDoubleSided, fcc, hasExtras, sampleCount, plugSpec)
                : (rm.IsDoubleSided ? psoDouble : psoSingle);
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            uint stencilRef = (uint)(ModernV2StencilBits.HairMaskBit | (rm.CharacterStencilId << ModernV2StencilBits.CharacterStencilIdShift));
            if (activeStencil != stencilRef)
            {
                commands.OMSetStencilRef((int)stencilRef);
                activeStencil = stencilRef;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordPreOutlinePass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.OutlineDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var defaultPso = GetOutlinePso(fcc, hasExtras, sampleCount);
        ID3D12PipelineState? activePso = null;
        int draws = 0;

        for (int idx = 0; idx < prepared.OutlineDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.OutlineDraws[idx]];
            var pso = rm.PluginOutlineShader is { } plugSpec
                ? GetOutlinePso(fcc, hasExtras, sampleCount, plugSpec)
                : defaultPso;
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }
            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv,
                singleSampleOutline: sampleCount == 1);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordOutlineDepthPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld)
    {
        if (prepared.OutlineDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(Array.Empty<CpuDescriptorHandle>(), dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, vertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);
        commands.SetPipelineState(GetOutlineDepthPso(fcc, hasExtras));

        int draws = 0;
        for (int idx = 0; idx < prepared.OutlineDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.OutlineDraws[idx]];
            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv,
                singleSampleOutline: true);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordTranslucentPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.TranslucentDraws.Count == 0)
            return 0;
        if (prepared.TransparencyPlan is { } exact)
            return RecordExactTransparency(context, frame, prepared, vertexBuffer, prevVertexBuffer, indexBuffer,
                rtvHandles, dsvHandle, width, height, frameCbvAddress, options, prevWorld, sampleCount, exact);
        if (prepared.TranslucentDrawRuns.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);
        var blendMode = frame.Options?.BlendMode ?? OriginalAlphaBlendMode.Normal;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ID3D12Resource activeIb = indexBuffer;
        int activeIbCount = scene.Indices.Length;
        uint primIdMapSrv = uint.MaxValue;
        if (prepared.TranslucentNeedsCustomIndexBuffer && prepared.TranslucentSortedIndices is { Length: > 0 } sortedIndices)
        {
            activeIb = GetOrUploadTranslucentUintBuffer(
                translucentSlotIbs, context, sortedIndices);
            activeIbCount = sortedIndices.Length;
            if (prepared.TranslucentSortedPrimitiveIds is { Length: > 0 } sortedPrimIds)
            {
                var primBuf = GetOrUploadTranslucentUintBuffer(
                    translucentSlotPrimIds, context, sortedPrimIds);
                primIdMapSrv = bindless.AllocateRawBufferSrv(primBuf, checked((ulong)sortedPrimIds.Length * 4UL));
            }
        }
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, activeIb, prepared.VertexExtrasBuffer, activeIbCount);

        var psoSingle = GetTranslucentPso(doubleSided: false, fcc, hasExtras, writeHairStencil: false, blendMode, sampleCount);
        var psoDouble = GetTranslucentPso(doubleSided: true, fcc, hasExtras, writeHairStencil: false, blendMode, sampleCount);
        ID3D12PipelineState? activePso = null;
        uint activeStencil = uint.MaxValue;
        int draws = 0;

        var runs = prepared.TranslucentDrawRuns;
        for (int idx = 0; idx < runs.Count; idx++)
        {
            var run = runs[idx];
            var rm = prepared.Materials[run.MaterialIndex];
            bool writeHairStencil = MaterialSemanticClassifier.CastsHairOnFaceShadow(rm.CoreRole) && rm.CharacterStencilId != 0;
            var pso = rm.PluginSurfaceShader is { } plugSpec
                ? GetTranslucentPso(rm.IsDoubleSided, fcc, hasExtras, writeHairStencil, blendMode, sampleCount, plugSpec)
                : (writeHairStencil
                    ? GetTranslucentPso(rm.IsDoubleSided, fcc, hasExtras, writeHairStencil: true, blendMode, sampleCount)
                    : (rm.IsDoubleSided ? psoDouble : psoSingle));
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            uint stencilRef = writeHairStencil
                ? (uint)(ModernV2StencilBits.HairMaskBit | (rm.CharacterStencilId << ModernV2StencilBits.CharacterStencilIdShift))
                : 0u;
            if (activeStencil != stencilRef)
            {
                commands.OMSetStencilRef((int)stencilRef);
                activeStencil = stencilRef;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            if (primIdMapSrv != uint.MaxValue)
                drawCb.TranslucentRemapMeta = new UInt4(primIdMapSrv, (uint)(run.StartIndex / 3), 0u, 0u);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(run.IndexCount, 1, run.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    private ID3D12Resource GetOrUploadTranslucentUintBuffer(
        TranslucentSlotIndexBuffer?[] slotEntries,
        D3D12RecordingContext context,
        uint[] data)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int slot = context.Runtime.SlotIndex;
        int neededCount = data.Length;
        var entry = slotEntries[slot];
        bool sameFrame = entry is not null && entry.LastFrameId == context.Runtime.FrameId;
        bool sameData = entry?.LastUploadedData is { } previous &&
            (ReferenceEquals(previous, data) || data.AsSpan().SequenceEqual(previous));

        if (entry is null || entry.CapacityIndices < neededCount || (sameFrame && !sameData))
        {
            bool needsGrow = entry is null || entry.CapacityIndices < neededCount;
            int newCap = needsGrow
                ? Math.Max(neededCount, entry is not null ? entry.CapacityIndices * 2 : 256)
                : entry!.CapacityIndices;
            ulong byteSize = checked((ulong)newCap * 4UL);
            var res = context.Device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(byteSize),
                ResourceStates.GenericRead);
            nint ptr;
            try
            {
                unsafe
                {
                    var mapped = res.Map<byte>(0, checked((int)byteSize));
                    fixed (byte* p = mapped) ptr = (nint)p;
                }
            }
            catch
            {
                res.Dispose();
                throw;
            }

            var nextEntry = new TranslucentSlotIndexBuffer
            {
                Resource = res,
                MappedPtr = ptr,
                CapacityIndices = newCap,
            };
            if (entry is not null)
            {
                if (sameFrame)
                    context.Own(entry);
                else
                    entry.Dispose();
            }
            entry = nextEntry;
            slotEntries[slot] = entry;
            sameData = false;
        }

        if (!sameData)
        {
            unsafe
            {
                var dst = new Span<uint>((void*)entry.MappedPtr, neededCount);
                data.AsSpan().CopyTo(dst);
            }
        }
        entry.LastUploadedData = data;
        entry.LastFrameId = context.Runtime.FrameId;
        return entry.Resource;
    }

    private static void BindShadowVertexAndIndexBuffers(
        ID3D12GraphicsCommandList commands,
        SceneSnapshot scene,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        ID3D12Resource? extrasBuffer)
    {
        int vertexBytes = checked(scene.VertexCount * 32);
        if (extrasBuffer is not null)
        {
            int extraStride = Marshal.SizeOf<ModernV2VertexExtra>();
            commands.IASetVertexBuffers(0, [
                new VertexBufferView(vertexBuffer.GPUVirtualAddress, vertexBytes, 32),
                new VertexBufferView(extrasBuffer.GPUVirtualAddress, checked(scene.VertexCount * extraStride), extraStride),
            ]);
        }
        else
        {
            commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, vertexBytes, 32));
        }
        commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));
    }

    private static void BindVertexAndIndexBuffers(
        ID3D12GraphicsCommandList commands,
        SceneSnapshot scene,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        ID3D12Resource? extrasBuffer,
        int indexCount = -1)
    {
        int vertexBytes = checked(scene.VertexCount * 32);
        if (extrasBuffer is not null)
        {
            int extraStride = Marshal.SizeOf<ModernV2VertexExtra>();
            commands.IASetVertexBuffers(0, [
                new VertexBufferView(vertexBuffer.GPUVirtualAddress, vertexBytes, 32),
                new VertexBufferView(extrasBuffer.GPUVirtualAddress, checked(scene.VertexCount * extraStride), extraStride),
            ]);
        }
        else
        {
            commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, vertexBytes, 32));
        }
        commands.IASetVertexBuffers(2, new VertexBufferView(prevVertexBuffer.GPUVirtualAddress, vertexBytes, 32));
        int effectiveIndexCount = indexCount >= 0 ? indexCount : scene.Indices.Length;
        commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(effectiveIndexCount * 4), Format.R32_UInt));
    }

    private static ModernV2DrawConstants BuildDrawConstants(
        OriginalFrameScene frame,
        ModernV2ResolvedMaterial rm,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        uint additionalUvBufferSrv,
        bool singleSampleOutline = false)
    {
        var scene = frame.Surface.Snapshot;
        var world = scene.World;
        Matrix4x4 normalWorld = Matrix4x4.Invert(world, out var invW) ? Matrix4x4.Transpose(invW) : Matrix4x4.Identity;

        var mat = rm.Material;
        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;

        Vector4 baseColorLinear = D3D12ColorSpace.SrgbToLinear(mat.Diffuse);
        Vector3 ambientLinear = D3D12ColorSpace.SrgbToLinear(mat.Ambient);
        Vector3 specLinear = D3D12ColorSpace.SrgbToLinear(mat.Specular);
        var toonFactor = rm.Binding.TextureFactors.Toon;
        Vector3 toonShadowBase = mat.ToonRamp?.ShadowColorOverride is { } shadowOverride
            ? (toonFactor.IsIdentity
                ? shadowOverride
                : new Vector3(
                    shadowOverride.X * toonFactor.Multiply.X + toonFactor.Add.X,
                    shadowOverride.Y * toonFactor.Multiply.Y + toonFactor.Add.Y,
                    shadowOverride.Z * toonFactor.Multiply.Z + toonFactor.Add.Z))
            : OriginalStyleHelpers.ResolveTextureMorphToon(rm.Binding);
        Vector3 toonShadowLinear = D3D12ColorSpace.SrgbToLinear(toonShadowBase);

        Vector3 outlineColorLinear = new(0.04f, 0.03f, 0.035f);
        float outlineAlpha = 1.0f;
        float rawWidth = 1.0f;
        if (frame.Outline is { Materials: { } outlineMats } && rm.Index < outlineMats.Count)
        {
            var om = outlineMats[rm.Index];
            outlineColorLinear = D3D12ColorSpace.SrgbToLinear(new Vector3(om.Color.X, om.Color.Y, om.Color.Z));
            outlineAlpha = float.IsFinite(om.Color.W) ? Math.Clamp(om.Color.W, 0f, 1f) : 1f;
            rawWidth = float.IsFinite(om.Width) && om.Width > 0f ? om.Width * 1.45f : 0f;
        }
        if (rm.Flags.CharacterOutlineStyle is { } style)
        {
            if (style.Color is { } styleCol)
            {
                outlineColorLinear = D3D12ColorSpace.SrgbToLinear(new Vector3(styleCol.X, styleCol.Y, styleCol.Z));
                outlineAlpha = float.IsFinite(styleCol.W) ? Math.Clamp(styleCol.W, 0f, 1f) : 1f;
            }
            rawWidth = float.IsFinite(style.Width) && style.Width > 0f ? (style.Width / 0.18f) * 1.35f : 0f;
        }
        float roleWidthScale = rm.Flags.CharacterOutlineStyle is null
            ? rm.SurfacePbr.SurfaceClass switch
            {
                MaterialSurfaceClass.Face => 0.40f,
                MaterialSurfaceClass.Skin => 0.55f,
                MaterialSurfaceClass.Hair => 0.62f,
                MaterialSurfaceClass.Cloth or MaterialSurfaceClass.Default or MaterialSurfaceClass.Leather or MaterialSurfaceClass.SilkSatin => 0.68f,
                MaterialSurfaceClass.Metal or MaterialSurfaceClass.GemGlass => 0.30f,
                MaterialSurfaceClass.LaceSheer => 0.25f,
                _ => 1.00f,
            }
            : rm.CoreRole switch
            {
                MaterialSemanticRole.Face => 0.55f,
                MaterialSemanticRole.Hair => 0.80f,
                _ => 1.00f,
            };
        float widthScale = float.IsFinite(rm.Flags.OutlineWidthScale) ? MathF.Max(rm.Flags.OutlineWidthScale, 0f) : 0f;
        float outlineWidth = Math.Clamp(rawWidth * widthScale * roleWidthScale, 0f, 16.0f);
        var materialFlags = rm.MaterialFlags;
        if (singleSampleOutline && rm.IsCharacter && rm.PluginOutlineShader is null && rm.Flags.CharacterOutlineStyle is null)
            materialFlags |= ModernV2MaterialFlags.SingleSampleOutline;

        float sphereNormalBlend = rm.SphereNormalOverride
            ?? (rm.CoreRole == MaterialSemanticRole.Face && shadowOpts.EnableSphereNormalFace
                ? shadowOpts.SphereNormalFaceStrength
                : 0f);
        float hairReceiveWeight = rm.HairReceiveOverride
            ?? (MaterialSemanticClassifier.ReceivesHairOnFaceShadow(rm.CoreRole) && shadowOpts.EnableHairOnFaceShadow
                ? 1.0f
                : 0f);
        float rimWeight = rm.RimWeightOverride
            ?? (MaterialSemanticClassifier.ReceivesDepthRim(rm.CoreRole) ? 1f : 0f);

        Vector4 toonUv = rm.ToonUvTransform;
        Vector4 mulFactor = rm.Binding.TextureFactors.Diffuse.Multiply;
        Vector4 addFactor = rm.Binding.TextureFactors.Diffuse.Add;
        Vector4 sphereMulFactor = rm.Binding.TextureFactors.Sphere.Multiply;
        Vector4 sphereAddFactor = rm.Binding.TextureFactors.Sphere.Add;
        Vector4 toonMulFactor = toonFactor.Multiply;
        Vector4 toonAddFactor = toonFactor.Add;

        return new ModernV2DrawConstants
        {
            World = world,
            PrevWorld = prevWorld,
            NormalWorld = normalWorld,
            BaseColor = baseColorLinear,
            AmbientAndConvergence = new Vector4(ambientLinear, lightOpts.AmbientFloorConvergence),
            SpecularAndPower = new Vector4(specLinear, float.IsFinite(mat.Shininess) ? MathF.Max(mat.Shininess, 1f) : 1f),
            EmissionAndCutoff = new Vector4(
                ModernV2SceneAnalyzer.SanitizeFiniteNonNegative(rm.EffectiveEmission),
                float.IsFinite(mat.AlphaCutoff) ? Math.Clamp(mat.AlphaCutoff, 0f, 1f) : 0f),
            ToonShadowColorAndSharp = new Vector4(toonShadowLinear, rm.IsCharacter ? 10.0f : 3.0f),
            RimColorAndWeight = new Vector4(1f, 0.96f, 0.92f, rimWeight),
            OutlineColorAndWidth = new Vector4(outlineColorLinear, outlineWidth),
            OutlineParams = new Vector4(
                outlineAlpha,
                rm.ToonResponse?.Threshold ?? 0f,
                rm.ToonResponse?.TransitionWidth ?? 0f,
                rm.ToonResponse is not null ? 1f : 0f),
            FaceBasisForward = new Vector4(rm.FaceForwardWorld, sphereNormalBlend),
            FaceBasisRight = new Vector4(rm.FaceRightWorld, (rm.MaterialFlags & ModernV2MaterialFlags.HasFaceSdfTex) != 0 ? 1f : 0f),
            FaceCenterWorld = new Vector4(rm.FaceCenterWorld, hairReceiveWeight),
            ToonUvTransform = toonUv,
            DiffuseMulFactor = mulFactor,
            DiffuseAddFactor = addFactor,
            SphereMulFactor = sphereMulFactor,
            SphereAddFactor = sphereAddFactor,
            ToonMulFactor = toonMulFactor,
            ToonAddFactor = toonAddFactor,
            TexIndices0 = new UInt4(rm.DiffuseTexIdx, rm.ToonTexIdx, rm.SphereTexIdx, rm.FaceSdfTexIdx),
            TexIndices1 = new UInt4(uint.MaxValue, uint.MaxValue, rm.DiffuseSamplerIdx, rm.ToonSamplerIdx),
            MaterialMeta = new UInt4((uint)rm.GpuRole, (uint)rm.SemanticFlags, (uint)materialFlags, (uint)rm.Index),
            ReactiveAndPolicy = new Vector4(rm.ReactiveWeight, rm.AoWeight, rm.StageLightResponse, rm.IsDoubleSided ? 1f : 0f),
            PluginTexIndices0 = rm.PluginTex0.X == 0u && rm.PluginTex0.Y == 0u && rm.PluginTex0.Z == 0u && rm.PluginTex0.W == 0u && rm.PluginSurfaceShader is null && rm.PluginOutlineShader is null
                ? new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue)
                : rm.PluginTex0,
            PluginTexIndices1 = rm.PluginTex1.X == 0u && rm.PluginTex1.Y == 0u && rm.PluginTex1.Z == 0u && rm.PluginTex1.W == 0u && rm.PluginSurfaceShader is null && rm.PluginOutlineShader is null
                ? new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue)
                : rm.PluginTex1,
            PluginBufferMeta = new UInt4(rm.PluginBufferSrv, rm.PluginBufferBytes, rm.PluginTexCount, rm.PluginFeatureFlags),
            LightReceiverMeta = new UInt4(rm.LightReceiverMask, rm.AutoCharacterLightMask, unchecked((uint)BitConverter.SingleToInt32Bits(rm.AmbientFeedbackScale)), additionalUvBufferSrv),
            PluginBufferIndices = rm.PluginBufferIndices.X == 0u && rm.PluginBufferIndices.Y == 0u && rm.PluginBufferIndices.Z == 0u && rm.PluginBufferIndices.W == 0u && rm.PluginSurfaceShader is null
                ? new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue)
                : rm.PluginBufferIndices,
            PluginGeometryMeta = new UInt4(rm.RawRadialSeedsSrv, (uint)rm.Material.StartIndex, (uint)rm.PluginGeometryInputs, 0u),
            StylizedLightParams = new Vector4(
                rm.CastShadowStrength,
                rm.FaceLightStrength,
                rm.HasStylizedLightControl ? 1f : 0f,
                0f),
            StylizedFaceLightDir = rm.StylizedFaceLightDirection is { } flDir
                ? new Vector4(flDir, 1f)
                : default,
            TranslucentRemapMeta = new UInt4(uint.MaxValue, 0u, 0u, 0u),
            SurfacePbrParams0 = new Vector4(
                rm.SurfacePbr.Metallic,
                rm.SurfacePbr.Roughness,
                rm.SurfacePbr.SpecularIblWeight,
                rm.SurfacePbr.Anisotropy),
            SurfacePbrParams1 = new Vector4(
                rm.SurfacePbr.Sheen,
                rm.SurfacePbr.ClearCoat,
                rm.SurfacePbr.Translucency,
                rm.SurfacePbr.SphereAddToIblBlend),
            SurfacePbrMeta = new UInt4((uint)rm.SurfacePbr.SurfaceClass, 0u, 0u, 0u),
        };
    }

    private ID3D12PipelineState GetShadowPso(bool doubleSided, bool fcc, bool applyBias, bool reverseZ = false, bool hasExtras = false)
    {
        string key = $"v2:shadow:ds={doubleSided}:fcc={fcc}:bias={applyBias}:rz={reverseZ}:ext={hasExtras}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, ps) = GetShadowShaders(hasExtras);
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;
            raster.DepthBias = applyBias ? 8 : 0;
            raster.SlopeScaledDepthBias = applyBias ? 0.38f : 0f;
            var ds = DepthStencilDescription.Default;
            if (reverseZ)
                ds.DepthFunc = ComparisonFunction.GreaterEqual;
            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ShadowExtendedVertexInputLayout : ModernV2ShaderLibrary.ShadowVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = Format.D32_Float,
                SampleDescription = new(1, 0),
            };
        });
    }

    private (byte[] Vs, byte[] Ps) GetShadowShaders(bool hasExtras)
    {
        if (hasExtras)
        {
            var defines = new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" };
            shadowVsExt ??= shaders.CompileVertex("ShadowDepth.hlsl", "VSDepth", defines);
            shadowPsExt ??= shaders.CompilePixel("ShadowDepth.hlsl", "PSDepthCutout", defines);
            return (shadowVsExt, shadowPsExt);
        }
        shadowVsStd ??= shaders.CompileVertex("ShadowDepth.hlsl", "VSDepth");
        shadowPsStd ??= shaders.CompilePixel("ShadowDepth.hlsl", "PSDepthCutout");
        return (shadowVsStd, shadowPsStd);
    }

    private ID3D12PipelineState GetGroundShadowPso(bool alphaBlend, bool useStencil, int sampleCount = 1)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = $"v2:ground-shadow:ab={alphaBlend}:st={useStencil}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            groundShadowVs ??= shaders.CompileVertex("GroundShadow.hlsl", "VSGroundShadow");
            groundShadowPs ??= shaders.CompilePixel("GroundShadow.hlsl", "PSGroundShadow");

            var raster = RasterizerDescription.CullNone;
            raster.MultisampleEnable = sampleCount > 1;

            var ds = new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.GreaterEqual,
                StencilEnable = useStencil,
            };
            if (useStencil)
            {
                ds.StencilReadMask = ModernV2StencilBits.GroundShadowBit;
                ds.StencilWriteMask = ModernV2StencilBits.GroundShadowBit;
                ds.FrontFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Replace, ComparisonFunction.NotEqual);
                ds.BackFace = ds.FrontFace;
            }

            var blend = new BlendDescription();
            blend.RenderTarget[0] = alphaBlend
                ? new RenderTargetBlendDescription
                {
                    BlendEnable = true,
                    SrcBlend = Blend.SourceAlpha,
                    DestBlend = Blend.InverseSourceAlpha,
                    BlendOp = BlendOperation.Add,
                    SrcBlendAlpha = Blend.One,
                    DestBlendAlpha = Blend.InverseSourceAlpha,
                    BlendOpAlpha = BlendOperation.Add,
                    RenderTargetWriteMask = ColorWriteEnable.All,
                }
                : new RenderTargetBlendDescription
                {
                    BlendEnable = false,
                    RenderTargetWriteMask = ColorWriteEnable.All,
                };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = ModernV2ShaderLibrary.ShadowVertexInputLayout,
                VertexShader = groundShadowVs,
                PixelShader = groundShadowPs,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R16G16B16A16_Float],
                DepthStencilFormat = Format.D32_Float_S8X24_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetOpaqueBasePso(
        bool doubleSided,
        bool fcc,
        bool hasExtras,
        bool isHair = false,
        bool writeDepth = true,
        OriginalAlphaBlendMode blendMode = OriginalAlphaBlendMode.Normal,
        int sampleCount = 1,
        ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:base:opaque:ds={doubleSided}:fcc={fcc}:ext={hasExtras}:hair={isHair}:wd={writeDepth}:bm={(int)blendMode}{msaaTag}"
            : $"v2:base:opaque:plug={pluginSpec.ModuleId}:geom={(uint)pluginSpec.GeometryInputs}:ds={doubleSided}:fcc={fcc}:ext={hasExtras}:hair={isHair}:wd={writeDepth}:bm={(int)blendMode}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, defaultPs) = GetBaseShaders(hasExtras);
            byte[] ps = pluginSpec is not null
                ? shaders.CompilePluginPixel(pluginSpec, hasExtras, ModernV2ShaderAbi.DefaultPixelEntry)
                : defaultPs;
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;

            var ds = DepthStencilDescription.Default;
            ds.DepthWriteMask = writeDepth ? DepthWriteMask.All : DepthWriteMask.Zero;
            ds.DepthFunc = ComparisonFunction.GreaterEqual;
            ds.StencilEnable = true;
            ds.StencilReadMask = 0xFF;
            ds.StencilWriteMask = isHair
                ? (byte)(ModernV2StencilBits.HairMaskBit | ModernV2StencilBits.CharacterStencilIdMask)
                : ModernV2StencilBits.NonHairOpaqueWriteMask;
            var stencilOp = new DepthStencilOperationDescription(
                StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Replace, ComparisonFunction.Always);
            ds.FrontFace = stencilOp;
            ds.BackFace = stencilOp;

            // Blend RT0 so soft-edge PMX eyelashes/blush decals blend cleanly while solid alpha==1 pixels overwrite identically;
            // keep G-Buffer MRTs (Normal, Velocity, SemanticMask) opaque non-blended.
            var blend = new BlendDescription { IndependentBlendEnable = true };
            bool isAdditive = blendMode == OriginalAlphaBlendMode.Additive;
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.SourceAlpha,
                DestBlend = isAdditive ? Blend.One : Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = isAdditive ? Blend.One : Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };
            blend.RenderTarget[3] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D32_Float_S8X24_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetEyeOverHairPso(bool doubleSided, bool fcc, bool hasExtras, int sampleCount = 1, ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:eye-over-hair:ds={doubleSided}:fcc={fcc}:ext={hasExtras}{msaaTag}"
            : $"v2:eye-over-hair:plug={pluginSpec.ModuleId}:geom={(uint)pluginSpec.GeometryInputs}:ds={doubleSided}:fcc={fcc}:ext={hasExtras}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, _) = GetBaseShaders(hasExtras);
            var ps = pluginSpec is not null
                ? shaders.CompilePluginPixel(pluginSpec, hasExtras, ModernV2ShaderAbi.DefaultEyeOverHairEntry)
                : GetEyeOverHairPs(hasExtras);
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;

            // Render behind Hair (DepthWriteMask = Zero, DepthFunc = Always) where Stencil == (HairMaskBit | charGroupId);
            // PSEyeOverHair validates against Reverse-Z rgHairDepth so both opaque and alpha-textured hair (which writes
            // HairMaskBit without writing SceneDepth) properly reveal occluded eyes/brows while non-hair opaque clears HairMaskBit.
            var ds = new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.Always,
                StencilEnable = true,
                StencilReadMask = (byte)(ModernV2StencilBits.HairMaskBit | ModernV2StencilBits.CharacterStencilIdMask),
                StencilWriteMask = 0,
                FrontFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep, ComparisonFunction.Equal),
                BackFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep, ComparisonFunction.Equal),
            };

            var blend = new BlendDescription { IndependentBlendEnable = true };
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.SourceAlpha,
                DestBlend = Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[3] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D32_Float_S8X24_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetOutlinePso(bool fcc, bool hasExtras, int sampleCount = 1, ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:outline:fcc={fcc}:ext={hasExtras}{msaaTag}"
            : $"v2:outline:plug={pluginSpec.ModuleId}:geom={(uint)pluginSpec.GeometryInputs}:fcc={fcc}:ext={hasExtras}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var vs = hasExtras
                ? (outlineVsExt ??= shaders.CompileVertex("OutlinePass.hlsl", "VSOutline",
                    new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }))
                : (outlineVsStd ??= shaders.CompileVertex("OutlinePass.hlsl", "VSOutline"));
            byte[] ps = pluginSpec is not null
                ? shaders.CompilePluginOutlinePixel(pluginSpec)
                : (outlinePs ??= shaders.CompilePixel("OutlinePass.hlsl", "PSOutline"));

            // Inverted hull: cull front faces, render back faces extruded outward along SmoothNormal.
            // Reverse-Z: negated depth bias and DepthWriteMask.Zero so outlines never pollute SceneDepth.
            var raster = RasterizerDescription.CullClockwise;
            raster.CullMode = CullMode.Front;
            raster.FrontCounterClockwise = fcc;
            raster.DepthBias = -CharacterOutlineRasterization.DepthBias;
            raster.SlopeScaledDepthBias = -0.5f;

            var ds = DepthStencilDescription.Default;
            ds.DepthWriteMask = DepthWriteMask.Zero;
            ds.DepthFunc = ComparisonFunction.GreaterEqual;

            var blend = new BlendDescription { IndependentBlendEnable = true };
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.One,
                DestBlend = Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };
            blend.RenderTarget[3] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D32_Float_S8X24_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetOutlineDepthPso(bool fcc, bool hasExtras)
    {
        string key = $"v2:outline-depth:stdz:fcc={fcc}:ext={hasExtras}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var vs = hasExtras
                ? (outlineDepthVsExt ??= shaders.CompileVertex("OutlinePass.hlsl", "VSOutline",
                    new Dictionary<string, string?>
                    {
                        ["MDA_STANDARD_Z"] = "1",
                        ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1",
                    }))
                : (outlineDepthVsStd ??= shaders.CompileVertex("OutlinePass.hlsl", "VSOutline",
                    new Dictionary<string, string?> { ["MDA_STANDARD_Z"] = "1" }));
            var ps = outlineDepthPs ??= shaders.CompilePixel("OutlinePass.hlsl", "PSOutlineDepth");

            var raster = RasterizerDescription.CullClockwise;
            raster.CullMode = CullMode.Front;
            raster.FrontCounterClockwise = fcc;
            raster.DepthBias = CharacterOutlineRasterization.DepthBias;
            raster.SlopeScaledDepthBias = 0.5f;

            var ds = DepthStencilDescription.Default;
            ds.DepthWriteMask = DepthWriteMask.All;
            ds.DepthFunc = ComparisonFunction.LessEqual;

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = Format.D32_Float,
                SampleDescription = new(1, 0),
            };
        });
    }

    private ID3D12PipelineState GetTranslucentPso(
        bool doubleSided,
        bool fcc,
        bool hasExtras,
        bool writeHairStencil = false,
        OriginalAlphaBlendMode blendMode = OriginalAlphaBlendMode.Normal,
        int sampleCount = 1,
        ModernV2PluginSurfaceShaderSpec? pluginSpec = null,
        TranslucentPassMode passMode = TranslucentPassMode.Sorted)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:base:trans:ds={doubleSided}:fcc={fcc}:ext={hasExtras}:hs={writeHairStencil}:bm={(int)blendMode}{msaaTag}"
            : $"v2:base:trans:plug={pluginSpec.ModuleId}:geom={(uint)pluginSpec.GeometryInputs}:ds={doubleSided}:fcc={fcc}:ext={hasExtras}:hs={writeHairStencil}:bm={(int)blendMode}{msaaTag}";
        if (passMode != TranslucentPassMode.Sorted)
            key += $":{passMode}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, defaultPs) = GetBaseShaders(hasExtras);
            byte[] ps = passMode == TranslucentPassMode.Gather
                ? CompileOitGather(pluginSpec, hasExtras, sampleCount)
                : pluginSpec is not null ? shaders.CompilePluginPixel(pluginSpec, hasExtras, ModernV2ShaderAbi.DefaultPixelEntry) : defaultPs;
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;

            // Translucent NEVER writes depth (DepthWriteMask.Zero!), but Hair still writes HairMaskBit + CharacterStencilId stencil for Eye-over-Hair.
            var ds = new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.GreaterEqual,
                StencilEnable = writeHairStencil,
            };
            if (writeHairStencil)
            {
                ds.StencilReadMask = 0xFF;
                ds.StencilWriteMask = (byte)(ModernV2StencilBits.HairMaskBit | ModernV2StencilBits.CharacterStencilIdMask);
                ds.FrontFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Replace, ComparisonFunction.Always);
                ds.BackFace = ds.FrontFace;
            }

            var blend = new BlendDescription { IndependentBlendEnable = true };
            bool isAdditive = blendMode == OriginalAlphaBlendMode.Additive;
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = passMode == TranslucentPassMode.Sorted,
                SrcBlend = Blend.SourceAlpha,
                DestBlend = isAdditive ? Blend.One : Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = isAdditive ? Blend.One : Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = passMode == TranslucentPassMode.Sorted ? ColorWriteEnable.All : ColorWriteEnable.None,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            // Raise ReactiveMask (Blue channel of SemanticMask) via Max blend without mutating opaque Role/Flags/AoWeight!
            blend.RenderTarget[3] = new RenderTargetBlendDescription
            {
                BlendEnable = passMode != TranslucentPassMode.StencilOnly,
                SrcBlend = Blend.One,
                DestBlend = Blend.One,
                BlendOp = BlendOperation.Max,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.One,
                BlendOpAlpha = BlendOperation.Max,
                RenderTargetWriteMask = passMode != TranslucentPassMode.StencilOnly ? ColorWriteEnable.Blue : ColorWriteEnable.None,
            };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D32_Float_S8X24_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private (byte[] Vs, byte[] Ps) GetBaseShaders(bool hasExtras)
    {
        if (hasExtras)
        {
            var defines = new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" };
            baseVsExt ??= shaders.CompileVertex("BasePass.hlsl", "VSMainV2", defines);
            basePsExt ??= shaders.CompilePixel("BasePass.hlsl", "PSMainV2", defines);
            return (baseVsExt, basePsExt);
        }
        baseVsStd ??= shaders.CompileVertex("BasePass.hlsl", "VSMainV2");
        basePsStd ??= shaders.CompilePixel("BasePass.hlsl", "PSMainV2");
        return (baseVsStd, basePsStd);
    }

    private byte[] GetEyeOverHairPs(bool hasExtras)
    {
        if (hasExtras)
        {
            var defines = new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" };
            return eyeOverHairPsExt ??= shaders.CompilePixel("BasePass.hlsl", "PSEyeOverHair", defines);
        }
        return eyeOverHairPsStd ??= shaders.CompilePixel("BasePass.hlsl", "PSEyeOverHair");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (int i = 0; i < translucentSlotIbs.Length; i++)
        {
            translucentSlotIbs[i]?.Dispose();
            translucentSlotIbs[i] = null;
            translucentSlotPrimIds[i]?.Dispose();
            translucentSlotPrimIds[i] = null;
        }
    }
}
