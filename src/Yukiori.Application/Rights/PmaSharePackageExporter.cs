// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text.Json;
using Yukiori.Formats;
using Yukiori.Formats.Rights;

namespace Yukiori.Application.Rights;

/// <summary>Uses the existing path-free rights archive as an optional PMA extension.
/// Opening or resaving a package does not require interpreting this extension.</summary>
public static class PmaAssetRightsExtension
{
    public const string ExtensionName = "org.yukiori.asset-rights";

    public static RightsArchiveDocument? Read(PmaLoadedProject package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return package.OptionalExtensions.TryGetValue(ExtensionName, out var value) ? Parse(value) : null;
    }

    internal static IReadOnlyDictionary<string, RightsArchiveAssetEntry>? Entries(PmaRetainedState? retained)
        => retained?.Extensions.TryGetValue(ExtensionName, out var value) == true
            ? Parse(value).Assets.ToDictionary(entry => entry.AssetKey, StringComparer.Ordinal) : null;

    internal static IReadOnlyList<AssetRightsRecord> Restore(IReadOnlyList<AssetRightsRecord> records,
        IReadOnlyDictionary<string, RightsArchiveAssetEntry> entries)
    {
        return records.Select(record =>
        {
            if (!entries.TryGetValue(record.AssetKey, out var saved)) return record;
            return new AssetRightsRecord(saved.AssetKey, record.AssetKind, saved.Format, saved.DisplayName,
                saved.Authors, saved.SourceUrls, saved.LicenseSummary, saved.Origin, saved.Confidence,
                saved.ReviewedByUser, saved.Terms, saved.Notices, saved.SanitizedExcerpts, saved.UserNote);
        }).ToArray();
    }

    // Rebind only an inherited, understood archive. The staged inventory proves what
    // will survive the save, even if the same detached snapshot is saved more than once.
    internal static Dictionary<string, JsonElement> ForSave(PmaSaveData captured, PmaModelVersion[] models,
        IReadOnlyList<PmaProjectStore.FileData> files)
    {
        var extensions = captured.Extensions;
        if (captured.Kind != PmaPackageKind.Modern || captured.Project.Retained is not { } retained
            || !extensions.TryGetValue(ExtensionName, out var value)
            || captured.Options.OptionalExtensions.ContainsKey(ExtensionName)) return extensions;

        RightsArchiveDocument archive;
        Dictionary<string, ModelCredit> previous;
        var entries = new Dictionary<string, RightsArchiveAssetEntry>(StringComparer.Ordinal);
        try
        {
            archive = Parse(value);
            if (archive.SharePackagePlan is { ExcludedAssetKeys.Count: > 0 } or { MissingAssetManifest.Count: > 0 })
                return extensions;
            foreach (var entry in archive.Assets)
                if (!entries.TryAdd(entry.AssetKey, entry)) return extensions;
            previous = SceneProjectRightsInspector.RetainedModels(retained, entries);
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or JsonException)
        {
            // Ordinary saves preserve opaque or ambiguous data. Explicit inspection diagnoses it.
            return extensions;
        }

        // A replacement keeps both the object ID and the old raw backup. Use the
        // identity that inspection will restore, independently of backup ownership.
        var paths = captured.Project.Composition.Objects.ToDictionary(o => o.Id, o => Path.GetFullPath(o.SourcePath));
        var staged = SceneProjectRightsInspector.Versions(models, files).ToArray();
        var active = staged.ToLookup(pair => pair.Credit.ForArchive().Key);
        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in active)
        {
            string path = paths[group.First().Version.ObjectId];
            if (!previous.TryGetValue(path, out var original) || active.Contains(original.Key)
                || entries.ContainsKey(group.Key) || !entries.TryGetValue(original.Key, out var entry)
                || entry.AssetKind is not (RightsAssetKind.Model or RightsAssetKind.Stage or RightsAssetKind.Accessory)
                || original.Source != group.Key || group.Any(pair =>
                    !AssetPathSafety.PathComparer.Equals(paths[pair.Version.ObjectId], path)
                    || pair.Credit.Key != group.Key || pair.Credit.Portable != group.Key || pair.Credit.Source != group.Key))
                continue;
            if (!changes.TryAdd(original.Key, group.Key)) return extensions;
        }
        if (changes.Count == 0) return extensions;
        var backups = staged.Select(pair => pair.Credit.Key).ToHashSet(StringComparer.Ordinal);
        var revised = RebindCopies(archive, changes, backups);
        return new Dictionary<string, JsonElement>(extensions, StringComparer.Ordinal)
        {
            [ExtensionName] = Encode(RightsExportFormatter.SerializeArchiveJson(revised))
        };
    }

    private static RightsArchiveDocument RebindCopies(RightsArchiveDocument archive,
        Dictionary<string, string> changes, HashSet<string> backups)
    {
        var assets = new List<RightsArchiveAssetEntry>(archive.Assets.Count);
        foreach (var entry in archive.Assets)
        {
            if (!changes.TryGetValue(entry.AssetKey, out var key))
            {
                assets.Add(entry);
                continue;
            }
            if (backups.Contains(entry.AssetKey)) assets.Add(entry);
            assets.Add(entry with { AssetKey = key });
        }
        return WithAssets(archive, assets);
    }

    internal static RightsArchiveDocument WithAssets(RightsArchiveDocument archive,
        IReadOnlyList<RightsArchiveAssetEntry> assets)
        => archive with
        {
            Assets = assets,
            Summary = new(assets.Count, assets.Count(a => a.Terms.HasAnyRestrictionReminder),
                assets.Count(a => a.Terms.AreAllUnknown), assets.Count(a => a.ReviewedByUser))
        };

    private static RightsArchiveDocument Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("schemaVersion", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number < 1)
            throw new InvalidDataException("Invalid PMA rights archive.");
        if (number > RightsExportFormatter.ArchiveSchemaVersion)
            throw new NotSupportedException("The PMA rights archive requires a newer reader.");
        return RightsExportFormatter.DeserializeArchiveJson(value.GetRawText());
    }

    internal static JsonElement Encode(RightsExportResult archive)
    {
        var value = JsonSerializer.Deserialize<JsonElement>(archive.Content);
        _ = Parse(value);
        return value;
    }
}

/// <summary>The preflight, credit sheet and embedded archive describe the same selection.
/// An advisory record is never permission to redistribute a work.</summary>
public sealed record PmaRightsExport(SharePackagePreflightPlan Plan, RightsExportResult CreditSheet, RightsExportResult ArchiveJson);

public static class PmaSharePackageExporter
{
    /// <summary>Uses the regular complete PMA capture, including retained resources. Never replaces a file.</summary>
    public static PmaRightsExport SavePrivateCopy(string destination, SceneProjectSession session,
        ProjectRightsInspection review, CreditExportOptions? credits = null, CancellationToken cancellationToken = default)
    {
        var result = PreparePrivate(session, review, credits, cancellationToken);
        var options = new PmaSaveOptions
        {
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [PmaAssetRightsExtension.ExtensionName] = PmaAssetRightsExtension.Encode(result.ArchiveJson)
            }
        };
        using var snapshot = PmaProjectStore.CaptureSnapshot(session, options, cancellationToken);
        snapshot.SaveNewCopy(destination, cancellationToken);
        return result;
    }

    /// <summary>Prepare a reviewed archive for the host's complete save, retaining its other extensions and resources.</summary>
    public static JsonElement PreparePrivateArchive(SceneProjectSession session, ProjectRightsInspection review,
        CreditLanguage language, CancellationToken cancellationToken = default)
        => PmaAssetRightsExtension.Encode(PreparePrivate(session, review, new(Language: language), cancellationToken).ArchiveJson);

    private static PmaRightsExport PreparePrivate(SceneProjectSession session, ProjectRightsInspection review,
        CreditExportOptions? credits, CancellationToken token)
    {
        review.RequireCurrent(session, token);
        var records = PrivateRecords(session, review, token);
        var plan = SharePackageRightsPlanner.CreatePlan(records, SaveAudienceMode.PrivateComplete,
            language: credits?.Language ?? CreditLanguage.ZhCn);
        var result = Render(records, plan, credits);
        if (session.PmaRetention?.Extensions.TryGetValue(PmaAssetRightsExtension.ExtensionName, out var value) != true)
            return result;

        // Corrections describe active assets. Keep dormant backup credits and the
        // recipient's missing list when editing an already filtered package.
        var previous = RightsExportFormatter.DeserializeArchiveJson(value.GetRawText());
        var updated = RightsExportFormatter.DeserializeArchiveJson(result.ArchiveJson.Content);
        var active = updated.Assets.Select(item => item.AssetKey).ToHashSet(StringComparer.Ordinal);
        var reviewed = review.Records.Select(item => item.AssetKey).ToHashSet(StringComparer.Ordinal);
        if (previous.Assets.Any(item => active.Contains(item.AssetKey) && !reviewed.Contains(item.AssetKey)))
            throw new InvalidDataException("A portable model already has a separate credit.");
        var entries = updated.Assets.Concat(previous.Assets.Where(item => !active.Contains(item.AssetKey))).ToArray();
        if (previous.SharePackagePlan is { MissingAssetManifest.Count: > 0 } prior)
            updated = updated with { SharePackagePlan = prior };
        var archive = PmaAssetRightsExtension.WithAssets(updated, entries);
        return result with { ArchiveJson = RightsExportFormatter.SerializeArchiveJson(archive) };
    }

    /// <summary>Publishes a new native PMA from selected scene assets only. Does not share private notes,
    /// raw excerpts, opaque extensions, render resources or the private original-file inventory.</summary>
    public static PmaRightsExport SaveSharePackage(string destination, SceneProjectSession session,
        ProjectRightsInspection review, IEnumerable<string> excludedKeys, CreditExportOptions? credits = null,
        CancellationToken cancellationToken = default)
    {
        var plan = review.PlanShare(excludedKeys, credits?.Language ?? CreditLanguage.ZhCn);
        review.RequireCurrent(session, cancellationToken);
        var excluded = plan.ExcludedAssetKeys.ToHashSet(StringComparer.Ordinal);
        var (selected, models) = Project(session, review, excluded);
        var published = PublishedRecords(review, selected, models, cancellationToken);
        plan = SharePackageRightsPlanner.CreatePlan(published, SaveAudienceMode.PublicSharePackage,
            plan.ExcludedAssetKeys, credits?.Language ?? CreditLanguage.ZhCn);
        var result = Render(published, plan, credits);
        var extensions = new Dictionary<string, JsonElement>
        {
            [PmaAssetRightsExtension.ExtensionName] = PmaAssetRightsExtension.Encode(result.ArchiveJson)
        };
        if (selected.RenderingStyles.Serialize() is { } styles)
            extensions.Add(SceneRenderingStyles.ExtensionName, styles);

        // A share has a fresh identity and no retained aliases. SaveNewCopy owns validation,
        // collision handling, cancellation and publication, just as for native recovery copies.
        using var snapshot = new PmaSaveSnapshot(new(selected, new() { ModelOverrides = models }, [], extensions,
            Guid.NewGuid(), null, PmaPackageKind.Modern, new()));
        // Deny the model bytes under every reviewed representation, without denying
        // textures or motions independently required by a surviving model.
        var denied = new HashSet<string>(excluded, StringComparer.Ordinal);
        var retainedSources = selected.Composition.Objects.Select(item => review.Models[item.Id].Source)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var model in review.Models.Values)
        {
            if (!excluded.Contains(model.Key)) continue;
            // The live edit's own digest is already denied. Its unedited disk
            // source may be the selected sibling's input, never the reverse.
            if (model.LiveEdit is not null && retainedSources.Contains(model.Source)) continue;
            denied.Add(model.Source);
            denied.Add(model.Portable);
        }
        PublishShare(snapshot, destination, denied, cancellationToken);
        return result;
    }

    // A replacement does not overwrite the private backup. Bind its correction to the
    // edited PMX that will actually reopen, using the same portable conversion as StagePma.
    private static IReadOnlyList<AssetRightsRecord> PrivateRecords(SceneProjectSession session,
        ProjectRightsInspection review, CancellationToken token)
    {
        // A first save has no retained version, yet a bound PMD already diverges from its raw file.
        var versions = session.PmaRetention is { } retained
            ? SceneProjectRightsInspector.Versions(retained).ToDictionary(pair => pair.Version.ObjectId, pair => pair.Credit)
            : new Dictionary<Guid, ModelCredit>();
        var originals = review.Models.Where(pair => versions.TryGetValue(pair.Key, out var saved) && saved == pair.Value)
            .Select(pair => pair.Value).ToHashSet();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var overrides = session.CaptureAuthoredContent().Motions.ToDictionary(m => m.ObjectId, m => m.Model);
        foreach (var item in session.Objects)
        {
            var model = review.Models[item.Id];
            // Use the common credit only if the original will survive this save.
            // A lone newly added copy becomes its own raw backup.
            string? stored = StoredEdit(item, model, overrides.GetValueOrDefault(item.Id), token);
            string key = stored ?? (originals.Contains(model) ? model.ForArchive().Key : model.Source);
            if (versions.TryGetValue(item.Id, out var version)
                && (stored is not null || model.Source != version.Source))
            {
                string edited = stored ?? SceneProjectRightsInspector.PortableKey(
                    item, overrides.GetValueOrDefault(item.Id), token);
                var target = version with { Source = edited };
                key = target.ForArchive().Key;
            }
            Bind(keys, model.Key, key);
        }
        return Rebind(review.Records, keys);
    }

    // An opened package points at a portable edited model. In a fresh share that file
    // becomes the original source, so its digest must also identify the retained credit.
    private static AssetRightsRecord[] PublishedRecords(ProjectRightsInspection review, PmaProjectInputs selected,
        Dictionary<Guid, PmxModel> models, CancellationToken token)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in selected.Composition.Objects)
        {
            var model = review.Models[item.Id];
            Bind(keys, model.Key, StoredEdit(item, model, models.GetValueOrDefault(item.Id), token) ?? model.Source);
        }
        return Rebind(review.Records, keys).Select(record => record with
        {
            UserNote = null,
            SanitizedExcerpts = [],
            AutomaticSnapshot = null
        }).ToArray();
    }

    // Inspection detects a live edit for PMX sources only. A bound PMD is always stored as the
    // PMX converted from its binding, so that file identifies its credit when the package reopens.
    private static string? StoredEdit(EditableSceneObject item, ModelCredit model, PmxModel? bound, CancellationToken token)
    {
        if (model.LiveEdit is not null || bound is null
            || Path.GetExtension(item.SourcePath).Equals(".pmx", StringComparison.OrdinalIgnoreCase))
            return model.LiveEdit;
        return SceneProjectRightsInspector.PortableKey(item, bound, token);
    }

    private static void Bind(Dictionary<string, string> keys, string previous, string current)
    {
        if (!keys.TryAdd(previous, current) && keys[previous] != current)
            throw new InvalidDataException("One model credit would identify several different published sources.");
    }

    private static AssetRightsRecord[] Rebind(IReadOnlyList<AssetRightsRecord> source, Dictionary<string, string> keys)
    {
        var records = source.Select(record => record with
        {
            AssetKey = keys.GetValueOrDefault(record.AssetKey, record.AssetKey)
        }).ToArray();
        if (records.DistinctBy(record => record.AssetKey).Count() != records.Length)
            throw new InvalidDataException("Different credits would identify the same published source.");
        return records;
    }

    // A kept texture or model may have the exact bytes of a denied asset. In that case
    // neither including the bytes nor silently breaking the remaining object is safe.
    private static void PublishShare(PmaSaveSnapshot snapshot, string path, IReadOnlySet<string> excluded, CancellationToken token)
    {
        string destination = PmaProjectStore.PackagePath(path, PmaPackageKind.Modern);
        string stage = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.pma");
        bool ownsStage = false;
        try
        {
            Action publish;
            try
            {
                publish = snapshot.StageNewCopy(stage, destination, disposeAfterSave: true, token);
                ownsStage = true;
            }
            catch (PmaSaveCommittedException error)
            {
                ownsStage = true;
                throw new IOException("Share staging failed before publication.", error);
            }
            using (var zip = ZipFile.OpenRead(stage))
            {
                foreach (string key in excluded)
                {
                    token.ThrowIfCancellationRequested();
                    if (zip.GetEntry("blobs/" + key[SceneProjectRightsInspector.KeyPrefix.Length..]) is not null)
                        throw new InvalidDataException("An included resource also contains an excluded asset.");
                }
            }
            token.ThrowIfCancellationRequested();
            publish();
        }
        catch (Exception error) when (ownsStage)
        {
            try { File.Delete(stage); }
            catch (Exception cleanup) { error.Data["ShareStageCleanup"] = cleanup; }
            throw;
        }
    }

    private static PmaRightsExport Render(IReadOnlyList<AssetRightsRecord> records,
        SharePackagePreflightPlan plan, CreditExportOptions? credits)
        => new(plan, RightsExportFormatter.ExportCredits(records, credits, plan),
            RightsExportFormatter.ExportArchiveJson(records, plan, credits?.Language ?? CreditLanguage.ZhCn));

    private static (PmaProjectInputs Inputs, Dictionary<Guid, PmxModel> Models) Project(SceneProjectSession session,
        ProjectRightsInspection review, HashSet<string> excluded)
    {
        var source = session.CapturePmaSaveInputs();
        var animation = source.Animation;
        if (animation.PmmControls is not null || !source.RenderingStyles.IsSupported)
            throw new NotSupportedException("Sharing cannot safely project embedded PMM controls or opaque rendering styles.");
        var removed = review.ModelKeys.Where(p => excluded.Contains(p.Value)).Select(p => p.Key).ToArray();
        if (removed.Length == review.ModelKeys.Count)
            throw new InvalidOperationException("A share package must retain at least one model.");

        var edit = new SceneProjectEdit(source.Composition, source.Lighting, animation.Motions,
            animation.OutsideParents, animation.SceneMotion, source.Settings, source.Media)
        {
            RenderingStyleState = source.RenderingStyles
        };
        foreach (var id in removed) edit.RemoveObject(id);
        if (removed.Length != 0) session.DetachLightsFromRemovedParents(edit);
        // A binding also carries its actor's in-memory model. Excluding only the motion
        // must still publish that reviewed model, not the unedited disk source.
        var models = edit.Motions.ToDictionary(m => m.ObjectId, m => m.Model);
        edit.Motions.RemoveAll(m => excluded.Contains(review.Motions[m.ObjectId]));
        var bound = edit.Motions.Select(m => m.ObjectId).ToHashSet();
        bool Connected(Guid child, Guid parent) => bound.Contains(child) && bound.Contains(parent);
        edit.OutsideParents.RemoveAll(p => !Connected(p.ObjectId, p.ParentObjectId));
        for (int i = 0; i < edit.Motions.Count; ++i)
        {
            var motion = edit.Motions[i];
            if (motion.Detachment is not { } previous) continue;
            var parents = previous.OutsideParents.Where(p => Connected(p.ObjectId, p.ParentObjectId)).ToArray();
            if (parents.Length == previous.OutsideParents.Count) continue;
            var trimmed = new SceneMotionDetachment(previous.BoneNames, previous.MorphNames, previous.IkNames, parents);
            edit.Motions[i] = motion with { Detachment = trimmed.IsEmpty ? null : trimmed };
        }

        var inputs = source with
        {
            Retained = null,
            ProjectIdentity = null,
            RenderingStyles = edit.RenderingStyleState,
            Media = source.Media.Where(m => !excluded.Contains(review.Media[m.Id])).ToArray(),
            Animation = animation with
            {
                Objects = edit.Composition.Objects,
                Lighting = edit.Lighting.Snapshot,
                Motions = edit.Motions,
                OutsideParents = edit.OutsideParents,
                SceneMotion = review.SceneMotion is { } key && excluded.Contains(key) ? null : animation.SceneMotion
            }
        };
        return (inputs, models);
    }
}
