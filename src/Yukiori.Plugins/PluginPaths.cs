// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;

// Expose the AsyncLocal reparse-point test seam to Mda.Integration.Tests without altering project files.
[assembly: InternalsVisibleTo("Mda.Integration.Tests")]

namespace Yukiori.Plugins;

public static class PluginPaths
{
    private static readonly AsyncLocal<Func<string, bool>?> AdditionalReparsePointDetector = new();

    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison Comparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Additive-only test seam that marks additional existing paths as reparse points within the current
    /// async flow without ever suppressing real OS <see cref="FileAttributes.ReparsePoint"/> detection.
    /// </summary>
    internal static IDisposable PushAdditionalReparsePointDetectorForTests(Func<string, bool> detector)
    {
        ArgumentNullException.ThrowIfNull(detector);
        var previous = AdditionalReparsePointDetector.Value;
        AdditionalReparsePointDetector.Value = previous is null
            ? detector
            : path => previous(path) || detector(path);
        return new ReparsePointDetectorScope(previous);
    }

    public static string RequireContainedFile(string directory, string file)
    {
        var root = Path.TrimEndingDirectorySeparator(NormalizeFullPath(directory, nameof(directory)));
        var path = NormalizeFullPath(file, nameof(file));
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (path.Length <= rootPrefix.Length || !path.StartsWith(rootPrefix, Comparison))
            throw new InvalidDataException("A plugin file path escapes its plugin directory.");
        // Reparse points are rejected on every existing component beneath the plugin root.
        // This is a loader containment rule, not a security boundary against plugin code.
        RequireNoReparsePoint(root);
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (component.Length == 0)
                continue;
            current = Path.Combine(current, component);
            RequireNoReparsePoint(current);
        }
        return path;
    }

    /// <summary>
    /// Rejects paths where any existing component from the filesystem root down is a symbolic link or reparse point.
    /// </summary>
    /// <remarks>
    /// This enforces a loader/host containment invariant rather than a concurrent TOCTOU security boundary against
    /// untrusted filesystem races, and inspects every ancestor from <see cref="Path.GetPathRoot(string?)"/> down.
    /// </remarks>
    public static void RequireNoReparsePoints(string path)
    {
        var absolute = NormalizeFullPath(path, nameof(path));
        var root = Path.GetPathRoot(absolute) ?? string.Empty;
        var current = root;
        if (current.Length > 0)
            RequireNoReparsePoint(current);
        foreach (var component in absolute[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            RequireNoReparsePoint(current);
        }
    }

    private static string NormalizeFullPath(string path, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, paramName);
        // AssemblyDependencyResolver can return the extended spelling for long local paths.
        // Normalize it before canonicalization, containment and per-component reparse checks.
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5..7] == @":\")
        {
            path = path[4..];
        }
        return Path.GetFullPath(path);
    }

    private static void RequireNoReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                AdditionalReparsePointDetector.Value?.Invoke(path) == true)
            {
                throw new InvalidDataException("Plugin paths must not contain symbolic links or reparse points.");
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private sealed class ReparsePointDetectorScope(Func<string, bool>? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                AdditionalReparsePointDetector.Value = previous;
        }
    }
}
