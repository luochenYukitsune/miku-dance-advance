// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class SaveConcurrencyGuardTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "save-concurrency-guard-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public SaveConcurrencyGuardTests() => Directory.CreateDirectory(directory);

    [Fact]
    public void SaveTargetToken_CaptureMatchesIndependentSha256LengthAndUtcTimestamp()
    {
        string path = FilePath("capture.pma");
        byte[] payload = Encoding.UTF8.GetBytes("synthetic-pma-payload-v1");
        File.WriteAllBytes(path, payload);
        DateTime expectedWriteUtc = new(2026, 12, 17, 2, 15, 30, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, expectedWriteUtc);

        string expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        SaveTargetToken captured = SaveTargetToken.Capture(path, cancellationToken: Token);

        Assert.True(captured.Exists);
        Assert.Equal(Path.GetFullPath(path), captured.Path);
        Assert.Equal(payload.LongLength, captured.ExpectedLength);
        Assert.Equal(expectedSha256, captured.ExpectedSha256);
        Assert.Equal(expectedWriteUtc, captured.ExpectedWriteUtc);

        SaveTargetToken missing = SaveTargetToken.Capture(FilePath("does-not-exist.pma"), cancellationToken: Token);
        Assert.False(missing.Exists);
        Assert.Null(missing.ExpectedLength);
        Assert.Null(missing.ExpectedSha256);
        Assert.Null(missing.ExpectedWriteUtc);
    }

    [Fact]
    public void SaveTargetToken_ValidatesInvariantsAndNormalizesHexAndUtc()
    {
        string path = FilePath("invariants.pma");
        string upperHash = new string('A', 64);
        DateTime localTime = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Local);

        var valid = new SaveTargetToken(path, 12, upperHash, localTime);
        Assert.True(valid.Exists);
        Assert.Equal(new string('a', 64), valid.ExpectedSha256);
        Assert.Equal(DateTimeKind.Utc, valid.ExpectedWriteUtc!.Value.Kind);
        Assert.Equal(localTime.ToUniversalTime(), valid.ExpectedWriteUtc!.Value);

        Assert.Throws<ArgumentException>(() => new SaveTargetToken("   ", null, null, null));
        Assert.Throws<ArgumentException>(() => new SaveTargetToken(path, 12, null, null));
        Assert.Throws<ArgumentException>(() => new SaveTargetToken(path, null, new string('0', 64), DateTime.UtcNow));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaveTargetToken(path, -1, new string('0', 64), DateTime.UtcNow));
        Assert.Throws<ArgumentException>(() => new SaveTargetToken(path, 1, "not-a-sha256", DateTime.UtcNow));
        Assert.Throws<ArgumentException>(() => new SaveTargetToken(path, 1, new string('g', 64), DateTime.UtcNow));
        Assert.Throws<ArgumentException>(() => new SaveTargetToken(path, 1, new string('0', 64), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void SaveAsThenSaveAgain_RefreshesTokenAndAllowsSubsequentSaves()
    {
        string pathA = FilePath("project-a.pma");
        string pathB = FilePath("project-b.pma");
        var guard = new SaveConcurrencyGuard();

        SaveCommitResult first = guard.ExecuteGuardedSave(pathA, SaveOperationKind.SaveAs, ctx =>
        {
            Publish(ctx, "version-1", Token);
        }, cancellationToken: Token);

        Assert.Null(first.PreviousToken);
        Assert.Equal(first.CommittedToken, guard.CurrentToken);
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);

        SaveCommitResult second = guard.ExecuteGuardedSave(pathA, SaveOperationKind.Save, ctx =>
        {
            Publish(ctx, "version-2-updated", Token);
        }, cancellationToken: Token);

        Assert.Equal(first.CommittedToken, second.PreviousToken);
        Assert.NotEqual(first.CommittedToken.ExpectedSha256, second.CommittedToken.ExpectedSha256);
        Assert.Equal(second.CommittedToken, guard.CurrentToken);
        Assert.Equal("version-2-updated", File.ReadAllText(pathA));

        SaveCommitResult saveAsB = guard.ExecuteGuardedSave(pathB, SaveOperationKind.SaveAs, ctx =>
        {
            Publish(ctx, "branch-b-v1", Token);
        }, cancellationToken: Token);

        Assert.Equal(Path.GetFullPath(pathB), saveAsB.CommittedToken.Path);

        SaveCommitResult saveBAgain = guard.ExecuteGuardedSave(pathB, SaveOperationKind.Save, ctx =>
        {
            Publish(ctx, "branch-b-v2", Token);
        }, cancellationToken: Token);

        Assert.Equal("branch-b-v2", File.ReadAllText(pathB));
        Assert.Equal("version-2-updated", File.ReadAllText(pathA));
        Assert.Equal(saveBAgain.CommittedToken, guard.CurrentToken);

        // Saving back to pathA without an explicit expected token must not silently overwrite pathA.
        var stalePathError = Assert.Throws<SaveConcurrencyException>(() =>
            guard.ExecuteGuardedSave(pathA, SaveOperationKind.Save, _ => File.WriteAllText(pathA, "accidental"), cancellationToken: Token));
        Assert.Equal(SavePreflightOutcome.TargetUnexpectedlyCreated, stalePathError.Outcome);
        Assert.Equal("version-2-updated", File.ReadAllText(pathA));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExternalConcurrentWrite_RejectsStaleSaveWithoutOverwritingNewerVersion(bool sameLengthAndTimestamp)
    {
        string path = FilePath($"concurrent-{(sameLengthAndTimestamp ? "same-len" : "diff-len")}.pma");
        byte[] v1 = Encoding.UTF8.GetBytes("PAYLOAD-VERSION-0001");
        byte[] v2 = sameLengthAndTimestamp
            ? Encoding.UTF8.GetBytes("PAYLOAD-VERSION-0002")
            : Encoding.UTF8.GetBytes("PAYLOAD-VERSION-0002-EXTENDED-BY-OTHER-WRITER");

        DateTime fixedUtc = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);
        File.WriteAllBytes(path, v1);
        File.SetLastWriteTimeUtc(path, fixedUtc);

        var guard = new SaveConcurrencyGuard();
        SaveTargetToken trackedV1 = guard.TrackLoadedTarget(path, Token);

        // Simulate another process or session saving a newer version first.
        File.WriteAllBytes(path, v2);
        if (sameLengthAndTimestamp) File.SetLastWriteTimeUtc(path, fixedUtc);

        bool publishInvoked = false;
        var error = Assert.Throws<SaveConcurrencyException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
            {
                publishInvoked = true;
                ctx.MarkEnteringPublish(Token);
                File.WriteAllText(ctx.DestinationPath, "STALE-OVERWRITE");
            }, cancellationToken: Token));

        Assert.False(publishInvoked);
        Assert.Equal(SavePreflightOutcome.TargetModified, error.Outcome);
        Assert.Equal(trackedV1, error.PreflightResult.ExpectedToken);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(v2)), error.PreflightResult.ObservedToken!.ExpectedSha256);
        Assert.Equal(v2, File.ReadAllBytes(path));
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
    }

    [Fact]
    public void ExternalWriteDuringStaging_CaughtAtMarkEnteringPublishWithoutEnteringUncertainState()
    {
        string path = FilePath("staging-race.pma");
        byte[] v1 = Encoding.UTF8.GetBytes("staged-v1");
        byte[] externalV2 = Encoding.UTF8.GetBytes("external-newer-v2");
        File.WriteAllBytes(path, v1);

        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(path, Token);

        var error = Assert.Throws<SaveConcurrencyException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
            {
                // External save lands after BeginSave preflight passed, but before atomic File.Move.
                File.WriteAllBytes(path, externalV2);
                ctx.MarkEnteringPublish(Token);
                File.WriteAllText(ctx.DestinationPath, "must-never-run");
            }, cancellationToken: Token));

        Assert.Equal(SavePreflightOutcome.TargetModified, error.Outcome);
        Assert.Equal(externalV2, File.ReadAllBytes(path));
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
        Assert.False(guard.IsSaveInProgress);
    }

    [Fact]
    public void ExternalCreationOrDeletion_RejectedBeforePublish()
    {
        string newPath = FilePath("expected-new.pma");
        var guard = new SaveConcurrencyGuard();

        File.WriteAllText(newPath, "created-concurrently");
        SavePreflightResult createdCheck = guard.Preflight(newPath, SaveOperationKind.SaveAs, cancellationToken: Token);
        Assert.False(createdCheck.IsAllowed);
        Assert.Equal(SavePreflightOutcome.TargetUnexpectedlyCreated, createdCheck.Outcome);

        string existingPath = FilePath("expected-existing.pma");
        File.WriteAllText(existingPath, "original");
        guard.TrackLoadedTarget(existingPath, Token);
        File.Delete(existingPath);

        SavePreflightResult deletedCheck = guard.Preflight(existingPath, SaveOperationKind.Save, cancellationToken: Token);
        Assert.False(deletedCheck.IsAllowed);
        Assert.Equal(SavePreflightOutcome.TargetDeleted, deletedCheck.Outcome);
    }

    [Fact]
    public void TimestampOnlyDrift_AllowedByDefaultAndRejectedWhenStrictTimestampEnabled()
    {
        string path = FilePath("timestamp-drift.pma");
        File.WriteAllText(path, "identical-content");
        DateTime t1 = new(2026, 12, 17, 4, 0, 0, DateTimeKind.Utc);
        DateTime t2 = t1.AddMinutes(5);
        File.SetLastWriteTimeUtc(path, t1);

        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(path, Token);
        File.SetLastWriteTimeUtc(path, t2);

        SavePreflightResult relaxed = guard.Preflight(path, SaveOperationKind.Save, cancellationToken: Token);
        Assert.True(relaxed.IsAllowed);
        Assert.True(relaxed.TimestampChanged);

        SavePreflightResult strict = guard.Preflight(path, SaveOperationKind.Save,
            options: new SavePreflightOptions { RequireExactWriteTimestamp = true }, cancellationToken: Token);
        Assert.False(strict.IsAllowed);
        Assert.Equal(SavePreflightOutcome.TargetTimestampMismatch, strict.Outcome);
        Assert.True(strict.TimestampChanged);
    }

    [Fact]
    public void UncertainCommit_BlocksSubsequentSaveAutoSaveAndSamePathSaveAs_AllowsSaveAsToNewPath()
    {
        string originalPath = FilePath("uncertain-origin.pma");
        string safeCopyPath = FilePath("uncertain-copy.pma");
        byte[] v1 = Encoding.UTF8.GetBytes("original-v1");
        byte[] laterWriterBytes = Encoding.UTF8.GetBytes("later-successful-version-v2");
        File.WriteAllBytes(originalPath, v1);

        DateTime fixedNow = new(2026, 12, 17, 5, 30, 0, DateTimeKind.Utc);
        var guard = new SaveConcurrencyGuard(utcNow: () => fixedNow);
        SaveTargetToken tokenV1 = guard.TrackLoadedTarget(originalPath, Token);

        var uncertainError = Assert.Throws<SaveUncertainCommitException>(() =>
            guard.ExecuteGuardedSave(originalPath, SaveOperationKind.Save, ctx =>
            {
                Publish(ctx, "published", Token);
                // A later writer wins before the callback reports an ambiguous failure.
                File.WriteAllBytes(originalPath, laterWriterBytes);
                throw new IOException("Simulated slow-disk publish timeout.");
            }, cancellationToken: Token));

        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
        Assert.True(guard.UncertainState.IsAutomaticOverwriteBlocked);
        Assert.True(guard.UncertainState.BlocksPath(originalPath));
        Assert.Equal(fixedNow, guard.UncertainState.RecordedUtc);
        Assert.Equal(tokenV1, guard.UncertainState.PrePublishToken);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(laterWriterBytes)),
            guard.UncertainState.ObservedToken!.ExpectedSha256);
        Assert.Equal(guard.UncertainState, uncertainError.UncertainState);
        Assert.IsType<IOException>(uncertainError.InnerException);

        // Ordinary Save, AutoSave (to same or different path), and SaveAs to the same uncertain path are all blocked.
        foreach (var (target, kind) in new[]
        {
            (originalPath, SaveOperationKind.Save),
            (originalPath, SaveOperationKind.AutoSave),
            (safeCopyPath, SaveOperationKind.AutoSave),
            (originalPath, SaveOperationKind.SaveAs),
            (safeCopyPath, SaveOperationKind.Save),
        })
        {
            bool executed = false;
            var blocked = Assert.Throws<SaveConcurrencyException>(() =>
                guard.ExecuteGuardedSave(target, kind, _ => executed = true, cancellationToken: Token));
            Assert.False(executed);
            Assert.Equal(SavePreflightOutcome.BlockedByUncertainCommit, blocked.Outcome);
            Assert.Equal(guard.UncertainState, blocked.PreflightResult.BlockingUncertainState);
        }

        // Original file must remain untouched.
        Assert.Equal(laterWriterBytes, File.ReadAllBytes(originalPath));

        // Explicit Save As to a distinct path is allowed and cleanly transitions the guard away from the locked target.
        SaveCommitResult rescued = guard.ExecuteGuardedSave(safeCopyPath, SaveOperationKind.SaveAs, ctx =>
        {
            Publish(ctx, "rescued-copy-v3", Token);
        }, cancellationToken: Token);

        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
        Assert.Equal(Path.GetFullPath(safeCopyPath), rescued.CommittedToken.Path);
        Assert.Equal(laterWriterBytes, File.ReadAllBytes(originalPath));
        Assert.Equal("rescued-copy-v3", File.ReadAllText(safeCopyPath));
    }

    [Fact]
    public void UncertainCommit_ManualReviewRequiresFreshMatchingDiskTokenBeforeUnlocking()
    {
        string path = FilePath("manual-review.pma");
        File.WriteAllText(path, "v1");

        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(path, Token);
        guard.RecordUncertainCommit(path, "Interrupted host publish.", cancellationToken: Token);

        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);

        // Reject review tokens referring to a different path.
        SaveTargetToken otherToken = SaveTargetToken.ForNewFile(FilePath("other.pma"));
        Assert.Throws<ArgumentException>(() =>
            guard.ResolveUncertainStateByManualReview(otherToken, "wrong path", cancellationToken: Token));

        // Capture token during manual inspection, then simulate another concurrent write before confirmation.
        SaveTargetToken staleReviewToken = SaveTargetToken.Capture(path, cancellationToken: Token);
        File.WriteAllText(path, "v2-written-during-review");

        var raceError = Assert.Throws<SaveConcurrencyException>(() =>
            guard.ResolveUncertainStateByManualReview(staleReviewToken, "reviewed v1", cancellationToken: Token));
        Assert.Equal(SavePreflightOutcome.TargetModified, raceError.Outcome);
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);

        // Re-inspect current disk state and confirm: lock clears and next save succeeds.
        SaveTargetToken freshReviewToken = SaveTargetToken.Capture(path, cancellationToken: Token);
        SaveTargetToken adopted = guard.ResolveUncertainStateByManualReview(freshReviewToken, "confirmed v2", cancellationToken: Token);

        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
        Assert.Equal(freshReviewToken.ExpectedSha256, adopted.ExpectedSha256);

        guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
        {
            Publish(ctx, "v3-after-review", Token);
        }, cancellationToken: Token);

        Assert.Equal("v3-after-review", File.ReadAllText(path));
    }

    [Fact]
    public void PrePublishFailure_DoesNotLockGuardAsUncertain()
    {
        string path = FilePath("prepublish-fail.pma");
        File.WriteAllText(path, "v1");
        var guard = new SaveConcurrencyGuard();
        SaveTargetToken initial = guard.TrackLoadedTarget(path, Token);

        var ioFailure = Assert.Throws<IOException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, _ =>
                throw new IOException("Staging failed before entering publish."), cancellationToken: Token));

        Assert.IsNotType<SaveUncertainCommitException>(ioFailure);
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
        Assert.Equal(initial, guard.CurrentToken);
        Assert.False(guard.IsSaveInProgress);

        guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
        {
            Publish(ctx, "v2-clean", Token);
        }, cancellationToken: Token);

        Assert.Equal("v2-clean", File.ReadAllText(path));
    }

    [Fact]
    public void CommittedWithCleanupFailure_RefreshesTokenWhenVerifiableAndEscalatesWhenMissing()
    {
        string path = FilePath("cleanup-failure.pma");
        File.WriteAllText(path, "v1");
        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(path, Token);

        using (var lease = guard.BeginSave(path, SaveOperationKind.Save, cancellationToken: Token))
        {
            byte[] bytes = Encoding.UTF8.GetBytes("v2-committed");
            var evidence = new SaveTargetToken(path, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTime.UtcNow);
            File.WriteAllBytes(path, bytes);
            UncertainSaveState state = lease.RecordCommittedWithCleanupFailure(new IOException("temp delete failed"), Token, evidence);
            Assert.Equal(UncertainSaveStatus.Clean, state.Status);
        }

        // Because the token refreshed to v2, the next save proceeds cleanly without false conflict.
        guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
        {
            Publish(ctx, "v3-after-cleanup-warning", Token);
        }, cancellationToken: Token);
        Assert.Equal("v3-after-cleanup-warning", File.ReadAllText(path));

        // If the committed destination is unexpectedly absent during cleanup-failure verification, escalate to UncertainCommit.
        using (var lease = guard.BeginSave(path, SaveOperationKind.Save, cancellationToken: Token))
        {
            File.Delete(path);
            UncertainSaveState escalated = lease.RecordCommittedWithCleanupFailure(new IOException("temp delete failed"), Token);
            Assert.Equal(UncertainSaveStatus.UncertainCommit, escalated.Status);
        }
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
    }

    [Fact]
    public void InProcessConcurrentSave_RejectsOverlappingSaveAndReleasesLeaseOnDispose()
    {
        string path = FilePath("in-process-overlap.pma");
        File.WriteAllText(path, "v1");
        var guard = new SaveConcurrencyGuard();
        SaveTargetToken v1 = guard.TrackLoadedTarget(path, Token);

        using (var lease = guard.BeginSave(path, SaveOperationKind.Save, cancellationToken: Token))
        {
            Assert.True(guard.IsSaveInProgress);

            SavePreflightResult overlapPreflight = guard.Preflight(path, SaveOperationKind.Save, cancellationToken: Token);
            Assert.False(overlapPreflight.IsAllowed);
            Assert.Equal(SavePreflightOutcome.SaveAlreadyInProgress, overlapPreflight.Outcome);

            var overlapError = Assert.Throws<SaveConcurrencyException>(() =>
                guard.BeginSave(path, SaveOperationKind.Save, cancellationToken: Token));
            Assert.Equal(SavePreflightOutcome.SaveAlreadyInProgress, overlapError.Outcome);
        }

        Assert.False(guard.IsSaveInProgress);
        Assert.Equal(v1, guard.CurrentToken);
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
    }

    [Fact]
    public void CustomHashReader_IsUsedAndMalformedDigestIsRejected()
    {
        string path = FilePath("custom-hasher.pma");
        File.WriteAllText(path, "custom-hash-bytes");
        string expectedDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        int calls = 0;

        var guard = new SaveConcurrencyGuard(hashReader: (fullPath, _) =>
        {
            Interlocked.Increment(ref calls);
            return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fullPath)));
        });

        SaveTargetToken tracked = guard.TrackLoadedTarget(path, Token);
        Assert.Equal(expectedDigest, tracked.ExpectedSha256);
        Assert.Equal(1, calls);

        Assert.Throws<InvalidDataException>(() =>
            SaveTargetToken.Capture(path, hashReader: (_, _) => "invalid-short-hash", cancellationToken: Token));
    }

    [Fact]
    public void ResolveUncertainStateByManualReview_RejectsToctouWhenConcurrentSaveAsEntersNewUncertainCommit()
    {
        string pathA = FilePath("toctou-a.pma");
        string pathB = FilePath("toctou-b.pma");
        File.WriteAllText(pathA, "doc-a-v1");

        bool injected = false;
        SaveConcurrencyGuard? guard = null;
        guard = new SaveConcurrencyGuard(hashReader: (fullPath, ct) =>
        {
            if (!injected && PathsEqual(fullPath, Path.GetFullPath(pathA)) &&
                guard!.UncertainState.Status == UncertainSaveStatus.UncertainCommit)
            {
                injected = true;
                Assert.Throws<SaveUncertainCommitException>(() =>
                    guard.ExecuteGuardedSave(pathB, SaveOperationKind.SaveAs, ctx =>
                    {
                        Publish(ctx, "published-b", ct);
                        throw new IOException("Simulated ambiguous SaveAs failure on pathB.");
                    }, cancellationToken: ct));
            }
            return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fullPath)));
        });

        guard.TrackLoadedTarget(pathA, Token);
        guard.RecordUncertainCommit(pathA, "Initial uncertain commit on pathA.", cancellationToken: Token);
        SaveTargetToken reviewedTokenA = SaveTargetToken.Capture(pathA, cancellationToken: Token);

        Assert.Throws<InvalidOperationException>(() =>
            guard.ResolveUncertainStateByManualReview(reviewedTokenA, "reviewed pathA", cancellationToken: Token));

        Assert.True(injected);
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
        Assert.True(guard.UncertainState.BlocksPath(pathB));
        Assert.False(guard.UncertainState.BlocksPath(pathA));
        Assert.False(guard.IsSaveInProgress);
    }

    [Theory]
    [InlineData("save-as-success")]
    [InlineData("reset")]
    [InlineData("same-path-aba")]
    public void ResolveUncertainStateByManualReview_RejectsToctouWhenStateChangesDuringHashing(string mutationMode)
    {
        string pathA = FilePath($"toctou-{mutationMode}-a.pma");
        string pathB = FilePath($"toctou-{mutationMode}-b.pma");
        File.WriteAllText(pathA, "doc-a-v1");

        bool injected = false;
        SaveTargetToken? committedTokenB = null;
        SaveConcurrencyGuard? guard = null;
        guard = new SaveConcurrencyGuard(hashReader: (fullPath, ct) =>
        {
            if (!injected && PathsEqual(fullPath, Path.GetFullPath(pathA)) &&
                guard!.UncertainState.Status == UncertainSaveStatus.UncertainCommit)
            {
                injected = true;
                switch (mutationMode)
                {
                    case "save-as-success":
                        committedTokenB = guard.ExecuteGuardedSave(pathB, SaveOperationKind.SaveAs, ctx =>
                        {
                            Publish(ctx, "doc-b-committed", ct);
                        }, cancellationToken: ct).CommittedToken;
                        break;
                    case "reset":
                        guard.Reset();
                        break;
                    case "same-path-aba":
                        guard.RecordUncertainCommit(pathA, "Newer uncertain commit on same path.", cancellationToken: ct);
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected mutation mode: {mutationMode}");
                }
            }
            return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fullPath)));
        });

        guard.TrackLoadedTarget(pathA, Token);
        guard.RecordUncertainCommit(pathA, "Initial uncertain commit on pathA.", cancellationToken: Token);
        SaveTargetToken reviewedTokenA = SaveTargetToken.Capture(pathA, cancellationToken: Token);

        Assert.Throws<InvalidOperationException>(() =>
            guard.ResolveUncertainStateByManualReview(reviewedTokenA, "reviewed pathA", cancellationToken: Token));

        Assert.True(injected);
        switch (mutationMode)
        {
            case "save-as-success":
                Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
                Assert.Equal(committedTokenB, guard.CurrentToken);
                break;
            case "reset":
                Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
                Assert.Null(guard.CurrentToken);
                break;
            case "same-path-aba":
                Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
                Assert.Equal("Newer uncertain commit on same path.", guard.UncertainState.Reason);
                Assert.True(guard.UncertainState.BlocksPath(pathA));
                break;
        }
    }

    [Fact]
    public void ExecuteGuardedSave_CatchesPmaSaveCommittedException_RefreshesWhenVerifiableAndEscalatesWhenMissing()
    {
        string path = FilePath("pma-committed-cleanup.pma");
        File.WriteAllText(path, "v1");
        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(path, Token);

        // Case 1: Publish succeeded and committed file is verifiable, but post-commit cleanup threw PmaSaveCommittedException.
        var verifiableError = Assert.Throws<PmaSaveCommittedException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
            {
                Publish(ctx, "v2-committed-on-disk", Token);
                throw CreatePmaSaveCommittedException(ctx.DestinationPath, new IOException("temp directory delete failed"));
            }, cancellationToken: Token));

        Assert.Equal(Path.GetFullPath(path), verifiableError.DestinationPath);
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
        Assert.False(guard.IsSaveInProgress);
        Assert.NotNull(guard.CurrentToken);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
            guard.CurrentToken!.ExpectedSha256);

        // Subsequent save succeeds cleanly using the refreshed token.
        guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
        {
            Publish(ctx, "v3-clean-followup", Token);
        }, cancellationToken: Token);
        Assert.Equal("v3-clean-followup", File.ReadAllText(path));

        // Case 2: PmaSaveCommittedException thrown when the destination file cannot be verified -> escalate to UncertainCommit.
        var missingError = Assert.Throws<SaveUncertainCommitException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, ctx =>
            {
                Publish(ctx, "v4", Token);
                File.Delete(ctx.DestinationPath);
                throw CreatePmaSaveCommittedException(ctx.DestinationPath, new IOException("cleanup failed after missing destination"));
            }, cancellationToken: Token));

        var warning = Assert.IsType<PmaSaveCommittedException>(missingError.InnerException);
        Assert.Equal(Path.GetFullPath(path), warning.DestinationPath);
        Assert.Equal(guard.UncertainState, missingError.UncertainState);
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
        Assert.True(guard.UncertainState.BlocksPath(path));
        Assert.False(guard.IsSaveInProgress);
    }

    [Fact]
    public void CustomHashReader_ToleratesConcurrentFileDeletionAsForNewFileAndTargetDeleted()
    {
        string path = FilePath("concurrent-delete.pma");
        File.WriteAllText(path, "before-delete");
        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(path, Token);

        SaveTargetToken directCapture = SaveTargetToken.Capture(path, hashReader: (fullPath, _) =>
        {
            File.Delete(fullPath);
            throw new FileNotFoundException("Deleted concurrently during custom hash read.", fullPath);
        }, cancellationToken: Token);

        Assert.False(directCapture.Exists);
        Assert.Null(directCapture.ExpectedLength);
        Assert.Null(directCapture.ExpectedSha256);
        Assert.Null(directCapture.ExpectedWriteUtc);

        File.WriteAllText(path, "recreated-for-preflight");
        var customGuard = new SaveConcurrencyGuard(hashReader: (fullPath, _) =>
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
            throw new FileNotFoundException("Deleted concurrently during preflight hash.", fullPath);
        });
        customGuard.TrackToken(SaveTargetToken.Capture(path, cancellationToken: Token));

        SavePreflightResult preflight = customGuard.Preflight(path, SaveOperationKind.Save, cancellationToken: Token);
        Assert.False(preflight.IsAllowed);
        Assert.Equal(SavePreflightOutcome.TargetDeleted, preflight.Outcome);
    }

    [Fact]
    public void UndefinedSaveOperationKind_IsRejectedFailClosedAcrossPublicEntryPoints()
    {
        string pathA = FilePath("invalid-kind-a.pma");
        string pathB = FilePath("invalid-kind-b.pma");
        File.WriteAllText(pathA, "v1");
        var guard = new SaveConcurrencyGuard();
        guard.TrackLoadedTarget(pathA, Token);
        var invalidKind = (SaveOperationKind)99;

        Assert.Throws<ArgumentOutOfRangeException>(() => guard.Preflight(pathA, invalidKind, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => guard.BeginSave(pathA, invalidKind, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            guard.ExecuteGuardedSave(pathA, invalidKind, _ => { }, cancellationToken: Token));

        // Even while in UncertainCommit targeting a distinct path, undefined operation kinds must fail closed.
        guard.RecordUncertainCommit(pathA, "Locked for invalid-kind test.", cancellationToken: Token);
        Assert.Throws<ArgumentOutOfRangeException>(() => guard.Preflight(pathB, invalidKind, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => guard.BeginSave(pathB, invalidKind, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            guard.ExecuteGuardedSave(pathB, invalidKind, _ => { }, cancellationToken: Token));
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
    }

    [Fact]
    public async Task ConcurrentBeginSaveThreads_AllowExactlyOneActiveLease_AndPreCanceledTokenAbortsCleanly()
    {
        string path = FilePath("multithread-lease.pma");
        File.WriteAllText(path, "v1");
        var guard = new SaveConcurrencyGuard();
        SaveTargetToken baseline = guard.TrackLoadedTarget(path, Token);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => SaveTargetToken.Capture(path, cancellationToken: cts.Token));
        Assert.Throws<OperationCanceledException>(() => guard.Preflight(path, SaveOperationKind.Save, cancellationToken: cts.Token));
        Assert.Throws<OperationCanceledException>(() => guard.BeginSave(path, SaveOperationKind.Save, cancellationToken: cts.Token));
        Assert.False(guard.IsSaveInProgress);

        using var startGate = new ManualResetEventSlim(false);
        using var winnerHolding = new ManualResetEventSlim(false);
        using var releaseWinner = new ManualResetEventSlim(false);
        int acquiredCount = 0;
        int rejectedCount = 0;

        Task RunContender() => Task.Run(() =>
        {
            startGate.Wait(Token);
            try
            {
                using var lease = guard.BeginSave(path, SaveOperationKind.Save, cancellationToken: Token);
                Interlocked.Increment(ref acquiredCount);
                winnerHolding.Set();
                releaseWinner.Wait(Token);
            }
            catch (SaveConcurrencyException ex) when (ex.Outcome == SavePreflightOutcome.SaveAlreadyInProgress)
            {
                Interlocked.Increment(ref rejectedCount);
            }
        }, Token);

        Task t1 = RunContender();
        Task t2 = RunContender();
        startGate.Set();
        Assert.True(winnerHolding.Wait(TimeSpan.FromSeconds(10), Token));
        // Ensure the loser has also run against the active lease before releasing the winner.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref rejectedCount) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(5, Token);
        releaseWinner.Set();
        await Task.WhenAll(t1, t2);

        Assert.Equal(1, acquiredCount);
        Assert.Equal(1, rejectedCount);
        Assert.False(guard.IsSaveInProgress);
        Assert.Equal(baseline, guard.CurrentToken);
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static PmaSaveCommittedException CreatePmaSaveCommittedException(string destinationPath, Exception cleanupException)
    {
        object? instance = Activator.CreateInstance(
            typeof(PmaSaveCommittedException),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [destinationPath, cleanupException],
            culture: null);
        return Assert.IsType<PmaSaveCommittedException>(instance);
    }

    [Fact]
    public void PostCommitMissingDestination_EscalatesToUncertainCommit()
    {
        string path = FilePath("missing-after-publish.pma");
        var guard = new SaveConcurrencyGuard();

        var error = Assert.Throws<SaveUncertainCommitException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.SaveAs, ctx =>
            {
                Publish(ctx, "published", Token);
                File.Delete(ctx.DestinationPath);
            }, cancellationToken: Token));

        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
        Assert.Equal(UncertainSaveStatus.UncertainCommit, error.UncertainState.Status);
        Assert.True(guard.UncertainState.BlocksPath(path));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void LaterWriterCannotBecomeTheVerifiedCommitOrBeOverwrittenByAutoSave(bool staged, bool cleanupFails)
    {
        string path = FilePath("later.pma");
        File.WriteAllText(path, "O");
        var guard = new SaveConcurrencyGuard();
        var baseline = guard.TrackLoadedTarget(path, Token);
        var failure = Record.Exception(() => guard.ExecuteGuardedSave(path, SaveOperationKind.Save, context =>
        {
            if (staged) Publish(context, "A", Token);
            else
            {
                // Bypass the guard deliberately. A callback cannot make this a verified commit.
                File.WriteAllText(path, "A");
            }
            File.WriteAllText(path + ".other", "B");
            File.Move(path + ".other", path, overwrite: true);
            if (cleanupFails)
                throw CreatePmaSaveCommittedException(path, new IOException("cleanup"));
        }, cancellationToken: Token));

        var uncertain = Assert.IsType<SaveUncertainCommitException>(failure);
        if (cleanupFails) Assert.IsType<PmaSaveCommittedException>(uncertain.InnerException);
        Assert.Equal(guard.UncertainState, uncertain.UncertainState);
        Assert.Equal(baseline, guard.CurrentToken);
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
        Assert.Equal(SavePreflightOutcome.BlockedByUncertainCommit, Assert.Throws<SaveConcurrencyException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.AutoSave, c => Publish(c, "C", Token), cancellationToken: Token)).Outcome);
        Assert.Equal("B", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(SaveOperationKind.Save)]
    [InlineData(SaveOperationKind.SaveAs)]
    [InlineData(SaveOperationKind.AutoSave)]
    public void BareMarkRejectsBeforeHandoffAndAllowsGuardedRetry(SaveOperationKind kind)
    {
        string path = FilePath("legacy.pma");
        File.WriteAllText(path, "O");
        var guard = new SaveConcurrencyGuard();
        var baseline = guard.TrackLoadedTarget(path, Token);
        var error = Assert.Throws<SaveConcurrencyException>(() => guard.ExecuteGuardedSave(path, kind, context =>
        {
            try { context.MarkEnteringPublish(Token); }
            finally { Assert.False(context.HasEnteredPublish); }
            File.WriteAllText(path, "A");
        }, cancellationToken: Token));
        Assert.Equal(SavePreflightOutcome.UnprotectedPublication, error.Outcome);
        Assert.Equal("O", File.ReadAllText(path));
        Assert.Equal(baseline, guard.CurrentToken);
        Assert.Equal(UncertainSaveStatus.Clean, guard.UncertainState.Status);
        Assert.False(guard.IsSaveInProgress);
        guard.ExecuteGuardedSave(path, kind, c => Publish(c, "retry", Token), cancellationToken: Token);
        Assert.Equal("retry", File.ReadAllText(path));
    }

    [Fact]
    public void CleanupWarningForAnotherDestinationCannotConfirmThisPublication()
    {
        string path = FilePath("package.pma");
        File.WriteAllText(path, "O");
        var guard = new SaveConcurrencyGuard();
        var baseline = guard.TrackLoadedTarget(path, Token);
        var warning = CreatePmaSaveCommittedException(FilePath("unrelated.pma"), new IOException("cleanup"));
        var error = Assert.Throws<SaveUncertainCommitException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, context =>
            {
                Publish(context, "A", Token);
                throw warning;
            }, cancellationToken: Token));
        Assert.Same(warning, error.InnerException);
        Assert.Equal("A", File.ReadAllText(path));
        Assert.Equal(baseline, guard.CurrentToken);
        Assert.Equal(SavePreflightOutcome.BlockedByUncertainCommit,
            guard.Preflight(path, SaveOperationKind.AutoSave, cancellationToken: Token).Outcome);
    }

    [Fact]
    public void ExistingDestinationAloneCannotProveAnUnpublishedSave()
    {
        string path = FilePath("no-publication.pma");
        File.WriteAllText(path, "O");
        var guard = new SaveConcurrencyGuard();
        var baseline = guard.TrackLoadedTarget(path, Token);
        Assert.Throws<SaveUncertainCommitException>(() =>
            guard.ExecuteGuardedSave(path, SaveOperationKind.Save, _ => { }, cancellationToken: Token));
        Assert.Equal("O", File.ReadAllText(path));
        Assert.Equal(baseline, guard.CurrentToken);
        Assert.Equal(UncertainSaveStatus.UncertainCommit, guard.UncertainState.Status);
    }

    [Fact]
    public void TwoGuardsRecheckUnderPublicationLockBeforeReplacingTheSameTarget()
    {
        string path = FilePath("two.pma");
        File.WriteAllText(path, "O");
        var first = new SaveConcurrencyGuard();
        var second = new SaveConcurrencyGuard();
        first.TrackLoadedTarget(path, Token);
        second.TrackLoadedTarget(path, Token);
        Assert.Throws<SaveConcurrencyException>(() =>
            first.ExecuteGuardedSave(path, SaveOperationKind.Save, a =>
            {
                second.ExecuteGuardedSave(path, SaveOperationKind.Save, b => Publish(b, "B", Token), cancellationToken: Token);
                Publish(a, "A", Token);
            }, cancellationToken: Token));
        Assert.Equal("B", File.ReadAllText(path));
        Assert.Equal(UncertainSaveStatus.Clean, first.UncertainState.Status);
    }

    [Fact]
    public async Task ContendingGuardCannotPublishBetweenFinalCheckAndMove()
    {
        string path = FilePath("overlap.pma");
        File.WriteAllText(path, "O");
        var ct = Token;
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        bool inCallback = false;
        var first = new SaveConcurrencyGuard(hashReader: (file, token) =>
        {
            string digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            if (inCallback && checking.TrySetResult())
                resume.Wait(token);
            return digest;
        });
        var second = new SaveConcurrencyGuard();
        first.TrackLoadedTarget(path, ct);
        second.TrackLoadedTarget(path, ct);
        Task publication = Task.Run(() => first.ExecuteGuardedSave(path, SaveOperationKind.Save, context =>
        {
            inCallback = true;
            Publish(context, "A", ct);
            inCallback = false;
        }, cancellationToken: ct), ct);
        try
        {
            Assert.Same(checking.Task, await Task.WhenAny(checking.Task, publication));
            var conflict = Assert.Throws<SaveConcurrencyException>(() =>
                second.ExecuteGuardedSave(path, SaveOperationKind.Save, c => Publish(c, "B", ct), cancellationToken: ct));
            Assert.Equal(SavePreflightOutcome.SaveAlreadyInProgress, conflict.Outcome);
            Assert.Equal("O", File.ReadAllText(path));
        }
        finally
        {
            resume.Set();
            await publication;
        }
        Assert.Equal("A", File.ReadAllText(path));
    }

    private static void Publish(SaveExecutionContext context, string text, CancellationToken token)
    {
        string temporary = context.DestinationPath + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, text);
        try { context.PublishFile(temporary, token); }
        finally { File.Delete(temporary); }
    }

    private string FilePath(string name) => Path.Combine(directory, name);

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
