// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats.Rights;

namespace Yukiori.Application.Rights;

/// <summary>Identities of the reviewed assets, independent of their filenames or display names.</summary>
public sealed class ProjectRightsInspection
{
    public IReadOnlyList<AssetRightsRecord> Records { get; }
    public IReadOnlyDictionary<Guid, string> ModelKeys { get; }
    internal IReadOnlyDictionary<Guid, string> Motions { get; }
    internal IReadOnlyDictionary<Guid, string> Media { get; }
    internal string? SceneMotion { get; }

    internal ProjectRightsInspection(IReadOnlyList<AssetRightsRecord> records,
        IReadOnlyDictionary<Guid, string> models, IReadOnlyDictionary<Guid, string> motions,
        IReadOnlyDictionary<Guid, string> media, string? sceneMotion)
    {
        Records = Array.AsReadOnly(records.ToArray());
        ModelKeys = models;
        Motions = motions;
        Media = media;
        SceneMotion = sceneMotion;
    }

    /// <summary>Returns another review. The project, original extraction and undo stack remain unchanged.</summary>
    public ProjectRightsInspection Revise(params AssetRightsOverride[] changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var available = Records.Select(r => r.AssetKey).ToHashSet(StringComparer.Ordinal);
        if (changes.Any(change => !available.Remove(change.AssetKey)))
            throw new ArgumentException("Unknown or duplicate asset key.", nameof(changes));
        return new(RightsCreditAggregator.AggregateRecords(Records, changes), ModelKeys, Motions, Media, SceneMotion);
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

    internal void RequireCurrent(SceneProjectSession session, CancellationToken token)
    {
        var current = SceneProjectRightsInspector.Inspect(session, cancellationToken: token);
        if (!Matches(ModelKeys, current.ModelKeys) || !Matches(Motions, current.Motions)
            || !Matches(Media, current.Media) || SceneMotion != current.SceneMotion)
            throw new InvalidOperationException("Project assets changed. Review the exclusions again.");

        static bool Matches(IReadOnlyDictionary<Guid, string> old, IReadOnlyDictionary<Guid, string> now)
            => old.Count == now.Count && old.All(pair => now.TryGetValue(pair.Key, out var key) && pair.Value == key);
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
        var models = new Dictionary<Guid, string>();
        var motions = new Dictionary<Guid, string>();
        var media = new Dictionary<Guid, string>();
        var byId = authored.Motions.ToDictionary(m => m.ObjectId);
        var retained = session.PmaRetention;
        var original = retained?.Models.ToDictionary(m => m.ObjectId);
        var hashes = retained?.Files.All.ToDictionary(f => f.Path, f => f.Sha256, StringComparer.Ordinal);
        foreach (var item in session.Objects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = original is not null && original.TryGetValue(item.Id, out var version)
                ? Key(hashes![version.OriginalSourcePath])
                : ModelKey(item.SourcePath, cancellationToken);
            models.Add(item.Id, key);
            var kind = item.Role switch
            {
                ModelRole.Environment => RightsAssetKind.Stage,
                ModelRole.Prop => RightsAssetKind.Accessory,
                _ => RightsAssetKind.Model
            };
            var metadata = byId.TryGetValue(item.Id, out var binding)
                ? AssetRightsMetadataReader.FromPmxModel(binding.Model)
                : ReadHeader(item.SourcePath);
            var companions = scanCompanionReadmes && retained is null ? ReadCompanions(item.SourcePath, cancellationToken) : null;
            inputs.Add(RightsAnalysisInput.FromRawMetadata(key, metadata, kind, item.Name, companions));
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

        var records = RightsCreditAggregator.Aggregate(inputs);
        if (retained?.Extensions.TryGetValue(PmaAssetRightsExtension.ExtensionName, out var payload) == true)
            records = PmaAssetRightsExtension.Restore(records, payload);
        return new(records, models.AsReadOnly(), motions.AsReadOnly(), media.AsReadOnly(), scene);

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

    internal static string ModelKey(string path, CancellationToken token)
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
