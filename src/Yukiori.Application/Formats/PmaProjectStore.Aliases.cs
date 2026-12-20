// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;

namespace Yukiori.Application;

public static partial class PmaProjectStore
{
    internal sealed class LoadedFiles(FileData[] files)
    {
        public FileData[] All { get; } = files;
        public HashSet<string> TrackPaths { get; } = new(StringComparer.Ordinal);

        // Archive paths are unique ignoring case. A PMD toon can resolve with different
        // casing on disk. Owner and extension identities remain exact logical paths.
        public Dictionary<string, HashSet<string>> ModelsByFile { get; } = new(StringComparer.OrdinalIgnoreCase);

        // Only a verified portable manifest can pin all members. A reference to
        // an individual texture or an unrelated sidecar pins just that file.
        public Dictionary<string, string> VerifiedModelByManifest { get; } = new(StringComparer.Ordinal);

        public void RegisterPortableFile(string model, string path)
        {
            RegisterModelFile(model, path);
            if (path.EndsWith("/manifest.json", StringComparison.Ordinal))
                VerifiedModelByManifest[path] = model;
        }

        // Only an original that survives the final model and extension selection can prevent publication.
        public Dictionary<string, (string Reference, string Texture)> LocalTextureNames { get; } = new(StringComparer.Ordinal);

        // Loose models may share a texture. Record only dependencies proven by the
        // model reader or the verified portable manifest, never directory siblings.
        public void RegisterModelFile(string model, string path)
        {
            if (!ModelsByFile.TryGetValue(path, out var owners))
                ModelsByFile.Add(path, owners = new(StringComparer.Ordinal));
            owners.Add(model);
        }
    }

    // A pinned bundle may no longer be an actor's original or edited version
    // on the next open. Rebuild its ownership so removing the extension releases it.
    private static void RegisterExtensionBundles(string stage, Manifest manifest, PmaLoadOptions limits,
        LoadedFiles inventory, CancellationToken token)
    {
        if (manifest.OptionalExtensions.Count == 0) return;
        HashSet<string>? referenced = null;
        foreach (var file in inventory.All)
        {
            token.ThrowIfCancellationRequested();
            if (file.Length > PortableModelAssets.MaxManifestBytes
                || !file.Path.EndsWith("/manifest.json", StringComparison.Ordinal)
                || inventory.VerifiedModelByManifest.ContainsKey(file.Path)
                || file.Path != PortableModelAssets.ManifestPath(file.Sha256)) continue;
            if (referenced is null)
            {
                referenced = new(StringComparer.Ordinal);
                foreach (var value in manifest.OptionalExtensions.Values) CollectNames(value, referenced);
            }
            if (!referenced.Contains(file.Path)) continue;
            try
            {
                PortableModelAssets.Verify(stage, [file.Sha256], [], token,
                    PortableModelAssets.Limits.FromPma(limits), inventory.RegisterPortableFile);
            }
            catch (JsonException)
            {
                // An optional extension can own a different manifest schema. Verify
                // registers nothing until the entire bundle passes. Keep opaque bytes.
            }
        }
    }

    // An original and the live model can share one extracted file. Material reload can
    // change that file or its textures. Use the freshly captured disk bundle only for
    // changed originals, never just because the current writer would encode them differently.
    // When the caller explicitly opted in to leaving missing dependencies empty, an unreadable
    // extracted dependency also counts as changed so the empty-slot bundle replaces the old one.
    internal static Dictionary<string, string> ReloadedOriginals(PmaRetainedState? retained,
        IReadOnlyDictionary<Guid, string> originals, CancellationToken token,
        bool leaveMissingModelDependenciesEmpty = false)
    {
        var changed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (retained is null) return changed;
        // Different actors can share an original while using distinct edited models.
        var candidates = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in retained.Models)
            if (originals.TryGetValue(item.ObjectId, out var current) && current != item.EditedModelPath)
                candidates.TryAdd(item.EditedModelPath, current);
        if (candidates.Count == 0) return changed;
        Func<string, bool> isCandidate = candidates.ContainsKey;
        foreach (var file in retained.Files.All)
        {
            token.ThrowIfCancellationRequested();
            if (!retained.Files.ModelsByFile.TryGetValue(file.Path, out var owners) || !owners.Any(isCandidate)) continue;
            bool matches;
            try
            {
                using var input = File.OpenRead(Path.Combine(retained.Directory, file.Path));
                matches = input.Length == file.Length && Hash(input, token, file.Length) == file.Sha256;
            }
            catch (Exception exception) when (leaveMissingModelDependenciesEmpty
                && exception is IOException or UnauthorizedAccessException)
            {
                matches = false;
            }
            if (matches) continue;
            foreach (string model in owners)
                if (candidates.Remove(model, out var replacement)) changed.Add(model, replacement);
            if (candidates.Count == 0) break;
        }
        return changed;
    }

    // Paths are identities even when multiple files share one blob. Only the validated input
    // inventory supplies names and bytes. Never open a path supplied by an extension.
    private static IEnumerable<FileData> RetainedAliases(PmaRetainedState retained, PmaModelVersion[] models,
        PmaSaveData captured, List<FileData> staged, CancellationToken token)
    {
        var output = staged.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        // The raw source is a byte-for-byte backup. Even when it shares the old model
        // path, only a retained model or extension pins that model's dependencies.
        var rawSources = models.Select(model => model.OriginalSourcePath).ToHashSet(StringComparer.Ordinal);
        var referenced = ReferencedPaths(models, captured, output, token);
        foreach (var (index, model) in retained.Files.VerifiedModelByManifest)
            if (referenced.Contains(index)) referenced.Add(model);
        foreach (var (model, local) in retained.Files.LocalTextureNames)
            if (referenced.Contains(model))
                throw new PmaTextureAliasException(model, local.Reference, local.Texture);
        Func<string, bool> isReferenced = referenced.Contains;
        foreach (var file in retained.Files.All)
        {
            token.ThrowIfCancellationRequested();
            string path = file.Path;
            if (path == "project.mmdscene") continue;
            bool managed = retained.Files.TrackPaths.Contains(path) || path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.Ordinal);
            retained.Files.ModelsByFile.TryGetValue(path, out var owners);
            bool pinned = rawSources.Contains(path) || referenced.Contains(path) || owners?.Any(isReferenced) == true;
            if (!pinned && (managed || owners is not null)) continue;

            if (output.TryGetValue(path, out var existing))
            {
                if (existing != file)
                    throw new InvalidDataException($"Retained package file conflicts with staged content: {path}");
                continue;
            }
            // Never resurrect media, motion or renderer resources that an edit or format filter removed.
            if (managed)
                throw new InvalidDataException($"A retained package entry still references a removed resource: {path}");
            yield return file;
        }
    }

    private static HashSet<string> ReferencedPaths(PmaModelVersion[] models, PmaSaveData captured,
        Dictionary<string, FileData> staged, CancellationToken token)
    {
        var referenced = models.Select(model => model.OriginalModelPath).ToHashSet(StringComparer.Ordinal);
        // An extension may be rewritten, renamed or added while retaining a package path.
        // Only the final selection determines which input names must still resolve.
        foreach (var (key, value) in captured.Extensions)
        {
            token.ThrowIfCancellationRequested();
            var replacements = VerifiedReplacements(key, captured, staged, token);
            if (replacements is null)
            {
                CollectNames(value, referenced);
                continue;
            }
            // Subtract locally. Another extension may still need the original at the same name.
            var names = new HashSet<string>(StringComparer.Ordinal);
            CollectNames(value, names);
            names.ExceptWith(replacements);
            referenced.UnionWith(names);
        }
        return referenced;
    }

    private static IEnumerable<string>? VerifiedReplacements(string key, PmaSaveData captured,
        Dictionary<string, FileData> staged, CancellationToken token)
    {
        // Accessory persistence already checked the selected payload and bytes in ValidateSelected.
        if (captured.Options.AccessoryPersistence is { } accessory && key == accessory.ExtensionName)
            return accessory.RequiredResourcePaths.Where(captured.AdditionalResources.ContainsKey);

        // Only owners bound to the published payload remain. Check the outgoing manifest
        // even for omitted overrides: the retained bytes may now be stale.
        if (!captured.Options.ResourceExtensions.TryGetValue(key, out var owner)) return null;
        foreach (var file in owner.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!staged.TryGetValue(file.Path, out var actual) || actual.Path != file.Path
                || actual.Length != file.Length || actual.Sha256 != file.Sha256)
                throw new InvalidDataException($"Selected resource disagrees with extension {key}: {file.Path}");
        }
        return owner.Files.Select(file => file.Path).Where(captured.AdditionalResources.ContainsKey);
    }

    private static void CollectNames(JsonElement value, HashSet<string> names)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                names.Add(value.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) CollectNames(item, names);
                break;
            case JsonValueKind.Object:
                foreach (var item in value.EnumerateObject())
                {
                    names.Add(item.Name);
                    CollectNames(item.Value, names);
                }
                break;
        }
    }
}
