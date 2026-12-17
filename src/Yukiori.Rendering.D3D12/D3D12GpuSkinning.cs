// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

public sealed record D3D12GpuSkinningStatistics(
    long SkinDispatches,
    long SkippedSkinRanges,
    long OutlineDispatches,
    long RayGiTriangleDispatches,
    long DynamicUploadBytes,
    long StaticUploadBytes);

/// <summary>
/// GPU compute skinning, outline expansion, temporal vertex packing, and Ray GI triangle assembly.
/// All slots track their own last-computed ranges/options and restore cleanly on recording abort.
/// </summary>
internal sealed class D3D12GpuSkinning : IDisposable
{
    private const int ThreadsPerGroup = 256;

    [StructLayout(LayoutKind.Sequential)]
    private struct SkinConstants
    {
        public uint RangeStart;
        public uint VertexCount;
        public uint MorphCount;
        public uint HasSdef;
        public uint HasQdef;
        public uint HasWorld;
        public uint Pad0;
        public uint Pad1;
        public Matrix4x4 World;
        public Matrix4x4 NormalWorld;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutlineExpandConstants
    {
        public uint VertexCount;
        public uint RangeCount;
        public float ModelBase;
        public uint WriteModern;
        public uint WriteWidthSource;
        public uint HasAdditionalUv;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TemporalPackConstants
    {
        public uint VertexCount;
        public uint Mode;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RayGiBuildConstants
    {
        public uint TriangleCount;
        public uint HasWorld;
        public uint Pad0;
        public uint Pad1;
        public Matrix4x4 World;
        public Matrix4x4 NormalWorld;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GpuRangeBounds(uint Start, uint End);

    private sealed class StaticModelGpu(ID3D12Resource restVertices, ID3D12Resource bindings, ID3D12Resource? sdef) : IDisposable
    {
        internal ID3D12Resource RestVertices { get; } = restVertices;
        internal ID3D12Resource Bindings { get; } = bindings;
        internal ID3D12Resource? Sdef { get; } = sdef;
        public void Dispose()
        {
            Sdef?.Dispose();
            Bindings.Dispose();
            RestVertices.Dispose();
        }
    }

    private sealed class TopologyMaterialTableGpu(
        D3D12IndexStreamIdentity indexIdentity,
        (int StartIndex, int IndexCount)[] materialRanges,
        ID3D12Resource triangleMaterials) : IDisposable
    {
        internal D3D12IndexStreamIdentity IndexIdentity { get; } = indexIdentity;
        internal (int StartIndex, int IndexCount)[] MaterialRanges { get; } = materialRanges;
        internal ID3D12Resource TriangleMaterials { get; } = triangleMaterials;
        public void Dispose() => TriangleMaterials.Dispose();
    }

    private sealed class SkinSlotRecord(ID3D12Resource buffer, (int Start, int Count, SceneDeformation Deformation, Matrix4x4 World)[] ranges, ulong version)
    {
        internal ID3D12Resource Buffer { get; } = buffer;
        internal (int Start, int Count, SceneDeformation Deformation, Matrix4x4 World)[] Ranges { get; } = ranges;
        internal ulong Version { get; } = version;
    }

    private sealed class OutlineSlotState
    {
        internal ID3D12Resource? SurfaceBuffer;
        internal SceneVertexRevision? StaticOutlineRevision;
        internal ulong? SkinVersion;
        internal (int Start, int Count, SceneDeformation Deformation, Matrix4x4 World)[]? Deformations;
        internal int ModelBaseBits;
        internal int[]? WidthBits;
        internal bool HasAdditionalUv;
        internal SceneAdditionalUvs? AdditionalUvs;
        internal ID3D12Resource? Expanded;
        internal ID3D12Resource? ModernOutline;
        internal ID3D12Resource? WidthSource;
        internal bool HasModern;
        internal bool HasWidthSource;
    }

    private sealed class TemporalHistoryRecord
    {
        internal SceneSnapshot? Snapshot;
        internal ID3D12Resource? SurfaceVertices;
        internal OriginalOutlineData? Outline;
        internal OriginalOutlineOptions? OutlineOptions;
        internal IReadOnlyList<OriginalFrameMaterialFlags>? Materials;
        internal ID3D12Resource? OriginalExpanded;
        internal ID3D12Resource? ModernExpanded;
        internal ID3D12Resource? WidthSource;
    }

    private sealed record ComputePipeline(ID3D12RootSignature Root, ID3D12PipelineState State) : IDisposable
    {
        public void Dispose()
        {
            State.Dispose();
            Root.Dispose();
        }
    }

    private readonly D3D12GpuRuntime runtime;
    private readonly D3D12GpuCache cache;
    private readonly ConditionalWeakTable<SceneSkinningModel, StaticModelGpu> modelCache = new();
    private readonly SkinSlotRecord?[] skinSlots = new SkinSlotRecord?[D3D12SsaaGiMemoryBudget.MaximumInFlightFrames];
    private readonly OutlineSlotState?[] originalOutlineSlots = new OutlineSlotState?[D3D12SsaaGiMemoryBudget.MaximumInFlightFrames];
    private readonly OutlineSlotState?[] modernOutlineSlots = new OutlineSlotState?[D3D12SsaaGiMemoryBudget.MaximumInFlightFrames];
    private readonly TemporalHistoryRecord?[] retainedTemporalSlots = new TemporalHistoryRecord?[2];
    private int retainedTemporalCursor;

    private ComputePipeline? skinPipeline;
    private ComputePipeline? outlinePipeline;
    private ComputePipeline? temporalPipeline;
    private ComputePipeline? rayGiBuildPipeline;
    private ID3D12Resource? dummyBuffer;
    private TopologyMaterialTableGpu? cachedTriangleMaterials;

    private long skinDispatches, skippedSkinRanges, outlineDispatches, rayGiTriangleDispatches;
    private long dynamicUploadBytes, staticUploadBytes;
    private ulong nextSkinVersion;
    private bool disposed;

    internal D3D12GpuSkinning(D3D12GpuRuntime runtime, D3D12GpuCache cache)
    {
        this.runtime = runtime;
        this.cache = cache;
    }

    internal D3D12GpuSkinningStatistics Statistics => new(
        skinDispatches, skippedSkinRanges, outlineDispatches, rayGiTriangleDispatches, dynamicUploadBytes, staticUploadBytes);

    internal static Vector2 EffectiveUv(SceneSnapshot scene, int vertex)
    {
        var baseUv = scene.StaticVertexView.GetVertex(vertex).Uv;
        if (!scene.HasDeferredDeformation) return baseUv;
        var ranges = scene.DeformationRanges;
        for (int r = 0; r < ranges.Count; r++)
        {
            var range = ranges[r];
            if (vertex < range.Start || vertex >= range.Start + range.Count) continue;
            if (range.Deformation.Morphs is { } morphs)
            {
                int local = vertex - range.Start;
                int idx = morphs.Indices.BinarySearch(local);
                if (idx >= 0) return baseUv + morphs.Uvs[idx];
            }
            break;
        }
        return baseUv;
    }

    internal static bool HaveSameBaseUvs(SceneSnapshot a, SceneSnapshot b)
    {
        if (a.VertexCount != b.VertexCount) return false;
        if (!a.HasDeferredDeformation && !b.HasDeferredDeformation)
        {
            for (int chunk = 0; chunk < a.VertexChunkCount; chunk++)
            {
                var ca = a.GetVertexChunk(chunk);
                var cb = b.GetVertexChunk(chunk);
                if (D3D12ImmutableGeometry.SameStorage(ca, cb)) continue;
                for (int i = 0; i < ca.Length; i++)
                    if (ca[i].Uv != cb[i].Uv) return false;
            }
            return true;
        }
        var sa = a.StaticVertexView;
        var sb = b.StaticVertexView;
        if (ReferenceEquals(sa.VertexRevision, sb.VertexRevision))
        {
            var ra = a.DeformationRanges;
            var rb = b.DeformationRanges;
            if (ra.Count == rb.Count)
            {
                bool sameTopology = true;
                for (int i = 0; i < ra.Count; i++)
                {
                    if (ra[i].Start != rb[i].Start || ra[i].Count != rb[i].Count) { sameTopology = false; break; }
                }
                if (sameTopology)
                {
                    for (int i = 0; i < ra.Count; i++)
                    {
                        var ma = ra[i].Deformation.Morphs;
                        var mb = rb[i].Deformation.Morphs;
                        if (ReferenceEquals(ma, mb)) continue;
                        if (!SameMorphUvs(ma, mb)) return false;
                    }
                    return true;
                }
            }
        }
        for (int chunk = 0; chunk < sa.VertexChunkCount; chunk++)
        {
            var ca = sa.GetVertexChunk(chunk);
            var cb = sb.GetVertexChunk(chunk);
            int chunkStart = chunk * OwnedVertexChunks<SceneVertex>.ChunkSize;
            int chunkEnd = chunkStart + ca.Length;
            if (D3D12ImmutableGeometry.SameStorage(ca, cb)
                && !ChunkOverlapsMorphUvs(a.DeformationRanges, chunkStart, chunkEnd)
                && !ChunkOverlapsMorphUvs(b.DeformationRanges, chunkStart, chunkEnd))
                continue;
            for (int i = 0; i < ca.Length; i++)
            {
                int v = chunkStart + i;
                if (EffectiveUv(a, v) != EffectiveUv(b, v)) return false;
            }
        }
        return true;
    }

    private static bool SameMorphUvs(SceneMorphDeltas? a, SceneMorphDeltas? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null) return AllZeroUvs(b!);
        if (b is null) return AllZeroUvs(a);
        var ia = a.Indices; var ib = b.Indices;
        var ua = a.Uvs; var ub = b.Uvs;
        int pa = 0, pb = 0;
        while (pa < ia.Length && pb < ib.Length)
        {
            int va = ia[pa], vb = ib[pb];
            if (va == vb) { if (ua[pa] != ub[pb]) return false; pa++; pb++; }
            else if (va < vb) { if (ua[pa] != Vector2.Zero) return false; pa++; }
            else { if (ub[pb] != Vector2.Zero) return false; pb++; }
        }
        while (pa < ia.Length) { if (ua[pa++] != Vector2.Zero) return false; }
        while (pb < ib.Length) { if (ub[pb++] != Vector2.Zero) return false; }
        return true;
    }

    private static bool AllZeroUvs(SceneMorphDeltas m)
    {
        foreach (var uv in m.Uvs) if (uv != Vector2.Zero) return false;
        return true;
    }

    private static bool ChunkOverlapsMorphUvs(IReadOnlyList<SceneDeformationRange> ranges, int start, int end)
    {
        for (int i = 0; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r.Start + r.Count <= start || r.Start >= end) continue;
            if (r.Deformation.Morphs is not null) return true;
        }
        return false;
    }

    internal void Skin(ID3D12Resource vb, SceneSnapshot scene, bool staticCopiedOrReplaced)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!runtime.IsRecording) throw new InvalidOperationException("GPU skinning requires an open GPU recording.");
        var ranges = scene.DeformationRanges;
        int slot = runtime.SlotIndex;
        var prior = skinSlots[slot];
        if (ranges.Count == 0)
        {
            if (staticCopiedOrReplaced && prior is not null)
            {
                skinSlots[slot] = null;
                runtime.OnAbort(() =>
                {
                    if (skinSlots[slot] is null) skinSlots[slot] = prior;
                });
            }
            return;
        }
        bool canComparePrior = !staticCopiedOrReplaced && prior is not null && ReferenceEquals(prior.Buffer, vb)
            && prior.Ranges.Length == ranges.Count;

        var pending = new bool[ranges.Count];
        int dispatchCount = 0;
        for (int i = 0; i < ranges.Count; i++)
        {
            var r = ranges[i];
            bool same = canComparePrior
                && prior!.Ranges[i].Start == r.Start
                && prior.Ranges[i].Count == r.Count
                && prior.Ranges[i].World == r.World
                && prior.Ranges[i].Deformation.HasSameInputs(r.Deformation);
            pending[i] = !same;
            if (same) skippedSkinRanges++;
            else dispatchCount++;
        }

        if (dispatchCount == 0) return;

        EnsureSkinPipeline();
        var dummyAddr = EnsureDummyBuffer().GPUVirtualAddress;
        var commands = runtime.Commands;
        commands.ResourceBarrierTransition(vb, ResourceStates.VertexAndConstantBuffer, ResourceStates.UnorderedAccess);
        commands.SetComputeRootSignature(skinPipeline!.Root);
        commands.SetPipelineState(skinPipeline.State);
        commands.SetComputeRootUnorderedAccessView(11, vb.GPUVirtualAddress);

        for (int i = 0; i < ranges.Count; i++)
        {
            if (!pending[i]) continue;
            var range = ranges[i];
            var def = range.Deformation;
            var model = def.Model;
            var modelGpu = GetOrUploadModel(model);

            var skinAlloc = StageBytes(MemoryMarshal.AsBytes(def.SkinMatrices));
            ulong sdefRotAddr = model.HasSdef ? StageBytes(MemoryMarshal.AsBytes(def.SdefRotations)).GpuAddress : dummyAddr;
            ulong qdefRealAddr = model.HasQdef ? StageBytes(MemoryMarshal.AsBytes(def.QdefReal)).GpuAddress : dummyAddr;
            ulong qdefDualAddr = model.HasQdef ? StageBytes(MemoryMarshal.AsBytes(def.QdefDual)).GpuAddress : dummyAddr;

            var morphs = def.Morphs;
            uint morphCount = morphs is not null ? (uint)morphs.Indices.Length : 0u;
            ulong morphIdxAddr = dummyAddr, morphPosAddr = dummyAddr, morphUvAddr = dummyAddr;
            if (morphCount > 0)
            {
                morphIdxAddr = StageBytes(MemoryMarshal.AsBytes(morphs!.Indices)).GpuAddress;
                morphPosAddr = StageBytes(MemoryMarshal.AsBytes(morphs.Positions)).GpuAddress;
                morphUvAddr = StageBytes(MemoryMarshal.AsBytes(morphs.Uvs)).GpuAddress;
            }

            bool hasWorld = range.World != Matrix4x4.Identity;
            Matrix4x4 normalWorld = Matrix4x4.Identity;
            if (hasWorld)
            {
                if (!Matrix4x4.Invert(range.World, out var inverse))
                    throw new ArgumentException("Deformation World must be invertible.");
                normalWorld = Matrix4x4.Transpose(inverse);
            }

            var constants = new SkinConstants
            {
                RangeStart = (uint)range.Start,
                VertexCount = (uint)range.Count,
                MorphCount = morphCount,
                HasSdef = model.HasSdef ? 1u : 0u,
                HasQdef = model.HasQdef ? 1u : 0u,
                HasWorld = hasWorld ? 1u : 0u,
                World = range.World,
                NormalWorld = normalWorld,
            };
            var cbAlloc = StageStruct(in constants);

            commands.SetComputeRootConstantBufferView(0, cbAlloc);
            commands.SetComputeRootShaderResourceView(1, modelGpu.RestVertices.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(2, modelGpu.Bindings.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(3, modelGpu.Sdef?.GPUVirtualAddress ?? dummyAddr);
            commands.SetComputeRootShaderResourceView(4, skinAlloc.GpuAddress);
            commands.SetComputeRootShaderResourceView(5, sdefRotAddr);
            commands.SetComputeRootShaderResourceView(6, qdefRealAddr);
            commands.SetComputeRootShaderResourceView(7, qdefDualAddr);
            commands.SetComputeRootShaderResourceView(8, morphIdxAddr);
            commands.SetComputeRootShaderResourceView(9, morphPosAddr);
            commands.SetComputeRootShaderResourceView(10, morphUvAddr);

            int groups = (range.Count + ThreadsPerGroup - 1) / ThreadsPerGroup;
            commands.Dispatch(groups, 1, 1);
            skinDispatches++;
        }

        commands.ResourceBarrierUnorderedAccessView(vb);
        commands.ResourceBarrierTransition(vb, ResourceStates.UnorderedAccess, ResourceStates.VertexAndConstantBuffer);

        var nextRecords = new (int Start, int Count, SceneDeformation Deformation, Matrix4x4 World)[ranges.Count];
        for (int i = 0; i < ranges.Count; i++)
            nextRecords[i] = (ranges[i].Start, ranges[i].Count, ranges[i].Deformation, ranges[i].World);

        var nextSlot = new SkinSlotRecord(vb, nextRecords, ++nextSkinVersion);
        skinSlots[slot] = nextSlot;
        runtime.OnAbort(() =>
        {
            if (ReferenceEquals(skinSlots[slot], nextSlot)) skinSlots[slot] = prior;
        });
    }

    internal (ID3D12Resource Stream, ID3D12Resource? WidthSource, ID3D12Resource ExpandedRaw) GetOutlineStreams(
        OriginalFrameScene frame,
        ID3D12Resource vb,
        bool modern,
        bool needWidthSource,
        string? streamPrefix = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!runtime.IsRecording) throw new InvalidOperationException("GPU outline expansion requires an open GPU recording.");
        var data = frame.Outline ?? throw new ArgumentException("Outline data is required.");
        var options = frame.OutlineOptions ?? throw new ArgumentException("Outline options are required.");
        var scene = frame.Surface.Snapshot;

        float modelBase = OriginalOutlineMath.ComputeModelBase(options);
        int modelBaseBits = BitConverter.SingleToInt32Bits(modelBase);
        var widths = new float[data.Materials.Count];
        var widthBits = new int[widths.Length];
        for (int i = 0; i < widths.Length; i++)
        {
            if (modern && frame.Materials[i].CharacterOutlineStyle is { } style)
                CharacterOutlineMath.Validate(style);
            float w = modern ? (frame.Materials[i].CharacterOutlineStyle?.Width ?? data.Materials[i].Width) : data.Materials[i].Width;
            widths[i] = w;
            widthBits[i] = BitConverter.SingleToInt32Bits(w);
        }

        var staticOutline = data.StaticView;
        var staticRevision = staticOutline.VertexRevision;
        bool hasAdditionalUv = modern && OriginalStyleHelpers.HasSubTexture(frame);
        var additionalUvs = hasAdditionalUv ? scene.AdditionalUvs ?? throw new ArgumentException("SubTexture outline requires UV1.") : null;

        var slots = modern ? modernOutlineSlots : originalOutlineSlots;
        int slot = runtime.SlotIndex;
        var prior = streamPrefix is null ? slots[slot] : null;
        ulong? currentSkinVersion = skinSlots[slot] is { } sr && ReferenceEquals(sr.Buffer, vb) ? sr.Version : null;

        if (prior is not null
            && ReferenceEquals(prior.SurfaceBuffer, vb)
            && ReferenceEquals(prior.StaticOutlineRevision, staticRevision)
            && prior.SkinVersion == currentSkinVersion
            && (scene.DeformationRanges.Count == 0 || currentSkinVersion is not null)
            && prior.ModelBaseBits == modelBaseBits
            && SameDeformations(prior.Deformations, scene.DeformationRanges)
            && prior.WidthBits is not null && prior.WidthBits.AsSpan().SequenceEqual(widthBits)
            && prior.HasModern == modern
            && (!needWidthSource || prior.HasWidthSource)
            && (!modern || (prior.HasAdditionalUv == hasAdditionalUv && ReferenceEquals(prior.AdditionalUvs, additionalUvs)))
            && prior.Expanded is not null
            && (!modern || prior.ModernOutline is not null)
            && (!needWidthSource || prior.WidthSource is not null))
        {
            return (modern ? prior.ModernOutline! : prior.Expanded!, needWidthSource ? prior.WidthSource : null, prior.Expanded!);
        }

        EnsureOutlinePipeline();
        string prefix = streamPrefix ?? (modern ? "gpu-modern-outline" : "gpu-original-outline");
        var staticOutlineGpu = cache.StaticOutlineBuffer(prefix + ":static", staticOutline, out _);

        int vertexCount = data.VertexCount;
        var expandedBuf = cache.WritableGpuBuffer(prefix + ":expanded", vertexCount, 16, out var expandedState, out _);
        ResourceStates widthSrcState = ResourceStates.Common, modernState = ResourceStates.Common;
        ID3D12Resource? widthSourceBuf = needWidthSource
            ? cache.WritableGpuBuffer(prefix + ":width-source", vertexCount, 16, out widthSrcState, out _)
            : null;
        ID3D12Resource? modernBuf = modern
            ? cache.WritableGpuBuffer(prefix + ":modern-stream", vertexCount, 52, out modernState, out _)
            : null;

        var commands = runtime.Commands;
        if (expandedState != ResourceStates.UnorderedAccess)
            commands.ResourceBarrierTransition(expandedBuf, expandedState, ResourceStates.UnorderedAccess);
        if (needWidthSource && widthSrcState != ResourceStates.UnorderedAccess)
            commands.ResourceBarrierTransition(widthSourceBuf!, widthSrcState, ResourceStates.UnorderedAccess);
        if (modern && modernState != ResourceStates.UnorderedAccess)
            commands.ResourceBarrierTransition(modernBuf!, modernState, ResourceStates.UnorderedAccess);

        // Transition input SRVs to NonPixelShaderResource cleanly and restore right after.
        commands.ResourceBarrierTransition(vb, ResourceStates.VertexAndConstantBuffer, ResourceStates.NonPixelShaderResource);
        commands.ResourceBarrierTransition(staticOutlineGpu, ResourceStates.VertexAndConstantBuffer, ResourceStates.NonPixelShaderResource);

        var dummy = EnsureDummyBuffer();
        var dummyAddr = dummy.GPUVirtualAddress;

        ulong uv1Addr = dummyAddr;
        if (hasAdditionalUv && additionalUvs is not null)
        {
            var uvGpu = cache.BufferByIdentity("original-additional-uv", MemoryMarshal.AsBytes(additionalUvs.Vertices), ResourceStates.VertexAndConstantBuffer, additionalUvs);
            commands.ResourceBarrierTransition(uvGpu, ResourceStates.VertexAndConstantBuffer, ResourceStates.NonPixelShaderResource);
            uv1Addr = uvGpu.GPUVirtualAddress;
        }

        Span<GpuRangeBounds> rangeBounds = scene.DeformationRanges.Count <= 32
            ? stackalloc GpuRangeBounds[Math.Max(1, scene.DeformationRanges.Count)]
            : new GpuRangeBounds[scene.DeformationRanges.Count];
        for (int i = 0; i < scene.DeformationRanges.Count; i++)
        {
            var r = scene.DeformationRanges[i];
            rangeBounds[i] = new((uint)r.Start, (uint)(r.Start + r.Count));
        }
        ulong rangesAddr = scene.DeformationRanges.Count > 0
            ? StageBytes(MemoryMarshal.AsBytes(rangeBounds[..scene.DeformationRanges.Count])).GpuAddress
            : dummyAddr;
        ulong widthsAddr = StageBytes(MemoryMarshal.AsBytes(widths.AsSpan())).GpuAddress;

        var cb = new OutlineExpandConstants
        {
            VertexCount = (uint)vertexCount,
            RangeCount = (uint)scene.DeformationRanges.Count,
            ModelBase = modelBase,
            WriteModern = modern ? 1u : 0u,
            WriteWidthSource = needWidthSource ? 1u : 0u,
            HasAdditionalUv = hasAdditionalUv ? 1u : 0u,
        };
        ulong cbAddr = StageStruct(in cb);

        var dummyUav = EnsureDummyUavBuffer();
        commands.SetComputeRootSignature(outlinePipeline!.Root);
        commands.SetPipelineState(outlinePipeline.State);
        commands.SetComputeRootConstantBufferView(0, cbAddr);
        commands.SetComputeRootShaderResourceView(1, vb.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(2, staticOutlineGpu.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(3, rangesAddr);
        commands.SetComputeRootShaderResourceView(4, widthsAddr);
        commands.SetComputeRootShaderResourceView(5, uv1Addr);
        commands.SetComputeRootUnorderedAccessView(6, expandedBuf.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(7, widthSourceBuf?.GPUVirtualAddress ?? dummyUav.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(8, modernBuf?.GPUVirtualAddress ?? dummyUav.GPUVirtualAddress);

        commands.Dispatch((vertexCount + ThreadsPerGroup - 1) / ThreadsPerGroup, 1, 1);
        outlineDispatches++;

        commands.ResourceBarrierUnorderedAccessView(expandedBuf);
        commands.ResourceBarrierTransition(expandedBuf, ResourceStates.UnorderedAccess, ResourceStates.VertexAndConstantBuffer);
        cache.SetWritableGpuBufferState(prefix + ":expanded", ResourceStates.VertexAndConstantBuffer);

        if (needWidthSource)
        {
            commands.ResourceBarrierUnorderedAccessView(widthSourceBuf!);
            commands.ResourceBarrierTransition(widthSourceBuf!, ResourceStates.UnorderedAccess, ResourceStates.VertexAndConstantBuffer);
            cache.SetWritableGpuBufferState(prefix + ":width-source", ResourceStates.VertexAndConstantBuffer);
        }
        if (modern)
        {
            commands.ResourceBarrierUnorderedAccessView(modernBuf!);
            commands.ResourceBarrierTransition(modernBuf!, ResourceStates.UnorderedAccess, ResourceStates.VertexAndConstantBuffer);
            cache.SetWritableGpuBufferState(prefix + ":modern-stream", ResourceStates.VertexAndConstantBuffer);
        }

        commands.ResourceBarrierTransition(vb, ResourceStates.NonPixelShaderResource, ResourceStates.VertexAndConstantBuffer);
        commands.ResourceBarrierTransition(staticOutlineGpu, ResourceStates.NonPixelShaderResource, ResourceStates.VertexAndConstantBuffer);
        if (hasAdditionalUv && additionalUvs is not null)
        {
            var uvGpu = cache.BufferByIdentity("original-additional-uv", MemoryMarshal.AsBytes(additionalUvs.Vertices), ResourceStates.VertexAndConstantBuffer, additionalUvs);
            commands.ResourceBarrierTransition(uvGpu, ResourceStates.NonPixelShaderResource, ResourceStates.VertexAndConstantBuffer);
        }

        if (streamPrefix is null)
        {
            var nextState = new OutlineSlotState
            {
                SurfaceBuffer = vb,
                StaticOutlineRevision = staticRevision,
                SkinVersion = currentSkinVersion,
                Deformations = scene.DeformationRanges.Select(r => (r.Start, r.Count, r.Deformation, r.World)).ToArray(),
                ModelBaseBits = modelBaseBits,
                WidthBits = widthBits,
                HasAdditionalUv = hasAdditionalUv,
                AdditionalUvs = additionalUvs,
                Expanded = expandedBuf,
                ModernOutline = modernBuf,
                WidthSource = widthSourceBuf,
                HasModern = modern,
                HasWidthSource = needWidthSource,
            };
            slots[slot] = nextState;
            runtime.OnAbort(() =>
            {
                if (ReferenceEquals(slots[slot], nextState)) slots[slot] = prior;
            });
        }

        return (modern ? modernBuf! : expandedBuf, widthSourceBuf, expandedBuf);
    }

    private long rayGiLastFrameId = -1;
    private ID3D12Resource? rayGiLastVb, rayGiLastIb, rayGiLastTriBuf, rayGiLastPosBuf;
    private Matrix4x4 rayGiLastWorld;

    internal (ID3D12Resource Triangles, ID3D12Resource BlasPositions) BuildRayGiTriangles(
        OriginalFrameScene frame,
        ID3D12Resource vb,
        ID3D12Resource ib)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!runtime.IsRecording) throw new InvalidOperationException("GPU Ray GI triangle build requires an open GPU recording.");
        var scene = frame.Surface.Snapshot;
        int triangleCount = scene.Indices.Length / 3;
        if (triangleCount == 0) throw new InvalidOperationException("Ray GI requires at least one triangle.");

        if (rayGiLastFrameId == runtime.FrameId && ReferenceEquals(rayGiLastVb, vb) && ReferenceEquals(rayGiLastIb, ib)
            && rayGiLastWorld == scene.World && rayGiLastTriBuf is not null && rayGiLastPosBuf is not null)
            return (rayGiLastTriBuf, rayGiLastPosBuf);

        EnsureRayGiBuildPipeline();
        var materialTable = GetOrUploadTriangleMaterialTable(scene);

        var trianglesBuf = cache.WritableGpuBuffer("gpu-raygi:triangles", triangleCount, 160, out var triState, out _);
        var positionsBuf = cache.WritableGpuBuffer("gpu-raygi:blas-positions", triangleCount * 3, 12, out var posState, out _);

        var commands = runtime.Commands;
        if (triState != ResourceStates.UnorderedAccess)
            commands.ResourceBarrierTransition(trianglesBuf, triState, ResourceStates.UnorderedAccess);
        if (posState != ResourceStates.UnorderedAccess)
            commands.ResourceBarrierTransition(positionsBuf, posState, ResourceStates.UnorderedAccess);

        commands.ResourceBarrierTransition(vb, ResourceStates.VertexAndConstantBuffer, ResourceStates.NonPixelShaderResource);
        commands.ResourceBarrierTransition(ib, ResourceStates.IndexBuffer, ResourceStates.NonPixelShaderResource);

        bool hasWorld = scene.World != Matrix4x4.Identity;
        Matrix4x4 normalWorld = Matrix4x4.Identity;
        if (hasWorld)
        {
            if (!Matrix4x4.Invert(scene.World, out var inverse))
                throw new ArgumentException("Scene World must be invertible.");
            normalWorld = Matrix4x4.Transpose(inverse);
        }

        var constants = new RayGiBuildConstants
        {
            TriangleCount = (uint)triangleCount,
            HasWorld = hasWorld ? 1u : 0u,
            World = scene.World,
            NormalWorld = normalWorld,
        };
        ulong cbAddr = StageStruct(in constants);

        commands.SetComputeRootSignature(rayGiBuildPipeline!.Root);
        commands.SetPipelineState(rayGiBuildPipeline.State);
        commands.SetComputeRootConstantBufferView(0, cbAddr);
        commands.SetComputeRootShaderResourceView(1, vb.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(2, ib.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(3, materialTable.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(4, trianglesBuf.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(5, positionsBuf.GPUVirtualAddress);

        commands.Dispatch((triangleCount + ThreadsPerGroup - 1) / ThreadsPerGroup, 1, 1);
        rayGiTriangleDispatches++;

        commands.ResourceBarrierUnorderedAccessView(trianglesBuf);
        commands.ResourceBarrierUnorderedAccessView(positionsBuf);
        commands.ResourceBarrierTransition(trianglesBuf, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        commands.ResourceBarrierTransition(positionsBuf, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        cache.SetWritableGpuBufferState("gpu-raygi:triangles", ResourceStates.NonPixelShaderResource);
        cache.SetWritableGpuBufferState("gpu-raygi:blas-positions", ResourceStates.NonPixelShaderResource);

        commands.ResourceBarrierTransition(vb, ResourceStates.NonPixelShaderResource, ResourceStates.VertexAndConstantBuffer);
        commands.ResourceBarrierTransition(ib, ResourceStates.NonPixelShaderResource, ResourceStates.IndexBuffer);

        rayGiLastFrameId = runtime.FrameId;
        rayGiLastVb = vb;
        rayGiLastIb = ib;
        rayGiLastWorld = scene.World;
        rayGiLastTriBuf = trianglesBuf;
        rayGiLastPosBuf = positionsBuf;
        runtime.OnAbort(() =>
        {
            if (rayGiLastFrameId == runtime.FrameId) rayGiLastFrameId = -1;
        });

        return (trianglesBuf, positionsBuf);
    }

    internal ID3D12Resource PackTemporalBuffer(
        string streamName,
        int vertexCount,
        int stride,
        uint mode,
        ID3D12Resource currA,
        ResourceStates currAState,
        ID3D12Resource prevA,
        ResourceStates prevAState,
        ID3D12Resource? auxSurface = null,
        ResourceStates auxSurfaceState = ResourceStates.VertexAndConstantBuffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!runtime.IsRecording) throw new InvalidOperationException("Temporal buffer packing requires an open GPU recording.");
        EnsureTemporalPipeline();

        var outBuf = cache.WritableGpuBuffer(streamName, vertexCount, stride, out var outState, out _);
        var commands = runtime.Commands;
        if (outState != ResourceStates.UnorderedAccess)
            commands.ResourceBarrierTransition(outBuf, outState, ResourceStates.UnorderedAccess);

        bool samePrev = ReferenceEquals(currA, prevA);
        bool sameAuxA = ReferenceEquals(auxSurface, currA);
        bool sameAuxPrev = ReferenceEquals(auxSurface, prevA);
        if (currAState != ResourceStates.NonPixelShaderResource)
            commands.ResourceBarrierTransition(currA, currAState, ResourceStates.NonPixelShaderResource);
        if (!samePrev && prevAState != ResourceStates.NonPixelShaderResource)
            commands.ResourceBarrierTransition(prevA, prevAState, ResourceStates.NonPixelShaderResource);
        if (auxSurface is not null && !sameAuxA && !sameAuxPrev && auxSurfaceState != ResourceStates.NonPixelShaderResource)
            commands.ResourceBarrierTransition(auxSurface, auxSurfaceState, ResourceStates.NonPixelShaderResource);

        var cb = new TemporalPackConstants { VertexCount = (uint)vertexCount, Mode = mode };
        ulong cbAddr = StageStruct(in cb);

        commands.SetComputeRootSignature(temporalPipeline!.Root);
        commands.SetPipelineState(temporalPipeline.State);
        commands.SetComputeRootConstantBufferView(0, cbAddr);
        commands.SetComputeRootShaderResourceView(1, currA.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(2, prevA.GPUVirtualAddress);
        commands.SetComputeRootShaderResourceView(3, (auxSurface ?? EnsureDummyBuffer()).GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(4, outBuf.GPUVirtualAddress);

        commands.Dispatch((vertexCount + ThreadsPerGroup - 1) / ThreadsPerGroup, 1, 1);

        commands.ResourceBarrierUnorderedAccessView(outBuf);
        commands.ResourceBarrierTransition(outBuf, ResourceStates.UnorderedAccess, ResourceStates.VertexAndConstantBuffer);
        cache.SetWritableGpuBufferState(streamName, ResourceStates.VertexAndConstantBuffer);

        if (currAState != ResourceStates.NonPixelShaderResource)
            commands.ResourceBarrierTransition(currA, ResourceStates.NonPixelShaderResource, currAState);
        if (!samePrev && prevAState != ResourceStates.NonPixelShaderResource)
            commands.ResourceBarrierTransition(prevA, ResourceStates.NonPixelShaderResource, prevAState);
        if (auxSurface is not null && !sameAuxA && !sameAuxPrev && auxSurfaceState != ResourceStates.NonPixelShaderResource)
            commands.ResourceBarrierTransition(auxSurface, ResourceStates.NonPixelShaderResource, auxSurfaceState);

        return outBuf;
    }

    internal ID3D12Resource? TryResolveSnapshotVerticesOnGpu(SceneSnapshot snapshot, string scratchStream)
    {
        if (!snapshot.HasDeferredDeformation) return null;
        if (TryFindRetainedTemporalSnapshot(snapshot, out var record) && record!.SurfaceVertices is not null)
            return record.SurfaceVertices;

        var vb = cache.SkinnedVertexBuffer(scratchStream, snapshot.StaticVertexView, out bool wrote);
        Skin(vb, snapshot, wrote);
        return vb;
    }

    internal (ID3D12Resource? OriginalExpanded, ID3D12Resource? ModernExpanded, ID3D12Resource? WidthSource) ResolveTemporalOutlineBuffers(
        OriginalFrameScene frame,
        ID3D12Resource surfaceVb,
        bool needOriginal,
        bool needModern,
        bool needWidthSource,
        string prefix)
    {
        if (TryFindRetainedTemporalFrame(frame, out var record) && record is not null)
        {
            if ((!needOriginal || record.OriginalExpanded is not null)
                && (!needModern || record.ModernExpanded is not null)
                && (!needWidthSource || record.WidthSource is not null))
                return (record.OriginalExpanded, record.ModernExpanded, record.WidthSource);
        }

        ID3D12Resource? origExp = null, modExp = null, widthSrc = null;
        if (needOriginal)
        {
            var res = GetOutlineStreams(frame, surfaceVb, modern: false, needWidthSource: needWidthSource, streamPrefix: prefix + ":orig");
            origExp = res.ExpandedRaw;
            widthSrc = res.WidthSource;
        }
        if (needModern)
        {
            var res = GetOutlineStreams(frame, surfaceVb, modern: true, needWidthSource: needWidthSource && widthSrc is null, streamPrefix: prefix + ":mod");
            modExp = res.ExpandedRaw;
            widthSrc ??= res.WidthSource;
        }
        return (origExp, modExp, widthSrc);
    }

    internal void CaptureTemporalSnapshot(
        OriginalFrameScene frame,
        ID3D12Resource surfaceVb,
        ID3D12Resource? origExpanded,
        ID3D12Resource? modExpanded,
        ID3D12Resource? widthSource)
    {
        if (!runtime.IsRecording) return;
        var scene = frame.Surface.Snapshot;
        int slotIdx = retainedTemporalCursor & 1;
        retainedTemporalCursor++;

        ID3D12Resource CopyStatic(string name, ID3D12Resource src, int count, int stride, ResourceStates srcState)
        {
            var dst = cache.WritableGpuBuffer(name + ":" + slotIdx, count, stride, out var dstState, out _);
            var cmds = runtime.Commands;
            if (dstState != ResourceStates.CopyDest)
                cmds.ResourceBarrierTransition(dst, dstState, ResourceStates.CopyDest);
            cmds.ResourceBarrierTransition(src, srcState, ResourceStates.CopySource);
            cmds.CopyBufferRegion(dst, 0, src, 0, checked((ulong)count * (ulong)stride));
            cmds.ResourceBarrierTransition(src, ResourceStates.CopySource, srcState);
            cmds.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.VertexAndConstantBuffer);
            cache.SetWritableGpuBufferState(name + ":" + slotIdx, ResourceStates.VertexAndConstantBuffer);
            return dst;
        }

        int vc = scene.VertexCount;
        var savedSurface = CopyStatic("temporal-hist-vb", surfaceVb, vc, 32, ResourceStates.VertexAndConstantBuffer);
        var savedOrig = origExpanded is not null ? CopyStatic("temporal-hist-orig", origExpanded, vc, 16, ResourceStates.VertexAndConstantBuffer) : null;
        var savedMod = modExpanded is not null ? CopyStatic("temporal-hist-mod", modExpanded, vc, 16, ResourceStates.VertexAndConstantBuffer) : null;
        var savedWidth = widthSource is not null ? CopyStatic("temporal-hist-ws", widthSource, vc, 16, ResourceStates.VertexAndConstantBuffer) : null;

        var prevRecord = retainedTemporalSlots[slotIdx];
        var nextRecord = new TemporalHistoryRecord
        {
            Snapshot = scene,
            SurfaceVertices = savedSurface,
            Outline = frame.Outline,
            OutlineOptions = frame.OutlineOptions,
            Materials = frame.Materials,
            OriginalExpanded = savedOrig,
            ModernExpanded = savedMod,
            WidthSource = savedWidth,
        };
        retainedTemporalSlots[slotIdx] = nextRecord;
        runtime.OnAbort(() =>
        {
            if (ReferenceEquals(retainedTemporalSlots[slotIdx], nextRecord))
                retainedTemporalSlots[slotIdx] = prevRecord;
        });
    }

    private bool TryFindRetainedTemporalSnapshot(SceneSnapshot snapshot, out TemporalHistoryRecord? record)
    {
        for (int i = 0; i < retainedTemporalSlots.Length; i++)
        {
            if (retainedTemporalSlots[i] is { } r && ReferenceEquals(r.Snapshot, snapshot))
            {
                record = r;
                return true;
            }
        }
        record = null;
        return false;
    }

    private bool TryFindRetainedTemporalFrame(OriginalFrameScene frame, out TemporalHistoryRecord? record)
    {
        for (int i = 0; i < retainedTemporalSlots.Length; i++)
        {
            if (retainedTemporalSlots[i] is { } r
                && ReferenceEquals(r.Snapshot, frame.Surface.Snapshot)
                && ReferenceEquals(r.Outline, frame.Outline)
                && Equals(r.OutlineOptions, frame.OutlineOptions)
                && ReferenceEquals(r.Materials, frame.Materials))
            {
                record = r;
                return true;
            }
        }
        record = null;
        return false;
    }

    private StaticModelGpu GetOrUploadModel(SceneSkinningModel model)
    {
        if (modelCache.TryGetValue(model, out var cached)) return cached;
        var rest = UploadImmutableStatic(MemoryMarshal.AsBytes(model.RestVertices));
        ID3D12Resource? bindings = null, sdef = null;
        try
        {
            bindings = UploadImmutableStatic(MemoryMarshal.AsBytes(model.Bindings));
            if (model.HasSdef)
                sdef = UploadImmutableStatic(MemoryMarshal.AsBytes(model.Sdef));
        }
        catch
        {
            sdef?.Dispose();
            bindings?.Dispose();
            rest.Dispose();
            throw;
        }
        var created = new StaticModelGpu(rest, bindings, sdef);
        modelCache.Add(model, created);
        runtime.OnAbort(() =>
        {
            if (modelCache.TryGetValue(model, out var current) && ReferenceEquals(current, created))
            {
                modelCache.Remove(model);
                created.Dispose();
            }
        });
        return created;
    }

    private ID3D12Resource GetOrUploadTriangleMaterialTable(SceneSnapshot scene)
    {
        var idxId = new D3D12IndexStreamIdentity(scene);
        if (cachedTriangleMaterials is { } existing && existing.IndexIdentity.Equals(idxId)
            && existing.MaterialRanges.Length == scene.Materials.Count)
        {
            bool match = true;
            for (int i = 0; i < existing.MaterialRanges.Length; i++)
            {
                if (existing.MaterialRanges[i].StartIndex != scene.Materials[i].StartIndex
                    || existing.MaterialRanges[i].IndexCount != scene.Materials[i].IndexCount)
                { match = false; break; }
            }
            if (match) return existing.TriangleMaterials;
        }

        int triCount = scene.Indices.Length / 3;
        var ids = new uint[triCount];
        var ranges = new (int StartIndex, int IndexCount)[scene.Materials.Count];
        for (int m = 0; m < scene.Materials.Count; m++)
        {
            var mat = scene.Materials[m];
            ranges[m] = (mat.StartIndex, mat.IndexCount);
            int triStart = mat.StartIndex / 3;
            int triEnd = (mat.StartIndex + mat.IndexCount) / 3;
            ids.AsSpan(triStart, triEnd - triStart).Fill((uint)m);
        }

        var gpu = UploadImmutableStatic(MemoryMarshal.AsBytes(ids.AsSpan()));
        var created = new TopologyMaterialTableGpu(idxId, ranges, gpu);
        var prev = cachedTriangleMaterials;
        cachedTriangleMaterials = created;
        if (prev is not null) runtime.Own(prev);
        runtime.OnAbort(() =>
        {
            if (ReferenceEquals(cachedTriangleMaterials, created))
            {
                cachedTriangleMaterials = null;
                created.Dispose();
            }
        });
        return gpu;
    }

    private ID3D12Resource UploadImmutableStatic(ReadOnlySpan<byte> bytes)
    {
        var gpu = runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Buffer((ulong)bytes.Length), ResourceStates.CopyDest);
        try
        {
            var upload = cache.StageFrameBytes(bytes);
            runtime.Commands.CopyBufferRegion(gpu, 0, upload.Resource, upload.Offset, (ulong)bytes.Length);
            runtime.Commands.ResourceBarrierTransition(gpu, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource);
            runtime.BufferUploads++;
            staticUploadBytes += bytes.Length;
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    private (ulong GpuAddress, D3D12BufferUploadStaging.Allocation Alloc) StageBytes(ReadOnlySpan<byte> bytes)
    {
        var alloc = cache.StageFrameBytes(bytes);
        dynamicUploadBytes += bytes.Length;
        return (alloc.Resource.GPUVirtualAddress + alloc.Offset, alloc);
    }

    private ulong StageStruct<T>(in T value) where T : unmanaged
    {
        var span = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in value), 1));
        dynamicUploadBytes += span.Length;
        return runtime.UploadConstants(span);
    }

    private ID3D12Resource EnsureDummyBuffer()
    {
        if (dummyBuffer is not null) return dummyBuffer;
        var res = runtime.Device.CreateCommittedResource(HeapType.Default, ResourceDescription.Buffer(64), ResourceStates.Common);
        dummyBuffer = res;
        return res;
    }

    private ID3D12Resource? dummyUavBuffer;
    private ID3D12Resource EnsureDummyUavBuffer()
    {
        if (dummyUavBuffer is not null) return dummyUavBuffer;
        var res = runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Buffer(64, ResourceFlags.AllowUnorderedAccess), ResourceStates.Common);
        dummyUavBuffer = res;
        return res;
    }

    private static bool SameDeformations((int Start, int Count, SceneDeformation Deformation, Matrix4x4 World)[]? a, IReadOnlyList<SceneDeformationRange> b)
    {
        if (a is null || a.Length != b.Count) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].Start != b[i].Start || a[i].Count != b[i].Count || a[i].World != b[i].World
                || !a[i].Deformation.HasSameInputs(b[i].Deformation))
                return false;
        }
        return true;
    }

    private DxcShaderCompiler EnsureCompiler() => runtime.GetOrCreateDxcCompiler();

    internal static IEnumerable<DxcShaderWarmupRequest> GetPrewarmRequests(bool outline, bool temporal, bool hardwareGi)
    {
        yield return new(SkinComputeSource, "CSSkinVertices", "cs_6_0");
        if (outline) yield return new(OutlineComputeSource, "CSExpandOutline", "cs_6_0");
        if (temporal) yield return new(TemporalPackSource, "CSPackTemporal", "cs_6_0");
        if (hardwareGi) yield return new(RayGiBuildSource, "CSBuildRayGiTriangles", "cs_6_0");
    }

    private void EnsureSkinPipeline()
    {
        if (skinPipeline is not null) return;
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(2, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(3, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(4, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(5, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(6, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(7, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(8, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(9, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
        ];
        skinPipeline = CreateComputePipeline(SkinComputeSource, "CSSkinVertices", parameters);
    }

    private void EnsureOutlinePipeline()
    {
        if (outlinePipeline is not null) return;
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(2, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(3, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(4, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(1, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(2, 0), ShaderVisibility.All),
        ];
        outlinePipeline = CreateComputePipeline(OutlineComputeSource, "CSExpandOutline", parameters);
    }

    private void EnsureTemporalPipeline()
    {
        if (temporalPipeline is not null) return;
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(2, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
        ];
        temporalPipeline = CreateComputePipeline(TemporalPackSource, "CSPackTemporal", parameters);
    }

    private void EnsureRayGiBuildPipeline()
    {
        if (rayGiBuildPipeline is not null) return;
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(2, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(1, 0), ShaderVisibility.All),
        ];
        rayGiBuildPipeline = CreateComputePipeline(RayGiBuildSource, "CSBuildRayGiTriangles", parameters);
    }

    private ComputePipeline CreateComputePipeline(string source, string entryPoint, RootParameter[] parameters)
    {
        var compiled = EnsureCompiler().CompileCompute(source, entryPoint, "cs_6_0");
        runtime.ShaderCompilations++;
        var root = runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None, parameters), RootSignatureVersion.Version10);
        try
        {
            var pso = runtime.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = root,
                ComputeShader = compiled.Dxil,
            });
            runtime.PipelineCreations++;
            return new(root, pso);
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var pair in modelCache) pair.Value.Dispose();
        cachedTriangleMaterials?.Dispose();
        cachedTriangleMaterials = null;
        dummyUavBuffer?.Dispose();
        dummyUavBuffer = null;
        dummyBuffer?.Dispose();
        dummyBuffer = null;
        rayGiBuildPipeline?.Dispose();
        rayGiBuildPipeline = null;
        temporalPipeline?.Dispose();
        temporalPipeline = null;
        outlinePipeline?.Dispose();
        outlinePipeline = null;
        skinPipeline?.Dispose();
        skinPipeline = null;
    }

    private static string SkinComputeSource => D3D12EmbeddedShaders.ReadWithLineDirective("GpuSkinning.hlsl");

    private static string OutlineComputeSource => D3D12EmbeddedShaders.ReadWithLineDirective("GpuOutlineExpand.hlsl");

    private static string TemporalPackSource => D3D12EmbeddedShaders.ReadWithLineDirective("GpuTemporalPack.hlsl");

    private static string RayGiBuildSource => D3D12EmbeddedShaders.ReadWithLineDirective("GpuRayGiBuildTriangles.hlsl");
}
