// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace Yukiori.Application;

internal enum ReparsePointCheckStatus
{
    Safe,
    ReparsePointDetected,
    InvalidPath,
    AccessOrIoError
}

internal readonly record struct ReparsePointCheckResult(
    ReparsePointCheckStatus Status,
    string? OffendingPath,
    Exception? Error);

/// <summary>Single source of truth for asset path structural validation, base-directory containment,
/// and ancestor-chain reparse-point safety checks across project persistence and external asset management.</summary>
internal static class AssetPathSafety
{
    internal const int MaxPathTextLength = 4096;

    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static StringComparison PathComparison { get; } = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    internal static bool ContainsControlCharacter(string value)
    {
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F)
                return true;
        }
        return false;
    }

    internal static bool IsValidSingleFileName(string fileName, [NotNullWhen(false)] out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > MaxPathTextLength)
        {
            errorMessage = "File name must be non-empty and within length limits.";
            return false;
        }
        if (ContainsControlCharacter(fileName))
        {
            errorMessage = "File name must not contain ASCII control characters.";
            return false;
        }
        if (fileName is "." or "..")
        {
            errorMessage = "File name must not be '.' or '..'.";
            return false;
        }
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':'))
        {
            errorMessage = "File name must not contain path separators or ':'.";
            return false;
        }
        if (IsDosReservedDeviceNameSegment(fileName.AsSpan()))
        {
            errorMessage = $"File name '{fileName}' uses a reserved DOS device name.";
            return false;
        }
        errorMessage = null;
        return true;
    }

    internal static bool TryValidatePath(string? rawPath, bool allowParentTraversal, [NotNullWhen(false)] out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorMessage = "Path cannot be null or whitespace.";
            return false;
        }
        if (rawPath.Length > MaxPathTextLength)
        {
            errorMessage = $"Path exceeds maximum length ({MaxPathTextLength}).";
            return false;
        }
        if (ContainsControlCharacter(rawPath))
        {
            errorMessage = "Path must not contain NUL or ASCII control characters.";
            return false;
        }

        // Reject UNC (\\host\share, //host/share), mixed double-slashes, and Win32 device/extended prefixes (\\?\, \\.\, //?/, //./).
        if (rawPath.Length >= 2 && rawPath[0] is '\\' or '/' && rawPath[1] is '\\' or '/')
        {
            errorMessage = "UNC, double-slash, and Win32 device/extended path prefixes are not allowed.";
            return false;
        }

        // Reject leading backslash on all platforms (drive-less root \foo and NT namespace \??\...).
        if (rawPath[0] == '\\')
        {
            errorMessage = "Drive-less rooted paths starting with '\\' are not allowed.";
            return false;
        }

        // On Windows, a leading '/' is a drive-less rooted path (Path.IsPathRooted=true, IsPathFullyQualified=false)
        // that silently discards baseDirectory in Path.Combine.
        if (OperatingSystem.IsWindows() && rawPath[0] == '/')
        {
            errorMessage = "Drive-less rooted paths starting with '/' are not allowed on Windows.";
            return false;
        }

        // Reject drive-relative paths (e.g. "X:foo", "X:"), NTFS ADS colons ("C:\dir\a.pmx:ads"),
        // and any colon outside a legal Windows absolute drive root ("X:\" or "X:/").
        int firstColon = rawPath.IndexOf(':');
        bool hasWindowsDrivePrefix = false;
        if (firstColon >= 0)
        {
            bool validWindowsDrive = OperatingSystem.IsWindows()
                && firstColon == 1
                && IsAsciiLetter(rawPath[0])
                && rawPath.Length >= 3
                && rawPath[2] is '\\' or '/'
                && rawPath.IndexOf(':', 2) < 0;
            if (!validWindowsDrive)
            {
                errorMessage = "Drive-relative paths, NTFS alternate data streams, and unexpected ':' characters are not allowed.";
                return false;
            }
            hasWindowsDrivePrefix = true;
        }

        ReadOnlySpan<char> remainder = hasWindowsDrivePrefix ? rawPath.AsSpan(2) : rawPath.AsSpan();
        int segStart = 0;
        for (int i = 0; i <= remainder.Length; i++)
        {
            if (i < remainder.Length && remainder[i] is not ('/' or '\\'))
                continue;

            ReadOnlySpan<char> segment = remainder.Slice(segStart, i - segStart);
            segStart = i + 1;
            if (segment.IsEmpty)
                continue;

            if (segment.SequenceEqual(".."))
            {
                if (!allowParentTraversal)
                {
                    errorMessage = "Path must not contain '..' parent directory traversal segments.";
                    return false;
                }
                continue;
            }

            if (segment.SequenceEqual("."))
                continue;

            if (IsDosReservedDeviceNameSegment(segment))
            {
                errorMessage = $"Path contains a reserved DOS device name segment ('{segment.ToString()}').";
                return false;
            }
        }

        errorMessage = null;
        return true;
    }

    internal static string NormalizeBaseDirectory(string baseDirectory)
    {
        if (!TryValidatePath(baseDirectory, allowParentTraversal: true, out string? baseError))
            throw new ArgumentException($"Invalid base directory: {baseError}", nameof(baseDirectory));
        string normalizedBase = NormalizeSeparators(baseDirectory);
        if (!Path.IsPathFullyQualified(normalizedBase) && Path.IsPathRooted(normalizedBase))
            throw new ArgumentException("Base directory must not be a drive-less rooted path.", nameof(baseDirectory));
        return Path.GetFullPath(normalizedBase);
    }

    internal static string? ResolveTrustedStopDirectory(string fullPath, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return null;
        string normalizedBase = NormalizeBaseDirectory(baseDirectory);
        return IsPathWithinDirectory(fullPath, normalizedBase) ? normalizedBase : null;
    }

    internal static bool IsPathWithinDirectory(string fullPath, string fullBaseDirectory)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        string normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullBaseDirectory));
        if (PathComparer.Equals(normalizedPath, normalizedBase))
            return true;

        string baseWithSeparator = normalizedBase.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedBase
            : normalizedBase + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(baseWithSeparator, PathComparison);
    }

    internal static string ResolveBindingPath(string sourcePath, string? baseDirectory)
    {
        if (!TryValidatePath(sourcePath, allowParentTraversal: false, out string? sourceError))
            throw new ArgumentException(sourceError, nameof(sourcePath));

        string normalized = NormalizeSeparators(sourcePath);
        if (Path.IsPathFullyQualified(normalized))
            return Path.GetFullPath(normalized);

        if (Path.IsPathRooted(normalized))
            throw new ArgumentException("Rooted path without full qualification cannot be combined with a base directory.", nameof(sourcePath));

        if (string.IsNullOrWhiteSpace(baseDirectory))
            return Path.GetFullPath(normalized);

        string fullBase = NormalizeBaseDirectory(baseDirectory);
        string combined = Path.GetFullPath(Path.Combine(fullBase, normalized));
        if (!IsPathWithinDirectory(combined, fullBase))
            throw new ArgumentException("Relative external asset path escapes the configured base directory.", nameof(sourcePath));
        return combined;
    }

    // Preserve the public IOException contract while distinguishing a confirmed redirect
    // from an attribute read failure, even when the latter has identical message text.
    private sealed class ReparsePointDetectedException(string path) : IOException(path);

    internal static bool IsReparsePointError(Exception error) =>
        error is IOException { InnerException: ReparsePointDetectedException };

    internal static void RejectReparsePoints(
        string path,
        string? stopAtDirectory = null,
        Func<string, FileAttributes>? fileAttributeReader = null)
    {
        ReparsePointCheckResult check = CheckReparsePoints(path, stopAtDirectory, fileAttributeReader);
        switch (check.Status)
        {
            case ReparsePointCheckStatus.Safe:
                return;
            case ReparsePointCheckStatus.ReparsePointDetected:
                throw new IOException($"Asset paths must not traverse reparse points: {check.OffendingPath}",
                    new ReparsePointDetectedException(check.OffendingPath ?? path));
            case ReparsePointCheckStatus.InvalidPath:
                throw new ArgumentException($"Asset path could not be inspected: {check.Error?.Message}", nameof(path), check.Error);
            case ReparsePointCheckStatus.AccessOrIoError:
                if (check.Error is not null)
                    ExceptionDispatchInfo.Capture(check.Error).Throw();
                throw new IOException($"Asset path attributes could not be inspected: {check.OffendingPath}");
            default:
                throw new IOException($"Unexpected reparse point check status '{check.Status}' for path: {path}");
        }
    }

    internal static bool HasReparsePoint(
        string path,
        string? stopAtDirectory = null,
        Func<string, FileAttributes>? fileAttributeReader = null)
        => CheckReparsePoints(path, stopAtDirectory, fileAttributeReader).Status == ReparsePointCheckStatus.ReparsePointDetected;

    internal static ReparsePointCheckResult CheckReparsePoints(
        string path,
        string? stopAtDirectory = null,
        Func<string, FileAttributes>? fileAttributeReader = null)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ReparsePointCheckResult(ReparsePointCheckStatus.InvalidPath, path, error);
        }

        string? normalizedStop = null;
        if (!string.IsNullOrWhiteSpace(stopAtDirectory))
        {
            try
            {
                string candidateStop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAtDirectory));
                if (IsPathWithinDirectory(full, candidateStop))
                    normalizedStop = candidateStop;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                normalizedStop = null;
            }
        }

        Func<string, FileAttributes> getAttributes = fileAttributeReader ?? File.GetAttributes;
        string trimmedFull = Path.TrimEndingDirectorySeparator(full);
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            string trimmedCurrent = Path.TrimEndingDirectorySeparator(current);
            bool isLeaf = PathComparer.Equals(trimmedCurrent, trimmedFull);

            // On non-Windows hosts (e.g. macOS /var -> /private/var, /tmp -> /private/tmp, /etc -> /private/etc),
            // avoid falsely rejecting valid paths solely because a standard POSIX OS root ancestor is a symlink.
            if (!OperatingSystem.IsWindows() && !isLeaf && IsKnownPosixSystemSymlinkRoot(trimmedCurrent))
                continue;

            FileAttributes attributes;
            try
            {
                attributes = getAttributes(current);
            }
            catch (FileNotFoundException)
            {
                if (fileAttributeReader is null && HasDanglingLinkTarget(current))
                    return new ReparsePointCheckResult(ReparsePointCheckStatus.ReparsePointDetected, current, null);
                if (normalizedStop is not null && PathComparer.Equals(trimmedCurrent, normalizedStop))
                    break;
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                if (fileAttributeReader is null && HasDanglingLinkTarget(current))
                    return new ReparsePointCheckResult(ReparsePointCheckStatus.ReparsePointDetected, current, null);
                if (normalizedStop is not null && PathComparer.Equals(trimmedCurrent, normalizedStop))
                    break;
                continue;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new ReparsePointCheckResult(ReparsePointCheckStatus.InvalidPath, current, error);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                return new ReparsePointCheckResult(ReparsePointCheckStatus.AccessOrIoError, current, error);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return new ReparsePointCheckResult(ReparsePointCheckStatus.ReparsePointDetected, current, null);

            if (normalizedStop is not null && PathComparer.Equals(trimmedCurrent, normalizedStop))
                break;
        }

        return new ReparsePointCheckResult(ReparsePointCheckStatus.Safe, null, null);
    }

    internal static string FormatStoredPath(string fullTargetPath, string? baseDirectory, bool preferRelative)
    {
        string normalizedTarget = Path.GetFullPath(fullTargetPath);
        if (!preferRelative || string.IsNullOrWhiteSpace(baseDirectory))
            return normalizedTarget;

        string normalizedBase = NormalizeBaseDirectory(baseDirectory);
        string? baseRoot = Path.GetPathRoot(normalizedBase);
        string? targetRoot = Path.GetPathRoot(normalizedTarget);
        if (!PathComparer.Equals(baseRoot, targetRoot))
            return normalizedTarget;

        string relative = Path.GetRelativePath(normalizedBase, normalizedTarget);
        if (relative.Equals(".", StringComparison.Ordinal)
            || relative.Equals("..", StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return normalizedTarget;
        return relative.Replace('\\', '/');
    }

    private static string NormalizeSeparators(string path)
        => path
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

    private static bool IsAsciiLetter(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool IsKnownPosixSystemSymlinkRoot(string trimmedPath)
        => trimmedPath is "/var" or "/tmp" or "/etc";

    private static bool HasDanglingLinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsDosReservedDeviceNameSegment(ReadOnlySpan<char> segment)
    {
        int dotIndex = segment.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? segment[..dotIndex] : segment).TrimEnd(' ');
        if (stem.IsEmpty)
            return false;

        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        if (stem.Length == 4)
        {
            char suffix = stem[3];
            bool isReservedDigit = suffix is (>= '1' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
            if (!isReservedDigit)
                return false;
            ReadOnlySpan<char> prefix = stem[..3];
            return prefix.Equals("COM", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("LPT", StringComparison.OrdinalIgnoreCase);
        }

        return stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase);
    }
}
