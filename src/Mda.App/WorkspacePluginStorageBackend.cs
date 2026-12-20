// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Plugins;

namespace Mda.App;

/// <summary>
/// Thread-safe per-workspace storage backend bridging plugin optional JSON extensions and
/// additional binary resources with the open PMA package and save pipeline.
/// </summary>
internal sealed class WorkspacePluginStorageBackend : ITransactionalPluginProjectStorageBackend
{
    private readonly object sync = new();
    private PmaLoadedProject? retainedPackage;
    private readonly Dictionary<string, string> writtenExtensions = new(StringComparer.Ordinal);
    private readonly HashSet<string> removedExtensions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> writtenResources = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> removedResources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Invoked outside <see cref="sync"/> after a mutation commits. Callbacks must not synchronously
    /// re-enter <see cref="ScopedPluginProjectStorage"/> write/remove methods because callers may hold
    /// the per-backend manifest gate across backend mutations.
    /// </summary>
    internal Action? OnMutated { get; set; }

    internal void Reset()
    {
        lock (sync)
        {
            retainedPackage = null;
            writtenExtensions.Clear();
            removedExtensions.Clear();
            writtenResources.Clear();
            removedResources.Clear();
        }
    }

    internal void LoadFromPackage(PmaLoadedProject package)
    {
        lock (sync)
        {
            retainedPackage = package;
            writtenExtensions.Clear();
            removedExtensions.Clear();
            writtenResources.Clear();
            removedResources.Clear();
        }
    }

    internal void ApplyToSaveOptions(
        Dictionary<string, JsonElement> extensions,
        HashSet<string> removedExts,
        Dictionary<string, ReadOnlyMemory<byte>> resources,
        HashSet<string> removedRes)
    {
        lock (sync)
        {
            foreach (var removed in removedExtensions)
                removedExts.Add(removed);

            foreach (var (key, rawJson) in writtenExtensions)
            {
                removedExts.Remove(key);
                using var doc = JsonDocument.Parse(rawJson);
                extensions[key] = doc.RootElement.Clone();
            }

            foreach (var removed in removedResources)
                removedRes.Add(removed);

            foreach (var (path, bytes) in writtenResources)
            {
                removedRes.Remove(path);
                resources[path] = bytes.ToArray();
            }
        }
    }

    public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (writtenExtensions.TryGetValue(fullKey, out var written))
                return Task.FromResult<string?>(written);
            if (removedExtensions.Contains(fullKey))
                return Task.FromResult<string?>(null);
            if (retainedPackage is not null && retainedPackage.OptionalExtensions.TryGetValue(fullKey, out var element))
                return Task.FromResult<string?>(element.GetRawText());
            return Task.FromResult<string?>(null);
        }
    }

    public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            removedExtensions.Remove(fullKey);
            writtenExtensions[fullKey] = json;
        }

        OnMutated?.Invoke();
        return Task.CompletedTask;
    }

    public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool existed;
        lock (sync)
        {
            existed = writtenExtensions.Remove(fullKey);
            if (retainedPackage?.OptionalExtensions.ContainsKey(fullKey) == true)
            {
                existed |= removedExtensions.Add(fullKey);
            }
        }

        if (existed)
            OnMutated?.Invoke();
        return Task.FromResult(existed);
    }

    public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (retainedPackage is not null)
            {
                foreach (var key in retainedPackage.OptionalExtensions.Keys)
                {
                    if (!removedExtensions.Contains(key))
                        keys.Add(key);
                }
            }

            foreach (var key in writtenExtensions.Keys)
                keys.Add(key);
            return Task.FromResult<IReadOnlyList<string>>(keys.Order(StringComparer.Ordinal).ToArray());
        }
    }

    public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (writtenResources.TryGetValue(fullPath, out var written))
                return Task.FromResult<byte[]?>(written.ToArray());
            if (removedResources.Contains(fullPath))
                return Task.FromResult<byte[]?>(null);
            if (retainedPackage is not null && retainedPackage.ResourcePaths.Any(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult<byte[]?>(retainedPackage.ReadResource(fullPath));
            return Task.FromResult<byte[]?>(null);
        }
    }

    public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            removedResources.Remove(fullPath);
            writtenResources[fullPath] = data.ToArray();
        }

        OnMutated?.Invoke();
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool existed;
        lock (sync)
        {
            existed = writtenResources.Remove(fullPath);
            if (retainedPackage is not null && retainedPackage.ResourcePaths.Any(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                existed |= removedResources.Add(fullPath);
            }
        }

        if (existed)
            OnMutated?.Invoke();
        return Task.FromResult(existed);
    }

    public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (retainedPackage is not null)
            {
                foreach (var path in retainedPackage.ResourcePaths)
                {
                    if (!removedResources.Contains(path))
                        paths.Add(path);
                }
            }

            foreach (var path in writtenResources.Keys)
                paths.Add(path);
            return Task.FromResult<IReadOnlyList<string>>(paths.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        }
    }

    public Task ApplyBatchAsync(PluginProjectStorageBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.IsEmpty)
            return Task.CompletedTask;

        bool mutated = false;
        lock (sync)
        {
            foreach (var key in batch.ExtensionsToRemove)
            {
                bool existed = writtenExtensions.Remove(key);
                if (retainedPackage?.OptionalExtensions.ContainsKey(key) == true)
                    existed |= removedExtensions.Add(key);
                mutated |= existed;
            }

            foreach (var (key, json) in batch.ExtensionsToWrite)
            {
                removedExtensions.Remove(key);
                writtenExtensions[key] = json;
                mutated = true;
            }

            foreach (var path in batch.ResourcesToRemove)
            {
                bool existed = writtenResources.Remove(path);
                if (retainedPackage is not null && retainedPackage.ResourcePaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
                    existed |= removedResources.Add(path);
                mutated |= existed;
            }

            foreach (var (path, data) in batch.ResourcesToWrite)
            {
                removedResources.Remove(path);
                writtenResources[path] = data.ToArray();
                mutated = true;
            }
        }

        if (mutated)
            OnMutated?.Invoke();
        return Task.CompletedTask;
    }
}
