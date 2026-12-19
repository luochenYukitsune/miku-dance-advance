// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Stable JSON-RPC 2.0 and Yukiori MCP server error codes.
/// </summary>
public enum McpErrorCode : int
{
    ParseError = -32700,
    InvalidRequest = -32600,
    MethodNotFound = -32601,
    InvalidParams = -32602,
    InternalError = -32603,

    NotInitialized = -32002,
    SessionClosed = -32003,
    UnsupportedProtocolVersion = -32004,
    ToolNotFound = -32005,

    Unauthorized = -32010,
    ConfirmationRequired = -32011,
    ConfirmationInvalid = -32012,
    ConfirmationDenied = -32013,
    ConfirmationExpired = -32014,
    ConfirmationAlreadyConsumed = -32015,
    ConfirmationPending = -32016,
    ConfirmationCancelled = -32017,
    ConfirmationLimitExceeded = -32018,

    RevisionConflict = -32020,
    IdempotencyConflict = -32021,
    ExecutionFailed = -32022,
    Cancelled = -32023,
    PayloadTooLarge = -32024,
    PayloadDepthExceeded = -32025,
    DuplicateJsonKey = -32026,
    SnapshotResyncRequired = -32027
}

/// <summary>
/// Immutable structured JSON-RPC / MCP error payload with optional JSON data object.
/// </summary>
public sealed class McpError : IEquatable<McpError>
{
    public McpErrorCode Code { get; }
    public int JsonRpcCode => (int)Code;
    public string Message { get; }
    public string? DataJson { get; }

    public McpError(McpErrorCode code, string message, string? dataJson = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("McpError message must not be blank.", nameof(message));

        string? normalizedDataJson = dataJson is not null
            ? NormalizeCompactJson(dataJson)
            : null;

        Code = code;
        Message = message;
        DataJson = normalizedDataJson;
    }

    /// <summary>
    /// Maps a 5C <see cref="CommandError"/> to its stable MCP JSON-RPC error representation.
    /// </summary>
    public static McpError FromCommandError(CommandError commandError, ProjectRevision? currentRevision = null)
    {
        ArgumentNullException.ThrowIfNull(commandError);

        McpErrorCode mapped = commandError.Code switch
        {
            CommandErrorCode.InvalidEnvelope => McpErrorCode.InvalidParams,
            CommandErrorCode.InvalidPayload => McpErrorCode.InvalidParams,
            CommandErrorCode.UnsupportedProtocolVersion => McpErrorCode.UnsupportedProtocolVersion,
            CommandErrorCode.DuplicateJsonKey => McpErrorCode.DuplicateJsonKey,
            CommandErrorCode.PayloadDepthLimitExceeded => McpErrorCode.PayloadDepthExceeded,
            CommandErrorCode.PayloadSizeLimitExceeded => McpErrorCode.PayloadTooLarge,
            CommandErrorCode.Unauthorized => McpErrorCode.Unauthorized,
            CommandErrorCode.IdempotencyConflict => McpErrorCode.IdempotencyConflict,
            CommandErrorCode.RevisionConflict => McpErrorCode.RevisionConflict,
            CommandErrorCode.CommandNotFound => McpErrorCode.ToolNotFound,
            CommandErrorCode.ExecutionFailed => McpErrorCode.ExecutionFailed,
            CommandErrorCode.Cancelled => McpErrorCode.Cancelled,
            CommandErrorCode.SnapshotResyncRequired => McpErrorCode.SnapshotResyncRequired,
            _ => McpErrorCode.InternalError
        };

        string dataJson = BuildJsonObject(writer =>
        {
            writer.WriteString("commandErrorCode", commandError.Code.ToString());
            if (commandError.Details is not null)
                writer.WriteString("details", commandError.Details);

            if (currentRevision.HasValue)
            {
                writer.WriteStartObject("currentRevision");
                writer.WriteString("documentId", currentRevision.Value.DocumentId);
                writer.WriteNumber("revision", currentRevision.Value.Revision);
                writer.WriteEndObject();
            }
        });

        return new McpError(mapped, commandError.Message, dataJson);
    }

    /// <summary>
    /// Serializes this error as a standard JSON-RPC 2.0 error object.
    /// </summary>
    public void WriteJsonRpcErrorObject(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        writer.WriteNumber("code", JsonRpcCode);
        writer.WriteString("message", Message);
        if (DataJson is not null)
        {
            writer.WritePropertyName("data");
            writer.WriteRawValue(DataJson, skipInputValidation: true);
        }
        writer.WriteEndObject();
    }

    internal static string BuildJsonObject(Action<Utf8JsonWriter> writeProperties)
    {
        using var stream = new MemoryStream(128);
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string NormalizeCompactJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        using var stream = new MemoryStream(Math.Min(json.Length, 4096));
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            doc.RootElement.WriteTo(writer);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public bool Equals(McpError? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;

        return Code == other.Code
            && string.Equals(Message, other.Message, StringComparison.Ordinal)
            && string.Equals(DataJson, other.DataJson, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as McpError);

    public override int GetHashCode() =>
        HashCode.Combine(
            Code,
            StringComparer.Ordinal.GetHashCode(Message),
            DataJson is null ? 0 : StringComparer.Ordinal.GetHashCode(DataJson));

    public override string ToString() => $"{Code} ({JsonRpcCode}): {Message}";
}
