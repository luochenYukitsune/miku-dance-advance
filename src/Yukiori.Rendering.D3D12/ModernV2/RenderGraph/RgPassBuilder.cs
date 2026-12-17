// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2.RenderGraph;

internal sealed class RgResourceAccess
{
    public RgResourceAccess(RgResourceId resource, ResourceStates state, bool reads, bool writes)
    {
        Resource = resource;
        State = state;
        Reads = reads;
        Writes = writes;
    }

    public RgResourceId Resource { get; }
    public ResourceStates State { get; set; }
    public bool Reads { get; set; }
    public bool Writes { get; set; }
}

internal sealed class RgPassBuilder
{
    private readonly string passName;
    private readonly int textureCount;
    private readonly int bufferCount;
    private readonly Func<int, string> getTextureName;
    private readonly Func<int, string> getBufferName;
    private readonly List<RgResourceAccess> accesses = [];
    private readonly Dictionary<RgResourceId, int> accessLookup = [];

    internal RgPassBuilder(
        string passName,
        bool allowCull,
        int textureCount,
        int bufferCount,
        Func<int, string> getTextureName,
        Func<int, string> getBufferName)
    {
        this.passName = passName;
        AllowCull = allowCull;
        this.textureCount = textureCount;
        this.bufferCount = bufferCount;
        this.getTextureName = getTextureName;
        this.getBufferName = getBufferName;
    }

    internal bool AllowCull { get; private set; }
    internal IReadOnlyList<RgResourceAccess> Accesses => accesses;

    public RgPassBuilder Read(RgTextureHandle handle, RgResourceUsage usage)
    {
        ValidateTextureHandle(handle);
        AddAccess(
            new(RgResourceKind.Texture, handle.Index),
            getTextureName(handle.Index),
            RgResourceHelper.ToResourceState(usage),
            reads: true,
            writes: false);
        return this;
    }

    public RgPassBuilder Write(RgTextureHandle handle, RgResourceUsage usage)
    {
        ValidateTextureHandle(handle);
        if (!RgResourceHelper.IsWriteCapableUsage(usage))
            throw new ArgumentException($"Usage '{usage}' is read-only and cannot be used with Write() in pass '{passName}'.", nameof(usage));

        AddAccess(
            new(RgResourceKind.Texture, handle.Index),
            getTextureName(handle.Index),
            RgResourceHelper.ToResourceState(usage),
            reads: false,
            writes: true);
        return this;
    }

    public RgPassBuilder Read(RgBufferHandle handle, RgResourceUsage usage)
    {
        ValidateBufferHandle(handle);
        AddAccess(
            new(RgResourceKind.Buffer, handle.Index),
            getBufferName(handle.Index),
            RgResourceHelper.ToResourceState(usage),
            reads: true,
            writes: false);
        return this;
    }

    public RgPassBuilder Write(RgBufferHandle handle, RgResourceUsage usage)
    {
        ValidateBufferHandle(handle);
        if (!RgResourceHelper.IsWriteCapableUsage(usage))
            throw new ArgumentException($"Usage '{usage}' is read-only and cannot be used with Write() in pass '{passName}'.", nameof(usage));

        AddAccess(
            new(RgResourceKind.Buffer, handle.Index),
            getBufferName(handle.Index),
            RgResourceHelper.ToResourceState(usage),
            reads: false,
            writes: true);
        return this;
    }

    public RgPassBuilder HasSideEffects()
    {
        AllowCull = false;
        return this;
    }

    private void ValidateTextureHandle(RgTextureHandle handle)
    {
        if (!handle.IsValid || handle.Index >= textureCount)
            throw new ArgumentOutOfRangeException(nameof(handle), handle, $"Invalid texture handle in pass '{passName}'.");
    }

    private void ValidateBufferHandle(RgBufferHandle handle)
    {
        if (!handle.IsValid || handle.Index >= bufferCount)
            throw new ArgumentOutOfRangeException(nameof(handle), handle, $"Invalid buffer handle in pass '{passName}'.");
    }

    private void AddAccess(RgResourceId resource, string resourceName, ResourceStates state, bool reads, bool writes)
    {
        if (accessLookup.TryGetValue(resource, out int existingIndex))
        {
            var existing = accesses[existingIndex];
            existing.State = RgResourceHelper.CombinePassStates(passName, resourceName, existing.State, state);
            existing.Reads |= reads;
            existing.Writes |= writes;
            return;
        }

        accessLookup[resource] = accesses.Count;
        accesses.Add(new(resource, state, reads, writes));
    }
}

internal sealed class RgPassContext
{
    private readonly D3D12RecordingContext recordingContext;
    private readonly RgCompiledPass compiledPass;
    private readonly RgExecutionState executionState;

    internal RgPassContext(
        D3D12RecordingContext recordingContext,
        RgCompiledPass compiledPass,
        RgExecutionState executionState)
    {
        this.recordingContext = recordingContext;
        this.compiledPass = compiledPass;
        this.executionState = executionState;
    }

    public string PassName => compiledPass.Name;
    public int PassIndex => compiledPass.ExecutedIndex;
    internal D3D12RecordingContext RecordingContext => recordingContext;
    internal D3D12GpuRuntime Runtime => recordingContext.Runtime;
    public ID3D12Device Device => recordingContext.Device;
    public ID3D12GraphicsCommandList Commands => recordingContext.Commands;

    public ID3D12Resource GetResource(RgTextureHandle handle)
        => executionState.GetTextureResource(handle, PassIndex, PassName);

    public ID3D12Resource GetResource(RgBufferHandle handle)
        => executionState.GetBufferResource(handle, PassIndex, PassName);

    public CpuDescriptorHandle GetRtv(RgTextureHandle handle)
        => TryGetRtv(handle, out var rtv)
            ? rtv
            : throw new InvalidOperationException($"Texture '{GetDesc(handle).Name}' does not have an RTV in pass '{PassName}'.");

    public bool TryGetRtv(RgTextureHandle handle, out CpuDescriptorHandle rtv)
        => executionState.TryGetTextureRtv(handle, PassIndex, out rtv);

    public CpuDescriptorHandle GetDsv(RgTextureHandle handle)
        => TryGetDsv(handle, out var dsv)
            ? dsv
            : throw new InvalidOperationException($"Texture '{GetDesc(handle).Name}' does not have a DSV in pass '{PassName}'.");

    public bool TryGetDsv(RgTextureHandle handle, out CpuDescriptorHandle dsv)
        => executionState.TryGetTextureDsv(handle, PassIndex, out dsv);

    public CpuDescriptorHandle GetReadOnlyDsv(RgTextureHandle handle)
        => TryGetReadOnlyDsv(handle, out var dsv)
            ? dsv
            : throw new InvalidOperationException($"Texture '{GetDesc(handle).Name}' does not have a read-only DSV in pass '{PassName}'.");

    public bool TryGetReadOnlyDsv(RgTextureHandle handle, out CpuDescriptorHandle dsv)
        => executionState.TryGetTextureReadOnlyDsv(handle, PassIndex, out dsv);

    public RgTextureDesc GetDesc(RgTextureHandle handle)
        => executionState.GetTextureDesc(handle);

    public RgBufferDesc GetDesc(RgBufferHandle handle)
        => executionState.GetBufferDesc(handle);

    public bool WasAliasedAndNeedsClear(RgTextureHandle handle)
        => executionState.WasTextureAliasedAndNeedsClear(handle, PassIndex);

    public bool WasAliasedAndNeedsClear(RgBufferHandle handle)
        => executionState.WasBufferAliasedAndNeedsClear(handle, PassIndex);

    public ResourceStates GetCurrentState(RgTextureHandle handle)
    {
        var id = new RgResourceId(RgResourceKind.Texture, handle.Index);
        return compiledPass.ResourceStatesAtPass.TryGetValue(id, out var state)
            ? state
            : executionState.GetTrackedTextureState(handle);
    }

    public ResourceStates GetCurrentState(RgBufferHandle handle)
    {
        var id = new RgResourceId(RgResourceKind.Buffer, handle.Index);
        return compiledPass.ResourceStatesAtPass.TryGetValue(id, out var state)
            ? state
            : executionState.GetTrackedBufferState(handle);
    }

    public Format GetSrvFormat(RgTextureHandle handle) => RgResourceHelper.ResolveSrvFormat(GetDesc(handle));
    public Format GetRtvFormat(RgTextureHandle handle) => RgResourceHelper.ResolveRtvFormat(GetDesc(handle));
    public Format GetDsvFormat(RgTextureHandle handle) => RgResourceHelper.ResolveDsvFormat(GetDesc(handle));
    public Format GetUavFormat(RgTextureHandle handle) => RgResourceHelper.ResolveUavFormat(GetDesc(handle));
}

internal sealed class RgExecutionState
{
    private readonly RgTextureEntry[] textures;
    private readonly RgBufferEntry[] buffers;
    private readonly ID3D12Resource?[] textureResources;
    private readonly ID3D12Resource?[] bufferResources;
    private readonly CpuDescriptorHandle?[] textureRtvs;
    private readonly CpuDescriptorHandle?[] textureDsvs;
    private readonly CpuDescriptorHandle?[] textureReadOnlyDsvs;
    private readonly RgCompileResult compileResult;
    private readonly bool[] heapCategoryReused;

    internal RgExecutionState(
        RgTextureEntry[] textures,
        RgBufferEntry[] buffers,
        ID3D12Resource?[] textureResources,
        ID3D12Resource?[] bufferResources,
        CpuDescriptorHandle?[] textureRtvs,
        CpuDescriptorHandle?[] textureDsvs,
        CpuDescriptorHandle?[] textureReadOnlyDsvs,
        RgCompileResult compileResult,
        bool[] heapCategoryReused)
    {
        this.textures = textures;
        this.buffers = buffers;
        this.textureResources = textureResources;
        this.bufferResources = bufferResources;
        this.textureRtvs = textureRtvs;
        this.textureDsvs = textureDsvs;
        this.textureReadOnlyDsvs = textureReadOnlyDsvs;
        this.compileResult = compileResult;
        this.heapCategoryReused = heapCategoryReused;
    }

    internal ID3D12Resource GetTextureResource(RgTextureHandle handle, int passIndex, string passName)
    {
        ValidateTextureHandle(handle);
        ValidateTransientLifetime(new(RgResourceKind.Texture, handle.Index), textures[handle.Index].IsImported, textures[handle.Index].Desc.Name, passIndex, passName);
        return textureResources[handle.Index]
            ?? throw new InvalidOperationException($"Texture '{textures[handle.Index].Desc.Name}' was culled or not materialized for pass '{passName}'.");
    }

    internal ID3D12Resource GetBufferResource(RgBufferHandle handle, int passIndex, string passName)
    {
        ValidateBufferHandle(handle);
        ValidateTransientLifetime(new(RgResourceKind.Buffer, handle.Index), buffers[handle.Index].IsImported, buffers[handle.Index].Desc.Name, passIndex, passName);
        return bufferResources[handle.Index]
            ?? throw new InvalidOperationException($"Buffer '{buffers[handle.Index].Desc.Name}' was culled or not materialized for pass '{passName}'.");
    }

    internal bool TryGetTextureRtv(RgTextureHandle handle, int passIndex, out CpuDescriptorHandle rtv)
    {
        ValidateTextureHandle(handle);
        if (!IsLiveAtPass(new(RgResourceKind.Texture, handle.Index), textures[handle.Index].IsImported, passIndex))
        {
            rtv = default;
            return false;
        }
        if (textureRtvs[handle.Index] is CpuDescriptorHandle value)
        {
            rtv = value;
            return true;
        }
        rtv = default;
        return false;
    }

    internal bool TryGetTextureDsv(RgTextureHandle handle, int passIndex, out CpuDescriptorHandle dsv)
    {
        ValidateTextureHandle(handle);
        if (!IsLiveAtPass(new(RgResourceKind.Texture, handle.Index), textures[handle.Index].IsImported, passIndex))
        {
            dsv = default;
            return false;
        }
        if (textureDsvs[handle.Index] is CpuDescriptorHandle value)
        {
            dsv = value;
            return true;
        }
        dsv = default;
        return false;
    }

    internal bool TryGetTextureReadOnlyDsv(RgTextureHandle handle, int passIndex, out CpuDescriptorHandle dsv)
    {
        ValidateTextureHandle(handle);
        if (!IsLiveAtPass(new(RgResourceKind.Texture, handle.Index), textures[handle.Index].IsImported, passIndex))
        {
            dsv = default;
            return false;
        }
        if (textureReadOnlyDsvs[handle.Index] is CpuDescriptorHandle value)
        {
            dsv = value;
            return true;
        }
        dsv = default;
        return false;
    }

    internal RgTextureDesc GetTextureDesc(RgTextureHandle handle)
    {
        ValidateTextureHandle(handle);
        return textures[handle.Index].Desc;
    }

    internal RgBufferDesc GetBufferDesc(RgBufferHandle handle)
    {
        ValidateBufferHandle(handle);
        return buffers[handle.Index].Desc;
    }

    internal bool WasTextureAliasedAndNeedsClear(RgTextureHandle handle, int passIndex)
    {
        ValidateTextureHandle(handle);
        if (textures[handle.Index].IsImported) return false;
        return WasTransientAliasedAtPass(new(RgResourceKind.Texture, handle.Index), passIndex);
    }

    internal bool WasBufferAliasedAndNeedsClear(RgBufferHandle handle, int passIndex)
    {
        ValidateBufferHandle(handle);
        if (buffers[handle.Index].IsImported) return false;
        return WasTransientAliasedAtPass(new(RgResourceKind.Buffer, handle.Index), passIndex);
    }

    internal ResourceStates GetTrackedTextureState(RgTextureHandle handle)
    {
        ValidateTextureHandle(handle);
        return compileResult.GetLifetime(handle).InitialState;
    }

    internal ResourceStates GetTrackedBufferState(RgBufferHandle handle)
    {
        ValidateBufferHandle(handle);
        return compileResult.GetLifetime(handle).InitialState;
    }

    private bool WasTransientAliasedAtPass(RgResourceId id, int passIndex)
    {
        if (!compileResult.Placements.TryGetValue(id, out var placement)) return false;
        if (passIndex != placement.FirstPassIndex) return false;
        return placement.NeedsAliasingBarrier || heapCategoryReused[(int)placement.HeapCategory];
    }

    private void ValidateTextureHandle(RgTextureHandle handle)
    {
        if (!handle.IsValid || handle.Index >= textures.Length)
            throw new ArgumentOutOfRangeException(nameof(handle), handle, "Texture handle is out of range.");
    }

    private void ValidateBufferHandle(RgBufferHandle handle)
    {
        if (!handle.IsValid || handle.Index >= buffers.Length)
            throw new ArgumentOutOfRangeException(nameof(handle), handle, "Buffer handle is out of range.");
    }

    private bool IsLiveAtPass(RgResourceId id, bool isImported, int passIndex)
    {
        if (isImported) return true;
        if (!compileResult.Placements.TryGetValue(id, out var placement)) return false;
        return passIndex >= placement.FirstPassIndex && passIndex <= placement.LastPassIndex;
    }

    private void ValidateTransientLifetime(RgResourceId id, bool isImported, string name, int passIndex, string passName)
    {
        if (isImported) return;
        if (!compileResult.Placements.TryGetValue(id, out var placement))
            throw new InvalidOperationException($"Transient resource '{name}' was culled and cannot be accessed in pass '{passName}'.");
        if (passIndex < placement.FirstPassIndex || passIndex > placement.LastPassIndex)
            throw new InvalidOperationException(
                $"Transient resource '{name}' lifetime is [{placement.FirstPassIndex}, {placement.LastPassIndex}] and cannot be accessed in pass '{passName}' (index {passIndex}).");
    }
}
