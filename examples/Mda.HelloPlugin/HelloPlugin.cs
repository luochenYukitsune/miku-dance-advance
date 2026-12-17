// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Mda.HelloPlugin;

/// <summary>A minimal plugin that uses only the neutral host contracts.</summary>
public sealed class HelloPlugin : IMdaPlugin
{
    private HostInfoCommand? _command;

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_command is not null)
            throw new InvalidOperationException("The plugin is already running.");

        // Registration is owned by the host. Only immutable startup information is retained.
        var command = new HostInfoCommand(context.Host);
        context.RegisterExtension("editor.commands", "hello", command);
        _command = command;
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        // The host withdraws registrations; release the plugin's own reference as well.
        _command = null;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _command = null;
        return ValueTask.CompletedTask;
    }

    private sealed record HostInfoCommand(PluginHostInfo Host) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From(
            "插件信息",
            zhCn: "插件信息",
            en: "Plugin Info",
            ja: "プラグイン情報");

        public LocalizedText? Description { get; } = LocalizedText.From(
            "查看此插件使用的宿主版本与接口版本。",
            zhCn: "查看此插件使用的宿主版本与接口版本。",
            en: "View the host and plugin API version used by this plugin.",
            ja: "このプラグインが使用するホストとAPIバージョンを表示します。");

        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PluginCommandResult(
                $"MDA 宿主版本：{Host.ApplicationVersion}\n插件接口版本：{Host.ApiVersion}"));
        }
    }
}
