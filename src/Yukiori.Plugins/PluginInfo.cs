// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>A capability that the host accepts, either via an extension contract or a scoped host service.</summary>
public sealed record PluginCapability(string Id, Type? ContractType = null);

public enum PluginState
{
    Discovered,
    Disabled,
    Active,
    Failed,
    Incompatible
}

/// <summary>A snapshot containing no plugin instances or reflection objects.</summary>
public sealed record PluginInfo(
    string Id,
    string Name,
    Version Version,
    string Directory,
    PluginState State,
    string? Diagnostic = null,
    IReadOnlyList<string>? Capabilities = null,
    string? Description = null,
    string? Author = null,
    IReadOnlyList<string>? ProvidedStyles = null,
    IReadOnlyDictionary<string, string>? LocalizedNames = null,
    IReadOnlyDictionary<string, string>? LocalizedDescriptions = null)
{
    public PluginPackage? Package { get; init; }
    public bool RequiresStyleMigration => State == PluginState.Incompatible &&
        Diagnostic?.EndsWith(PluginPackage.StyleMigration, StringComparison.Ordinal) == true;

    public string GetDisplayName(string? language) =>
        new LocalizedText(Name, LocalizedNames).Resolve(language);

    public string? GetDescription(string? language)
    {
        if (LocalizedDescriptions is { Count: > 0 })
        {
            var resolved = new LocalizedText(Description ?? string.Empty, LocalizedDescriptions).Resolve(language);
            if (Description is null && resolved.Length == 0)
                return null;
            return resolved;
        }
        return Description;
    }
}

public sealed record PluginOperationResult(bool Succeeded, string? Diagnostic = null);
