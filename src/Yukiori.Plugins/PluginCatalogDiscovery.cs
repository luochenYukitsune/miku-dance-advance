// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

internal abstract class PluginCatalogEntry(string directory, PluginManifest? manifest)
{
    internal string Directory { get; } = directory;
    internal PluginManifest? Manifest { get; } = manifest;
    internal IReadOnlyList<string>? Capabilities { get; } = manifest is null
        ? null
        : Array.AsReadOnly(manifest.Capabilities.ToArray());
    internal string Id => Manifest?.Id ?? "invalid:" + Directory;
    internal string Name => Manifest?.Name ?? Path.GetFileName(Directory);
    internal Version Version => Manifest?.Version ?? new Version(0, 0);
    internal PluginState State { get; set; } = PluginState.Disabled;
    internal string? Diagnostic { get; set; }
    internal abstract bool HasActiveRuntime { get; }

    internal void Reject(string diagnostic)
    {
        State = PluginState.Incompatible;
        Diagnostic = diagnostic;
    }

    internal PluginInfo ToPluginInfo() => new(
        Id,
        Name,
        Version,
        Directory,
        State,
        Diagnostic,
        Capabilities,
        Manifest?.Description,
        Manifest?.Author,
        Manifest?.ProvidedStyles,
        Manifest?.LocalizedNames,
        Manifest?.LocalizedDescriptions)
    {
        Package = Manifest?.Package
    };
}

internal readonly record struct PluginCatalogRefreshOutcome<TEntry>(
    bool Succeeded,
    string? Diagnostic,
    List<TEntry>? Entries,
    Dictionary<string, TEntry>? ById)
    where TEntry : PluginCatalogEntry
{
    internal static PluginCatalogRefreshOutcome<TEntry> Fail(string diagnostic) =>
        new(false, diagnostic, null, null);

    internal static PluginCatalogRefreshOutcome<TEntry> Ok(
        List<TEntry> entries,
        Dictionary<string, TEntry> byId) =>
        new(true, null, entries, byId);
}

internal static class PluginCatalogDiscovery
{
    internal const int MaximumPlugins = 1024;

    internal static IReadOnlyList<PluginInfo> CreateSnapshot<TEntry>(IReadOnlyList<TEntry> entries)
        where TEntry : PluginCatalogEntry =>
        Array.AsReadOnly(entries.Select(static e => e.ToPluginInfo()).ToArray());

    internal static async Task<PluginCatalogRefreshOutcome<TEntry>> DiscoverAndValidateAsync<TEntry>(
        IEnumerable<string> roots,
        bool preserveActive,
        IReadOnlyList<TEntry> activeEntries,
        Func<string, PluginManifest?, TEntry> createEntry,
        Action<TEntry> validateCompatibility,
        CancellationToken cancellationToken)
        where TEntry : PluginCatalogEntry
    {
        if (!preserveActive && activeEntries.Count != 0)
            return PluginCatalogRefreshOutcome<TEntry>.Fail("Disable all active plugins before refreshing the plugin list.");

        ArgumentNullException.ThrowIfNull(roots);
        var discovered = new List<TEntry>();
        var seenDirectories = new HashSet<string>(PluginPaths.Comparer);

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] directories;
            try
            {
                string fullRoot = Path.GetFullPath(root);
                if (!Directory.Exists(fullRoot) && !File.Exists(fullRoot))
                    continue;
                directories = Directory.GetDirectories(fullRoot, "*", SearchOption.TopDirectoryOnly);
                Array.Sort(directories, PluginPaths.Comparer);
            }
            catch (Exception exception)
            {
                discovered.Add(CreateInvalidEntry(createEntry, root ?? string.Empty, PluginRuntimeActivator.Describe(exception)));
                continue;
            }

            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seenDirectories.Add(directory))
                    continue;
                if (discovered.Count >= MaximumPlugins)
                    return PluginCatalogRefreshOutcome<TEntry>.Fail($"Plugin discovery exceeds the limit of {MaximumPlugins} directories.");

                try
                {
                    var manifest = await PluginManifest.ReadAsync(directory, cancellationToken).ConfigureAwait(false);
                    discovered.Add(createEntry(directory, manifest));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    discovered.Add(CreateInvalidEntry(createEntry, directory, PluginRuntimeActivator.Describe(exception)));
                }
            }
        }

        if (preserveActive && activeEntries.Count != 0)
        {
            var byDirectory = discovered.Where(e => e.Manifest is not null)
                .ToDictionary(e => e.Directory, PluginPaths.Comparer);
            foreach (var active in activeEntries)
            {
                if (!byDirectory.TryGetValue(active.Directory, out var candidate)
                    || candidate.Manifest is null
                    || active.Manifest!.Package.Digest != candidate.Manifest.Package.Digest)
                {
                    return PluginCatalogRefreshOutcome<TEntry>.Fail(
                        $"Active plugin '{active.Id}' is missing or its manifest changed. Disable it before refreshing.");
                }
            }

            // Reuse the actual entries so their active runtimes/sessions and registrations
            // remain owned by the original activation order throughout the refresh.
            var activeByDirectory = activeEntries.ToDictionary(e => e.Directory, PluginPaths.Comparer);
            for (var index = 0; index < discovered.Count; index++)
            {
                if (activeByDirectory.TryGetValue(discovered[index].Directory, out var active))
                    discovered[index] = active;
            }
        }

        var byId = new Dictionary<string, TEntry>(StringComparer.Ordinal);
        foreach (var group in discovered.Where(e => e.Manifest is not null).GroupBy(e => e.Manifest!.Id, StringComparer.Ordinal))
        {
            var matches = group.ToArray();
            if (matches.Length > 1)
            {
                if (matches.Any(e => e.HasActiveRuntime))
                {
                    return PluginCatalogRefreshOutcome<TEntry>.Fail(
                        $"Duplicate plugin id '{group.Key}' conflicts with an active plugin. Disable it before refreshing.");
                }

                foreach (var duplicate in matches)
                    duplicate.Reject($"Duplicate plugin id '{group.Key}'.");
                continue;
            }

            var entry = matches[0];
            byId.Add(group.Key, entry);
            if (!entry.HasActiveRuntime)
                validateCompatibility(entry);
        }

        // Active entries are frozen and may not be marked incompatible during staging.
        // Validate their full dependency closure before mutating any new entry's state.
        var validated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var active in activeEntries)
        {
            var diagnostic = PluginDependencyValidator.ValidateGraph(
                active,
                byId,
                new HashSet<string>(StringComparer.Ordinal),
                plan: null,
                completed: validated);
            if (diagnostic is not null)
                return PluginCatalogRefreshOutcome<TEntry>.Fail(diagnostic);
        }

        foreach (var entry in discovered.Where(e => e.Manifest is not null && !e.HasActiveRuntime && e.State != PluginState.Incompatible))
        {
            var diagnostic = PluginDependencyValidator.ValidateGraph(
                entry,
                byId,
                new HashSet<string>(StringComparer.Ordinal),
                plan: null,
                completed: validated);
            if (diagnostic is not null)
                entry.Reject(diagnostic);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return PluginCatalogRefreshOutcome<TEntry>.Ok(discovered, byId);
    }

    private static TEntry CreateInvalidEntry<TEntry>(
        Func<string, PluginManifest?, TEntry> createEntry,
        string directory,
        string diagnostic)
        where TEntry : PluginCatalogEntry
    {
        var entry = createEntry(directory, null);
        entry.Reject(diagnostic);
        return entry;
    }
}
