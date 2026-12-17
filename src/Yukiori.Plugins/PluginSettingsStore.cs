// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>Atomic JSON settings store for <c>&lt;plugin-id&gt;.json</c> in the host-provided settings directory.</summary>
public sealed class PluginSettingsStore
{
    public const int DefaultMaxSettingsBytes = IPluginSettingsStorage.DefaultMaxBytes;
    public const int MaxConfigurableBytes = 16 * 1024 * 1024;
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 64 };
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _settingsDirectory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public PluginSettingsStore(string settingsDirectory, int maxSettingsBytes = DefaultMaxSettingsBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsDirectory);
        if (maxSettingsBytes is < 1 or > MaxConfigurableBytes)
            throw new ArgumentOutOfRangeException(nameof(maxSettingsBytes), $"Max settings bytes must be between 1 and {MaxConfigurableBytes}.");
        _settingsDirectory = Path.GetFullPath(settingsDirectory);
        MaxSettingsBytes = maxSettingsBytes;
    }

    public string SettingsDirectory => _settingsDirectory;
    public int MaxSettingsBytes { get; }

    public IPluginSettingsStorage CreateScopedStorage(string pluginId)
    {
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        return new ScopedPluginSettingsStorage(this, pluginId);
    }

    public async Task<string?> ReadRawJsonAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        var gate = GetGate(pluginId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = ResolvePluginPath(pluginId);
            if (!File.Exists(path))
                return null;
            var bytes = await ReadBoundedAsync(path, cancellationToken).ConfigureAwait(false);
            try
            {
                using var _ = JsonDocument.Parse(bytes, DocumentOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Corrupt JSON in settings for plugin '{pluginId}': {ex.Message}", ex);
            }
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task WriteRawJsonAsync(string pluginId, string json, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > MaxSettingsBytes)
            throw new InvalidDataException($"Plugin settings for '{pluginId}' exceed the {MaxSettingsBytes} byte limit.");
        try
        {
            using var _ = JsonDocument.Parse(bytes, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid JSON in settings for plugin '{pluginId}': {ex.Message}", ex);
        }

        await WriteValidatedBytesAsync(pluginId, bytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<T?> ReadAsync<T>(string pluginId, CancellationToken cancellationToken = default)
    {
        var gate = GetGate(pluginId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = ResolvePluginPath(pluginId);
            if (!File.Exists(path))
                return default;
            var bytes = await ReadBoundedAsync(path, cancellationToken).ConfigureAwait(false);
            try
            {
                return JsonSerializer.Deserialize<T>(bytes, SerializerOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Corrupt JSON in settings for plugin '{pluginId}': {ex.Message}", ex);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task WriteAsync<T>(string pluginId, T value, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, SerializerOptions);
        if (bytes.Length > MaxSettingsBytes)
            throw new InvalidDataException($"Plugin settings for '{pluginId}' exceed the {MaxSettingsBytes} byte limit.");

        await WriteValidatedBytesAsync(pluginId, bytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        var gate = GetGate(pluginId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = ResolvePluginPath(pluginId);
            if (File.Exists(path))
                File.Delete(path);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task WriteValidatedBytesAsync(string pluginId, byte[] bytes, CancellationToken cancellationToken)
    {
        var gate = GetGate(pluginId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? tempPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_settingsDirectory);
            var targetPath = ResolvePluginPath(pluginId);
            tempPath = PluginPaths.RequireContainedFile(
                _settingsDirectory,
                Path.Combine(_settingsDirectory, $"{pluginId}.{Guid.NewGuid():N}.tmp"));

            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
            }
            gate.Release();
        }
    }

    private string ResolvePluginPath(string pluginId)
    {
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        return PluginPaths.RequireContainedFile(_settingsDirectory, Path.Combine(_settingsDirectory, pluginId + ".json"));
    }

    private SemaphoreSlim GetGate(string pluginId)
    {
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        return _locks.GetOrAdd(pluginId, static _ => new SemaphoreSlim(1, 1));
    }

    private async Task<byte[]> ReadBoundedAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[MaxSettingsBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            length += read;
        }
        if (length > MaxSettingsBytes)
            throw new InvalidDataException($"Plugin settings file exceeds the {MaxSettingsBytes} byte limit.");
        return buffer[..length];
    }

    private sealed class ScopedPluginSettingsStorage(PluginSettingsStore store, string pluginId)
        : IPluginSettingsStorage, IDisposable
    {
        private bool _disposed;

        public int MaxBytes => store.MaxSettingsBytes;

        public Task<string?> ReadRawJsonAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return store.ReadRawJsonAsync(pluginId, cancellationToken);
        }

        public Task WriteRawJsonAsync(string json, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return store.WriteRawJsonAsync(pluginId, json, cancellationToken);
        }

        public Task<T?> ReadAsync<T>(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return store.ReadAsync<T>(pluginId, cancellationToken);
        }

        public Task WriteAsync<T>(T value, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return store.WriteAsync(pluginId, value, cancellationToken);
        }

        public Task DeleteAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return store.DeleteAsync(pluginId, cancellationToken);
        }

        public void Dispose() => _disposed = true;
    }
}
