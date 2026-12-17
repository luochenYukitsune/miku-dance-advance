// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>Compositor stage where a screen-space post-process effect executes.</summary>
public enum D3D12PostProcessHookPoint
{
    BeforePostProcess = 0,
    BeforeBloom = 1,
    AfterToneCurve = 2,
    FinalOutput = 3,
}

/// <summary>One serial HLSL pixel sub-pass within a post-process effect (1..4 passes, space2 ABI).</summary>
public sealed record D3D12PostProcessSubPassDescriptor(
    string SubPassId,
    string HlslSource,
    string EntryPoint = "PSMain",
    IReadOnlyDictionary<string, string>? Defines = null,
    string? CacheKeySuffix = null,
    ReadOnlyMemory<byte> ConstantBufferData = default,
    IReadOnlyList<D3D12PluginTextureBinding>? TextureBindings = null,
    IReadOnlyList<D3D12PluginBufferBinding>? BufferBindings = null,
    string? ContentHash = null)
{
    private string? computedHash;

    internal string EffectiveContentHash => !string.IsNullOrEmpty(ContentHash)
        ? ContentHash
        : (computedHash ??= ComputeContentHash());

    public void Validate(int sceneTextureCount = -1)
    {
        D3D12StylePresetDefinition.ValidateIdentifier(SubPassId, nameof(SubPassId));
        ArgumentException.ThrowIfNullOrWhiteSpace(HlslSource);
        ValidateEntryPoint(EntryPoint, nameof(EntryPoint));

        if (ConstantBufferData.Length > D3D12PluginResourceLimits.MaxConstantBufferBytes)
            throw new ArgumentOutOfRangeException(nameof(ConstantBufferData),
                $"Post-process constant buffer exceeds {D3D12PluginResourceLimits.MaxConstantBufferBytes} bytes.");

        if (Defines is not null)
        {
            foreach (var (key, value) in Defines)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || char.IsAsciiDigit(key[0]))
                    throw new ArgumentException($"Invalid post-process shader macro identifier '{key}'.", nameof(Defines));
                if (value is null || value.Contains('\n') || value.Contains('\r'))
                    throw new ArgumentException($"Post-process shader macro '{key}' value cannot be null or multiline.", nameof(Defines));
            }
        }

        if (TextureBindings is not null)
        {
            if (TextureBindings.Count > D3D12PluginResourceLimits.MaxTextureSlots)
                throw new ArgumentOutOfRangeException(nameof(TextureBindings),
                    $"Post-process texture bindings exceed {D3D12PluginResourceLimits.MaxTextureSlots} slots.");
            int usedMask = 0;
            foreach (var binding in TextureBindings)
            {
                if (binding is null) throw new ArgumentException("TextureBindings cannot contain null.", nameof(TextureBindings));
                binding.Validate();
                if (sceneTextureCount >= 0 && binding.SceneTextureIndex >= sceneTextureCount)
                    throw new ArgumentOutOfRangeException(nameof(TextureBindings),
                        $"Post-process scene texture index {binding.SceneTextureIndex} is outside the frame texture table.");
                int bit = 1 << binding.SlotIndex;
                if ((usedMask & bit) != 0)
                    throw new ArgumentException($"Duplicate post-process texture binding for slot {binding.SlotIndex}.", nameof(TextureBindings));
                usedMask |= bit;
            }
        }

        if (BufferBindings is not null)
        {
            if (BufferBindings.Count > D3D12PluginResourceLimits.MaxStructuredBufferSlots)
                throw new ArgumentOutOfRangeException(nameof(BufferBindings),
                    $"Post-process buffer bindings exceed {D3D12PluginResourceLimits.MaxStructuredBufferSlots} slots.");
            int usedMask = 0;
            foreach (var binding in BufferBindings)
            {
                if (binding is null) throw new ArgumentException("BufferBindings cannot contain null.", nameof(BufferBindings));
                binding.Validate();
                if (binding.Kind != D3D12PluginBufferKind.CustomStructured && binding.Data.IsEmpty)
                    throw new ArgumentException("Screen-space post-process buffers require CustomStructured or explicit Data.", nameof(BufferBindings));
                int bit = 1 << binding.SlotIndex;
                if ((usedMask & bit) != 0)
                    throw new ArgumentException($"Duplicate post-process buffer binding for slot {binding.SlotIndex}.", nameof(BufferBindings));
                usedMask |= bit;
            }
        }
    }

    internal static void ValidateEntryPoint(string entryPoint, string paramName)
    {
        if (string.IsNullOrWhiteSpace(entryPoint)
            || entryPoint.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')
            || char.IsAsciiDigit(entryPoint[0]))
            throw new ArgumentException($"Invalid HLSL entry point '{entryPoint}'.", paramName);
    }

    private string ComputeContentHash()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        static void FeedString(IncrementalHash h, string? s)
        {
            byte[] bytes = s is null ? [] : Encoding.UTF8.GetBytes(s);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, s is null ? -1 : bytes.Length);
            h.AppendData(len);
            if (bytes.Length > 0) h.AppendData(bytes);
        }

        FeedString(hash, SubPassId);
        FeedString(hash, HlslSource);
        FeedString(hash, EntryPoint);
        FeedString(hash, CacheKeySuffix);
        if (Defines is not null)
        {
            foreach (var pair in Defines.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                FeedString(hash, pair.Key);
                FeedString(hash, pair.Value);
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>Neutral GPU descriptor for one ordered screen-space post-process effect.</summary>
public sealed record D3D12PostProcessEffectDescriptor(
    string EffectId,
    D3D12PostProcessHookPoint HookPoint,
    bool Enabled,
    bool NeedsSceneDepth,
    IReadOnlyList<D3D12PostProcessSubPassDescriptor> SubPasses,
    bool IsMissing = false)
{
    public const int MaxSubPasses = 4;

    public bool IsActive => Enabled && !IsMissing && SubPasses.Count > 0;

    public void Validate(int sceneTextureCount = -1)
    {
        D3D12StylePresetDefinition.ValidateIdentifier(EffectId, nameof(EffectId));
        if (!Enum.IsDefined(HookPoint))
            throw new ArgumentOutOfRangeException(nameof(HookPoint));
        if (SubPasses is null)
            throw new ArgumentNullException(nameof(SubPasses));

        if (!Enabled || IsMissing)
            return;

        if (SubPasses.Count is < 1 or > MaxSubPasses)
            throw new ArgumentOutOfRangeException(nameof(SubPasses),
                $"Active post-process effect '{EffectId}' must declare 1..{MaxSubPasses} sub-passes, got {SubPasses.Count}.");

        foreach (var subPass in SubPasses)
        {
            if (subPass is null)
                throw new ArgumentException($"Post-process effect '{EffectId}' cannot contain null sub-passes.", nameof(SubPasses));
            subPass.Validate(sceneTextureCount);
        }
    }
}

/// <summary>Ordered stack of screen-space post-process effects across the 4 compositor hook points.</summary>
public sealed class D3D12PostProcessStackDescriptor
{
    public static D3D12PostProcessStackDescriptor Empty { get; } = new([]);

    public IReadOnlyList<D3D12PostProcessEffectDescriptor> Effects { get; }
    public float TimeSeconds { get; init; }
    public uint FrameIndex { get; init; }
    public bool IsEmpty { get; }
    public bool NeedsSceneDepthAtBeforePostProcess { get; }

    public D3D12PostProcessStackDescriptor(
        IEnumerable<D3D12PostProcessEffectDescriptor> effects,
        float timeSeconds = 0f,
        uint frameIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(effects);
        var list = effects.ToArray();
        foreach (var item in list)
        {
            if (item is null)
                throw new ArgumentException("Post-process effect stack cannot contain null entries.", nameof(effects));
        }
        Effects = Array.AsReadOnly(list);
        TimeSeconds = timeSeconds;
        FrameIndex = frameIndex;
        IsEmpty = !list.Any(static e => e.IsActive);
        NeedsSceneDepthAtBeforePostProcess = list.Any(static e =>
            e.IsActive && e.HookPoint == D3D12PostProcessHookPoint.BeforePostProcess && e.NeedsSceneDepth);
    }

    internal bool HasActiveAt(D3D12PostProcessHookPoint hook)
    {
        if (IsEmpty) return false;
        for (int i = 0; i < Effects.Count; i++)
        {
            var e = Effects[i];
            if (e.IsActive && e.HookPoint == hook) return true;
        }
        return false;
    }

    public void Validate(OriginalFrameScene frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!float.IsFinite(TimeSeconds))
            throw new ArgumentOutOfRangeException(nameof(TimeSeconds), "TimeSeconds must be finite.");
        int texCount = frame.Surface.Snapshot.Textures.Count;
        for (int i = 0; i < Effects.Count; i++)
            Effects[i].Validate(texCount);

        bool pathTracing = frame.Options?.PipelineMode == RenderPipelineMode.PathTracing;
        if (!pathTracing && NeedsSceneDepthAtBeforePostProcess && !(frame.Options?.WriteDepth ?? true))
            throw new NotSupportedException("Screen-space post-process effect with NeedsSceneDepth requires surface depth writes (WriteDepth = true).");
    }
}
