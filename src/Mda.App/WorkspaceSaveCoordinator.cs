// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Application;

namespace Mda.App;

internal sealed record WorkspaceSnapshotOrigin(Guid DocumentId, long EditVersion, bool Upgrade);

internal interface IWorkspaceSaveHost
{
    EditorProjectFormat ProjectFormat { get; }
    SceneProjectSession? Session { get; }
    IReadOnlyList<SceneActorMotion> Motions { get; }
    PmaLoadOptions PackageLimits { get; }
    string PackageCacheDirectory { get; }
    string? UpgradeSourcePath { get; }
    bool NeedsUpgradeCopy { get; }
    bool AllowReplacingUpgradeCopy { get; }
    bool HasPackagePoseDraftExtension { get; }

    void ThrowIfDisposed();
    void RequireNoActivePluginTransaction();
    WorkspaceSnapshotOrigin CaptureSnapshotOriginUnderDirtyLock();
    PmaUpgradeSource? ReadPendingUpgradeSourceUnderDirtyLock(WorkspaceSnapshotOrigin origin);
    (IReadOnlyList<SceneActorMotion> MissingHeaders, IReadOnlyList<string> Errors) InspectUncapturedMotions(
        IReadOnlyList<SceneActorMotion> actors,
        CancellationToken token);
    IReadOnlyDictionary<Guid, SceneMotionAsset> CaptureTemporaryRecoveryMotionAssets(
        IReadOnlyList<SceneActorMotion> missingHeaderActors,
        CancellationToken token);
    EditorPoseDraftPackage CapturePoseDraftsForSave(IReadOnlyList<SceneActorMotion> actors);
    void ApplyPluginStorageToSaveOptions(
        Dictionary<string, JsonElement> extensions,
        HashSet<string> removedExtensions,
        Dictionary<string, ReadOnlyMemory<byte>> resources,
        HashSet<string> removedResources);
    PmaSaveSnapshot CaptureSnapshot(PmaSaveOptions options, CancellationToken token);
    void SaveDirect(string destination, PmaSaveOptions options, CancellationToken token);
    void WriteSnapshot(string path, PmaSaveSnapshot snapshot, CancellationToken token, bool release)
    {
        if (release) snapshot.SaveAndDispose(path, token);
        else snapshot.Save(path, token);
    }
    Action StageUpgradeCopy(string stage, string destination, PmaSaveSnapshot snapshot, CancellationToken token, bool release)
        => snapshot.StageNewCopy(stage, destination, release, token);
    bool TryAdoptCommittedSaveUnderDirtyLock(WorkspaceSnapshotOrigin origin, string destination, out Guid savedDocId);
    void CommitUpgradeMoveUnderDirtyLock(
        WorkspaceSnapshotOrigin origin,
        string destination,
        bool adopt,
        CancellationToken token,
        Action moveStageToDestination);
    void NotifySaved(Guid savedDocId, string destination);
}

/// <summary>
/// Owns workspace save orchestration, snapshot provenance tracking, two-phase legacy upgrade copy
/// publication and converted-copy export while delegating all <c>dirtySync</c> critical sections
/// back to <see cref="EditorProjectWorkspace"/> so a single lock guards document identity, dirty
/// version and upgrade adoption.
/// </summary>
internal sealed class WorkspaceSaveCoordinator(IWorkspaceSaveHost host)
{
    private readonly IWorkspaceSaveHost host = host ?? throw new ArgumentNullException(nameof(host));
    private readonly ConditionalWeakTable<PmaSaveSnapshot, WorkspaceSnapshotOrigin> snapshotOrigins = new();

    internal EditorProjectFormat ConversionFormat =>
        host.ProjectFormat == EditorProjectFormat.Modern ? EditorProjectFormat.Classic : EditorProjectFormat.Modern;

    internal bool TryGetSnapshotOrigin(PmaSaveSnapshot snapshot, out WorkspaceSnapshotOrigin? origin)
        => snapshotOrigins.TryGetValue(snapshot, out origin);

    internal void Save(string path, CancellationToken token = default, bool leaveMissingModelDependenciesEmpty = false)
    {
        host.RequireNoActivePluginTransaction();
        string destination = host.ProjectFormat.RequirePath(path);
        using var snapshot = CaptureManualSaveSnapshot(leaveMissingModelDependenciesEmpty, token);
        SaveCaptured(destination, snapshot, token, release: true);
    }

    internal void SaveCaptured(string path, PmaSaveSnapshot snapshot, CancellationToken token, bool release = false)
    {
        string destination = host.ProjectFormat.RequirePath(path);
        snapshotOrigins.TryGetValue(snapshot, out var origin);
        RequireCopyDestination(destination);
        if (origin is { Upgrade: true })
        {
            SaveUpgradeCopy(destination, snapshot, origin, token, release, adopt: true);
            return;
        }
        if (host.NeedsUpgradeCopy && origin is null)
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Project.StaleUpgrade"));

        bool removeOrigin = false;
        try
        {
            try
            {
                host.WriteSnapshot(destination, snapshot, token, release);
                removeOrigin = release;
            }
            catch (PmaSaveCommittedException error)
            {
                removeOrigin = release;
                // The neutral writer proves this operation committed; existence alone is not proof.
                try { PublishCommittedSave(error.DestinationPath, snapshot); }
                catch (Exception notificationError) { error.Data["EditorSaveNotificationError"] = notificationError; }
                throw;
            }
            catch
            {
                removeOrigin = release;
                throw;
            }
            PublishCommittedSave(destination, snapshot);
        }
        finally
        {
            if (removeOrigin)
                snapshotOrigins.Remove(snapshot);
        }
    }

    internal async Task<PmaConversionReport> ExportConvertedCopyAsync(
        string path,
        CancellationToken token,
        Func<CancellationToken, IReadOnlyList<EditorClassicToonResources.Resource>>? chooseClassicToons = null)
    {
        string destination = ConversionFormat.RequirePath(path);
        token.ThrowIfCancellationRequested();
        if (File.Exists(destination))
            throw new IOException(EditorLocalization.Text("Mda.Text.Project.ConversionNewFile"));
        var limits = host.PackageLimits;
        string cache = host.PackageCacheDirectory;
        using var snapshot = CaptureRecoverySnapshot(token);
        var actors = ConversionFormat == EditorProjectFormat.Classic ? host.Motions : [];
        return await Task.Run(() => PmaProjectStore.ConvertSnapshot(snapshot, destination, cache, token, limits,
            cancellation => EditorClassicToonPackage.PrepareConversion(actors, chooseClassicToons, cancellation)), token);
    }

    internal void SaveSnapshot(string path, CancellationToken token = default)
    {
        host.ThrowIfDisposed();
        host.RequireNoActivePluginTransaction();
        string destination = host.ProjectFormat.RequirePath(path);
        RequireCopyDestination(destination);
        if (host.NeedsUpgradeCopy)
        {
            using var snapshot = CaptureRecoverySnapshot(token);
            if (!snapshotOrigins.TryGetValue(snapshot, out var origin) || !origin.Upgrade)
                throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Project.StaleUpgrade"));
            SaveUpgradeCopy(destination, snapshot, origin, token, release: true, adopt: false);
            return;
        }
        host.SaveDirect(destination, CreateSaveOptions(token), token);
    }

    /// <summary>Capture on the document owner thread; only the detached package is written in the background.</summary>
    internal PmaSaveSnapshot CaptureRecoverySnapshot(CancellationToken token = default, bool allowUnconfirmedMotionHeaders = false)
        => CaptureManualSaveSnapshot(leaveMissingModelDependenciesEmpty: false, token, allowUnconfirmedMotionHeaders);

    internal PmaSaveSnapshot CaptureManualSaveSnapshot(bool leaveMissingModelDependenciesEmpty, CancellationToken token,
        bool allowUnconfirmedMotionHeaders = false)
    {
        host.ThrowIfDisposed();
        host.RequireNoActivePluginTransaction();
        var origin = host.CaptureSnapshotOriginUnderDirtyLock();
        var options = CreateSaveOptions(token, allowUnconfirmedMotionHeaders);
        if (leaveMissingModelDependenciesEmpty)
            options = options with { LeaveMissingModelDependenciesEmpty = true };
        var snapshot = host.CaptureSnapshot(options, token);
        snapshotOrigins.AddOrUpdate(snapshot, origin);
        return snapshot;
    }

    internal PmaSaveOptions CreateSaveOptions(CancellationToken token, bool allowUnconfirmedMotionHeaders = false)
    {
        var session = host.Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        token.ThrowIfCancellationRequested();
        var actors = host.Motions;
        var (missingHeaders, unsupportedNames) = host.InspectUncapturedMotions(actors, token);
        if (unsupportedNames.Count != 0)
            throw new NotSupportedException(EditorLocalization.Text("当前 PMA 动作存储遵守 VMD 的名称字段限制。请保留 PMM 原工程；以下名称不能无损写入，未改名或截断：\n") + string.Join("\n", unsupportedNames));
        IReadOnlyDictionary<Guid, SceneMotionAsset>? motionOverrides = null;
        if (missingHeaders.Count != 0)
        {
            if (!allowUnconfirmedMotionHeaders)
                throw new InvalidOperationException(EditorLocalization.Text("以下模型的动作需要明确填写可编码且不超过 20 字节的 VMD 模型头，才可保存或导出：")
                    + string.Join("、", missingHeaders.Select(actor => session.Objects.Single(item => item.Id == actor.ObjectId).Name)));
            motionOverrides = host.CaptureTemporaryRecoveryMotionAssets(missingHeaders, token);
        }
        var options = new PmaSaveOptions
        {
            ValidationOptions = host.PackageLimits,
            CacheDirectory = host.PackageCacheDirectory,
            AllowReplacingUpgradeCopy = host.AllowReplacingUpgradeCopy,
            MotionAssetOverrides = motionOverrides
        };
        var extensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var removedExtensions = new HashSet<string>(StringComparer.Ordinal);
        var resources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase);
        var removedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var drafts = host.CapturePoseDraftsForSave(actors);
        if (drafts.Actors.Length > 0 || host.HasPackagePoseDraftExtension)
            extensions[EditorPoseDraftPackage.Extension] = drafts.Encode();

        host.ApplyPluginStorageToSaveOptions(extensions, removedExtensions, resources, removedResources);

        if (extensions.Count == 0 && removedExtensions.Count == 0 && resources.Count == 0 && removedResources.Count == 0)
            return options;

        return options with
        {
            OptionalExtensions = extensions,
            RemovedOptionalExtensions = removedExtensions.Count == 0 ? null : removedExtensions,
            AdditionalResources = resources,
            RemovedAdditionalResources = removedResources.Count == 0 ? null : removedResources
        };
    }

    private void PublishCommittedSave(string destination, PmaSaveSnapshot snapshot)
    {
        // A detached writer may finish after New/Open replaced the active document.
        if (!snapshotOrigins.TryGetValue(snapshot, out var origin))
            return;
        if (!host.TryAdoptCommittedSaveUnderDirtyLock(origin, destination, out var savedDocId))
            return;
        host.NotifySaved(savedDocId, destination);
    }

    private void RequireCopyDestination(string destination)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(destination, host.UpgradeSourcePath))
            throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"));
    }

    // Only an active legacy import needs this second publication boundary. A detached
    // snapshot retains its ordinary Save contract, including after closing the document.
    private void SaveUpgradeCopy(
        string destination,
        PmaSaveSnapshot snapshot,
        WorkspaceSnapshotOrigin origin,
        CancellationToken token,
        bool release,
        bool adopt)
    {
        token.ThrowIfCancellationRequested();
        var source = host.ReadPendingUpgradeSourceUnderDirtyLock(origin);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"));

        string stage = Path.Combine(Path.GetDirectoryName(destination)!, "." + Guid.NewGuid().ToString("N") + snapshot.FileExtension);
        Action publish;
        bool staged = false;
        try
        {
            try
            {
                publish = host.StageUpgradeCopy(stage, destination, snapshot, token, release);
                staged = true;
            }
            catch (PmaSaveCommittedException error)
            {
                staged = true;
                // The store committed only our private copy. Do not signal user-visible success.
                throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeStageFailed"), error);
            }
            finally
            {
                if (release)
                    snapshotOrigins.Remove(snapshot);
            }
            token.ThrowIfCancellationRequested();
            // Recovery metadata is never opened as a file. Only a validated package owns a digest.
            using var original = source is null ? null : File.OpenRead(source.Path);
            if (source is not null && Convert.ToHexStringLower(SHA256.HashData(original!)) != source.Sha256)
                throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeSourceChanged"));

            // Serialize only the final move and adoption with close and competing first saves.
            host.CommitUpgradeMoveUnderDirtyLock(origin, destination, adopt, token, () =>
            {
                publish();
                staged = false;
            });
        }
        catch (Exception error) when (staged)
        {
            try { File.Delete(stage); }
            catch (Exception cleanup) { error.Data["UpgradeStageCleanupError"] = cleanup; }
            throw;
        }
        if (adopt)
            host.NotifySaved(origin.DocumentId, destination);
    }
}
