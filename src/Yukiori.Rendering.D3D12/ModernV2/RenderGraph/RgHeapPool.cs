// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2.RenderGraph;

/// <summary>Per-recording-slot fence-protected pool of <see cref="ID3D12Heap"/> instances segregated by
/// <see cref="RgHeapCategory"/> so placed resource aliasing works on both ResourceHeapTier.Tier1 and Tier2.
/// Heaps are grown only when required, retired via <see cref="D3D12GpuRuntime.RetireAfterFence"/>, and
/// rolled back cleanly via <see cref="D3D12GpuRuntime.OnAbort"/>.</summary>
internal sealed class RgHeapPool : IDisposable
{
    private const int CategoryCount = 3;

    private sealed class PooledHeap
    {
        public PooledHeap(ID3D12Heap heap, ulong sizeInBytes, ulong alignment)
        {
            Heap = heap;
            SizeInBytes = sizeInBytes;
            Alignment = alignment;
        }

        public ID3D12Heap Heap;
        public ulong SizeInBytes;
        public ulong Alignment;
        public ulong LastFence;
        public long LastFrameId = -1;
        public long LastGraphId = -1;
        public bool HasBeenUsed;
        public readonly List<PlacedEntry> PlacedResources = [];
    }

    internal readonly record struct PlacedResourceKey(
        RgResourceKind Kind,
        ulong Offset,
        ResourceDimension Dimension,
        ulong Alignment,
        ulong Width,
        int Height,
        ushort DepthOrArraySize,
        ushort MipLevels,
        Format Format,
        int SampleCount,
        int SampleQuality,
        TextureLayout Layout,
        ResourceFlags Flags,
        bool HasClearValue,
        bool IsDepthClear,
        Format ClearFormat,
        float Clear0,
        float Clear1,
        float Clear2,
        float Clear3,
        byte ClearStencil);

    internal sealed class PlacedEntry(
        PlacedResourceKey key,
        ID3D12Resource resource,
        ResourceStates currentState,
        long lastFrameId,
        long lastGraphId)
    {
        public readonly PlacedResourceKey Key = key;
        public readonly ID3D12Resource Resource = resource;
        public ResourceStates CurrentState = currentState;
        public long LastFrameId = lastFrameId;
        public long LastGraphId = lastGraphId;
    }

    private readonly D3D12GpuRuntime runtime;
    private readonly List<PooledHeap>[,] slots;
    private readonly object gate = new();
    private bool disposed;

    internal long HeapCreations { get; private set; }
    internal long HeapReuses { get; private set; }

    internal int LiveHeapCount
    {
        get
        {
            lock (gate)
            {
                int total = 0;
                for (int s = 0; s < slots.GetLength(0); s++)
                    for (int c = 0; c < CategoryCount; c++)
                        total += slots[s, c].Count;
                return total;
            }
        }
    }

    internal RgHeapPool(D3D12GpuRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        this.runtime = runtime;
        int slotCount = D3D12SsaaGiMemoryBudget.MaximumInFlightFrames;
        slots = new List<PooledHeap>[slotCount, CategoryCount];
        for (int s = 0; s < slotCount; s++)
            for (int c = 0; c < CategoryCount; c++)
                slots[s, c] = [];
    }

    internal ID3D12Heap Acquire(
        RgHeapCategory category,
        ulong requiredBytes,
        ulong requiredAlignment,
        long graphId,
        out bool wasReused,
        out bool reusedInSameFrame)
    {
        if (requiredBytes == 0UL)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), "Heap size must be positive.");

        ulong d3dAlignment = Math.Max(RgResourceHelper.DefaultPlacementAlignment, requiredAlignment);
        ulong d3dSize = RgResourceHelper.AlignUp(requiredBytes, d3dAlignment);

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!runtime.IsRecording)
                throw new InvalidOperationException("RenderGraph heap acquisition requires an open GPU recording.");

            ulong completed = runtime.CompletedFence;
            if (completed == ulong.MaxValue)
                throw new InvalidOperationException("D3D12 device removed.");

            int slot = runtime.SlotIndex;
            long frameId = runtime.FrameId;
            var list = slots[slot, (int)category];

            PooledHeap? exactCandidate = null;
            PooledHeap? growCandidate = null;
            foreach (var entry in list)
            {
                if (entry.LastGraphId == graphId)
                    continue;
                if (entry.LastFrameId != frameId && entry.LastFence > completed)
                    continue;

                if (entry.SizeInBytes >= d3dSize && entry.Alignment >= d3dAlignment)
                {
                    if (exactCandidate is null || entry.SizeInBytes < exactCandidate.SizeInBytes)
                        exactCandidate = entry;
                }
                else if (growCandidate is null || entry.SizeInBytes > growCandidate.SizeInBytes)
                {
                    growCandidate = entry;
                }
            }

            PooledHeap selected;
            if (exactCandidate is not null)
            {
                selected = exactCandidate;
                wasReused = selected.HasBeenUsed;
                reusedInSameFrame = selected.LastFrameId == frameId;
                HeapReuses++;
            }
            else if (growCandidate is not null)
            {
                var heapDesc = new HeapDescription(d3dSize, HeapType.Default, d3dAlignment, RgResourceHelper.ToHeapFlags(category));
                var newHeap = runtime.Device.CreateHeap<ID3D12Heap>(heapDesc);
                newHeap.Name = $"ModernV2.RgHeap.{category}.Slot{slot}";
                HeapCreations++;

                var oldHeap = growCandidate.Heap;
                ulong oldFence = growCandidate.LastFence;
                foreach (var placed in growCandidate.PlacedResources)
                    runtime.RetireAfterFence(placed.Resource, oldFence);
                growCandidate.PlacedResources.Clear();
                growCandidate.Heap = newHeap;
                growCandidate.SizeInBytes = d3dSize;
                growCandidate.Alignment = d3dAlignment;
                growCandidate.LastFence = 0UL;
                growCandidate.LastFrameId = -1;
                growCandidate.LastGraphId = -1;
                growCandidate.HasBeenUsed = false;

                runtime.RetireAfterFence(oldHeap, oldFence);

                selected = growCandidate;
                wasReused = false;
                reusedInSameFrame = false;
            }
            else
            {
                var heapDesc = new HeapDescription(d3dSize, HeapType.Default, d3dAlignment, RgResourceHelper.ToHeapFlags(category));
                var newHeap = runtime.Device.CreateHeap<ID3D12Heap>(heapDesc);
                newHeap.Name = $"ModernV2.RgHeap.{category}.Slot{slot}";
                HeapCreations++;

                selected = new PooledHeap(newHeap, d3dSize, d3dAlignment);
                list.Add(selected);
                wasReused = false;
                reusedInSameFrame = false;
            }

            if (!reusedInSameFrame && selected.LastFence <= completed && selected.PlacedResources.Count > 0)
            {
                long staleCutoff = frameId - D3D12SsaaGiMemoryBudget.MaximumInFlightFrames;
                for (int pi = selected.PlacedResources.Count - 1; pi >= 0; pi--)
                {
                    var placed = selected.PlacedResources[pi];
                    if (placed.LastFrameId < staleCutoff)
                    {
                        placed.Resource.Dispose();
                        selected.PlacedResources.RemoveAt(pi);
                    }
                }
            }

            ulong previousFence = selected.LastFence;
            long previousFrameId = selected.LastFrameId;
            long previousGraphId = selected.LastGraphId;
            bool previousHasBeenUsed = selected.HasBeenUsed;

            selected.LastFence = runtime.SubmittedFence + 1UL;
            selected.LastFrameId = frameId;
            selected.LastGraphId = graphId;
            selected.HasBeenUsed = true;

            var captured = selected;
            if (previousFrameId != frameId)
            {
                runtime.OnAbort(() =>
                {
                    lock (gate)
                    {
                        if (disposed) return;
                        captured.LastFence = previousFence;
                        captured.LastFrameId = previousFrameId;
                        captured.LastGraphId = previousGraphId;
                        captured.HasBeenUsed = previousHasBeenUsed;
                    }
                });
            }

            return selected.Heap;
        }
    }

    internal ID3D12Resource AcquirePlacedResource(
        RgHeapCategory category,
        ID3D12Heap heap,
        in PlacedResourceKey key,
        ResourceDescription d3dDesc,
        ResourceStates initialState,
        ResourceStates finalState,
        ClearValue? clearValue,
        string debugName,
        long graphId,
        out bool wasReused,
        out ResourceStates previousState)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!runtime.IsRecording)
                throw new InvalidOperationException("RenderGraph placed resource acquisition requires an open GPU recording.");

            int slot = runtime.SlotIndex;
            long frameId = runtime.FrameId;
            PooledHeap? owner = null;
            foreach (var entry in slots[slot, (int)category])
            {
                if (ReferenceEquals(entry.Heap, heap))
                {
                    owner = entry;
                    break;
                }
            }
            if (owner is null)
                throw new InvalidOperationException($"Heap for category {category} does not belong to slot {slot}.");

            foreach (var placed in owner.PlacedResources)
            {
                if (placed.LastGraphId != graphId && placed.Key.Equals(key))
                {
                    wasReused = true;
                    previousState = placed.CurrentState;
                    ResourceStates prevState = placed.CurrentState;
                    long prevFrame = placed.LastFrameId;
                    long prevGraph = placed.LastGraphId;

                    placed.CurrentState = finalState;
                    placed.LastFrameId = frameId;
                    placed.LastGraphId = graphId;

                    var captured = placed;
                    if (prevFrame != frameId)
                    {
                        runtime.OnAbort(() =>
                        {
                            lock (gate)
                            {
                                if (disposed) return;
                                captured.CurrentState = prevState;
                                captured.LastFrameId = prevFrame;
                                captured.LastGraphId = prevGraph;
                            }
                        });
                    }
                    return placed.Resource;
                }
            }

            wasReused = false;
            previousState = initialState;
            var res = runtime.Device.CreatePlacedResource<ID3D12Resource>(
                heap,
                key.Offset,
                d3dDesc,
                initialState,
                clearValue);
            res.Name = debugName;
            var created = new PlacedEntry(key, res, finalState, frameId, graphId);
            owner.PlacedResources.Add(created);
            runtime.OnAbort(() =>
            {
                lock (gate)
                {
                    if (disposed) return;
                    created.CurrentState = initialState;
                    created.LastFrameId = -1;
                    created.LastGraphId = -1;
                }
            });
            return res;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;

            ulong completed = 0UL;
            bool runtimeAlive = true;
            try
            {
                completed = runtime.CompletedFence;
            }
            catch
            {
                runtimeAlive = false;
            }

            for (int s = 0; s < slots.GetLength(0); s++)
            {
                for (int c = 0; c < CategoryCount; c++)
                {
                    var list = slots[s, c];
                    foreach (var entry in list)
                    {
                        bool deferRetire = runtimeAlive && entry.LastFence > completed && completed != ulong.MaxValue;
                        foreach (var placed in entry.PlacedResources)
                        {
                            if (deferRetire)
                            {
                                try { runtime.RetireAfterFence(placed.Resource, entry.LastFence); }
                                catch { placed.Resource.Dispose(); }
                            }
                            else
                            {
                                placed.Resource.Dispose();
                            }
                        }
                        entry.PlacedResources.Clear();

                        if (deferRetire)
                        {
                            try
                            {
                                runtime.RetireAfterFence(entry.Heap, entry.LastFence);
                            }
                            catch
                            {
                                entry.Heap.Dispose();
                            }
                        }
                        else
                        {
                            entry.Heap.Dispose();
                        }
                    }
                    list.Clear();
                }
            }
        }
    }
}
