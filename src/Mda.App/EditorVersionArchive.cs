// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using Yukiori.Application;
using Yukiori.Application.History;

namespace Mda.App;

/// <summary>Only handles detached native snapshots. The normal package reader owns format validation.
/// Archive members are streamed into CAS so unchanged models need no second copy.</summary>
internal sealed class EditorVersionArchive(ProjectHistoryStore store, EditorProjectFormat format)
{
    private const string Manifest = "manifest.json";
    private const string BlobPrefix = "blobs/";
    private const ProjectHistoryDomain Package = ProjectHistoryDomain.Extension;

    private sealed class Stage : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mda-version-");
        public string Path => directory.FullName;

        public void Dispose()
        {
            // Cleanup cannot turn a committed checkpoint into a failed operation.
            try { directory.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Version staging cleanup failed: {0}", e.Message);
            }
        }
    }

    internal async Task<CheckpointManifest> RecordAsync(PmaSaveSnapshot snapshot, string message, string branch,
        IReadOnlyList<SceneActorMotion> actors, CancellationToken token)
    {
        using var stage = new Stage();
        string package = Path.Combine(stage.Path, "snapshot" + format.Extension);
        snapshot.SaveNewCopy(package, token);
        using var archive = ZipFile.OpenRead(package);
        List<HistoryEntryInput> entries = [];
        foreach (var member in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            // Never turn an archive name into a filesystem path.
            string file = Path.Combine(stage.Path, Path.GetRandomFileName());
            using var input = member.Open();
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, token).ConfigureAwait(false);
            entries.Add(HistoryEntryInput.FromFile(Package, member.FullName, file));
        }

        // Alias the exact package bytes. Complex binding profiles remain available through full restore.
        foreach (var actor in actors)
        {
            if (actor.Asset is not { NameOverrides.Count: 0 } asset || actor.Detachment is not null ||
                archive.GetEntry(BlobPrefix + asset.Sha256) is null)
                continue;
            entries.Add(HistoryEntryInput.FromExistingBlob(ProjectHistoryDomain.Motion, actor.ObjectId.ToString("N"),
                asset.Sha256, asset.Length, attributes: new Dictionary<string, string>
                {
                    ["name"] = asset.Name,
                    ["codePage"] = asset.AnsiCodePage.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }));
        }
        return store.CreateCheckpoint(message, entries, branch,
            metadata: new Dictionary<string, string> { ["project"] = snapshot.ProjectId.ToString("N") },
            cancellationToken: token);
    }

    internal EditorProjectWorkspace.PreparedOpen Prepare(EditorProjectWorkspace workspace,
        IReadOnlyList<HistoryAssetEntry> entries, CancellationToken token)
    {
        var limits = workspace.PackageLimits;
        using var stage = new Stage();
        string package = Path.Combine(stage.Path, "restore" + format.Extension);
        long remaining = limits.MaxExpandedBytes;
        using (var file = new FileStream(package, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach (var entry in entries.Where(e => e.Domain == Package))
            {
                token.ThrowIfCancellationRequested();
                bool manifest = entry.Key == Manifest;
                if ((!manifest && entry.Key != BlobPrefix + entry.BlobSha256)
                    || entry.ByteLength > (manifest ? limits.MaxManifestBytes : limits.MaxEntryBytes)
                    || entry.ByteLength > remaining)
                    throw new InvalidDataException("Invalid archive member or expanded size.");
                remaining -= entry.ByteLength;
                using var output = zip.CreateEntry(entry.Key).Open();
                store.CopyBlobTo(entry.BlobSha256, output, token);
            }
        }
        return workspace.PrepareOpen(package, token, candidate => ApplyMotions(candidate, entries, token));
    }

    internal static void ValidateMotion(HistoryAssetEntry entry)
    {
        if (!Guid.TryParseExact(entry.Key, "N", out _) || entry.ByteLength > SceneMotionAsset.MaxBytes
            || !entry.Attributes.ContainsKey("name") || !entry.Attributes.ContainsKey("codePage"))
            throw new InvalidDataException("Invalid version motion entry.");
    }

    private void ApplyMotions(SceneProjectSession session, IReadOnlyList<HistoryAssetEntry> entries, CancellationToken token)
    {
        var actors = session.CaptureAuthoredContent().Motions.ToDictionary(a => a.ObjectId.ToString("N"));
        var changes = new Dictionary<Guid, SceneMotionAsset>();
        foreach (var entry in entries.Where(e => e.Domain == ProjectHistoryDomain.Motion))
        {
            token.ThrowIfCancellationRequested();
            ValidateMotion(entry);
            if (!actors.TryGetValue(entry.Key, out var actor) || actor.Asset is not { NameOverrides.Count: 0 } current
                || actor.Detachment is not null)
                throw new InvalidDataException("Incompatible motion binding.");
            var name = entry.Attributes["name"];
            int codePage = int.Parse(entry.Attributes["codePage"], System.Globalization.CultureInfo.InvariantCulture);
            if (current.Sha256 == entry.BlobSha256 && current.AnsiCodePage == codePage && current.Name == name)
                continue;

            if (!store.VerifyBlobIntegrity(entry.BlobSha256, entry.ByteLength, token))
                throw new InvalidDataException("Invalid version motion content.");
            byte[] bytes = store.ReadBlobBytes(entry.BlobSha256, token);
            changes.Add(actor.ObjectId, SceneMotionAsset.FromBytes(bytes, name, new() { AnsiCodePage = codePage }));
        }

        if (changes.Count == 0) return;
        // Only mutate the unpublished, validated candidate. No editor operation is replayed into the live workspace.
        session.Edit(edit =>
        {
            for (int i = 0; i < edit.Motions.Count; i++)
            {
                var actor = edit.Motions[i];
                if (changes.TryGetValue(actor.ObjectId, out var asset))
                    edit.Motions[i] = actor with { Motion = asset.Motion, Asset = asset, BindingMetadata = null };
            }
        }, token);
    }
}
