// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

/// <summary>Resolves a model's texture reference with the current platform's path rules.</summary>
public static class ModelTexturePath
{
    public static bool IsRelative(string reference) =>
        !string.IsNullOrWhiteSpace(reference) && reference[0] is not ('/' or '\\') && !reference.Contains(':');

    /// <summary>Returns the full path inside the model directory, or null for a non-local reference.
    /// Does not check whether a file exists or decode the texture.</summary>
    public static string? Resolve(string modelDirectory, string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        string folder = Path.GetFullPath(modelDirectory);
        if (!Path.EndsInDirectorySeparator(folder)) folder += Path.DirectorySeparatorChar;
        try { return ResolveInside(folder, reference, folder); }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? ResolveInside(string directory, string reference, string root)
    {
        if (!IsRelative(reference)) return null;
        string normalized = reference.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string path = Path.GetFullPath(Path.Combine(directory, normalized));
        return path.StartsWith(root, PathComparison) ? path : null;
    }

    internal static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The caller supplies a validated package root (with trailing separator) and model directory.
    // Resolve only the name. Byte access must use the matching entry in the verified inventory.
    internal static string? ResolvePackageMember(string root, string directory, string reference)
    {
        if (OperatingSystem.IsWindows())
        {
            // Prevent GetFullPath from expanding short names before containment is known.
            // Reserve '+' only during normalization. Neither '+' nor '=' is a package character.
            root = root.Replace('~', '+');
            directory = directory.Replace('~', '+');
            reference = reference.Replace('+', '=').Replace('~', '+');
        }
        string? path;
        // A reference may leave and re-enter the model directory via its alternate name.
        // Check the package boundary now and the model boundary on the final manifest identity.
        try { path = ResolveInside(directory, reference, root); }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            // A malformed reference in a legacy backup does not invalidate other slots.
            return null;
        }
        if (path is null || Path.EndsInDirectorySeparator(path)) return null;
        string logical = path[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
        return OperatingSystem.IsWindows() ? logical.Replace('+', '~') : logical;
    }
}
