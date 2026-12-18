// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginProjectStorageAtomicityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 15_000)]
    public async Task Transactional_backend_commits_extension_and_resource_mutations_as_single_atomic_batches()
    {
        var inner = new InMemoryPluginProjectStorageBackend();
        var spy = new SpyTransactionalBackend(inner);
        using var storage = new ScopedPluginProjectStorage(spy, "atomic.plugin");

        await storage.WriteExtensionJsonAsync("state", "{\"v\":1}", isModernExclusive: true, Ct);
        Assert.Equal(1, spy.BatchCount);
        Assert.Equal(0, spy.SingleWriteCount);
        Assert.Equal(0, spy.SingleRemoveCount);
        Assert.Equal(["plugin.atomic.plugin.state"], ReadTrackedKeys(inner));
        Assert.Equal("{\"v\":1}", inner.ExtensionsSnapshot["plugin.atomic.plugin.state"]);

        // Flip to neutral: removes org.mda.modern-plugin-extensions in the same single batch.
        await storage.WriteExtensionJsonAsync("state", "{\"v\":2}", isModernExclusive: false, Ct);
        Assert.Equal(2, spy.BatchCount);
        Assert.Equal(0, spy.SingleWriteCount);
        Assert.Equal(0, spy.SingleRemoveCount);
        Assert.DoesNotContain(PluginProjectNamespace.ModernPluginExtensionsName, inner.ExtensionsSnapshot.Keys);
        Assert.Equal("{\"v\":2}", inner.ExtensionsSnapshot["plugin.atomic.plugin.state"]);

        // Mark modern again and then remove extension in one batch.
        await storage.WriteExtensionJsonAsync("state", "{\"v\":3}", isModernExclusive: true, Ct);
        Assert.True(await storage.RemoveExtensionAsync("state", Ct));
        Assert.Equal(4, spy.BatchCount);
        Assert.Empty(inner.ExtensionsSnapshot);

        // Resource write and modern/neutral flip commit in single batches without duplicates.
        await storage.WriteResourceAsync("lut/main.bin", new byte[] { 1, 2, 3 }, isModernExclusive: true, Ct);
        Assert.Equal(5, spy.BatchCount);
        await storage.WriteResourceAsync("lut/main.bin", new byte[] { 4, 5 }, isModernExclusive: false, Ct);
        Assert.Equal(6, spy.BatchCount);
        Assert.Single(inner.ResourcesSnapshot);
        Assert.Contains("render-resources/plugins/atomic.plugin/lut/main.bin", inner.ResourcesSnapshot.Keys);

        Assert.True(await storage.RemoveResourceAsync("lut/main.bin", Ct));
        Assert.Equal(7, spy.BatchCount);
        Assert.Empty(inner.ResourcesSnapshot);
        Assert.Equal(0, spy.SingleWriteCount);
        Assert.Equal(0, spy.SingleRemoveCount);

        // Failed atomic batch leaves backend snapshot completely unchanged.
        await storage.WriteExtensionJsonAsync("keep", "{\"ok\":true}", isModernExclusive: false, Ct);
        spy.FailNextBatch = new IOException("injected-batch-failure");
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            storage.WriteExtensionJsonAsync("keep", "{\"ok\":false}", isModernExclusive: true, Ct));
        Assert.Equal("injected-batch-failure", ex.Message);
        Assert.Equal("{\"ok\":true}", inner.ExtensionsSnapshot["plugin.atomic.plugin.keep"]);
        Assert.DoesNotContain(PluginProjectNamespace.ModernPluginExtensionsName, inner.ExtensionsSnapshot.Keys);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Corrupt_modern_index_rejects_write_and_remove_before_mutating_extension_key(bool transactional)
    {
        var inner = new InMemoryPluginProjectStorageBackend();
        IPluginProjectStorageBackend backend = transactional ? inner : new NonTransactionalWrapper(inner);
        using var storage = new ScopedPluginProjectStorage(backend, "corrupt.guard");

        await storage.WriteExtensionJsonAsync("existing", "{\"v\":1}", isModernExclusive: false, Ct);
        await inner.WriteOptionalExtensionJsonAsync(PluginProjectNamespace.ModernPluginExtensionsName, "{not-valid-json", Ct);

        // Write new key fails BEFORE creating plugin.corrupt.guard.fresh.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            storage.WriteExtensionJsonAsync("fresh", "{\"v\":2}", isModernExclusive: true, Ct));
        Assert.DoesNotContain("plugin.corrupt.guard.fresh", inner.ExtensionsSnapshot.Keys);

        // Overwrite existing key fails BEFORE modifying plugin.corrupt.guard.existing.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            storage.WriteExtensionJsonAsync("existing", "{\"v\":999}", isModernExclusive: true, Ct));
        Assert.Equal("{\"v\":1}", inner.ExtensionsSnapshot["plugin.corrupt.guard.existing"]);

        // Remove existing key fails BEFORE removing plugin.corrupt.guard.existing.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            storage.RemoveExtensionAsync("existing", Ct));
        Assert.Equal("{\"v\":1}", inner.ExtensionsSnapshot["plugin.corrupt.guard.existing"]);
    }

    [Fact(Timeout = 15_000)]
    public async Task Non_transactional_backend_rolls_back_extension_write_overwrite_and_remove_when_modern_index_fails()
    {
        var inner = new InMemoryPluginProjectStorageBackend();
        var fault = new FaultInjectingNonTransactionalBackend(inner);
        using var storage = new ScopedPluginProjectStorage(fault, "rollback.plugin");

        // 1) New key write fails during step-2 manifest write -> compensating remove cleans up step-1 key.
        fault.FailOnExtensionWrite = key => key == PluginProjectNamespace.ModernPluginExtensionsName
            ? new IOException("step2-manifest-write-failed")
            : null;
        var writeNewEx = await Assert.ThrowsAsync<IOException>(() =>
            storage.WriteExtensionJsonAsync("state", "{\"v\":1}", isModernExclusive: true, Ct));
        Assert.Equal("step2-manifest-write-failed", writeNewEx.Message);
        Assert.Empty(inner.ExtensionsSnapshot);

        // Seed a neutral value, then fail promoting it to modern -> compensating write restores previous value.
        fault.ResetFaults();
        await storage.WriteExtensionJsonAsync("state", "{\"v\":1}", isModernExclusive: false, Ct);
        fault.FailOnExtensionWrite = key => key == PluginProjectNamespace.ModernPluginExtensionsName
            ? new IOException("step2-promote-failed")
            : null;
        var overwriteEx = await Assert.ThrowsAsync<IOException>(() =>
            storage.WriteExtensionJsonAsync("state", "{\"v\":2}", isModernExclusive: true, Ct));
        Assert.Equal("step2-promote-failed", overwriteEx.Message);
        Assert.Equal("{\"v\":1}", inner.ExtensionsSnapshot["plugin.rollback.plugin.state"]);
        Assert.DoesNotContain(PluginProjectNamespace.ModernPluginExtensionsName, inner.ExtensionsSnapshot.Keys);

        // 2) Seed a modern-exclusive key, then fail removing the manifest during RemoveExtensionAsync -> restores key.
        fault.ResetFaults();
        await storage.WriteExtensionJsonAsync("state", "{\"v\":2}", isModernExclusive: true, Ct);
        fault.FailOnExtensionRemove = key => key == PluginProjectNamespace.ModernPluginExtensionsName
            ? new IOException("step2-manifest-remove-failed")
            : null;
        var removeEx = await Assert.ThrowsAsync<IOException>(() =>
            storage.RemoveExtensionAsync("state", Ct));
        Assert.Equal("step2-manifest-remove-failed", removeEx.Message);
        Assert.Equal("{\"v\":2}", inner.ExtensionsSnapshot["plugin.rollback.plugin.state"]);
        Assert.Equal(["plugin.rollback.plugin.state"], ReadTrackedKeys(inner));
    }

    [Fact(Timeout = 15_000)]
    public async Task Non_transactional_backend_throws_AggregateException_when_both_primary_and_rollback_fail()
    {
        var inner = new InMemoryPluginProjectStorageBackend();
        var fault = new FaultInjectingNonTransactionalBackend(inner);
        using var storage = new ScopedPluginProjectStorage(fault, "double.fault");

        fault.FailOnExtensionWrite = key => key == PluginProjectNamespace.ModernPluginExtensionsName
            ? new IOException("primary-manifest-write-failed")
            : null;
        fault.FailOnExtensionRemove = key => key == "plugin.double.fault.state"
            ? new IOException("rollback-remove-failed")
            : null;

        var agg = await Assert.ThrowsAsync<AggregateException>(() =>
            storage.WriteExtensionJsonAsync("state", "{\"v\":1}", isModernExclusive: true, Ct));
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Equal("primary-manifest-write-failed", agg.InnerExceptions[0].Message);
        Assert.Equal("rollback-remove-failed", agg.InnerExceptions[1].Message);
    }

    [Fact(Timeout = 15_000)]
    public async Task Non_transactional_backend_rolls_back_resource_flip_and_remove_and_aggregates_double_faults()
    {
        var inner = new InMemoryPluginProjectStorageBackend();
        var fault = new FaultInjectingNonTransactionalBackend(inner);
        using var storage = new ScopedPluginProjectStorage(fault, "res.rollback");

        const string modernPath = "render-resources/plugins/_modern/res.rollback/tex/a.bin";
        const string neutralPath = "render-resources/plugins/res.rollback/tex/a.bin";

        await storage.WriteResourceAsync("tex/a.bin", new byte[] { 10, 20 }, isModernExclusive: false, Ct);

        // Fail step-2 removal of neutral path when flipping to modern -> compensating rollback deletes modern path.
        fault.FailOnResourceRemove = path => string.Equals(path, neutralPath, StringComparison.OrdinalIgnoreCase)
            ? new IOException("remove-neutral-failed")
            : null;
        await Assert.ThrowsAsync<IOException>(() =>
            storage.WriteResourceAsync("tex/a.bin", new byte[] { 30, 40 }, isModernExclusive: true, Ct));
        Assert.DoesNotContain(modernPath, inner.ResourcesSnapshot.Keys);
        Assert.Equal(new byte[] { 10, 20 }, inner.ResourcesSnapshot[neutralPath]);

        // Double fault during resource flip -> AggregateException with both primary and rollback failures.
        fault.FailOnResourceRemove = _ => new IOException("all-resource-removes-failed");
        var resAgg = await Assert.ThrowsAsync<AggregateException>(() =>
            storage.WriteResourceAsync("tex/a.bin", new byte[] { 50 }, isModernExclusive: true, Ct));
        Assert.Equal(2, resAgg.InnerExceptions.Count);

        // RemoveResourceAsync when both modern and neutral exist: failing step-2 neutral remove restores modern.
        fault.ResetFaults();
        await inner.WriteAdditionalResourceAsync(modernPath, new byte[] { 7, 8 }, Ct);
        await inner.WriteAdditionalResourceAsync(neutralPath, new byte[] { 9 }, Ct);
        fault.FailOnResourceRemove = path => string.Equals(path, neutralPath, StringComparison.OrdinalIgnoreCase)
            ? new IOException("remove-neutral-step2-failed")
            : null;
        await Assert.ThrowsAsync<IOException>(() => storage.RemoveResourceAsync("tex/a.bin", Ct));
        Assert.Equal(new byte[] { 7, 8 }, inner.ResourcesSnapshot[modernPath]);
        Assert.Equal(new byte[] { 9 }, inner.ResourcesSnapshot[neutralPath]);
    }

    [Fact(Timeout = 15_000)]
    public async Task Resource_writes_serialize_through_manifest_gate_and_leave_no_duplicate_modern_and_neutral_copies()
    {
        var inner = new InMemoryPluginProjectStorageBackend();
        var barrier = new ResourceBarrierNonTransactionalBackend(inner);
        using var storage = new ScopedPluginProjectStorage(barrier, "gate.res");

        var flipModern = storage.WriteResourceAsync("shared/ramp.bin", new byte[] { 1, 2 }, isModernExclusive: true, Ct);
        await barrier.FirstWriteEntered.WaitAsync(Ct);

        // Concurrent flip to neutral must wait on _manifestGate before writing.
        var flipNeutral = storage.WriteResourceAsync("shared/ramp.bin", new byte[] { 3, 4 }, isModernExclusive: false, Ct);
        await Task.Yield();
        Assert.Equal(1, barrier.WriteCallCount);

        barrier.ReleaseFirstWrite();
        await Task.WhenAll(flipModern, flipNeutral);

        Assert.Single(inner.ResourcesSnapshot);
        Assert.Equal(new byte[] { 3, 4 }, await storage.ReadResourceAsync("shared/ramp.bin", Ct));
    }

    [Fact(Timeout = 15_000)]
    public void Storage_batch_rejects_conflicting_write_and_remove_keys_and_defensively_copies_buffers()
    {
        Assert.Throws<ArgumentException>(() => new PluginProjectStorageBatch(
            extensionsToWrite: new Dictionary<string, string> { ["plugin.a.k"] = "{}" },
            extensionsToRemove: ["plugin.a.k"]));

        Assert.Throws<ArgumentException>(() => new PluginProjectStorageBatch(
            resourcesToWrite: new Dictionary<string, ReadOnlyMemory<byte>> { ["render-resources/plugins/a/f.bin"] = new byte[] { 1 } },
            resourcesToRemove: ["RENDER-RESOURCES/PLUGINS/A/F.BIN"]));

        Assert.Throws<ArgumentException>(() => new PluginProjectStorageBatch(
            resourcesToWrite: new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["render-resources/plugins/a/f.bin"] = new byte[] { 1 },
                ["RENDER-RESOURCES/PLUGINS/A/F.BIN"] = new byte[] { 2 }
            }));

        var source = new byte[] { 1, 2, 3 };
        var batch = new PluginProjectStorageBatch(
            resourcesToWrite: new Dictionary<string, ReadOnlyMemory<byte>> { ["render-resources/plugins/a/f.bin"] = source });
        source[0] = 99;
        Assert.Equal(new byte[] { 1, 2, 3 }, batch.ResourcesToWrite["render-resources/plugins/a/f.bin"].ToArray());
    }

    [Fact(Timeout = 15_000)]
    public void PluginPaths_normalizes_extended_paths_validates_arguments_and_applies_additive_reparse_seam()
    {
        string tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "yukiori-paths-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string nestedDir = Directory.CreateDirectory(Path.Combine(tempDir, "sub")).FullName;
            string childFile = Path.Combine(nestedDir, "plugin.dll");
            File.WriteAllBytes(childFile, [1, 2, 3]);

            Assert.Throws<ArgumentNullException>(() => PluginPaths.RequireContainedFile(null!, childFile));
            Assert.Throws<ArgumentNullException>(() => PluginPaths.RequireContainedFile(tempDir, null!));
            Assert.Throws<ArgumentException>(() => PluginPaths.RequireContainedFile("   ", childFile));
            Assert.Throws<InvalidDataException>(() => PluginPaths.RequireContainedFile(tempDir, tempDir));

            string rootPath = Path.GetPathRoot(tempDir)!;
            Assert.Equal(childFile, PluginPaths.RequireContainedFile(rootPath, childFile));
            Assert.Throws<InvalidDataException>(() => PluginPaths.RequireContainedFile(rootPath, rootPath));

            if (OperatingSystem.IsWindows())
            {
                string extDir = @"\\?\" + tempDir;
                string extFile = @"\\?\" + childFile;
                Assert.Equal(childFile, PluginPaths.RequireContainedFile(extDir, extFile));
                PluginPaths.RequireNoReparsePoints(extFile);
            }

            string trimmedNested = Path.TrimEndingDirectorySeparator(nestedDir);
            using (PluginPaths.PushAdditionalReparsePointDetectorForTests(
                p => PluginPaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(p), trimmedNested)))
            {
                Assert.Throws<InvalidDataException>(() => PluginPaths.RequireContainedFile(tempDir, childFile));
                Assert.Throws<InvalidDataException>(() => PluginPaths.RequireNoReparsePoints(childFile));
            }

            // Disposing the AsyncLocal scope cleanly restores normal validation.
            Assert.Equal(childFile, PluginPaths.RequireContainedFile(tempDir, childFile));
            PluginPaths.RequireNoReparsePoints(childFile);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string[] ReadTrackedKeys(InMemoryPluginProjectStorageBackend backend)
    {
        using var doc = JsonDocument.Parse(backend.ExtensionsSnapshot[PluginProjectNamespace.ModernPluginExtensionsName]);
        return doc.RootElement.GetProperty("extensionKeys").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    private sealed class SpyTransactionalBackend(InMemoryPluginProjectStorageBackend inner) : ITransactionalPluginProjectStorageBackend
    {
        public int BatchCount { get; private set; }
        public int SingleWriteCount { get; private set; }
        public int SingleRemoveCount { get; private set; }
        public Exception? FailNextBatch { get; set; }

        public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default) =>
            inner.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken);

        public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
        {
            SingleWriteCount++;
            return inner.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken);
        }

        public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
        {
            SingleRemoveCount++;
            return inner.RemoveOptionalExtensionAsync(fullKey, cancellationToken);
        }

        public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default) =>
            inner.ListOptionalExtensionKeysAsync(cancellationToken);

        public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default) =>
            inner.ReadAdditionalResourceAsync(fullPath, cancellationToken);

        public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            SingleWriteCount++;
            return inner.WriteAdditionalResourceAsync(fullPath, data, cancellationToken);
        }

        public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            SingleRemoveCount++;
            return inner.RemoveAdditionalResourceAsync(fullPath, cancellationToken);
        }

        public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default) =>
            inner.ListAdditionalResourcePathsAsync(cancellationToken);

        public Task ApplyBatchAsync(PluginProjectStorageBatch batch, CancellationToken cancellationToken = default)
        {
            if (FailNextBatch is { } error)
            {
                FailNextBatch = null;
                return Task.FromException(error);
            }
            BatchCount++;
            return inner.ApplyBatchAsync(batch, cancellationToken);
        }
    }

    private sealed class NonTransactionalWrapper(InMemoryPluginProjectStorageBackend inner) : IPluginProjectStorageBackend
    {
        public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default) =>
            inner.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken);
        public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default) =>
            inner.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken);
        public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default) =>
            inner.RemoveOptionalExtensionAsync(fullKey, cancellationToken);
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

    private sealed class FaultInjectingNonTransactionalBackend(InMemoryPluginProjectStorageBackend inner) : IPluginProjectStorageBackend
    {
        public Func<string, Exception?>? FailOnExtensionWrite { get; set; }
        public Func<string, Exception?>? FailOnExtensionRemove { get; set; }
        public Func<string, Exception?>? FailOnResourceWrite { get; set; }
        public Func<string, Exception?>? FailOnResourceRemove { get; set; }

        public void ResetFaults()
        {
            FailOnExtensionWrite = null;
            FailOnExtensionRemove = null;
            FailOnResourceWrite = null;
            FailOnResourceRemove = null;
        }

        public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default) =>
            inner.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken);

        public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
        {
            if (FailOnExtensionWrite?.Invoke(fullKey) is { } ex)
                return Task.FromException(ex);
            return inner.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken);
        }

        public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
        {
            if (FailOnExtensionRemove?.Invoke(fullKey) is { } ex)
                return Task.FromException<bool>(ex);
            return inner.RemoveOptionalExtensionAsync(fullKey, cancellationToken);
        }

        public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default) =>
            inner.ListOptionalExtensionKeysAsync(cancellationToken);

        public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default) =>
            inner.ReadAdditionalResourceAsync(fullPath, cancellationToken);

        public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (FailOnResourceWrite?.Invoke(fullPath) is { } ex)
                return Task.FromException(ex);
            return inner.WriteAdditionalResourceAsync(fullPath, data, cancellationToken);
        }

        public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            if (FailOnResourceRemove?.Invoke(fullPath) is { } ex)
                return Task.FromException<bool>(ex);
            return inner.RemoveAdditionalResourceAsync(fullPath, cancellationToken);
        }

        public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default) =>
            inner.ListAdditionalResourcePathsAsync(cancellationToken);
    }

    private sealed class ResourceBarrierNonTransactionalBackend(InMemoryPluginProjectStorageBackend inner) : IPluginProjectStorageBackend
    {
        private readonly TaskCompletionSource _firstWriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCallCount;

        public Task FirstWriteEntered => _firstWriteEntered.Task;
        public int WriteCallCount => Volatile.Read(ref _writeCallCount);
        public void ReleaseFirstWrite() => _releaseFirstWrite.TrySetResult();

        public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default) =>
            inner.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken);
        public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default) =>
            inner.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken);
        public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default) =>
            inner.RemoveOptionalExtensionAsync(fullKey, cancellationToken);
        public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default) =>
            inner.ListOptionalExtensionKeysAsync(cancellationToken);
        public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default) =>
            inner.ReadAdditionalResourceAsync(fullPath, cancellationToken);

        public async Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref _writeCallCount);
            if (count == 1)
            {
                _firstWriteEntered.TrySetResult();
                await _releaseFirstWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            await inner.WriteAdditionalResourceAsync(fullPath, data, cancellationToken).ConfigureAwait(false);
        }

        public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default) =>
            inner.RemoveAdditionalResourceAsync(fullPath, cancellationToken);
        public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default) =>
            inner.ListAdditionalResourcePathsAsync(cancellationToken);
    }
}
