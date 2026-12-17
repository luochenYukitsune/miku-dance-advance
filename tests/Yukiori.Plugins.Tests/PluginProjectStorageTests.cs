// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginProjectStorageTests
{
    [Fact]
    public async Task Extension_and_resource_operations_lock_to_plugin_namespace_and_track_modern_flag()
    {
        var backend = new InMemoryPluginProjectStorageBackend();
        using var storage = new ScopedPluginProjectStorage(backend, "my.plugin");

        await storage.WriteExtensionJsonAsync("neutral-data", "{\"v\":1}", isModernExclusive: false, TestContext.Current.CancellationToken);
        await storage.WriteExtensionJsonAsync("shader-state", "{\"bloom\":0.5}", isModernExclusive: true, TestContext.Current.CancellationToken);

        Assert.Contains("plugin.my.plugin.neutral-data", backend.ExtensionsSnapshot.Keys);
        Assert.Contains("plugin.my.plugin.shader-state", backend.ExtensionsSnapshot.Keys);
        Assert.Contains(PluginProjectNamespace.ModernPluginExtensionsName, backend.ExtensionsSnapshot.Keys);

        using var trackingDoc = JsonDocument.Parse(backend.ExtensionsSnapshot[PluginProjectNamespace.ModernPluginExtensionsName]);
        var trackedKeys = trackingDoc.RootElement.GetProperty("extensionKeys").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["plugin.my.plugin.shader-state"], trackedKeys);

        var keys = await storage.ListExtensionKeysAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["neutral-data", "shader-state"], keys);

        // Overwriting with isModernExclusive: false removes tracking entry when empty.
        await storage.WriteExtensionJsonAsync("shader-state", "{\"bloom\":0.5}", isModernExclusive: false, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(PluginProjectNamespace.ModernPluginExtensionsName, backend.ExtensionsSnapshot.Keys);

        // Resources: neutral vs modern-exclusive paths.
        await storage.WriteResourceAsync("textures/lut.bin", new byte[] { 1, 2, 3 }, isModernExclusive: true, TestContext.Current.CancellationToken);
        Assert.Contains("render-resources/plugins/_modern/my.plugin/textures/lut.bin", backend.ResourcesSnapshot.Keys);
        Assert.Equal(new byte[] { 1, 2, 3 }, await storage.ReadResourceAsync("textures/lut.bin", TestContext.Current.CancellationToken));

        // Flipping same relative path to neutral moves it out of _modern/ without leaving duplicates.
        await storage.WriteResourceAsync("textures/lut.bin", new byte[] { 4, 5 }, isModernExclusive: false, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("render-resources/plugins/_modern/my.plugin/textures/lut.bin", backend.ResourcesSnapshot.Keys);
        Assert.Contains("render-resources/plugins/my.plugin/textures/lut.bin", backend.ResourcesSnapshot.Keys);
        Assert.Equal(["textures/lut.bin"], await storage.ListResourcePathsAsync(TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 15_000)]
    public async Task Concurrent_multi_plugin_writes_and_removes_serialize_modern_extension_tracking()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = new InMemoryPluginProjectStorageBackend();
        var backend = new BarrierManifestBackend(inner);
        using var storageA = new ScopedPluginProjectStorage(backend, "alpha");
        using var storageB = new ScopedPluginProjectStorage(backend, "beta");
        using var storageC = new ScopedPluginProjectStorage(backend, "gamma");

        // Task A enters the tracking read-modify-write window and pauses before writing org.mda.modern-plugin-extensions.
        var writeA = storageA.WriteExtensionJsonAsync("state", "{\"a\":1}", isModernExclusive: true, ct);
        await backend.FirstManifestReadEntered.WaitAsync(ct);

        // Start Task B concurrently while Task A is mid-RMW; shared backend gate must block Task B from reading stale state.
        var writeB = storageB.WriteExtensionJsonAsync("state", "{\"b\":2}", isModernExclusive: true, ct);
        await Task.Yield();
        Assert.Equal(1, backend.ManifestReadCount);

        // Release Task A and wait for both writes to finish.
        backend.ReleaseFirstManifestRead();
        await Task.WhenAll(writeA, writeB);

        var trackedAfterWrites = ReadTrackedKeys(inner);
        Assert.Equal(["plugin.alpha.state", "plugin.beta.state"], trackedAfterWrites);

        // Now run concurrent remove (alpha) and modern write (gamma) with async yields on every backend call.
        backend.EnableAsyncYieldOnly();
        var removeA = storageA.RemoveExtensionAsync("state", ct);
        var writeC = storageC.WriteExtensionJsonAsync("state", "{\"c\":3}", isModernExclusive: true, ct);
        await Task.WhenAll(removeA, writeC);

        Assert.True(await removeA);
        var trackedAfterConcurrentRemoveAndWrite = ReadTrackedKeys(inner);
        Assert.Equal(["plugin.beta.state", "plugin.gamma.state"], trackedAfterConcurrentRemoveAndWrite);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"not-an-object\"")]
    [InlineData("123")]
    [InlineData("null")]
    [InlineData("{invalid")]
    public async Task Non_object_or_malformed_modern_plugin_extensions_json_throws_InvalidDataException(string badJson)
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = new InMemoryPluginProjectStorageBackend();
        await backend.WriteOptionalExtensionJsonAsync(PluginProjectNamespace.ModernPluginExtensionsName, badJson, ct);

        using var storage = new ScopedPluginProjectStorage(backend, "my.plugin");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            storage.WriteExtensionJsonAsync("state", "{\"ok\":true}", isModernExclusive: true, ct));
    }

    [Fact]
    public async Task Plugin_id_modern_keeps_neutral_and_modern_exclusive_resource_prefixes_distinct()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("render-resources/plugins/modern/", PluginProjectNamespace.GetResourcePrefix("modern", isModernExclusive: false));
        Assert.Equal("render-resources/plugins/_modern/modern/", PluginProjectNamespace.GetResourcePrefix("modern", isModernExclusive: true));
        Assert.NotEqual(
            PluginProjectNamespace.ModernPluginResourceRoot,
            PluginProjectNamespace.GetResourcePrefix("modern", isModernExclusive: false));

        var backend = new InMemoryPluginProjectStorageBackend();
        using var storage = new ScopedPluginProjectStorage(backend, "modern");
        await storage.WriteResourceAsync("neutral.bin", new byte[] { 1, 2 }, isModernExclusive: false, ct);
        await storage.WriteResourceAsync("exclusive.bin", new byte[] { 3, 4 }, isModernExclusive: true, ct);

        Assert.Contains("render-resources/plugins/modern/neutral.bin", backend.ResourcesSnapshot.Keys);
        Assert.Contains("render-resources/plugins/_modern/modern/exclusive.bin", backend.ResourcesSnapshot.Keys);
    }

    [Theory]
    [InlineData(".leading")]
    [InlineData("trailing.")]
    [InlineData("a..b")]
    [InlineData("bad/slash")]
    [InlineData("")]
    public void Invalid_extension_keys_are_rejected(string badKey)
    {
        Assert.ThrowsAny<Exception>(() => PluginProjectNamespace.FormatExtensionKey("my.plugin", badKey));
    }

    [Theory]
    [InlineData("../escape.bin")]
    [InlineData("/rooted.bin")]
    [InlineData("back\\slash.bin")]
    [InlineData("dir/CON.bin")]
    [InlineData("dir/")]
    public void Invalid_resource_paths_are_rejected(string badPath)
    {
        Assert.ThrowsAny<Exception>(() => PluginProjectNamespace.FormatResourcePath("my.plugin", badPath));
    }

    [Fact]
    public async Task Disposed_project_storage_throws_ObjectDisposedException()
    {
        var backend = new InMemoryPluginProjectStorageBackend();
        var storage = new ScopedPluginProjectStorage(backend, "my.plugin");
        storage.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => storage.ReadExtensionJsonAsync("k", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => storage.ListResourcePathsAsync(TestContext.Current.CancellationToken));
    }

    private static string[] ReadTrackedKeys(InMemoryPluginProjectStorageBackend backend)
    {
        using var doc = JsonDocument.Parse(backend.ExtensionsSnapshot[PluginProjectNamespace.ModernPluginExtensionsName]);
        return doc.RootElement.GetProperty("extensionKeys").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    private sealed class BarrierManifestBackend(InMemoryPluginProjectStorageBackend inner) : IPluginProjectStorageBackend
    {
        private readonly TaskCompletionSource _firstReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _manifestReadCount;
        private volatile bool _yieldOnly;

        public Task FirstManifestReadEntered => _firstReadEntered.Task;
        public int ManifestReadCount => Volatile.Read(ref _manifestReadCount);

        public void ReleaseFirstManifestRead() => _releaseFirstRead.TrySetResult();
        public void EnableAsyncYieldOnly() => _yieldOnly = true;

        public async Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default)
        {
            if (string.Equals(fullKey, PluginProjectNamespace.ModernPluginExtensionsName, StringComparison.Ordinal))
            {
                var count = Interlocked.Increment(ref _manifestReadCount);
                if (count == 1)
                {
                    _firstReadEntered.TrySetResult();
                    await _releaseFirstRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (_yieldOnly)
                await Task.Yield();

            return await inner.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken).ConfigureAwait(false);
        }

        public async Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
        {
            if (_yieldOnly)
                await Task.Yield();
            await inner.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
        {
            if (_yieldOnly)
                await Task.Yield();
            return await inner.RemoveOptionalExtensionAsync(fullKey, cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default) =>
            inner.ListOptionalExtensionKeysAsync(cancellationToken);

        public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default) =>
            inner.ReadAdditionalResourceAsync(fullPath, cancellationToken);

        public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            inner.WriteAdditionalResourceAsync(fullPath, data, cancellationToken);

        public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default) =>
            inner.RemoveAdditionalResourceAsync(fullPath, cancellationToken);

        public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default) =>
            inner.ListAdditionalResourcePathsAsync(cancellationToken);
    }
}
