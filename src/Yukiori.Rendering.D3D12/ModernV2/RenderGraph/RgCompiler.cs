// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.Direct3D12;

namespace Yukiori.Rendering.D3D12.ModernV2.RenderGraph;

internal sealed class RgTextureEntry
{
    public RgTextureEntry(
        int index,
        RgTextureDesc desc,
        bool isImported,
        ID3D12Resource? importedResource,
        ResourceStates initialState,
        ResourceStates finalState,
        CpuDescriptorHandle? importedRtv,
        CpuDescriptorHandle? importedDsv)
    {
        Index = index;
        Desc = desc;
        IsImported = isImported;
        ImportedResource = importedResource;
        InitialState = initialState;
        FinalState = finalState;
        ImportedRtv = importedRtv;
        ImportedDsv = importedDsv;
        HeapCategory = RgResourceHelper.ClassifyTexture(desc.Flags);
    }

    public int Index { get; }
    public RgTextureDesc Desc { get; }
    public bool IsImported { get; }
    public ID3D12Resource? ImportedResource { get; }
    public ResourceStates InitialState { get; }
    public ResourceStates FinalState { get; }
    public CpuDescriptorHandle? ImportedRtv { get; }
    public CpuDescriptorHandle? ImportedDsv { get; }
    public RgHeapCategory HeapCategory { get; }
}

internal sealed class RgBufferEntry
{
    public RgBufferEntry(
        int index,
        RgBufferDesc desc,
        bool isImported,
        ID3D12Resource? importedResource,
        ResourceStates initialState,
        ResourceStates finalState)
    {
        Index = index;
        Desc = desc;
        IsImported = isImported;
        ImportedResource = importedResource;
        InitialState = initialState;
        FinalState = finalState;
    }

    public int Index { get; }
    public RgBufferDesc Desc { get; }
    public bool IsImported { get; }
    public ID3D12Resource? ImportedResource { get; }
    public ResourceStates InitialState { get; }
    public ResourceStates FinalState { get; }
}

internal sealed class RgPassEntry
{
    public RgPassEntry(
        int declaredIndex,
        string name,
        bool allowCull,
        IReadOnlyList<RgResourceAccess> accesses,
        Action<RgPassContext> execute)
    {
        DeclaredIndex = declaredIndex;
        Name = name;
        AllowCull = allowCull;
        Accesses = accesses;
        Execute = execute;
    }

    public int DeclaredIndex { get; }
    public string Name { get; }
    public bool AllowCull { get; }
    public IReadOnlyList<RgResourceAccess> Accesses { get; }
    public Action<RgPassContext> Execute { get; }
}

internal static class RgCompiler
{
    private sealed class MutablePlacement
    {
        public RgResourceId Resource;
        public string Name = string.Empty;
        public RgHeapCategory HeapCategory;
        public ulong SizeInBytes;
        public ulong Alignment;
        public int FirstPassIndex;
        public int LastPassIndex;
        public ulong Offset;
        public bool IsAliased;
        public List<RgResourceId> PriorAliasedResources = [];

        public ulong EndOffset => checked(Offset + SizeInBytes);
    }

    private readonly record struct OwnershipSegment(ulong Start, ulong End, RgResourceId Owner);

    internal static RgCompileResult Compile(
        IReadOnlyList<RgTextureEntry> textures,
        IReadOnlyList<RgBufferEntry> buffers,
        IReadOnlyList<RgPassEntry> passes,
        Func<RgAllocationQuery, RgAllocationInfo> allocationProvider)
    {
        ArgumentNullException.ThrowIfNull(allocationProvider);

        int passCount = passes.Count;
        var livenessParents = new HashSet<int>[passCount];
        var orderingSuccessors = new HashSet<int>[passCount];
        for (int i = 0; i < passCount; i++)
        {
            livenessParents[i] = [];
            orderingSuccessors[i] = [];
        }

        // 1. Collect per-resource pass accesses in submission order and build dependency edges.
        var resourceAccesses = new Dictionary<RgResourceId, List<(int PassIndex, bool Reads, bool Writes)>>();
        for (int p = 0; p < passCount; p++)
        {
            foreach (var access in passes[p].Accesses)
            {
                if (!resourceAccesses.TryGetValue(access.Resource, out var list))
                {
                    list = [];
                    resourceAccesses[access.Resource] = list;
                }
                list.Add((p, access.Reads, access.Writes));
            }
        }

        var unwrittenTransients = new HashSet<RgResourceId>();
        foreach (var (resId, accesses) in resourceAccesses)
        {
            bool isImported = IsImported(resId, textures, buffers);
            if (isImported)
            {
                int? currentWriter = null;
                var readers = new List<int>();
                foreach (var (p, reads, writes) in accesses)
                {
                    if (reads && currentWriter is int rw && rw != p)
                    {
                        livenessParents[p].Add(rw);
                        orderingSuccessors[rw].Add(p);
                    }
                    if (reads && !writes) readers.Add(p);
                    if (writes)
                    {
                        if (currentWriter is int ww && ww != p)
                        {
                            livenessParents[p].Add(ww);
                            orderingSuccessors[ww].Add(p);
                        }
                        foreach (int rd in readers)
                        {
                            if (rd != p) orderingSuccessors[rd].Add(p);
                        }
                        readers.Clear();
                        currentWriter = p;
                    }
                }
            }
            else
            {
                int firstWriterIdx = -1;
                for (int i = 0; i < accesses.Count; i++)
                {
                    if (accesses[i].Writes) { firstWriterIdx = i; break; }
                }

                if (firstWriterIdx < 0)
                {
                    unwrittenTransients.Add(resId);
                    continue;
                }

                int firstWriterPass = accesses[firstWriterIdx].PassIndex;
                int currentWriter = firstWriterPass;
                var readers = new List<int>();

                // Early readers declared before the first producer depend on the first producer.
                for (int i = 0; i < firstWriterIdx; i++)
                {
                    int ep = accesses[i].PassIndex;
                    if (ep != firstWriterPass)
                    {
                        livenessParents[ep].Add(firstWriterPass);
                        orderingSuccessors[firstWriterPass].Add(ep);
                        readers.Add(ep);
                    }
                }

                for (int i = firstWriterIdx + 1; i < accesses.Count; i++)
                {
                    var (p, reads, writes) = accesses[i];
                    if (reads && currentWriter != p)
                    {
                        livenessParents[p].Add(currentWriter);
                        orderingSuccessors[currentWriter].Add(p);
                    }
                    if (reads && !writes) readers.Add(p);
                    if (writes)
                    {
                        if (currentWriter != p)
                        {
                            livenessParents[p].Add(currentWriter);
                            orderingSuccessors[currentWriter].Add(p);
                        }
                        foreach (int rd in readers)
                        {
                            if (rd != p) orderingSuccessors[rd].Add(p);
                        }
                        readers.Clear();
                        currentWriter = p;
                    }
                }
            }
        }

        // 2. Dead-pass culling via backward reachability from side-effect / imported-output roots.
        var isLive = new bool[passCount];
        var liveQueue = new Queue<int>();
        for (int p = 0; p < passCount; p++)
        {
            bool isRoot = !passes[p].AllowCull;
            if (!isRoot)
            {
                foreach (var access in passes[p].Accesses)
                {
                    if (access.Writes && IsImported(access.Resource, textures, buffers))
                    {
                        isRoot = true;
                        break;
                    }
                }
            }

            if (isRoot)
            {
                isLive[p] = true;
                liveQueue.Enqueue(p);
            }
        }

        while (liveQueue.Count > 0)
        {
            int v = liveQueue.Dequeue();
            foreach (int u in livenessParents[v])
            {
                if (!isLive[u])
                {
                    isLive[u] = true;
                    liveQueue.Enqueue(u);
                }
            }
        }

        int livePassCount = 0;
        var culledPassIndices = new List<int>();
        var culledPassNames = new List<string>();
        for (int p = 0; p < passCount; p++)
        {
            if (isLive[p])
            {
                livePassCount++;
                foreach (var access in passes[p].Accesses)
                {
                    if (unwrittenTransients.Contains(access.Resource))
                    {
                        string resName = GetResourceName(access.Resource, textures, buffers);
                        throw new InvalidOperationException(
                            $"Live pass '{passes[p].Name}' reads transient resource '{resName}' that is never written by any pass.");
                    }
                }
            }
            else
            {
                culledPassIndices.Add(p);
                culledPassNames.Add(passes[p].Name);
            }
        }

        // 3. Kahn's topological sort over live passes, breaking ties by submission order.
        var inDegree = new int[passCount];
        for (int u = 0; u < passCount; u++)
        {
            if (!isLive[u]) continue;
            foreach (int v in orderingSuccessors[u])
            {
                if (isLive[v]) inDegree[v]++;
            }
        }

        var ready = new PriorityQueue<int, int>();
        for (int p = 0; p < passCount; p++)
        {
            if (isLive[p] && inDegree[p] == 0) ready.Enqueue(p, p);
        }

        var orderedDeclaredIndices = new List<int>(livePassCount);
        while (ready.Count > 0)
        {
            int u = ready.Dequeue();
            orderedDeclaredIndices.Add(u);
            foreach (int v in orderingSuccessors[u])
            {
                if (!isLive[v]) continue;
                if (--inDegree[v] == 0) ready.Enqueue(v, v);
            }
        }

        if (orderedDeclaredIndices.Count != livePassCount)
            throw new InvalidOperationException("RenderGraph contains a cyclic pass dependency.");

        // 4. Compute exact [FirstPassIndex, LastPassIndex] lifetime intervals over executed passes.
        var firstPass = new Dictionary<RgResourceId, int>();
        var lastPass = new Dictionary<RgResourceId, int>();
        var firstState = new Dictionary<RgResourceId, ResourceStates>();
        var lastState = new Dictionary<RgResourceId, ResourceStates>();

        for (int execIdx = 0; execIdx < orderedDeclaredIndices.Count; execIdx++)
        {
            var pass = passes[orderedDeclaredIndices[execIdx]];
            foreach (var access in pass.Accesses)
            {
                if (!firstPass.ContainsKey(access.Resource))
                {
                    firstPass[access.Resource] = execIdx;
                    firstState[access.Resource] = access.State;
                }
                lastPass[access.Resource] = execIdx;
                lastState[access.Resource] = access.State;
            }
        }

        var lifetimes = new List<RgResourceLifetime>(textures.Count + buffers.Count);
        var lifetimesByResource = new Dictionary<RgResourceId, RgResourceLifetime>(textures.Count + buffers.Count);

        for (int i = 0; i < textures.Count; i++)
        {
            var t = textures[i];
            var id = new RgResourceId(RgResourceKind.Texture, i);
            int first = firstPass.TryGetValue(id, out int f) ? f : -1;
            int last = lastPass.TryGetValue(id, out int l) ? l : -1;
            ResourceStates init = t.IsImported
                ? t.InitialState
                : (first >= 0 ? firstState[id] : ResourceStates.Common);
            ResourceStates fin = t.IsImported
                ? t.FinalState
                : (last >= 0 ? lastState[id] : ResourceStates.Common);

            var lifetime = new RgResourceLifetime(id, t.Desc.Name, t.IsImported, t.HeapCategory, first, last, init, fin);
            lifetimes.Add(lifetime);
            lifetimesByResource[id] = lifetime;
        }

        for (int i = 0; i < buffers.Count; i++)
        {
            var b = buffers[i];
            var id = new RgResourceId(RgResourceKind.Buffer, i);
            int first = firstPass.TryGetValue(id, out int f) ? f : -1;
            int last = lastPass.TryGetValue(id, out int l) ? l : -1;
            // Default-heap placed buffers start in COMMON to avoid D3D12 CREATERESOURCE_STATE_IGNORED warnings.
            ResourceStates init = b.IsImported ? b.InitialState : ResourceStates.Common;
            ResourceStates fin = b.IsImported
                ? b.FinalState
                : (last >= 0 ? lastState[id] : ResourceStates.Common);

            var lifetime = new RgResourceLifetime(id, b.Desc.Name, b.IsImported, RgHeapCategory.Buffer, first, last, init, fin);
            lifetimes.Add(lifetime);
            lifetimesByResource[id] = lifetime;
        }

        // 5. Interval-packing first-fit alias placement per HeapCategory (Tier 1 & Tier 2 compatible).
        var categoryItems = new Dictionary<RgHeapCategory, List<MutablePlacement>>
        {
            [RgHeapCategory.RtDsTexture] = [],
            [RgHeapCategory.NonRtDsTexture] = [],
            [RgHeapCategory.Buffer] = [],
        };

        int transientResourceCount = 0;
        ulong totalUnaliasedBytes = 0UL;

        foreach (var lifetime in lifetimes)
        {
            if (lifetime.IsImported || !lifetime.IsActive) continue;
            transientResourceCount++;

            var query = lifetime.Resource.Kind == RgResourceKind.Texture
                ? new RgAllocationQuery(lifetime.Resource, lifetime.HeapCategory, textures[lifetime.Resource.Index].Desc, null)
                : new RgAllocationQuery(lifetime.Resource, lifetime.HeapCategory, null, buffers[lifetime.Resource.Index].Desc);

            var alloc = allocationProvider(query);
            if (alloc.SizeInBytes == 0UL)
                throw new InvalidOperationException($"Allocation provider returned 0 bytes for transient resource '{lifetime.Name}'.");

            ulong alignment = Math.Max(1UL, alloc.Alignment);
            totalUnaliasedBytes = checked(totalUnaliasedBytes + alloc.SizeInBytes);

            categoryItems[lifetime.HeapCategory].Add(new MutablePlacement
            {
                Resource = lifetime.Resource,
                Name = lifetime.Name,
                HeapCategory = lifetime.HeapCategory,
                SizeInBytes = alloc.SizeInBytes,
                Alignment = alignment,
                FirstPassIndex = lifetime.FirstPassIndex,
                LastPassIndex = lifetime.LastPassIndex,
            });
        }

        var heapPlans = new Dictionary<RgHeapCategory, RgHeapPlan>();
        var placementsByResource = new Dictionary<RgResourceId, RgAliasPlacement>(transientResourceCount);
        var placementsStartingAtPass = new List<RgAliasPlacement>[orderedDeclaredIndices.Count];
        for (int i = 0; i < placementsStartingAtPass.Length; i++) placementsStartingAtPass[i] = [];

        ulong aliasedHeapBytes = 0UL;
        int aliasedResourceCount = 0;

        foreach (RgHeapCategory category in Enum.GetValues<RgHeapCategory>())
        {
            var items = categoryItems[category];
            if (items.Count == 0) continue;

            // Largest-first greedy interval packing minimizes fragmentation deterministically.
            items.Sort(static (a, b) =>
            {
                int cmp = b.SizeInBytes.CompareTo(a.SizeInBytes);
                if (cmp != 0) return cmp;
                cmp = a.FirstPassIndex.CompareTo(b.FirstPassIndex);
                if (cmp != 0) return cmp;
                cmp = (b.LastPassIndex - b.FirstPassIndex).CompareTo(a.LastPassIndex - a.FirstPassIndex);
                if (cmp != 0) return cmp;
                cmp = a.Resource.Kind.CompareTo(b.Resource.Kind);
                return cmp != 0 ? cmp : a.Resource.Index.CompareTo(b.Resource.Index);
            });

            var placed = new List<MutablePlacement>(items.Count);
            var conflicts = new List<(ulong Start, ulong End)>(items.Count);
            ulong maxEnd = 0UL;
            ulong maxAlignment = 1UL;

            foreach (var item in items)
            {
                conflicts.Clear();
                foreach (var existing in placed)
                {
                    if (existing.FirstPassIndex <= item.LastPassIndex && item.FirstPassIndex <= existing.LastPassIndex)
                        conflicts.Add((existing.Offset, existing.EndOffset));
                }

                conflicts.Sort(static (x, y) => x.Start.CompareTo(y.Start));

                ulong candidate = 0UL;
                foreach (var (start, end) in conflicts)
                {
                    candidate = RgResourceHelper.AlignUp(candidate, item.Alignment);
                    if (checked(candidate + item.SizeInBytes) <= start) break;
                    if (end > candidate) candidate = end;
                }

                item.Offset = RgResourceHelper.AlignUp(candidate, item.Alignment);
                placed.Add(item);

                if (item.EndOffset > maxEnd) maxEnd = item.EndOffset;
                if (item.Alignment > maxAlignment) maxAlignment = item.Alignment;
            }

            // Determine which resources participate in aliasing (byte-range overlap with any other resource in this heap).
            for (int i = 0; i < placed.Count; i++)
            {
                for (int j = i + 1; j < placed.Count; j++)
                {
                    if (placed[i].Offset < placed[j].EndOffset && placed[j].Offset < placed[i].EndOffset)
                    {
                        placed[i].IsAliased = true;
                        placed[j].IsAliased = true;
                    }
                }
            }

            // Exact byte-interval ownership sweep to emit minimal, complete aliasing barriers.
            placed.Sort(static (a, b) =>
            {
                int cmp = a.FirstPassIndex.CompareTo(b.FirstPassIndex);
                if (cmp != 0) return cmp;
                cmp = a.Offset.CompareTo(b.Offset);
                if (cmp != 0) return cmp;
                cmp = a.Resource.Kind.CompareTo(b.Resource.Kind);
                return cmp != 0 ? cmp : a.Resource.Index.CompareTo(b.Resource.Index);
            });

            var ownership = new List<OwnershipSegment>();
            var nextOwnership = new List<OwnershipSegment>();
            var seenOwners = new HashSet<RgResourceId>();

            foreach (var item in placed)
            {
                seenOwners.Clear();
                nextOwnership.Clear();

                ulong start = item.Offset;
                ulong end = item.EndOffset;

                foreach (var seg in ownership)
                {
                    if (seg.End <= start || seg.Start >= end)
                    {
                        nextOwnership.Add(seg);
                        continue;
                    }

                    if (seenOwners.Add(seg.Owner))
                        item.PriorAliasedResources.Add(seg.Owner);

                    if (seg.Start < start)
                        nextOwnership.Add(new(seg.Start, start, seg.Owner));
                    if (seg.End > end)
                        nextOwnership.Add(new(end, seg.End, seg.Owner));
                }

                nextOwnership.Add(new(start, end, item.Resource));
                (ownership, nextOwnership) = (nextOwnership, ownership);

                item.PriorAliasedResources.Sort(static (a, b) =>
                {
                    int cmp = a.Kind.CompareTo(b.Kind);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });
            }

            ulong categoryHeapBytes = RgResourceHelper.AlignUp(maxEnd, maxAlignment);
            aliasedHeapBytes = checked(aliasedHeapBytes + categoryHeapBytes);

            var immutablePlacements = new List<RgAliasPlacement>(placed.Count);
            foreach (var item in placed)
            {
                if (item.IsAliased) aliasedResourceCount++;
                var immutable = new RgAliasPlacement(
                    item.Resource,
                    item.Name,
                    item.HeapCategory,
                    item.Offset,
                    item.SizeInBytes,
                    item.Alignment,
                    item.FirstPassIndex,
                    item.LastPassIndex,
                    item.IsAliased,
                    item.PriorAliasedResources.ToArray());

                immutablePlacements.Add(immutable);
                placementsByResource[immutable.Resource] = immutable;
                placementsStartingAtPass[immutable.FirstPassIndex].Add(immutable);
            }

            heapPlans[category] = new RgHeapPlan(category, categoryHeapBytes, maxAlignment, immutablePlacements);
        }

        // 6. Plan aliasing, transition, and UAV barriers per executed pass + final imported transitions.
        var currentStates = new Dictionary<RgResourceId, ResourceStates>(lifetimes.Count);
        var lastWasUavWrite = new Dictionary<RgResourceId, bool>(lifetimes.Count);
        var lastWasUavRead = new Dictionary<RgResourceId, bool>(lifetimes.Count);

        foreach (var lifetime in lifetimes)
        {
            currentStates[lifetime.Resource] = lifetime.InitialState;
            lastWasUavWrite[lifetime.Resource] = false;
            lastWasUavRead[lifetime.Resource] = false;
        }

        var compiledPasses = new List<RgCompiledPass>(orderedDeclaredIndices.Count);
        int totalTransitionBarriers = 0;
        int totalAliasingBarriers = 0;
        int totalUavBarriers = 0;
        int plannedAliasedDiscardCount = 0;
        var passDiscardIds = new HashSet<RgResourceId>();

        for (int execIdx = 0; execIdx < orderedDeclaredIndices.Count; execIdx++)
        {
            var pass = passes[orderedDeclaredIndices[execIdx]];
            var aliasingBarriers = new List<RgAliasingBarrierPlan>();
            var transitionBarriers = new List<RgTransitionBarrierPlan>();
            var uavBarriers = new List<RgUavBarrierPlan>();
            var statesAtPass = new Dictionary<RgResourceId, ResourceStates>(pass.Accesses.Count);

            foreach (var placement in placementsStartingAtPass[execIdx])
            {
                foreach (var prior in placement.PriorAliasedResources)
                {
                    aliasingBarriers.Add(new RgAliasingBarrierPlan(prior, placement.Resource));
                }
            }

            foreach (var access in pass.Accesses)
            {
                var resId = access.Resource;
                var desired = access.State;
                var current = currentStates[resId];

                bool satisfiedByCurrentReadSuperset =
                    desired != ResourceStates.Common &&
                    RgResourceHelper.IsReadOnlyState(current) &&
                    RgResourceHelper.IsReadOnlyState(desired) &&
                    (current & desired) == desired;

                if (current != desired && !satisfiedByCurrentReadSuperset)
                {
                    transitionBarriers.Add(new RgTransitionBarrierPlan(resId, current, desired));
                    currentStates[resId] = desired;
                    lastWasUavWrite[resId] = false;
                    lastWasUavRead[resId] = false;
                }
                else if (current == ResourceStates.UnorderedAccess && desired == ResourceStates.UnorderedAccess)
                {
                    if (lastWasUavWrite[resId] || (access.Writes && lastWasUavRead[resId]))
                    {
                        uavBarriers.Add(new RgUavBarrierPlan(resId));
                        lastWasUavWrite[resId] = false;
                        lastWasUavRead[resId] = false;
                    }
                }

                if (currentStates[resId] == ResourceStates.UnorderedAccess)
                {
                    if (access.Writes) lastWasUavWrite[resId] = true;
                    if (access.Reads) lastWasUavRead[resId] = true;
                }

                statesAtPass[resId] = currentStates[resId];
            }

            totalAliasingBarriers += aliasingBarriers.Count;
            totalTransitionBarriers += transitionBarriers.Count;
            totalUavBarriers += uavBarriers.Count;

            if (aliasingBarriers.Count > 0)
            {
                passDiscardIds.Clear();
                foreach (var ab in aliasingBarriers)
                {
                    if (ab.AfterResource.Kind != RgResourceKind.Texture || !passDiscardIds.Add(ab.AfterResource))
                        continue;
                    var texDesc = textures[ab.AfterResource.Index].Desc;
                    if ((texDesc.Flags & (ResourceFlags.AllowRenderTarget | ResourceFlags.AllowDepthStencil)) != 0
                        && statesAtPass.TryGetValue(ab.AfterResource, out var st)
                        && st is ResourceStates.RenderTarget or ResourceStates.DepthWrite or ResourceStates.UnorderedAccess)
                    {
                        plannedAliasedDiscardCount++;
                    }
                }
            }

            compiledPasses.Add(new RgCompiledPass(
                pass.DeclaredIndex,
                execIdx,
                pass.Name,
                pass.AllowCull,
                aliasingBarriers,
                transitionBarriers,
                uavBarriers,
                statesAtPass));
        }

        // Transition every imported resource to its declared finalState before Execute() returns.
        var finalTransitions = new List<RgTransitionBarrierPlan>();
        foreach (var lifetime in lifetimes)
        {
            if (!lifetime.IsImported) continue;
            var current = currentStates[lifetime.Resource];
            if (current != lifetime.FinalState)
            {
                finalTransitions.Add(new RgTransitionBarrierPlan(lifetime.Resource, current, lifetime.FinalState));
                currentStates[lifetime.Resource] = lifetime.FinalState;
            }
        }
        totalTransitionBarriers += finalTransitions.Count;

        return new RgCompileResult(
            passCount,
            compiledPasses,
            culledPassIndices,
            culledPassNames,
            lifetimes,
            lifetimesByResource,
            heapPlans,
            placementsByResource,
            finalTransitions,
            transientResourceCount,
            aliasedResourceCount,
            totalUnaliasedBytes,
            aliasedHeapBytes,
            totalTransitionBarriers,
            totalAliasingBarriers,
            totalUavBarriers,
            plannedAliasedDiscardCount);
    }

    private static bool IsImported(
        RgResourceId id,
        IReadOnlyList<RgTextureEntry> textures,
        IReadOnlyList<RgBufferEntry> buffers)
        => id.Kind == RgResourceKind.Texture
            ? textures[id.Index].IsImported
            : buffers[id.Index].IsImported;

    private static string GetResourceName(
        RgResourceId id,
        IReadOnlyList<RgTextureEntry> textures,
        IReadOnlyList<RgBufferEntry> buffers)
        => id.Kind == RgResourceKind.Texture
            ? textures[id.Index].Desc.Name
            : buffers[id.Index].Desc.Name;
}
