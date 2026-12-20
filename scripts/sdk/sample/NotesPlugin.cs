// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Sample.Notes;

// Compiled outside the checkout with only the public contracts package.
public sealed class NotesPlugin : IMdaPlugin, IPluginCommand
{
    private IPluginLog? log;
    private IPluginProjectStorage? storage;

    public LocalizedText Title { get; } = LocalizedText.From("Save note");
    public LocalizedText? Description => null;

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        log = context.Log;
        storage = context.Services.GetService<IPluginProjectStorage>();
        context.RegisterExtension(PluginCapabilities.EditorCommands, "save", this);
        log.Write(PluginLogLevel.Info, "start");
        return ValueTask.CompletedTask;
    }

    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = storage ?? throw new InvalidOperationException("Notes is stopped.");
        await project.WriteResourceAsync("data/note.bin", new byte[] { 0, 255, 0, 128, 42 },
            cancellationToken: cancellationToken);
        await project.WriteExtensionJsonAsync("memo", """{"version":7,"text":"雪❄"}""",
            cancellationToken: cancellationToken);
        return new PluginCommandResult("saved");
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        storage = null;
        log?.Write(PluginLogLevel.Info, "stop");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        storage = null;
        log?.Write(PluginLogLevel.Info, "dispose");
        log = null;
        return ValueTask.CompletedTask;
    }
}
