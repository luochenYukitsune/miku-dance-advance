// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

internal static class PluginDependencyValidator
{
    internal static string? CheckHostCompatibility(
        PluginManifest manifest,
        PluginHostInfo host,
        Func<string, bool> isCapabilitySupported,
        Func<string, string> unsupportedCapabilityDiagnostic)
    {
        if (manifest.ApiVersion != host.ApiVersion)
            return $"Plugin API version {manifest.ApiVersion} is incompatible with host API version {host.ApiVersion}.";

        if (host.ApplicationVersion < manifest.MinimumHostVersion)
            return $"Plugin requires host version {manifest.MinimumHostVersion} or newer.";

        var unsupported = manifest.Capabilities.FirstOrDefault(id => !isCapabilitySupported(id));
        if (unsupported is not null)
            return unsupportedCapabilityDiagnostic(unsupported);

        return null;
    }

    internal static void ValidateHostCompatibility(
        PluginCatalogEntry entry,
        PluginHostInfo host,
        Func<string, bool> isCapabilitySupported,
        Func<string, string> unsupportedCapabilityDiagnostic)
    {
        var diagnostic = CheckHostCompatibility(
            entry.Manifest!,
            host,
            isCapabilitySupported,
            unsupportedCapabilityDiagnostic);
        if (diagnostic is not null)
            entry.Reject(diagnostic);
    }

    internal static string? ValidateGraph<TEntry>(
        TEntry entry,
        IReadOnlyDictionary<string, TEntry> byId,
        HashSet<string> visiting,
        List<TEntry>? plan,
        HashSet<string>? completed = null)
        where TEntry : PluginCatalogEntry
    {
        completed ??= new HashSet<string>(StringComparer.Ordinal);
        if (entry.State == PluginState.Incompatible)
            return PluginRuntimeActivator.Limit($"Plugin '{entry.Id}' is incompatible: {entry.Diagnostic}");

        var manifest = entry.Manifest!;
        if (completed.Contains(manifest.Id))
            return null;
        if (!visiting.Add(manifest.Id))
            return $"Plugin dependency cycle detected at '{manifest.Id}'.";

        foreach (var dependency in manifest.Dependencies)
        {
            if (!byId.TryGetValue(dependency.Id, out var required))
                return $"Plugin '{manifest.Id}' requires missing or ambiguous dependency '{dependency.Id}'.";

            var version = required.Manifest!.Version;
            if (version < dependency.MinimumVersion || (dependency.MaximumVersion is not null && version > dependency.MaximumVersion))
                return $"Dependency '{dependency.Id}' version {version} is outside the range required by '{manifest.Id}'.";

            var diagnostic = ValidateGraph(required, byId, visiting, plan, completed);
            if (diagnostic is not null)
                return diagnostic;
        }

        visiting.Remove(manifest.Id);
        completed.Add(manifest.Id);
        plan?.Add(entry);
        return null;
    }

    internal static string? ValidateActivationPlan<TEntry>(
        IReadOnlyList<TEntry> plan,
        Func<PluginInfo, bool> approved,
        CancellationToken cancellationToken)
        where TEntry : PluginCatalogEntry
    {
        // Validate the entire plan before starting even its first dependency.
        foreach (var entry in plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!approved(entry.ToPluginInfo()))
                return $"Plugin '{entry.Id}' needs explicit approval for this package.";
            entry.Manifest!.Package.Verify(entry.Directory, cancellationToken);
        }

        return null;
    }

    internal static string[] FindActiveDependents<TEntry>(
        IEnumerable<TEntry> activeEntries,
        string pluginId)
        where TEntry : PluginCatalogEntry =>
        activeEntries
            .Where(e => e.Manifest is not null
                && !string.Equals(e.Manifest.Id, pluginId, StringComparison.Ordinal)
                && e.Manifest.Dependencies.Any(d => d.Id == pluginId))
            .Select(e => e.Manifest!.Id)
            .ToArray();
}
