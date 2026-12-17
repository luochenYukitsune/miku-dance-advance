// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application;

public sealed record PmaPluginBoneBinding(
    int Mode,
    string? BoneName = null,
    float[]? LocalForward = null,
    float[]? LocalUp = null,
    float[]? FixedWorldForward = null,
    float[]? FixedWorldRight = null);

public sealed record PmaPluginParameterBag(
    string StyleId,
    string ModeId,
    IReadOnlyDictionary<string, int>? TextureSlots = null,
    IReadOnlyDictionary<string, double>? NumberValues = null,
    IReadOnlyDictionary<string, bool>? BoolValues = null,
    IReadOnlyDictionary<string, float[]>? VectorValues = null,
    IReadOnlyDictionary<string, string>? StringValues = null,
    PmaPluginBoneBinding? BoneBinding = null)
{
    internal void Validate(string contextName)
    {
        if (string.IsNullOrWhiteSpace(StyleId) || StyleId.Length > 128)
            throw new InvalidDataException($"{contextName}: StyleId must be 1..128 characters.");
        if (ModeId is null || ModeId.Length > 128)
            throw new InvalidDataException($"{contextName}: ModeId cannot exceed 128 characters.");
        if (TextureSlots is { Count: > 256 } || NumberValues is { Count: > 512 } || BoolValues is { Count: > 512 }
            || VectorValues is { Count: > 512 } || StringValues is { Count: > 512 })
            throw new InvalidDataException($"{contextName}: Parameter count exceeds budget.");
        if (NumberValues is not null)
        {
            foreach (var pair in NumberValues)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || !double.IsFinite(pair.Value))
                    throw new InvalidDataException($"{contextName}: NumberValues must have non-empty keys and finite values.");
            }
        }
        if (VectorValues is not null)
        {
            foreach (var pair in VectorValues)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null || pair.Value.Length > 16 || pair.Value.Any(v => !float.IsFinite(v)))
                    throw new InvalidDataException($"{contextName}: VectorValues must have valid keys and finite components.");
            }
        }
        if (BoneBinding is { } bb)
        {
            if (bb.Mode is not (0 or 1))
                throw new InvalidDataException($"{contextName}: Invalid BoneBinding mode.");
            ValidateVec3(bb.LocalForward, nameof(bb.LocalForward));
            ValidateVec3(bb.LocalUp, nameof(bb.LocalUp));
            ValidateVec3(bb.FixedWorldForward, nameof(bb.FixedWorldForward));
            ValidateVec3(bb.FixedWorldRight, nameof(bb.FixedWorldRight));
        }

        void ValidateVec3(float[]? vec, string field)
        {
            if (vec is not null && (vec.Length != 3 || vec.Any(v => !float.IsFinite(v))))
                throw new InvalidDataException($"{contextName}: {field} must be a finite 3-component vector.");
        }
    }
}

public sealed record PmaStyleGlobalParametersDocument(
    IReadOnlyDictionary<string, PmaPluginParameterBag> Styles);

public sealed record PmaPostProcessStackEntry(
    string EffectId,
    bool Enabled,
    PmaPluginParameterBag? Parameters = null);

public sealed record PmaPostProcessStackDocument(
    IReadOnlyList<PmaPostProcessStackEntry> Entries);

public sealed record PmaSkyEnvironmentDocument(
    bool Enabled,
    string? EnvironmentId,
    PmaPluginParameterBag? Parameters = null);

/// <summary>Versioned neutral JSON codecs for modern plugin rendering extensions in <c>.pma</c> packages.</summary>
public static class PmaPluginExtensionCodecs
{
    public const int CurrentVersion = 1;
    public const int MaxExtensionBytes = 4 * 1024 * 1024;
    public const int MaxStackEntries = 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32
    };

    private sealed record StyleGlobalsWire(int Version, Dictionary<string, PmaPluginParameterBag> Styles);
    private sealed record PostProcessWire(int Version, PmaPostProcessStackEntry[] Entries);
    private sealed record SkyEnvWire(int Version, bool Enabled, string? EnvironmentId, PmaPluginParameterBag? Parameters);

    public static JsonElement? EncodeStyleGlobalParameters(PmaStyleGlobalParametersDocument? document)
    {
        if (document is null || document.Styles.Count == 0)
            return null;
        if (document.Styles.Count > MaxStackEntries)
            throw new InvalidDataException("StyleGlobalParameters exceeds maximum style count.");

        var copy = new Dictionary<string, PmaPluginParameterBag>(document.Styles.Count, StringComparer.Ordinal);
        foreach (var (styleId, bag) in document.Styles.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(styleId) || styleId.Length > 128)
                throw new InvalidDataException("StyleId must be 1..128 characters.");
            if (bag is null)
                throw new InvalidDataException($"Style '{styleId}' parameters cannot be null.");
            bag.Validate(PmaProjectStore.StyleGlobalParametersExtensionName);
            copy.Add(styleId, bag);
        }
        return SerializeChecked(new StyleGlobalsWire(CurrentVersion, copy), PmaProjectStore.StyleGlobalParametersExtensionName);
    }

    public static PmaStyleGlobalParametersDocument DecodeStyleGlobalParameters(JsonElement element)
    {
        var wire = DeserializeChecked<StyleGlobalsWire>(element, PmaProjectStore.StyleGlobalParametersExtensionName);
        if (wire.Version != CurrentVersion || wire.Styles is null || wire.Styles.Count > MaxStackEntries)
            throw new InvalidDataException("Unsupported or invalid org.mda.style-global-parameters extension.");
        var result = new Dictionary<string, PmaPluginParameterBag>(wire.Styles.Count, StringComparer.Ordinal);
        foreach (var (styleId, bag) in wire.Styles)
        {
            if (string.IsNullOrWhiteSpace(styleId) || styleId.Length > 128 || bag is null)
                throw new InvalidDataException("Invalid style entry in org.mda.style-global-parameters.");
            bag.Validate(PmaProjectStore.StyleGlobalParametersExtensionName);
            result.Add(styleId, bag);
        }
        return new PmaStyleGlobalParametersDocument(new ReadOnlyDictionary<string, PmaPluginParameterBag>(result));
    }

    public static JsonElement? EncodePostProcessStack(PmaPostProcessStackDocument? document)
    {
        if (document is null || document.Entries.Count == 0)
            return null;
        if (document.Entries.Count > MaxStackEntries)
            throw new InvalidDataException("PostProcessStack exceeds maximum entry count.");

        var entries = new PmaPostProcessStackEntry[document.Entries.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = document.Entries[i] ?? throw new InvalidDataException("PostProcessStack entry cannot be null.");
            if (string.IsNullOrWhiteSpace(entry.EffectId) || entry.EffectId.Length > 256)
                throw new InvalidDataException("PostProcessStack EffectId must be 1..256 characters.");
            entry.Parameters?.Validate(PmaProjectStore.PostProcessStackExtensionName);
            entries[i] = entry;
        }
        return SerializeChecked(new PostProcessWire(CurrentVersion, entries), PmaProjectStore.PostProcessStackExtensionName);
    }

    public static PmaPostProcessStackDocument DecodePostProcessStack(JsonElement element)
    {
        var wire = DeserializeChecked<PostProcessWire>(element, PmaProjectStore.PostProcessStackExtensionName);
        if (wire.Version != CurrentVersion || wire.Entries is null || wire.Entries.Length > MaxStackEntries)
            throw new InvalidDataException("Unsupported or invalid org.mda.postprocess-stack extension.");
        foreach (var entry in wire.Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.EffectId) || entry.EffectId.Length > 256)
                throw new InvalidDataException("Invalid entry in org.mda.postprocess-stack.");
            entry.Parameters?.Validate(PmaProjectStore.PostProcessStackExtensionName);
        }
        return new PmaPostProcessStackDocument(Array.AsReadOnly(wire.Entries));
    }

    public static JsonElement? EncodeSkyEnvironment(PmaSkyEnvironmentDocument? document)
    {
        if (document is null || (!document.Enabled && string.IsNullOrWhiteSpace(document.EnvironmentId) && document.Parameters is null))
            return null;
        if (document.EnvironmentId is { Length: > 256 })
            throw new InvalidDataException("SkyEnvironment EnvironmentId exceeds 256 characters.");
        document.Parameters?.Validate(PmaProjectStore.SkyEnvironmentExtensionName);
        return SerializeChecked(
            new SkyEnvWire(CurrentVersion, document.Enabled, document.EnvironmentId, document.Parameters),
            PmaProjectStore.SkyEnvironmentExtensionName);
    }

    public static PmaSkyEnvironmentDocument DecodeSkyEnvironment(JsonElement element)
    {
        var wire = DeserializeChecked<SkyEnvWire>(element, PmaProjectStore.SkyEnvironmentExtensionName);
        if (wire.Version != CurrentVersion || wire.EnvironmentId is { Length: > 256 })
            throw new InvalidDataException("Unsupported or invalid org.mda.sky-environment extension.");
        wire.Parameters?.Validate(PmaProjectStore.SkyEnvironmentExtensionName);
        return new PmaSkyEnvironmentDocument(wire.Enabled, wire.EnvironmentId, wire.Parameters);
    }

    private static JsonElement SerializeChecked<T>(T value, string extensionName)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (utf8.Length > MaxExtensionBytes)
            throw new InvalidDataException($"Extension '{extensionName}' exceeds the {MaxExtensionBytes}-byte budget.");
        using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 32 });
        return doc.RootElement.Clone();
    }

    private static T DeserializeChecked<T>(JsonElement element, string extensionName)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Extension '{extensionName}' must be a JSON object.");
        string raw = element.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > MaxExtensionBytes)
            throw new InvalidDataException($"Extension '{extensionName}' exceeds the {MaxExtensionBytes}-byte budget.");
        try
        {
            return JsonSerializer.Deserialize<T>(raw, Json)
                ?? throw new InvalidDataException($"Extension '{extensionName}' deserialized to null.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid JSON in extension '{extensionName}': {error.Message}", error);
        }
    }
}
