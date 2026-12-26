// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Text.Json;
using Mda.App;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class NotesProjectRoundTripTests
{
    // Take the service actually injected into the authorized sample. No alternate service registry.
    private static IPluginProjectStorage ProjectStore(EditorPluginService service)
    {
        var command = service.Commands.Single(c => c.PluginId == Id && c.RegistrationId == "save").Value;
        var field = command.GetType().GetField("storage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return Assert.IsAssignableFrom<IPluginProjectStorage>(field.GetValue(command));
    }

    private static SemaphoreSlim ManifestGate(IPluginProjectStorage storage)
    {
        var field = typeof(ScopedPluginProjectStorage).GetField("_manifestGate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var scope = Assert.IsType<EditorPluginService.HostProjectStorage>(storage).Capture();
        return Assert.IsType<SemaphoreSlim>(field.GetValue(scope));
    }

    [Theory]
    [InlineData(".pma")]
    [InlineData(".pmc")]
    public async Task PendingStorageCannotFollowWorkspaceOrDocument(string extension)
        => await AssertReleasedAsync(await ExerciseStorageSwitchesAsync(extension));

    private async Task<WeakReference> ExerciseStorageSwitchesAsync(string extension)
    {
        string input = CreateProject(root, extension, Token);
        using var a = Workspace(root, extension);
        using var b = Workspace(root, extension);
        a.Open(input, Token);
        b.Open(input, Token);
        Install(root);
        await using var service = Host(root, a);
        var context = await EnableAsync(service, Token);
        var store = ProjectStore(service);
        await SeedAsync(store, a, "11", 11);
        service.AttachWorkspace(b);
        await SeedAsync(store, b, "22", 22);
        service.AttachWorkspace(a);
        await AssertRejectedAsync(store, a, b, () => service.AttachWorkspace(b));
        await AssertVisibleAsync(store, "22", 22);

        service.AttachWorkspace(a);
        await AssertRejectedAsync(store, a, b, () =>
        {
            service.AttachWorkspace(b);
            service.AttachWorkspace(a);
        });
        await AssertVisibleAsync(store, "11", 11);

        string saved = Path.Combine(root, "other" + extension);
        b.Save(saved, Token);
        var oldId = a.DocumentId;
        var lateNotification = a.PluginStorageBackend.OnMutated!;
        await AssertRejectedAsync(store, a, b, () => a.Open(saved, Token));
        Assert.NotEqual(oldId, a.DocumentId);
        var newVersion = a.EditVersion;
        lateNotification();
        Assert.Equal(newVersion, a.EditVersion);
        Assert.False(a.IsDirty);
        await AssertVisibleAsync(store, "22", 22);

        await store.WriteResourceAsync("fresh", new byte[] { 33 }, cancellationToken: Token);
        var copy = Path.Combine(root, "copy" + extension);
        a.Save(copy, Token);
        a.Open(copy, Token);
        await AssertVisibleAsync(store, "22", 22, hasFresh: true);
        Assert.Equal(new byte[] { 33 }, await store.ReadResourceAsync("fresh", Token));
        b.Open(saved, Token);
        service.AttachWorkspace(b);
        Assert.Null(await store.ReadResourceAsync("fresh", Token));
        await AssertVisibleAsync(store, "22", 22);
        await AssertRejectedAsync(store, b, a, () => service.DetachWorkspace(b));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadExtensionJsonAsync("memo", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteResourceAsync("detached", new byte[] { 99 }, cancellationToken: Token));

        service.AttachWorkspace(b);
        await AssertRejectedAsync(store, b, a, b.New);
        Assert.Empty(await store.ListResourcePathsAsync(Token));
        Assert.Empty(await store.ListExtensionKeysAsync(Token));
        b.Open(saved, Token);
        await AssertVisibleAsync(store, "22", 22);
        await AssertCancellationAsync(store, b);
        await AssertQueuedWritesAsync(store, b);
        await AssertNoPartialWriteAsync(store, b);
        await DisableAsync(service, Token);
        return context;
    }

    private static async Task AssertQueuedWritesAsync(IPluginProjectStorage store, EditorProjectWorkspace workspace)
    {
        var version = workspace.EditVersion;
        var gate = ManifestGate(store);
        Assert.True(gate.Wait(0, Token));
        Task first, second;
        try
        {
            first = store.WriteExtensionJsonAsync("left", "11", isModernExclusive: true, cancellationToken: Token);
            second = store.WriteExtensionJsonAsync("right", "22", isModernExclusive: true, cancellationToken: Token);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally { gate.Release(); }
        await Task.WhenAll(first, second);
        Assert.Equal(version + 2, workspace.EditVersion);
        Assert.Equal("11", await store.ReadExtensionJsonAsync("left", Token));
        Assert.Equal("22", await store.ReadExtensionJsonAsync("right", Token));
        var manifest = await workspace.PluginStorageBackend.ReadOptionalExtensionJsonAsync(
            PluginProjectNamespace.ModernPluginExtensionsName, Token);
        using var json = JsonDocument.Parse(manifest!);
        Assert.Equal(["plugin.sample.notes.left", "plugin.sample.notes.right"],
            json.RootElement.GetProperty("extensionKeys").EnumerateArray().Select(item => item.GetString()));
    }

    private static async Task AssertNoPartialWriteAsync(IPluginProjectStorage store, EditorProjectWorkspace workspace)
    {
        const string manifest = PluginProjectNamespace.ModernPluginExtensionsName;
        await workspace.PluginStorageBackend.WriteOptionalExtensionJsonAsync(manifest, "[]", Token);
        var before = await InventoryAsync(workspace);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteExtensionJsonAsync("memo", "42", isModernExclusive: true, cancellationToken: Token));
        Assert.Equal(before, await InventoryAsync(workspace));
    }

    private static async Task AssertCancellationAsync(IPluginProjectStorage store, EditorProjectWorkspace workspace)
    {
        var before = await InventoryAsync(workspace);
        var gate = ManifestGate(store);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Assert.True(gate.Wait(0, Token));
        try
        {
            var pending = store.RemoveResourceAsync("data/note.bin", cancel.Token);
            Assert.False(pending.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally { gate.Release(); }
        Assert.Equal(before, await InventoryAsync(workspace));
        Assert.True(await store.RemoveResourceAsync("data/note.bin", Token));
        Assert.True(await store.RemoveExtensionAsync("memo", Token));
        Assert.Empty(await store.ListResourcePathsAsync(Token));
        Assert.Empty(await store.ListExtensionKeysAsync(Token));
    }

    private static async Task SeedAsync(IPluginProjectStorage store, EditorProjectWorkspace owner, string value, byte data)
    {
        await store.WriteExtensionJsonAsync("memo", value, cancellationToken: Token);
        await store.WriteResourceAsync("data/note.bin", new byte[] { data }, cancellationToken: Token);
        await owner.PluginStorageBackend.WriteOptionalExtensionJsonAsync("plugin.other.keep", value, Token);
        await owner.PluginStorageBackend.WriteAdditionalResourceAsync("render-resources/plugins/other/keep", new byte[] { data, 255 }, Token);
    }

    private static async Task AssertVisibleAsync(IPluginProjectStorage store, string value, byte data, bool hasFresh = false)
    {
        Assert.Equal(value, await store.ReadExtensionJsonAsync("memo", Token));
        Assert.Equal(new byte[] { data }, await store.ReadResourceAsync("data/note.bin", Token));
        Assert.Equal(["memo"], await store.ListExtensionKeysAsync(Token));
        string[] expected = hasFresh ? ["data/note.bin", "fresh"] : ["data/note.bin"];
        Assert.Equal(expected, await store.ListResourcePathsAsync(Token));
    }

    private static async Task<string[]> InventoryAsync(EditorProjectWorkspace workspace)
    {
        var data = workspace.PluginStorageBackend;
        var result = new List<string> { $"{workspace.DocumentId}:{workspace.EditVersion}:{workspace.IsDirty}" };
        foreach (string key in await data.ListOptionalExtensionKeysAsync(Token))
            result.Add(key + "=" + await data.ReadOptionalExtensionJsonAsync(key, Token));
        foreach (string path in await data.ListAdditionalResourcePathsAsync(Token))
            result.Add(path + "=" + Convert.ToHexString((await data.ReadAdditionalResourceAsync(path, Token))!));
        return result.ToArray();
    }

    private static async Task AssertRejectedAsync(IPluginProjectStorage store, EditorProjectWorkspace a,
        EditorProjectWorkspace b, Action change)
    {
        var captured = Assert.IsType<EditorPluginService.HostProjectStorage>(store).Capture();
        var gate = ManifestGate(store);
        Assert.True(gate.Wait(0, Token));
        Task[] pending;
        string[] left, right;
        try
        {
            pending =
            [
                store.WriteResourceAsync("pending", new byte[] { 38 }, cancellationToken: Token),
                store.WriteExtensionJsonAsync("pending", "38", isModernExclusive: true, cancellationToken: Token),
                store.RemoveExtensionAsync("memo", Token),
                store.RemoveResourceAsync("data/note.bin", Token)
            ];
            Assert.All(pending, task => Assert.False(task.IsCompleted));
            change();
            left = await InventoryAsync(a);
            right = await InventoryAsync(b);
        }
        finally { gate.Release(); }

        var errors = await Task.WhenAll(pending.Select(task => Record.ExceptionAsync(() => task).AsTask()));
        // Reads can complete synchronously. Exercise the captured scope at the same switch boundary.
        await Assert.ThrowsAsync<InvalidOperationException>(() => captured.ReadExtensionJsonAsync("memo", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => captured.ReadResourceAsync("data/note.bin", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => captured.ListExtensionKeysAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => captured.ListResourcePathsAsync(Token));
        Assert.Equal(left, await InventoryAsync(a));
        Assert.Equal(right, await InventoryAsync(b));
        Assert.All(errors, error => Assert.IsAssignableFrom<InvalidOperationException>(error));
    }
}
