// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Mda.CustomStylePlugin;

/// <summary>
/// Example third-party plugin entry point registering a custom stylized rendering pipeline.
/// </summary>
public sealed class CustomInkCelPlugin : IMdaPlugin
{
    private StyleProvider? _provider;

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_provider is not null)
            throw new InvalidOperationException("The plugin is already running.");

        var provider = new StyleProvider();
        context.RegisterExtension(PluginCapabilities.RenderingStyles, CustomInkCelStyleDefinition.CanonicalStyleId, provider);
        _provider = provider;
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        _provider = null;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _provider = null;
        return ValueTask.CompletedTask;
    }

    private sealed class StyleProvider : IRenderingStyleProvider
    {
        private static readonly IReadOnlyList<IRenderingStyleDefinition> Styles =
            [new CustomInkCelStyleDefinition()];

        public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => Styles;
    }
}
