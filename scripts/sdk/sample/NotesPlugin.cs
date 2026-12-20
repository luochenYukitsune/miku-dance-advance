// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Plugins.Contracts;

namespace Sample.Notes;

// Compiled outside the checkout with only the public contracts package.
public sealed class NotesPlugin : IMdaPlugin, IPluginCommand
{
    private const string MemoKey = "memo";
    private const string NotePath = "data/note.bin";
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
        context.RegisterExtension(PluginCapabilities.EditorCommands, "read", new ReadNote(this));
        log.Write(PluginLogLevel.Info, "start");
        return ValueTask.CompletedTask;
    }

    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = Project;
        await project.WriteResourceAsync(NotePath, new byte[] { 0, 255, 0, 128, 42 },
            cancellationToken: cancellationToken);
        await project.WriteExtensionJsonAsync(MemoKey, """{"version":7,"text":"雪❄"}""",
            cancellationToken: cancellationToken);
        return new PluginCommandResult("saved");
    }

    private IPluginProjectStorage Project => storage ?? throw new InvalidOperationException("Notes is stopped.");

    private sealed class ReadNote(NotesPlugin owner) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("Read note");
        public LocalizedText? Description => null;

        public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = owner.Project;
            var json = await project.ReadExtensionJsonAsync(MemoKey, cancellationToken);
            var resource = await project.ReadResourceAsync(NotePath, cancellationToken);
            // Keep the serializer's metadata cache free of types from the collectible plugin.
            var payload = new JsonObject
            {
                ["memo"] = json is null ? null : JsonNode.Parse(json),
                ["resource"] = resource is null ? null : Convert.ToBase64String(resource)
            };
            return new PluginCommandResult(payload.ToJsonString());
        }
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
