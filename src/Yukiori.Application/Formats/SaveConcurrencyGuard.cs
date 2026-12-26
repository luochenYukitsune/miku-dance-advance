// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

/// <summary>Computes a 64-character lowercase hexadecimal SHA-256 digest for an existing file.</summary>
public delegate string SaveContentHashReader(string fullPath, CancellationToken cancellationToken);

/// <summary>Describes the caller's intent for a guarded save operation.</summary>
public enum SaveOperationKind
{
    /// <summary>An interactive save targeting the active document path.</summary>
    Save,
    /// <summary>A background or automatic save that must never bypass uncertain-commit locks.</summary>
    AutoSave,
    /// <summary>An explicit Save As targeting a user-selected path.</summary>
    SaveAs,
}

/// <summary>Result code for an optimistic save concurrency preflight check.</summary>
public enum SavePreflightOutcome
{
    /// <summary>The destination matches expectations and is not locked by an uncertain commit.</summary>
    Allowed,
    /// <summary>An earlier publish ended with an uncertain outcome and blocks automatic overwrite.</summary>
    BlockedByUncertainCommit,
    /// <summary>Another save is already executing on this guard instance.</summary>
    SaveAlreadyInProgress,
    /// <summary>The target was expected not to exist, but a file is already present on disk.</summary>
    TargetUnexpectedlyCreated,
    /// <summary>The target was expected to exist, but is no longer present on disk.</summary>
    TargetDeleted,
    /// <summary>The target file length or SHA-256 content digest no longer matches the expected token.</summary>
    TargetModified,
    /// <summary>The target file content matches, but its write timestamp changed under strict timestamp checking.</summary>
    TargetTimestampMismatch,
    /// <summary>A detached preflight cannot authorize an unguarded replacement.</summary>
    UnprotectedPublication,
}

/// <summary>Lifecycle status of <see cref="UncertainSaveState"/>.</summary>
public enum UncertainSaveStatus
{
    /// <summary>No ambiguous publish is pending; ordinary optimistic concurrency rules apply.</summary>
    Clean,
    /// <summary>A publish ended with an ambiguous outcome; direct overwrite of the target is locked.</summary>
    UncertainCommit,
}

/// <summary>Options controlling optimistic concurrency preflight checks.</summary>
public sealed record SavePreflightOptions
{
    /// <summary>When true, rejects saves whose target write timestamp changed even if length and SHA-256 match.</summary>
    public bool RequireExactWriteTimestamp { get; init; }
}

/// <summary>Immutable optimistic concurrency token capturing the expected disk state of a save target.
/// Belongs to the MDA project management and asset safety subdomain (non-SDK contract; not part of the single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).</summary>
public sealed record SaveTargetToken
{
    /// <summary>Canonical full path of the save destination.</summary>
    public string Path { get; }

    /// <summary>Expected file length in bytes, or null when the target is expected not to exist.</summary>
    public long? ExpectedLength { get; }

    /// <summary>Expected lowercase hexadecimal SHA-256 content digest, or null when the target is expected not to exist.</summary>
    public string? ExpectedSha256 { get; }

    /// <summary>Expected UTC last-write timestamp, or null when the target is expected not to exist.</summary>
    public DateTime? ExpectedWriteUtc { get; }

    /// <summary>True when this token describes an existing file rather than an expected absent path.</summary>
    public bool Exists => ExpectedLength.HasValue;

    public SaveTargetToken(string path, long? expectedLength, string? expectedSha256, DateTime? expectedWriteUtc)
    {
        Path = SaveConcurrencyGuard.NormalizePath(path);
        bool hasLength = expectedLength.HasValue;
        bool hasHash = expectedSha256 is not null;
        bool hasWriteUtc = expectedWriteUtc.HasValue;
        if (hasLength != hasHash || hasLength != hasWriteUtc)
        {
            throw new ArgumentException(
                "ExpectedLength, ExpectedSha256, and ExpectedWriteUtc must either all be specified or all be null.");
        }

        if (!hasLength) return;

        if (expectedLength!.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedLength), expectedLength, "ExpectedLength cannot be negative.");
        ExpectedLength = expectedLength.Value;
        ExpectedSha256 = NormalizeAndValidateSha256(expectedSha256!, nameof(expectedSha256));
        ExpectedWriteUtc = NormalizeUtc(expectedWriteUtc!.Value, nameof(expectedWriteUtc));
    }

    /// <summary>Creates a token asserting that no file currently exists at <paramref name="path"/>.</summary>
    public static SaveTargetToken ForNewFile(string path) => new(path, null, null, null);

    /// <summary>Captures the current on-disk state of <paramref name="path"/> as an optimistic concurrency token.</summary>
    public static SaveTargetToken Capture(string path, SaveContentHashReader? hashReader = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = SaveConcurrencyGuard.NormalizePath(path);
        if (!File.Exists(fullPath)) return ForNewFile(fullPath);

        if (hashReader is not null)
        {
            try
            {
                var infoBefore = new FileInfo(fullPath);
                if (!infoBefore.Exists) return ForNewFile(fullPath);
                long lengthBefore = infoBefore.Length;
                DateTime writeBefore = infoBefore.LastWriteTimeUtc;
                string rawHash = hashReader(fullPath, cancellationToken);
                string normalizedHash = NormalizeAndValidateSha256(rawHash, nameof(hashReader), formatError: true);
                var infoAfter = new FileInfo(fullPath);
                if (!infoAfter.Exists) return ForNewFile(fullPath);
                if (infoAfter.Length != lengthBefore || infoAfter.LastWriteTimeUtc != writeBefore)
                {
                    // Re-hash once when metadata shifted concurrently during the custom hash read.
                    normalizedHash = NormalizeAndValidateSha256(hashReader(fullPath, cancellationToken), nameof(hashReader), formatError: true);
                    var infoFinal = new FileInfo(fullPath);
                    if (!infoFinal.Exists) return ForNewFile(fullPath);
                    lengthBefore = infoFinal.Length;
                    writeBefore = infoFinal.LastWriteTimeUtc;
                }
                return new SaveTargetToken(fullPath, lengthBefore, normalizedHash, writeBefore);
            }
            catch (FileNotFoundException)
            {
                return ForNewFile(fullPath);
            }
            catch (DirectoryNotFoundException)
            {
                return ForNewFile(fullPath);
            }
        }

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            DateTime writeUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            AssetContentFingerprint fingerprint = AssetContentHasher.Compute(stream, AssetHashOptions.UnboundedStream, cancellationToken);
            return new SaveTargetToken(fullPath, fingerprint.Length, fingerprint.Digest, writeUtc);
        }
        catch (FileNotFoundException)
        {
            return ForNewFile(fullPath);
        }
        catch (DirectoryNotFoundException)
        {
            return ForNewFile(fullPath);
        }
    }

    /// <summary>Compares this expected token against an observed on-disk token.</summary>
    public SavePreflightResult CompareTo(SaveTargetToken observed, SavePreflightOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (!SaveConcurrencyGuard.PathsEqual(Path, observed.Path))
        {
            throw new ArgumentException("Expected and observed tokens must refer to the same target path.", nameof(observed));
        }

        bool requireTimestamp = options?.RequireExactWriteTimestamp ?? false;
        if (!Exists && !observed.Exists)
            return SavePreflightResult.Allow(Path, this, observed, timestampChanged: false);
        if (!Exists && observed.Exists)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.TargetUnexpectedlyCreated, Path, this, observed,
                "The target file was created concurrently before this save could commit.");
        }
        if (Exists && !observed.Exists)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.TargetDeleted, Path, this, observed,
                "The expected target file was removed or moved before this save could commit.");
        }

        bool lengthMatches = ExpectedLength == observed.ExpectedLength;
        bool hashMatches = string.Equals(ExpectedSha256, observed.ExpectedSha256, StringComparison.Ordinal);
        bool timestampChanged = ExpectedWriteUtc != observed.ExpectedWriteUtc;
        if (!lengthMatches || !hashMatches)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.TargetModified, Path, this, observed,
                "The target file was modified externally since the tracked save token was captured.",
                timestampChanged: timestampChanged);
        }

        if (requireTimestamp && timestampChanged)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.TargetTimestampMismatch, Path, this, observed,
                "The target file write timestamp changed under strict timestamp verification.",
                timestampChanged: true);
        }

        return SavePreflightResult.Allow(Path, this, observed, timestampChanged);
    }

    private static string NormalizeAndValidateSha256(string value, string paramName, bool formatError = false)
    {
        if (AssetContentFingerprint.TryNormalizeSha256Hex(value, out string? normalized))
            return normalized;

        if (value is null || value.Length != AssetContentFingerprint.Sha256HexLength)
        {
            if (formatError) throw new InvalidDataException("SHA-256 digest must be exactly 64 hexadecimal characters.");
            throw new ArgumentException("SHA-256 digest must be exactly 64 hexadecimal characters.", paramName);
        }

        if (formatError) throw new InvalidDataException("SHA-256 digest must contain only hexadecimal characters.");
        throw new ArgumentException("SHA-256 digest must contain only hexadecimal characters.", paramName);
    }

    private static DateTime NormalizeUtc(DateTime value, string paramName)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => throw new ArgumentException("ExpectedWriteUtc must specify DateTimeKind.Utc or DateTimeKind.Local.", paramName),
        };
    }
}

/// <summary>Immutable state snapshot for the uncertain-commit anti-overwrite lock.</summary>
public sealed record UncertainSaveState
{
    public static UncertainSaveState Clean { get; } = new(
        UncertainSaveStatus.Clean, null, null, null, null, null);

    public UncertainSaveStatus Status { get; }
    public string? UncertainTargetPath { get; }
    public DateTime? RecordedUtc { get; }
    public string? Reason { get; }
    public SaveTargetToken? PrePublishToken { get; }
    public SaveTargetToken? ObservedToken { get; }

    /// <summary>True when an unresolved uncertain commit blocks automatic overwrite.</summary>
    public bool IsAutomaticOverwriteBlocked => Status == UncertainSaveStatus.UncertainCommit;

    private UncertainSaveState(UncertainSaveStatus status, string? uncertainTargetPath, DateTime? recordedUtc,
        string? reason, SaveTargetToken? prePublishToken, SaveTargetToken? observedToken)
    {
        Status = status;
        UncertainTargetPath = uncertainTargetPath;
        RecordedUtc = recordedUtc;
        Reason = reason;
        PrePublishToken = prePublishToken;
        ObservedToken = observedToken;
    }

    /// <summary>Creates an <see cref="UncertainSaveStatus.UncertainCommit"/> state locking <paramref name="targetPath"/>.</summary>
    public static UncertainSaveState CreateUncertain(string targetPath, string reason, DateTime recordedUtc,
        SaveTargetToken? prePublishToken, SaveTargetToken? observedToken)
    {
        string normalizedPath = SaveConcurrencyGuard.NormalizePath(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        DateTime utc = recordedUtc.Kind switch
        {
            DateTimeKind.Utc => recordedUtc,
            DateTimeKind.Local => recordedUtc.ToUniversalTime(),
            _ => throw new ArgumentException("RecordedUtc must specify DateTimeKind.Utc or DateTimeKind.Local.", nameof(recordedUtc)),
        };
        return new UncertainSaveState(UncertainSaveStatus.UncertainCommit, normalizedPath, utc, reason.Trim(),
            prePublishToken, observedToken);
    }

    /// <summary>Returns true when this state blocks direct overwrites to <paramref name="path"/>.</summary>
    public bool BlocksPath(string path)
    {
        if (Status != UncertainSaveStatus.UncertainCommit || UncertainTargetPath is null) return false;
        return SaveConcurrencyGuard.PathsEqual(UncertainTargetPath, SaveConcurrencyGuard.NormalizePath(path));
    }
}

/// <summary>Structured result returned by optimistic concurrency preflight checks.</summary>
public sealed record SavePreflightResult
{
    public SavePreflightOutcome Outcome { get; }
    public bool IsAllowed => Outcome == SavePreflightOutcome.Allowed;
    public string TargetPath { get; }
    public SaveTargetToken? ExpectedToken { get; }
    public SaveTargetToken? ObservedToken { get; }
    public UncertainSaveState? BlockingUncertainState { get; }
    public bool TimestampChanged { get; }
    public string Message { get; }

    private SavePreflightResult(SavePreflightOutcome outcome, string targetPath, SaveTargetToken? expectedToken,
        SaveTargetToken? observedToken, UncertainSaveState? blockingUncertainState, bool timestampChanged, string message)
    {
        Outcome = outcome;
        TargetPath = targetPath;
        ExpectedToken = expectedToken;
        ObservedToken = observedToken;
        BlockingUncertainState = blockingUncertainState;
        TimestampChanged = timestampChanged;
        Message = message;
    }

    internal static SavePreflightResult Allow(string targetPath, SaveTargetToken expectedToken,
        SaveTargetToken observedToken, bool timestampChanged)
        => new(SavePreflightOutcome.Allowed, targetPath, expectedToken, observedToken, null, timestampChanged,
            "Save preflight succeeded.");

    internal static SavePreflightResult Reject(SavePreflightOutcome outcome, string targetPath,
        SaveTargetToken? expectedToken, SaveTargetToken? observedToken, string message,
        UncertainSaveState? blockingUncertainState = null, bool timestampChanged = false)
        => new(outcome, targetPath, expectedToken, observedToken, blockingUncertainState, timestampChanged, message);

    /// <summary>Throws <see cref="SaveConcurrencyException"/> when this preflight result is not allowed.</summary>
    public void ThrowIfRejected()
    {
        if (!IsAllowed) throw new SaveConcurrencyException(this);
    }
}

/// <summary>Thrown when a save is rejected by optimistic concurrency verification or an uncertain-commit lock.</summary>
public sealed class SaveConcurrencyException : IOException
{
    public SavePreflightResult PreflightResult { get; }
    public SavePreflightOutcome Outcome => PreflightResult.Outcome;
    public string TargetPath => PreflightResult.TargetPath;

    public SaveConcurrencyException(SavePreflightResult preflightResult)
        : base(RequirePreflight(preflightResult).Message)
        => PreflightResult = preflightResult;

    private static SavePreflightResult RequirePreflight(SavePreflightResult? value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value;
    }
}

/// <summary>Thrown when a save publish outcome is ambiguous and the guard locks the target against automatic overwrite.</summary>
public sealed class SaveUncertainCommitException : IOException
{
    public UncertainSaveState UncertainState { get; }
    public string TargetPath => UncertainState.UncertainTargetPath!;

    public SaveUncertainCommitException(UncertainSaveState uncertainState, Exception? innerException = null)
        : base($"The save commit outcome is uncertain; automatic overwrite is locked. {RequireUncertainState(uncertainState).Reason}",
            innerException)
        => UncertainState = uncertainState;

    private static UncertainSaveState RequireUncertainState(UncertainSaveState? value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Status != UncertainSaveStatus.UncertainCommit)
            throw new ArgumentException("UncertainState must be in UncertainCommit status.", nameof(value));
        return value;
    }
}

/// <summary>Result of a cleanly committed guarded save.</summary>
public sealed record SaveCommitResult(SaveTargetToken CommittedToken, SaveTargetToken? PreviousToken);

/// <summary>Execution context supplied to the publish delegate inside <see cref="SaveConcurrencyGuard.ExecuteGuardedSave"/>.</summary>
public sealed class SaveExecutionContext
{
    private readonly Func<CancellationToken, SavePreflightResult> recheckBeforePublish;
    private int enteredPublish;
    internal SaveTargetToken? PublishedToken { get; private set; }

    public string DestinationPath { get; }
    public SaveOperationKind OperationKind { get; }
    public SaveTargetToken ExpectedToken { get; }
    public bool HasEnteredPublish => Volatile.Read(ref enteredPublish) != 0;

    internal SaveExecutionContext(string destinationPath, SaveOperationKind operationKind, SaveTargetToken expectedToken,
        Func<CancellationToken, SavePreflightResult> recheckBeforePublish)
    {
        DestinationPath = destinationPath;
        OperationKind = operationKind;
        ExpectedToken = expectedToken;
        this.recheckBeforePublish = recheckBeforePublish;
    }

    /// <summary>Publishes a completed sibling file and binds the result to its pre-move bytes.
    /// Cooperating writers serialize the last check and replacement for this destination.</summary>
    public void PublishFile(string stagedPath, CancellationToken cancellationToken = default)
        => PublishFileCore(stagedPath, cancellationToken, null);

    internal static string RequireSibling(string stagedPath, string destination)
    {
        string source = SaveConcurrencyGuard.NormalizePath(stagedPath);
        if (SaveConcurrencyGuard.PathsEqual(source, destination) ||
            !SaveConcurrencyGuard.PathsEqual(Path.GetDirectoryName(source)!, Path.GetDirectoryName(destination)!))
            throw new ArgumentException("Publication requires a distinct file in the destination directory.", nameof(stagedPath));
        return source;
    }

    internal void PublishFileCore(string stagedPath, CancellationToken cancellationToken, SaveTargetToken? verifiedStage)
    {
        string source = RequireSibling(stagedPath, DestinationPath);
        if (HasEnteredPublish)
            throw new InvalidOperationException("The publication boundary has already been entered.");

        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        DateTime writeUtc = File.GetLastWriteTimeUtc(input.SafeFileHandle);
        var fingerprint = AssetContentHasher.Compute(input, AssetHashOptions.UnboundedStream, cancellationToken);
        if (verifiedStage is not null)
            verifiedStage.CompareTo(new SaveTargetToken(source, fingerprint.Length, fingerprint.Digest, writeUtc)).ThrowIfRejected();
        var proposed = new SaveTargetToken(DestinationPath, fingerprint.Length, fingerprint.Digest, writeUtc);

        PublishedToken = WithPublicationLock(DestinationPath, ExpectedToken, () =>
        {
            RecheckTarget(cancellationToken);
            Volatile.Write(ref enteredPublish, 1);
            File.Move(source, DestinationPath, overwrite: ExpectedToken.Exists);
            return proposed;
        });
    }

    // Confirming an unchanged package must not race a writer between its final check and move.
    internal static SaveTargetToken WithPublicationLock(string destination, SaveTargetToken expected, Func<SaveTargetToken> action)
    {
        string key = OperatingSystem.IsWindows() ? destination.ToUpperInvariant() : destination;
        string name = "Yukiori.Save." + AssetContentHasher.Compute(System.Text.Encoding.UTF8.GetBytes(key)).Digest;
        using var mutex = new Mutex(false, name);
        bool owned;
        try { owned = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
            throw new SaveConcurrencyException(SavePreflightResult.Reject(SavePreflightOutcome.SaveAlreadyInProgress,
                destination, expected, null, "Another writer is publishing to this destination."));
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>Retained for existing callers. A separate check cannot protect the caller's subsequent move.
    /// Reports any preflight conflict, otherwise rejects the handoff before the caller can overwrite the file.
    /// Use <see cref="PublishFile"/> with a completed sibling file instead.</summary>
    public void MarkEnteringPublish(CancellationToken cancellationToken = default)
    {
        var check = RecheckTarget(cancellationToken);
        throw new SaveConcurrencyException(SavePreflightResult.Reject(SavePreflightOutcome.UnprotectedPublication,
            DestinationPath, ExpectedToken, check.ObservedToken,
            "A separate publish check cannot authorize replacement. Use PublishFile with the staged file."));
    }

    private SavePreflightResult RecheckTarget(CancellationToken cancellationToken)
    {
        var check = recheckBeforePublish(cancellationToken);
        check.ThrowIfRejected();
        return check;
    }
}

/// <summary>Active in-flight lease returned by <see cref="SaveConcurrencyGuard.BeginSave"/>.
/// Disposing without committing or recording an uncertain outcome aborts cleanly without altering tracked state.</summary>
public sealed class SaveGuardLease : IDisposable
{
    private readonly SaveConcurrencyGuard guard;
    private readonly long leaseId;
    private int completed;

    public string DestinationPath { get; }
    public SaveOperationKind OperationKind { get; }
    public SaveTargetToken ExpectedToken { get; }
    public SavePreflightResult PreflightResult { get; }

    internal SaveGuardLease(SaveConcurrencyGuard guard, long leaseId, string destinationPath,
        SaveOperationKind operationKind, SaveTargetToken expectedToken, SavePreflightResult preflightResult)
    {
        this.guard = guard;
        this.leaseId = leaseId;
        DestinationPath = destinationPath;
        OperationKind = operationKind;
        ExpectedToken = expectedToken;
        PreflightResult = preflightResult;
    }

    /// <summary>Re-verifies optimistic concurrency immediately prior to atomic file replacement.</summary>
    public SavePreflightResult RecheckBeforePublish(SavePreflightOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        EnsureActive();
        return guard.RecheckForLease(leaseId, ExpectedToken, options, cancellationToken);
    }

    /// <summary>Checks the destination against evidence captured from the staged bytes, then refreshes the baseline.
    /// Missing or mismatched evidence locks automatic overwrite and throws <see cref="SaveUncertainCommitException"/>.</summary>
    public SaveCommitResult CompleteCommit(SaveTargetToken? postCommitToken = null,
        CancellationToken cancellationToken = default)
    {
        EnsureActive();
        var result = guard.CompleteLeaseCommit(leaseId, DestinationPath, ExpectedToken, postCommitToken, cancellationToken);
        Volatile.Write(ref completed, 1);
        return result;
    }

    /// <summary>Without independent evidence, a cleanup failure cannot establish the current file's identity.</summary>
    public UncertainSaveState RecordCommittedWithCleanupFailure(Exception cleanupException,
        CancellationToken cancellationToken = default)
        => RecordCommittedWithCleanupFailure(cleanupException, cancellationToken, postCommitToken: null);

    /// <summary>Verifies the published file against the staged content even when subsequent cleanup failed.</summary>
    public UncertainSaveState RecordCommittedWithCleanupFailure(Exception cleanupException,
        CancellationToken cancellationToken, SaveTargetToken? postCommitToken)
    {
        ArgumentNullException.ThrowIfNull(cleanupException);
        EnsureActive();
        try
        {
            CompleteCommit(postCommitToken, cancellationToken);
            return UncertainSaveState.Clean;
        }
        catch (SaveUncertainCommitException exception)
        {
            Volatile.Write(ref completed, 1);
            return exception.UncertainState;
        }
    }

    /// <summary>Transitions the guard into <see cref="UncertainSaveStatus.UncertainCommit"/>, locking automatic overwrites.</summary>
    public UncertainSaveState RecordUncertainCommit(string reason, Exception? cause = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        EnsureActive();
        var state = guard.CompleteLeaseUncertain(leaseId, DestinationPath, ExpectedToken, reason, cause, cancellationToken);
        Volatile.Write(ref completed, 1);
        return state;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref completed, 1) == 0)
            guard.ReleaseLease(leaseId);
    }

    private void EnsureActive()
    {
        if (Volatile.Read(ref completed) != 0)
            throw new ObjectDisposedException(nameof(SaveGuardLease), "This save guard lease has already completed or been disposed.");
    }
}

/// <summary>Coordinates optimistic concurrency verification and uncertain-commit anti-overwrite protection for project saves.
/// Thread-safe and independent of GUI, GPU, or package format details.
/// Belongs to the MDA project management and asset safety subdomain (non-SDK contract; not part of the single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).</summary>
public sealed class SaveConcurrencyGuard
{
    private readonly object gate = new();
    private readonly SaveContentHashReader? hashReader;
    private readonly Func<DateTime> utcNow;
    private SaveTargetToken? currentToken;
    private UncertainSaveState uncertainState = UncertainSaveState.Clean;
    private long activeLeaseId;
    private long nextLeaseId;

    public SaveConcurrencyGuard(SaveContentHashReader? hashReader = null, Func<DateTime>? utcNow = null)
    {
        this.hashReader = hashReader;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>The last verified save/load target token tracked by this guard, or null for an unsaved document.</summary>
    public SaveTargetToken? CurrentToken
    {
        get { lock (gate) return currentToken; }
    }

    /// <summary>The current uncertain-commit protection state.</summary>
    public UncertainSaveState UncertainState
    {
        get { lock (gate) return uncertainState; }
    }

    /// <summary>True when a guarded save lease is currently active.</summary>
    public bool IsSaveInProgress
    {
        get { lock (gate) return activeLeaseId != 0; }
    }

    /// <summary>Captures and tracks an existing loaded file as the baseline optimistic concurrency token.</summary>
    public SaveTargetToken TrackLoadedTarget(string path, CancellationToken cancellationToken = default)
    {
        SaveTargetToken captured = SaveTargetToken.Capture(path, hashReader, cancellationToken);
        TrackToken(captured);
        return captured;
    }

    /// <summary>Adopts an explicit baseline token (for example, after loading a document) and resets clean status.</summary>
    public void TrackToken(SaveTargetToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (gate)
        {
            if (activeLeaseId != 0)
                throw new InvalidOperationException("Cannot replace the tracked save token while a save is in progress.");
            currentToken = token;
            uncertainState = UncertainSaveState.Clean;
        }
    }

    /// <summary>Clears tracked target and uncertain state (for example, when closing a document).</summary>
    public void Reset()
    {
        lock (gate)
        {
            if (activeLeaseId != 0)
                throw new InvalidOperationException("Cannot reset the save guard while a save is in progress.");
            currentToken = null;
            uncertainState = UncertainSaveState.Clean;
        }
    }

    /// <summary>Runs a read-only optimistic concurrency and uncertain-commit preflight check without acquiring a save lease.</summary>
    public SavePreflightResult Preflight(string destinationPath, SaveOperationKind operationKind = SaveOperationKind.Save,
        SaveTargetToken? explicitExpectedToken = null, SavePreflightOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        EnsureDefinedOperationKind(operationKind);
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = NormalizePath(destinationPath);
        SaveTargetToken expected;
        UncertainSaveState snapshotUncertain;
        bool inFlight;
        lock (gate)
        {
            snapshotUncertain = uncertainState;
            inFlight = activeLeaseId != 0;
            expected = ResolveExpectedTokenLocked(fullPath, explicitExpectedToken);
        }

        if (inFlight)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.SaveAlreadyInProgress, fullPath, expected, null,
                "Another save operation is already in progress.");
        }

        SavePreflightResult? uncertainRejection = CheckUncertainLock(snapshotUncertain, fullPath, operationKind, expected);
        if (uncertainRejection is not null) return uncertainRejection;

        SaveTargetToken observed = SaveTargetToken.Capture(fullPath, hashReader, cancellationToken);
        return expected.CompareTo(observed, options);
    }

    /// <summary>Atomically acquires an exclusive in-flight save lease after verifying uncertain-commit locks and optimistic concurrency.</summary>
    public SaveGuardLease BeginSave(string destinationPath, SaveOperationKind operationKind = SaveOperationKind.Save,
        SaveTargetToken? explicitExpectedToken = null, SavePreflightOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        EnsureDefinedOperationKind(operationKind);
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = NormalizePath(destinationPath);
        long leaseId;
        SaveTargetToken expected;
        lock (gate)
        {
            if (activeLeaseId != 0)
            {
                throw new SaveConcurrencyException(SavePreflightResult.Reject(
                    SavePreflightOutcome.SaveAlreadyInProgress, fullPath, explicitExpectedToken, null,
                    "Another save operation is already in progress."));
            }

            expected = ResolveExpectedTokenLocked(fullPath, explicitExpectedToken);
            SavePreflightResult? uncertainRejection = CheckUncertainLock(uncertainState, fullPath, operationKind, expected);
            if (uncertainRejection is not null) throw new SaveConcurrencyException(uncertainRejection);

            leaseId = ++nextLeaseId;
            activeLeaseId = leaseId;
        }

        try
        {
            SaveTargetToken observed = SaveTargetToken.Capture(fullPath, hashReader, cancellationToken);
            SavePreflightResult preflight = expected.CompareTo(observed, options);
            preflight.ThrowIfRejected();
            return new SaveGuardLease(this, leaseId, fullPath, operationKind, expected, preflight);
        }
        catch
        {
            ReleaseLease(leaseId);
            throw;
        }
    }

    /// <summary>Use <see cref="SaveExecutionContext.PublishFile"/> in the callback to publish the staged file.
    /// A callback returning without publication evidence cannot establish a new baseline.</summary>
    public SaveCommitResult ExecuteGuardedSave(string destinationPath, SaveOperationKind operationKind,
        Action<SaveExecutionContext> publishAction, SaveTargetToken? explicitExpectedToken = null,
        SavePreflightOptions? options = null, CancellationToken cancellationToken = default)
    {
        EnsureDefinedOperationKind(operationKind);
        ArgumentNullException.ThrowIfNull(publishAction);
        using var lease = BeginSave(destinationPath, operationKind, explicitExpectedToken, options, cancellationToken);
        var context = new SaveExecutionContext(lease.DestinationPath, operationKind, lease.ExpectedToken,
            token => lease.RecheckBeforePublish(options, token));

        try
        {
            publishAction(context);
        }
        catch (PmaSaveCommittedException committedException)
        {
            // Callers treat a committed-with-warning exception as success. Only pass it through
            // when the staged bytes and the destination named by the warning can both be verified.
            var evidence = PathsEqual(context.DestinationPath, committedException.DestinationPath)
                ? context.PublishedToken : null;
            var state = lease.RecordCommittedWithCleanupFailure(committedException, CancellationToken.None, evidence);
            if (state.Status == UncertainSaveStatus.UncertainCommit)
                throw new SaveUncertainCommitException(state, committedException);
            throw;
        }
        catch (Exception exception) when (context.HasEnteredPublish)
        {
            UncertainSaveState uncertain = lease.RecordUncertainCommit(
                $"Publish failed with an ambiguous outcome ({exception.GetType().Name}).", exception, CancellationToken.None);
            throw new SaveUncertainCommitException(uncertain, exception);
        }

        return lease.CompleteCommit(context.PublishedToken, CancellationToken.None);
    }

    /// <summary>Records an uncertain commit outside of an active lease (for example, when recovering from an interrupted host save).</summary>
    public UncertainSaveState RecordUncertainCommit(string destinationPath, string reason,
        SaveTargetToken? prePublishToken = null, CancellationToken cancellationToken = default)
    {
        string fullPath = NormalizePath(destinationPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        SaveTargetToken? observed = TryCaptureBestEffort(fullPath, cancellationToken);
        lock (gate)
        {
            if (activeLeaseId != 0)
                throw new InvalidOperationException("Cannot record an external uncertain commit while a save lease is active.");
            SaveTargetToken? baseline = prePublishToken ?? (currentToken is not null && PathsEqual(currentToken.Path, fullPath) ? currentToken : null);
            uncertainState = UncertainSaveState.CreateUncertain(fullPath, reason, GetUtcNow(), baseline, observed);
            return uncertainState;
        }
    }

    /// <summary>Clears an <see cref="UncertainSaveStatus.UncertainCommit"/> lock only after the caller has manually reviewed
    /// the on-disk target and its current state still matches <paramref name="verifiedToken"/>.</summary>
    public SaveTargetToken ResolveUncertainStateByManualReview(SaveTargetToken verifiedToken, string reviewNote,
        SavePreflightOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifiedToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewNote);
        cancellationToken.ThrowIfCancellationRequested();

        UncertainSaveState snapshotUncertain;
        lock (gate)
        {
            if (activeLeaseId != 0)
                throw new InvalidOperationException("Cannot resolve uncertain state while a save is in progress.");
            if (uncertainState.Status != UncertainSaveStatus.UncertainCommit)
                throw new InvalidOperationException("There is no active uncertain commit state to resolve.");
            snapshotUncertain = uncertainState;
        }

        if (!snapshotUncertain.BlocksPath(verifiedToken.Path))
        {
            throw new ArgumentException(
                "The manually reviewed token must refer to the locked uncertain target path.", nameof(verifiedToken));
        }

        SaveTargetToken observed = SaveTargetToken.Capture(verifiedToken.Path, hashReader, cancellationToken);
        SavePreflightResult comparison = verifiedToken.CompareTo(observed, options);
        comparison.ThrowIfRejected();

        lock (gate)
        {
            if (activeLeaseId != 0)
                throw new InvalidOperationException("Cannot resolve uncertain state while a save is in progress.");
            if (!ReferenceEquals(uncertainState, snapshotUncertain) || uncertainState.Status != UncertainSaveStatus.UncertainCommit)
                throw new InvalidOperationException("The uncertain commit state changed before manual review completed.");
            currentToken = observed;
            uncertainState = UncertainSaveState.Clean;
            return observed;
        }
    }

    internal SavePreflightResult RecheckForLease(long leaseId, SaveTargetToken expectedToken,
        SavePreflightOptions? options, CancellationToken cancellationToken)
    {
        lock (gate) EnsureActiveLeaseLocked(leaseId);
        SaveTargetToken observed = SaveTargetToken.Capture(expectedToken.Path, hashReader, cancellationToken);
        return expectedToken.CompareTo(observed, options);
    }

    internal SaveCommitResult CompleteLeaseCommit(long leaseId, string destinationPath, SaveTargetToken prePublishToken,
        SaveTargetToken? postCommitToken, CancellationToken cancellationToken)
    {
        lock (gate) EnsureActiveLeaseLocked(leaseId);

        if (postCommitToken is not null && (!PathsEqual(postCommitToken.Path, destinationPath) || !postCommitToken.Exists))
            throw new ArgumentException("Commit evidence must describe an existing file at the destination.", nameof(postCommitToken));

        SaveTargetToken committed;
        try
        {
            committed = SaveTargetToken.Capture(destinationPath, hashReader, cancellationToken);
        }
        catch (Exception exception)
        {
            var uncertain = CompleteLeaseUncertain(leaseId, destinationPath, prePublishToken,
                $"Post-commit verification failed ({exception.GetType().Name}).", exception, CancellationToken.None);
            throw new SaveUncertainCommitException(uncertain, exception);
        }
        if (postCommitToken is null || !postCommitToken.CompareTo(committed).IsAllowed)
        {
            var uncertain = CompleteLeaseUncertain(leaseId, destinationPath, prePublishToken,
                "Cannot verify the destination against the staged content.", null, CancellationToken.None);
            throw new SaveUncertainCommitException(uncertain);
        }

        lock (gate)
        {
            EnsureActiveLeaseLocked(leaseId);
            SaveTargetToken? previous = currentToken;
            currentToken = committed;
            uncertainState = UncertainSaveState.Clean;
            activeLeaseId = 0;
            return new SaveCommitResult(committed, previous);
        }
    }

    internal UncertainSaveState CompleteLeaseUncertain(long leaseId, string destinationPath,
        SaveTargetToken? prePublishToken, string reason, Exception? cause, CancellationToken cancellationToken)
    {
        _ = cause;
        lock (gate) EnsureActiveLeaseLocked(leaseId);
        SaveTargetToken? observed = TryCaptureBestEffort(destinationPath, cancellationToken);
        lock (gate)
        {
            EnsureActiveLeaseLocked(leaseId);
            activeLeaseId = 0;
            uncertainState = UncertainSaveState.CreateUncertain(destinationPath, reason, GetUtcNow(), prePublishToken, observed);
            return uncertainState;
        }
    }

    internal void ReleaseLease(long leaseId)
    {
        lock (gate)
        {
            if (activeLeaseId == leaseId) activeLeaseId = 0;
        }
    }

    private SaveTargetToken ResolveExpectedTokenLocked(string fullPath, SaveTargetToken? explicitExpectedToken)
    {
        if (explicitExpectedToken is not null)
        {
            if (!PathsEqual(explicitExpectedToken.Path, fullPath))
                throw new ArgumentException("Explicit expected token path must match the save destination path.", nameof(explicitExpectedToken));
            return explicitExpectedToken;
        }

        if (currentToken is not null && PathsEqual(currentToken.Path, fullPath))
            return currentToken;

        return SaveTargetToken.ForNewFile(fullPath);
    }

    private static SavePreflightResult? CheckUncertainLock(UncertainSaveState state, string destinationPath,
        SaveOperationKind operationKind, SaveTargetToken expectedToken)
    {
        EnsureDefinedOperationKind(operationKind);
        if (state.Status != UncertainSaveStatus.UncertainCommit) return null;

        if (operationKind == SaveOperationKind.AutoSave)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.BlockedByUncertainCommit, destinationPath,
                expectedToken, state.ObservedToken,
                "Automatic saves are blocked while an earlier commit outcome remains uncertain.",
                blockingUncertainState: state);
        }

        if (state.BlocksPath(destinationPath))
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.BlockedByUncertainCommit, destinationPath,
                expectedToken, state.ObservedToken,
                "Direct overwrite of the uncertain target is locked; save to a different path or complete manual review first.",
                blockingUncertainState: state);
        }

        if (operationKind == SaveOperationKind.Save)
        {
            return SavePreflightResult.Reject(SavePreflightOutcome.BlockedByUncertainCommit, destinationPath,
                expectedToken, state.ObservedToken,
                "Ordinary saves are blocked while an earlier commit outcome remains uncertain; use Save As to a new path or complete manual review.",
                blockingUncertainState: state);
        }

        if (operationKind == SaveOperationKind.SaveAs)
        {
            // SaveAs to a different destination path is permitted and subject to normal optimistic preflight on the new path.
            return null;
        }

        return SavePreflightResult.Reject(SavePreflightOutcome.BlockedByUncertainCommit, destinationPath,
            expectedToken, state.ObservedToken,
            "Unsupported save operation kind is blocked while an earlier commit outcome remains uncertain.",
            blockingUncertainState: state);
    }

    private static void EnsureDefinedOperationKind(SaveOperationKind operationKind)
    {
        if (!Enum.IsDefined(operationKind))
            throw new ArgumentOutOfRangeException(nameof(operationKind), operationKind, "Unknown save operation kind.");
    }

    private SaveTargetToken? TryCaptureBestEffort(string fullPath, CancellationToken cancellationToken)
    {
        try { return SaveTargetToken.Capture(fullPath, hashReader, cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private void EnsureActiveLeaseLocked(long leaseId)
    {
        if (activeLeaseId != leaseId)
            throw new InvalidOperationException("The save guard lease is no longer active.");
    }

    private DateTime GetUtcNow()
    {
        DateTime now = utcNow();
        return now.Kind switch
        {
            DateTimeKind.Utc => now,
            DateTimeKind.Local => now.ToUniversalTime(),
            _ => DateTime.SpecifyKind(now, DateTimeKind.Utc),
        };
    }

    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    internal static bool PathsEqual(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
