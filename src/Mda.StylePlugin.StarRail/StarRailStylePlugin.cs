// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Mda.StylePlugin.StarRail;

/// <summary>MDA rendering style plugin entry point providing the Honkai: Star Rail style family.</summary>
public sealed class StarRailStylePlugin : IMdaPlugin, IRenderingStyleProvider
{
    private static readonly IReadOnlyList<IRenderingStyleDefinition> Styles =
        [StarRailStyleDefinition.Instance];

    private bool _running;

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_running)
            throw new InvalidOperationException("The Star Rail rendering style plugin is already running.");

        context.RegisterExtension(PluginCapabilities.RenderingStyles, StarRailStyleDefinition.CanonicalStyleId, this);
        _running = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        _running = false;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _running = false;
        return ValueTask.CompletedTask;
    }

    public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => Styles;
}
