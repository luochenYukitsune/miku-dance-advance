// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>Shared internal validation, generation, editing, restore and PMA persistence helpers
/// for detached generated material pipelines.</summary>
internal static class D3D12GeneratedMaterialShared
{
    internal const long MaxGeneratedBytes = 256L * 1024 * 1024;
    internal const int MaxPreparedTextures = 4096;
    internal const int MaxManifestBytes = 16 * 1024 * 1024;

    private static readonly byte[] WhiteFallbackRgba = [255, 255, 255, 255];
    private static readonly SceneTexture WhiteFallbackTexture = new("generated-white-diffuse-input", 1, 1, WhiteFallbackRgba);

    internal readonly record struct PreparedSelection(int LocalMaterialIndex, D3D12GeneratedPmxMapOptions Options);
    internal readonly record struct GeneratedPmaPayload(Guid ObjectId, OriginalFrameScene SourceRest,
        D3D12MaterialBindingProfile Profile, byte[] ManifestBytes);

    internal static PreparedSelection[] ValidateAndSortSelections<TSelection>(OriginalFrameScene sourceRest,
        IEnumerable<TSelection> selections, string stableId, string name, int mapsPerMaterial,
        Func<TSelection, int> getLocalMaterialIndex, Func<TSelection, D3D12GeneratedPmxMapOptions> getOptions,
        CancellationToken cancellationToken) where TSelection : class
    {
        ArgumentNullException.ThrowIfNull(sourceRest); ArgumentNullException.ThrowIfNull(selections);
        cancellationToken.ThrowIfCancellationRequested();
        var source = sourceRest.Surface.Snapshot;
        // Capture rejects evaluated/deformed geometry. Never strip a dynamic flag to disguise posed inputs as rest.
        var originalLayout = D3D12MaterialBindingLayout.Capture(sourceRest);
        _ = new D3D12MaterialBindingProfile(stableId, name, originalLayout.Fingerprint, []);
        var raw = selections.Take(D3D12MaterialBindingProfile.MaxMaterials + 1).ToArray();
        if (raw.Length is 0 or > D3D12MaterialBindingProfile.MaxMaterials)
            throw new ArgumentException("Select 1 to 4096 explicit source-local materials.", nameof(selections));
        if ((long)source.Textures.Count + (long)mapsPerMaterial * raw.Length > MaxPreparedTextures)
            throw new ArgumentException("The prepared source cannot exceed 4096 texture slots.", nameof(selections));

        var seen = new HashSet<int>(raw.Length);
        var normalized = new PreparedSelection[raw.Length];
        long generatedBytes = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = raw[i]; ArgumentNullException.ThrowIfNull(item);
            var options = getOptions(item); ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            generatedBytes += (long)options.MapSize * options.MapSize * 4L * mapsPerMaterial;
            if (generatedBytes > MaxGeneratedBytes)
                throw new ArgumentException("Selected generated maps exceed the aggregate 256 MiB RGBA8 budget.", nameof(selections));
            int localMaterialIndex = getLocalMaterialIndex(item);
            if ((uint)localMaterialIndex >= (uint)source.Materials.Count)
                throw new ArgumentOutOfRangeException(nameof(selections), "A selected source-local material does not exist.");
            if (!seen.Add(localMaterialIndex))
                throw new ArgumentException("Select each material only once.", nameof(selections));
            int ordinal = source.Materials[localMaterialIndex].DiffuseTexture;
            if (ordinal >= 0 && source.Textures[ordinal].Kind != SceneTextureKind.Image)
                throw new ArgumentException("Auxiliary generation requires an Image diffuse input; procedural toons are not source images.", nameof(selections));
            normalized[i] = new(localMaterialIndex, options);
        }

        Array.Sort(normalized, static (left, right) => left.LocalMaterialIndex.CompareTo(right.LocalMaterialIndex));
        return normalized;
    }

    internal static (int DiffuseOrdinal, SceneTexture Input, D3D12GeneratedPmxMaterialMapResult Generated)
        GenerateBaseMaps(SceneSnapshot source, PreparedSelection item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int diffuseOrdinal = source.Materials[item.LocalMaterialIndex].DiffuseTexture;
        var input = diffuseOrdinal < 0 ? WhiteFallbackTexture : source.Textures[diffuseOrdinal];
        return (diffuseOrdinal, input, D3D12GeneratedPmxMaterialMaps.Generate(input, item.Options, cancellationToken));
    }

    internal static OriginalFrameScene ReplaceTextures(OriginalFrameScene original, IEnumerable<SceneTexture> textures)
    {
        var source = original.Surface.Snapshot;
        var snapshot = new SceneSnapshot(source.Vertices, source.Indices, source.Materials, textures,
            source.World, source.Camera, source.LightDirection, source.AdditionalUvs, source.RawRadialSeeds);
        return new(new(snapshot, original.Surface.Materials, original.Surface.Profile), original.Outline,
            original.OutlineOptions, original.Options, original.Materials, original.Lighting, original.EditorOverlay);
    }

    internal static D3D12MaterialBindingProfileRow RefreshGuards(D3D12MaterialBindingProfileRow row, D3D12MaterialBindingLayout layout)
        => row with { TextureGuards = row.TextureGuards.Select(guard => layout.CaptureTexture(guard.SourceSceneTextureOrdinal)).ToArray() };

    internal static void ReplaceGeneratedSlot(SceneTexture[] textures, int firstGeneratedOrdinal, int ordinal, SceneTexture replacement)
    {
        if (ordinal < firstGeneratedOrdinal || ordinal >= textures.Length)
            throw new ArgumentException("Only appended generated texture slots can be edited.");
        if (replacement.Kind != SceneTextureKind.Image || replacement.Width != textures[ordinal].Width
            || replacement.Height != textures[ordinal].Height)
            throw new ArgumentException("An edited map must be an Image with the generated map's exact dimensions.", nameof(replacement));
        textures[ordinal] = replacement;
    }

    internal static (OriginalFrameScene Frame, D3D12MaterialBindingLayout Layout, D3D12MaterialBindingProfile Profile)
        ApplyEditedTextures(OriginalFrameScene sourceRest, D3D12MaterialBindingProfile profile, SceneTexture[] textures)
    {
        var frame = ReplaceTextures(sourceRest, textures);
        var layout = D3D12MaterialBindingLayout.Capture(frame);
        // A reopened profile can also use a generated slot in its palette/base-image inputs.
        // Refresh the complete selected image graph rather than only the root guards.
        var rows = profile.Materials.Select(row => RefreshGuards(row, layout));
        var updatedProfile = new D3D12MaterialBindingProfile(profile.StableId, profile.Name, layout.Fingerprint, rows,
            layout.Version, profile.OutlineWidths, profile.PipelineId, profile.GuessMaterialRoles);
        return (frame, layout, updatedProfile);
    }

    internal static TManifest DeserializeManifest<TManifest>(ReadOnlySpan<byte> manifest, JsonSerializerOptions json) where TManifest : class
    {
        if (manifest.Length is 0 or > MaxManifestBytes)
            throw new InvalidDataException("Generated material manifest exceeds its byte budget or is empty.");
        try { return JsonSerializer.Deserialize<TManifest>(manifest, json) ?? throw new InvalidDataException("Missing manifest."); }
        catch (JsonException error) { throw new InvalidDataException("Malformed generated material manifest.", error); }
    }

    internal static void EnsureNoAuthoredSlotOverlap(OriginalFrameScene sourceRest, int firstGeneratedOrdinal)
    {
        var source = sourceRest.Surface.Snapshot;
        // An existing authored diffuse/toon/sphere slot must never become editable generated storage.
        for (int i = 0; i < source.Materials.Count; i++)
        {
            var material = source.Materials[i];
            if (material.DiffuseTexture >= firstGeneratedOrdinal || material.ToonTexture >= firstGeneratedOrdinal
                || sourceRest.Surface.Materials[i].SphereTexture >= firstGeneratedOrdinal)
                throw new InvalidDataException("Generated slots overlap original material texture inputs.");
        }
    }

    internal static void ValidateSourceDiffuseInput(SceneSnapshot source, int localMaterialIndex, int firstGeneratedOrdinal,
        int expectedSourceOrdinal, int? expectedWidth, int? expectedHeight, bool requireDimensions, string expectedSha256,
        Dictionary<int, string> sourceHashes, out int sourceOrdinal, out int width, out int height, out string sourceHash)
    {
        sourceOrdinal = source.Materials[localMaterialIndex].DiffuseTexture;
        if (expectedSourceOrdinal != sourceOrdinal || sourceOrdinal < -1 || sourceOrdinal >= firstGeneratedOrdinal)
            throw new InvalidDataException("Generated material source ordinal does not match its original diffuse input.");
        if (sourceOrdinal >= 0 && source.Textures[sourceOrdinal].Kind != SceneTextureKind.Image)
            throw new InvalidDataException("Generated material source must be an original Image.");
        width = sourceOrdinal < 0 ? 1 : source.Textures[sourceOrdinal].Width;
        height = sourceOrdinal < 0 ? 1 : source.Textures[sourceOrdinal].Height;
        if (requireDimensions && (expectedWidth != width || expectedHeight != height)
            || !requireDimensions && (expectedWidth is not null || expectedHeight is not null))
            throw new InvalidDataException("Generated material source dimensions do not match its original input.");
        if (!sourceHashes.TryGetValue(sourceOrdinal, out string? cachedHash))
        {
            cachedHash = Convert.ToHexString(SHA256.HashData(sourceOrdinal < 0 ? WhiteFallbackRgba : source.Textures[sourceOrdinal].Rgba));
            sourceHashes.Add(sourceOrdinal, cachedHash);
        }
        sourceHash = cachedHash;
        if (expectedSha256 != sourceHash)
            throw new InvalidDataException("Generated material source RGBA hash does not match the original diffuse input.");
    }

    internal static Vector3 ResolveBaseColor(OriginalFrameScene frame, int localMaterialIndex)
    {
        var eg = OriginalStyleMath.ResolveHostColors(frame.Surface.Snapshot.Materials[localMaterialIndex], frame.Surface.Profile).EgColor;
        return Vector3.Clamp(new(eg.X, eg.Y, eg.Z), Vector3.Zero, Vector3.One);
    }

    internal static D3D12CharacterMaterialRole ResolveRole(D3D12GeneratedPmxSurfaceKind kind)
        => kind == D3D12GeneratedPmxSurfaceKind.Hair ? D3D12CharacterMaterialRole.Hair : D3D12CharacterMaterialRole.Body;

    private static ReadOnlyDictionary<string, T> Map<T>((string Key, T Value)[] entries)
    {
        var dict = new Dictionary<string, T>(entries.Length, StringComparer.Ordinal);
        foreach (var (k, v) in entries) dict.Add(k, v);
        return new(dict);
    }

    internal static IReadOnlyDictionary<string, int> Slots(params (string Key, D3D12MaterialBindingProfileTexture Guard)[] entries)
    {
        var dict = new Dictionary<string, int>(entries.Length, StringComparer.Ordinal);
        foreach (var (k, g) in entries) dict.Add(k, g.SourceSceneTextureOrdinal);
        return new ReadOnlyDictionary<string, int>(dict);
    }

    internal static IReadOnlyDictionary<string, double> Numbers(params (string Key, double Value)[] entries) => Map(entries);
    internal static IReadOnlyDictionary<string, bool> Bools(params (string Key, bool Value)[] entries) => Map(entries);
    internal static IReadOnlyDictionary<string, string> Strings(params (string Key, string Value)[] entries) => Map(entries);

    internal static IReadOnlyDictionary<string, float[]> Vectors(params (string Key, Vector3 Value)[] entries)
    {
        var dict = new Dictionary<string, float[]>(entries.Length, StringComparer.Ordinal);
        foreach (var (k, v) in entries) dict.Add(k, [v.X, v.Y, v.Z]);
        return new ReadOnlyDictionary<string, float[]>(dict);
    }

    internal static string BuildManifestPath(string prefix, Guid objectId)
    {
        if (objectId == Guid.Empty) throw new ArgumentException("A nonempty instance identity is required.", nameof(objectId));
        return prefix + objectId.ToString("N") + ".json";
    }

    internal static PmaSaveOptions CreateGeneratedPmaSaveOptions<TEntry>(SceneProjectSession project,
        IEnumerable<TEntry> entries, PmaSaveOptions? options, Func<TEntry, GeneratedPmaPayload> extract,
        Func<Guid, string> manifestPath, string tooManyMessage, string duplicatePrefix) where TEntry : class
    {
        ArgumentNullException.ThrowIfNull(project); ArgumentNullException.ThrowIfNull(entries);
        options ??= new(); ArgumentNullException.ThrowIfNull(options.AdditionalResources);
        var selected = entries.Take(D3D12MaterialBindingProfile.MaxMaterials + 1).ToArray();
        if (selected.Length > D3D12MaterialBindingProfile.MaxMaterials)
            throw new ArgumentException(tooManyMessage, nameof(entries));
        var resources = options.AdditionalResources.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var claimed = resources.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mappings = new List<D3D12MaterialBindingPmaEntry>(selected.Length);
        foreach (var entry in selected)
        {
            ArgumentNullException.ThrowIfNull(entry);
            var payload = extract(entry);
            string path = manifestPath(payload.ObjectId);
            if (!claimed.Add(path)) throw new ArgumentException(duplicatePrefix + path, nameof(entries));
            resources.Add(path, payload.ManifestBytes);
            mappings.Add(new(payload.ObjectId, payload.Profile, payload.SourceRest));
        }
        return D3D12MaterialBindingPma.CreateSaveOptions(project, mappings, options with { AdditionalResources = resources });
    }
}
