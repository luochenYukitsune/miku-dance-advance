// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using Avalonia.Platform.Storage;
using Yukiori.Application;

namespace Mda.App;

/// <summary>Shared filename sanitization and safe SuggestedStartLocation resolution for editor file pickers.</summary>
public static class EditorFilePickerHelpers
{
    public const int MaxSanitizedStemLength = 120;

    private static readonly HashSet<char> InvalidFileNameChars = BuildInvalidFileNameChars();
    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Replaces illegal filename characters, strips trailing spaces/dots, and guards Windows reserved names.</summary>
    public static string SanitizeFileName(string? rawName, string fallbackBaseName)
    {
        string safeFallback = SanitizeCore(fallbackBaseName) ?? "untitled";
        return SanitizeCore(rawName) ?? safeFallback;
    }

    public static string BuildSuggestedFileName(string? rawBaseName, string extension, string fallbackBaseName)
    {
        string normalizedExtension = NormalizeExtension(extension);
        string stem = SanitizeFileName(rawBaseName, fallbackBaseName);
        return stem + normalizedExtension;
    }

    /// <summary>Builds a sanitized project filename from the active project or upgrade source path.</summary>
    public static string BuildSuggestedProjectFileName(
        string? projectPath,
        string? upgradeSourcePath,
        string extension,
        string fallbackFileName,
        bool isUpgradeCopy = false)
    {
        string normalizedExtension = NormalizeExtension(extension);
        string fallbackStem = Path.GetFileNameWithoutExtension(fallbackFileName);
        string? sourcePath = !string.IsNullOrWhiteSpace(projectPath) ? projectPath : upgradeSourcePath;
        if (string.IsNullOrWhiteSpace(sourcePath))
            return BuildSuggestedFileName(fallbackStem, normalizedExtension, "project");

        string? rawStem = TryGetFileNameWithoutExtension(sourcePath);
        string baseStem = SanitizeFileName(rawStem, string.IsNullOrWhiteSpace(fallbackStem) ? "project" : fallbackStem);
        if (isUpgradeCopy
            && TryGetExtension(sourcePath) is { } sourceExtension
            && sourceExtension.Equals(normalizedExtension, StringComparison.OrdinalIgnoreCase))
        {
            const string suffix = "-upgraded";
            if (baseStem.Length + suffix.Length > MaxSanitizedStemLength)
                baseStem = baseStem[..(MaxSanitizedStemLength - suffix.Length)].TrimEnd(' ', '.');
            if (baseStem.Length == 0)
                baseStem = SanitizeFileName(fallbackStem, "project");
            baseStem += suffix;
        }
        return baseStem + normalizedExtension;
    }

    public static string? GetParentDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.Length > 32767 || filePath.Any(char.IsControl)
            || !Path.IsPathFullyQualified(filePath))
            return null;
        try
        {
            string full = Path.GetFullPath(filePath.Trim());
            string? directory = Path.GetDirectoryName(full);
            return string.IsNullOrWhiteSpace(directory) ? null : Path.TrimEndingDirectorySeparator(directory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Returns the first existing, normalized directory from an ordered list of candidate paths.</summary>
    public static string? ResolveStartDirectory(params string?[] candidates)
    {
        if (candidates is null || candidates.Length == 0) return null;
        foreach (string? candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 32767 || candidate.Any(char.IsControl)
                || !Path.IsPathFullyQualified(candidate))
                continue;
            try
            {
                string full = Path.GetFullPath(candidate.Trim());
                if (Directory.Exists(full))
                    return Path.TrimEndingDirectorySeparator(full);
                if (File.Exists(full) && Path.GetDirectoryName(full) is { Length: > 0 } parent && Directory.Exists(parent))
                    return Path.TrimEndingDirectorySeparator(parent);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                continue;
            }
        }
        return null;
    }

    /// <summary>Safely resolves an Avalonia IStorageFolder for SuggestedStartLocation; never throws on missing or unreadable paths.</summary>
    public static async Task<IStorageFolder?> TryGetSuggestedStartLocationAsync(
        IStorageProvider? provider,
        params string?[] directoryCandidates)
    {
        if (provider is null) return null;
        string? directory = ResolveStartDirectory(directoryCandidates);
        if (directory is null) return null;
        try
        {
            return await provider.TryGetFolderFromPathAsync(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or UriFormatException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Computes the preferred starting directory when relinking a model inside the PMM import window.</summary>
    public static string? ResolvePmmRelinkStartDirectory(
        PmmProjectImportPlan plan,
        int modelIndex,
        string? lastRelinkDirectory,
        PmmImportOptions? importOptions = null,
        string? fallbackOpenDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var row = plan.ModelRoleSelections.FirstOrDefault(item => item.ModelIndex == modelIndex);
        string? projectDirectory = GetParentDirectory(plan.ProjectPath);
        string? referenceDirectory = ResolveReferenceDirectory(row?.Reference.Value, projectDirectory);

        var candidates = new List<string?>
        {
            GetParentDirectory(row?.ResolvedPath),
            referenceDirectory,
            lastRelinkDirectory,
            projectDirectory,
            importOptions?.MmdDirectory
        };
        if (importOptions?.SearchRoots is { Count: > 0 } searchRoots)
        {
            foreach (string root in searchRoots)
                candidates.Add(root);
        }
        candidates.Add(fallbackOpenDirectory);
        return ResolveStartDirectory(candidates.ToArray());
    }

    private static string? ResolveReferenceDirectory(string? referenceValue, string? projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(referenceValue) || referenceValue.Any(char.IsControl))
            return null;
        if (Path.IsPathFullyQualified(referenceValue))
            return GetParentDirectory(referenceValue);
        if (string.IsNullOrWhiteSpace(projectDirectory))
            return null;
        try
        {
            string combined = Path.GetFullPath(Path.Combine(projectDirectory, referenceValue));
            return GetParentDirectory(combined);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static string? SanitizeCore(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return null;
        var builder = new StringBuilder(rawName.Length);
        foreach (char ch in rawName.Trim())
        {
            if (char.IsControl(ch) || InvalidFileNameChars.Contains(ch))
                builder.Append('_');
            else
                builder.Append(ch);
        }

        string cleaned = builder.ToString().Trim().TrimEnd(' ', '.');
        if (cleaned.Length > MaxSanitizedStemLength)
            cleaned = cleaned[..MaxSanitizedStemLength].Trim().TrimEnd(' ', '.');
        if (cleaned.Length == 0 || cleaned.All(static ch => ch is '_' or '.'))
            return null;

        int dotIndex = cleaned.IndexOf('.');
        string deviceCandidate = dotIndex >= 0 ? cleaned[..dotIndex] : cleaned;
        if (ReservedWindowsDeviceNames.Contains(deviceCandidate))
        {
            cleaned = "_" + cleaned;
            if (cleaned.Length > MaxSanitizedStemLength)
                cleaned = cleaned[..MaxSanitizedStemLength].TrimEnd(' ', '.');
        }
        return cleaned;
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return string.Empty;
        string trimmed = extension.Trim();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    private static string? TryGetFileNameWithoutExtension(string path)
    {
        try { return Path.GetFileNameWithoutExtension(path); }
        catch (ArgumentException) { return null; }
    }

    private static string? TryGetExtension(string path)
    {
        try { return Path.GetExtension(path); }
        catch (ArgumentException) { return null; }
    }

    private static HashSet<char> BuildInvalidFileNameChars()
    {
        var set = new HashSet<char>(Path.GetInvalidFileNameChars());
        foreach (char ch in new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
            set.Add(ch);
        return set;
    }
}
