// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

/// <summary>Explicit composition for hosts with separately owned preferences and package caches.
/// The ordinary App constructor retains machine-local preference loading and persistence.</summary>
internal sealed record EditorStartupConfiguration(EditorPreferences Preferences, string PackageCacheDirectory,
    bool PersistPreferences = false)
{
    // Explicit hosts keep their existing engine without a modal prompt. Ordinary App()
    // has no configuration and always asks before constructing the editor or a device.
    internal IEditorRenderEngine RenderEngine { get; init; } = EditorModernRenderEngine.Instance;
    internal bool PromptForRenderEngine { get; init; }
    internal EditorPluginService? Plugins { get; init; }
    internal TimeProvider? Clock { get; init; }
    internal Action<EditorWindow>? PrepareEditorForHost { get; init; }
    internal Func<EditorViewportHost, Action, CancellationToken, Task>? ViewportPresentationAwaiter { get; init; }
    internal Func<IReadOnlyList<EditorRenderEngineChoice>, CancellationToken, Task<string?>>? RenderEngineSelector { get; init; }
    internal string? MetricsOutputPath { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Preferences);
        Preferences.Validate();
        ArgumentException.ThrowIfNullOrWhiteSpace(PackageCacheDirectory);
        if (!Path.IsPathFullyQualified(PackageCacheDirectory))
            throw new ArgumentException("The startup package cache requires an absolute path.", nameof(PackageCacheDirectory));
        _ = Path.GetFullPath(PackageCacheDirectory);
        ArgumentNullException.ThrowIfNull(RenderEngine);
        _ = EditorRenderEngineBinding.Require(RenderEngine, RenderEngine.EmptyBinding);
    }
}
