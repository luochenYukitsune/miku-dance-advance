// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>Loads the optional Classic D3D9 compatibility backend dynamically from classic-host/
/// without a compile-time ProjectReference, rejecting misplaced Classic assemblies in packaged layouts.</summary>
internal static class EditorClassicCompatHost
{
    internal const string HostDirectory = "classic-host";
    internal static readonly string ManagedViewOutputAssemblyFileName = ClassicCompatRuntimeLoader.ManagedAssemblyFileName;
    internal static readonly string ManagedViewOutputDepsFileName =
        Path.ChangeExtension(ClassicCompatRuntimeLoader.ManagedAssemblyFileName, ".deps.json");
    internal static readonly string ManagedRenderingAssemblyFileName =
        ClassicCompatRuntimeLoader.ManagedAssemblyFileName.Replace(".ViewOutput.", ".Rendering.", StringComparison.Ordinal);
    internal static readonly string[] RequiredManagedFiles =
    [
        ManagedViewOutputAssemblyFileName,
        ManagedViewOutputDepsFileName,
        ManagedRenderingAssemblyFileName
    ];

    private static readonly object Gate = new();
    private static IClassicCompatRuntimeFactory? cachedFactory;

    internal static IClassicCompatRuntimeFactory LoadFactory()
    {
        if (cachedFactory is { } existing)
            return existing;
        lock (Gate)
        {
            if (cachedFactory is not null)
                return cachedFactory;
            cachedFactory = LoadFactoryFromApplicationDirectory(AppContext.BaseDirectory, cacheResult: true);
            return cachedFactory;
        }
    }

    internal static IClassicCompatRuntimeFactory LoadFactoryFromApplicationDirectory(
        string applicationDirectory,
        bool cacheResult = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string fullAppDir = Path.GetFullPath(applicationDirectory);
        string? hostDir = ResolveManagedHostDirectory(fullAppDir, allowTestHostBaseFallback: true);
        IClassicCompatRuntimeFactory factory = hostDir is not null
            ? ClassicCompatRuntimeLoader.LoadFromDirectory(hostDir)
            : ClassicCompatRuntimeLoader.LoadFromDirectory(fullAppDir);
        if (cacheResult)
            cachedFactory = factory;
        return factory;
    }

    internal static string? ResolveManagedHostDirectory(string applicationDirectory, bool allowTestHostBaseFallback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        string fullAppDir = Path.GetFullPath(applicationDirectory);
        string classicHostDir = Path.Combine(fullAppDir, HostDirectory);
        string nativeRidDir = Path.Combine(fullAppDir, "runtimes", "win-x64", "native");
        bool isTestHost = IsTestHostDirectory(fullAppDir);

        foreach (string fileName in RequiredManagedFiles)
        {
            string misplacedNative = Path.Combine(nativeRidDir, fileName);
            if (File.Exists(misplacedNative))
                throw new InvalidDataException($"Classic compatibility managed file '{fileName}' must be placed in '{HostDirectory}/', not 'runtimes/win-x64/native/'.");
        }

        int presentInHost = 0;
        string? firstMissingInHost = null;
        foreach (string fileName in RequiredManagedFiles)
        {
            if (File.Exists(Path.Combine(classicHostDir, fileName)))
                presentInHost++;
            else
                firstMissingInHost ??= fileName;
        }

        if (presentInHost == RequiredManagedFiles.Length)
        {
            if (!isTestHost)
            {
                foreach (string fileName in RequiredManagedFiles)
                {
                    if (File.Exists(Path.Combine(fullAppDir, fileName)))
                        throw new InvalidDataException($"Classic compatibility managed file '{fileName}' must be placed only in '{HostDirectory}/', not the application root directory.");
                }
            }
            return classicHostDir;
        }

        if (presentInHost > 0)
        {
            string missingPath = Path.Combine(classicHostDir, firstMissingInHost!);
            throw new FileNotFoundException(
                $"Classic compatibility managed file '{HostDirectory}/{firstMissingInHost}' was not found in '{classicHostDir}'.",
                missingPath);
        }

        if (allowTestHostBaseFallback && isTestHost && File.Exists(Path.Combine(fullAppDir, ManagedViewOutputAssemblyFileName)))
            return null;

        foreach (string fileName in RequiredManagedFiles)
        {
            if (File.Exists(Path.Combine(fullAppDir, fileName)))
                throw new InvalidDataException($"Classic compatibility managed file '{fileName}' must be placed in '{HostDirectory}/', not the application root directory.");
        }

        string defaultMissing = Path.Combine(classicHostDir, ManagedViewOutputAssemblyFileName);
        throw new FileNotFoundException(
            $"Classic compatibility runtime assembly '{ManagedViewOutputAssemblyFileName}' was not found in '{classicHostDir}'.",
            defaultMissing);
    }

    private static bool IsTestHostDirectory(string fullAppDir) =>
        File.Exists(Path.Combine(fullAppDir, "testhost.dll"))
        || File.Exists(Path.Combine(fullAppDir, "Mda.Integration.Tests.dll"));
}
