// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Plugins;

public static class PluginPaths
{
    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison Comparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string RequireContainedFile(string directory, string file)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        // AssemblyDependencyResolver can return the extended spelling for long local paths.
        // Normalize it before canonicalization, containment and per-component reparse checks.
        if (OperatingSystem.IsWindows() && file.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            file.Length >= 7 && char.IsAsciiLetter(file[4]) && file[5..7] == @":\")
            file = file[4..];
        var path = Path.GetFullPath(file);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, Comparison))
            throw new InvalidDataException("A plugin file path escapes its plugin directory.");
        // Reparse points are rejected on every existing component beneath the plugin root.
        // This is a loader containment rule, not a security boundary against plugin code.
        RequireNoReparsePoint(root);
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, component);
            RequireNoReparsePoint(current);
        }
        return path;
    }

    public static void RequireNoReparsePoints(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5..7] == @":\")
            path = path[4..];
        var absolute = Path.GetFullPath(path);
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

    private static void RequireNoReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Plugin paths must not contain symbolic links or reparse points.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
