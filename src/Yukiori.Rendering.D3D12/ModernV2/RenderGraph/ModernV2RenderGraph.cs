// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2.RenderGraph;

/// <summary>Lightweight per-frame DAG RenderGraph with dead-pass culling, automatic resource barrier planning,
/// and Tier-1/Tier-2 compatible <see cref="ID3D12Heap"/> intra-frame Placed Resource aliasing.</summary>
internal sealed class ModernV2RenderGraph : IDisposable
{
    private readonly D3D12GpuRuntime? runtime;
    private readonly RgHeapPool? heapPool;
    private readonly Func<RgAllocationQuery, RgAllocationInfo>? defaultCpuAllocator;

    private readonly List<RgTextureEntry> textures = [];
    private readonly List<RgBufferEntry> buffers = [];
    private readonly List<RgPassEntry> passes = [];
    private readonly List<ResourceBarrier> barrierScratch = [];
    private readonly HashSet<RgResourceId> discardScratch = [];

    private RgCompileResult? cachedCompileResult;
    private long graphExecutionCounter;
    private bool graphOpen;
    private bool disposed;

    internal ModernV2RenderGraph(D3D12GpuRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        this.runtime = runtime;
        heapPool = new RgHeapPool(runtime);
    }

    /// <summary>CPU-only constructor for pure DAG compilation, barrier planning, and aliasing solver unit tests
    /// without creating a D3D12 device.</summary>
    internal ModernV2RenderGraph(Func<RgAllocationQuery, RgAllocationInfo>? cpuAllocator = null)
    {
        defaultCpuAllocator = cpuAllocator;
    }

    internal RgHeapPool? HeapPool => heapPool;
    internal RgCompileResult? LastCompileResult { get; private set; }
    internal RgExecutionStatistics? LastStatistics { get; private set; }

    public void BeginGraph()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        textures.Clear();
        buffers.Clear();
        passes.Clear();
        cachedCompileResult = null;
        graphOpen = true;
    }

    public RgTextureHandle ImportTexture(
        string name,
        ID3D12Resource resource,
        ResourceStates initialState,
        ResourceStates finalState,
        int width,
        int height,
        Format format,
        CpuDescriptorHandle? rtv = null,
        CpuDescriptorHandle? dsv = null,
        Format? srvFormat = null)
    {
        EnsureGraphOpen();
        ArgumentNullException.ThrowIfNull(resource);
        var resDesc = resource.Description;
        var desc = new RgTextureDesc(
            name,
            width,
            height,
            format,
            Flags: resDesc.Flags,
            MipLevels: Math.Max(1, (int)resDesc.MipLevels),
            ArraySize: Math.Max(1, (int)resDesc.DepthOrArraySize),
            SrvFormat: srvFormat,
            SampleCount: Math.Max(1, resDesc.SampleDescription.Count));
        RgResourceHelper.ValidateTextureDesc(desc);

        int index = textures.Count;
        textures.Add(new RgTextureEntry(
            index,
            desc,
            isImported: true,
            importedResource: resource,
            initialState: initialState,
            finalState: finalState,
            importedRtv: rtv,
            importedDsv: dsv));
        cachedCompileResult = null;
        return new(index);
    }

    /// <summary>CPU-only virtual texture import for pure compilation/culling/barrier tests without a GPU resource.</summary>
    internal RgTextureHandle ImportVirtualTexture(
        string name,
        ResourceStates initialState,
        ResourceStates finalState,
        int width,
        int height,
        Format format,
        ResourceFlags flags = ResourceFlags.AllowRenderTarget,
        Format? srvFormat = null)
    {
        EnsureGraphOpen();
        var desc = new RgTextureDesc(name, width, height, format, Flags: flags, SrvFormat: srvFormat);
        RgResourceHelper.ValidateTextureDesc(desc);

        int index = textures.Count;
        textures.Add(new RgTextureEntry(
            index,
            desc,
            isImported: true,
            importedResource: null,
            initialState: initialState,
            finalState: finalState,
            importedRtv: null,
            importedDsv: null));
        cachedCompileResult = null;
        return new(index);
    }

    public RgTextureHandle CreateTransientTexture(RgTextureDesc desc)
    {
        EnsureGraphOpen();
        RgResourceHelper.ValidateTextureDesc(desc);

        int index = textures.Count;
        textures.Add(new RgTextureEntry(
            index,
            desc,
            isImported: false,
            importedResource: null,
            initialState: ResourceStates.Common,
            finalState: ResourceStates.Common,
            importedRtv: null,
            importedDsv: null));
        cachedCompileResult = null;
        return new(index);
    }

    public RgBufferHandle ImportBuffer(
        string name,
        ID3D12Resource resource,
        ResourceStates initialState,
        ResourceStates finalState,
        ulong sizeInBytes)
    {
        EnsureGraphOpen();
        ArgumentNullException.ThrowIfNull(resource);
        var desc = new RgBufferDesc(name, sizeInBytes, resource.Description.Flags);
        RgResourceHelper.ValidateBufferDesc(desc);

        int index = buffers.Count;
        buffers.Add(new RgBufferEntry(
            index,
            desc,
            isImported: true,
            importedResource: resource,
            initialState: initialState,
            finalState: finalState));
        cachedCompileResult = null;
        return new(index);
    }

    /// <summary>CPU-only virtual buffer import for pure compilation/culling/barrier tests without a GPU resource.</summary>
    internal RgBufferHandle ImportVirtualBuffer(
        string name,
        ResourceStates initialState,
        ResourceStates finalState,
        ulong sizeInBytes,
        ResourceFlags flags = ResourceFlags.AllowUnorderedAccess)
    {
        EnsureGraphOpen();
        var desc = new RgBufferDesc(name, sizeInBytes, flags);
        RgResourceHelper.ValidateBufferDesc(desc);

        int index = buffers.Count;
        buffers.Add(new RgBufferEntry(
            index,
            desc,
            isImported: true,
            importedResource: null,
            initialState: initialState,
            finalState: finalState));
        cachedCompileResult = null;
        return new(index);
    }

    public RgBufferHandle CreateTransientBuffer(RgBufferDesc desc)
    {
        EnsureGraphOpen();
        RgResourceHelper.ValidateBufferDesc(desc);

        int index = buffers.Count;
        buffers.Add(new RgBufferEntry(
            index,
            desc,
            isImported: false,
            importedResource: null,
            initialState: ResourceStates.Common,
            finalState: ResourceStates.Common));
        cachedCompileResult = null;
        return new(index);
    }

    public void AddPass(
        string name,
        Action<RgPassBuilder> setup,
        Action<RgPassContext> execute,
        bool allowCull = true)
    {
        EnsureGraphOpen();
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Pass name must not be empty.", nameof(name));
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(execute);

        var builder = new RgPassBuilder(
            name,
            allowCull,
            textures.Count,
            buffers.Count,
            i => textures[i].Desc.Name,
            i => buffers[i].Desc.Name);
        setup(builder);

        passes.Add(new RgPassEntry(passes.Count, name, builder.AllowCull, builder.Accesses, execute));
        cachedCompileResult = null;
    }

    public RgCompileResult Compile()
    {
        EnsureGraphOpen();
        if (cachedCompileResult is not null) return cachedCompileResult;

        Func<RgAllocationQuery, RgAllocationInfo> allocator = runtime is not null
            ? QueryD3D12AllocationInfo
            : (defaultCpuAllocator ?? EstimateCpuAllocationInfo);

        return Compile(allocator);
    }

    public RgCompileResult Compile(Func<RgAllocationQuery, RgAllocationInfo> allocationProvider)
    {
        EnsureGraphOpen();
        ArgumentNullException.ThrowIfNull(allocationProvider);

        var result = RgCompiler.Compile(textures, buffers, passes, allocationProvider);
        cachedCompileResult = result;
        LastCompileResult = result;
        return result;
    }

    public RgExecutionStatistics Execute(D3D12RecordingContext context)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        EnsureGraphOpen();
        ArgumentNullException.ThrowIfNull(context);
        if (runtime is null || heapPool is null)
            throw new InvalidOperationException("RenderGraph was created without a D3D12GpuRuntime and cannot execute on GPU.");
        if (!ReferenceEquals(context.Runtime, runtime))
            throw new InvalidOperationException("D3D12RecordingContext belongs to a different D3D12GpuRuntime.");
        if (!runtime.IsRecording)
            throw new InvalidOperationException("RenderGraph.Execute requires an open GPU recording.");

        var compiled = cachedCompileResult ?? Compile(QueryD3D12AllocationInfo);
        long graphId = ++graphExecutionCounter;

        var device = context.Device;
        var commands = context.Commands;

        var textureResources = new ID3D12Resource?[textures.Count];
        var bufferResources = new ID3D12Resource?[buffers.Count];
        var textureRtvs = new CpuDescriptorHandle?[textures.Count];
        var textureDsvs = new CpuDescriptorHandle?[textures.Count];
        var textureReadOnlyDsvs = new CpuDescriptorHandle?[textures.Count];
        var categoryHeaps = new ID3D12Heap?[3];
        var heapCategoryReused = new bool[3];
        var heapCategoryReusedInSameFrame = new bool[3];

        // 1. Bind imported resources and their externally provided RTV/DSV descriptors.
        var importedReadOnlyDsvIndices = new List<int>();
        for (int i = 0; i < textures.Count; i++)
        {
            if (!textures[i].IsImported) continue;
            textureResources[i] = textures[i].ImportedResource
                ?? throw new InvalidOperationException($"Imported texture '{textures[i].Desc.Name}' has no backing ID3D12Resource.");
            textureRtvs[i] = textures[i].ImportedRtv;
            textureDsvs[i] = textures[i].ImportedDsv;
            if (textures[i].ImportedDsv.HasValue && (textures[i].Desc.Flags & ResourceFlags.AllowDepthStencil) != 0)
                importedReadOnlyDsvIndices.Add(i);
        }

        for (int i = 0; i < buffers.Count; i++)
        {
            if (!buffers[i].IsImported) continue;
            bufferResources[i] = buffers[i].ImportedResource
                ?? throw new InvalidOperationException($"Imported buffer '{buffers[i].Desc.Name}' has no backing ID3D12Resource.");
        }

        // 2. Acquire pooled per-slot ID3D12Heaps for each active HeapCategory.
        foreach (var (category, heapPlan) in compiled.HeapPlans)
        {
            if (heapPlan.TotalHeapBytes == 0UL) continue;
            categoryHeaps[(int)category] = heapPool.Acquire(
                category,
                heapPlan.TotalHeapBytes,
                heapPlan.HeapAlignment,
                graphId,
                out bool reused,
                out bool reusedInSameFrame);
            heapCategoryReused[(int)category] = reused;
            heapCategoryReusedInSameFrame[(int)category] = reusedInSameFrame;
        }

        // 3. Acquire/reuse placed resources on pooled heaps (zero per-sample FrameOwnedAllocations bloat).
        int transientRtvCount = 0;
        int transientDsvCount = 0;
        var transientRtvIndices = new List<int>();
        var transientDsvIndices = new List<int>();
        var firstUseReusedStateFixup = new List<(RgResourceId ResId, ResourceStates Before, ResourceStates After)>[compiled.ExecutedPasses.Count];

        foreach (var (resId, placement) in compiled.Placements)
        {
            var heap = categoryHeaps[(int)placement.HeapCategory]
                ?? throw new InvalidOperationException($"Missing backing heap for category {placement.HeapCategory}.");
            var lifetime = compiled.LifetimesByResource[resId];

            if (resId.Kind == RgResourceKind.Texture)
            {
                var entry = textures[resId.Index];
                var d3dDesc = ToD3D12Description(entry.Desc);
                bool allowsClearValue = (entry.Desc.Flags & (ResourceFlags.AllowRenderTarget | ResourceFlags.AllowDepthStencil)) != 0;
                ClearValue? clearValue = allowsClearValue ? entry.Desc.OptimizedClearValue : null;
                bool isDepthClear = (entry.Desc.Flags & ResourceFlags.AllowDepthStencil) != 0;
                var key = BuildPlacedKey(RgResourceKind.Texture, placement.Offset, d3dDesc, clearValue, isDepthClear);

                var placed = heapPool.AcquirePlacedResource(
                    placement.HeapCategory,
                    heap,
                    key,
                    d3dDesc,
                    lifetime.InitialState,
                    lifetime.FinalState,
                    clearValue,
                    $"ModernV2.RgTex.{entry.Desc.Name}",
                    graphId,
                    out bool placedReused,
                    out ResourceStates prevState);
                textureResources[resId.Index] = placed;
                if (placedReused && prevState != lifetime.InitialState && (uint)placement.FirstPassIndex < (uint)firstUseReusedStateFixup.Length)
                    (firstUseReusedStateFixup[placement.FirstPassIndex] ??= []).Add((resId, prevState, lifetime.InitialState));

                if ((entry.Desc.Flags & ResourceFlags.AllowRenderTarget) != 0)
                {
                    transientRtvCount++;
                    transientRtvIndices.Add(resId.Index);
                }
                if ((entry.Desc.Flags & ResourceFlags.AllowDepthStencil) != 0)
                {
                    transientDsvCount++;
                    transientDsvIndices.Add(resId.Index);
                }
            }
            else
            {
                var entry = buffers[resId.Index];
                var d3dDesc = ToD3D12Description(entry.Desc);
                var key = BuildPlacedKey(RgResourceKind.Buffer, placement.Offset, d3dDesc, null, isDepthClear: false);

                var placed = heapPool.AcquirePlacedResource(
                    placement.HeapCategory,
                    heap,
                    key,
                    d3dDesc,
                    lifetime.InitialState,
                    lifetime.FinalState,
                    clearValue: null,
                    $"ModernV2.RgBuf.{entry.Desc.Name}",
                    graphId,
                    out bool placedReused,
                    out ResourceStates prevState);
                bufferResources[resId.Index] = placed;
                if (placedReused && prevState != lifetime.InitialState && (uint)placement.FirstPassIndex < (uint)firstUseReusedStateFixup.Length)
                    (firstUseReusedStateFixup[placement.FirstPassIndex] ??= []).Add((resId, prevState, lifetime.InitialState));
            }
        }

        // 4. Automatically allocate transient RTV / DSV descriptors from runtime.Transients.Heap(...).
        if (transientRtvCount > 0)
        {
            var rtvHeap = runtime.Transients.Heap(new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, transientRtvCount));
            int rtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            var start = rtvHeap.GetCPUDescriptorHandleForHeapStart();
            for (int i = 0; i < transientRtvIndices.Count; i++)
            {
                int texIdx = transientRtvIndices[i];
                var desc = textures[texIdx].Desc;
                var resource = textureResources[texIdx]!;
                var handle = start;
                handle.Offset(i, rtvStride);

                if (desc.SampleCount > 1)
                {
                    var rtvDesc = desc.ArraySize > 1
                        ? new RenderTargetViewDescription
                        {
                            Format = RgResourceHelper.ResolveRtvFormat(desc),
                            ViewDimension = RenderTargetViewDimension.Texture2DMultisampledArray,
                            Texture2DMSArray = new Texture2DMultisampledArrayRenderTargetView
                            {
                                FirstArraySlice = 0,
                                ArraySize = desc.ArraySize,
                            },
                        }
                        : new RenderTargetViewDescription
                        {
                            Format = RgResourceHelper.ResolveRtvFormat(desc),
                            ViewDimension = RenderTargetViewDimension.Texture2DMultisampled,
                        };
                    device.CreateRenderTargetView(resource, rtvDesc, handle);
                }
                else if (desc.RtvFormat is not null || desc.ArraySize > 1)
                {
                    var rtvDesc = desc.ArraySize > 1
                        ? new RenderTargetViewDescription
                        {
                            Format = RgResourceHelper.ResolveRtvFormat(desc),
                            ViewDimension = RenderTargetViewDimension.Texture2DArray,
                            Texture2DArray = new Texture2DArrayRenderTargetView
                            {
                                FirstArraySlice = 0,
                                ArraySize = desc.ArraySize,
                                MipSlice = 0,
                                PlaneSlice = 0,
                            },
                        }
                        : new RenderTargetViewDescription
                        {
                            Format = RgResourceHelper.ResolveRtvFormat(desc),
                            ViewDimension = RenderTargetViewDimension.Texture2D,
                            Texture2D = new Texture2DRenderTargetView { MipSlice = 0, PlaneSlice = 0 },
                        };
                    device.CreateRenderTargetView(resource, rtvDesc, handle);
                }
                else
                {
                    device.CreateRenderTargetView(resource, null, handle);
                }

                textureRtvs[texIdx] = handle;
            }
        }

        int totalDsvDescriptors = transientDsvCount * 2 + importedReadOnlyDsvIndices.Count;
        if (totalDsvDescriptors > 0)
        {
            var dsvHeap = runtime.Transients.Heap(new DescriptorHeapDescription(DescriptorHeapType.DepthStencilView, totalDsvDescriptors));
            int dsvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.DepthStencilView);
            var start = dsvHeap.GetCPUDescriptorHandleForHeapStart();

            static DepthStencilViewDescription BuildBaseDsvDescription(RgTextureDesc desc, Format resolvedDsvFormat)
            {
                if (desc.SampleCount > 1)
                {
                    return desc.ArraySize > 1
                        ? new DepthStencilViewDescription
                        {
                            Format = resolvedDsvFormat,
                            ViewDimension = DepthStencilViewDimension.Texture2DMultisampledArray,
                            Texture2DMSArray = new Texture2DMultisampledArrayDepthStencilView
                            {
                                FirstArraySlice = 0,
                                ArraySize = desc.ArraySize,
                            },
                        }
                        : new DepthStencilViewDescription
                        {
                            Format = resolvedDsvFormat,
                            ViewDimension = DepthStencilViewDimension.Texture2DMultisampled,
                        };
                }

                return desc.ArraySize > 1
                    ? new DepthStencilViewDescription
                    {
                        Format = resolvedDsvFormat,
                        ViewDimension = DepthStencilViewDimension.Texture2DArray,
                        Texture2DArray = new Texture2DArrayDepthStencilView
                        {
                            FirstArraySlice = 0,
                            ArraySize = desc.ArraySize,
                            MipSlice = 0,
                        },
                    }
                    : new DepthStencilViewDescription
                    {
                        Format = resolvedDsvFormat,
                        ViewDimension = DepthStencilViewDimension.Texture2D,
                        Texture2D = new Texture2DDepthStencilView { MipSlice = 0 },
                    };
            }

            for (int i = 0; i < transientDsvIndices.Count; i++)
            {
                int texIdx = transientDsvIndices[i];
                var desc = textures[texIdx].Desc;
                var resource = textureResources[texIdx]!;
                var handle = start;
                handle.Offset(i, dsvStride);
                var handleRo = start;
                handleRo.Offset(transientDsvCount + i, dsvStride);

                var resolvedDsvFormat = RgResourceHelper.ResolveDsvFormat(desc);
                var roFlags = DepthStencilViewFlags.ReadOnlyDepth
                    | (RgResourceHelper.HasStencil(resolvedDsvFormat) ? DepthStencilViewFlags.ReadOnlyStencil : DepthStencilViewFlags.None);
                var baseDsvDesc = BuildBaseDsvDescription(desc, resolvedDsvFormat);

                if (desc.SampleCount > 1 || desc.DsvFormat is not null || RgResourceHelper.IsTypelessDepthFormat(desc.Format) || desc.ArraySize > 1)
                {
                    device.CreateDepthStencilView(resource, baseDsvDesc, handle);
                }
                else
                {
                    device.CreateDepthStencilView(resource, null, handle);
                }

                var roDsvDesc = baseDsvDesc;
                roDsvDesc.Flags = roFlags;
                device.CreateDepthStencilView(resource, roDsvDesc, handleRo);

                textureDsvs[texIdx] = handle;
                textureReadOnlyDsvs[texIdx] = handleRo;
            }

            for (int i = 0; i < importedReadOnlyDsvIndices.Count; i++)
            {
                int texIdx = importedReadOnlyDsvIndices[i];
                var desc = textures[texIdx].Desc;
                var resource = textureResources[texIdx]!;
                var handleRo = start;
                handleRo.Offset(transientDsvCount * 2 + i, dsvStride);

                var resolvedDsvFormat = RgResourceHelper.ResolveDsvFormat(desc);
                var roFlags = DepthStencilViewFlags.ReadOnlyDepth
                    | (RgResourceHelper.HasStencil(resolvedDsvFormat) ? DepthStencilViewFlags.ReadOnlyStencil : DepthStencilViewFlags.None);
                var roDsvDesc = BuildBaseDsvDescription(desc, resolvedDsvFormat);
                roDsvDesc.Flags = roFlags;
                device.CreateDepthStencilView(resource, roDsvDesc, handleRo);
                textureReadOnlyDsvs[texIdx] = handleRo;
            }
        }

        var executionState = new RgExecutionState(
            textures.ToArray(),
            buffers.ToArray(),
            textureResources,
            bufferResources,
            textureRtvs,
            textureDsvs,
            textureReadOnlyDsvs,
            compiled,
            heapCategoryReused);

        // Build quick lookup of transient RT/DS resources whose lifetime starts on a reused pooled heap
        // so cross-frame / cross-graph heap reuse also discards stale compressed RT/DS metadata cleanly,
        // and same-frame heap reuse emits D3D12 aliasing barriers before any resource access.
        var firstUseOnReusedHeap = new List<RgResourceId>[compiled.ExecutedPasses.Count];
        var firstUseOnSameFrameReusedHeap = new List<RgResourceId>[compiled.ExecutedPasses.Count];
        foreach (var (resId, placement) in compiled.Placements)
        {
            bool catReused = heapCategoryReused[(int)placement.HeapCategory];
            bool catSameFrameReused = heapCategoryReusedInSameFrame[(int)placement.HeapCategory];
            if (!catReused && !catSameFrameReused)
                continue;

            if ((uint)placement.FirstPassIndex < (uint)firstUseOnReusedHeap.Length)
            {
                if (catSameFrameReused)
                    (firstUseOnSameFrameReusedHeap[placement.FirstPassIndex] ??= []).Add(resId);

                if (catReused && resId.Kind == RgResourceKind.Texture)
                {
                    var desc = textures[resId.Index].Desc;
                    if ((desc.Flags & (ResourceFlags.AllowRenderTarget | ResourceFlags.AllowDepthStencil)) != 0)
                        (firstUseOnReusedHeap[placement.FirstPassIndex] ??= []).Add(resId);
                }
            }
        }

        int discardedAliasedCount = 0;
        int extraAliasingBarriers = 0;

        // 5. Execute passes in compiled topological order with batched Aliasing, Transition, UAV barriers, and DiscardResource.
        foreach (var compiledPass in compiled.ExecutedPasses)
        {
            var sameFrameList = firstUseOnSameFrameReusedHeap[compiledPass.ExecutedIndex];
            if (compiledPass.AliasingBarriers.Count > 0 || sameFrameList is not null)
            {
                barrierScratch.Clear();
                foreach (var ab in compiledPass.AliasingBarriers)
                {
                    barrierScratch.Add(ResourceBarrier.BarrierAliasing(
                        ResolveResource(ab.BeforeResource, textureResources, bufferResources),
                        ResolveResource(ab.AfterResource, textureResources, bufferResources)));
                }
                if (sameFrameList is not null)
                {
                    for (int si = 0; si < sameFrameList.Count; si++)
                    {
                        var resId = sameFrameList[si];
                        bool alreadyHandled = false;
                        foreach (var ab in compiledPass.AliasingBarriers)
                        {
                            if (ab.AfterResource == resId)
                            {
                                alreadyHandled = true;
                                break;
                            }
                        }
                        if (!alreadyHandled)
                        {
                            barrierScratch.Add(ResourceBarrier.BarrierAliasing(
                                null,
                                ResolveResource(resId, textureResources, bufferResources)));
                            extraAliasingBarriers++;
                        }
                    }
                }
                if (barrierScratch.Count > 0)
                    commands.ResourceBarrier(CollectionsMarshal.AsSpan(barrierScratch));
            }

            var stateFixups = firstUseReusedStateFixup[compiledPass.ExecutedIndex];
            if (stateFixups is not null || compiledPass.TransitionBarriers.Count > 0 || compiledPass.UavBarriers.Count > 0)
            {
                barrierScratch.Clear();
                if (stateFixups is not null)
                {
                    for (int fi = 0; fi < stateFixups.Count; fi++)
                    {
                        var fixup = stateFixups[fi];
                        barrierScratch.Add(ResourceBarrier.BarrierTransition(
                            ResolveResource(fixup.ResId, textureResources, bufferResources),
                            fixup.Before,
                            fixup.After));
                    }
                }
                foreach (var tb in compiledPass.TransitionBarriers)
                {
                    barrierScratch.Add(ResourceBarrier.BarrierTransition(
                        ResolveResource(tb.Resource, textureResources, bufferResources),
                        tb.Before,
                        tb.After));
                }
                foreach (var ub in compiledPass.UavBarriers)
                {
                    barrierScratch.Add(ResourceBarrier.BarrierUnorderedAccessView(
                        ResolveResource(ub.Resource, textureResources, bufferResources)));
                }
                commands.ResourceBarrier(CollectionsMarshal.AsSpan(barrierScratch));
            }

            // D3D12 Memory Aliasing invariant: after Aliasing + Transition barriers into RT/DS/UAV state,
            // call DiscardResource on every newly active aliased (or reused-heap) RT/DS texture before writing,
            // resetting hardware DCC/CMASK/HTILE compression metadata cleanly.
            var reusedList = firstUseOnReusedHeap[compiledPass.ExecutedIndex];
            if (compiledPass.AliasingBarriers.Count > 0 || reusedList is not null)
            {
                discardScratch.Clear();
                foreach (var ab in compiledPass.AliasingBarriers)
                    discardScratch.Add(ab.AfterResource);
                if (reusedList is not null)
                {
                    for (int ri = 0; ri < reusedList.Count; ri++)
                        discardScratch.Add(reusedList[ri]);
                }

                foreach (var resId in discardScratch)
                {
                    if (resId.Kind != RgResourceKind.Texture) continue;
                    var texDesc = textures[resId.Index].Desc;
                    if ((texDesc.Flags & (ResourceFlags.AllowRenderTarget | ResourceFlags.AllowDepthStencil)) == 0)
                        continue;
                    if (!compiledPass.ResourceStatesAtPass.TryGetValue(resId, out var passState))
                        continue;
                    if (passState is not (ResourceStates.RenderTarget or ResourceStates.DepthWrite or ResourceStates.UnorderedAccess))
                        continue;

                    commands.DiscardResource(ResolveResource(resId, textureResources, bufferResources));
                    discardedAliasedCount++;
                }
            }

            var passContext = new RgPassContext(context, compiledPass, executionState);
            passes[compiledPass.DeclaredIndex].Execute(passContext);
        }

        // 6. Transition all imported resources to their declared finalState before returning.
        if (compiled.FinalTransitions.Count > 0)
        {
            barrierScratch.Clear();
            foreach (var tb in compiled.FinalTransitions)
            {
                barrierScratch.Add(ResourceBarrier.BarrierTransition(
                    ResolveResource(tb.Resource, textureResources, bufferResources),
                    tb.Before,
                    tb.After));
            }
            commands.ResourceBarrier(CollectionsMarshal.AsSpan(barrierScratch));
        }

        var stats = compiled.ToStatistics(discardedAliasedCount);
        if (extraAliasingBarriers > 0)
            stats = stats with { AliasingBarrierCount = stats.AliasingBarrierCount + extraAliasingBarriers };
        LastStatistics = stats;
        return stats;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        heapPool?.Dispose();
        textures.Clear();
        buffers.Clear();
        passes.Clear();
        barrierScratch.Clear();
        cachedCompileResult = null;
        graphOpen = false;
    }

    private void EnsureGraphOpen()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!graphOpen)
            throw new InvalidOperationException("Call BeginGraph() before declaring resources, passes, or compiling.");
    }

    private RgAllocationInfo QueryD3D12AllocationInfo(RgAllocationQuery query)
    {
        var d3dDesc = query.TextureDesc is { } td
            ? ToD3D12Description(td)
            : ToD3D12Description(query.BufferDesc!);
        var info = runtime!.Device.GetResourceAllocationInfo(0, [d3dDesc]);
        if (info.SizeInBytes == ulong.MaxValue)
        {
            string name = query.TextureDesc?.Name ?? query.BufferDesc?.Name ?? query.ResourceId.ToString();
            throw new InvalidOperationException($"ID3D12Device.GetResourceAllocationInfo rejected resource description for '{name}'.");
        }
        return new RgAllocationInfo(info.SizeInBytes, info.Alignment);
    }

    private static RgAllocationInfo EstimateCpuAllocationInfo(RgAllocationQuery query)
    {
        if (query.BufferDesc is { } bd)
        {
            ulong size = RgResourceHelper.AlignUp(bd.SizeInBytes, RgResourceHelper.DefaultPlacementAlignment);
            return new RgAllocationInfo(size, RgResourceHelper.DefaultPlacementAlignment);
        }

        var td = query.TextureDesc!;
        ulong bpp = EstimateBytesPerPixel(td.Format);
        ulong levelBytes = checked((ulong)td.Width * (ulong)td.Height * bpp);
        ulong total = levelBytes;
        if (td.MipLevels > 1)
            total = checked(total + (levelBytes / 2UL));
        total = checked(total * (ulong)td.ArraySize * (ulong)td.SampleCount);
        ulong alignment = td.SampleCount > 1 ? 4UL * 1024UL * 1024UL : RgResourceHelper.DefaultPlacementAlignment;
        ulong aligned = RgResourceHelper.AlignUp(Math.Max(1UL, total), alignment);
        return new RgAllocationInfo(aligned, alignment);
    }

    private static ulong EstimateBytesPerPixel(Format format) => format switch
    {
        Format.R32G32B32A32_Float or Format.R32G32B32A32_UInt or Format.R32G32B32A32_SInt or Format.R32G32B32A32_Typeless => 16UL,
        Format.R16G16B16A16_Float or Format.R16G16B16A16_UNorm or Format.R16G16B16A16_Typeless or Format.R32G32_Float or Format.R32G8X24_Typeless or Format.D32_Float_S8X24_UInt => 8UL,
        Format.R16_Float or Format.R16_UNorm or Format.D16_UNorm or Format.R16_Typeless or Format.R8G8_UNorm => 2UL,
        Format.R8_UNorm or Format.R8_UInt or Format.A8_UNorm => 1UL,
        _ => 4UL,
    };

    internal static ResourceDescription ToD3D12Description(RgTextureDesc desc) =>
        ResourceDescription.Texture2D(
            desc.Format,
            (uint)desc.Width,
            (uint)desc.Height,
            arraySize: (ushort)desc.ArraySize,
            mipLevels: (ushort)desc.MipLevels,
            sampleCount: desc.SampleCount,
            sampleQuality: 0,
            flags: desc.Flags);

    internal static ResourceDescription ToD3D12Description(RgBufferDesc desc) =>
        ResourceDescription.Buffer(desc.SizeInBytes, desc.Flags);

    private static RgHeapPool.PlacedResourceKey BuildPlacedKey(
        RgResourceKind kind,
        ulong offset,
        in ResourceDescription desc,
        ClearValue? clearValue,
        bool isDepthClear)
    {
        if (clearValue is { } cv)
        {
            return new RgHeapPool.PlacedResourceKey(
                kind,
                offset,
                desc.Dimension,
                desc.Alignment,
                desc.Width,
                desc.Height,
                desc.DepthOrArraySize,
                desc.MipLevels,
                desc.Format,
                desc.SampleDescription.Count,
                desc.SampleDescription.Quality,
                desc.Layout,
                desc.Flags,
                HasClearValue: true,
                IsDepthClear: isDepthClear,
                ClearFormat: cv.Format,
                Clear0: isDepthClear ? cv.DepthStencil.Depth : cv.Color.R,
                Clear1: isDepthClear ? 0f : cv.Color.G,
                Clear2: isDepthClear ? 0f : cv.Color.B,
                Clear3: isDepthClear ? 0f : cv.Color.A,
                ClearStencil: isDepthClear ? cv.DepthStencil.Stencil : (byte)0);
        }

        return new RgHeapPool.PlacedResourceKey(
            kind,
            offset,
            desc.Dimension,
            desc.Alignment,
            desc.Width,
            desc.Height,
            desc.DepthOrArraySize,
            desc.MipLevels,
            desc.Format,
            desc.SampleDescription.Count,
            desc.SampleDescription.Quality,
            desc.Layout,
            desc.Flags,
            HasClearValue: false,
            IsDepthClear: false,
            ClearFormat: Format.Unknown,
            Clear0: 0f,
            Clear1: 0f,
            Clear2: 0f,
            Clear3: 0f,
            ClearStencil: 0);
    }

    private static ID3D12Resource ResolveResource(
        RgResourceId id,
        ID3D12Resource?[] textureResources,
        ID3D12Resource?[] bufferResources)
        => id.Kind == RgResourceKind.Texture
            ? textureResources[id.Index] ?? throw new InvalidOperationException($"Texture {id} is not materialized.")
            : bufferResources[id.Index] ?? throw new InvalidOperationException($"Buffer {id} is not materialized.");
}
