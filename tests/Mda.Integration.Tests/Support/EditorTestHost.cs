// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mda.App;

namespace Mda.Testing;

internal static class EditorTestHost
{
    // Runs in discovery and in each xUnit worker, before any test can construct editor services.
    [ModuleInitializer]
    internal static void Initialize()
    {
        var assembly = typeof(EditorTestHost).Assembly;
        // A self-hosted plugin is a copy of this module in a private load context.
        // Use the already bound host. The plugin must not resolve the editor as a private dependency.
        if (AssemblyLoadContext.GetLoadContext(assembly)?.IsCollectible == true)
        {
            var host = AssemblyLoadContext.Default.Assemblies.SingleOrDefault(candidate =>
                candidate.ManifestModule.ModuleVersionId == assembly.ManifestModule.ModuleVersionId)
                ?? throw new InvalidOperationException("No matching editor test host is loaded.");
            RuntimeHelpers.RunModuleConstructor(host.ManifestModule.ModuleHandle);
            return;
        }

        BindWorker();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BindWorker()
    {
        var assembly = typeof(EditorTestHost).Assembly;
        string cache = ValidateCache(Environment.GetEnvironmentVariable("ModernCacheRoot"),
            Environment.GetEnvironmentVariable("MDA_WORKSPACE"), assembly.Location, assembly.GetName().Name!);
        string directory = Path.Combine(cache, "editor-tests", $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        EditorUserDataPaths.InitializeTestHost(directory);
        if (EditorUserDataPaths.Current.RootDirectory != directory)
            throw new InvalidOperationException("The editor test data root was not installed.");

        // Do not let the renderer fall back to Windows known folders in a test worker.
        Environment.SetEnvironmentVariable("MMD_DXC_CACHE", Path.Combine(directory, "Dxc"));
    }

    internal static string ValidateCache(string? cacheRoot, string? workspace, string location, string assemblyName)
    {
        string cache = AbsoluteDirectory(cacheRoot, "ModernCacheRoot");
        if (workspace is not null)
            RequireChild(Path.Combine(AbsoluteDirectory(workspace, "MDA_WORKSPACE"), ".dev-cache"), cache);

        // Bind to the actual loaded binary, not just an inherited environment variable.
        if (!Path.IsPathFullyQualified(location))
            throw new InvalidOperationException("Cannot determine the editor test assembly location.");
        RequireChild(Path.Combine(cache, "bin", assemblyName), location);
        EditorUserDataPaths.EnsureNoReparse(location);
        return cache;
    }

    internal static void RequireWorkerDirectory(string? cacheRoot, string workerRoot)
    {
        string cache = AbsoluteDirectory(cacheRoot, "ModernCacheRoot");
        RequireChild(Path.Combine(cache, "editor-tests"), AbsoluteDirectory(workerRoot, nameof(workerRoot)));
    }

    private static string AbsoluteDirectory(string? path, string name)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException($"Editor tests require a local absolute {name}.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(full) is null)
            throw new InvalidOperationException($"Refusing a volume root for {name}.");
        return full;
    }

    private static void RequireChild(string parent, string path)
    {
        string relative = Path.GetRelativePath(parent, path);
        if (relative is "." or ".." || Path.IsPathRooted(relative) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"Editor tests require a descendant of {parent}.");
    }
}
