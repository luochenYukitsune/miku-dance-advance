// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2.Passes;

internal sealed partial class ModernV2GeometryPasses
{
    private enum TranslucentPassMode { Sorted, Gather, StencilOnly }

    private readonly record struct OitDraw(
        SceneMaterial Material, ulong Constants, uint PrimitiveOrder,
        ID3D12PipelineState Gather, ID3D12PipelineState? Stencil, int StencilRef);

    private readonly List<OitDraw> oitDrawScratch = [];
    private ID3D12Resource? oitBuffer;
    private GpuDescriptorHandle oitUav;
    private uint oitSrv;
    private long oitBufferFrame = -1;
    private ID3D12PipelineState? oitClear;
    private ID3D12PipelineState? oitComposite;

    private int RecordExactTransparency(
        D3D12RecordingContext context, OriginalFrameScene frame, ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer, ID3D12Resource prevVertexBuffer, ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvs, CpuDescriptorHandle depth, int width, int height,
        ulong frameCbv, ModernV2Options options, Matrix4x4 prevWorld, int sampleCount, ModernV2TransparencyPlan plan)
    {
        if (plan.Width != width || plan.Height != height || plan.SampleCount != sampleCount)
            throw new InvalidOperationException("The transparency plan must match its raster viewport and sample count.");
        if (plan.Tiles.Length == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        uint order = 0;
        oitDrawScratch.Clear();
        foreach (int i in prepared.TranslucentDraws)
        {
            var material = prepared.Materials[i];
            var gather = GetTranslucentPso(material.IsDoubleSided, fcc, hasExtras, sampleCount: sampleCount,
                pluginSpec: material.PluginSurfaceShader, passMode: TranslucentPassMode.Gather);
            bool hair = MaterialSemanticClassifier.CastsHairOnFaceShadow(material.CoreRole) && material.CharacterStencilId != 0;
            var stencil = hair ? GetTranslucentPso(material.IsDoubleSided, fcc, hasExtras, writeHairStencil: true,
                sampleCount: sampleCount, pluginSpec: material.PluginSurfaceShader, passMode: TranslucentPassMode.StencilOnly) : null;
            int stencilRef = ModernV2StencilBits.HairMaskBit | (material.CharacterStencilId << ModernV2StencilBits.CharacterStencilIdShift);
            var draw = BuildDrawConstants(frame, material, options, prevWorld, prepared.AdditionalUvBufferSrv);
            // Use the original IB here: SV_PrimitiveID already indexes the material-local Mikk records.
            oitDrawScratch.Add(new(material.Material, context.UploadConstants(draw), order, gather, stencil, stencilRef));
            order = checked(order + (uint)(material.Material.IndexCount / 3));
        }

        if (oitBufferFrame != context.Runtime.FrameId || oitBuffer is null)
        {
            // Jittered SSAA samples may need larger tiles than the first sample.
            // Reserve exactly one budgeted slab for the whole recording, including all its samples.
            oitBuffer = context.Runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Buffer(ModernV2TransparencyPlan.MaximumBufferBytes, ResourceFlags.AllowUnorderedAccess),
                ResourceStates.UnorderedAccess);
            oitUav = bindless.AllocateRawBufferUav(oitBuffer);
            oitSrv = bindless.AllocateRawBufferSrv(oitBuffer, oitBuffer.Description.Width);
            oitBufferFrame = context.Runtime.FrameId;
        }
        var scratch = oitBuffer;
        var clear = oitClear ??= shaders.GetOrCreateComputePso("v2:oit:clear",
            shaders.CompileCompute("TransparencyOit.hlsl", "CSOitClear"));
        var composite = oitComposite ??= shaders.GetOrCreateComputePso("v2:oit:composite",
            shaders.CompileCompute("TransparencyOit.hlsl", "CSOitComposite"));
        var resolve = GetOitResolvePso(sampleCount);
        int draws = 0;

        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer, scene.Indices.Length);
        bindless.BindCompute(commands, frameCbv);
        bindless.BindGraphics(commands, frameCbv);
        commands.SetComputeRootDescriptorTable(ModernV2Bindless.RootParamUavTable, oitUav);
        commands.SetGraphicsRootDescriptorTable(ModernV2Bindless.RootParamUavTable, oitUav);
        commands.SetComputeRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)sampleCount, 4);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)sampleCount, 4);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, oitSrv, 7);
        foreach (var tile in plan.Tiles)
        {
            commands.SetComputeRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.Rect.Width, 2);
            commands.SetComputeRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.Rect.Height, 3);
            commands.SetPipelineState(clear);
            commands.Dispatch((tile.Rect.Width + 7) / 8, (tile.Rect.Height + 7) / 8, 1);
            commands.ResourceBarrierUnorderedAccessView(scratch);

            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.Rect.Left, 0);
            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.Rect.Top, 1);
            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.Rect.Width, 2);
            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.Rect.Height, 3);
            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)tile.MaxFragments, 5);
            commands.RSSetScissorRect(new RawRect(tile.Rect.Left, tile.Rect.Top, tile.Rect.Right, tile.Rect.Bottom));
            commands.OMSetRenderTargets(rtvs, depth);
            ID3D12PipelineState? current = null;
            foreach (var draw in oitDrawScratch)
            {
                if (!ReferenceEquals(current, draw.Gather))
                {
                    current = draw.Gather;
                    commands.SetPipelineState(current);
                }
                commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, draw.PrimitiveOrder, 6);
                commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, draw.Constants);
                commands.DrawIndexedInstanced(draw.Material.IndexCount, 1, draw.Material.StartIndex, 0, 0);
                draws++;
            }
            commands.UnsetRenderTargets();
            commands.ResourceBarrierUnorderedAccessView(scratch);
            commands.SetPipelineState(composite);
            commands.Dispatch((tile.Rect.Width + 7) / 8, (tile.Rect.Height + 7) / 8, 1);
            commands.ResourceBarrierTransition(scratch, ResourceStates.UnorderedAccess, ResourceStates.PixelShaderResource);
            commands.OMSetRenderTargets(rtvs[0]);
            commands.SetPipelineState(resolve);
            commands.DrawInstanced(3, 1, 0, 0);
            commands.UnsetRenderTargets();
            commands.ResourceBarrierTransition(scratch, ResourceStates.PixelShaderResource, ResourceStates.UnorderedAccess);
        }

        // The gather shader uses early depth tests for UAV writes, so it must not write stencil.
        // Preserve the discard-aware hair/eye stencil contract through the original surface PS.
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.OMSetRenderTargets(rtvs, depth);
        foreach (var draw in oitDrawScratch)
        {
            if (draw.Stencil is not { } stencil) continue;
            commands.SetPipelineState(stencil);
            commands.OMSetStencilRef(draw.StencilRef);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, draw.Constants);
            commands.DrawIndexedInstanced(draw.Material.IndexCount, 1, draw.Material.StartIndex, 0, 0);
            draws++;
        }
        commands.UnsetRenderTargets();
        return draws;
    }

    private static Dictionary<string, string?> OitDefines(int samples)
        => samples > 1 ? new() { ["MDA_V2_OIT_MSAA"] = "1" } : new();

    private byte[] CompileOitGather(ModernV2PluginSurfaceShaderSpec? plugin, bool hasExtras, int samples)
    {
        var defines = OitDefines(samples);
        if (plugin is not null)
        {
            if (plugin.ExtraDefines is not null)
                foreach (var pair in plugin.ExtraDefines)
                    defines.TryAdd(pair.Key, pair.Value);
            defines["MDA_V2_OIT_GATHER"] = "1";
            return shaders.CompilePluginPixel(plugin with { ExtraDefines = defines }, hasExtras, "PSOitGather");
        }
        if (hasExtras) defines["MDA_V2_HAS_VERTEX_EXTRAS"] = "1";
        defines["MDA_V2_OIT_GATHER"] = "1";
        return shaders.CompilePixel("BasePass.hlsl", "PSOitGather", defines);
    }

    private ID3D12PipelineState GetOitResolvePso(int samples)
        => shaders.GetOrCreateGraphicsPso($"v2:oit:resolve:ms={samples}", () =>
        {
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
            return new GraphicsPipelineStateDescription
            {
                VertexShader = shaders.CompileVertex("TransparencyOit.hlsl", "VSFullScreen"),
                PixelShader = shaders.CompilePixel("TransparencyOit.hlsl", "PSOitResolve", OitDefines(samples)),
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [BaseMrtFormats[0]],
                SampleDescription = new(samples, 0),
            };
        });
}
