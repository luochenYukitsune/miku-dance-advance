// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;

namespace Yukiori.Application.Commands;

/// <summary>
/// Outcome of reading a single bounded NDJSON frame from a byte stream.
/// </summary>
public enum CommandNdjsonReadStatus
{
    Frame = 0,
    EndOfStream = 1,
    FrameTooLarge = 2,
    InvalidFrame = 3,
    TruncatedFrame = 4
}

/// <summary>
/// Bounded NDJSON read outcome carrying either a validated single-line UTF-8 frame or a structured error reason.
/// </summary>
public readonly record struct CommandNdjsonReadResult(
    CommandNdjsonReadStatus Status,
    byte[]? Utf8Payload,
    string? ErrorMessage)
{
    public static CommandNdjsonReadResult EndOfStream { get; } = new(CommandNdjsonReadStatus.EndOfStream, null, null);

    public static CommandNdjsonReadResult Frame(byte[] payload) =>
        new(CommandNdjsonReadStatus.Frame, payload, null);

    public static CommandNdjsonReadResult TooLarge(string message) =>
        new(CommandNdjsonReadStatus.FrameTooLarge, null, message);

    public static CommandNdjsonReadResult Invalid(string message) =>
        new(CommandNdjsonReadStatus.InvalidFrame, null, message);

    public static CommandNdjsonReadResult Truncated(string message) =>
        new(CommandNdjsonReadStatus.TruncatedFrame, null, message);
}

/// <summary>
/// Bounded single-line UTF-8 NDJSON frame codec enforcing strict size caps (default 1 MiB)
/// without unbounded buffering, rejecting unescaped control characters and invalid UTF-8.
/// </summary>
public static class CommandNdjsonFraming
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads one LF-delimited UTF-8 NDJSON frame from <paramref name="stream"/> without buffering
    /// more than <paramref name="maxFrameBytes"/> bytes in memory.
    /// </summary>
    public static async ValueTask<CommandNdjsonReadResult> ReadLineAsync(
        Stream stream,
        int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxFrameBytes < 2)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), maxFrameBytes, "MaxFrameBytes must be at least 2.");

        byte[] singleByte = new byte[1];
        using var buffer = new MemoryStream(Math.Min(maxFrameBytes, 4096));
        bool exceeded = false;
        long totalBytesRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(singleByte.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (totalBytesRead == 0)
                    return CommandNdjsonReadResult.EndOfStream;

                if (exceeded)
                {
                    return CommandNdjsonReadResult.TooLarge(
                        $"Incoming NDJSON frame exceeded maximum allowed size of {maxFrameBytes} bytes before EOF.");
                }

                return CommandNdjsonReadResult.Truncated(
                    "Stream ended with an incomplete NDJSON line missing its trailing newline delimiter.");
            }

            byte b = singleByte[0];
            if (b == (byte)'\n')
            {
                if (exceeded)
                {
                    return CommandNdjsonReadResult.TooLarge(
                        $"Incoming NDJSON frame exceeded maximum allowed size of {maxFrameBytes} bytes.");
                }

                byte[] payload = StripOptionalTrailingCarriageReturn(buffer);
                if (payload.Length == 0)
                    return CommandNdjsonReadResult.Invalid("Empty NDJSON frame line is not allowed.");

                if (!TryValidateSingleLineUtf8(payload, out string? validationError))
                    return CommandNdjsonReadResult.Invalid(validationError!);

                return CommandNdjsonReadResult.Frame(payload);
            }

            totalBytesRead++;
            if (!exceeded)
            {
                // Allow one extra byte solely for a trailing CR in CRLF before the LF delimiter.
                if (buffer.Length > maxFrameBytes || (buffer.Length == maxFrameBytes && b != (byte)'\r'))
                {
                    exceeded = true;
                    buffer.SetLength(0);
                }
                else
                {
                    buffer.WriteByte(b);
                }
            }
            else if (totalBytesRead >= (long)maxFrameBytes * 4L)
            {
                // Stop draining runaway frames so an abusive peer cannot stall the read loop indefinitely.
                return CommandNdjsonReadResult.TooLarge(
                    $"Incoming NDJSON frame exceeded maximum allowed size of {maxFrameBytes} bytes.");
            }
        }
    }

    /// <summary>
    /// Validates and writes a single-line UTF-8 NDJSON frame terminated by a single LF byte (<c>\n</c>).
    /// </summary>
    public static async ValueTask WriteLineAsync(
        Stream stream,
        ReadOnlyMemory<byte> utf8LineWithoutNewline,
        int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxFrameBytes < 2)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), maxFrameBytes, "MaxFrameBytes must be at least 2.");
        if (utf8LineWithoutNewline.Length == 0)
            throw new ArgumentException("NDJSON frame payload must not be empty.", nameof(utf8LineWithoutNewline));
        if (utf8LineWithoutNewline.Length > maxFrameBytes)
        {
            throw new InvalidOperationException(
                $"Serialized NDJSON frame ({utf8LineWithoutNewline.Length} bytes) exceeds maximum allowed size ({maxFrameBytes} bytes).");
        }

        if (!TryValidateSingleLineUtf8(utf8LineWithoutNewline.Span, out string? error))
            throw new ArgumentException(error, nameof(utf8LineWithoutNewline));

        byte[] framed = new byte[utf8LineWithoutNewline.Length + 1];
        utf8LineWithoutNewline.Span.CopyTo(framed);
        framed[^1] = (byte)'\n';

        await stream.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serializes a wire frame DTO to compact single-line UTF-8 JSON bytes and validates it against <paramref name="maxFrameBytes"/>.
    /// </summary>
    public static byte[] SerializeFrame<T>(T frame, int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes)
    {
        if (!TrySerializeFrame(frame, maxFrameBytes, out byte[] bytes))
            throw new InvalidOperationException(
                $"Serialized NDJSON frame ({bytes.Length} bytes) exceeds maximum allowed size ({maxFrameBytes} bytes).");

        return bytes;
    }

    internal static bool TrySerializeFrame<T>(T frame, int maxFrameBytes, out byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (maxFrameBytes < 2)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), maxFrameBytes, "MaxFrameBytes must be at least 2.");

        bytes = JsonSerializer.SerializeToUtf8Bytes(frame, CommandTransportProtocol.SerializerOptions);
        if (bytes.Length > maxFrameBytes)
            return false;

        if (!TryValidateSingleLineUtf8(bytes, out string? error))
            throw new InvalidOperationException($"Serialized frame failed single-line NDJSON validation: {error}");

        return true;
    }

    /// <summary>
    /// Validates that <paramref name="utf8Line"/> is valid UTF-8 and contains no unescaped ASCII control characters (<c>&lt; 0x20</c>).
    /// </summary>
    public static bool TryValidateSingleLineUtf8(ReadOnlySpan<byte> utf8Line, out string? error)
    {
        if (utf8Line.IsEmpty)
        {
            error = "NDJSON frame must not be empty.";
            return false;
        }

        // Reject UTF-8 BOM at the beginning of a wire frame.
        if (utf8Line.Length >= 3 && utf8Line[0] == 0xEF && utf8Line[1] == 0xBB && utf8Line[2] == 0xBF)
        {
            error = "NDJSON frame must not begin with a UTF-8 BOM.";
            return false;
        }

        for (int i = 0; i < utf8Line.Length; i++)
        {
            byte b = utf8Line[i];
            if (b < 0x20)
            {
                error = $"NDJSON frame contains forbidden unescaped control character 0x{b:X2} at byte offset {i}.";
                return false;
            }
        }

        try
        {
            _ = StrictUtf8.GetCharCount(utf8Line);
        }
        catch (DecoderFallbackException)
        {
            error = "NDJSON frame contains invalid UTF-8 byte sequences.";
            return false;
        }

        error = null;
        return true;
    }

    private static byte[] StripOptionalTrailingCarriageReturn(MemoryStream buffer)
    {
        int length = checked((int)buffer.Length);
        if (length == 0)
            return [];

        byte[] raw = buffer.GetBuffer();
        if (raw[length - 1] == (byte)'\r')
            length--;

        if (length == 0)
            return [];

        byte[] copy = new byte[length];
        Buffer.BlockCopy(raw, 0, copy, 0, length);
        return copy;
    }
}
