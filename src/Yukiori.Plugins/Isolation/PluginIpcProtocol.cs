// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins.Isolation;

public enum PluginIpcMessageKind
{
    HelloRequest = 1,
    HelloResponse = 2,
    StartPluginRequest = 3,
    StartPluginResponse = 4,
    ExecuteCommandRequest = 5,
    ExecuteCommandResponse = 6,
    CancelRequest = 7,
    StopPluginRequest = 8,
    StopPluginResponse = 9,
    ShutdownRequest = 10,
    ShutdownResponse = 11,
    LogNotification = 12,
    ErrorResponse = 13
}

public sealed record PluginIpcEnvelope(
    int Version,
    string RequestId,
    PluginIpcMessageKind Kind,
    JsonElement? Payload = null);

public sealed record HelloRequestPayload(string AuthToken, int HostProcessId);

public sealed record HelloResponsePayload(
    bool Accepted,
    int WorkerProcessId,
    int ProtocolVersion,
    string? Error = null);

public sealed record StartPluginRequestPayload(
    string PluginId,
    string PluginDirectory,
    string ExpectedPackageDigest,
    string HostApplicationVersion,
    int HostApiVersion,
    string HostLanguage,
    IReadOnlyList<string> AllowedCapabilities);

public sealed record PluginLocalizedTextDto(
    string DefaultText,
    IReadOnlyDictionary<string, string>? Translations = null)
{
    public static PluginLocalizedTextDto FromLocalizedText(LocalizedText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        IReadOnlyDictionary<string, string>? translations = text.Translations is { Count: > 0 }
            ? new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(text.Translations, StringComparer.OrdinalIgnoreCase))
            : null;
        return new PluginLocalizedTextDto(text.DefaultText, translations);
    }

    public LocalizedText ToLocalizedText()
    {
        IReadOnlyDictionary<string, string>? translations = Translations is { Count: > 0 }
            ? new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(Translations, StringComparer.OrdinalIgnoreCase))
            : null;
        return new LocalizedText(DefaultText ?? string.Empty, translations);
    }
}

public sealed record PluginCommandDescriptorDto(
    string RegistrationId,
    PluginLocalizedTextDto Title,
    PluginLocalizedTextDto? Description = null);

public sealed record StartPluginResponsePayload(
    bool Succeeded,
    string? Diagnostic,
    IReadOnlyList<PluginCommandDescriptorDto> Commands);

public sealed record WorkspaceSelectionDto(
    Guid? SelectedObjectId,
    string? SelectedObjectName,
    IReadOnlyList<int> SelectedBoneIndices,
    int? SelectedMorphIndex,
    int? SelectedMaterialIndex,
    IReadOnlyList<Guid> SelectedLightIds,
    uint CurrentFrame)
{
    public static WorkspaceSelectionDto FromSummary(WorkspaceSelectionSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return new WorkspaceSelectionDto(
            summary.SelectedObjectId,
            summary.SelectedObjectName,
            summary.SelectedBoneIndices?.ToArray() ?? [],
            summary.SelectedMorphIndex,
            summary.SelectedMaterialIndex,
            summary.SelectedLightIds?.ToArray() ?? [],
            summary.CurrentFrame);
    }

    public WorkspaceSelectionSummary ToSummary()
    {
        return new WorkspaceSelectionSummary(
            SelectedObjectId,
            SelectedObjectName,
            Array.AsReadOnly(SelectedBoneIndices?.ToArray() ?? []),
            SelectedMorphIndex,
            SelectedMaterialIndex,
            Array.AsReadOnly(SelectedLightIds?.ToArray() ?? []),
            CurrentFrame);
    }
}

public sealed record ExecuteCommandRequestPayload(
    string RegistrationId,
    string Language,
    WorkspaceSelectionDto Selection,
    IReadOnlyDictionary<string, string>? TargetMetadata = null);

public sealed record ExecuteCommandResponsePayload(
    bool Succeeded,
    string? Message = null,
    string? ErrorType = null,
    string? ErrorMessage = null,
    bool WasCanceled = false);

public sealed record CancelRequestPayload(string TargetRequestId);

public sealed record StopPluginRequestPayload(string PluginId);

public sealed record StopPluginResponsePayload(bool Succeeded, string? Diagnostic = null);

public sealed record ShutdownRequestPayload(string? Reason = null);

public sealed record ShutdownResponsePayload(bool Succeeded);

public sealed record LogNotificationPayload(
    string PluginId,
    PluginLogLevel Level,
    string Message,
    string? ExceptionType,
    string? ExceptionMessage,
    DateTimeOffset TimestampUtc)
{
    public static LogNotificationPayload FromLogEntry(PluginLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new LogNotificationPayload(
            entry.PluginId,
            entry.Level,
            entry.Message,
            entry.ExceptionType,
            entry.ExceptionMessage,
            entry.TimestampUtc);
    }

    public PluginLogEntry ToLogEntry() =>
        new(PluginId, Level, Message, ExceptionType, ExceptionMessage, TimestampUtc);
}

public sealed record ErrorResponsePayload(string Code, string Message);

/// <summary>
/// Length-prefixed (4-byte little-endian) UTF-8 JSON v1 framing codec bounded to 4 MiB per frame.
/// </summary>
public sealed class PluginIpcProtocol
{
    public const int ProtocolVersion = 1;
    public const int LengthPrefixBytes = 4;
    public const int MaxFrameBytes = 4 * 1024 * 1024;
    public const string WorkerSwitch = "--yukiori-plugin-worker";
    public const string PipeNameArg = "--pipe";
    public const string AuthTokenEnvVar = "YUKIORI_PLUGIN_WORKER_TOKEN";
    public const string ExpectedDigestEnvVar = "YUKIORI_PLUGIN_EXPECTED_DIGEST";

    public static PluginIpcProtocol Default { get; } = new(MaxFrameBytes);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly int _maxFrameBytes;

    public PluginIpcProtocol(int maxFrameBytes = MaxFrameBytes)
    {
        if (maxFrameBytes is < PluginExecutionPolicy.MinIpcFrameBytes or > MaxFrameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxFrameBytes),
                $"maxFrameBytes must be between {PluginExecutionPolicy.MinIpcFrameBytes} and {MaxFrameBytes}.");
        }

        _maxFrameBytes = maxFrameBytes;
    }

    public int ConfiguredMaxFrameBytes => _maxFrameBytes;

    public static PluginIpcEnvelope CreateEnvelope<TPayload>(
        PluginIpcMessageKind kind,
        string requestId,
        TPayload payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(payload);
        var element = JsonSerializer.SerializeToElement(payload, SerializerOptions);
        return new PluginIpcEnvelope(ProtocolVersion, requestId, kind, element);
    }

    public static TPayload DeserializePayload<TPayload>(PluginIpcEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Payload is not { } payload || payload.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new InvalidDataException($"IPC message '{envelope.Kind}' is missing its required payload.");

        return payload.Deserialize<TPayload>(SerializerOptions)
            ?? throw new InvalidDataException($"IPC message '{envelope.Kind}' payload could not be deserialized as {typeof(TPayload).Name}.");
    }

    public byte[] EncodeFrame(PluginIpcEnvelope envelope) =>
        EncodeFrame(envelope, _maxFrameBytes);

    public PluginIpcEnvelope DecodeFrame(ReadOnlySpan<byte> frame) =>
        DecodeFrame(frame, _maxFrameBytes);

    public Task WriteFrameAsync(Stream stream, PluginIpcEnvelope envelope, CancellationToken cancellationToken) =>
        WriteFrameAsync(stream, envelope, cancellationToken, _maxFrameBytes);

    public Task<PluginIpcEnvelope?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken) =>
        ReadFrameAsync(stream, cancellationToken, _maxFrameBytes);

    public static byte[] EncodeFrame(PluginIpcEnvelope envelope, int maxFrameBytes = MaxFrameBytes)
    {
        ValidateEnvelope(envelope);
        ValidateFrameCap(maxFrameBytes);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(envelope, SerializerOptions);
        if (payload.Length == 0 || payload.Length > maxFrameBytes)
        {
            throw new InvalidDataException(
                $"Serialized IPC frame size {payload.Length} bytes exceeds the allowed limit of {maxFrameBytes} bytes.");
        }

        byte[] framed = new byte[LengthPrefixBytes + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, LengthPrefixBytes), payload.Length);
        payload.CopyTo(framed.AsSpan(LengthPrefixBytes));
        return framed;
    }

    public static PluginIpcEnvelope DecodeFrame(ReadOnlySpan<byte> frame, int maxFrameBytes = MaxFrameBytes)
    {
        ValidateFrameCap(maxFrameBytes);
        if (frame.Length < LengthPrefixBytes)
            throw new InvalidDataException("IPC frame is shorter than the 4-byte length prefix.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(frame[..LengthPrefixBytes]);
        ValidateDeclaredLength(length, maxFrameBytes);
        if (frame.Length - LengthPrefixBytes != length)
        {
            throw new InvalidDataException(
                $"IPC frame payload length mismatch: header declared {length} bytes, buffer had {frame.Length - LengthPrefixBytes} bytes.");
        }

        return ParsePayload(frame[LengthPrefixBytes..]);
    }

    public static async Task WriteFrameAsync(
        Stream stream,
        PluginIpcEnvelope envelope,
        CancellationToken cancellationToken,
        int maxFrameBytes = MaxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] framed = EncodeFrame(envelope, maxFrameBytes);
        await stream.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<PluginIpcEnvelope?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken,
        int maxFrameBytes = MaxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateFrameCap(maxFrameBytes);

        byte[] header = new byte[LengthPrefixBytes];
        int headerRead = await ReadPrefixAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < LengthPrefixBytes)
            throw new EndOfStreamException("Unexpected end of stream while reading IPC frame length prefix.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        ValidateDeclaredLength(length, maxFrameBytes);

        byte[] payload = new byte[length];
        await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        return ParsePayload(payload);
    }

    private static async Task<int> ReadPrefixAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return total;
            total += read;
        }

        return total;
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Unexpected end of stream while reading IPC frame payload.");
            total += read;
        }
    }

    private static PluginIpcEnvelope ParsePayload(ReadOnlySpan<byte> payload)
    {
        PluginIpcEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<PluginIpcEnvelope>(payload, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed IPC JSON payload: {ex.Message}", ex);
        }

        if (envelope is null)
            throw new InvalidDataException("IPC frame decoded to null.");

        ValidateEnvelope(envelope);
        return envelope;
    }

    private static void ValidateEnvelope(PluginIpcEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Version != ProtocolVersion)
        {
            throw new InvalidDataException(
                $"Unsupported IPC protocol version {envelope.Version}; expected {ProtocolVersion}.");
        }

        if (string.IsNullOrWhiteSpace(envelope.RequestId) || envelope.RequestId.Length > 128)
            throw new InvalidDataException("IPC requestId must be a non-empty string of at most 128 characters.");

        if (!Enum.IsDefined(envelope.Kind))
            throw new InvalidDataException($"Unknown IPC message kind '{envelope.Kind}'.");
    }

    private static void ValidateFrameCap(int maxFrameBytes)
    {
        if (maxFrameBytes is <= 0 or > MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), $"maxFrameBytes must be between 1 and {MaxFrameBytes}.");
    }

    private static void ValidateDeclaredLength(int length, int maxFrameBytes)
    {
        if (length <= 0)
            throw new InvalidDataException($"IPC frame length {length} must be positive.");
        if (length > maxFrameBytes)
        {
            throw new InvalidDataException(
                $"IPC frame length {length} bytes exceeds the maximum limit of {maxFrameBytes} bytes.");
        }
    }
}
