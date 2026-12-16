// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginSettingsStoreTests
{
    private sealed record SampleConfig(string Theme, int Steps, double Scale);

    [Fact(Timeout = 15_000)]
    public async Task Atomic_round_trip_writes_clean_json_without_leftover_temp_files()
    {
        var dir = CreateTempDir();
        var store = new PluginSettingsStore(dir);
        var scoped = store.CreateScopedStorage("sample.plugin");

        Assert.Null(await scoped.ReadRawJsonAsync(TestContext.Current.CancellationToken));

        var config = new SampleConfig("dark", 42, 1.25);
        await scoped.WriteAsync(config, TestContext.Current.CancellationToken);

        var loaded = await scoped.ReadAsync<SampleConfig>(TestContext.Current.CancellationToken);
        Assert.Equal(config, loaded);

        var expectedFile = Path.Combine(dir, "sample.plugin.json");
        Assert.True(File.Exists(expectedFile));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));

        await scoped.DeleteAsync(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(expectedFile));
        Assert.Null(await scoped.ReadAsync<SampleConfig>(TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 15_000)]
    public async Task Oversized_write_fails_atomically_and_preserves_prior_settings()
    {
        var dir = CreateTempDir();
        var store = new PluginSettingsStore(dir, maxSettingsBytes: 1024);

        await store.WriteRawJsonAsync("my.plugin", "{\"initial\":1}", TestContext.Current.CancellationToken);
        var oversized = "{\"payload\":\"" + new string('a', 2000) + "\"}";

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteRawJsonAsync("my.plugin", oversized, TestContext.Current.CancellationToken));

        var current = await store.ReadRawJsonAsync("my.plugin", TestContext.Current.CancellationToken);
        Assert.Equal("{\"initial\":1}", current);
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
    }

    [Fact(Timeout = 15_000)]
    public async Task Oversized_or_corrupt_file_on_disk_throws_InvalidDataException()
    {
        var dir = CreateTempDir();
        var store = new PluginSettingsStore(dir, maxSettingsBytes: 256);

        var oversizedPath = Path.Combine(dir, "too.big.json");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(oversizedPath, "{\"x\":\"" + new string('z', 400) + "\"}", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.ReadRawJsonAsync("too.big", TestContext.Current.CancellationToken));

        var corruptPath = Path.Combine(dir, "corrupt.json");
        await File.WriteAllTextAsync(corruptPath, "{ not valid json", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.ReadRawJsonAsync("corrupt", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.ReadAsync<SampleConfig>("corrupt", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("nested/plugin")]
    [InlineData("UpperCase")]
    [InlineData("")]
    public async Task Invalid_or_traversal_plugin_ids_are_rejected(string badPluginId)
    {
        var dir = CreateTempDir();
        var store = new PluginSettingsStore(dir);

        Assert.Throws<InvalidDataException>(() => store.CreateScopedStorage(badPluginId));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteRawJsonAsync(badPluginId, "{}", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.ReadRawJsonAsync(badPluginId, TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 15_000)]
    public async Task Concurrent_reads_and_writes_on_same_plugin_stay_consistent()
    {
        var dir = CreateTempDir();
        var store = new PluginSettingsStore(dir);

        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            await store.WriteAsync("concurrent.plugin", new SampleConfig($"t{i}", i, i * 0.5),
                TestContext.Current.CancellationToken);
            var read = await store.ReadAsync<SampleConfig>("concurrent.plugin",
                TestContext.Current.CancellationToken);
            Assert.NotNull(read);
        }, TestContext.Current.CancellationToken));

        await Task.WhenAll(tasks);
        var finalRaw = await store.ReadRawJsonAsync("concurrent.plugin", TestContext.Current.CancellationToken);
        Assert.NotNull(finalRaw);
        using var parsed = JsonDocument.Parse(finalRaw);
        Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind);
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp"));
    }

    [Fact(Timeout = 15_000)]
    public async Task Disposed_scoped_storage_throws_ObjectDisposedException()
    {
        var dir = CreateTempDir();
        var store = new PluginSettingsStore(dir);
        var scoped = store.CreateScopedStorage("disposable.plugin");
        ((IDisposable)scoped).Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => scoped.ReadRawJsonAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => scoped.WriteRawJsonAsync("{}", TestContext.Current.CancellationToken));
    }

    private static string CreateTempDir([CallerMemberName] string testName = "") =>
        Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", $"{testName}-{Guid.NewGuid():N}");
}
