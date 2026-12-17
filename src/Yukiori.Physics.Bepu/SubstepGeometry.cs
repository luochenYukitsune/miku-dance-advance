// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using BepuPhysics;
using BepuPhysics.Constraints;
using BepuUtilities.Memory;

namespace Yukiori.Physics.Bepu;

// Poses and inverse inertias stay fixed during a substep's velocity iterations.
// Rebuild the mapping after collision detection because batches can move, split, or disappear.
internal sealed class SubstepGeometry<TBundle>(Simulation simulation) : IDisposable where TBundle : unmanaged
{
    private struct BatchRange
    {
        public int BufferId, Offset, Count;
        public bool Prepared;
    }

    private Buffer<BatchRange> ranges;
    private int rangeCount, cursor, ownerThread;
    public Buffer<TBundle> Bundles;

    public int BeginSubstep(int typeId)
    {
        ownerThread = Environment.CurrentManagedThreadId;
        cursor = rangeCount = 0;
        var solver = simulation.Solver;
        ref var batches = ref solver.ActiveSet.Batches;
        int usualBatches = Math.Min(batches.Count, solver.FallbackBatchThreshold);
        Reserve(ref ranges, usualBatches);
        int used = 0;
        for (int i = 0; i < usualBatches; i++)
        {
            ref var batch = ref batches[i];
            int index = typeId < batch.TypeIndexToTypeBatchIndex.Length ? batch.TypeIndexToTypeBatchIndex[typeId] : -1;
            if (index < 0) continue;
            ref var type = ref batch.TypeBatches[index];
            ranges[rangeCount++] = new BatchRange { BufferId = type.PrestepData.Id, Offset = used, Count = type.BundleCount };
            used += type.BundleCount;
        }
        Reserve(ref Bundles, used);
        return used;
    }

    public bool TryGetRange(ref TypeBatch batch, int first, int end, out int offset, out bool prepare)
    {
        offset = 0;
        prepare = false;
        if (ownerThread != Environment.CurrentManagedThreadId || first != 0 || end != batch.BundleCount || rangeCount == 0)
            return false;
        ref var range = ref ranges[cursor];
        if (range.BufferId != batch.PrestepData.Id || range.Count != end) return false;
        cursor = cursor + 1 == rangeCount ? 0 : cursor + 1;
        offset = range.Offset;
        prepare = !range.Prepared;
        range.Prepared = true;
        return true;
    }

    public void Reserve<T>(ref Buffer<T> buffer, int count) where T : unmanaged
    {
        if (count == 0)
        {
            if (buffer.Allocated) simulation.BufferPool.Return(ref buffer);
        }
        else if (count > buffer.Length || count <= buffer.Length / 4)
        {
            // Each substep overwrites all active scratch rows before use.
            simulation.BufferPool.ResizeToAtLeast(ref buffer, count, 0);
        }
    }

    public void Dispose()
    {
        Reserve(ref ranges, 0);
        Reserve(ref Bundles, 0);
    }
}
