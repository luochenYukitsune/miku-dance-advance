// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using Yukiori.Application.History;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class ProjectHistoryStoreTests : IDisposable
{
    private readonly string workRoot = Path.Combine(
        Path.GetTempPath(),
        "yukiori-history-store-tests-" + Guid.NewGuid().ToString("N"));

    private readonly List<string> createdSymlinks = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ProjectHistoryStoreTests() => Directory.CreateDirectory(workRoot);

    public void Dispose()
    {
        for (int i = createdSymlinks.Count - 1; i >= 0; i--)
        {
            string link = createdSymlinks[i];
            if (Directory.Exists(link))
            {
                try
                {
                    Directory.Delete(link, recursive: false);
                }
                catch (IOException)
                {
                }
            }
        }

        if (Directory.Exists(workRoot))
        {
            try
            {
                Directory.Delete(workRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void EndToEndGraphWorkflow_CheckpointsBranchesDiffMergeAndRollback_PersistsAcrossReopen()
    {
        string storeDir = Path.Combine(workRoot, "repo-e2e");
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 17, 1, 0, 0, TimeSpan.Zero));
        var options = new ProjectHistoryStoreOptions { UtcNow = clock.Next };

        var store = ProjectHistoryStore.Open(storeDir, out var initialReport, options);
        Assert.False(initialReport.RecoveredFromFallback);
        Assert.Equal("main", store.ActiveBranchName);
        Assert.Empty(store.ListBranches());

        byte[] baseCharacter = Encoding.UTF8.GetBytes("pmx-character-v1");
        byte[] baseMotion = Encoding.UTF8.GetBytes("vmd-motion-v1");
        byte[] baseLighting = Encoding.UTF8.GetBytes("{\"sunIntensity\":1.0}");
        byte[] baseMaterial = Encoding.UTF8.GetBytes("{\"rimStrength\":0.4}");

        var c1 = store.CreateCheckpoint(
            "Initial scene baseline",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/hero", baseCharacter, "application/x-pmx"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/hero/walk", baseMotion, "application/x-vmd"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/main-light", baseLighting, "application/json"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Material, "char/hero/skin", baseMaterial, "application/json"),
            ],
            cancellationToken: Token);

        Assert.Empty(c1.ParentIds);
        Assert.Equal("main", c1.BranchName);
        Assert.Equal(1, c1.Sequence);

        // Fork a lighting exploration branch from C1.
        var lightingBranch = store.CreateBranch("lookdev/warm-lighting", description: "Warm sunset lighting study", cancellationToken: Token);
        Assert.Equal(c1.Id, lightingBranch.Head);

        // Advance main branch with new motion while keeping base lighting.
        byte[] mainMotionV2 = Encoding.UTF8.GetBytes("vmd-motion-v2-dance");
        var cMain2 = store.CreateCheckpoint(
            "Update hero dance motion on main",
            [
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Character)),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/hero/walk", mainMotionV2, "application/x-vmd"),
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting)),
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Material)),
            ],
            cancellationToken: Token);

        // Switch to lookdev branch and update lighting + material.
        store.SwitchBranch("lookdev/warm-lighting", Token);
        Assert.Equal("lookdev/warm-lighting", store.ActiveBranchName);

        byte[] warmLighting = Encoding.UTF8.GetBytes("{\"sunIntensity\":1.6,\"kelvin\":4200}");
        byte[] warmMaterial = Encoding.UTF8.GetBytes("{\"rimStrength\":0.75}");
        var cLookdev2 = store.CreateCheckpoint(
            "Warm sunset pass",
            [
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Character)),
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion)),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/main-light", warmLighting, "application/json"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Material, "char/hero/skin", warmMaterial, "application/json"),
            ],
            cancellationToken: Token);

        // Verify diff between branches.
        var diff = store.Diff(cMain2.Id, cLookdev2.Id);
        Assert.True(diff.HasChanges);
        Assert.Equal(1, diff.ChangeCountsByDomain[ProjectHistoryDomain.Motion]);
        Assert.Equal(1, diff.ChangeCountsByDomain[ProjectHistoryDomain.Lighting]);
        Assert.Equal(1, diff.ChangeCountsByDomain[ProjectHistoryDomain.Material]);
        Assert.Equal(0, diff.ChangeCountsByDomain[ProjectHistoryDomain.Character]);

        // Switch back to main and selectively merge Lighting only (not Material).
        store.SwitchBranch("main", Token);
        var plan = store.PlanSelectiveMerge(
            cMain2.Id,
            cLookdev2.Id,
            MergeSelection.ForDomains(ProjectHistoryDomain.Lighting));

        Assert.Equal(c1.Id, plan.BaseCheckpointId);
        Assert.False(plan.HasConflicts);
        Assert.True(plan.CanCommit);
        Assert.Single(plan.AppliedSourceChanges);
        Assert.Equal(ProjectHistoryDomain.Lighting, plan.AppliedSourceChanges[0].Domain);

        var merged = store.CommitMerge(plan, "Merge warm lighting into main", cancellationToken: Token);
        Assert.Equal(new[] { cMain2.Id, cLookdev2.Id }, merged.ParentIds);
        Assert.True(merged.TryGetEntry(ProjectHistoryDomain.Lighting, "stage/main-light", out var mergedLight));
        Assert.True(merged.TryGetEntry(ProjectHistoryDomain.Material, "char/hero/skin", out var mergedMat));
        Assert.True(merged.TryGetEntry(ProjectHistoryDomain.Motion, "motion/hero/walk", out var mergedMotion));
        Assert.Equal(warmLighting, store.ReadBlobBytes(mergedLight!.BlobSha256, Token));
        Assert.Equal(baseMaterial, store.ReadBlobBytes(mergedMat!.BlobSha256, Token));
        Assert.Equal(mainMotionV2, store.ReadBlobBytes(mergedMotion!.BlobSha256, Token));

        // Non-destructive rollback to C1.
        var rolledBack = store.RollbackTo(c1.Id, "Rollback main to initial baseline", cancellationToken: Token);
        Assert.Equal(new[] { merged.Id }, rolledBack.ParentIds);
        Assert.Equal("rollback", rolledBack.Metadata["history.operation"]);
        Assert.Equal(c1.Id.Value, rolledBack.Metadata["history.rollbackTarget"]);
        Assert.Equal(c1.Entries.Count, rolledBack.Entries.Count);
        for (int i = 0; i < c1.Entries.Count; i++)
        {
            Assert.True(c1.Entries[i].ContentEquals(rolledBack.Entries[i]));
        }

        // Reopen from disk and confirm everything persists cleanly with no fallback.
        var reopened = ProjectHistoryStore.Open(storeDir, out var reopenReport, options);
        Assert.False(reopenReport.RecoveredFromFallback);
        Assert.Empty(reopenReport.Warnings);
        Assert.Equal("main", reopened.ActiveBranchName);
        Assert.Equal(rolledBack.Id, reopened.GetBranch("main").Head);
        Assert.Equal(cLookdev2.Id, reopened.GetBranch("lookdev/warm-lighting").Head);
        Assert.Equal(5, reopened.ListCheckpoints().Count);
        Assert.Equal(baseLighting, reopened.ReadBlobBytes(rolledBack.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token));
    }

    [Fact]
    public void CasDeduplication_SharedLargePayloadStoredOnceAcrossCheckpointsAndDomains()
    {
        string storeDir = Path.Combine(workRoot, "repo-cas-dedup");
        string largeFile = Path.Combine(workRoot, "large-character.pmx");
        byte[] largePayload = CreateDeterministicPayload(256 * 1024, seed: 42);
        File.WriteAllBytes(largeFile, largePayload);
        string expectedLargeSha = Convert.ToHexStringLower(SHA256.HashData(largePayload));

        var store = ProjectHistoryStore.Open(storeDir);

        // Checkpoint 1 ingests large file from disk.
        var c1 = store.CreateCheckpoint(
            "Checkpoint 1",
            [
                HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/miku/model", largeFile, "application/x-pmx"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-1")),
            ],
            cancellationToken: Token);

        // Checkpoint 2 re-ingests identical large payload from bytes AND re-ingests under another key.
        var c2 = store.CreateCheckpoint(
            "Checkpoint 2",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/miku/model", largePayload, "application/x-pmx"),
                HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/miku/backup", largeFile, "application/x-pmx"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-2")),
            ],
            cancellationToken: Token);

        // Checkpoint 3 keeps large payload unchanged and changes only lighting.
        var c3 = store.CreateCheckpoint(
            "Checkpoint 3",
            [
                HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/miku/model", largeFile, "application/x-pmx"),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-3")),
            ],
            cancellationToken: Token);

        string blobPath = Path.Combine(storeDir, "objects", "sha256", expectedLargeSha[..2], expectedLargeSha);
        Assert.True(File.Exists(blobPath));
        Assert.Equal(largePayload.LongLength, new FileInfo(blobPath).Length);

        // Same key with different content ("同名不同内容") produces distinct blobs without mutating C1/C2/C3.
        byte[] light1 = store.ReadBlobBytes(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token);
        byte[] light2 = store.ReadBlobBytes(c2.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token);
        byte[] light3 = store.ReadBlobBytes(c3.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token);
        Assert.Equal("light-1", Encoding.UTF8.GetString(light1));
        Assert.Equal("light-2", Encoding.UTF8.GetString(light2));
        Assert.Equal("light-3", Encoding.UTF8.GetString(light3));

        var stats = store.GetStorageStats();
        Assert.Equal(3, stats.CheckpointCount);
        Assert.Equal(1, stats.BranchCount);
        // 1 large blob + 3 distinct tiny lighting blobs = 4 unique blobs total.
        Assert.Equal(4, stats.UniqueBlobCount);
        long expectedPhysical = largePayload.LongLength + 7 + 7 + 7;
        long expectedLogical = (largePayload.LongLength * 4) + 7 + 7 + 7;
        Assert.Equal(expectedPhysical, stats.PhysicalBlobBytes);
        Assert.Equal(expectedLogical, stats.LogicalReferencedBytes);
        Assert.Equal(largePayload.LongLength * 3, stats.SavedBytes);
        Assert.True(stats.ByteReuseRate > 0.74);
    }

    [Fact]
    public void RestoreEntryFromCheckpoint_RestoresSingleCharacterAssetWithoutRevertingLaterLighting()
    {
        string storeDir = Path.Combine(workRoot, "repo-single-restore");
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] charV1 = Encoding.UTF8.GetBytes("character-model-v1");
        byte[] charV2 = Encoding.UTF8.GetBytes("character-model-v2");
        byte[] lightV1 = Encoding.UTF8.GetBytes("lighting-v1");
        byte[] lightV2 = Encoding.UTF8.GetBytes("lighting-v2-final");

        var c1 = store.CreateCheckpoint(
            "v1",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/a", charV1),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", lightV1),
            ],
            cancellationToken: Token);

        var c2 = store.CreateCheckpoint(
            "v2",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/a", charV2),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", lightV2),
            ],
            cancellationToken: Token);

        var c3 = store.RestoreEntryFromCheckpoint(c1.Id, ProjectHistoryDomain.Character, "char/a", cancellationToken: Token);
        Assert.Equal(new[] { c2.Id }, c3.ParentIds);
        Assert.Equal("restore-entry", c3.Metadata["history.operation"]);
        Assert.True(c3.TryGetEntry(ProjectHistoryDomain.Character, "char/a", out var restoredChar));
        Assert.True(c3.TryGetEntry(ProjectHistoryDomain.Lighting, "stage/light", out var keptLight));
        Assert.Equal(charV1, store.ReadBlobBytes(restoredChar!.BlobSha256, Token));
        Assert.Equal(lightV2, store.ReadBlobBytes(keptLight!.BlobSha256, Token));
    }

    [Fact]
    public void UnicodeKeysOpaqueExtensionsAndDirectoryRelocation_PreserveExactBytesWithZeroAbsolutePaths()
    {
        string originalDir = Path.Combine(workRoot, "repo-unicode-orig");
        string relocatedDir = Path.Combine(workRoot, "relocated-folder", "repo-unicode-moved");

        byte[] rawOpaqueExtension = [0x00, 0x01, 0x82, 0xA0, 0xFF, 0xFE, 0x10, 0x7F, 0x80, 0x9F];
        byte[] mikuBytes = Encoding.UTF8.GetBytes("初音ミク-pmx-data");
        byte[] lukaBytes = Encoding.UTF8.GetBytes("巡音ルカ-pmx-data");

        var store = ProjectHistoryStore.Open(originalDir);
        var c1 = store.CreateCheckpoint(
            "多角色与未知扩展基线",
            [
                HistoryEntryInput.FromBytes(
                    ProjectHistoryDomain.Character,
                    "角色/初音ミク/主模型",
                    mikuBytes,
                    "application/x-pmx",
                    new Dictionary<string, string> { ["slot"] = "0", ["displayName"] = "初音ミク" }),
                HistoryEntryInput.FromBytes(
                    ProjectHistoryDomain.Character,
                    "角色/巡音ルカ/主模型",
                    lukaBytes,
                    "application/x-pmx",
                    new Dictionary<string, string> { ["slot"] = "1", ["displayName"] = "巡音ルカ" }),
                HistoryEntryInput.FromBytes(
                    ProjectHistoryDomain.Extension,
                    "plugin/org.example.uninstalled/blob-v3",
                    rawOpaqueExtension,
                    "application/octet-stream",
                    new Dictionary<string, string> { ["pluginId"] = "org.example.uninstalled", ["schema"] = "3" }),
            ],
            cancellationToken: Token);

        store.CreateBranch("方案/双人灯光", cancellationToken: Token);

        // Verify zero local absolute paths were persisted inside store JSON files.
        foreach (string jsonFile in Directory.EnumerateFiles(originalDir, "*.json", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(jsonFile, Encoding.UTF8);
            Assert.DoesNotContain(workRoot, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(originalDir, text, StringComparison.OrdinalIgnoreCase);
        }

        // Relocate the entire store directory to a different path and delete original.
        Directory.CreateDirectory(Path.GetDirectoryName(relocatedDir)!);
        Directory.Move(originalDir, relocatedDir);
        Assert.False(Directory.Exists(originalDir));

        var reopened = ProjectHistoryStore.Open(relocatedDir, out var report);
        Assert.False(report.RecoveredFromFallback);
        Assert.True(reopened.TryGetBranch("方案/双人灯光", out var branch));
        Assert.Equal(c1.Id, branch!.Head);

        var loaded = reopened.GetCheckpoint(c1.Id);
        Assert.True(loaded.TryGetEntry(ProjectHistoryDomain.Character, "角色/初音ミク/主模型", out var loadedMiku));
        Assert.True(loaded.TryGetEntry(ProjectHistoryDomain.Character, "角色/巡音ルカ/主模型", out var loadedLuka));
        Assert.True(loaded.TryGetEntry(ProjectHistoryDomain.Extension, "plugin/org.example.uninstalled/blob-v3", out var loadedExt));
        Assert.Equal(mikuBytes, reopened.ReadBlobBytes(loadedMiku!.BlobSha256, Token));
        Assert.Equal(lukaBytes, reopened.ReadBlobBytes(loadedLuka!.BlobSha256, Token));
        Assert.Equal(rawOpaqueExtension, reopened.ReadBlobBytes(loadedExt!.BlobSha256, Token));
        Assert.Equal("org.example.uninstalled", loadedExt.Attributes["pluginId"]);
    }

    [Fact]
    public void CustomHasherDelegate_IsUsedForStreamingAndRejectsNonCanonicalDigest()
    {
        string storeDir = Path.Combine(workRoot, "repo-custom-hasher");
        string inputFile = Path.Combine(workRoot, "sample.bin");
        byte[] payload = CreateDeterministicPayload(8192, seed: 7);
        File.WriteAllBytes(inputFile, payload);

        int calls = 0;
        var store = ProjectHistoryStore.Open(
            storeDir,
            new ProjectHistoryStoreOptions
            {
                ComputeSha256 = (stream, ct) =>
                {
                    Interlocked.Increment(ref calls);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[1024];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        hasher.AppendData(buffer, 0, read);
                    }

                    return Convert.ToHexStringLower(hasher.GetHashAndReset());
                },
            });

        var cp = store.CreateCheckpoint(
            "Custom hasher test",
            [HistoryEntryInput.FromFile(ProjectHistoryDomain.Motion, "motion/a", inputFile)],
            cancellationToken: Token);

        Assert.True(calls >= 1);
        Assert.Equal(payload, store.ReadBlobBytes(cp.Entries[0].BlobSha256, Token));

        string badStoreDir = Path.Combine(workRoot, "repo-bad-hasher");
        var badStore = ProjectHistoryStore.Open(
            badStoreDir,
            new ProjectHistoryStoreOptions { ComputeSha256 = (_, _) => "NOT-A-VALID-SHA256" });

        Assert.Throws<InvalidDataException>(() => badStore.CreateCheckpoint(
            "Should fail",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "light/a", new byte[] { 1, 2, 3 })],
            cancellationToken: Token));
    }

    [Fact]
    public void PartialWriteOrphanedTempFiles_AreIgnoredWithoutCorruptingStore()
    {
        string storeDir = Path.Combine(workRoot, "repo-orphan-temps");
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] content = Encoding.UTF8.GetBytes("stable-payload");
        var c1 = store.CreateCheckpoint(
            "Good checkpoint",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Material, "mat/body", content)],
            cancellationToken: Token);

        // Simulate power-loss leftovers across staging, shard, checkpoints, and root.
        string stagingDir = Path.Combine(storeDir, "objects", "sha256", ".staging");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllBytes(Path.Combine(stagingDir, "half-blob.tmp"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(storeDir, "checkpoints", "partial.json.tmp.1234"), "{truncated");
        File.WriteAllText(Path.Combine(storeDir, "index.json.tmp.5678"), "{\"schemaVersion\":");

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.False(report.RecoveredFromFallback);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(content, reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token));
    }

    [Theory]
    [InlineData("blob-limit")]
    [InlineData("blob-locked")]
    [InlineData("index-locked")]
    public void UnreadableHistoryCannotReplaceNewerHead(string fault)
    {
        string dir = Path.Combine(workRoot, fault);
        var a = ProjectHistoryStore.Open(dir, new ProjectHistoryStoreOptions
        {
            MaxBlobBytes = fault == "blob-limit" ? 1 : 16
        });
        static HistoryEntryInput Entry(byte[] bytes) =>
            HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "light/main", bytes);
        var c1 = a.CreateCheckpoint("one", [Entry([1])], cancellationToken: Token);
        var b = ProjectHistoryStore.Open(dir);
        var c2 = b.CreateCheckpoint("two", [Entry([2, 3])], cancellationToken: Token);
        string index = Path.Combine(dir, "index.json");
        byte[] before = File.ReadAllBytes(index);
        string? locked = fault switch
        {
            "blob-locked" => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Single(path => File.ReadAllBytes(path).AsSpan().SequenceEqual(new byte[] { 2, 3 })),
            "index-locked" => index,
            _ => null
        };
        using (locked is null ? null : File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => a.CreateCheckpoint("three", [Entry([4])], cancellationToken: Token));
        Assert.Equal(before, File.ReadAllBytes(index));
        Assert.Equal(c1.Id, a.GetBranch("main").Head);
        Assert.Equal(c2.Id, ProjectHistoryStore.Open(dir).GetBranch("main").Head);
        var retry = locked is null ? ProjectHistoryStore.Open(dir) : a;
        var c3 = retry.CreateCheckpoint("three", [Entry([4])], cancellationToken: Token);
        Assert.Equal(c2.Id, Assert.Single(c3.ParentIds));
    }

    [Theory]
    [InlineData("manifest-locked")]
    [InlineData("manifest-limit")]
    [InlineData("index-limit")]
    [InlineData("hash-io")]
    public void RecoveryCannotPersistWhenNewHeadIsUnverifiable(string fault)
    {
        string dir = Path.Combine(workRoot, fault);
        var writer = ProjectHistoryStore.Open(dir);
        static HistoryEntryInput Light(byte value) =>
            HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { value });
        var first = writer.CreateCheckpoint("one", [Light(1)], cancellationToken: Token);
        string index = Path.Combine(dir, "index.json");
        string Manifest(CheckpointId id) => Path.Combine(dir, "checkpoints", id.Value + ".json");
        bool failHash = false;
        string Hash(Stream stream, CancellationToken _) => failHash
            ? throw new IOException("Transient hash reader error.")
            : Convert.ToHexStringLower(SHA256.HashData(stream));

        var options = new ProjectHistoryStoreOptions
        {
            MaxIndexBytes = fault == "index-limit" ? File.ReadAllBytes(index).Length : ProjectHistoryStoreOptions.DefaultMaxIndexBytes,
            MaxManifestBytes = fault == "manifest-limit" ? File.ReadAllBytes(Manifest(first.Id)).Length : ProjectHistoryStoreOptions.DefaultMaxManifestBytes,
            ComputeSha256 = fault == "hash-io" ? Hash : null
        };
        var reader = ProjectHistoryStore.Open(dir, options);
        var second = writer.CreateCheckpoint("longer second checkpoint", [Light(2)], cancellationToken: Token);
        string backup = Path.Combine(dir, "index.prev.json");
        byte[] primaryBytes = File.ReadAllBytes(index);
        byte[] backupBytes = File.ReadAllBytes(backup);

        failHash = true;
        using (fault == "manifest-locked" ? File.Open(Manifest(second.Id), FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            Assert.ThrowsAny<IOException>(() => reader.RecoverAndPersist(Token));
            Assert.ThrowsAny<IOException>(() => ProjectHistoryStore.Open(dir, options));
            Assert.Equal(first.Id, reader.GetBranch("main").Head);
            Assert.Equal(fault == "index-limit", reader.VerifyCheckpointIntegrity(second.Id, Token));
        }

        failHash = false;
        Assert.Equal(primaryBytes, File.ReadAllBytes(index));
        Assert.Equal(backupBytes, File.ReadAllBytes(backup));
        var retry = fault.EndsWith("-limit", StringComparison.Ordinal) ? ProjectHistoryStore.Open(dir) : reader;
        var third = retry.CreateCheckpoint("third", [Light(3)], cancellationToken: Token);
        Assert.Equal(second.Id, Assert.Single(third.ParentIds));
        Assert.Equal(third.Id, ProjectHistoryStore.Open(dir).GetBranch("main").Head);
    }

    [Fact]
    public void OnlyRecoveryNeedsToReadTheBackupAndMustNotSkipALockedOne()
    {
        string dir = Path.Combine(workRoot, "backup");
        var store = ProjectHistoryStore.Open(dir);
        var entry = HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 1 });
        var first = store.CreateCheckpoint("one", [entry], cancellationToken: Token);
        var second = store.CreateCheckpoint("two", [entry], cancellationToken: Token);
        string primary = Path.Combine(dir, "index.json");
        string backup = Path.Combine(dir, "index.prev.json");
        byte[] before = File.ReadAllBytes(backup);
        using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(second.Id, ProjectHistoryStore.Open(dir).GetBranch("main").Head);
            File.WriteAllText(primary, "{");
            Assert.ThrowsAny<IOException>(() => store.RecoverAndPersist(Token));
            Assert.Equal("{", File.ReadAllText(primary));
            Assert.Equal(second.Id, store.GetBranch("main").Head);
        }

        Assert.Equal(before, File.ReadAllBytes(backup));
        Assert.True(store.RecoverAndPersist(Token).RecoveredFromFallback);
        Assert.Equal(first.Id, ProjectHistoryStore.Open(dir).GetBranch("main").Head);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryNeverSkipsAnUnreadableCandidate(bool scanWithoutIndex)
    {
        string dir = Path.Combine(workRoot, "fallback");
        var store = ProjectHistoryStore.Open(dir);
        var entry = HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "light", new byte[] { 1 });
        store.CreateCheckpoint("first", [entry], cancellationToken: Token);
        var second = store.CreateCheckpoint("second", [entry], cancellationToken: Token);
        var third = store.CreateCheckpoint("third", [entry], cancellationToken: Token);
        string primary = Path.Combine(dir, "index.json");
        string backup = Path.Combine(dir, "index.prev.json");
        string Manifest(CheckpointId id) => Path.Combine(dir, "checkpoints", id.Value + ".json");
        File.Delete(Manifest(third.Id));
        if (scanWithoutIndex)
        {
            File.Delete(primary);
            File.Delete(backup);
        }

        byte[]? before = scanWithoutIndex ? null : File.ReadAllBytes(primary);
        using (File.Open(Manifest(second.Id), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.RecoverAndPersist(Token));
            Assert.Equal(third.Id, store.GetBranch("main").Head);
            if (before is null)
                Assert.False(File.Exists(primary));
            else
                Assert.Equal(before, File.ReadAllBytes(primary));
        }

        Assert.Equal(second.Id, store.RecoverAndPersist(Token).ActiveHead);
        Assert.Equal(second.Id, ProjectHistoryStore.Open(dir).GetBranch("main").Head);
    }

    [Fact]
    public void TruncatedPrimaryIndex_FallsBackToBackupIndexAndPreservesPriorCheckpoint()
    {
        string storeDir = Path.Combine(workRoot, "repo-truncated-index");
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] payload1 = Encoding.UTF8.GetBytes("scene-v1");
        byte[] payload2 = Encoding.UTF8.GetBytes("scene-v2");
        var c1 = store.CreateCheckpoint(
            "v1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "light/main", payload1)],
            cancellationToken: Token);
        _ = store.CreateCheckpoint(
            "v2",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "light/main", payload2)],
            cancellationToken: Token);

        // Truncate index.json mid-stream as if power failed during commit.
        string primaryIndex = Path.Combine(storeDir, "index.json");
        File.WriteAllText(primaryIndex, "{\"schemaVersion\":1,\"activeBran");

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.True(report.RecoveredFromFallback);
        Assert.NotEmpty(report.Warnings);
        Assert.Equal("main", reopened.ActiveBranchName);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(payload1, reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token));

        // Persisting recovery repairs index.json so subsequent opens are clean.
        reopened.RecoverAndPersist(Token);
        var cleanReopen = ProjectHistoryStore.Open(storeDir, out var cleanReport);
        Assert.False(cleanReport.RecoveredFromFallback);
        Assert.Equal(c1.Id, cleanReopen.GetBranch("main").Head);
    }

    [Fact]
    public void FailedFirstIndexPublicationDoesNotAdvanceHeadButRetainsRecoverableBytes()
    {
        string dir = Path.Combine(workRoot, "failed-first");
        var fixedTime = DateTimeOffset.UtcNow;
        var options = new ProjectHistoryStoreOptions { MaxIndexBytes = 1, UtcNow = () => fixedTime };
        var store = ProjectHistoryStore.Open(dir, options);
        HistoryEntryInput[] entries = [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "hero", new byte[] { 42 })];
        Assert.Throws<InvalidDataException>(() => store.CreateCheckpoint("first", entries, cancellationToken: Token));
        Assert.Empty(store.ListBranches());

        var reopened = ProjectHistoryStore.Open(dir, options);
        Assert.Null(reopened.LastRecoveryReport.ActiveHead);
        Assert.Empty(reopened.ListBranches());
        Assert.Empty(reopened.ListCheckpoints());
        Assert.Contains(reopened.LastRecoveryReport.Warnings, s => s.Contains("unpublished", StringComparison.Ordinal));
        string file = Assert.Single(Directory.GetFiles(Path.Combine(dir, "checkpoints"), "*.json"));
        var id = CheckpointId.Parse(Path.GetFileNameWithoutExtension(file));
        var salvage = reopened.GetCheckpoint(id);
        Assert.Equal(new byte[] { 42 }, reopened.ReadBlobBytes(Assert.Single(salvage.Entries).BlobSha256, Token));

        var retry = ProjectHistoryStore.Open(dir, new ProjectHistoryStoreOptions { UtcNow = () => fixedTime });
        var committed = retry.CreateCheckpoint("first", entries, cancellationToken: Token);
        Assert.Equal(id, committed.Id);
        File.Delete(Path.Combine(dir, "index.json"));
        Assert.Equal(id, ProjectHistoryStore.Open(dir).LastRecoveryReport.ActiveHead);
    }

    [Fact]
    public void MissingOrCorruptedBothIndices_ReconstructsBranchesFromVerifiedCheckpoints()
    {
        string storeDir = Path.Combine(workRoot, "repo-both-indices-corrupt");
        var store = ProjectHistoryStore.Open(storeDir);

        var c1 = store.CreateCheckpoint(
            "main-v1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/a", Encoding.UTF8.GetBytes("a-v1"))],
            cancellationToken: Token);
        store.CreateBranch("alt", cancellationToken: Token);
        var cAlt = store.CreateCheckpoint(
            "alt-v2",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/a", Encoding.UTF8.GetBytes("a-alt"))],
            branchName: "alt",
            cancellationToken: Token);

        // Corrupt both index.json and index.prev.json.
        File.WriteAllText(Path.Combine(storeDir, "index.json"), "CORRUPT_PRIMARY");
        File.WriteAllText(Path.Combine(storeDir, "index.prev.json"), "CORRUPT_BACKUP");

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.True(report.RecoveredFromFallback);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(cAlt.Id, reopened.GetBranch("alt").Head);
        Assert.Equal("a-v1", Encoding.UTF8.GetString(reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token)));
        Assert.Equal("a-alt", Encoding.UTF8.GetString(reopened.ReadBlobBytes(cAlt.Entries[0].BlobSha256, Token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DamagedLatestCheckpointManifest_FallsBackToLastValidAncestorWithoutLosingGoodHistory(bool truncateManifest)
    {
        string storeDir = Path.Combine(workRoot, "repo-damaged-manifest-" + (truncateManifest ? "trunc" : "tamper"));
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] goodPayload = Encoding.UTF8.GetBytes("good-v1-state");
        byte[] v2Payload = Encoding.UTF8.GetBytes("v2-state");

        var c1 = store.CreateCheckpoint(
            "Good checkpoint 1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/main", goodPayload)],
            cancellationToken: Token);

        var c2 = store.CreateCheckpoint(
            "Checkpoint 2 to be damaged",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/main", v2Payload)],
            cancellationToken: Token);

        string c2Path = Path.Combine(storeDir, "checkpoints", c2.Id.Value + ".json");
        if (truncateManifest)
        {
            File.WriteAllText(c2Path, "{\"schemaVersion\":1,\"id\":");
        }
        else
        {
            // Syntactically valid JSON, but message altered -> self-hash mismatch!
            string original = File.ReadAllText(c2Path, Encoding.UTF8);
            File.WriteAllText(c2Path, original.Replace("Checkpoint 2 to be damaged", "Tampered checkpoint message", StringComparison.Ordinal), Encoding.UTF8);
        }

        Assert.False(store.VerifyCheckpointIntegrity(c2.Id, Token));
        Assert.True(store.VerifyCheckpointIntegrity(c1.Id, Token));

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.True(report.RecoveredFromFallback);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(goodPayload, reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token));

        // New commit after fallback succeeds cleanly using C1 as parent.
        var c3 = reopened.CreateCheckpoint(
            "Recovered continuation",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/main", Encoding.UTF8.GetBytes("v3-after-recovery"))],
            cancellationToken: Token);
        Assert.Equal(new[] { c1.Id }, c3.ParentIds);
    }

    [Fact]
    public void TamperedBlobOnLatestCheckpoint_DetectedOnReadAndFallsBackToLastIntactCheckpoint()
    {
        string storeDir = Path.Combine(workRoot, "repo-tampered-blob");
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] v1Payload = Encoding.UTF8.GetBytes("intact-v1-model-data");
        byte[] v2Payload = Encoding.UTF8.GetBytes("v2-model-data-to-tamper");

        var c1 = store.CreateCheckpoint(
            "Intact v1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/main", v1Payload)],
            cancellationToken: Token);

        var c2 = store.CreateCheckpoint(
            "v2",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/main", v2Payload)],
            cancellationToken: Token);

        string v2Sha = c2.Entries[0].BlobSha256;
        string v2BlobPath = Path.Combine(storeDir, "objects", "sha256", v2Sha[..2], v2Sha);

        // Flip a single byte inside the stored CAS object without changing file length.
        byte[] diskBytes = File.ReadAllBytes(v2BlobPath);
        diskBytes[0] ^= 0xFF;
        File.WriteAllBytes(v2BlobPath, diskBytes);

        Assert.False(store.VerifyBlobIntegrity(v2Sha, v2Payload.LongLength, Token));
        Assert.Throws<InvalidDataException>(() => store.ReadBlobBytes(v2Sha, Token));
        Assert.False(store.VerifyCheckpointIntegrity(c2.Id, Token));
        Assert.True(store.VerifyCheckpointIntegrity(c1.Id, Token));

        // Reopening detects the tampered blob on C2 and falls back branch head to intact C1.
        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.True(report.RecoveredFromFallback);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(v1Payload, reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token));

        // Attempting to commit the same payload whose existing CAS object is corrupted refuses silent overwrite.
        Assert.Throws<InvalidDataException>(() => reopened.CreateCheckpoint(
            "Should detect corrupted CAS slot",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/main", v2Payload)],
            cancellationToken: Token));
    }

    [Fact]
    public void ReparsePointProtection_RejectsStoreRootSubdirectoriesAndInputFiles()
    {
        // All platforms: exercise all four reparse-point rejection paths plus post-read TOCTOU detection via
        // ProjectHistoryStoreOptions.FileAttributeReader (reusing AssetPathSafety) without spawning shell subprocesses
        // or requiring elevated Windows symlink privileges.

        // 1. Reparse point at store root.
        string simulatedStoreRoot = Path.Combine(workRoot, "simulated-reparse-store-root");
        Directory.CreateDirectory(simulatedStoreRoot);
        var rootReparseOptions = CreateReparseOptions(simulatedStoreRoot);
        var ex = Assert.Throws<IOException>(() => ProjectHistoryStore.Open(simulatedStoreRoot, rootReparseOptions));
        Assert.Contains("reparse points", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Without simulated reparse attributes, opening the same normal directory succeeds cleanly.
        var restoredRootStore = ProjectHistoryStore.Open(simulatedStoreRoot);
        Assert.Equal("main", restoredRootStore.ActiveBranchName);

        // 2. Reparse point at objects/ subdirectory.
        string storeWithBadObjects = Path.Combine(workRoot, "store-bad-objects");
        string badObjectsDir = Path.Combine(storeWithBadObjects, "objects");
        Directory.CreateDirectory(badObjectsDir);
        Assert.Throws<IOException>(() => ProjectHistoryStore.Open(storeWithBadObjects, CreateReparseOptions(badObjectsDir)));

        // 3. Reparse point at checkpoints/ subdirectory.
        string storeWithBadCheckpoints = Path.Combine(workRoot, "store-bad-checkpoints");
        string badCheckpointsDir = Path.Combine(storeWithBadCheckpoints, "checkpoints");
        Directory.CreateDirectory(badCheckpointsDir);
        Assert.Throws<IOException>(() => ProjectHistoryStore.Open(storeWithBadCheckpoints, CreateReparseOptions(badCheckpointsDir)));

        // 4. Reparse point in source file directory passed to HistoryEntryInput.FromFile (pre-open and post-read TOCTOU).
        string cleanStoreDir = Path.Combine(workRoot, "store-clean-reparse-input");
        string simulatedInputDir = Path.Combine(workRoot, "simulated-reparse-input-dir");
        Directory.CreateDirectory(simulatedInputDir);
        string inputAssetPath = Path.Combine(simulatedInputDir, "asset.bin");
        File.WriteAllBytes(inputAssetPath, [1, 2, 3, 4]);

        var inputReparseStore = ProjectHistoryStore.Open(cleanStoreDir, CreateReparseOptions(simulatedInputDir));
        Assert.Throws<IOException>(() => inputReparseStore.CreateCheckpoint(
            "Reject reparse input",
            [HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/a", inputAssetPath)],
            cancellationToken: Token));

        // Post-read TOCTOU: input directory becomes a reparse point after the stream is opened.
        StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string trimmedInputDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(simulatedInputDir));
        int inputDirInspections = 0;
        var toctouStore = ProjectHistoryStore.Open(
            cleanStoreDir,
            new ProjectHistoryStoreOptions
            {
                FileAttributeReader = candidate =>
                {
                    FileAttributes attributes = File.GetAttributes(candidate);
                    string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    if (pathComparer.Equals(trimmed, trimmedInputDir) && ++inputDirInspections >= 2)
                    {
                        return attributes | FileAttributes.ReparsePoint;
                    }

                    return attributes;
                },
            });
        var toctouEx = Assert.Throws<IOException>(() => toctouStore.CreateCheckpoint(
            "Reject post-read TOCTOU reparse input",
            [HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/a-toctou", inputAssetPath)],
            cancellationToken: Token));
        Assert.Contains("reparse points", toctouEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(inputDirInspections >= 2);
        Assert.Empty(toctouStore.ListCheckpoints());
        string stagingDir = Path.Combine(cleanStoreDir, "objects", "sha256", ".staging");
        if (Directory.Exists(stagingDir))
        {
            Assert.Empty(Directory.EnumerateFiles(stagingDir, "*.tmp"));
        }

        // Normal store without simulated reparse reader commits the exact same file cleanly.
        var store = ProjectHistoryStore.Open(cleanStoreDir);
        var committed = store.CreateCheckpoint(
            "Accept normal input without simulated reparse point",
            [HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/a", inputAssetPath)],
            cancellationToken: Token);
        Assert.Single(committed.Entries);

        // Non-Windows platforms: additionally exercise real OS symlink detection via Directory.CreateSymbolicLink.
        if (!OperatingSystem.IsWindows())
        {
            string realTarget = Path.Combine(workRoot, "os-real-store-target");
            Directory.CreateDirectory(realTarget);
            string rootLink = Path.Combine(workRoot, "os-symlink-store-root");
            CreateNonWindowsDirectorySymlink(rootLink, realTarget);
            Assert.Throws<IOException>(() => ProjectHistoryStore.Open(rootLink));

            // Additive-only guarantee against real OS reparse points: a reader returning Normal must not suppress OS detection.
            Assert.Throws<IOException>(() => ProjectHistoryStore.Open(
                rootLink,
                new ProjectHistoryStoreOptions { FileAttributeReader = static _ => FileAttributes.Normal }));

            string osStoreWithBadObjects = Path.Combine(workRoot, "os-store-bad-objects");
            Directory.CreateDirectory(osStoreWithBadObjects);
            string externalObjects = Path.Combine(workRoot, "os-external-objects");
            Directory.CreateDirectory(externalObjects);
            CreateNonWindowsDirectorySymlink(Path.Combine(osStoreWithBadObjects, "objects"), externalObjects);
            Assert.Throws<IOException>(() => ProjectHistoryStore.Open(osStoreWithBadObjects));

            string osStoreWithBadCheckpoints = Path.Combine(workRoot, "os-store-bad-checkpoints");
            Directory.CreateDirectory(osStoreWithBadCheckpoints);
            string externalCheckpoints = Path.Combine(workRoot, "os-external-checkpoints");
            Directory.CreateDirectory(externalCheckpoints);
            CreateNonWindowsDirectorySymlink(Path.Combine(osStoreWithBadCheckpoints, "checkpoints"), externalCheckpoints);
            Assert.Throws<IOException>(() => ProjectHistoryStore.Open(osStoreWithBadCheckpoints));

            string realInputDir = Path.Combine(workRoot, "os-real-input-dir");
            Directory.CreateDirectory(realInputDir);
            File.WriteAllBytes(Path.Combine(realInputDir, "asset.bin"), [1, 2, 3, 4]);
            string symlinkInputDir = Path.Combine(workRoot, "os-symlink-input-dir");
            CreateNonWindowsDirectorySymlink(symlinkInputDir, realInputDir);
            Assert.Throws<IOException>(() => store.CreateCheckpoint(
                "Reject OS symlink input",
                [HistoryEntryInput.FromFile(ProjectHistoryDomain.Character, "char/b", Path.Combine(symlinkInputDir, "asset.bin"))],
                cancellationToken: Token));
        }
    }

    [Fact]
    public void ValidationAndBranchGuards_RejectInvalidNamesDuplicateKeysActiveBranchDeleteAndStaleMerge()
    {
        string storeDir = Path.Combine(workRoot, "repo-validation");
        var store = ProjectHistoryStore.Open(storeDir);

        var c1 = store.CreateCheckpoint(
            "c1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 1 })],
            cancellationToken: Token);

        // Duplicate key in single checkpoint rejected.
        Assert.Throws<ArgumentException>(() => store.CreateCheckpoint(
            "dup",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 1 }),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 2 }),
            ],
            cancellationToken: Token));

        // Invalid branch names rejected.
        foreach (string invalid in new[] { "", " ", "../escape", "a//b", "/leading", "trailing/", "has space", "CON", "a:b" })
        {
            Assert.ThrowsAny<ArgumentException>(() => store.CreateBranch(invalid, cancellationToken: Token));
        }

        // Deleting active branch rejected.
        Assert.Throws<InvalidOperationException>(() => store.DeleteBranch("main", Token));

        // Stale merge plan rejected if target branch advanced before CommitMerge.
        store.CreateBranch("feature", cancellationToken: Token);
        var cFeature = store.CreateCheckpoint(
            "feature-motion",
            [
                HistoryEntryInput.FromEntry(c1.Entries[0]),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/a", new byte[] { 9, 9 }),
            ],
            branchName: "feature",
            cancellationToken: Token);

        var stalePlan = store.PlanSelectiveMerge(c1.Id, cFeature.Id);
        Assert.True(stalePlan.CanCommit);

        // Advance main so stalePlan.TargetCheckpointId is no longer main's head.
        store.CreateCheckpoint(
            "main-moved",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 2 })],
            cancellationToken: Token);

        Assert.Throws<InvalidOperationException>(() => store.CommitMerge(stalePlan, "stale merge", cancellationToken: Token));

        // Invalid CheckpointId rejected.
        Assert.Throws<FormatException>(() => CheckpointId.Parse("not-a-sha256"));
        Assert.Throws<FormatException>(() => CheckpointId.Parse(new string('A', 64)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrailingDirectorySeparatorRoot_SupportsFullWriteAndReopenWorkflow(bool useAltSeparator)
    {
        string baseDir = Path.Combine(workRoot, "repo-trailing-sep-" + (useAltSeparator ? "alt" : "primary"));
        char separator = useAltSeparator ? Path.AltDirectorySeparatorChar : Path.DirectorySeparatorChar;
        string rootWithTrailingSeparator = baseDir + separator;

        var store = ProjectHistoryStore.Open(rootWithTrailingSeparator, out var initialReport);
        Assert.False(initialReport.RecoveredFromFallback);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir)), store.RootDirectory);
        Assert.False(Path.EndsInDirectorySeparator(store.RootDirectory));

        byte[] lightV1 = Encoding.UTF8.GetBytes("light-v1");
        byte[] lightV2 = Encoding.UTF8.GetBytes("light-v2");
        byte[] motionV2 = Encoding.UTF8.GetBytes("motion-v2");

        var c1 = store.CreateCheckpoint(
            "Initial commit with trailing separator root",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", lightV1),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/hero", Encoding.UTF8.GetBytes("motion-v1")),
            ],
            cancellationToken: Token);

        var altBranch = store.CreateBranch("alt", cancellationToken: Token);
        Assert.Equal(c1.Id, altBranch.Head);

        store.SwitchBranch("alt", Token);
        var cAlt = store.CreateCheckpoint(
            "Alt lighting",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", lightV2),
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion)),
            ],
            cancellationToken: Token);

        store.SwitchBranch("main", Token);
        var cMain2 = store.CreateCheckpoint(
            "Main motion",
            [
                HistoryEntryInput.FromEntry(c1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting)),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/hero", motionV2),
            ],
            cancellationToken: Token);

        var plan = store.PlanSelectiveMerge(cMain2.Id, cAlt.Id, MergeSelection.ForDomains(ProjectHistoryDomain.Lighting));
        var merged = store.CommitMerge(plan, "Merge alt lighting", cancellationToken: Token);
        var restored = store.RestoreEntryFromCheckpoint(c1.Id, ProjectHistoryDomain.Lighting, "stage/light", cancellationToken: Token);
        var rolledBack = store.RollbackTo(c1.Id, "Rollback on trailing separator root", cancellationToken: Token);
        store.DeleteBranch("alt", Token);

        var recoveryReport = store.RecoverAndPersist(Token);
        Assert.False(recoveryReport.RecoveredFromFallback);
        Assert.Equal(rolledBack.Id, recoveryReport.ActiveHead);

        var reopened = ProjectHistoryStore.Open(rootWithTrailingSeparator, out var reopenReport);
        Assert.False(reopenReport.RecoveredFromFallback);
        Assert.Equal(rolledBack.Id, reopened.GetBranch("main").Head);
        Assert.False(reopened.TryGetBranch("alt", out _));
        Assert.Equal(lightV1, reopened.ReadBlobBytes(restored.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token));
        Assert.Equal(motionV2, reopened.ReadBlobBytes(merged.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion).BlobSha256, Token));
    }

    [Theory]
    [InlineData("null-branch-element")]
    [InlineData("negative-created-ticks")]
    [InlineData("overflow-updated-ticks")]
    [InlineData("null-parent-list")]
    [InlineData("null-parent-element")]
    public void CorruptedIndexWithNullElementsOrOutOfRangeTicks_FallsBackToBackupIndexWithoutThrowing(string corruptionKind)
    {
        string storeDir = Path.Combine(workRoot, "repo-corrupt-index-" + corruptionKind);
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] payload1 = Encoding.UTF8.GetBytes("index-recovery-v1");
        byte[] payload2 = Encoding.UTF8.GetBytes("index-recovery-v2");
        var c1 = store.CreateCheckpoint(
            "v1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", payload1)],
            cancellationToken: Token);
        var c2 = store.CreateCheckpoint(
            "v2",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", payload2)],
            cancellationToken: Token);

        string primaryIndexPath = Path.Combine(storeDir, "index.json");
        var rootNode = JsonNode.Parse(File.ReadAllText(primaryIndexPath, Encoding.UTF8))!.AsObject();
        switch (corruptionKind)
        {
            case "null-branch-element":
                rootNode["branches"] = new JsonArray { (JsonNode?)null };
                break;
            case "negative-created-ticks":
                rootNode["branches"]!.AsArray()[0]!.AsObject()["createdUtcTicks"] = -1L;
                break;
            case "overflow-updated-ticks":
                rootNode["branches"]!.AsArray()[0]!.AsObject()["updatedUtcTicks"] = long.MaxValue;
                break;
            case "null-parent-list":
                rootNode["checkpointParents"]!.AsObject()[c2.Id.Value] = null;
                break;
            case "null-parent-element":
                rootNode["checkpointParents"]!.AsObject()[c2.Id.Value] = new JsonArray { (JsonNode?)null };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(corruptionKind));
        }

        File.WriteAllText(primaryIndexPath, rootNode.ToJsonString(), Encoding.UTF8);

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.True(report.RecoveredFromFallback);
        Assert.NotEmpty(report.Warnings);
        Assert.Equal("main", reopened.ActiveBranchName);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(payload1, reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token));

        reopened.RecoverAndPersist(Token);
        var clean = ProjectHistoryStore.Open(storeDir, out var cleanReport);
        Assert.False(cleanReport.RecoveredFromFallback);
        Assert.Equal(c1.Id, clean.GetBranch("main").Head);
    }

    [Theory]
    [InlineData("null-entry-element")]
    [InlineData("null-parent-element")]
    [InlineData("negative-created-ticks")]
    [InlineData("overflow-created-ticks")]
    [InlineData("null-metadata-value")]
    [InlineData("null-attribute-value")]
    public void CorruptedManifestWithNullElementsOrOutOfRangeTicks_FallsBackToLastValidAncestor(string corruptionKind)
    {
        string storeDir = Path.Combine(workRoot, "repo-corrupt-manifest-" + corruptionKind);
        var store = ProjectHistoryStore.Open(storeDir);

        byte[] payload1 = Encoding.UTF8.GetBytes("manifest-recovery-v1");
        byte[] payload2 = Encoding.UTF8.GetBytes("manifest-recovery-v2");
        var c1 = store.CreateCheckpoint(
            "v1",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/hero", payload1)],
            cancellationToken: Token);
        var c2 = store.CreateCheckpoint(
            "v2",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/hero", payload2)],
            cancellationToken: Token);

        string c2Path = Path.Combine(storeDir, "checkpoints", c2.Id.Value + ".json");
        var docNode = JsonNode.Parse(File.ReadAllText(c2Path, Encoding.UTF8))!.AsObject();
        switch (corruptionKind)
        {
            case "null-entry-element":
                docNode["entries"] = new JsonArray { (JsonNode?)null };
                break;
            case "null-parent-element":
                docNode["parentIds"] = new JsonArray { (JsonNode?)null };
                break;
            case "negative-created-ticks":
                docNode["createdUtcTicks"] = -1L;
                break;
            case "overflow-created-ticks":
                docNode["createdUtcTicks"] = long.MaxValue;
                break;
            case "null-metadata-value":
                docNode["metadata"] = new JsonObject { ["corrupt-key"] = null };
                break;
            case "null-attribute-value":
                docNode["entries"]!.AsArray()[0]!.AsObject()["attributes"] = new JsonObject { ["corrupt-attr"] = null };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(corruptionKind));
        }

        File.WriteAllText(c2Path, docNode.ToJsonString(), Encoding.UTF8);

        Assert.False(store.VerifyCheckpointIntegrity(c2.Id, Token));
        Assert.True(store.VerifyCheckpointIntegrity(c1.Id, Token));

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.True(report.RecoveredFromFallback);
        Assert.NotEmpty(report.Warnings);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
        Assert.Equal(payload1, reopened.ReadBlobBytes(c1.Entries[0].BlobSha256, Token));

        var c3 = reopened.CreateCheckpoint(
            "Recovered v3",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/hero", Encoding.UTF8.GetBytes("manifest-recovery-v3"))],
            cancellationToken: Token);
        Assert.Equal(new[] { c1.Id }, c3.ParentIds);
    }

    [Theory]
    [InlineData("other-branch")]
    [InlineData("switch")]
    [InlineData("fallback")]
    [InlineData("damaged-blob")]
    public void GuardedWritesRejectChangesEvenWhenTheDisplayedHeadStillExists(string change)
    {
        var writer = ProjectHistoryStore.Open(workRoot);
        var input = HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "track", "base"u8.ToArray());
        var root = writer.CreateCheckpoint("root", [input], cancellationToken: Token);
        writer.CreateBranch("other", root.Id, cancellationToken: Token);
        var other = writer.CreateCheckpoint("other",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "track", "next"u8.ToArray())],
            "other", cancellationToken: Token);
        var view = ProjectHistoryStore.Open(workRoot, new ProjectHistoryStoreOptions { RequireUnchangedHistory = true });
        var plan = view.PlanSelectiveMerge(root.Id, other.Id);
        Assert.Single(plan.AppliedSourceChanges);

        string primary = Path.Combine(workRoot, "index.json");
        string backup = Path.Combine(workRoot, "index.prev.json");
        switch (change)
        {
            case "other-branch":
                writer.CreateBranch("added", root.Id, cancellationToken: Token);
                break;
            case "switch":
                writer.SwitchBranch("other", Token);
                break;
            case "fallback":
                File.WriteAllText(primary, "{");
                break;
            case "damaged-blob":
                string sha = Assert.Single(other.Entries).BlobSha256;
                File.WriteAllText(Path.Combine(workRoot, "objects", "sha256", sha[..2], sha), "bad");
                break;
        }

        byte[] index = File.ReadAllBytes(primary);
        byte[] previous = File.ReadAllBytes(backup);
        Assert.Throws<HistoryViewChangedException>(() => view.CreateBranch("unsafe", cancellationToken: Token));
        Assert.Throws<HistoryViewChangedException>(() => view.SwitchBranch("other", Token));
        Assert.Throws<HistoryViewChangedException>(() => view.CommitMerge(plan, "unsafe", cancellationToken: Token));
        Assert.Throws<HistoryViewChangedException>(() => view.DeleteBranch("other", Token));
        Assert.Throws<HistoryViewChangedException>(() => view.RollbackTo(root.Id, cancellationToken: Token));
        Assert.Throws<HistoryViewChangedException>(() =>
            view.RestoreEntryFromCheckpoint(root.Id, ProjectHistoryDomain.Motion, "track", cancellationToken: Token));
        Assert.Throws<HistoryViewChangedException>(() => view.RecoverAndPersist(Token));
        Assert.Equal(index, File.ReadAllBytes(primary));
        Assert.Equal(previous, File.ReadAllBytes(backup));
        Assert.Equal(root.Id, view.GetBranch("main").Head);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuardedMergeRejectsDamagedCommonAncestorEvenWithCachedPlan(bool damageManifest)
    {
        var options = new ProjectHistoryStoreOptions { RequireUnchangedHistory = true };
        var store = ProjectHistoryStore.Open(workRoot, options);
        HistoryEntryInput Motion(byte x) => HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "track", new byte[] { x });
        var first = store.CreateCheckpoint("first", [Motion(1)], cancellationToken: Token);
        var common = store.CreateCheckpoint("base", [Motion(2)], cancellationToken: Token);
        store.CreateBranch("other", common.Id, cancellationToken: Token);
        var target = store.CreateCheckpoint("target", [Motion(3)], "main", cancellationToken: Token);
        var source = store.CreateCheckpoint("source", [Motion(4)], "other", cancellationToken: Token);
        HistoryMergePlan Plan(ProjectHistoryStore view) => view.PlanSelectiveMerge(target.Id, source.Id,
            resolutions: [MergeResolution.TakeSource(ProjectHistoryDomain.Motion, "track")]);
        var plan = Plan(store);
        Assert.Equal(common.Id, plan.BaseCheckpointId);
        Assert.True(plan.CanCommit);

        var sha = Assert.Single(common.Entries).BlobSha256;
        string path = damageManifest ? Path.Combine(workRoot, "checkpoints", common.Id.Value + ".json")
            : Path.Combine(workRoot, "objects", "sha256", sha[..2], sha);
        byte[] original = File.ReadAllBytes(path);
        string primary = Path.Combine(workRoot, "index.json");
        byte[] index = File.ReadAllBytes(primary);
        File.WriteAllBytes(path, [0, 1]);
        var readOnly = ProjectHistoryStore.Open(workRoot, out var report, options);
        Assert.False(report.RecoveredFromFallback);
        Assert.True(report.HasIncompleteAncestry);
        Assert.Contains(common.Id.ShortId, Assert.Single(report.Warnings));
        Assert.Equal([source.Id, target.Id, first.Id], readOnly.ListLoadedCheckpoints().Select(v => v.Id).ToArray());
        Assert.Throws<KeyNotFoundException>(() => readOnly.GetHistoryChain(target.Id));
        Assert.Throws<HistoryViewChangedException>(() => Plan(readOnly));
        Assert.Throws<HistoryViewChangedException>(() => Plan(store));
        Assert.Throws<HistoryViewChangedException>(() => store.CommitMerge(plan, "unsafe", cancellationToken: Token));
        Assert.Throws<HistoryViewChangedException>(() => store.CreateBranch("unsafe", target.Id, cancellationToken: Token));
        Assert.Equal(index, File.ReadAllBytes(primary));

        File.WriteAllBytes(path, original);
        Assert.Throws<HistoryViewChangedException>(() => Plan(readOnly));
        var restored = ProjectHistoryStore.Open(workRoot, options);
        Assert.False(restored.LastRecoveryReport.HasIncompleteAncestry);
        Assert.Equal(common.Id, Plan(restored).BaseCheckpointId);
        var merged = restored.CommitMerge(Plan(restored), "merge", cancellationToken: Token);
        Assert.Equal([target.Id, source.Id], merged.ParentIds.ToArray());
    }

    [Fact]
    public void RepairRequiresTheSameRecoveredBranchesTheUserReviewed()
    {
        var options = new ProjectHistoryStoreOptions { RequireUnchangedHistory = true };
        var writer = ProjectHistoryStore.Open(workRoot, options);
        var input = HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "track", "base"u8.ToArray());
        var original = writer.CreateCheckpoint("base", [input], cancellationToken: Token);
        string primary = Path.Combine(workRoot, "index.json");
        byte[] first = File.ReadAllBytes(primary);
        var second = writer.CreateCheckpoint("second", [input], cancellationToken: Token);
        writer.CreateCheckpoint("latest", [input], cancellationToken: Token);
        File.WriteAllText(primary, "{");
        var view = ProjectHistoryStore.Open(workRoot, options);
        Assert.True(view.LastRecoveryReport.RecoveredFromFallback);
        Assert.Equal(second.Id, view.GetBranch("main").Head);
        Assert.Throws<HistoryViewChangedException>(() => view.CreateCheckpoint("blocked", [input], cancellationToken: Token));
        File.WriteAllBytes(Path.Combine(workRoot, "index.prev.json"), first);
        Assert.Throws<HistoryViewChangedException>(() => view.RecoverAndPersist(Token));
        Assert.Equal("{", File.ReadAllText(primary));
        var reviewed = ProjectHistoryStore.Open(workRoot, options);
        Assert.Equal(original.Id, reviewed.GetBranch("main").Head);
        reviewed.RecoverAndPersist(Token);
        var clean = ProjectHistoryStore.Open(workRoot, options);
        Assert.False(clean.LastRecoveryReport.RecoveredFromFallback);
        Assert.Equal(original.Id, Assert.Single(clean.CreateCheckpoint("ok", [input], cancellationToken: Token).ParentIds));
    }

    [Fact]
    public async Task MultiInstanceConcurrentWritesAndOpens_PreserveAllCommitsAndRejectStaleMerge()
    {
        string storeDir = Path.Combine(workRoot, "repo-multi-instance");
        var storeA = ProjectHistoryStore.Open(storeDir);
        var storeB = ProjectHistoryStore.Open(storeDir);

        // 1. Interleaved writes starting from two stale instances on an empty store.
        var c1 = storeA.CreateCheckpoint(
            "c1 from A",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v1"))],
            cancellationToken: Token);
        var c2 = storeB.CreateCheckpoint(
            "c2 from B",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v2"))],
            cancellationToken: Token);

        Assert.Equal(1, c1.Sequence);
        Assert.Equal(2, c2.Sequence);
        Assert.Equal(new[] { c1.Id }, c2.ParentIds);

        // 2. Interleaved branch creation and concurrent branch commits preserve both branches.
        storeA.CreateBranch("branch-b", cancellationToken: Token);
        var cMain3 = storeA.CreateCheckpoint(
            "c3 main from A",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v3-main"))],
            branchName: "main",
            cancellationToken: Token);
        var cBranchB4 = storeB.CreateCheckpoint(
            "c4 branch-b from B",
            [
                HistoryEntryInput.FromEntry(c2.Entries[0]),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/alt", Encoding.UTF8.GetBytes("v4-b")),
            ],
            branchName: "branch-b",
            cancellationToken: Token);

        Assert.Equal(3, cMain3.Sequence);
        Assert.Equal(4, cBranchB4.Sequence);
        Assert.Equal(new[] { c2.Id }, cMain3.ParentIds);
        Assert.Equal(new[] { c2.Id }, cBranchB4.ParentIds);

        // 3. Stale merge plan created by storeA is rejected after storeB advances main.
        var mergePlan = storeA.PlanSelectiveMerge(cMain3.Id, cBranchB4.Id);
        Assert.True(mergePlan.CanCommit);
        var cMain5 = storeB.CreateCheckpoint(
            "c5 main from B",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v5-main"))],
            branchName: "main",
            cancellationToken: Token);
        Assert.Equal(new[] { cMain3.Id }, cMain5.ParentIds);
        Assert.Throws<InvalidOperationException>(() => storeA.CommitMerge(mergePlan, "stale merge across instances", cancellationToken: Token));

        // 4. Parallel multi-instance stress: separate store instances writing concurrently + concurrent Open() readers.
        int writerCount = Math.Clamp(Environment.ProcessorCount, 2, 4);
        const int commitsPerWriter = 6;
        for (int w = 0; w < writerCount; w++)
        {
            storeA.CreateBranch($"worker-{w}", cancellationToken: Token);
        }

        using var startGate = new ManualResetEventSlim(false);
        var committedByWorkers = new System.Collections.Concurrent.ConcurrentBag<CheckpointManifest>();

        var writerTasks = Enumerable.Range(0, writerCount).Select(w => Task.Run(() =>
        {
            var instance = ProjectHistoryStore.Open(storeDir);
            startGate.Wait(Token);
            for (int i = 0; i < commitsPerWriter; i++)
            {
                string branch = (i % 2 == 0) ? "main" : $"worker-{w}";
                byte[] payload = Encoding.UTF8.GetBytes($"worker-{w}-iter-{i}");
                var cp = instance.CreateCheckpoint(
                    $"worker {w} commit {i}",
                    [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Material, $"mat/w{w}/i{i}", payload)],
                    branchName: branch,
                    cancellationToken: Token);
                committedByWorkers.Add(cp);
            }
        }, Token)).ToArray();

        var openerTask = Task.Run(() =>
        {
            startGate.Wait(Token);
            for (int i = 0; i < writerCount * commitsPerWriter; i++)
            {
                var snapshot = ProjectHistoryStore.Open(storeDir, out var openReport);
                Assert.False(openReport.RecoveredFromFallback);
                Assert.True(snapshot.TryGetBranch("main", out _));
            }
        }, Token);

        startGate.Set();
        await Task.WhenAll(writerTasks.Append(openerTask));

        int expectedWorkerCommits = writerCount * commitsPerWriter;
        Assert.Equal(expectedWorkerCommits, committedByWorkers.Count);

        var finalStore = ProjectHistoryStore.Open(storeDir, out var finalReport);
        Assert.False(finalReport.RecoveredFromFallback);
        Assert.Empty(finalReport.Warnings);

        int expectedTotalCommits = 5 + expectedWorkerCommits;
        var allCheckpoints = finalStore.ListCheckpoints();
        Assert.Equal(expectedTotalCommits, allCheckpoints.Count);

        // Every sequence number from 1..expectedTotalCommits must appear exactly once.
        var sequences = allCheckpoints.Select(static c => c.Sequence).OrderBy(static s => s).ToArray();
        Assert.Equal(Enumerable.Range(1, expectedTotalCommits).Select(static i => (long)i).ToArray(), sequences);

        foreach (var cp in committedByWorkers)
        {
            Assert.True(finalStore.VerifyCheckpointIntegrity(cp.Id, Token));
        }
    }

    [Fact]
    public void StoreLockContention_ThrowsTimeoutExceptionWithinBoundedDurationAndValidatesLockTimeout()
    {
        string storeDir = Path.Combine(workRoot, "repo-lock-timeout");

        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectHistoryStore.Open(
            storeDir,
            new ProjectHistoryStoreOptions { LockTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectHistoryStore.Open(
            storeDir,
            new ProjectHistoryStoreOptions { LockTimeout = TimeSpan.FromMilliseconds(-5) }));

        var shortTimeoutOptions = new ProjectHistoryStoreOptions { LockTimeout = TimeSpan.FromMilliseconds(120) };
        var store = ProjectHistoryStore.Open(storeDir, shortTimeoutOptions);
        var c1 = store.CreateCheckpoint(
            "Initial",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 1 })],
            cancellationToken: Token);

        string lockPath = Path.Combine(storeDir, "store.lock");
        using (var heldLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var sw = Stopwatch.StartNew();
            Assert.Throws<TimeoutException>(() => store.CreateCheckpoint(
                "Should time out while lock held",
                [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 2 })],
                cancellationToken: Token));
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Lock wait took unexpectedly long: {sw.Elapsed}");

            Assert.Throws<TimeoutException>(() => ProjectHistoryStore.Open(storeDir, shortTimeoutOptions));
        }

        // Once the lock is released, writes succeed immediately.
        var c2 = store.CreateCheckpoint(
            "After lock release",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", new byte[] { 3 })],
            cancellationToken: Token);
        Assert.Equal(new[] { c1.Id }, c2.ParentIds);
    }

    [Fact]
    public void RealOsReparsePoint_ShortCircuitsBeforeCustomFileAttributeReader_CannotBeMaskedOrDowngradedToCorruption()
    {
        StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        // Part 1: A custom reader throwing FileNotFoundException or DirectoryNotFoundException must NEVER
        // mask a real OS reparse point at the store root (real OS ReparsePoint must short-circuit first).
        string realTarget = Path.Combine(workRoot, "b1-real-target");
        Directory.CreateDirectory(realTarget);
        string rootReparse = Path.Combine(workRoot, "b1-reparse-root");
        CreateRealDirectoryReparsePoint(rootReparse, realTarget);
        string trimmedRootReparse = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootReparse));

        int customCallsForFileNotFound = 0;
        var fnfEx = Assert.Throws<IOException>(() => ProjectHistoryStore.Open(
            rootReparse,
            new ProjectHistoryStoreOptions
            {
                FileAttributeReader = candidate =>
                {
                    string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    if (pathComparer.Equals(trimmed, trimmedRootReparse))
                    {
                        customCallsForFileNotFound++;
                    }

                    throw new FileNotFoundException("Attempt to mask real OS reparse point.", candidate);
                },
            }));
        Assert.Contains("reparse points", fnfEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, customCallsForFileNotFound);

        int customCallsForDirNotFound = 0;
        var dnfEx = Assert.Throws<IOException>(() => ProjectHistoryStore.Open(
            rootReparse,
            new ProjectHistoryStoreOptions
            {
                FileAttributeReader = candidate =>
                {
                    string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    if (pathComparer.Equals(trimmed, trimmedRootReparse))
                    {
                        customCallsForDirNotFound++;
                    }

                    throw new DirectoryNotFoundException("Attempt to mask real OS reparse point.");
                },
            }));
        Assert.Contains("reparse points", dnfEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, customCallsForDirNotFound);

        // Part 2: A custom reader throwing IOException or UnauthorizedAccessException on a real OS reparse point
        // inside objects/sha256/<shard> must NEVER strip the reparse-point marker and get swallowed as recoverable corruption.
        string storeDir = Path.Combine(workRoot, "b1-recovery-store");
        var store = ProjectHistoryStore.Open(storeDir);
        var c1 = store.CreateCheckpoint(
            "c1-intact",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/hero", Encoding.UTF8.GetBytes("payload-v1"))],
            cancellationToken: Token);
        var c2 = store.CreateCheckpoint(
            "c2-shard-reparse",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Character, "char/hero", Encoding.UTF8.GetBytes("payload-v2-reparse"))],
            cancellationToken: Token);

        string c2ShardName = c2.Entries[0].BlobSha256[..2];
        string shardDir = Path.Combine(storeDir, "objects", "sha256", c2ShardName);
        string externalShardDir = Path.Combine(workRoot, "b1-external-shard-" + c2ShardName);
        Directory.Move(shardDir, externalShardDir);
        CreateRealDirectoryReparsePoint(shardDir, externalShardDir);
        string trimmedShardDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shardDir));

        int customCallsForIo = 0;
        var ioEx = Assert.Throws<IOException>(() => ProjectHistoryStore.Open(
            storeDir,
            new ProjectHistoryStoreOptions
            {
                FileAttributeReader = candidate =>
                {
                    string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    if (pathComparer.Equals(trimmed, trimmedShardDir))
                    {
                        customCallsForIo++;
                        throw new IOException("Attempt to downgrade real OS reparse point to generic IO error.");
                    }

                    return FileAttributes.Normal;
                },
            }));
        Assert.Contains("reparse points", ioEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, customCallsForIo);

        int customCallsForUnauth = 0;
        var unauthEx = Assert.Throws<IOException>(() => ProjectHistoryStore.Open(
            storeDir,
            new ProjectHistoryStoreOptions
            {
                FileAttributeReader = candidate =>
                {
                    string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    if (pathComparer.Equals(trimmed, trimmedShardDir))
                    {
                        customCallsForUnauth++;
                        throw new UnauthorizedAccessException("Attempt to downgrade real OS reparse point to unauthorized access.");
                    }

                    return FileAttributes.Normal;
                },
            }));
        Assert.Contains("reparse points", unauthEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, customCallsForUnauth);
        Assert.NotEqual(c1.Id, c2.Id);
    }

    [Theory]
    [InlineData("checkpoint-manifest")]
    [InlineData("backup-index")]
    public void SynchronizeWithDisk_InterruptedByUnrecoverableReparseError_PreservesInMemoryDagAndAllExistingBranchesOnRetry(string faultTarget)
    {
        StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string storeDir = Path.Combine(workRoot, "b2-sync-interrupt-" + faultTarget);

        string? armedReparsePath = null;
        var optionsA = new ProjectHistoryStoreOptions
        {
            FileAttributeReader = candidate =>
            {
                FileAttributes attributes = File.GetAttributes(candidate);
                if (armedReparsePath is not null)
                {
                    string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    if (pathComparer.Equals(trimmed, armedReparsePath))
                    {
                        return attributes | FileAttributes.ReparsePoint;
                    }
                }

                return attributes;
            },
        };

        var storeA = ProjectHistoryStore.Open(storeDir, optionsA);
        var c1 = storeA.CreateCheckpoint(
            "c1-main-from-A",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v1"))],
            cancellationToken: Token);
        storeA.CreateBranch("feature", cancellationToken: Token);

        // Instance B advances both main and feature on disk, changing index.json stamp from S1 -> S2.
        var storeB = ProjectHistoryStore.Open(storeDir);
        var c2 = storeB.CreateCheckpoint(
            "c2-main-from-B",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v2-main"))],
            branchName: "main",
            cancellationToken: Token);
        var c3 = storeB.CreateCheckpoint(
            "c3-feature-from-B",
            [
                HistoryEntryInput.FromEntry(c1.Entries[0]),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/alt", Encoding.UTF8.GetBytes("v3-feature")),
            ],
            branchName: "feature",
            cancellationToken: Token);

        // Arm an unrecoverable reparse-point fault during storeA's SynchronizeWithDiskLocked -> InitializeAndLoadLocked.
        armedReparsePath = faultTarget switch
        {
            "checkpoint-manifest" => Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(storeDir, "checkpoints", c2.Id.Value + ".json"))),
            "backup-index" => Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(storeDir, "index.prev.json"))),
            _ => throw new ArgumentOutOfRangeException(nameof(faultTarget)),
        };

        var syncEx = Assert.Throws<IOException>(() => storeA.CreateCheckpoint(
            "should-fail-during-reparse-fault",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v-abort"))],
            branchName: "main",
            cancellationToken: Token));
        Assert.Contains("reparse points", syncEx.Message, StringComparison.OrdinalIgnoreCase);

        // Strong exception safety: read-only queries on storeA must still observe the intact pre-fault in-memory DAG.
        Assert.Equal(2, storeA.ListBranches().Count);
        Assert.Equal(c1.Id, storeA.GetBranch("main").Head);
        Assert.Equal(c1.Id, storeA.GetBranch("feature").Head);

        // Once the external reparse condition clears, retrying CreateCheckpoint on storeA MUST reload S2 from disk
        // and append on top of c2 (sequence 4), preserving all existing branches and checkpoints on disk.
        armedReparsePath = null;
        var c4 = storeA.CreateCheckpoint(
            "c4-main-after-fault-cleared",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("v4-main"))],
            branchName: "main",
            cancellationToken: Token);

        Assert.Equal(4, c4.Sequence);
        Assert.Equal(new[] { c2.Id }, c4.ParentIds);

        // Verify the final persisted disk index and full DAG independently via a fresh Open().
        var verified = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.False(report.RecoveredFromFallback);
        Assert.Empty(report.Warnings);
        Assert.Equal(2, verified.ListBranches().Count);
        Assert.Equal(c4.Id, verified.GetBranch("main").Head);
        Assert.Equal(c3.Id, verified.GetBranch("feature").Head);

        var allCheckpoints = verified.ListCheckpoints();
        Assert.Equal(4, allCheckpoints.Count);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, allCheckpoints.Select(static c => c.Sequence).OrderBy(static s => s).ToArray());
        Assert.True(verified.VerifyCheckpointIntegrity(c1.Id, Token));
        Assert.True(verified.VerifyCheckpointIntegrity(c2.Id, Token));
        Assert.True(verified.VerifyCheckpointIntegrity(c3.Id, Token));
        Assert.True(verified.VerifyCheckpointIntegrity(c4.Id, Token));
    }

    [Fact]
    public void UnicodeCanonicallyEquivalentKeysInMetadataAndAttributes_RoundTripWithOrdinalEqualityAcrossReopen()
    {
        string storeDir = Path.Combine(workRoot, "nb1-unicode-ordinal-keys");
        const string nfcKey = "caf\u00e9";
        const string nfdKey = "cafe\u0301";
        Assert.NotEqual(nfcKey, nfdKey, StringComparer.Ordinal);

        var store = ProjectHistoryStore.Open(storeDir);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nfcKey] = "attr-nfc",
            [nfdKey] = "attr-nfd",
        };
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nfcKey] = "meta-nfc",
            [nfdKey] = "meta-nfd",
        };

        var c1 = store.CreateCheckpoint(
            "Unicode NFC and NFD keys",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Material, "mat/unicode", Encoding.UTF8.GetBytes("unicode-payload"), attributes: attributes)],
            metadata: metadata,
            cancellationToken: Token);

        var reopened = ProjectHistoryStore.Open(storeDir, out var report);
        Assert.False(report.RecoveredFromFallback);
        Assert.Empty(report.Warnings);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);

        var loaded = reopened.GetCheckpoint(c1.Id);
        Assert.Equal("meta-nfc", loaded.Metadata[nfcKey]);
        Assert.Equal("meta-nfd", loaded.Metadata[nfdKey]);
        Assert.Equal("attr-nfc", loaded.Entries[0].Attributes[nfcKey]);
        Assert.Equal("attr-nfd", loaded.Entries[0].Attributes[nfdKey]);
    }

    [Fact]
    public void MaxIntBoundedIndexAndManifestLimits_DoNotOverflowOnReopen()
    {
        string storeDir = Path.Combine(workRoot, "nb2-max-int-bounds");
        var options = new ProjectHistoryStoreOptions
        {
            MaxIndexBytes = int.MaxValue,
            MaxManifestBytes = int.MaxValue,
        };

        var store = ProjectHistoryStore.Open(storeDir, options);
        var c1 = store.CreateCheckpoint(
            "Commit with int.MaxValue limits",
            [HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-v1"))],
            cancellationToken: Token);

        var reopened = ProjectHistoryStore.Open(storeDir, out var report, options);
        Assert.False(report.RecoveredFromFallback);
        Assert.Empty(report.Warnings);
        Assert.Equal(c1.Id, reopened.GetBranch("main").Head);
    }

    private void CreateRealDirectoryReparsePoint(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            CreateNonWindowsDirectorySymlink(linkPath, targetPath);
            return;
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WindowsJunctionHelper.CreateDirectoryJunction(linkPath, targetPath);
        }

        createdSymlinks.Add(linkPath);
        Assert.True((File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0);
    }

    private static ProjectHistoryStoreOptions CreateReparseOptions(params string[] reparsePaths)
    {
        StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var targets = new HashSet<string>(pathComparer);
        foreach (string path in reparsePaths)
        {
            targets.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        }

        return new ProjectHistoryStoreOptions
        {
            FileAttributeReader = candidate =>
            {
                FileAttributes attributes = File.GetAttributes(candidate);
                string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                return targets.Contains(trimmed) ? attributes | FileAttributes.ReparsePoint : attributes;
            },
        };
    }

    private void CreateNonWindowsDirectorySymlink(string linkPath, string targetPath)
    {
        Directory.CreateSymbolicLink(linkPath, targetPath);
        createdSymlinks.Add(linkPath);
        Assert.True((File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0);
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        var rng = new Random(seed);
        byte[] buffer = new byte[length];
        rng.NextBytes(buffer);
        return buffer;
    }

    private sealed class SteppingClock(DateTimeOffset startUtc)
    {
        private DateTimeOffset current = startUtc;

        public DateTimeOffset Next()
        {
            current = current.AddSeconds(1);
            return current;
        }
    }

    private static class WindowsJunctionHelper
    {
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FsctlSetReparsePoint = 0x000900A4;
        private const uint IoReparseTagMountPoint = 0xA0000003;

        public static void CreateDirectoryJunction(string junctionPath, string targetPath)
        {
            string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
            string substituteName = @"\??\" + fullTarget;
            byte[] substituteBytes = Encoding.Unicode.GetBytes(substituteName);
            byte[] printBytes = Encoding.Unicode.GetBytes(fullTarget);

            ushort reparseDataLength = checked((ushort)(8 + substituteBytes.Length + 2 + printBytes.Length + 2));
            byte[] buffer = new byte[8 + reparseDataLength];
            BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
            BitConverter.TryWriteBytes(buffer.AsSpan(4, 2), reparseDataLength);
            BitConverter.TryWriteBytes(buffer.AsSpan(6, 2), (ushort)0);
            BitConverter.TryWriteBytes(buffer.AsSpan(8, 2), (ushort)0);
            BitConverter.TryWriteBytes(buffer.AsSpan(10, 2), checked((ushort)substituteBytes.Length));
            BitConverter.TryWriteBytes(buffer.AsSpan(12, 2), checked((ushort)(substituteBytes.Length + 2)));
            BitConverter.TryWriteBytes(buffer.AsSpan(14, 2), checked((ushort)printBytes.Length));
            Buffer.BlockCopy(substituteBytes, 0, buffer, 16, substituteBytes.Length);
            Buffer.BlockCopy(printBytes, 0, buffer, 16 + substituteBytes.Length + 2, printBytes.Length);

            Directory.CreateDirectory(junctionPath);
            using SafeFileHandle handle = CreateFileW(
                junctionPath,
                GenericWrite,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (!DeviceIoControl(
                    handle,
                    FsctlSetReparsePoint,
                    buffer,
                    buffer.Length,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            int nInBufferSize,
            IntPtr lpOutBuffer,
            int nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);
    }
}
