// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;

namespace Yukiori.Application.Commands;

/// <summary>
/// Stable protocol-level error codes returned in command results and stream replay responses.
/// </summary>
public enum CommandErrorCode
{
    None = 0,
    InvalidEnvelope = 1,
    UnsupportedProtocolVersion = 2,
    InvalidPayload = 3,
    DuplicateJsonKey = 4,
    PayloadDepthLimitExceeded = 5,
    PayloadSizeLimitExceeded = 6,
    Unauthorized = 7,
    IdempotencyConflict = 8,
    RevisionConflict = 9,
    CommandNotFound = 10,
    ExecutionFailed = 11,
    Cancelled = 12,
    SnapshotResyncRequired = 13
}

/// <summary>
/// Immutable structured error payload carried by failed command receipts and stream gaps.
/// </summary>
public sealed class CommandError : IEquatable<CommandError>
{
    public CommandErrorCode Code { get; }
    public string Message { get; }
    public string? Details { get; }

    public CommandError(CommandErrorCode code, string message, string? details = null)
    {
        if (code == CommandErrorCode.None)
            throw new ArgumentOutOfRangeException(nameof(code), "CommandError requires a non-None error code.");
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("CommandError message must not be blank.", nameof(message));

        Code = code;
        Message = message;
        Details = details;
    }

    public bool Equals(CommandError? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;

        return Code == other.Code
            && string.Equals(Message, other.Message, StringComparison.Ordinal)
            && string.Equals(Details, other.Details, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as CommandError);

    public override int GetHashCode() =>
        HashCode.Combine(
            Code,
            StringComparer.Ordinal.GetHashCode(Message),
            Details is null ? 0 : StringComparer.Ordinal.GetHashCode(Details));

    public override string ToString() => Details is null ? $"{Code}: {Message}" : $"{Code}: {Message} ({Details})";
}

/// <summary>Stable wire scope names shared by command hosts and authorization policies.</summary>
public static class CommandScopes
{
    public const string CharacterRead = "character.read";
    public const string CharacterWrite = "character.write";
    public const string MotionRead = "motion.read";
    public const string MotionWrite = "motion.write";
    public const string CameraRead = "camera.read";
    public const string CameraWrite = "camera.write";
    public const string LightingRead = "lighting.read";
    public const string LightingWrite = "lighting.write";
    public const string SceneRead = "scene.read";
    public const string SceneWrite = "scene.write";
    public const string ExportRun = "export.run";
}

/// <summary>
/// Immutable, deduplicated, ordinal-sorted set of authorization scopes attached to a command caller.
/// </summary>
public sealed class CommandScopeSet : IEquatable<CommandScopeSet>
{
    private readonly string[] _scopes;
    private readonly ReadOnlyCollection<string> _readOnlyScopes;

    public static CommandScopeSet Empty { get; } = new([]);

    private CommandScopeSet(string[] sortedUniqueScopes)
    {
        _scopes = sortedUniqueScopes;
        _readOnlyScopes = Array.AsReadOnly(_scopes);
    }

    public IReadOnlyList<string> Scopes => _readOnlyScopes;
    public int Count => _scopes.Length;
    public bool IsEmpty => _scopes.Length == 0;

    public static CommandScopeSet From(IEnumerable<string>? scopes)
    {
        if (scopes is null)
            return Empty;

        var unique = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string scope in scopes)
        {
            if (string.IsNullOrWhiteSpace(scope))
                throw new ArgumentException("Command scope entries must not be null or whitespace.", nameof(scopes));

            unique.Add(scope.Trim());
        }

        if (unique.Count == 0)
            return Empty;

        string[] array = new string[unique.Count];
        unique.CopyTo(array);
        return new CommandScopeSet(array);
    }

    public static CommandScopeSet Of(params string[] scopes) => From(scopes);

    public bool Contains(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || _scopes.Length == 0)
            return false;

        return Array.BinarySearch(_scopes, scope.Trim(), StringComparer.Ordinal) >= 0;
    }

    /// <summary>
    /// Returns true when this scope set includes every scope present in <paramref name="required"/>.
    /// </summary>
    public bool Covers(CommandScopeSet required)
    {
        ArgumentNullException.ThrowIfNull(required);
        if (required._scopes.Length == 0)
            return true;
        if (_scopes.Length < required._scopes.Length)
            return false;

        int i = 0;
        int j = 0;
        while (i < _scopes.Length && j < required._scopes.Length)
        {
            int cmp = StringComparer.Ordinal.Compare(_scopes[i], required._scopes[j]);
            if (cmp == 0)
            {
                i++;
                j++;
            }
            else if (cmp < 0)
            {
                i++;
            }
            else
            {
                return false;
            }
        }

        return j == required._scopes.Length;
    }

    public bool Equals(CommandScopeSet? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        if (_scopes.Length != other._scopes.Length)
            return false;

        for (int i = 0; i < _scopes.Length; i++)
        {
            if (!string.Equals(_scopes[i], other._scopes[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as CommandScopeSet);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(_scopes.Length);
        foreach (string scope in _scopes)
            hash.Add(scope, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public override string ToString() => string.Join(',', _scopes);
}

/// <summary>Actual workspace operation. A mixed history step may both restore and remove keys.</summary>
public readonly record struct CommandEditEffect(
    string? CommandName, string? AdditionalCommandName = null, bool Sensitive = false, bool TargetBound = true);

/// <summary>
/// Immutable incoming command request envelope carrying identity, authorization scopes, target revision, and JSON payload.
/// </summary>
public sealed class CommandEnvelope
{
    // Host-only guard. It is never a wire field or a permission supplied by a client.
    internal Action<CommandEditEffect>? EffectGuard { get; init; }

    /// <summary>Check the actual effect, once the workspace owner has resolved the edit or history entry.</summary>
    public void AuthorizeEffect(CommandEditEffect effect) => EffectGuard?.Invoke(effect);

    public CommandProtocolVersion ProtocolVersion { get; }
    public string CommandId { get; }
    public string CommandName { get; }
    public string CallerId { get; }
    public CommandScopeSet Scopes { get; }
    // Reconnection must constrain a new execution without changing the original request hash.
    internal string? ExplicitDocumentId { get; }
    internal string? RetryDocumentId { get; init; }
    public string? DocumentId => ExplicitDocumentId ?? RetryDocumentId;
    public long? ExpectedRevision { get; }
    public string PayloadJson { get; }
    public DateTimeOffset IssuedAtUtc { get; }

    public CommandEnvelope(
        CommandProtocolVersion protocolVersion,
        string commandId,
        string commandName,
        string callerId,
        CommandScopeSet? scopes = null,
        string? documentId = null,
        long? expectedRevision = null,
        string? payloadJson = null,
        DateTimeOffset? issuedAtUtc = null)
    {
        ProtocolVersion = protocolVersion;
        CommandId = commandId ?? string.Empty;
        CommandName = commandName ?? string.Empty;
        CallerId = callerId ?? string.Empty;
        Scopes = scopes ?? CommandScopeSet.Empty;
        ExplicitDocumentId = documentId;
        ExpectedRevision = expectedRevision;
        PayloadJson = payloadJson ?? "{}";
        IssuedAtUtc = issuedAtUtc ?? DateTimeOffset.UtcNow;
    }

    public bool TryValidate(out CommandError? error)
    {
        if (!ProtocolVersion.IsSupported)
        {
            error = new CommandError(
                CommandErrorCode.UnsupportedProtocolVersion,
                $"Command protocol version '{ProtocolVersion.WireFormat}' is not supported. Supported version is '{CommandProtocolVersion.V1WireFormat}'.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(CommandId))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "CommandId must not be empty.");
            return false;
        }

        if (ContainsUnpairedSurrogate(CommandId))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "CommandId contains an unpaired UTF-16 surrogate.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(CommandName))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "CommandName must not be empty.");
            return false;
        }

        if (ContainsUnpairedSurrogate(CommandName))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "CommandName contains an unpaired UTF-16 surrogate.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(CallerId))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "CallerId must not be empty.");
            return false;
        }

        if (ContainsUnpairedSurrogate(CallerId))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "CallerId contains an unpaired UTF-16 surrogate.");
            return false;
        }

        if (DocumentId is not null && string.IsNullOrWhiteSpace(DocumentId))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "DocumentId cannot be whitespace when provided.");
            return false;
        }

        if (DocumentId is not null && ContainsUnpairedSurrogate(DocumentId))
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "DocumentId contains an unpaired UTF-16 surrogate.");
            return false;
        }

        if (ExpectedRevision.HasValue && ExpectedRevision.Value < 0)
        {
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "ExpectedRevision cannot be negative.");
            return false;
        }

        error = null;
        return true;
    }

    internal static bool ContainsUnpairedSurrogate(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    return true;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Immutable command execution receipt frozen once committed to the idempotency ledger.
/// </summary>
public sealed class CommandResultEnvelope : IEquatable<CommandResultEnvelope>
{
    public CommandProtocolVersion ProtocolVersion { get; }
    public string CommandId { get; }
    public bool Succeeded { get; }
    public ProjectRevision? Revision { get; }
    public string? ResultJson { get; }
    public CommandError? Error { get; }
    public bool ReplayedFromLedger { get; }
    public DateTimeOffset CompletedAtUtc { get; }

    private CommandResultEnvelope(
        CommandProtocolVersion protocolVersion,
        string commandId,
        bool succeeded,
        ProjectRevision? revision,
        string? resultJson,
        CommandError? error,
        bool replayedFromLedger,
        DateTimeOffset completedAtUtc)
    {
        ProtocolVersion = protocolVersion;
        CommandId = commandId;
        Succeeded = succeeded;
        Revision = revision;
        ResultJson = resultJson;
        Error = error;
        ReplayedFromLedger = replayedFromLedger;
        CompletedAtUtc = completedAtUtc;
    }

    public static CommandResultEnvelope Success(
        CommandProtocolVersion protocolVersion,
        string commandId,
        ProjectRevision? revision,
        string? resultJson,
        DateTimeOffset completedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        return new CommandResultEnvelope(
            protocolVersion,
            commandId,
            succeeded: true,
            revision,
            resultJson,
            error: null,
            replayedFromLedger: false,
            completedAtUtc);
    }

    public static CommandResultEnvelope Failure(
        CommandProtocolVersion protocolVersion,
        string commandId,
        CommandError error,
        ProjectRevision? revision = null,
        DateTimeOffset? completedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(error);
        return new CommandResultEnvelope(
            protocolVersion,
            commandId,
            succeeded: false,
            revision,
            resultJson: null,
            error,
            replayedFromLedger: false,
            completedAtUtc ?? DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Returns a copy marked as replayed from the ledger while keeping all receipt semantics frozen.
    /// </summary>
    public CommandResultEnvelope WithReplayFlag()
    {
        if (ReplayedFromLedger)
            return this;

        return new CommandResultEnvelope(
            ProtocolVersion,
            CommandId,
            Succeeded,
            Revision,
            ResultJson,
            Error,
            replayedFromLedger: true,
            CompletedAtUtc);
    }

    public bool HasSameReceiptPayload(CommandResultEnvelope? other)
    {
        if (other is null)
            return false;

        return ProtocolVersion == other.ProtocolVersion
            && string.Equals(CommandId, other.CommandId, StringComparison.Ordinal)
            && Succeeded == other.Succeeded
            && Revision == other.Revision
            && string.Equals(ResultJson, other.ResultJson, StringComparison.Ordinal)
            && Equals(Error, other.Error)
            && CompletedAtUtc == other.CompletedAtUtc;
    }

    public bool Equals(CommandResultEnvelope? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;

        return HasSameReceiptPayload(other) && ReplayedFromLedger == other.ReplayedFromLedger;
    }

    public override bool Equals(object? obj) => Equals(obj as CommandResultEnvelope);

    public override int GetHashCode() =>
        HashCode.Combine(
            ProtocolVersion,
            StringComparer.Ordinal.GetHashCode(CommandId),
            Succeeded,
            Revision,
            ResultJson is null ? 0 : StringComparer.Ordinal.GetHashCode(ResultJson),
            Error,
            ReplayedFromLedger,
            CompletedAtUtc);
}
