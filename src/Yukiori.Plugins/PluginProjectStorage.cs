// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>Namespace validation and prefix locking for plugin-owned project extensions and resources.</summary>
public static class PluginProjectNamespace
{
    public const string ModernPluginExtensionsName = "org.mda.modern-plugin-extensions";
    public const string PluginResourceRoot = "render-resources/plugins/";
    public const string ModernPluginResourceRoot = "render-resources/plugins/_modern/";
    private const int MaxExtensionNameLength = 256;
    private const int MaxResourcePathLength = 512;

    public static string GetExtensionPrefix(string pluginId)
    {
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        return $"plugin.{pluginId}.";
    }

    public static string GetResourcePrefix(string pluginId, bool isModernExclusive = false)
    {
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        return isModernExclusive
            ? $"{ModernPluginResourceRoot}{pluginId}/"
            : $"{PluginResourceRoot}{pluginId}/";
    }

    public static string FormatExtensionKey(string pluginId, string relativeKey)
    {
        var prefix = GetExtensionPrefix(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeKey);
        if (relativeKey.StartsWith('.') || relativeKey.EndsWith('.') || relativeKey.Contains("..", StringComparison.Ordinal) ||
            relativeKey.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new InvalidDataException("Plugin project extension keys must use ASCII letters, digits, '.', '_' or '-' without leading/trailing '.' or '..'.");
        var fullKey = prefix + relativeKey;
        if (fullKey.Length > MaxExtensionNameLength)
            throw new InvalidDataException($"Plugin project extension key exceeds {MaxExtensionNameLength} characters.");
        return fullKey;
    }

    public static bool TryExtractRelativeExtensionKey(string pluginId, string fullKey, out string relativeKey)
    {
        var prefix = GetExtensionPrefix(pluginId);
        if (fullKey.StartsWith(prefix, StringComparison.Ordinal) && fullKey.Length > prefix.Length)
        {
            relativeKey = fullKey[prefix.Length..];
            return true;
        }
        relativeKey = string.Empty;
        return false;
    }

    public static string FormatResourcePath(string pluginId, string relativePath, bool isModernExclusive = false)
    {
        var prefix = GetResourcePrefix(pluginId, isModernExclusive);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (relativePath.StartsWith('/') || relativePath.EndsWith('/') || relativePath.Contains('\\'))
            throw new InvalidDataException("Plugin project resource paths must be relative forward-slash paths.");
        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') ||
                segment.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) ||
                IsDeviceName(segment))
                throw new InvalidDataException("Plugin project resource paths must use canonical safe ASCII segments.");
        }
        var fullPath = prefix + relativePath;
        if (fullPath.Length > MaxResourcePathLength)
            throw new InvalidDataException($"Plugin project resource path exceeds {MaxResourcePathLength} characters.");
        return fullPath;
    }

    public static bool TryExtractRelativeResourcePath(
        string pluginId,
        string fullPath,
        out string relativePath,
        out bool isModernExclusive)
    {
        var modernPrefix = GetResourcePrefix(pluginId, isModernExclusive: true);
        if (fullPath.StartsWith(modernPrefix, StringComparison.OrdinalIgnoreCase) && fullPath.Length > modernPrefix.Length)
        {
            relativePath = fullPath[modernPrefix.Length..];
            isModernExclusive = true;
            return true;
        }
        var neutralPrefix = GetResourcePrefix(pluginId, isModernExclusive: false);
        if (fullPath.StartsWith(neutralPrefix, StringComparison.OrdinalIgnoreCase) && fullPath.Length > neutralPrefix.Length)
        {
            relativePath = fullPath[neutralPrefix.Length..];
            isModernExclusive = false;
            return true;
        }
        relativePath = string.Empty;
        isModernExclusive = false;
        return false;
    }

    private static bool IsDeviceName(string segment)
    {
        var stem = segment.Split('.')[0];
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 &&
             (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             stem[3] is >= '1' and <= '9');
    }
}

/// <summary>Host-provided backing store for <see cref="ScopedPluginProjectStorage"/>.</summary>
public interface IPluginProjectStorageBackend
{
    Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default);
    Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default);
    Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default);

    Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default);
    Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default);
}

/// <summary>Atomic batch of extension and resource mutations applied by <see cref="ITransactionalPluginProjectStorageBackend"/>.</summary>
public sealed class PluginProjectStorageBatch
{
    public IReadOnlyDictionary<string, string> ExtensionsToWrite { get; }
    public IReadOnlyList<string> ExtensionsToRemove { get; }
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> ResourcesToWrite { get; }
    public IReadOnlyList<string> ResourcesToRemove { get; }

    public PluginProjectStorageBatch(
        IReadOnlyDictionary<string, string>? extensionsToWrite = null,
        IReadOnlyList<string>? extensionsToRemove = null,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? resourcesToWrite = null,
        IReadOnlyList<string>? resourcesToRemove = null)
    {
        var extWrite = new Dictionary<string, string>(StringComparer.Ordinal);
        if (extensionsToWrite is not null)
        {
            foreach (var (key, value) in extensionsToWrite)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                ArgumentNullException.ThrowIfNull(value);
                extWrite[key] = value;
            }
        }

        var extRemoveSet = new HashSet<string>(StringComparer.Ordinal);
        var extRemove = new List<string>();
        if (extensionsToRemove is not null)
        {
            foreach (var key in extensionsToRemove)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (extWrite.ContainsKey(key))
                    throw new ArgumentException($"Extension key '{key}' cannot be both written and removed in the same batch.", nameof(extensionsToRemove));
                if (extRemoveSet.Add(key))
                    extRemove.Add(key);
            }
        }

        var resWrite = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase);
        if (resourcesToWrite is not null)
        {
            foreach (var (path, data) in resourcesToWrite)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                if (!resWrite.TryAdd(path, data.ToArray()))
                    throw new ArgumentException($"Duplicate resource path '{path}' in storage batch (case-insensitive collision).", nameof(resourcesToWrite));
            }
        }

        var resRemoveSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resRemove = new List<string>();
        if (resourcesToRemove is not null)
        {
            foreach (var path in resourcesToRemove)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                if (resWrite.ContainsKey(path))
                    throw new ArgumentException($"Resource path '{path}' cannot be both written and removed in the same batch.", nameof(resourcesToRemove));
                if (resRemoveSet.Add(path))
                    resRemove.Add(path);
            }
        }

        ExtensionsToWrite = new ReadOnlyDictionary<string, string>(extWrite);
        ExtensionsToRemove = Array.AsReadOnly(extRemove.ToArray());
        ResourcesToWrite = new ReadOnlyDictionary<string, ReadOnlyMemory<byte>>(resWrite);
        ResourcesToRemove = Array.AsReadOnly(resRemove.ToArray());
    }

    public bool IsEmpty =>
        ExtensionsToWrite.Count == 0 &&
        ExtensionsToRemove.Count == 0 &&
        ResourcesToWrite.Count == 0 &&
        ResourcesToRemove.Count == 0;
}

/// <summary>
/// Optional extension to <see cref="IPluginProjectStorageBackend"/> that commits a multi-entry
/// extension/resource batch atomically under a single backend lock.
/// </summary>
public interface ITransactionalPluginProjectStorageBackend : IPluginProjectStorageBackend
{
    Task ApplyBatchAsync(PluginProjectStorageBatch batch, CancellationToken cancellationToken = default);
}

/// <summary>Thread-safe in-memory <see cref="IPluginProjectStorageBackend"/> for testing and host adapters.</summary>
public sealed class InMemoryPluginProjectStorageBackend : ITransactionalPluginProjectStorageBackend
{
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _extensions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _resources = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string> ExtensionsSnapshot
    {
        get { lock (_sync) return new Dictionary<string, string>(_extensions, StringComparer.Ordinal); }
    }

    public IReadOnlyDictionary<string, byte[]> ResourcesSnapshot
    {
        get { lock (_sync) return _resources.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.OrdinalIgnoreCase); }
    }

    public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult(_extensions.TryGetValue(fullKey, out var value) ? value : null);
    }

    public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            _extensions[fullKey] = json;
        return Task.CompletedTask;
    }

    public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult(_extensions.Remove(fullKey));
    }

    public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult<IReadOnlyList<string>>(_extensions.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult(_resources.TryGetValue(fullPath, out var bytes) ? bytes.ToArray() : null);
    }

    public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            _resources[fullPath] = data.ToArray();
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult(_resources.Remove(fullPath));
    }

    public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult<IReadOnlyList<string>>(_resources.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public Task ApplyBatchAsync(PluginProjectStorageBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.IsEmpty)
            return Task.CompletedTask;

        lock (_sync)
        {
            foreach (var key in batch.ExtensionsToRemove)
                _extensions.Remove(key);
            foreach (var (key, json) in batch.ExtensionsToWrite)
                _extensions[key] = json;
            foreach (var path in batch.ResourcesToRemove)
                _resources.Remove(path);
            foreach (var (path, data) in batch.ResourcesToWrite)
                _resources[path] = data.ToArray();
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Capability-scoped <see cref="IPluginProjectStorage"/> enforcing <c>plugin.&lt;plugin-id&gt;.*</c>,
/// <c>render-resources/plugins/[_modern/]&lt;plugin-id&gt;/...</c>, and <c>org.mda.modern-plugin-extensions</c>.
/// </summary>
public sealed class ScopedPluginProjectStorage : IPluginProjectStorage, IDisposable
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 64 };
    private static readonly ConditionalWeakTable<IPluginProjectStorageBackend, SemaphoreSlim> BackendGates = new();
    private readonly IPluginProjectStorageBackend _backend;
    private readonly string _pluginId;
    private readonly SemaphoreSlim _manifestGate;
    private bool _disposed;

    public ScopedPluginProjectStorage(IPluginProjectStorageBackend backend, string pluginId)
    {
        ArgumentNullException.ThrowIfNull(backend);
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        _backend = backend;
        _pluginId = pluginId;
        _manifestGate = BackendGates.GetValue(backend, static _ => new SemaphoreSlim(1, 1));
    }

    public Task<string?> ReadExtensionJsonAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fullKey = PluginProjectNamespace.FormatExtensionKey(_pluginId, key);
        return _backend.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken);
    }

    public async Task WriteExtensionJsonAsync(
        string key,
        string json,
        bool isModernExclusive = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(json);
        var fullKey = PluginProjectNamespace.FormatExtensionKey(_pluginId, key);
        try
        {
            using var _ = JsonDocument.Parse(json, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid JSON for plugin project extension '{fullKey}': {ex.Message}", ex);
        }

        await _manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Validate and precompute modern extension tracking before mutating the backend.
            var existingManifestJson = await _backend.ReadOptionalExtensionJsonAsync(
                PluginProjectNamespace.ModernPluginExtensionsName, cancellationToken).ConfigureAwait(false);
            var plan = ComputeModernExtensionTrackingPlan(existingManifestJson, fullKey, isModernExclusive);

            if (_backend is ITransactionalPluginProjectStorageBackend transactional)
            {
                var extensionsToWrite = new Dictionary<string, string>(StringComparer.Ordinal) { [fullKey] = json };
                string[]? extensionsToRemove = null;
                if (plan.Action == ModernTrackingAction.Write)
                    extensionsToWrite[PluginProjectNamespace.ModernPluginExtensionsName] = plan.NextJson!;
                else if (plan.Action == ModernTrackingAction.Remove)
                    extensionsToRemove = [PluginProjectNamespace.ModernPluginExtensionsName];

                var batch = new PluginProjectStorageBatch(
                    extensionsToWrite: extensionsToWrite,
                    extensionsToRemove: extensionsToRemove);
                await transactional.ApplyBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return;
            }

            string? previousValue = plan.Action != ModernTrackingAction.None
                ? await _backend.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken).ConfigureAwait(false)
                : null;

            await _backend.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken).ConfigureAwait(false);
            if (plan.Action != ModernTrackingAction.None)
            {
                try
                {
                    await ApplyModernTrackingPlanUnlockedAsync(plan, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception primaryEx)
                {
                    await RollbackExtensionMutationAsync(fullKey, previousValue, primaryEx).ConfigureAwait(false);
                    throw;
                }
            }
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    public async Task<bool> RemoveExtensionAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fullKey = PluginProjectNamespace.FormatExtensionKey(_pluginId, key);
        await _manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousValue = await _backend.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken).ConfigureAwait(false);
            if (previousValue is null)
                return false;

            var existingManifestJson = await _backend.ReadOptionalExtensionJsonAsync(
                PluginProjectNamespace.ModernPluginExtensionsName, cancellationToken).ConfigureAwait(false);
            var plan = ComputeModernExtensionTrackingPlan(existingManifestJson, fullKey, isModernExclusive: false);

            if (_backend is ITransactionalPluginProjectStorageBackend transactional)
            {
                Dictionary<string, string>? extensionsToWrite = null;
                var extensionsToRemove = new List<string> { fullKey };
                if (plan.Action == ModernTrackingAction.Write)
                    extensionsToWrite = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [PluginProjectNamespace.ModernPluginExtensionsName] = plan.NextJson!
                    };
                else if (plan.Action == ModernTrackingAction.Remove)
                    extensionsToRemove.Add(PluginProjectNamespace.ModernPluginExtensionsName);

                var batch = new PluginProjectStorageBatch(
                    extensionsToWrite: extensionsToWrite,
                    extensionsToRemove: extensionsToRemove);
                await transactional.ApplyBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return true;
            }

            var removed = await _backend.RemoveOptionalExtensionAsync(fullKey, cancellationToken).ConfigureAwait(false);
            if (!removed)
                return false;

            if (plan.Action != ModernTrackingAction.None)
            {
                try
                {
                    await ApplyModernTrackingPlanUnlockedAsync(plan, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception primaryEx)
                {
                    await RollbackExtensionMutationAsync(fullKey, previousValue, primaryEx).ConfigureAwait(false);
                    throw;
                }
            }
            return true;
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ListExtensionKeysAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var keys = await _backend.ListOptionalExtensionKeysAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<string>();
        foreach (var fullKey in keys)
        {
            if (PluginProjectNamespace.TryExtractRelativeExtensionKey(_pluginId, fullKey, out var rel))
                result.Add(rel);
        }
        return Array.AsReadOnly(result.ToArray());
    }

    public async Task<byte[]?> ReadResourceAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var modernPath = PluginProjectNamespace.FormatResourcePath(_pluginId, relativePath, isModernExclusive: true);
        var modernBytes = await _backend.ReadAdditionalResourceAsync(modernPath, cancellationToken).ConfigureAwait(false);
        if (modernBytes is not null)
            return modernBytes;
        var neutralPath = PluginProjectNamespace.FormatResourcePath(_pluginId, relativePath, isModernExclusive: false);
        return await _backend.ReadAdditionalResourceAsync(neutralPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteResourceAsync(
        string relativePath,
        ReadOnlyMemory<byte> data,
        bool isModernExclusive = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetPath = PluginProjectNamespace.FormatResourcePath(_pluginId, relativePath, isModernExclusive);
        var otherPath = PluginProjectNamespace.FormatResourcePath(_pluginId, relativePath, !isModernExclusive);

        await _manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_backend is ITransactionalPluginProjectStorageBackend transactional)
            {
                var batch = new PluginProjectStorageBatch(
                    resourcesToWrite: new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [targetPath] = data
                    },
                    resourcesToRemove: [otherPath]);
                await transactional.ApplyBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return;
            }

            var previousTarget = await _backend.ReadAdditionalResourceAsync(targetPath, cancellationToken).ConfigureAwait(false);
            await _backend.WriteAdditionalResourceAsync(targetPath, data, cancellationToken).ConfigureAwait(false);
            try
            {
                await _backend.RemoveAdditionalResourceAsync(otherPath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception primaryEx)
            {
                await RollbackResourceMutationAsync(targetPath, previousTarget, primaryEx).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    public async Task<bool> RemoveResourceAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var modernPath = PluginProjectNamespace.FormatResourcePath(_pluginId, relativePath, isModernExclusive: true);
        var neutralPath = PluginProjectNamespace.FormatResourcePath(_pluginId, relativePath, isModernExclusive: false);

        await _manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousModern = await _backend.ReadAdditionalResourceAsync(modernPath, cancellationToken).ConfigureAwait(false);
            var previousNeutral = await _backend.ReadAdditionalResourceAsync(neutralPath, cancellationToken).ConfigureAwait(false);
            if (previousModern is null && previousNeutral is null)
                return false;

            if (_backend is ITransactionalPluginProjectStorageBackend transactional)
            {
                var batch = new PluginProjectStorageBatch(resourcesToRemove: [modernPath, neutralPath]);
                await transactional.ApplyBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return true;
            }

            var removedModern = await _backend.RemoveAdditionalResourceAsync(modernPath, cancellationToken).ConfigureAwait(false);
            try
            {
                var removedNeutral = await _backend.RemoveAdditionalResourceAsync(neutralPath, cancellationToken).ConfigureAwait(false);
                return removedModern || removedNeutral;
            }
            catch (Exception primaryEx)
            {
                if (removedModern && previousModern is not null)
                    await RollbackResourceMutationAsync(modernPath, previousModern, primaryEx).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ListResourcePathsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var paths = await _backend.ListAdditionalResourcePathsAsync(cancellationToken).ConfigureAwait(false);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fullPath in paths)
        {
            if (PluginProjectNamespace.TryExtractRelativeResourcePath(_pluginId, fullPath, out var rel, out _))
                result.Add(rel);
        }
        return Array.AsReadOnly(result.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public void Dispose() => _disposed = true;

    private enum ModernTrackingAction
    {
        None,
        Write,
        Remove
    }

    private readonly record struct ModernTrackingPlan(ModernTrackingAction Action, string? NextJson);

    private static ModernTrackingPlan ComputeModernExtensionTrackingPlan(
        string? existingJson,
        string fullKey,
        bool isModernExclusive)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        var prefixes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(existingJson);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"Invalid JSON in '{PluginProjectNamespace.ModernPluginExtensionsName}': {ex.Message}", ex);
            }

            if (parsed is not JsonObject doc)
            {
                throw new InvalidDataException(
                    $"'{PluginProjectNamespace.ModernPluginExtensionsName}' must be a JSON object.");
            }

            if (doc.TryGetPropertyValue("extensionKeys", out var extNode) && extNode is not null)
            {
                if (extNode is not JsonArray extArr)
                    throw new InvalidDataException($"'{PluginProjectNamespace.ModernPluginExtensionsName}.extensionKeys' must be a JSON array.");
                foreach (var item in extArr)
                {
                    if (item is not JsonValue extVal || !extVal.TryGetValue<string>(out var k))
                        throw new InvalidDataException($"'{PluginProjectNamespace.ModernPluginExtensionsName}.extensionKeys' must contain strings.");
                    if (k.Length > 0)
                        keys.Add(k);
                }
            }
            if (doc.TryGetPropertyValue("resourcePrefixes", out var resNode) && resNode is not null)
            {
                if (resNode is not JsonArray resArr)
                    throw new InvalidDataException($"'{PluginProjectNamespace.ModernPluginExtensionsName}.resourcePrefixes' must be a JSON array.");
                foreach (var item in resArr)
                {
                    if (item is not JsonValue resVal || !resVal.TryGetValue<string>(out var p))
                        throw new InvalidDataException($"'{PluginProjectNamespace.ModernPluginExtensionsName}.resourcePrefixes' must contain strings.");
                    if (p.Length > 0)
                        prefixes.Add(p);
                }
            }
        }

        var changed = isModernExclusive ? keys.Add(fullKey) : keys.Remove(fullKey);
        if (!changed)
            return new ModernTrackingPlan(ModernTrackingAction.None, null);

        if (keys.Count == 0 && prefixes.Count == 0)
            return new ModernTrackingPlan(ModernTrackingAction.Remove, null);

        var payload = new JsonObject
        {
            ["version"] = 1,
            ["extensionKeys"] = new JsonArray(keys.Select(k => JsonValue.Create(k)).ToArray()),
            ["resourcePrefixes"] = new JsonArray(prefixes.Select(p => JsonValue.Create(p)).ToArray())
        };
        return new ModernTrackingPlan(ModernTrackingAction.Write, payload.ToJsonString());
    }

    private async Task ApplyModernTrackingPlanUnlockedAsync(ModernTrackingPlan plan, CancellationToken cancellationToken)
    {
        switch (plan.Action)
        {
            case ModernTrackingAction.Remove:
                await _backend.RemoveOptionalExtensionAsync(
                    PluginProjectNamespace.ModernPluginExtensionsName, cancellationToken).ConfigureAwait(false);
                break;
            case ModernTrackingAction.Write:
                await _backend.WriteOptionalExtensionJsonAsync(
                    PluginProjectNamespace.ModernPluginExtensionsName,
                    plan.NextJson!,
                    cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task RollbackExtensionMutationAsync(string fullKey, string? previousValue, Exception primaryEx)
    {
        try
        {
            if (previousValue is null)
                await _backend.RemoveOptionalExtensionAsync(fullKey, CancellationToken.None).ConfigureAwait(false);
            else
                await _backend.WriteOptionalExtensionJsonAsync(fullKey, previousValue, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackEx)
        {
            throw new AggregateException(
                $"Failed to update '{PluginProjectNamespace.ModernPluginExtensionsName}' and compensating rollback for '{fullKey}' also failed.",
                primaryEx,
                rollbackEx);
        }
    }

    private async Task RollbackResourceMutationAsync(string path, byte[]? previousValue, Exception primaryEx)
    {
        try
        {
            if (previousValue is null)
                await _backend.RemoveAdditionalResourceAsync(path, CancellationToken.None).ConfigureAwait(false);
            else
                await _backend.WriteAdditionalResourceAsync(path, previousValue, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackEx)
        {
            throw new AggregateException(
                $"Failed to complete multi-step resource mutation and compensating rollback for '{path}' also failed.",
                primaryEx,
                rollbackEx);
        }
    }
}
