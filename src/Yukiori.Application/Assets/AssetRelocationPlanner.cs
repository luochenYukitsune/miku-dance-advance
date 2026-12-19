// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.Assets;

public enum AssetRelocationEntryStatus
{
    AlreadyValid,
    LocallyModified,
    Proposed,
    Ambiguous,
    Contested,
    NotFound
}

public enum AssetRelocationCommitFailureReason
{
    None,
    NotExplicitlyConfirmed,
    PlanMismatch,
    EmptyDecisions,
    InvalidDecision,
    TargetContested,
    TargetMissing,
    ReparsePointRejected,
    ToctouFingerprintMismatch,
    IoError
}

public sealed record AssetRelocationScanOptions
{
    public const int DefaultMaxScannedFiles = 100_000;

    /// <summary>Caller-controlled directory roots to scan. Never scans outside these roots.</summary>
    public IReadOnlyList<string> SearchRoots { get; init; } = Array.Empty<string>();

    /// <summary>Optional file extension filter (e.g. ".pmx", ".vmd"). Null or empty scans all regular files matching target byte lengths.</summary>
    public IReadOnlySet<string>? AllowedExtensions { get; init; }

    public int MaxScannedFiles { get; init; } = DefaultMaxScannedFiles;

    public bool RejectReparsePoints { get; init; } = true;
}

public sealed record AssetRelocationCommitOptions
{
    /// <summary>When true and the confirmed target lies inside the plan's BaseDirectory, stores a normalized relative path.</summary>
    public bool StoreRelativePathsWhenUnderBaseDirectory { get; init; } = true;

    /// <summary>When false (default), rejects committing two distinct StableAssetIds onto the same target file path.</summary>
    public bool AllowSharedTargetPath { get; init; }
}

public sealed record AssetRelocationEntry(
    StableAssetId AssetId,
    ExternalAssetBinding OriginalBinding,
    AssetChangeState InitialState,
    AssetRelocationEntryStatus Status,
    string? ProposedPath,
    AssetContentFingerprint? ProposedFingerprint,
    IReadOnlyList<string> CandidatePaths,
    IReadOnlyList<StableAssetId> ContendingAssetIds,
    IReadOnlyList<string> RejectedSameNameCandidates,
    string DiagnosticMessage);

public sealed record AssetRelocationPlan(
    Guid PlanId,
    DateTimeOffset CreatedUtc,
    ExternalAssetManifest OriginalManifest,
    string? BaseDirectory,
    IReadOnlyList<AssetRelocationEntry> Entries,
    IReadOnlyList<string> Diagnostics)
{
    public int AlreadyValidCount => Entries.Count(e => e.Status == AssetRelocationEntryStatus.AlreadyValid);
    public int LocallyModifiedCount => Entries.Count(e => e.Status == AssetRelocationEntryStatus.LocallyModified);
    public int ProposedCount => Entries.Count(e => e.Status == AssetRelocationEntryStatus.Proposed);
    public int AmbiguousCount => Entries.Count(e => e.Status == AssetRelocationEntryStatus.Ambiguous);
    public int ContestedCount => Entries.Count(e => e.Status == AssetRelocationEntryStatus.Contested);
    public int NotFoundCount => Entries.Count(e => e.Status == AssetRelocationEntryStatus.NotFound);
    public bool HasPendingProposals => ProposedCount > 0;

    public AssetRelocationEntry? FindEntry(StableAssetId assetId)
    {
        foreach (var entry in Entries)
        {
            if (entry.AssetId == assetId)
                return entry;
        }
        return null;
    }
}

public sealed record AssetRelocationDecision(
    StableAssetId AssetId,
    string ConfirmedTargetPath,
    bool ConfirmedByUser = true);

public sealed record AssetRelocationConfirmation(
    Guid PlanId,
    IReadOnlyList<AssetRelocationDecision> Decisions,
    bool ExplicitUserConfirmation)
{
    /// <summary>Creates an explicit confirmation selecting specific Proposed entries from a plan. Rejects Contested, Ambiguous, and NotFound entries.</summary>
    public static AssetRelocationConfirmation ConfirmProposed(
        AssetRelocationPlan plan,
        IEnumerable<StableAssetId> assetIds)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(assetIds);

        var decisions = new List<AssetRelocationDecision>();
        var seen = new HashSet<StableAssetId>();
        foreach (var id in assetIds)
        {
            if (!seen.Add(id))
                throw new ArgumentException($"Duplicate StableAssetId '{id}' in confirmation selection.", nameof(assetIds));
            var entry = plan.FindEntry(id)
                ?? throw new KeyNotFoundException($"Relocation plan does not contain StableAssetId '{id}'.");
            if (entry.Status != AssetRelocationEntryStatus.Proposed || string.IsNullOrWhiteSpace(entry.ProposedPath))
                throw new InvalidOperationException($"Cannot confirm asset '{id}' as a proposed relocation because its status is '{entry.Status}'.");
            decisions.Add(new AssetRelocationDecision(id, entry.ProposedPath, ConfirmedByUser: true));
        }

        return new AssetRelocationConfirmation(plan.PlanId, decisions.AsReadOnly(), ExplicitUserConfirmation: true);
    }

    /// <summary>Creates an explicit user confirmation with manually chosen targets (e.g., to disambiguate an Ambiguous entry).</summary>
    public static AssetRelocationConfirmation ConfirmManualDecisions(
        Guid planId,
        IEnumerable<AssetRelocationDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        var materialized = decisions.ToArray();
        return new AssetRelocationConfirmation(planId, Array.AsReadOnly(materialized), ExplicitUserConfirmation: true);
    }
}

public sealed record AssetRelocationCommitFailure(
    StableAssetId AssetId,
    string? TargetPath,
    AssetRelocationCommitFailureReason Reason,
    AssetContentFingerprint? ExpectedFingerprint,
    AssetContentFingerprint? ReverifiedFingerprint,
    string DiagnosticMessage);

public sealed record AssetRelocationCommitResult(
    bool Committed,
    AssetRelocationCommitFailureReason FailureReason,
    ExternalAssetManifest ResultingManifest,
    IReadOnlyList<StableAssetId> AppliedAssetIds,
    IReadOnlyList<AssetRelocationCommitFailure> Failures,
    string DiagnosticMessage);

/// <summary>Two-phase external asset relocation planner with controlled directory scanning, contention/ambiguity detection, explicit user confirmation, and anti-TOCTOU re-verification on commit.
/// Belongs to the MDA project management and asset safety subdomain (non-SDK contract; not part of the single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).</summary>
public sealed class AssetRelocationPlanner
{
    private readonly AssetChangeDetector detector;

    public AssetChangeDetector Detector => detector;

    public AssetRelocationPlanner(
        AssetStreamFingerprintDelegate? streamHasher = null,
        AssetChangeDetectionOptions? detectionOptions = null)
        : this(new AssetChangeDetector(streamHasher, detectionOptions))
    {
    }

    public AssetRelocationPlanner(AssetChangeDetector detector)
    {
        ArgumentNullException.ThrowIfNull(detector);
        this.detector = detector;
    }

    /// <summary>Read-only planning phase. Never mutates the manifest or silently rebinds any asset.</summary>
    public AssetRelocationPlan CreatePlan(
        ExternalAssetManifest manifest,
        AssetRelocationScanOptions scanOptions,
        string? baseDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(scanOptions);
        manifest.Validate();
        if (scanOptions.MaxScannedFiles <= 0)
            throw new ArgumentOutOfRangeException(nameof(scanOptions), "MaxScannedFiles must be positive.");

        string? normalizedBaseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? null
            : AssetPathSafety.NormalizeBaseDirectory(baseDirectory);

        var diagnostics = new List<string>();
        var detections = new Dictionary<StableAssetId, AssetChangeDetectionResult>(manifest.Bindings.Count);
        var unresolvedBindings = new List<ExternalAssetBinding>();
        var occupiedBoundPaths = new Dictionary<string, List<StableAssetId>>(AssetPathSafety.PathComparer);

        foreach (var binding in manifest.Bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AssetChangeDetectionResult detection = detector.Detect(binding, normalizedBaseDirectory, cancellationToken);
            detections[binding.AssetId] = detection;

            // Every currently bound path (including AlreadyValid, LocallyModified, and unrelocated SubstitutedMismatch)
            // remains occupied until that binding is explicitly moved away.
            if (!occupiedBoundPaths.TryGetValue(detection.ResolvedPath, out var owners))
                occupiedBoundPaths[detection.ResolvedPath] = owners = [];
            owners.Add(binding.AssetId);

            if (detection.State is AssetChangeState.Missing or AssetChangeState.SubstitutedMismatch)
                unresolvedBindings.Add(binding);
        }

        var matchesByFingerprint = new Dictionary<AssetContentFingerprint, List<string>>();
        var sameNameCandidates = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        if (unresolvedBindings.Count > 0)
        {
            var targetLengths = new HashSet<long>(unresolvedBindings.Select(b => b.ExpectedFingerprint.Length));
            var targetFileNames = new HashSet<string>(
                unresolvedBindings.Select(b => b.EffectiveFileName).Where(n => !string.IsNullOrWhiteSpace(n)),
                StringComparer.OrdinalIgnoreCase);

            ScanControlledRoots(
                scanOptions,
                normalizedBaseDirectory,
                targetLengths,
                targetFileNames,
                matchesByFingerprint,
                sameNameCandidates,
                diagnostics,
                cancellationToken);
        }

        // Compute candidate lists per unresolved binding and track candidate claimants for Contested detection.
        var candidatesByAsset = new Dictionary<StableAssetId, List<string>>(unresolvedBindings.Count);
        var unresolvedClaimantsByPath = new Dictionary<string, List<StableAssetId>>(AssetPathSafety.PathComparer);

        foreach (var binding in unresolvedBindings)
        {
            var matchedPaths = matchesByFingerprint.TryGetValue(binding.ExpectedFingerprint, out var rawMatches)
                ? rawMatches.Distinct(AssetPathSafety.PathComparer)
                    .OrderBy(p => p, AssetPathSafety.PathComparer)
                    .ToList()
                : [];
            candidatesByAsset[binding.AssetId] = matchedPaths;

            foreach (string candidatePath in matchedPaths)
            {
                if (!unresolvedClaimantsByPath.TryGetValue(candidatePath, out var claimants))
                    unresolvedClaimantsByPath[candidatePath] = claimants = [];
                claimants.Add(binding.AssetId);
            }
        }

        var entries = new List<AssetRelocationEntry>(manifest.Bindings.Count);
        foreach (var binding in manifest.Bindings)
        {
            AssetChangeDetectionResult detection = detections[binding.AssetId];
            if (detection.State == AssetChangeState.Unchanged)
            {
                entries.Add(new AssetRelocationEntry(
                    binding.AssetId,
                    binding,
                    detection.State,
                    AssetRelocationEntryStatus.AlreadyValid,
                    ProposedPath: null,
                    ProposedFingerprint: null,
                    CandidatePaths: Array.Empty<string>(),
                    ContendingAssetIds: Array.Empty<StableAssetId>(),
                    RejectedSameNameCandidates: Array.Empty<string>(),
                    DiagnosticMessage: detection.DiagnosticMessage));
                continue;
            }

            if (detection.State == AssetChangeState.LocallyModified)
            {
                entries.Add(new AssetRelocationEntry(
                    binding.AssetId,
                    binding,
                    detection.State,
                    AssetRelocationEntryStatus.LocallyModified,
                    ProposedPath: null,
                    ProposedFingerprint: null,
                    CandidatePaths: Array.Empty<string>(),
                    ContendingAssetIds: Array.Empty<StableAssetId>(),
                    RejectedSameNameCandidates: Array.Empty<string>(),
                    DiagnosticMessage: "Asset was modified locally at its bound path; explicit sync or manual relocation is required."));
                continue;
            }

            List<string> candidates = candidatesByAsset[binding.AssetId];
            var candidateSet = new HashSet<string>(candidates, AssetPathSafety.PathComparer);
            string[] rejectedSameName = !string.IsNullOrWhiteSpace(binding.EffectiveFileName)
                && sameNameCandidates.TryGetValue(binding.EffectiveFileName, out var namedFiles)
                ? namedFiles.Where(p => !candidateSet.Contains(p))
                    .Distinct(AssetPathSafety.PathComparer)
                    .OrderBy(p => p, AssetPathSafety.PathComparer)
                    .ToArray()
                : Array.Empty<string>();

            if (candidates.Count == 0)
            {
                string message = rejectedSameName.Length > 0
                    ? $"No candidate matched expected SHA-256; rejected {rejectedSameName.Length} same-name file(s) with mismatched content."
                    : "No candidate matching expected SHA-256 was found in the configured search roots.";
                entries.Add(new AssetRelocationEntry(
                    binding.AssetId,
                    binding,
                    detection.State,
                    AssetRelocationEntryStatus.NotFound,
                    ProposedPath: null,
                    ProposedFingerprint: null,
                    CandidatePaths: Array.Empty<string>(),
                    ContendingAssetIds: Array.Empty<StableAssetId>(),
                    RejectedSameNameCandidates: Array.AsReadOnly(rejectedSameName),
                    DiagnosticMessage: message));
                continue;
            }

            var contendingIds = new HashSet<StableAssetId>();
            bool allCandidatesContested = true;
            foreach (string candidatePath in candidates)
            {
                bool candidateContested = false;
                if (unresolvedClaimantsByPath.TryGetValue(candidatePath, out var claimants))
                {
                    foreach (var otherId in claimants)
                    {
                        if (otherId != binding.AssetId)
                        {
                            contendingIds.Add(otherId);
                            candidateContested = true;
                        }
                    }
                }
                if (occupiedBoundPaths.TryGetValue(candidatePath, out var boundOwners))
                {
                    foreach (var ownerId in boundOwners)
                    {
                        if (ownerId != binding.AssetId)
                        {
                            contendingIds.Add(ownerId);
                            candidateContested = true;
                        }
                    }
                }
                if (!candidateContested)
                    allCandidatesContested = false;
            }

            StableAssetId[] sortedContenders = contendingIds.OrderBy(id => id).ToArray();
            if (sortedContenders.Length > 0 && (candidates.Count == 1 || allCandidatesContested))
            {
                entries.Add(new AssetRelocationEntry(
                    binding.AssetId,
                    binding,
                    detection.State,
                    AssetRelocationEntryStatus.Contested,
                    ProposedPath: null,
                    ProposedFingerprint: null,
                    CandidatePaths: Array.AsReadOnly(candidates.ToArray()),
                    ContendingAssetIds: Array.AsReadOnly(sortedContenders),
                    RejectedSameNameCandidates: Array.AsReadOnly(rejectedSameName),
                    DiagnosticMessage: $"Candidate file(s) are contested with {sortedContenders.Length} other asset binding(s); proposal withheld."));
                continue;
            }

            if (candidates.Count > 1)
            {
                entries.Add(new AssetRelocationEntry(
                    binding.AssetId,
                    binding,
                    detection.State,
                    AssetRelocationEntryStatus.Ambiguous,
                    ProposedPath: null,
                    ProposedFingerprint: null,
                    CandidatePaths: Array.AsReadOnly(candidates.ToArray()),
                    ContendingAssetIds: Array.AsReadOnly(sortedContenders),
                    RejectedSameNameCandidates: Array.AsReadOnly(rejectedSameName),
                    DiagnosticMessage: $"Found {candidates.Count} distinct candidate files matching expected SHA-256; explicit user disambiguation required."));
                continue;
            }

            string uniqueCandidate = candidates[0];
            entries.Add(new AssetRelocationEntry(
                binding.AssetId,
                binding,
                detection.State,
                AssetRelocationEntryStatus.Proposed,
                ProposedPath: uniqueCandidate,
                ProposedFingerprint: binding.ExpectedFingerprint,
                CandidatePaths: Array.AsReadOnly(candidates.ToArray()),
                ContendingAssetIds: Array.Empty<StableAssetId>(),
                RejectedSameNameCandidates: Array.AsReadOnly(rejectedSameName),
                DiagnosticMessage: "Unique uncontested candidate matched expected SHA-256; awaiting explicit user confirmation."));
        }

        return new AssetRelocationPlan(
            PlanId: Guid.NewGuid(),
            CreatedUtc: DateTimeOffset.UtcNow,
            OriginalManifest: manifest,
            BaseDirectory: normalizedBaseDirectory,
            Entries: entries.AsReadOnly(),
            Diagnostics: diagnostics.AsReadOnly());
    }

    /// <summary>Commits explicitly confirmed relocation decisions atomically after re-verifying every target file's streaming SHA-256 to prevent TOCTOU substitution. Preserves OriginalManifest untouched on any failure.</summary>
    public AssetRelocationCommitResult Commit(
        AssetRelocationPlan plan,
        AssetRelocationConfirmation confirmation,
        AssetRelocationCommitOptions? commitOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(confirmation);
        plan.OriginalManifest.Validate();
        commitOptions ??= new AssetRelocationCommitOptions();

        if (!confirmation.ExplicitUserConfirmation)
        {
            return Abort(
                plan.OriginalManifest,
                AssetRelocationCommitFailureReason.NotExplicitlyConfirmed,
                Array.Empty<AssetRelocationCommitFailure>(),
                "Silent automatic rebinding is prohibited; ExplicitUserConfirmation must be true.");
        }

        if (confirmation.PlanId != plan.PlanId)
        {
            return Abort(
                plan.OriginalManifest,
                AssetRelocationCommitFailureReason.PlanMismatch,
                Array.Empty<AssetRelocationCommitFailure>(),
                "Confirmation PlanId does not match the target relocation plan.");
        }

        if (confirmation.Decisions is null || confirmation.Decisions.Count == 0)
        {
            return Abort(
                plan.OriginalManifest,
                AssetRelocationCommitFailureReason.EmptyDecisions,
                Array.Empty<AssetRelocationCommitFailure>(),
                "Relocation confirmation contains no decisions to commit.");
        }

        var failures = new List<AssetRelocationCommitFailure>();
        var seenAssets = new HashSet<StableAssetId>();
        var claimedTargets = new Dictionary<string, StableAssetId>(AssetPathSafety.PathComparer);

        // Pre-populate paths bound by all retained assets not being relocated away in this commit
        // (including AlreadyValid, LocallyModified, and unrelocated SubstitutedMismatch bindings).
        var relocatingAssetIds = new HashSet<StableAssetId>(
            confirmation.Decisions.Where(d => d is not null && !d.AssetId.IsEmpty).Select(d => d.AssetId));
        foreach (var entry in plan.Entries)
        {
            if (relocatingAssetIds.Contains(entry.AssetId))
                continue;

            try
            {
                string existingPath = AssetPathSafety.ResolveBindingPath(entry.OriginalBinding.SourcePath, plan.BaseDirectory);
                claimedTargets.TryAdd(existingPath, entry.AssetId);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Original bindings are validated above; ignore defensively if an externally constructed plan has an unresolvable path.
            }
        }

        var updates = new Dictionary<StableAssetId, ExternalAssetBinding>(confirmation.Decisions.Count);
        var appliedIds = new List<StableAssetId>(confirmation.Decisions.Count);

        foreach (var decision in confirmation.Decisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decision is null || decision.AssetId.IsEmpty)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    default,
                    null,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    null,
                    null,
                    "Relocation decision is null or has an empty StableAssetId."));
                continue;
            }

            if (!decision.ConfirmedByUser)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    decision.ConfirmedTargetPath,
                    AssetRelocationCommitFailureReason.NotExplicitlyConfirmed,
                    plan.OriginalManifest.FindById(decision.AssetId)?.ExpectedFingerprint,
                    null,
                    $"Relocation decision for '{decision.AssetId}' was not explicitly confirmed by the user."));
                continue;
            }

            if (!seenAssets.Add(decision.AssetId))
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    decision.ConfirmedTargetPath,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    plan.OriginalManifest.FindById(decision.AssetId)?.ExpectedFingerprint,
                    null,
                    $"Duplicate relocation decision supplied for '{decision.AssetId}'."));
                continue;
            }

            var entry = plan.FindEntry(decision.AssetId);
            if (entry is null)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    decision.ConfirmedTargetPath,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    null,
                    null,
                    $"StableAssetId '{decision.AssetId}' is not present in the relocation plan."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(decision.ConfirmedTargetPath))
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    decision.ConfirmedTargetPath,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"ConfirmedTargetPath for '{decision.AssetId}' cannot be empty."));
                continue;
            }

            string fullTargetPath;
            try
            {
                fullTargetPath = AssetPathSafety.ResolveBindingPath(decision.ConfirmedTargetPath, plan.BaseDirectory);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    decision.ConfirmedTargetPath,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"ConfirmedTargetPath '{decision.ConfirmedTargetPath}' is invalid: {error.Message}"));
                continue;
            }

            if (!commitOptions.AllowSharedTargetPath && claimedTargets.TryGetValue(fullTargetPath, out var existingClaimant))
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.TargetContested,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Target path is already claimed by asset '{existingClaimant}'; refusing to bind multiple asset IDs to one file."));
                continue;
            }
            claimedTargets[fullTargetPath] = decision.AssetId;

            string? stopAtDirectory = null;
            try
            {
                stopAtDirectory = AssetPathSafety.ResolveTrustedStopDirectory(fullTargetPath, plan.BaseDirectory);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Relocation plan BaseDirectory is invalid: {error.Message}"));
                continue;
            }

            // Anti-TOCTOU second verification right before commit: re-check reparse points, existence, and full streaming SHA-256.
            if (detector.Options.RejectReparsePoints)
            {
                ReparsePointCheckResult reparseCheck = AssetPathSafety.CheckReparsePoints(
                    fullTargetPath,
                    stopAtDirectory,
                    detector.Options.FileAttributeReader);
                if (reparseCheck.Status == ReparsePointCheckStatus.ReparsePointDetected)
                {
                    failures.Add(new AssetRelocationCommitFailure(
                        decision.AssetId,
                        fullTargetPath,
                        AssetRelocationCommitFailureReason.ReparsePointRejected,
                        entry.OriginalBinding.ExpectedFingerprint,
                        null,
                        $"Confirmed target path traverses a reparse point ('{reparseCheck.OffendingPath}') and was rejected during commit verification."));
                    continue;
                }
                if (reparseCheck.Status == ReparsePointCheckStatus.InvalidPath)
                {
                    failures.Add(new AssetRelocationCommitFailure(
                        decision.AssetId,
                        fullTargetPath,
                        AssetRelocationCommitFailureReason.InvalidDecision,
                        entry.OriginalBinding.ExpectedFingerprint,
                        null,
                        $"Confirmed target path could not be validated during reparse point inspection: {reparseCheck.Error?.Message}"));
                    continue;
                }
                if (reparseCheck.Status == ReparsePointCheckStatus.AccessOrIoError)
                {
                    failures.Add(new AssetRelocationCommitFailure(
                        decision.AssetId,
                        fullTargetPath,
                        AssetRelocationCommitFailureReason.IoError,
                        entry.OriginalBinding.ExpectedFingerprint,
                        null,
                        $"Failed to inspect target path attributes before commit: {reparseCheck.Error?.Message}"));
                    continue;
                }
            }

            if (!File.Exists(fullTargetPath))
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.TargetMissing,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    "Confirmed target file disappeared before commit completed."));
                continue;
            }

            AssetContentFingerprint reverified;
            DateTimeOffset observedWriteUtc;
            try
            {
                reverified = detector.ComputeFileFingerprintInternal(fullTargetPath, stopAtDirectory, cancellationToken);
                observedWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(fullTargetPath), TimeSpan.Zero);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.TargetMissing,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Confirmed target file disappeared during commit re-verification: {error.Message}"));
                continue;
            }
            catch (IOException error)
            {
                ReparsePointCheckResult postErrorCheck = detector.Options.RejectReparsePoints
                    ? AssetPathSafety.CheckReparsePoints(fullTargetPath, stopAtDirectory, detector.Options.FileAttributeReader)
                    : new ReparsePointCheckResult(ReparsePointCheckStatus.Safe, null, null);
                bool isReparse = postErrorCheck.Status == ReparsePointCheckStatus.ReparsePointDetected;
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    isReparse ? AssetRelocationCommitFailureReason.ReparsePointRejected : AssetRelocationCommitFailureReason.IoError,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Failed to re-verify target file before commit: {error.Message}"));
                continue;
            }
            catch (InvalidDataException error)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.ToctouFingerprintMismatch,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Target file changed or violated size limits during commit re-verification: {error.Message}"));
                continue;
            }
            catch (UnauthorizedAccessException error)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.IoError,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Access denied while re-verifying target file before commit: {error.Message}"));
                continue;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.InvalidDecision,
                    entry.OriginalBinding.ExpectedFingerprint,
                    null,
                    $"Target path is invalid or unsupported during commit re-verification: {error.Message}"));
                continue;
            }

            if (!reverified.Matches(entry.OriginalBinding.ExpectedFingerprint))
            {
                failures.Add(new AssetRelocationCommitFailure(
                    decision.AssetId,
                    fullTargetPath,
                    AssetRelocationCommitFailureReason.ToctouFingerprintMismatch,
                    entry.OriginalBinding.ExpectedFingerprint,
                    reverified,
                    "TOCTOU verification failed: target file content no longer matches the expected SHA-256 fingerprint."));
                continue;
            }

            string storedPath = AssetPathSafety.FormatStoredPath(
                fullTargetPath,
                plan.BaseDirectory,
                commitOptions.StoreRelativePathsWhenUnderBaseDirectory);

            updates[decision.AssetId] = entry.OriginalBinding.WithRelocatedSource(storedPath, reverified, observedWriteUtc);
            appliedIds.Add(decision.AssetId);
        }

        if (failures.Count > 0)
        {
            AssetRelocationCommitFailureReason primaryReason = failures[0].Reason;
            return Abort(
                plan.OriginalManifest,
                primaryReason,
                failures,
                $"Relocation commit aborted ({primaryReason}); original manifest was preserved untouched.");
        }

        ExternalAssetManifest updatedManifest = plan.OriginalManifest.WithUpdatedBindings(updates);
        return new AssetRelocationCommitResult(
            Committed: true,
            FailureReason: AssetRelocationCommitFailureReason.None,
            ResultingManifest: updatedManifest,
            AppliedAssetIds: appliedIds.AsReadOnly(),
            Failures: Array.Empty<AssetRelocationCommitFailure>(),
            DiagnosticMessage: $"Successfully relocated {appliedIds.Count} external asset binding(s) after explicit confirmation and commit-time re-verification.");
    }

    private void ScanControlledRoots(
        AssetRelocationScanOptions scanOptions,
        string? baseDirectory,
        HashSet<long> targetLengths,
        HashSet<string> targetFileNames,
        Dictionary<AssetContentFingerprint, List<string>> matchesByFingerprint,
        Dictionary<string, List<string>> sameNameCandidates,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        if (scanOptions.SearchRoots is null || scanOptions.SearchRoots.Count == 0)
        {
            diagnostics.Add("No controlled search roots were provided for relocation scanning.");
            return;
        }

        HashSet<string>? normalizedExtensions = null;
        if (scanOptions.AllowedExtensions is { Count: > 0 })
        {
            normalizedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? rawExt in scanOptions.AllowedExtensions)
            {
                if (string.IsNullOrWhiteSpace(rawExt))
                    throw new ArgumentException("AllowedExtensions must not contain null or whitespace entries.", nameof(scanOptions));
                if (AssetPathSafety.ContainsControlCharacter(rawExt))
                    throw new ArgumentException("AllowedExtensions must not contain control characters.", nameof(scanOptions));
                string trimmed = rawExt.Trim();
                if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':'))
                    throw new ArgumentException($"AllowedExtensions contains an invalid extension '{rawExt}'.", nameof(scanOptions));
                string normalizedExt = trimmed.StartsWith('.') ? trimmed : "." + trimmed;
                if (normalizedExt.Length < 2)
                    throw new ArgumentException($"AllowedExtensions contains an invalid extension '{rawExt}'.", nameof(scanOptions));
                normalizedExtensions.Add(normalizedExt);
            }
        }

        bool effectiveRejectReparsePoints = scanOptions.RejectReparsePoints || detector.Options.RejectReparsePoints;
        if (!scanOptions.RejectReparsePoints && detector.Options.RejectReparsePoints)
        {
            diagnostics.Add("ScanOptions.RejectReparsePoints is false while Detector.Options.RejectReparsePoints is true; reparse points remain rejected to stay consistent with commit verification.");
        }

        var visitedFiles = new HashSet<string>(AssetPathSafety.PathComparer);
        int scannedFiles = 0;

        foreach (string rawRoot in scanOptions.SearchRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawRoot))
            {
                diagnostics.Add("Skipped blank search root entry.");
                continue;
            }

            string fullRoot;
            try
            {
                fullRoot = AssetPathSafety.ResolveBindingPath(rawRoot, baseDirectory);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                diagnostics.Add($"Skipped invalid search root '{rawRoot}': {error.Message}");
                continue;
            }

            if (effectiveRejectReparsePoints)
            {
                string? rootStopDirectory = AssetPathSafety.ResolveTrustedStopDirectory(fullRoot, baseDirectory);
                ReparsePointCheckResult rootReparse = AssetPathSafety.CheckReparsePoints(
                    fullRoot,
                    rootStopDirectory,
                    detector.Options.FileAttributeReader);
                if (rootReparse.Status == ReparsePointCheckStatus.ReparsePointDetected)
                {
                    diagnostics.Add($"Skipped search root traversing a reparse point: {fullRoot}");
                    continue;
                }
                if (rootReparse.Status != ReparsePointCheckStatus.Safe)
                {
                    diagnostics.Add($"Skipped inaccessible or invalid search root '{fullRoot}': {rootReparse.Error?.Message}");
                    continue;
                }
            }

            if (!Directory.Exists(fullRoot))
            {
                diagnostics.Add($"Search root does not exist: {fullRoot}");
                continue;
            }

            var enumerationOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = effectiveRejectReparsePoints ? FileAttributes.ReparsePoint : FileAttributes.None,
            };

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(fullRoot, "*", enumerationOptions);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                diagnostics.Add($"Unable to enumerate search root '{fullRoot}': {error.Message}");
                continue;
            }

            using IEnumerator<string> enumerator = files.GetEnumerator();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool hasNext;
                try
                {
                    hasNext = enumerator.MoveNext();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
                {
                    diagnostics.Add($"Stopped enumerating search root '{fullRoot}' due to enumeration error: {error.Message}");
                    break;
                }
                if (!hasNext)
                    break;

                if (scannedFiles >= scanOptions.MaxScannedFiles)
                {
                    diagnostics.Add($"Controlled directory scan reached MaxScannedFiles limit ({scanOptions.MaxScannedFiles}).");
                    return;
                }

                string rawFile = enumerator.Current;
                string fullFile;
                try
                {
                    fullFile = AssetPathSafety.ResolveBindingPath(rawFile, baseDirectory: null);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    diagnostics.Add($"Skipped unsafe or invalid candidate path '{rawFile}': {error.Message}");
                    continue;
                }

                if (!visitedFiles.Add(fullFile))
                    continue;
                scannedFiles++;

                if (effectiveRejectReparsePoints)
                {
                    ReparsePointCheckResult fileReparse = AssetPathSafety.CheckReparsePoints(
                        fullFile,
                        stopAtDirectory: fullRoot,
                        detector.Options.FileAttributeReader);
                    if (fileReparse.Status == ReparsePointCheckStatus.ReparsePointDetected)
                    {
                        diagnostics.Add($"Skipped candidate traversing a reparse point: {fullFile}");
                        continue;
                    }
                    if (fileReparse.Status != ReparsePointCheckStatus.Safe)
                    {
                        diagnostics.Add($"Skipped candidate '{fullFile}' because path attributes could not be inspected: {fileReparse.Error?.Message}");
                        continue;
                    }
                }

                if (normalizedExtensions is not null)
                {
                    string ext = Path.GetExtension(fullFile);
                    if (!normalizedExtensions.Contains(ext))
                        continue;
                }

                string fileName = Path.GetFileName(fullFile);
                if (targetFileNames.Contains(fileName))
                {
                    if (!sameNameCandidates.TryGetValue(fileName, out var namedList))
                        sameNameCandidates[fileName] = namedList = [];
                    namedList.Add(fullFile);
                }

                long fileLength;
                try
                {
                    var info = new FileInfo(fullFile);
                    if (!info.Exists)
                        continue;
                    fileLength = info.Length;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
                {
                    diagnostics.Add($"Skipped unreadable candidate '{fullFile}': {error.Message}");
                    continue;
                }

                if (!targetLengths.Contains(fileLength))
                    continue;

                try
                {
                    AssetContentFingerprint fingerprint = detector.ComputeFileFingerprintInternal(fullFile, stopAtDirectory: fullRoot, cancellationToken);
                    if (!matchesByFingerprint.TryGetValue(fingerprint, out var paths))
                        matchesByFingerprint[fingerprint] = paths = [];
                    paths.Add(fullFile);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or PathTooLongException)
                {
                    diagnostics.Add($"Skipped candidate '{fullFile}' during fingerprint verification: {error.Message}");
                }
            }
        }
    }

    private static AssetRelocationCommitResult Abort(
        ExternalAssetManifest originalManifest,
        AssetRelocationCommitFailureReason reason,
        IReadOnlyList<AssetRelocationCommitFailure> failures,
        string message)
        => new(
            Committed: false,
            FailureReason: reason,
            ResultingManifest: originalManifest,
            AppliedAssetIds: Array.Empty<StableAssetId>(),
            Failures: failures,
            DiagnosticMessage: message);
}
