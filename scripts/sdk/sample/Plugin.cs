// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

namespace CpuSample;

internal static class Example
{
    internal static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        const string id = "mda.hello";
        const string capability = PluginCapabilities.EditorCommands;
        var root = Path.Combine(AppContext.BaseDirectory, "plugins");
        await using var manager = new PluginManager(new(new(0, 1, 21), 3, "zh-CN"),
            [new(capability, typeof(IPluginCommand))]);
        var scan = await manager.RefreshAsync([root], CancellationToken.None);
        if (!scan.Succeeded) throw new InvalidOperationException(scan.Diagnostic);
        var enabled = await manager.EnableAsync(id, CancellationToken.None);
        if (!enabled.Succeeded) throw new InvalidOperationException(enabled.Diagnostic);
        var extension = manager.Extensions.GetExtensions<IPluginCommand>(capability).Single();
        var loadContext = AssemblyLoadContext.GetLoadContext(extension.Value.GetType().Assembly);
        if (loadContext is not { IsCollectible: true })
            throw new InvalidOperationException("Expected private plugin load context.");
        bool unloading = false;
        loadContext.Unloading += _ => unloading = true;
        var context = new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null);
        var result = await extension.Value.ExecuteAsync(context, CancellationToken.None);
        if (extension.RegistrationId != "hello" || result.Message != "MDA 宿主版本：0.1.21\n插件接口版本：3")
            throw new InvalidOperationException("Wrong Hello command or host identity.");
        var disabled = await manager.DisableAsync(id, CancellationToken.None);
        if (!disabled.Succeeded || !unloading || manager.Extensions.GetExtensions<IPluginCommand>(capability).Any())
            throw new InvalidOperationException("Plugin unload or command withdrawal failed.");
        Console.WriteLine("PASS hello-enable-execute-disable");
        await CheckNotesAsync(root);
    }

    private const string Notes = "sample.notes";

    private static async Task CheckNotesAsync(string root)
    {
        var backend = new InMemoryPluginProjectStorageBackend();
        List<string> events = [];
        ScopedPluginProjectStorage? granted = null;
        await using var manager = new PluginManager(new(new(0, 1, 21), 3, "en"),
            [new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)), new(PluginCapabilities.StorageProject)],
            [new(typeof(IPluginProjectStorage), [PluginCapabilities.StorageProject],
                scope => granted = new ScopedPluginProjectStorage(backend, scope.PluginId))],
            entry => events.Add(entry.Message));
        var scan = await manager.RefreshAsync([root]);
        if (!scan.Succeeded || granted != null || events.Count != 0 ||
            manager.Plugins.Single(p => p.Id == Notes).State != PluginState.Disabled)
            throw new InvalidOperationException(scan.Diagnostic ?? "Discovery should not start Notes.");

        foreach (int api in new[] { 1, 2 })
        {
            var declaredId = $"legacy-{api}";
            var rejected = manager.Plugins.Single(p => Path.GetFileName(p.Directory) == declaredId);
            if (rejected.State != PluginState.Incompatible ||
                rejected.Diagnostic?.Contains($"Unsupported plugin apiVersion {api}.") != true ||
                !rejected.Diagnostic.Contains("recompile the plugin for API 3") ||
                (await manager.EnableAsync(declaredId)).Succeeded)
                throw new InvalidOperationException($"Missing API {api} rejection or migration advice.");
        }
        Console.WriteLine("PASS legacy-manifests-rejected");

        var context = SaveAndDisable(manager, backend);
        if (granted is null || !events.SequenceEqual(["start", "stop", "dispose"]) ||
            manager.Plugins.Single(p => p.Id == Notes).State != PluginState.Disabled ||
            manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands).Any())
            throw new InvalidOperationException("Notes lifecycle or command withdrawal failed.");
        Host.Throws<ObjectDisposedException>(() => granted.ReadExtensionJsonAsync("memo").GetAwaiter().GetResult());

        // Only the test forces collection. A normal host releases references and lets the GC run.
        for (int i = 0; i < 12 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.KeepAlive(manager);
        if (context.IsAlive) throw new InvalidOperationException("Notes context is still rooted.");
        Console.WriteLine("PASS notes-storage-release");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SaveAndDisable(PluginManager manager, InMemoryPluginProjectStorageBackend backend)
    {
        var enabled = manager.EnableAsync(Notes).GetAwaiter().GetResult();
        if (!enabled.Succeeded) throw new InvalidOperationException(enabled.Diagnostic);
        var commands = manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands);
        var command = commands.Single(c => c.RegistrationId == "save");
        var reader = commands.Single(c => c.RegistrationId == "read");
        if (commands.Count != 2 || reader.PluginId != Notes)
            throw new InvalidOperationException("Unexpected Notes registrations.");
        var context = AssemblyLoadContext.GetLoadContext(command.Value.GetType().Assembly);
        if (manager.Plugins.Single(p => p.Id == Notes).State != PluginState.Active ||
            command.PluginId != Notes || command.RegistrationId != "save" || context is not { IsCollectible: true })
            throw new InvalidOperationException("Unexpected Notes command or load context.");

        var input = new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null);
        Host.Throws<OperationCanceledException>(() =>
            command.Value.ExecuteAsync(input, new CancellationToken(true)).GetAwaiter().GetResult());
        if (backend.ExtensionsSnapshot.Count != 0 || backend.ResourcesSnapshot.Count != 0)
            throw new InvalidOperationException("Canceled save left project data.");
        var saved = command.Value.ExecuteAsync(input, CancellationToken.None).GetAwaiter().GetResult();
        var result = reader.Value.ExecuteAsync(input, CancellationToken.None).GetAwaiter().GetResult();
        using var payload = JsonDocument.Parse(result.Message);
        var disabled = manager.DisableAsync(Notes).GetAwaiter().GetResult();
        if (!disabled.Succeeded) throw new InvalidOperationException(disabled.Diagnostic);
        var memo = JsonSerializer.Deserialize<JsonElement>(backend.ExtensionsSnapshot["plugin.sample.notes.memo"]);
        if (!JsonElement.DeepEquals(payload.RootElement.GetProperty("memo"), memo) ||
            !payload.RootElement.GetProperty("resource").GetBytesFromBase64().SequenceEqual(new byte[] { 0, 255, 0, 128, 42 }) ||
            saved.Message != "saved" || memo.GetProperty("version").GetInt32() != 7 ||
            memo.GetProperty("text").GetString() != "雪❄" ||
            !backend.ResourcesSnapshot["render-resources/plugins/sample.notes/data/note.bin"]
                .SequenceEqual(new byte[] { 0, 255, 0, 128, 42 }))
            throw new InvalidOperationException("Plugin project payload changed.");
        return new WeakReference(context);
    }
}
