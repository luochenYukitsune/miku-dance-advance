// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Pipes;

namespace Yukiori.Plugins.Isolation;

/// <summary>
/// Full-duplex CurrentUserOnly NamedPipe channel for framed plugin IPC v1 envelopes.
/// </summary>
public sealed class PluginIpcChannel : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly NamedPipeServerStream? _serverPipe;
    private readonly NamedPipeClientStream? _clientPipe;
    private readonly int _maxFrameBytes;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private int _writeFaulted;
    private int _disposed;

    private PluginIpcChannel(
        Stream stream,
        string pipeName,
        bool isServer,
        int maxFrameBytes,
        NamedPipeServerStream? serverPipe = null,
        NamedPipeClientStream? clientPipe = null)
    {
        _stream = stream;
        PipeName = pipeName;
        IsServer = isServer;
        _maxFrameBytes = maxFrameBytes;
        _serverPipe = serverPipe;
        _clientPipe = clientPipe;
    }

    public string PipeName { get; }
    public bool IsServer { get; }
    public bool UsesCurrentUserOnlyAcl => _serverPipe is not null || _clientPipe is not null;

    public bool IsConnected
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            if (_serverPipe is not null)
                return _serverPipe.IsConnected;
            if (_clientPipe is not null)
                return _clientPipe.IsConnected;
            return _stream.CanRead && _stream.CanWrite;
        }
    }

    public static string CreateUniquePipeName(string prefix = "yukiori-plugin-v1")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return $"{prefix}-{Guid.NewGuid():N}";
    }

    public static PluginIpcChannel CreateServer(
        string pipeName,
        int maxFrameBytes = PluginIpcProtocol.MaxFrameBytes)
    {
        ValidatePipeName(pipeName);
        PluginIpcProtocol.ValidateFrameCap(maxFrameBytes);
        var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        return new PluginIpcChannel(server, pipeName, isServer: true, maxFrameBytes, serverPipe: server);
    }

    public static async Task<PluginIpcChannel> ConnectClientAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        int maxFrameBytes = PluginIpcProtocol.MaxFrameBytes)
    {
        ValidatePipeName(pipeName);
        PluginIpcProtocol.ValidateFrameCap(maxFrameBytes);
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Pipe connection timeout must be positive and finite.");

        var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            return new PluginIpcChannel(client, pipeName, isServer: false, maxFrameBytes, clientPipe: client);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException($"Timed out connecting to plugin worker pipe '{pipeName}' after {timeout.TotalMilliseconds:F0} ms.");
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static PluginIpcChannel FromStream(
        Stream stream,
        string name = "in-memory",
        bool isServer = true,
        int maxFrameBytes = PluginIpcProtocol.MaxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        PluginIpcProtocol.ValidateFrameCap(maxFrameBytes);
        return new PluginIpcChannel(stream, name, isServer, maxFrameBytes);
    }

    public async Task WaitForConnectionAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_serverPipe is null)
            throw new InvalidOperationException("WaitForConnectionAsync is only valid on a server pipe channel.");
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Pipe accept timeout must be positive and finite.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await _serverPipe.WaitForConnectionAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for plugin worker to connect to pipe '{PipeName}' after {timeout.TotalMilliseconds:F0} ms.");
        }
    }

    public async Task SendAsync(PluginIpcEnvelope envelope, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _writeFaulted) != 0)
            throw new IOException($"IPC channel '{PipeName}' is faulted after an incomplete frame write.");

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _writeFaulted) != 0)
                throw new IOException($"IPC channel '{PipeName}' is faulted after an incomplete frame write.");

            try
            {
                await PluginIpcProtocol.WriteFrameAsync(_stream, envelope, cancellationToken, _maxFrameBytes).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not InvalidDataException and not ArgumentException)
            {
                Interlocked.Exchange(ref _writeFaulted, 1);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<PluginIpcEnvelope?> ReceiveAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return await PluginIpcProtocol.ReadFrameAsync(_stream, cancellationToken, _maxFrameBytes).ConfigureAwait(false);
        }
        finally
        {
            _readGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Disposal must not throw when peer has already disconnected.
        }
    }

    internal static bool IsValidPipeName(string? pipeName) =>
        !string.IsNullOrWhiteSpace(pipeName)
        && pipeName.Length <= 128
        && !pipeName.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'));

    internal static void ValidatePipeName(string pipeName)
    {
        if (!IsValidPipeName(pipeName))
        {
            throw new ArgumentException(
                "Pipe name must be a non-empty ASCII identifier of letters, digits, '-', '_' or '.' (max 128 chars).",
                nameof(pipeName));
        }
    }
}
