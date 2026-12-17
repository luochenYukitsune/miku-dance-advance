// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.Direct3D12;

namespace Yukiori.Rendering.D3D12.ModernV2.RenderGraph;

public sealed record RgResourceLifetime(
    RgResourceId Resource,
    string Name,
    bool IsImported,
    RgHeapCategory HeapCategory,
    int FirstPassIndex,
    int LastPassIndex,
    ResourceStates InitialState,
    ResourceStates FinalState)
{
    public bool IsActive => FirstPassIndex >= 0 && LastPassIndex >= FirstPassIndex;
}

public sealed record RgAliasPlacement(
    RgResourceId Resource,
    string Name,
    RgHeapCategory HeapCategory,
    ulong Offset,
    ulong SizeInBytes,
    ulong Alignment,
    int FirstPassIndex,
    int LastPassIndex,
    bool IsAliased,
    IReadOnlyList<RgResourceId> PriorAliasedResources)
{
    public ulong EndOffset => checked(Offset + SizeInBytes);
    public bool NeedsAliasingBarrier => PriorAliasedResources.Count > 0;
}

public sealed record RgHeapPlan(
    RgHeapCategory Category,
    ulong TotalHeapBytes,
    ulong HeapAlignment,
    IReadOnlyList<RgAliasPlacement> Placements);

public readonly record struct RgAliasingBarrierPlan(RgResourceId BeforeResource, RgResourceId AfterResource);

public readonly record struct RgTransitionBarrierPlan(RgResourceId Resource, ResourceStates Before, ResourceStates After);

public readonly record struct RgUavBarrierPlan(RgResourceId Resource);

public sealed record RgCompiledPass(
    int DeclaredIndex,
    int ExecutedIndex,
    string Name,
    bool AllowCull,
    IReadOnlyList<RgAliasingBarrierPlan> AliasingBarriers,
    IReadOnlyList<RgTransitionBarrierPlan> TransitionBarriers,
    IReadOnlyList<RgUavBarrierPlan> UavBarriers,
    IReadOnlyDictionary<RgResourceId, ResourceStates> ResourceStatesAtPass);

public sealed class RgCompileResult
{
    public RgCompileResult(
        int totalDeclaredPasses,
        IReadOnlyList<RgCompiledPass> executedPasses,
        IReadOnlyList<int> culledPassIndices,
        IReadOnlyList<string> culledPassNames,
        IReadOnlyList<RgResourceLifetime> resourceLifetimes,
        IReadOnlyDictionary<RgResourceId, RgResourceLifetime> lifetimesByResource,
        IReadOnlyDictionary<RgHeapCategory, RgHeapPlan> heapPlans,
        IReadOnlyDictionary<RgResourceId, RgAliasPlacement> placements,
        IReadOnlyList<RgTransitionBarrierPlan> finalTransitions,
        int transientResourceCount,
        int aliasedResourceCount,
        ulong totalUnaliasedBytes,
        ulong aliasedHeapBytes,
        int transitionBarrierCount,
        int aliasingBarrierCount,
        int uavBarrierCount,
        int plannedAliasedDiscardCount = 0)
    {
        TotalDeclaredPasses = totalDeclaredPasses;
        ExecutedPasses = executedPasses;
        CulledPassIndices = culledPassIndices;
        CulledPassNames = culledPassNames;
        ResourceLifetimes = resourceLifetimes;
        LifetimesByResource = lifetimesByResource;
        HeapPlans = heapPlans;
        Placements = placements;
        FinalTransitions = finalTransitions;
        TransientResourceCount = transientResourceCount;
        AliasedResourceCount = aliasedResourceCount;
        TotalUnaliasedBytes = totalUnaliasedBytes;
        AliasedHeapBytes = aliasedHeapBytes;
        AliasingSavingsBytes = totalUnaliasedBytes > aliasedHeapBytes ? totalUnaliasedBytes - aliasedHeapBytes : 0UL;
        TransitionBarrierCount = transitionBarrierCount;
        AliasingBarrierCount = aliasingBarrierCount;
        UavBarrierCount = uavBarrierCount;
        PlannedAliasedDiscardCount = plannedAliasedDiscardCount;
    }

    public int TotalDeclaredPasses { get; }
    public IReadOnlyList<RgCompiledPass> ExecutedPasses { get; }
    public IReadOnlyList<int> CulledPassIndices { get; }
    public IReadOnlyList<string> CulledPassNames { get; }
    public IReadOnlyList<RgResourceLifetime> ResourceLifetimes { get; }
    public IReadOnlyDictionary<RgResourceId, RgResourceLifetime> LifetimesByResource { get; }
    public IReadOnlyDictionary<RgHeapCategory, RgHeapPlan> HeapPlans { get; }
    public IReadOnlyDictionary<RgResourceId, RgAliasPlacement> Placements { get; }
    public IReadOnlyList<RgTransitionBarrierPlan> FinalTransitions { get; }
    public int TransientResourceCount { get; }
    public int AliasedResourceCount { get; }
    public ulong TotalUnaliasedBytes { get; }
    public ulong AliasedHeapBytes { get; }
    public ulong AliasingSavingsBytes { get; }
    public int TransitionBarrierCount { get; }
    public int AliasingBarrierCount { get; }
    public int UavBarrierCount { get; }
    public int PlannedAliasedDiscardCount { get; }

    public RgExecutionStatistics ToStatistics(int? actualDiscardedAliasedCount = null) => new(
        TotalDeclaredPasses,
        ExecutedPasses.Count,
        CulledPassIndices.Count,
        TransientResourceCount,
        AliasedResourceCount,
        TotalUnaliasedBytes,
        AliasedHeapBytes,
        AliasingSavingsBytes,
        TransitionBarrierCount,
        AliasingBarrierCount,
        UavBarrierCount,
        actualDiscardedAliasedCount ?? PlannedAliasedDiscardCount);

    public RgResourceLifetime GetLifetime(RgTextureHandle handle)
        => LifetimesByResource[new(RgResourceKind.Texture, handle.Index)];

    public RgResourceLifetime GetLifetime(RgBufferHandle handle)
        => LifetimesByResource[new(RgResourceKind.Buffer, handle.Index)];

    public bool TryGetPlacement(RgTextureHandle handle, out RgAliasPlacement placement)
        => Placements.TryGetValue(new(RgResourceKind.Texture, handle.Index), out placement!);

    public bool TryGetPlacement(RgBufferHandle handle, out RgAliasPlacement placement)
        => Placements.TryGetValue(new(RgResourceKind.Buffer, handle.Index), out placement!);
}
