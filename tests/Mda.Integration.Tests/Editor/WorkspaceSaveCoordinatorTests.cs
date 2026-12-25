// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class WorkspaceSaveCoordinatorTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void CaptureAndSaveCaptured_TracksSnapshotOriginAndRemovesOnReleaseTrue()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));
        var host = new RecordingSaveHost(session, fixture.Path("cache"));
        var coordinator = new WorkspaceSaveCoordinator(host);

        using var snapshot = coordinator.CaptureRecoverySnapshot(Token);
        Assert.True(coordinator.TryGetSnapshotOrigin(snapshot, out var origin));
        Assert.Equal(new WorkspaceSnapshotOrigin(host.DocumentId, host.EditVersion, false), origin);

        string first = fixture.Path("first.pma");
        coordinator.SaveCaptured(first, snapshot, Token, release: false);
        Assert.True(File.Exists(first));
        Assert.Equal(first, host.AdoptedPath);
        Assert.Equal(1, host.NotifySavedCount);
        Assert.True(coordinator.TryGetSnapshotOrigin(snapshot, out _));

        string second = fixture.Path("second.pma");
        coordinator.SaveCaptured(second, snapshot, Token, release: true);
        Assert.True(File.Exists(second));
        Assert.Equal(second, host.AdoptedPath);
        Assert.Equal(2, host.NotifySavedCount);
        Assert.False(coordinator.TryGetSnapshotOrigin(snapshot, out _));
    }

    [Fact]
    public void SaveCaptured_OnCommittedException_StillAdoptsNotifiesAndPreservesNotificationError()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));
        var host = new RecordingSaveHost(session, fixture.Path("cache"));
        var coordinator = new WorkspaceSaveCoordinator(host);

        string dest = fixture.Path("committed.pma");
        var committedEx = CreateCommittedException(dest, new IOException("cleanup locked"));
        var notifyEx = new InvalidOperationException("subscriber failed");

        host.CustomWriteSnapshot = (path, snap, token, release) =>
        {
            if (release) snap.SaveAndDispose(path, token);
            else snap.Save(path, token);
            throw committedEx;
        };
        host.OnNotifySaved = (_, _) => throw notifyEx;

        using var snapshot = coordinator.CaptureRecoverySnapshot(Token);
        var thrown = Assert.Throws<PmaSaveCommittedException>(() =>
            coordinator.SaveCaptured(dest, snapshot, Token, release: true));

        Assert.Same(committedEx, thrown);
        Assert.Equal(dest, host.AdoptedPath);
        Assert.Equal(1, host.NotifySavedCount);
        Assert.Same(notifyEx, thrown.Data["EditorSaveNotificationError"]);
        Assert.False(coordinator.TryGetSnapshotOrigin(snapshot, out _));
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("cancel-before-lock")]
    [InlineData("cancel-inside-lock")]
    [InlineData("close")]
    [InlineData("changed")]
    [InlineData("stage-failed")]
    public void SaveUpgradeCopy_FiveFaultMatrix_NeverAdoptsAndLeavesZeroStageFiles(string fault)
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));

        string sourcePath = fixture.Path("legacy-source.pma");
        byte[] originalBytes = [1, 2, 3, 4, 5, 6, 7, 8];
        File.WriteAllBytes(sourcePath, originalBytes);
        string sourceSha = Convert.ToHexStringLower(SHA256.HashData(originalBytes));

        var host = new RecordingSaveHost(session, fixture.Path("cache"))
        {
            NeedsUpgradeCopy = true,
            UpgradeSourcePath = sourcePath,
            PendingUpgradeSource = new PmaUpgradeSource(sourcePath, sourceSha)
        };
        var coordinator = new WorkspaceSaveCoordinator(host);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);

        string dest = fixture.Path("upgraded.pma");
        if (fault == "taken")
            File.WriteAllBytes(dest, [9, 9]);

        host.AfterStaging = stagePath =>
        {
            switch (fault)
            {
                case "cancel-before-lock":
                    cts.Cancel();
                    break;
                case "changed":
                    File.WriteAllBytes(sourcePath, [99, 98, 97]);
                    break;
                case "stage-failed":
                    throw CreateCommittedException(stagePath, new IOException("stage cleanup failed"));
            }
        };

        host.BeforeUpgradeMoveUnderLock = () =>
        {
            if (fault == "cancel-inside-lock")
                cts.Cancel();
            else if (fault == "close")
                host.DocumentId = Guid.NewGuid();
        };

        var error = Record.Exception(() => coordinator.Save(dest, cts.Token));
        Assert.NotNull(error);

        switch (fault)
        {
            case "taken":
                Assert.IsType<IOException>(error);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"), error.Message);
                break;
            case "cancel-before-lock":
            case "cancel-inside-lock":
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                break;
            case "close":
                Assert.IsType<InvalidOperationException>(error);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Project.StaleUpgrade"), error.Message);
                break;
            case "changed":
                Assert.IsType<IOException>(error);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Project.UpgradeSourceChanged"), error.Message);
                break;
            case "stage-failed":
                var ioErr = Assert.IsType<IOException>(error);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Project.UpgradeStageFailed"), ioErr.Message);
                Assert.IsType<PmaSaveCommittedException>(ioErr.InnerException);
                break;
        }

        Assert.Null(host.AdoptedPath);
        Assert.Equal(0, host.NotifySavedCount);
        Assert.True(host.NeedsUpgradeCopy);
        if (fault != "taken")
            Assert.False(File.Exists(dest));
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".*.pma"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradePublicationRejectsChangedStageOrNewlyOccupiedDestination(bool occupied)
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));
        var host = new RecordingSaveHost(session, fixture.Path("cache")) { NeedsUpgradeCopy = true };
        var coordinator = new WorkspaceSaveCoordinator(host);
        string destination = fixture.Path("new.pma");
        host.BeforeUpgradeMoveUnderLock = () =>
        {
            if (occupied)
                File.WriteAllText(destination, "winner");
            else
            {
                string stage = Assert.Single(Directory.GetFiles(fixture.DirectoryPath, ".*.pma"));
                byte[] data = File.ReadAllBytes(stage);
                data[0] ^= 1;
                File.WriteAllBytes(stage, data);
            }
        };

        var conflict = Assert.Throws<SaveConcurrencyException>(() => coordinator.Save(destination, Token));
        Assert.Equal(occupied ? SavePreflightOutcome.TargetUnexpectedlyCreated : SavePreflightOutcome.TargetModified,
            conflict.Outcome);
        if (occupied) Assert.Equal("winner", File.ReadAllText(destination));
        else Assert.False(File.Exists(destination));
        Assert.Null(host.AdoptedPath);
        Assert.True(host.NeedsUpgradeCopy);
        Assert.Equal(0, host.NotifySavedCount);
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".*.pma"));
    }

    [Fact]
    public void UpgradePublicationKeepsAnUncertainMoveLockedEvenIfDestinationBecomesFree()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));
        var host = new RecordingSaveHost(session, fixture.Path("cache")) { NeedsUpgradeCopy = true };
        var coordinator = new WorkspaceSaveCoordinator(host);
        string destination = fixture.Path("blocked.pma");
        // A directory is not an existing file. It makes the final no-overwrite move itself fail.
        host.BeforeUpgradeMoveUnderLock = () => Directory.CreateDirectory(destination);
        var error = Assert.Throws<SaveUncertainCommitException>(() => coordinator.Save(destination, Token));
        Assert.Equal(destination, error.TargetPath);
        Assert.True(error.UncertainState.IsAutomaticOverwriteBlocked);
        Assert.True(Directory.Exists(destination));
        Directory.Delete(destination);
        host.BeforeUpgradeMoveUnderLock = null;
        var retry = Assert.Throws<SaveConcurrencyException>(() => coordinator.Save(destination, Token));
        Assert.Equal(SavePreflightOutcome.BlockedByUncertainCommit, retry.Outcome);
        Assert.False(File.Exists(destination));
        Assert.True(host.NeedsUpgradeCopy);
        Assert.Null(host.AdoptedPath);
        Assert.Equal(0, host.NotifySavedCount);
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".*.pma"));

        string alternative = fixture.Path("alternate.pma");
        coordinator.Save(alternative, Token);
        Assert.Equal(alternative, host.AdoptedPath);
        Assert.Equal(1, host.NotifySavedCount);
    }

    [Fact]
    public void SaveUpgradeCopy_WhenStageCleanupFails_AttachesCleanupErrorWithoutSwallowingPrimaryException()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));

        string sourcePath = fixture.Path("legacy-cleanup.pma");
        byte[] originalBytes = [10, 20, 30, 40];
        File.WriteAllBytes(sourcePath, originalBytes);
        string sourceSha = Convert.ToHexStringLower(SHA256.HashData(originalBytes));

        var host = new RecordingSaveHost(session, fixture.Path("cache"))
        {
            NeedsUpgradeCopy = true,
            UpgradeSourcePath = sourcePath,
            PendingUpgradeSource = new PmaUpgradeSource(sourcePath, sourceSha)
        };
        var coordinator = new WorkspaceSaveCoordinator(host);

        string dest = fixture.Path("upgraded-cleanup.pma");
        FileStream? stageLock = null;
        string? capturedStagePath = null;
        host.AfterStaging = stagePath =>
        {
            capturedStagePath = stagePath;
            // Hold non-delete-shared handle on Windows so File.Delete(stage) throws IOException during unwind.
            stageLock = new FileStream(stagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            File.WriteAllBytes(sourcePath, [1, 1, 1]);
        };

        try
        {
            var error = Assert.Throws<IOException>(() => coordinator.Save(dest, Token));
            Assert.Equal(EditorLocalization.Text("Mda.Text.Project.UpgradeSourceChanged"), error.Message);
            Assert.NotNull(error.Data["UpgradeStageCleanupError"]);
            Assert.IsAssignableFrom<Exception>(error.Data["UpgradeStageCleanupError"]);
            Assert.Null(host.AdoptedPath);
            Assert.Equal(0, host.NotifySavedCount);
        }
        finally
        {
            stageLock?.Dispose();
            if (capturedStagePath is not null && File.Exists(capturedStagePath))
                File.Delete(capturedStagePath);
        }
    }

    [Fact]
    public void SaveUpgradeCopy_AdoptTrueVsSaveSnapshotAdoptFalse_FollowExactAdoptionContract()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));

        string sourcePath = fixture.Path("legacy-ok.pma");
        byte[] originalBytes = [7, 8, 9];
        File.WriteAllBytes(sourcePath, originalBytes);
        string sourceSha = Convert.ToHexStringLower(SHA256.HashData(originalBytes));

        var host = new RecordingSaveHost(session, fixture.Path("cache"))
        {
            NeedsUpgradeCopy = true,
            UpgradeSourcePath = sourcePath,
            PendingUpgradeSource = new PmaUpgradeSource(sourcePath, sourceSha)
        };
        var coordinator = new WorkspaceSaveCoordinator(host);

        // SaveSnapshot writes upgrade copy WITHOUT adopting or notifying.
        string snapshotCopy = fixture.Path("snapshot-copy.pma");
        coordinator.SaveSnapshot(snapshotCopy, Token);
        Assert.True(File.Exists(snapshotCopy));
        Assert.Null(host.AdoptedPath);
        Assert.Equal(0, host.NotifySavedCount);
        Assert.True(host.NeedsUpgradeCopy);

        // Save writes upgrade copy WITH adopting and notifying.
        string adoptedCopy = fixture.Path("adopted-copy.pma");
        coordinator.Save(adoptedCopy, Token);
        Assert.True(File.Exists(adoptedCopy));
        Assert.Equal(adoptedCopy, host.AdoptedPath);
        Assert.Equal(1, host.NotifySavedCount);
        Assert.False(host.NeedsUpgradeCopy);
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".*.pma"));
    }

    [Fact]
    public async Task ExportConvertedCopyAsync_RejectsSameExtensionAndExistingFile_AndPreservesDocumentIdentity()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));
        var host = new RecordingSaveHost(session, fixture.Path("cache"));
        var coordinator = new WorkspaceSaveCoordinator(host);
        var originalDocId = host.DocumentId;

        Assert.Equal(EditorProjectFormat.Classic, coordinator.ConversionFormat);

        // Rejects same extension (.pma when Modern -> Classic expects .pmc).
        await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.ExportConvertedCopyAsync(fixture.Path("same-format.pma"), Token));

        // Rejects already existing destination file (.pmc).
        string existing = fixture.Path("already-exists.pmc");
        File.WriteAllBytes(existing, [1, 2, 3]);
        var existsErr = await Assert.ThrowsAsync<IOException>(() =>
            coordinator.ExportConvertedCopyAsync(existing, Token));
        Assert.Equal(EditorLocalization.Text("Mda.Text.Project.ConversionNewFile"), existsErr.Message);

        Assert.Equal(originalDocId, host.DocumentId);
        Assert.Null(host.AdoptedPath);
        Assert.Equal(0, host.NotifySavedCount);
    }

    [Fact]
    public void SaveMethods_EnforceNoActivePluginTransactionBeforeWriting()
    {
        using var fixture = new TempDirFixture();
        using var session = CreateSession(fixture.Path("actor.pmx"));
        var host = new RecordingSaveHost(session, fixture.Path("cache"))
        {
            HasActivePluginTransaction = true
        };
        var coordinator = new WorkspaceSaveCoordinator(host);

        Assert.Throws<InvalidOperationException>(() => coordinator.Save(fixture.Path("a.pma"), Token));
        Assert.Throws<InvalidOperationException>(() => coordinator.SaveSnapshot(fixture.Path("b.pma"), Token));
        Assert.Throws<InvalidOperationException>(() => coordinator.CaptureRecoverySnapshot(Token));
        Assert.Equal(3, host.PluginGuardChecks);
    }

    private static PmaSaveCommittedException CreateCommittedException(string destinationPath, Exception cleanupException)
    {
        var ctor = typeof(PmaSaveCommittedException).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(string), typeof(Exception)],
            modifiers: null)!;
        return (PmaSaveCommittedException)ctor.Invoke([destinationPath, cleanupException]);
    }

    private sealed class RecordingSaveHost(SceneProjectSession session, string cacheDirectory) : IWorkspaceSaveHost
    {
        public EditorProjectFormat ProjectFormat { get; set; } = EditorProjectFormat.Modern;
        public SceneProjectSession? Session { get; set; } = session;
        public IReadOnlyList<SceneActorMotion> Motions => Session?.CaptureAuthoredContent().Motions ?? [];
        public PmaLoadOptions PackageLimits { get; } = new();
        public string PackageCacheDirectory { get; } = cacheDirectory;
        public string? UpgradeSourcePath { get; set; }
        public bool NeedsUpgradeCopy { get; set; }
        public bool AllowReplacingUpgradeCopy { get; set; }
        public bool HasPackagePoseDraftExtension { get; set; }
        public PmaUpgradeSource? PendingUpgradeSource { get; set; }
        public Guid DocumentId { get; set; } = Guid.NewGuid();
        public long EditVersion { get; set; } = 1;
        public bool HasActivePluginTransaction { get; set; }
        public int PluginGuardChecks { get; private set; }
        public string? AdoptedPath { get; private set; }
        public int NotifySavedCount { get; private set; }
        public Action<string, PmaSaveSnapshot, CancellationToken, bool>? CustomWriteSnapshot { get; set; }
        public Action<string>? AfterStaging { get; set; }
        public Action? BeforeUpgradeMoveUnderLock { get; set; }
        public Action<Guid, string>? OnNotifySaved { get; set; }

        public void ThrowIfDisposed() { }

        public void RequireNoActivePluginTransaction()
        {
            PluginGuardChecks++;
            if (HasActivePluginTransaction)
                throw new InvalidOperationException("Cannot mutate the workspace synchronously while an asynchronous plugin EditAsync transaction is in progress.");
        }

        public WorkspaceSnapshotOrigin CaptureSnapshotOriginUnderDirtyLock()
            => new(DocumentId, EditVersion, NeedsUpgradeCopy);

        public PmaUpgradeSource? ReadPendingUpgradeSourceUnderDirtyLock(WorkspaceSnapshotOrigin origin)
        {
            RequirePendingUpgrade(origin);
            return PendingUpgradeSource;
        }

        public (IReadOnlyList<SceneActorMotion> MissingHeaders, IReadOnlyList<string> Errors) InspectUncapturedMotions(
            IReadOnlyList<SceneActorMotion> actors,
            CancellationToken token) => ([], []);

        public IReadOnlyDictionary<Guid, SceneMotionAsset> CaptureTemporaryRecoveryMotionAssets(
            IReadOnlyList<SceneActorMotion> missingHeaderActors,
            CancellationToken token) => new Dictionary<Guid, SceneMotionAsset>();

        public EditorPoseDraftPackage CapturePoseDraftsForSave(IReadOnlyList<SceneActorMotion> actors)
            => EditorPoseDraftPackage.Empty;

        public void ApplyPluginStorageToSaveOptions(
            Dictionary<string, JsonElement> extensions,
            HashSet<string> removedExtensions,
            Dictionary<string, ReadOnlyMemory<byte>> resources,
            HashSet<string> removedResources) { }

        public PmaSaveSnapshot CaptureSnapshot(PmaSaveOptions options, CancellationToken token)
            => PmaProjectStore.CaptureSnapshot(Session!, options, token);

        public void SaveDirect(string destination, PmaSaveOptions options, CancellationToken token)
            => PmaProjectStore.Save(destination, Session!, options, token);

        public void WriteSnapshot(string path, PmaSaveSnapshot snapshot, CancellationToken token, bool release)
        {
            if (CustomWriteSnapshot is not null)
            {
                CustomWriteSnapshot(path, snapshot, token, release);
                return;
            }
            if (release) snapshot.SaveAndDispose(path, token);
            else snapshot.Save(path, token);
        }

        public Action StageUpgradeCopy(string stage, string destination, PmaSaveSnapshot snapshot, CancellationToken token, bool release)
        {
            var publish = snapshot.StageNewCopy(stage, destination, release, token);
            AfterStaging?.Invoke(stage);
            return publish;
        }

        public bool TryAdoptCommittedSaveUnderDirtyLock(WorkspaceSnapshotOrigin origin, string destination, out Guid savedDocId)
        {
            if (DocumentId != origin.DocumentId)
            {
                savedDocId = Guid.Empty;
                return false;
            }
            savedDocId = DocumentId;
            AdoptedPath = destination;
            NeedsUpgradeCopy = false;
            return true;
        }

        public void CommitUpgradeMoveUnderDirtyLock(
            WorkspaceSnapshotOrigin origin,
            string destination,
            bool adopt,
            CancellationToken token,
            Action moveStageToDestination)
        {
            BeforeUpgradeMoveUnderLock?.Invoke();
            token.ThrowIfCancellationRequested();
            RequirePendingUpgrade(origin);
            moveStageToDestination();
            if (adopt)
            {
                AdoptedPath = destination;
                NeedsUpgradeCopy = false;
            }
        }

        public void NotifySaved(Guid savedDocId, string destination)
        {
            NotifySavedCount++;
            OnNotifySaved?.Invoke(savedDocId, destination);
        }

        private void RequirePendingUpgrade(WorkspaceSnapshotOrigin origin)
        {
            if (origin.DocumentId != DocumentId || !NeedsUpgradeCopy)
                throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Project.StaleUpgrade"));
        }
    }

    private sealed class TempDirFixture : IDisposable
    {
        public string DirectoryPath { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mda-e3-savecoord-" + Guid.NewGuid().ToString("N"));
        public TempDirFixture() => Directory.CreateDirectory(DirectoryPath);
        public string Path(string name) => System.IO.Path.Combine(DirectoryPath, name);
        public void Dispose()
        {
            try { if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true); }
            catch { }
        }
    }

    private static SceneProjectSession CreateSession(string actorPath)
    {
        var model = EditorRecoveryPmaIntegrationTests.Model();
        File.WriteAllBytes(actorPath, PmxWriter.ToBytes(model));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, actorPath, _ => null, Token);
        var comp = new SceneCompositionEditor();
        var item = comp.Add("actor", actorPath, ModelRole.Character, asset.Source, nameFollowsSource: true);
        var vmd = new VmdMotion { ModelName = model.Name };
        var motionAsset = SceneMotionAsset.FromMotion(vmd, "motion.vmd");
        var actor = new SceneActorMotion(item.Id, model, motionAsset.Motion, Asset: motionAsset);
        var sceneMotion = SceneMotionAsset.FromMotion(new VmdMotion
        {
            CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
        }, "scene.vmd");
        return new SceneProjectSession(comp, new SceneLightingEditor(), [actor], new NoPhysics(), new ProjectSettings(), sceneMotion: sceneMotion);
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
    }
}
