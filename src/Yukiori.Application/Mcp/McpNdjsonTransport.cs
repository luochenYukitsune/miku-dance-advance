// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Configuration options for <see cref="McpNdjsonTransport"/>.
/// </summary>
public sealed class McpNdjsonTransportOptions
{
    public const int DefaultMaxLineBytes = CanonicalJsonOptions.DefaultMaxPayloadBytes;

    public static McpNdjsonTransportOptions Default { get; } = new();

    public int MaxLineBytes { get; }
    public bool CloseSessionOnEof { get; }

    public McpNdjsonTransportOptions(
        int maxLineBytes = DefaultMaxLineBytes,
        bool closeSessionOnEof = true)
    {
        if (maxLineBytes < 16)
            throw new ArgumentOutOfRangeException(nameof(maxLineBytes), maxLineBytes, "MaxLineBytes must be at least 16.");

        MaxLineBytes = maxLineBytes;
        CloseSessionOnEof = closeSessionOnEof;
    }
}

/// <summary>
/// Thin pure-BCL newline-delimited JSON (NDJSON) stream bridge over <see cref="McpJsonRpcDispatcher"/>
/// and <see cref="McpSession"/>. Enforces bounded line sizes, preserves framing after oversized lines,
/// writes single-line UTF-8 responses, and closes the session cleanly on EOF or disposal.
/// </summary>
public sealed class McpNdjsonTransport : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly McpJsonRpcDispatcher _dispatcher;
    private readonly McpSession _session;
    private readonly McpNdjsonTransportOptions _options;
    private readonly bool _leaveOpen;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly byte[] _readBuffer = new byte[4096];
    private int _readOffset;
    private int _readCount;
    private int _disposed;
    private int _writeGateRefCount = 1;

    public McpNdjsonTransport(
        Stream input,
        Stream output,
        McpJsonRpcDispatcher dispatcher,
        McpSession session,
        McpNdjsonTransportOptions? options = null,
        bool leaveOpen = false)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _options = options ?? McpNdjsonTransportOptions.Default;
        _leaveOpen = leaveOpen;

        if (!_input.CanRead)
            throw new ArgumentException("Input stream must be readable.", nameof(input));
        if (!_output.CanWrite)
            throw new ArgumentException("Output stream must be writable.", nameof(output));
    }

    /// <summary>
    /// Reads and dispatches at most one non-empty NDJSON line.
    /// Returns <see langword="false"/> when EOF is reached. Throws <see cref="ObjectDisposedException"/>
    /// if the transport has already been disposed. Callers must serialize reads (single-reader contract).
    /// </summary>
    public async Task<bool> PumpNextMessageAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        while (true)
        {
            LineReadResult lineResult = await ReadLineBytesAsync(cancellationToken).ConfigureAwait(false);
            if (lineResult.EndOfStream)
            {
                if (_options.CloseSessionOnEof)
                    _session.Close();
                return false;
            }

            if (lineResult.TooLarge)
            {
                string errorJson = McpJsonRpcDispatcher.FormatErrorResponseJson(
                    new McpError(
                        McpErrorCode.PayloadTooLarge,
                        $"NDJSON frame exceeds maximum allowed line size ({_options.MaxLineBytes} bytes)."));
                await WriteLineAsync(errorJson, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (IsAsciiWhitespaceOnly(lineResult.Payload.Span))
                continue;

            string? responseJson = await _dispatcher.DispatchAsync(_session, lineResult.Payload, cancellationToken).ConfigureAwait(false);
            if (responseJson is not null)
                await WriteLineAsync(responseJson, cancellationToken).ConfigureAwait(false);

            return true;
        }
    }

    /// <summary>
    /// Continuously pumps NDJSON frames until EOF or cancellation.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled.
    /// Callers must not invoke <see cref="RunAsync"/> concurrently with <see cref="PumpNextMessageAsync"/>.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool progressed = await PumpNextMessageAsync(cancellationToken).ConfigureAwait(false);
            if (!progressed)
                break;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _session.Close();
            if (!_leaveOpen)
            {
                _input.Dispose();
                _output.Dispose();
            }
        }
        finally
        {
            ReleaseWriteGateRef();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _session.Close();
            if (!_leaveOpen)
            {
                await _input.DisposeAsync().ConfigureAwait(false);
                await _output.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseWriteGateRef();
        }
    }

    private async Task<LineReadResult> ReadLineBytesAsync(CancellationToken cancellationToken)
    {
        using var lineBuffer = new MemoryStream(256);
        bool exceeded = false;
        bool sawAnyByte = false;

        while (true)
        {
            if (_readOffset >= _readCount)
            {
                _readOffset = 0;
                _readCount = await _input.ReadAsync(_readBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (_readCount == 0)
                {
                    if (!sawAnyByte)
                        return LineReadResult.Eof;

                    if (exceeded)
                        return LineReadResult.Oversized;

                    ReadOnlyMemory<byte> eofTrimmed = TrimTrailingCarriageReturn(lineBuffer);
                    return eofTrimmed.Length > _options.MaxLineBytes
                        ? LineReadResult.Oversized
                        : LineReadResult.FromPayload(eofTrimmed);
                }
            }

            sawAnyByte = true;
            int newlineIndex = Array.IndexOf(_readBuffer, (byte)'\n', _readOffset, _readCount - _readOffset);
            int chunkLength = newlineIndex >= 0 ? (newlineIndex - _readOffset) : (_readCount - _readOffset);

            if (!exceeded && chunkLength > 0)
            {
                if (lineBuffer.Length + chunkLength > (long)_options.MaxLineBytes + 1L)
                {
                    exceeded = true;
                }
                else
                {
                    lineBuffer.Write(_readBuffer, _readOffset, chunkLength);
                }
            }

            if (newlineIndex >= 0)
            {
                _readOffset = newlineIndex + 1;
                if (exceeded)
                    return LineReadResult.Oversized;

                ReadOnlyMemory<byte> trimmed = TrimTrailingCarriageReturn(lineBuffer);
                return trimmed.Length > _options.MaxLineBytes
                    ? LineReadResult.Oversized
                    : LineReadResult.FromPayload(trimmed);
            }

            _readOffset = _readCount;
        }
    }

    /// <summary>
    /// Writes a single-line UTF-8 JSON frame terminated by LF (<c>'\n'</c>) in one atomic write.
    /// Rejects payloads containing raw CR or LF characters to prevent NDJSON frame splitting/injection.
    /// </summary>
    public async Task WriteLineAsync(string singleLineJson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(singleLineJson);
        if (singleLineJson.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new InvalidOperationException(
                "NDJSON transport frame must be a single line and must not contain CR ('\\r') or LF ('\\n') characters.");
        }

        if (!TryAcquireWriteGateRef())
            throw new ObjectDisposedException(nameof(McpNdjsonTransport));

        try
        {
            int payloadByteCount = StrictUtf8.GetByteCount(singleLineJson);
            byte[] frame = new byte[payloadByteCount + 1];
            StrictUtf8.GetBytes(singleLineJson, frame.AsSpan(0, payloadByteCount));
            frame[payloadByteCount] = (byte)'\n';

            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                await _output.WriteAsync(frame.AsMemory(), cancellationToken).ConfigureAwait(false);
                await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            ReleaseWriteGateRef();
        }
    }

    private bool TryAcquireWriteGateRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _writeGateRefCount);
            if (current <= 0 || Volatile.Read(ref _disposed) != 0)
                return false;

            if (Interlocked.CompareExchange(ref _writeGateRefCount, current + 1, current) == current)
                return true;
        }
    }

    private void ReleaseWriteGateRef()
    {
        if (Interlocked.Decrement(ref _writeGateRefCount) == 0)
            _writeGate.Dispose();
    }

    private static ReadOnlyMemory<byte> TrimTrailingCarriageReturn(MemoryStream buffer)
    {
        byte[] bytes = buffer.ToArray();
        int len = bytes.Length;
        if (len > 0 && bytes[len - 1] == (byte)'\r')
            len--;
        return bytes.AsMemory(0, len);
    }

    private static bool IsAsciiWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }

        return true;
    }

    private readonly record struct LineReadResult(bool EndOfStream, bool TooLarge, ReadOnlyMemory<byte> Payload)
    {
        public static LineReadResult Eof { get; } = new(true, false, ReadOnlyMemory<byte>.Empty);
        public static LineReadResult Oversized { get; } = new(false, true, ReadOnlyMemory<byte>.Empty);
        public static LineReadResult FromPayload(ReadOnlyMemory<byte> payload) => new(false, false, payload);
    }
}
