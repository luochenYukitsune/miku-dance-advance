// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Rights;

namespace Yukiori.Application.Rights;

internal readonly record struct ModelCredit(string Key, string Source, string Portable, string? LiveEdit = null)
{
    // A regular private save keeps the original backup and its optional archive
    // even after replacement. A divergent edited version needs its own evidence.
    internal ModelCredit ForArchive() => Source == Portable ? this : new(Source, Source, Source);
}

/// <summary>Identities of the reviewed assets, independent of their filenames or display names.</summary>
public sealed class ProjectRightsInspection
{
    public IReadOnlyList<AssetRightsRecord> Records { get; }
    public IReadOnlyDictionary<Guid, string> ModelKeys { get; }
    internal IReadOnlyDictionary<Guid, ModelCredit> Models { get; }
    internal IReadOnlyDictionary<Guid, string> Motions { get; }
    internal IReadOnlyDictionary<Guid, string> Media { get; }
    internal string? SceneMotion { get; }

    // Authorship and review flags do not imply a rename. Preserve explicit names
    // and archived names whose provenance is absent from the v1 archive.
    private readonly HashSet<string> preservedNames;

    internal ProjectRightsInspection(IReadOnlyList<AssetRightsRecord> records,
        IReadOnlyDictionary<Guid, ModelCredit> models, IReadOnlyDictionary<Guid, string> motions,
        IReadOnlyDictionary<Guid, string> media, string? sceneMotion, IEnumerable<string> preservedNames)
    {
        Records = Array.AsReadOnly(records.ToArray());
        Models = models;
        ModelKeys = models.ToDictionary(pair => pair.Key, pair => pair.Value.Key).AsReadOnly();
        Motions = motions;
        Media = media;
        SceneMotion = sceneMotion;
        this.preservedNames = preservedNames.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Returns another review. The project, original extraction and undo stack remain unchanged.</summary>
    public ProjectRightsInspection Revise(params AssetRightsOverride[] changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var available = Records.Select(r => r.AssetKey).ToHashSet(StringComparer.Ordinal);
        if (changes.Any(change => !available.Remove(change.AssetKey)))
            throw new ArgumentException("Unknown or duplicate asset key.", nameof(changes));
        var renamed = changes.Where(change => change.DisplayName is not null).Select(change => change.AssetKey);
        return new(RightsCreditAggregator.AggregateRecords(Records, changes), Models, Motions, Media, SceneMotion,
            preservedNames.Concat(renamed));
    }

    /// <summary>Excluding all owners of a motion removes its bytes and adds it to the missing list.
    /// A motion also used by a surviving actor is kept unless explicitly excluded.</summary>
    public SharePackagePreflightPlan PlanShare(IEnumerable<string> excludedKeys, CreditLanguage language = CreditLanguage.ZhCn)
    {
        var excluded = new HashSet<string>(excludedKeys, StringComparer.Ordinal);
        if (!excluded.IsSubsetOf(Records.Select(r => r.AssetKey)))
            throw new ArgumentException("Unknown exclusion. Inspect the project again.", nameof(excludedKeys));
        var kept = Motions.Where(p => !excluded.Contains(ModelKeys[p.Key])).Select(p => p.Value)
            .ToHashSet(StringComparer.Ordinal);
        if (SceneMotion is not null) kept.Add(SceneMotion);
        foreach (string key in Motions.Values)
            if (!kept.Contains(key)) excluded.Add(key);
        return SharePackageRightsPlanner.CreatePlan(Records, SaveAudienceMode.PublicSharePackage, excluded, language);
    }

    /// <summary>Carry document edits forward only for assets whose content keys still match.</summary>
    public ProjectRightsInspection WithCreditsFrom(ProjectRightsInspection previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var saved = previous.Records.ToDictionary(r => r.AssetKey, StringComparer.Ordinal);
        var current = Records.Select(record => saved.TryGetValue(record.AssetKey, out var credit)
            ? credit with
            {
                AssetKind = record.AssetKind,
                DisplayName = previous.preservedNames.Contains(record.AssetKey) ? credit.DisplayName : record.DisplayName
            } : record).ToArray();
        var retainedNames = current.Select(record => record.AssetKey).Where(previous.preservedNames.Contains);
        return new(current, Models, Motions, Media, SceneMotion, preservedNames.Concat(retainedNames));
    }

    public void RequireCurrent(SceneProjectSession session, CancellationToken token)
    {
        var current = SceneProjectRightsInspector.Inspect(session, cancellationToken: token);
        if (!Matches(Models, current.Models) || !Matches(Motions, current.Motions)
            || !Matches(Media, current.Media) || SceneMotion != current.SceneMotion)
            throw new InvalidOperationException("Project assets changed. Review the exclusions again.");

        static bool Matches<T>(IReadOnlyDictionary<Guid, T> old, IReadOnlyDictionary<Guid, T> now) where T : IEquatable<T>
            => old.Count == now.Count && old.All(pair => now.TryGetValue(pair.Key, out var key) && pair.Value.Equals(key));
    }
}

/// <summary>Offline inspection of native PMA assets. Companion text is opt-in and never read from extracted packages.</summary>
public static class SceneProjectRightsInspector
{
    private const int MaxReadmes = 4;
    private static readonly string[] CompanionNames =
    [
        "readme.txt", "readme.md", "read_me.txt", "read me.txt", "りーどみー.txt", "リードミー.txt",
        "利用規約.txt", "規約.txt", "使用说明.txt", "使用条款.txt", "说明.txt", "license.txt", "terms.txt"
    ];

    public static ProjectRightsInspection Inspect(SceneProjectSession session, bool scanCompanionReadmes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        var authored = session.CaptureAuthoredContent();
        if (authored.Accessories.Count != 0)
            throw new NotSupportedException("Independent Classic accessories cannot be shared as native PMA assets.");
        var inputs = new List<RightsAnalysisInput>();
        var models = new Dictionary<Guid, ModelCredit>();
        var motions = new Dictionary<Guid, string>();
        var media = new Dictionary<Guid, string>();
        var byId = authored.Motions.ToDictionary(m => m.ObjectId);
        var retained = session.PmaRetention;
        var entries = PmaAssetRightsExtension.Entries(retained);
        var retainedModels = RetainedModels(retained, entries);
        var sources = new Dictionary<string, ModelCredit>(AssetPathSafety.PathComparer);
        var convertedPmd = new Dictionary<string, string>(AssetPathSafety.PathComparer);
        foreach (var item in session.Objects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(item.SourcePath);
            if (!sources.TryGetValue(path, out var credit))
            {
                string source = ModelKey(path, cancellationToken);
                credit = retainedModels.TryGetValue(path, out var saved) && saved.Source == source
                    ? saved : new(source, source, source);
                sources.Add(path, credit);
            }
            if (byId.TryGetValue(item.Id, out var binding) && HasModelEdit(path, binding.Model, credit.Source, convertedPmd))
            {
                string edited = PortableKey(item, binding.Model, cancellationToken);
                if (edited != credit.Source && edited != PortableKey(item, null, cancellationToken))
                {
                    if (entries?.ContainsKey(edited) == true)
                        throw new InvalidDataException("The edited model already has a separate archived credit.");
                    credit = credit with { Key = edited, LiveEdit = edited };
                }
            }
            models.Add(item.Id, credit);
            var kind = item.Role switch
            {
                ModelRole.Environment => RightsAssetKind.Stage,
                ModelRole.Prop => RightsAssetKind.Accessory,
                _ => RightsAssetKind.Model
            };
            var metadata = binding is not null
                ? AssetRightsMetadataReader.FromPmxModel(binding.Model)
                : ReadHeader(item.SourcePath);
            var companions = scanCompanionReadmes && retained is null ? ReadCompanions(item.SourcePath, cancellationToken) : null;
            inputs.Add(RightsAnalysisInput.FromRawMetadata(credit.Key, metadata, kind, item.Name, companions));
        }
        foreach (var binding in authored.Motions)
        {
            if (binding.Asset is not { } asset)
                throw new NotSupportedException("A bound motion requires a captured asset for sharing.");
            motions.Add(binding.ObjectId, AddMotion(asset));
        }
        string? scene = authored.SceneMotion is { } camera ? AddMotion(camera) : null;
        foreach (var track in session.Media)
        {
            string key = Key(track.Asset.Sha256);
            media.Add(track.Id, key);
            inputs.Add(new(key, RightsAssetKind.Media, AssetSourceFormat.Media, track.Asset.Name));
        }

        // Aggregation is by digest. Reject independent owners before they can
        // inherit a review or silently disappear together from the missing list.
        var otherKeys = motions.Values.Concat(media.Values).ToHashSet(StringComparer.Ordinal);
        if (scene is not null) otherKeys.Add(scene);
        foreach (var group in models.Values.GroupBy(m => m.Key, StringComparer.Ordinal))
            if (otherKeys.Contains(group.Key) || group.Distinct().Skip(1).Any())
                throw new InvalidDataException("Different assets have the same model credit key.");
        var records = RightsCreditAggregator.Aggregate(inputs);
        if (entries is not null) records = PmaAssetRightsExtension.Restore(records, entries);
        return new(records, models.AsReadOnly(), motions.AsReadOnly(), media.AsReadOnly(), scene, entries?.Keys ?? []);

        string AddMotion(SceneMotionAsset asset)
        {
            string key = Key(asset.Sha256);
            inputs.Add(RightsAnalysisInput.FromRawMetadata(key, AssetRightsMetadataReader.FromVmdMotion(asset.Motion),
                displayNameOverride: asset.Name));
            return key;
        }
    }

    internal const string KeyPrefix = "sha256:";
    private static string Key(string digest) => KeyPrefix + digest;

    // Replacement preserves object IDs. Only a verified extracted source binds an instance
    // (including a newly added duplicate) to the original credit and its portable versions.
    internal static Dictionary<string, ModelCredit> RetainedModels(PmaRetainedState? retained,
        IReadOnlyDictionary<string, RightsArchiveAssetEntry>? entries)
    {
        var result = new Dictionary<string, ModelCredit>(AssetPathSafety.PathComparer);
        if (retained is null) return result;
        foreach (var group in Versions(retained).GroupBy(pair => pair.Version.EditedModelPath, StringComparer.Ordinal))
        {
            var credits = group.Select(pair => pair.Credit).Distinct().ToArray();
            var model = credits[0];
            if (credits.Length > 1)
            {
                // Re-adding the extracted PMX saves its portable bytes as the new instance's
                // raw backup. Only that exact alias can share a unique original credit.
                var originals = credits.Where(c => c.Key != c.Source).ToArray();
                if (credits.Length != 2 || originals.Length != 1 || entries?.ContainsKey(model.Source) == true
                    || group.Any(pair => pair.Version.OriginalModelPath != group.Key))
                    throw new InvalidDataException("One extracted model has conflicting original credits.");
                model = originals[0];
            }
            // A PMA can contain independently edited copies before it ever has a
            // credit archive. Its validated edited bytes already identify the version
            // that will reopen. The original portable backup belongs to the base model.
            result.Add(Path.GetFullPath(group.Key, retained.Directory), model.ForArchive());
        }
        return result;
    }

    internal static IEnumerable<(PmaModelVersion Version, ModelCredit Credit)> Versions(PmaRetainedState retained)
        => Versions(retained.Models, retained.Files.All);

    internal static IEnumerable<(PmaModelVersion Version, ModelCredit Credit)> Versions(
        IEnumerable<PmaModelVersion> models, IEnumerable<PmaProjectStore.FileData> files)
    {
        var keys = files.ToDictionary(f => f.Path, f => Key(f.Sha256), StringComparer.Ordinal);
        foreach (var version in models)
            yield return (version, new(keys[version.OriginalSourcePath], keys[version.EditedModelPath],
                keys[version.OriginalModelPath]));
    }

    // Compare like formats. An unchanged PMD keeps its source credit until publication,
    // but two different edits must be reviewed separately before the first save.
    private static bool HasModelEdit(string path, PmxModel model, string source, Dictionary<string, string> convertedPmd)
    {
        string extension = Path.GetExtension(path);
        if (extension.Equals(".pmd", StringComparison.OrdinalIgnoreCase))
        {
            if (!convertedPmd.TryGetValue(path, out var converted))
            {
                using var input = PortableModelAssets.OpenInput(path, PortableModelAssets.MaxFileBytes);
                converted = PmxKey(PmdPmxAdapter.Convert(PmdReader.Read(input), Path.GetDirectoryName(path)));
                convertedPmd.Add(path, converted);
            }
            source = converted;
        }
        else if (!extension.Equals(".pmx", StringComparison.OrdinalIgnoreCase)) return false;
        return PmxKey(model) != source;
    }

    private static string PmxKey(PmxModel model)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        PmxWriter.Write(stream, model, new() { MaxOutputBytes = PortableModelAssets.MaxFileBytes });
        stream.FlushFinalBlock();
        return Key(Convert.ToHexStringLower(hash.Hash!));
    }

    internal static string PortableKey(EditableSceneObject item, PmxModel? model, CancellationToken token)
    {
        using var capture = PortableModelAssets.Prepare([item], token,
            model is null ? null : new Dictionary<Guid, PmxModel> { [item.Id] = model });
        return Key(capture.Bundles.Single().Value.Files[Path.GetFileName(capture.Paths[item.Id])].Sha256);
    }

    private static string ModelKey(string path, CancellationToken token)
        => Key(AssetContentHasher.ComputeFile(path, cancellationToken: token).Digest);

    private static AssetRightsRawMetadata ReadHeader(string path)
    {
        AssetPathSafety.RejectReparsePoints(path);
        using var input = File.OpenRead(path);
        return Path.GetExtension(path).Equals(".pmd", StringComparison.OrdinalIgnoreCase)
            ? AssetRightsMetadataReader.ReadPmdHeader(input)
            : AssetRightsMetadataReader.ReadPmxHeader(input);
    }

    private static IEnumerable<AssetRightsRawMetadata> ReadCompanions(string model, CancellationToken token)
    {
        int count = 0;
        foreach (string name in CompanionNames)
        {
            token.ThrowIfCancellationRequested();
            string file = Path.Combine(Path.GetDirectoryName(model)!, name);
            if (!File.Exists(file)) continue;
            AssetRightsRawMetadata text;
            try
            {
                AssetPathSafety.RejectReparsePoints(file);
                using var input = File.OpenRead(file);
                text = input.Length > AssetRightsReadOptions.DefaultMaxTextBytes
                    ? new AssetRightsRawMetadata
                    {
                        Format = AssetSourceFormat.CompanionReadme,
                        ParseWarnings = [new(AssetRightsWarningCodes.TextBudgetExceeded, "Companion text too large.")]
                    }
                    : AssetRightsMetadataReader.ReadCompanionReadme(input);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            yield return text;
            if (++count == MaxReadmes) yield break;
        }
    }
}
