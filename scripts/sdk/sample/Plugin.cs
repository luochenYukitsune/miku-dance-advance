// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.Loader;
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
    }
}
