// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Lifecycle state of a sensitive-action confirmation challenge.
/// </summary>
public enum McpConfirmationState
{
    Pending = 0,
    Approved = 1,
    Denied = 2,
    Consumed = 3,
    Expired = 4,
    Cancelled = 5
}

/// <summary>
/// Public non-secret metadata describing a confirmation challenge.
/// Never carries the plaintext approval token.
/// </summary>
public sealed record McpConfirmationChallenge(
    string ChallengeId,
    string SessionId,
    string CallerId,
    string ToolName,
    McpToolVersion ToolVersion,
    string CanonicalArgumentsHash,
    string? DocumentId,
    long? ExpectedRevision,
    CommandScopeSet RequiredScopes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    McpConfirmationState State,
    string? DecisionBy = null,
    string? DecisionReason = null);

/// <summary>
/// Context binding verified when creating or consuming a confirmation challenge.
/// </summary>
public sealed record McpConfirmationRequestBinding(
    string SessionId,
    string CallerId,
    string ToolName,
    McpToolVersion ToolVersion,
    string CanonicalArgumentsHash,
    string? DocumentId,
    long? ExpectedRevision,
    CommandScopeSet RequiredScopes);

/// <summary>
/// Result returned to the trusted host when approving a confirmation challenge.
/// </summary>
public sealed record McpConfirmationApprovalResult(
    bool Succeeded,
    McpConfirmationChallenge? Challenge,
    string? PlaintextToken,
    McpError? Error)
{
    public static McpConfirmationApprovalResult Success(McpConfirmationChallenge challenge, string plaintextToken) =>
        new(true, challenge, plaintextToken, null);

    public static McpConfirmationApprovalResult Failure(McpError error, McpConfirmationChallenge? challenge = null) =>
        new(false, challenge, null, error);
}

/// <summary>
/// Result returned to the trusted host when denying or cancelling a confirmation challenge.
/// </summary>
public sealed record McpConfirmationDecisionResult(
    bool Succeeded,
    McpConfirmationChallenge? Challenge,
    McpError? Error)
{
    public static McpConfirmationDecisionResult Success(McpConfirmationChallenge challenge) =>
        new(true, challenge, null);

    public static McpConfirmationDecisionResult Failure(McpError error, McpConfirmationChallenge? challenge = null) =>
        new(false, challenge, error);
}

/// <summary>
/// Client/dispatcher-facing capability that can only issue pending challenges and atomically consume
/// host-approved tokens. Intentionally excludes host Approve/Deny operations.
/// </summary>
public interface IMcpConfirmationChallengeGate
{
    McpConfirmationChallenge CreateChallenge(McpConfirmationRequestBinding binding, TimeSpan? ttl = null);

    bool TryCreateChallenge(
        McpConfirmationRequestBinding binding,
        out McpConfirmationChallenge? challenge,
        out McpError? error,
        TimeSpan? ttl = null);

    bool TryConsumeApprovedToken(
        string challengeId,
        string plaintextToken,
        McpConfirmationRequestBinding expectedBinding,
        out McpConfirmationChallenge? consumedChallenge,
        out McpError? error);

    bool TryGetChallenge(string challengeId, out McpConfirmationChallenge? challenge);
}

/// <summary>
/// Host-only authority capable of approving, denying, or cancelling pending confirmation challenges.
/// </summary>
public interface IMcpConfirmationHostAuthority
{
    McpConfirmationApprovalResult Approve(string challengeId, string approverId);
    McpConfirmationDecisionResult Deny(string challengeId, string approverId, string? reason = null);
    McpConfirmationDecisionResult Cancel(string challengeId, string? reason = null);
    int CancelForSession(string sessionId, string? reason = null);
    bool TryGetChallenge(string challengeId, out McpConfirmationChallenge? challenge);
}

/// <summary>
/// Thread-safe store separating untrusted challenge creation from trusted host approval/denial.
/// Issues 256-bit CSPRNG one-time tokens on host approval, retains only SHA-256 token digests,
/// verifies tokens via <see cref="CryptographicOperations.FixedTimeEquals"/>, and enforces atomic
/// single-use consumption with strict binding, expiry, cancellation, and tamper rejection.
/// </summary>
public sealed class McpConfirmationTokenStore : IMcpConfirmationChallengeGate, IMcpConfirmationHostAuthority
{
    public const int TokenByteLength = 32;
    public const int ChallengeIdByteLength = 16;
    public const int DefaultMaxTerminalEntries = 1024;
    public const int DefaultMaxActiveChallenges = 256;
    public const int DefaultMaxActiveChallengesPerSession = 64;
    public static readonly TimeSpan DefaultChallengeTtl = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MinChallengeTtl = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxChallengeTtl = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ChallengeEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activeCountBySession = new(StringComparer.Ordinal);
    private readonly PriorityQueue<string, (long ExpiresAtTicks, long Sequence)> _expirationQueue = new();
    private readonly LinkedList<string> _terminalEvictionOrder = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _defaultTtl;
    private readonly int _maxTerminalEntries;
    private readonly int _maxActiveChallenges;
    private readonly int _maxActiveChallengesPerSession;
    private int _activeCount;
    private int _terminalCount;
    private long _nextSequence;

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _activeCount;
            }
        }
    }

    public int TrackedEntryCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public McpConfirmationTokenStore(
        TimeProvider? timeProvider = null,
        TimeSpan? defaultTtl = null,
        int maxTerminalEntries = DefaultMaxTerminalEntries,
        int maxActiveChallenges = DefaultMaxActiveChallenges,
        int maxActiveChallengesPerSession = DefaultMaxActiveChallengesPerSession)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        TimeSpan resolvedTtl = defaultTtl ?? DefaultChallengeTtl;
        if (resolvedTtl < MinChallengeTtl || resolvedTtl > MaxChallengeTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultTtl),
                resolvedTtl,
                $"Challenge TTL must be between {MinChallengeTtl} and {MaxChallengeTtl}.");
        }

        if (maxTerminalEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(maxTerminalEntries), maxTerminalEntries, "MaxTerminalEntries must be at least 1.");
        if (maxActiveChallenges < 1)
            throw new ArgumentOutOfRangeException(nameof(maxActiveChallenges), maxActiveChallenges, "MaxActiveChallenges must be at least 1.");
        if (maxActiveChallengesPerSession < 1)
            throw new ArgumentOutOfRangeException(nameof(maxActiveChallengesPerSession), maxActiveChallengesPerSession, "MaxActiveChallengesPerSession must be at least 1.");

        _defaultTtl = resolvedTtl;
        _maxTerminalEntries = maxTerminalEntries;
        _maxActiveChallenges = maxActiveChallenges;
        _maxActiveChallengesPerSession = maxActiveChallengesPerSession;
    }

    /// <summary>
    /// Returns a narrow capability view exposing only challenge creation and token consumption.
    /// </summary>
    public IMcpConfirmationChallengeGate AsClientGate() => new ClientGateView(this);

    /// <summary>
    /// Returns a host-only capability view for approving, denying, or cancelling challenges.
    /// </summary>
    public IMcpConfirmationHostAuthority AsHostAuthority() => new HostAuthorityView(this);

    public McpConfirmationChallenge CreateChallenge(McpConfirmationRequestBinding binding, TimeSpan? ttl = null)
    {
        if (!TryCreateChallenge(binding, out McpConfirmationChallenge? challenge, out McpError? error, ttl))
            throw new InvalidOperationException(error!.Message);

        return challenge!;
    }

    public bool TryCreateChallenge(
        McpConfirmationRequestBinding binding,
        out McpConfirmationChallenge? challenge,
        out McpError? error,
        TimeSpan? ttl = null)
    {
        ValidateBinding(binding);

        TimeSpan effectiveTtl = ttl ?? _defaultTtl;
        if (effectiveTtl < MinChallengeTtl || effectiveTtl > MaxChallengeTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttl),
                effectiveTtl,
                $"Challenge TTL must be between {MinChallengeTtl} and {MaxChallengeTtl}.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now + effectiveTtl;

        lock (_gate)
        {
            SweepExpiredLocked(now);

            _activeCountBySession.TryGetValue(binding.SessionId, out int sessionActive);
            if (_activeCount >= _maxActiveChallenges)
            {
                string data = McpError.BuildJsonObject(writer =>
                {
                    writer.WriteString("scope", "global");
                    writer.WriteNumber("activeChallenges", _activeCount);
                    writer.WriteNumber("maxActiveChallenges", _maxActiveChallenges);
                    writer.WriteNumber("sessionActiveChallenges", sessionActive);
                    writer.WriteNumber("maxActiveChallengesPerSession", _maxActiveChallengesPerSession);
                });
                challenge = null;
                error = new McpError(
                    McpErrorCode.ConfirmationLimitExceeded,
                    $"Active confirmation challenge limit ({_maxActiveChallenges}) has been reached.",
                    data);
                return false;
            }

            if (sessionActive >= _maxActiveChallengesPerSession)
            {
                string data = McpError.BuildJsonObject(writer =>
                {
                    writer.WriteString("scope", "session");
                    writer.WriteString("sessionId", binding.SessionId);
                    writer.WriteNumber("activeChallenges", _activeCount);
                    writer.WriteNumber("maxActiveChallenges", _maxActiveChallenges);
                    writer.WriteNumber("sessionActiveChallenges", sessionActive);
                    writer.WriteNumber("maxActiveChallengesPerSession", _maxActiveChallengesPerSession);
                });
                challenge = null;
                error = new McpError(
                    McpErrorCode.ConfirmationLimitExceeded,
                    $"Session '{binding.SessionId}' has reached the active confirmation challenge limit ({_maxActiveChallengesPerSession}).",
                    data);
                return false;
            }

            string challengeId = GenerateChallengeId();
            long sequence = ++_nextSequence;
            var entry = new ChallengeEntry(challengeId, binding, now, expiresAt, sequence);
            _entries.Add(challengeId, entry);
            _activeCount++;
            _activeCountBySession[binding.SessionId] = sessionActive + 1;
            _expirationQueue.Enqueue(challengeId, (expiresAt.UtcTicks, sequence));
            CompactExpirationQueueIfNeededLocked();

            challenge = entry.ToSnapshot();
            error = null;
            return true;
        }
    }

    public McpConfirmationApprovalResult Approve(string challengeId, string approverId)
    {
        if (string.IsNullOrWhiteSpace(challengeId))
        {
            return McpConfirmationApprovalResult.Failure(
                new McpError(McpErrorCode.ConfirmationInvalid, "Confirmation challengeId must not be empty."));
        }

        if (string.IsNullOrWhiteSpace(approverId))
            throw new ArgumentException("ApproverId must not be empty.", nameof(approverId));

        DateTimeOffset now = _timeProvider.GetUtcNow();
        Span<byte> rawTokenBytes = stackalloc byte[TokenByteLength];

        lock (_gate)
        {
            if (!_entries.TryGetValue(challengeId, out ChallengeEntry? entry))
            {
                return McpConfirmationApprovalResult.Failure(
                    new McpError(McpErrorCode.ConfirmationInvalid, $"Unknown confirmation challenge '{challengeId}'."));
            }

            if (TransitionIfExpiredLocked(entry, now))
            {
                return McpConfirmationApprovalResult.Failure(
                    new McpError(McpErrorCode.ConfirmationExpired, $"Confirmation challenge '{challengeId}' has expired."),
                    entry.ToSnapshot());
            }

            if (entry.State != McpConfirmationState.Pending)
            {
                return McpConfirmationApprovalResult.Failure(
                    CreateNonPendingApprovalError(entry),
                    entry.ToSnapshot());
            }

            RandomNumberGenerator.Fill(rawTokenBytes);
            string plaintextToken = Convert.ToHexStringLower(rawTokenBytes);
            CryptographicOperations.ZeroMemory(rawTokenBytes);

            byte[] tokenUtf8 = Encoding.UTF8.GetBytes(plaintextToken);
            byte[] tokenSha256 = SHA256.HashData(tokenUtf8);
            CryptographicOperations.ZeroMemory(tokenUtf8);

            entry.MarkApproved(tokenSha256, approverId.Trim());
            return McpConfirmationApprovalResult.Success(entry.ToSnapshot(), plaintextToken);
        }
    }

    public McpConfirmationDecisionResult Deny(string challengeId, string approverId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(challengeId))
        {
            return McpConfirmationDecisionResult.Failure(
                new McpError(McpErrorCode.ConfirmationInvalid, "Confirmation challengeId must not be empty."));
        }

        if (string.IsNullOrWhiteSpace(approverId))
            throw new ArgumentException("ApproverId must not be empty.", nameof(approverId));

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(challengeId, out ChallengeEntry? entry))
            {
                return McpConfirmationDecisionResult.Failure(
                    new McpError(McpErrorCode.ConfirmationInvalid, $"Unknown confirmation challenge '{challengeId}'."));
            }

            if (TransitionIfExpiredLocked(entry, now))
            {
                return McpConfirmationDecisionResult.Failure(
                    new McpError(McpErrorCode.ConfirmationExpired, $"Confirmation challenge '{challengeId}' has expired."),
                    entry.ToSnapshot());
            }

            if (entry.State is McpConfirmationState.Pending or McpConfirmationState.Approved)
            {
                MarkEntryTerminalLocked(entry, McpConfirmationState.Denied, approverId.Trim(), reason ?? "Denied by host.");
                return McpConfirmationDecisionResult.Success(entry.ToSnapshot());
            }

            return McpConfirmationDecisionResult.Failure(
                CreateNonPendingApprovalError(entry),
                entry.ToSnapshot());
        }
    }

    public McpConfirmationDecisionResult Cancel(string challengeId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(challengeId))
        {
            return McpConfirmationDecisionResult.Failure(
                new McpError(McpErrorCode.ConfirmationInvalid, "Confirmation challengeId must not be empty."));
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(challengeId, out ChallengeEntry? entry))
            {
                return McpConfirmationDecisionResult.Failure(
                    new McpError(McpErrorCode.ConfirmationInvalid, $"Unknown confirmation challenge '{challengeId}'."));
            }

            if (TransitionIfExpiredLocked(entry, now))
            {
                return McpConfirmationDecisionResult.Failure(
                    new McpError(McpErrorCode.ConfirmationExpired, $"Confirmation challenge '{challengeId}' has expired."),
                    entry.ToSnapshot());
            }

            if (entry.State is McpConfirmationState.Pending or McpConfirmationState.Approved)
            {
                MarkEntryTerminalLocked(entry, McpConfirmationState.Cancelled, decisionBy: null, reason ?? "Cancelled by host.");
                return McpConfirmationDecisionResult.Success(entry.ToSnapshot());
            }

            return McpConfirmationDecisionResult.Failure(
                CreateNonPendingApprovalError(entry),
                entry.ToSnapshot());
        }
    }

    public int CancelForSession(string sessionId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return 0;

        DateTimeOffset now = _timeProvider.GetUtcNow();
        int cancelled = 0;

        lock (_gate)
        {
            foreach (ChallengeEntry entry in _entries.Values)
            {
                if (!string.Equals(entry.Binding.SessionId, sessionId, StringComparison.Ordinal))
                    continue;

                if (TransitionIfExpiredLocked(entry, now, evictImmediately: false))
                    continue;

                if (entry.State is McpConfirmationState.Pending or McpConfirmationState.Approved)
                {
                    MarkEntryTerminalLocked(
                        entry,
                        McpConfirmationState.Cancelled,
                        decisionBy: null,
                        reason ?? "Session closed or policy changed.",
                        evictImmediately: false);
                    cancelled++;
                }
            }

            EvictExcessTerminalEntriesLocked();
        }

        return cancelled;
    }

    public bool TryConsumeApprovedToken(
        string challengeId,
        string plaintextToken,
        McpConfirmationRequestBinding expectedBinding,
        out McpConfirmationChallenge? consumedChallenge,
        out McpError? error)
    {
        consumedChallenge = null;
        ValidateBinding(expectedBinding);

        if (string.IsNullOrWhiteSpace(challengeId) || string.IsNullOrWhiteSpace(plaintextToken))
        {
            error = new McpError(McpErrorCode.ConfirmationInvalid, "Confirmation challengeId and token must be non-empty.");
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        byte[] candidateUtf8 = Encoding.UTF8.GetBytes(plaintextToken);
        byte[] candidateSha256 = SHA256.HashData(candidateUtf8);
        CryptographicOperations.ZeroMemory(candidateUtf8);

        try
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(challengeId, out ChallengeEntry? entry))
                {
                    error = new McpError(McpErrorCode.ConfirmationInvalid, $"Confirmation challenge '{challengeId}' is invalid.");
                    return false;
                }

                if (TransitionIfExpiredLocked(entry, now))
                {
                    error = new McpError(McpErrorCode.ConfirmationExpired, $"Confirmation challenge '{challengeId}' has expired.");
                    return false;
                }

                switch (entry.State)
                {
                    case McpConfirmationState.Pending:
                        error = new McpError(McpErrorCode.ConfirmationPending, $"Confirmation challenge '{challengeId}' has not been approved by the host.");
                        return false;

                    case McpConfirmationState.Denied:
                        error = new McpError(McpErrorCode.ConfirmationDenied, $"Confirmation challenge '{challengeId}' was denied by the host.");
                        return false;

                    case McpConfirmationState.Cancelled:
                        error = new McpError(McpErrorCode.ConfirmationCancelled, $"Confirmation challenge '{challengeId}' was cancelled.");
                        return false;

                    case McpConfirmationState.Expired:
                        error = new McpError(McpErrorCode.ConfirmationExpired, $"Confirmation challenge '{challengeId}' has expired.");
                        return false;

                    case McpConfirmationState.Consumed:
                        error = new McpError(McpErrorCode.ConfirmationAlreadyConsumed, $"Confirmation challenge '{challengeId}' has already been consumed.");
                        return false;

                    case McpConfirmationState.Approved:
                        break;

                    default:
                        error = new McpError(McpErrorCode.ConfirmationInvalid, $"Confirmation challenge '{challengeId}' is in an unexpected state.");
                        return false;
                }

                if (entry.TokenSha256 is null ||
                    !CryptographicOperations.FixedTimeEquals(entry.TokenSha256, candidateSha256))
                {
                    error = new McpError(McpErrorCode.ConfirmationInvalid, "Confirmation token verification failed.");
                    return false;
                }

                if (!MatchesBinding(entry.Binding, expectedBinding))
                {
                    error = new McpError(
                        McpErrorCode.ConfirmationInvalid,
                        "Confirmation token does not match the bound session, caller, tool, version, revision, or canonical arguments.");
                    return false;
                }

                MarkEntryTerminalLocked(entry, McpConfirmationState.Consumed, entry.DecisionBy, "Consumed.");
                consumedChallenge = entry.ToSnapshot();
                error = null;
                return true;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidateSha256);
        }
    }

    public bool TryGetChallenge(string challengeId, out McpConfirmationChallenge? challenge)
    {
        if (string.IsNullOrWhiteSpace(challengeId))
        {
            challenge = null;
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(challengeId, out ChallengeEntry? entry))
            {
                challenge = null;
                return false;
            }

            TransitionIfExpiredLocked(entry, now);
            challenge = entry.ToSnapshot();
            return true;
        }
    }

    private void SweepExpiredLocked(DateTimeOffset now)
    {
        long nowTicks = now.UtcTicks;
        while (_expirationQueue.TryPeek(out string? candidateId, out (long ExpiresAtTicks, long Sequence) priority) &&
               priority.ExpiresAtTicks <= nowTicks)
        {
            _expirationQueue.Dequeue();
            if (!_entries.TryGetValue(candidateId, out ChallengeEntry? entry))
                continue;

            TransitionIfExpiredLocked(entry, now, evictImmediately: false);
        }

        EvictExcessTerminalEntriesLocked();
    }

    private void CompactExpirationQueueIfNeededLocked()
    {
        int threshold = Math.Max(_maxActiveChallenges * 4, 256);
        if (_expirationQueue.Count <= threshold)
            return;

        _expirationQueue.Clear();
        foreach (ChallengeEntry entry in _entries.Values)
        {
            if (entry.State is McpConfirmationState.Pending or McpConfirmationState.Approved)
                _expirationQueue.Enqueue(entry.ChallengeId, (entry.ExpiresAtUtc.UtcTicks, entry.Sequence));
        }
    }

    private bool TransitionIfExpiredLocked(ChallengeEntry entry, DateTimeOffset now, bool evictImmediately = true)
    {
        if (entry.State is McpConfirmationState.Pending or McpConfirmationState.Approved &&
            now >= entry.ExpiresAtUtc)
        {
            MarkEntryTerminalLocked(entry, McpConfirmationState.Expired, decisionBy: null, "Expired.", evictImmediately);
            return true;
        }

        return entry.State == McpConfirmationState.Expired;
    }

    private void MarkEntryTerminalLocked(
        ChallengeEntry entry,
        McpConfirmationState terminalState,
        string? decisionBy,
        string? reason,
        bool evictImmediately = true)
    {
        bool wasActive = entry.State is McpConfirmationState.Pending or McpConfirmationState.Approved;
        entry.MarkTerminal(terminalState, decisionBy, reason);
        if (wasActive)
        {
            _activeCount--;
            DecrementSessionActiveCountLocked(entry.Binding.SessionId);
        }

        TrackTerminalEvictionLocked(entry, evictImmediately);
    }

    private void DecrementSessionActiveCountLocked(string sessionId)
    {
        if (_activeCountBySession.TryGetValue(sessionId, out int count))
        {
            if (count <= 1)
                _activeCountBySession.Remove(sessionId);
            else
                _activeCountBySession[sessionId] = count - 1;
        }
    }

    private void TrackTerminalEvictionLocked(ChallengeEntry entry, bool evictImmediately = true)
    {
        if (entry.TrackedInTerminalQueue)
            return;

        entry.TrackedInTerminalQueue = true;
        _terminalEvictionOrder.AddLast(entry.ChallengeId);
        _terminalCount++;

        if (evictImmediately)
            EvictExcessTerminalEntriesLocked();
    }

    private void EvictExcessTerminalEntriesLocked()
    {
        while (_terminalCount > _maxTerminalEntries && _terminalEvictionOrder.First is { } oldestNode)
        {
            string oldestId = oldestNode.Value;
            _terminalEvictionOrder.RemoveFirst();
            if (_entries.Remove(oldestId))
                _terminalCount--;
        }
    }

    private static bool MatchesBinding(McpConfirmationRequestBinding expected, McpConfirmationRequestBinding actual)
    {
        if (!string.Equals(expected.SessionId, actual.SessionId, StringComparison.Ordinal) ||
            !string.Equals(expected.CallerId, actual.CallerId, StringComparison.Ordinal) ||
            !string.Equals(expected.ToolName, actual.ToolName, StringComparison.Ordinal) ||
            expected.ToolVersion != actual.ToolVersion ||
            !string.Equals(expected.DocumentId, actual.DocumentId, StringComparison.Ordinal) ||
            expected.ExpectedRevision != actual.ExpectedRevision ||
            !expected.RequiredScopes.Equals(actual.RequiredScopes))
        {
            return false;
        }

        byte[] expectedHashBytes = Encoding.UTF8.GetBytes(expected.CanonicalArgumentsHash);
        byte[] actualHashBytes = Encoding.UTF8.GetBytes(actual.CanonicalArgumentsHash);
        return expectedHashBytes.Length == actualHashBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedHashBytes, actualHashBytes);
    }

    private static McpError CreateNonPendingApprovalError(ChallengeEntry entry) =>
        entry.State switch
        {
            McpConfirmationState.Approved => new McpError(McpErrorCode.ConfirmationInvalid, $"Confirmation challenge '{entry.ChallengeId}' was already approved."),
            McpConfirmationState.Denied => new McpError(McpErrorCode.ConfirmationDenied, $"Confirmation challenge '{entry.ChallengeId}' was already denied."),
            McpConfirmationState.Cancelled => new McpError(McpErrorCode.ConfirmationCancelled, $"Confirmation challenge '{entry.ChallengeId}' was already cancelled."),
            McpConfirmationState.Consumed => new McpError(McpErrorCode.ConfirmationAlreadyConsumed, $"Confirmation challenge '{entry.ChallengeId}' was already consumed."),
            McpConfirmationState.Expired => new McpError(McpErrorCode.ConfirmationExpired, $"Confirmation challenge '{entry.ChallengeId}' has expired."),
            _ => new McpError(McpErrorCode.ConfirmationInvalid, $"Confirmation challenge '{entry.ChallengeId}' is not pending.")
        };

    private static void ValidateBinding(McpConfirmationRequestBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (string.IsNullOrWhiteSpace(binding.SessionId))
            throw new ArgumentException("SessionId must not be empty.", nameof(binding));
        if (string.IsNullOrWhiteSpace(binding.CallerId))
            throw new ArgumentException("CallerId must not be empty.", nameof(binding));
        if (string.IsNullOrWhiteSpace(binding.ToolName))
            throw new ArgumentException("ToolName must not be empty.", nameof(binding));
        if (string.IsNullOrWhiteSpace(binding.CanonicalArgumentsHash))
            throw new ArgumentException("CanonicalArgumentsHash must not be empty.", nameof(binding));
        ArgumentNullException.ThrowIfNull(binding.RequiredScopes);
    }

    private static string GenerateChallengeId()
    {
        Span<byte> bytes = stackalloc byte[ChallengeIdByteLength];
        RandomNumberGenerator.Fill(bytes);
        string id = "chl_" + Convert.ToHexStringLower(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        return id;
    }

    private sealed class ChallengeEntry
    {
        public string ChallengeId { get; }
        public McpConfirmationRequestBinding Binding { get; }
        public DateTimeOffset CreatedAtUtc { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public long Sequence { get; }
        public McpConfirmationState State { get; private set; }
        public byte[]? TokenSha256 { get; private set; }
        public string? DecisionBy { get; private set; }
        public string? DecisionReason { get; private set; }
        public bool TrackedInTerminalQueue { get; set; }

        public ChallengeEntry(
            string challengeId,
            McpConfirmationRequestBinding binding,
            DateTimeOffset createdAtUtc,
            DateTimeOffset expiresAtUtc,
            long sequence)
        {
            ChallengeId = challengeId;
            Binding = binding;
            CreatedAtUtc = createdAtUtc;
            ExpiresAtUtc = expiresAtUtc;
            Sequence = sequence;
            State = McpConfirmationState.Pending;
        }

        public void MarkApproved(byte[] tokenSha256, string approverId)
        {
            TokenSha256 = tokenSha256;
            DecisionBy = approverId;
            DecisionReason = "Approved by host.";
            State = McpConfirmationState.Approved;
        }

        public void MarkTerminal(McpConfirmationState terminalState, string? decisionBy, string? reason)
        {
            if (TokenSha256 is not null)
            {
                CryptographicOperations.ZeroMemory(TokenSha256);
                TokenSha256 = null;
            }

            DecisionBy = decisionBy;
            DecisionReason = reason;
            State = terminalState;
        }

        public McpConfirmationChallenge ToSnapshot() =>
            new(
                ChallengeId,
                Binding.SessionId,
                Binding.CallerId,
                Binding.ToolName,
                Binding.ToolVersion,
                Binding.CanonicalArgumentsHash,
                Binding.DocumentId,
                Binding.ExpectedRevision,
                Binding.RequiredScopes,
                CreatedAtUtc,
                ExpiresAtUtc,
                State,
                DecisionBy,
                DecisionReason);
    }

    private sealed class ClientGateView(McpConfirmationTokenStore inner) : IMcpConfirmationChallengeGate
    {
        public McpConfirmationChallenge CreateChallenge(McpConfirmationRequestBinding binding, TimeSpan? ttl = null) =>
            inner.CreateChallenge(binding, ttl);

        public bool TryCreateChallenge(
            McpConfirmationRequestBinding binding,
            out McpConfirmationChallenge? challenge,
            out McpError? error,
            TimeSpan? ttl = null) =>
            inner.TryCreateChallenge(binding, out challenge, out error, ttl);

        public bool TryConsumeApprovedToken(
            string challengeId,
            string plaintextToken,
            McpConfirmationRequestBinding expectedBinding,
            out McpConfirmationChallenge? consumedChallenge,
            out McpError? error) =>
            inner.TryConsumeApprovedToken(challengeId, plaintextToken, expectedBinding, out consumedChallenge, out error);

        public bool TryGetChallenge(string challengeId, out McpConfirmationChallenge? challenge) =>
            inner.TryGetChallenge(challengeId, out challenge);
    }

    private sealed class HostAuthorityView(McpConfirmationTokenStore inner) : IMcpConfirmationHostAuthority
    {
        public McpConfirmationApprovalResult Approve(string challengeId, string approverId) =>
            inner.Approve(challengeId, approverId);

        public McpConfirmationDecisionResult Deny(string challengeId, string approverId, string? reason = null) =>
            inner.Deny(challengeId, approverId, reason);

        public McpConfirmationDecisionResult Cancel(string challengeId, string? reason = null) =>
            inner.Cancel(challengeId, reason);

        public int CancelForSession(string sessionId, string? reason = null) =>
            inner.CancelForSession(sessionId, reason);

        public bool TryGetChallenge(string challengeId, out McpConfirmationChallenge? challenge) =>
            inner.TryGetChallenge(challengeId, out challenge);
    }
}
