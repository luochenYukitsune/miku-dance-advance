// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Yukiori.Application.Commands;

/// <summary>
/// Full-duplex NDJSON frame channel abstraction decoupled from specific OS IPC primitives.
/// </summary>
public interface ICommandTransportChannel : IAsyncDisposable
{
    string TransportKind { get; }
    string EndpointDescription { get; }

    ValueTask<CommandNdjsonReadResult> ReadFrameAsync(
        int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default);

    ValueTask WriteFrameAsync(
        ReadOnlyMemory<byte> utf8LineWithoutNewline,
        int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default);

    ValueTask CloseAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Listener abstraction that accepts incoming <see cref="ICommandTransportChannel"/> connections.
/// </summary>
public interface ICommandTransportListener : IAsyncDisposable
{
    string TransportKind { get; }
    string EndpointDescription { get; }

    /// <summary>
    /// Accepts the next incoming connection, or returns <c>null</c> once the listener has stopped.
    /// </summary>
    ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport channel backed by either one full-duplex <see cref="Stream"/> or a pair of
/// directional <see cref="Stream"/> instances with independent read/write serialization.
/// </summary>
public sealed class StreamCommandTransportChannel : ICommandTransportChannel
{
    private readonly Stream _readStream;
    private readonly Stream _writeStream;
    private readonly bool _leaveOpen;
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;

    public StreamCommandTransportChannel(
        Stream duplexStream,
        string transportKind = "stream",
        string endpointDescription = "stream://duplex",
        bool leaveOpen = false)
        : this(duplexStream, duplexStream, transportKind, endpointDescription, leaveOpen)
    {
    }

    public StreamCommandTransportChannel(
        Stream readStream,
        Stream writeStream,
        string transportKind = "stream",
        string endpointDescription = "stream://pair",
        bool leaveOpen = false)
    {
        _readStream = readStream ?? throw new ArgumentNullException(nameof(readStream));
        _writeStream = writeStream ?? throw new ArgumentNullException(nameof(writeStream));
        TransportKind = string.IsNullOrWhiteSpace(transportKind) ? "stream" : transportKind;
        EndpointDescription = string.IsNullOrWhiteSpace(endpointDescription) ? "stream://pair" : endpointDescription;
        _leaveOpen = leaveOpen;
    }

    public string TransportKind { get; }
    public string EndpointDescription { get; }

    public async ValueTask<CommandNdjsonReadResult> ReadFrameAsync(
        int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return CommandNdjsonReadResult.EndOfStream;

        await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return CommandNdjsonReadResult.EndOfStream;

            return await CommandNdjsonFraming.ReadLineAsync(_readStream, maxFrameBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return CommandNdjsonReadResult.EndOfStream;
        }
        finally
        {
            _readLock.Release();
        }
    }

    public async ValueTask WriteFrameAsync(
        ReadOnlyMemory<byte> utf8LineWithoutNewline,
        int maxFrameBytes = CommandTransportProtocol.DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await CommandNdjsonFraming.WriteLineAsync(_writeStream, utf8LineWithoutNewline, maxFrameBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask CloseAsync(CancellationToken cancellationToken = default) => DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (!_leaveOpen)
        {
            try
            {
                await _writeStream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore stream shutdown errors during channel teardown.
            }

            if (!ReferenceEquals(_readStream, _writeStream))
            {
                try
                {
                    await _readStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore stream shutdown errors during channel teardown.
                }
            }
        }
    }
}

/// <summary>
/// Pure-BCL in-memory full-duplex stream pair and listener for zero-network deterministic IPC testing
/// and embedded in-process clients.
/// </summary>
public sealed class InMemoryCommandTransportListener : ICommandTransportListener
{
    private readonly Channel<ICommandTransportChannel> _incoming = Channel.CreateUnbounded<ICommandTransportChannel>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private int _disposed;

    public InMemoryCommandTransportListener(string endpointDescription = "memory://yukiori-commands")
    {
        EndpointDescription = string.IsNullOrWhiteSpace(endpointDescription)
            ? "memory://yukiori-commands"
            : endpointDescription;
    }

    public string TransportKind => "memory";
    public string EndpointDescription { get; }

    /// <summary>
    /// Creates a connected pair of in-memory full-duplex channels, enqueues the server side on this
    /// listener, and returns the client side immediately.
    /// </summary>
    public StreamCommandTransportChannel ConnectClient()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        (StreamCommandTransportChannel client, StreamCommandTransportChannel server) = CreateConnectedPair(EndpointDescription);
        if (!_incoming.Writer.TryWrite(server))
        {
            _ = server.DisposeAsync();
            _ = client.DisposeAsync();
            throw new ObjectDisposedException(nameof(InMemoryCommandTransportListener));
        }

        return client;
    }

    public static (StreamCommandTransportChannel Client, StreamCommandTransportChannel Server) CreateConnectedPair(
        string endpointDescription = "memory://yukiori-commands")
    {
        var c2s = new ChannelPipeStream();
        var s2c = new ChannelPipeStream();

        var client = new StreamCommandTransportChannel(s2c, c2s, "memory", endpointDescription, leaveOpen: false);
        var server = new StreamCommandTransportChannel(c2s, s2c, "memory", endpointDescription, leaveOpen: false);
        return (client, server);
    }

    public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_incoming.Reader.TryRead(out ICommandTransportChannel? channel))
                    return channel;
            }

            return null;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _incoming.Writer.TryComplete();
        while (_incoming.Reader.TryRead(out ICommandTransportChannel? pending))
            await pending.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class ChannelPipeStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        private byte[]? _current;
        private int _offset;
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
                return 0;

            while (true)
            {
                if (_current is not null && _offset < _current.Length)
                {
                    int available = _current.Length - _offset;
                    int toCopy = Math.Min(available, buffer.Length);
                    _current.AsMemory(_offset, toCopy).CopyTo(buffer);
                    _offset += toCopy;
                    if (_offset >= _current.Length)
                    {
                        _current = null;
                        _offset = 0;
                    }

                    return toCopy;
                }

                bool hasData = await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                if (!hasData)
                    return 0;

                if (_chunks.Reader.TryRead(out byte[]? next) && next.Length > 0)
                {
                    _current = next;
                    _offset = 0;
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();

            if (buffer.Length == 0)
                return ValueTask.CompletedTask;

            byte[] copy = buffer.ToArray();
            if (!_chunks.Writer.TryWrite(copy))
                throw new IOException("In-memory command transport pipe has been closed.");

            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _chunks.Writer.TryComplete();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _chunks.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Local NamedPipe IPC listener using <see cref="PipeOptions.CurrentUserOnly"/> and
/// <see cref="PipeOptions.Asynchronous"/> without invoking any external ACL subprocesses.
/// </summary>
public sealed class NamedPipeCommandTransportListener : ICommandTransportListener
{
    private readonly string _pipeName;
    private readonly int _maxServerInstances;
    private readonly Lock _gate = new();
    private NamedPipeServerStream? _acceptingPipe;
    private int _disposed;

    public NamedPipeCommandTransportListener(
        string pipeName,
        int maxServerInstances = NamedPipeServerStream.MaxAllowedServerInstances)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name must not be empty or whitespace.", nameof(pipeName));
        if (pipeName.IndexOfAny(['\\', '/', '\0']) >= 0)
            throw new ArgumentException("Pipe name must not contain path separators or NUL characters.", nameof(pipeName));
        if (maxServerInstances < 1 && maxServerInstances != NamedPipeServerStream.MaxAllowedServerInstances)
            throw new ArgumentOutOfRangeException(nameof(maxServerInstances), maxServerInstances, "MaxServerInstances must be at least 1 or MaxAllowedServerInstances.");

        _pipeName = pipeName;
        _maxServerInstances = maxServerInstances;
    }

    public string PipeName => _pipeName;
    public string TransportKind => "named_pipe";
    public string EndpointDescription => $"pipe://{_pipeName}";

    public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        NamedPipeServerStream server = new(
            _pipeName,
            PipeDirection.InOut,
            _maxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                server.Dispose();
                return null;
            }

            _acceptingPipe = server;
        }

        try
        {
            await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(_acceptingPipe, server))
                    _acceptingPipe = null;
            }

            return new StreamCommandTransportChannel(server, TransportKind, EndpointDescription, leaveOpen: false);
        }
        catch (OperationCanceledException)
        {
            ClearAndDisposeAccepting(server);
            if (Volatile.Read(ref _disposed) != 0)
                return null;
            throw;
        }
        catch (ObjectDisposedException)
        {
            ClearAndDisposeAccepting(server);
            return null;
        }
        catch (IOException) when (Volatile.Read(ref _disposed) != 0)
        {
            ClearAndDisposeAccepting(server);
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        NamedPipeServerStream? pending;
        lock (_gate)
        {
            pending = _acceptingPipe;
            _acceptingPipe = null;
        }

        pending?.Dispose();
        return ValueTask.CompletedTask;
    }

    private void ClearAndDisposeAccepting(NamedPipeServerStream server)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_acceptingPipe, server))
                _acceptingPipe = null;
        }

        try
        {
            server.Dispose();
        }
        catch
        {
            // Ignore teardown errors.
        }
    }
}

/// <summary>
/// Local NamedPipe IPC client helper using <see cref="PipeOptions.CurrentUserOnly"/> and
/// <see cref="PipeOptions.Asynchronous"/>.
/// </summary>
public static class NamedPipeCommandTransportClient
{
    public static async ValueTask<StreamCommandTransportChannel> ConnectAsync(
        string pipeName,
        TimeSpan? connectTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name must not be empty or whitespace.", nameof(pipeName));
        if (pipeName.IndexOfAny(['\\', '/', '\0']) >= 0)
            throw new ArgumentException("Pipe name must not contain path separators or NUL characters.", nameof(pipeName));

        var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            if (connectTimeout.HasValue)
            {
                int timeoutMs = checked((int)Math.Clamp(connectTimeout.Value.TotalMilliseconds, 1, int.MaxValue));
                await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }

            return new StreamCommandTransportChannel(client, "named_pipe", $"pipe://{pipeName}", leaveOpen: false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Local Unix Domain Socket IPC listener enforcing owner-only file permissions on non-Windows platforms.
/// </summary>
public sealed class UnixDomainSocketCommandTransportListener : ICommandTransportListener
{
    private readonly string _socketPath;
    private readonly Socket _listenerSocket;
    private int _disposed;

    public UnixDomainSocketCommandTransportListener(string socketPath, int backlog = 16)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
            throw new ArgumentException("Socket path must not be empty or whitespace.", nameof(socketPath));
        if (backlog < 1)
            throw new ArgumentOutOfRangeException(nameof(backlog), backlog, "Backlog must be at least 1.");

        _socketPath = Path.GetFullPath(socketPath);
        string? directory = Path.GetDirectoryName(_socketPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        if (File.Exists(_socketPath))
            File.Delete(_socketPath);

        _listenerSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            _listenerSocket.Bind(new UnixDomainSocketEndPoint(_socketPath));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _listenerSocket.Listen(backlog);
        }
        catch
        {
            _listenerSocket.Dispose();
            TryDeleteSocketFile();
            throw;
        }
    }

    public string SocketPath => _socketPath;
    public string TransportKind => "unix_domain_socket";
    public string EndpointDescription => $"unix://{Path.GetFileName(_socketPath)}";

    public async ValueTask<ICommandTransportChannel?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        try
        {
            Socket accepted = await _listenerSocket.AcceptAsync(cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(accepted, ownsSocket: true);
            return new StreamCommandTransportChannel(stream, TransportKind, EndpointDescription, leaveOpen: false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (SocketException) when (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        try
        {
            _listenerSocket.Dispose();
        }
        catch
        {
            // Ignore teardown errors.
        }

        TryDeleteSocketFile();
        return ValueTask.CompletedTask;
    }

    private void TryDeleteSocketFile()
    {
        try
        {
            if (File.Exists(_socketPath))
                File.Delete(_socketPath);
        }
        catch
        {
            // Best-effort cleanup of local socket path.
        }
    }
}

/// <summary>
/// Local Unix Domain Socket IPC client helper.
/// </summary>
public static class UnixDomainSocketCommandTransportClient
{
    public static async ValueTask<StreamCommandTransportChannel> ConnectAsync(
        string socketPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
            throw new ArgumentException("Socket path must not be empty or whitespace.", nameof(socketPath));

        string fullPath = Path.GetFullPath(socketPath);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(fullPath), cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            return new StreamCommandTransportChannel(stream, "unix_domain_socket", $"unix://{Path.GetFileName(fullPath)}", leaveOpen: false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
