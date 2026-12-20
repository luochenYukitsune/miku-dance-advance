// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application.Commands;

/// <summary>
/// Wire Protocol v1.0 constants, operation identifiers, and default resource limits
/// for cross-process NDJSON command transport.
/// </summary>
public static class CommandTransportProtocol
{
    public const string ProtocolVersion = CommandProtocolVersion.V1WireFormat;
    public const int DefaultMaxFrameBytes = CanonicalJsonOptions.DefaultMaxPayloadBytes;
    public const int DefaultMaxAuthFailures = 3;
    public const int DefaultMaxConcurrentSessions = 32;
    public const int DefaultMaxSubscriptionsPerSession = 8;
    public const int DefaultEventQueueCapacity = 128;
    public const int DefaultMaxReplayCount = 256;
    public const int DefaultTrackedCompletedIds = 4096;

    public static TimeSpan DefaultHandshakeTimeout { get; } = TimeSpan.FromSeconds(5);
    public static TimeSpan DefaultShutdownDrainTimeout { get; } = TimeSpan.FromSeconds(5);
    public static TimeSpan DefaultRequestTimeout { get; } = TimeSpan.FromSeconds(30);

    public static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };
}

/// <summary>
/// Wire Protocol v1.0 top-level frame discriminators.
/// </summary>
public static class CommandWireFrameTypes
{
    public const string Request = "request";
    public const string Response = "response";
    public const string Event = "event";
}

/// <summary>
/// Wire Protocol v1.0 operation names routed by <see cref="CommandIpcServer"/>.
/// </summary>
public static class CommandWireOps
{
    public const string Hello = "hello";
    public const string CommandSubmit = "command.submit";
    public const string CommandReceipt = "command.receipt";
    public const string EventsReplay = "events.replay";
    public const string EventsSubscribe = "events.subscribe";
    public const string EventsUnsubscribe = "events.unsubscribe";
    public const string Ping = "ping";
}

/// <summary>
/// Wire Protocol v1.0 event push kinds.
/// </summary>
public static class CommandWireEventKinds
{
    public const string Event = "event";
    public const string ResyncRequired = "resync_required";
}

/// <summary>
/// Wire Protocol v1.0 receipt lookup status strings.
/// </summary>
public static class CommandWireReceiptStatuses
{
    public const string Completed = "completed";
    public const string InFlight = "in_flight";
    public const string Pruned = "pruned";
    public const string NotFound = "not_found";
}

/// <summary>
/// Wire-level error codes covering all 13 non-<see cref="CommandErrorCode.None"/> protocol codes
/// plus transport-level failure codes.
/// </summary>
public static class CommandWireErrorCodes
{
    // Exact 1:1 mappings of all 13 non-None CommandErrorCode values.
    public const string InvalidEnvelope = nameof(CommandErrorCode.InvalidEnvelope);
    public const string UnsupportedProtocolVersion = nameof(CommandErrorCode.UnsupportedProtocolVersion);
    public const string InvalidPayload = nameof(CommandErrorCode.InvalidPayload);
    public const string DuplicateJsonKey = nameof(CommandErrorCode.DuplicateJsonKey);
    public const string PayloadDepthLimitExceeded = nameof(CommandErrorCode.PayloadDepthLimitExceeded);
    public const string PayloadSizeLimitExceeded = nameof(CommandErrorCode.PayloadSizeLimitExceeded);
    public const string Unauthorized = nameof(CommandErrorCode.Unauthorized);
    public const string IdempotencyConflict = nameof(CommandErrorCode.IdempotencyConflict);
    public const string RevisionConflict = nameof(CommandErrorCode.RevisionConflict);
    public const string CommandNotFound = nameof(CommandErrorCode.CommandNotFound);
    public const string ExecutionFailed = nameof(CommandErrorCode.ExecutionFailed);
    public const string Cancelled = nameof(CommandErrorCode.Cancelled);
    public const string SnapshotResyncRequired = nameof(CommandErrorCode.SnapshotResyncRequired);

    // Transport-layer error codes.
    public const string ProtocolError = "ProtocolError";
    public const string UnknownOperation = "UnknownOperation";
    public const string FrameTooLarge = "FrameTooLarge";
    public const string HandshakeRequired = "HandshakeRequired";
    public const string HandshakeTimeout = "HandshakeTimeout";
    public const string SubscriptionLimitExceeded = "SubscriptionLimitExceeded";
    public const string SubscriptionNotFound = "SubscriptionNotFound";
    public const string TransportClosed = "TransportClosed";
    public const string Timeout = "Timeout";
    public const string ServerShuttingDown = "ServerShuttingDown";

    public static string FromCommandErrorCode(CommandErrorCode code) => code switch
    {
        CommandErrorCode.InvalidEnvelope => InvalidEnvelope,
        CommandErrorCode.UnsupportedProtocolVersion => UnsupportedProtocolVersion,
        CommandErrorCode.InvalidPayload => InvalidPayload,
        CommandErrorCode.DuplicateJsonKey => DuplicateJsonKey,
        CommandErrorCode.PayloadDepthLimitExceeded => PayloadDepthLimitExceeded,
        CommandErrorCode.PayloadSizeLimitExceeded => PayloadSizeLimitExceeded,
        CommandErrorCode.Unauthorized => Unauthorized,
        CommandErrorCode.IdempotencyConflict => IdempotencyConflict,
        CommandErrorCode.RevisionConflict => RevisionConflict,
        CommandErrorCode.CommandNotFound => CommandNotFound,
        CommandErrorCode.ExecutionFailed => ExecutionFailed,
        CommandErrorCode.Cancelled => Cancelled,
        CommandErrorCode.SnapshotResyncRequired => SnapshotResyncRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "CommandErrorCode.None cannot be mapped to a wire error code.")
    };

    public static bool TryToCommandErrorCode(string? wireCode, out CommandErrorCode code)
    {
        if (string.IsNullOrWhiteSpace(wireCode))
        {
            code = CommandErrorCode.None;
            return false;
        }

        if (Enum.TryParse(wireCode, ignoreCase: false, out CommandErrorCode parsed) &&
            parsed != CommandErrorCode.None &&
            Enum.IsDefined(parsed))
        {
            code = parsed;
            return true;
        }

        code = CommandErrorCode.None;
        return false;
    }

    public static bool IsRetryable(CommandErrorCode code) => code switch
    {
        CommandErrorCode.RevisionConflict => true,
        CommandErrorCode.Cancelled => true,
        CommandErrorCode.SnapshotResyncRequired => true,
        _ => false
    };

    public static bool IsRetryableWireCode(string? wireCode) => wireCode switch
    {
        RevisionConflict => true,
        Cancelled => true,
        SnapshotResyncRequired => true,
        TransportClosed => true,
        Timeout => true,
        ServerShuttingDown => true,
        _ => false
    };

    public static CommandWireError FromCommandError(CommandError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new CommandWireError(
            FromCommandErrorCode(error.Code),
            error.Message,
            IsRetryable(error.Code),
            error.Details);
    }

    public static CommandError? TryToCommandError(CommandWireError? wireError)
    {
        if (wireError is null)
            return null;

        if (!TryToCommandErrorCode(wireError.Code, out CommandErrorCode code))
            return null;

        string message = string.IsNullOrWhiteSpace(wireError.Message) ? wireError.Code : wireError.Message;
        return new CommandError(code, message, wireError.Details);
    }
}

public sealed record CommandWireError(
    string Code,
    string Message,
    bool Retryable = false,
    string? Details = null);

public sealed record CommandWireRequestFrame(
    string Type,
    string Id,
    string Op,
    string ProtocolVersion,
    JsonElement? Body);

public sealed record CommandWireResponseFrame(
    string Type,
    string Id,
    bool Ok,
    JsonElement? Body = null,
    CommandWireError? Error = null);

public sealed record CommandWireEventFrame(
    string Type,
    string SubscriptionId,
    string Kind,
    CommandWireEventDto? Event = null,
    string? ResyncReason = null,
    long? LatestSequence = null,
    long? OldestRetainedSequence = null);

public sealed record CommandWireHelloRequest(
    string Token,
    string? ClientName = null,
    string? ClientVersion = null);

public sealed record CommandWireHelloResponse(
    string SessionId,
    string ProtocolVersion,
    string CallerId,
    IReadOnlyList<string> GrantedScopes,
    string DocumentId,
    long Revision,
    long LatestEventSequence)
{
    public string? RecoveryWindow { get; init; }
}

public sealed record CommandWireSubmitRequest(
    string CommandId,
    string CommandName,
    string? DocumentId = null,
    long? ExpectedRevision = null,
    JsonElement? Payload = null,
    IReadOnlyList<string>? RequestedScopes = null)
{
    public string? RetryDocumentId { get; init; }
    public string? RetryWindow { get; init; }
}

public sealed record CommandWireHead(string DocumentId, long Revision, long LatestEventSequence, string RecoveryWindow);

public sealed record CommandWireReceiptDto(
    string ProtocolVersion,
    string CommandId,
    bool Succeeded,
    string? DocumentId,
    long? Revision,
    bool ReplayedFromLedger,
    JsonElement? Result,
    CommandWireError? Error,
    DateTimeOffset CompletedAtUtc)
{
    // Historical results and current host state serve different purposes.
    public CommandWireHead? CurrentHead { get; init; }

    public static CommandWireReceiptDto FromEnvelope(CommandResultEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        JsonElement? resultElement = null;
        if (!string.IsNullOrWhiteSpace(envelope.ResultJson))
        {
            using JsonDocument doc = JsonDocument.Parse(envelope.ResultJson);
            resultElement = doc.RootElement.Clone();
        }

        return new CommandWireReceiptDto(
            envelope.ProtocolVersion.WireFormat,
            envelope.CommandId,
            envelope.Succeeded,
            envelope.Revision?.DocumentId,
            envelope.Revision?.Revision,
            envelope.ReplayedFromLedger,
            resultElement,
            envelope.Error is null ? null : CommandWireErrorCodes.FromCommandError(envelope.Error),
            envelope.CompletedAtUtc);
    }

    public CommandResultEnvelope ToEnvelope()
    {
        CommandProtocolVersion version = CommandProtocolVersion.TryParse(ProtocolVersion, out CommandProtocolVersion parsed)
            ? parsed
            : CommandProtocolVersion.V1;
        ProjectRevision? projectRevision = !string.IsNullOrWhiteSpace(DocumentId) && Revision.HasValue && Revision.Value >= 0
            ? new ProjectRevision(DocumentId, Revision.Value)
            : null;

        CommandResultEnvelope result;
        if (Succeeded)
        {
            string? resultJson = Result.HasValue && Result.Value.ValueKind != JsonValueKind.Undefined
                ? Result.Value.GetRawText()
                : null;
            result = CommandResultEnvelope.Success(version, CommandId, projectRevision, resultJson, CompletedAtUtc);
        }
        else
        {
            CommandError error = CommandWireErrorCodes.TryToCommandError(Error)
                ?? new CommandError(
                    CommandErrorCode.ExecutionFailed,
                    string.IsNullOrWhiteSpace(Error?.Message) ? "Command failed." : Error!.Message,
                    Error?.Details);
            result = CommandResultEnvelope.Failure(version, CommandId, error, projectRevision, CompletedAtUtc);
        }

        return ReplayedFromLedger ? result.WithReplayFlag() : result;
    }
}

public sealed record CommandWireReceiptRequest(string CommandId);

public sealed record CommandWireReceiptResponse(
    string CommandId,
    bool Found,
    bool Pruned,
    string Status,
    CommandWireReceiptDto? Receipt = null);

public sealed record CommandWireEventDto(
    long Sequence,
    string CommandId,
    string CommandName,
    string DocumentId,
    long Revision,
    string MutationKind,
    JsonElement? Payload,
    DateTimeOffset OccurredAtUtc)
{
    public static CommandWireEventDto FromEvent(CommandEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        JsonElement? payloadElement = null;
        if (!string.IsNullOrWhiteSpace(evt.PayloadJson))
        {
            using JsonDocument doc = JsonDocument.Parse(evt.PayloadJson);
            payloadElement = doc.RootElement.Clone();
        }

        return new CommandWireEventDto(
            evt.Sequence,
            evt.CommandId,
            evt.CommandName,
            evt.Revision.DocumentId,
            evt.Revision.Revision,
            evt.MutationKind.ToString(),
            payloadElement,
            evt.OccurredAtUtc);
    }

    public CommandEvent ToEvent()
    {
        RevisionMutationKind kind = Enum.TryParse(MutationKind, ignoreCase: false, out RevisionMutationKind parsed) && Enum.IsDefined(parsed)
            ? parsed
            : RevisionMutationKind.Apply;
        string? payloadJson = Payload.HasValue && Payload.Value.ValueKind != JsonValueKind.Undefined
            ? Payload.Value.GetRawText()
            : null;

        return new CommandEvent(
            Sequence,
            CommandId,
            CommandName,
            new ProjectRevision(DocumentId, Revision),
            kind,
            payloadJson,
            OccurredAtUtc);
    }
}

public sealed record CommandWireReplayRequest(
    long LastSeenSequence = 0,
    int? MaxCount = null);

public sealed record CommandWireReplayResponse(
    bool SnapshotResyncRequired,
    long LatestSequence,
    long OldestRetainedSequence,
    IReadOnlyList<CommandWireEventDto> Events,
    bool HasMore = false,
    CommandWireError? Error = null);

public sealed record CommandWireSubscribeRequest(
    long? LastSeenSequence = null);

public sealed record CommandWireSubscribeResponse(
    string SubscriptionId,
    bool SnapshotResyncRequired,
    long LatestSequence,
    long OldestRetainedSequence,
    IReadOnlyList<CommandWireEventDto> ReplayedEvents);

public sealed record CommandWireUnsubscribeRequest(string SubscriptionId);

public sealed record CommandWireUnsubscribeResponse(
    string SubscriptionId,
    bool Removed);

public sealed record CommandWirePingResponse(
    DateTimeOffset ServerTimeUtc,
    string DocumentId,
    long Revision,
    long LatestEventSequence);
