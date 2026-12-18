// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Exclusive OS-backed process write lock bound to <c>catalog.lock</c>.
/// Dispose to release the lock handle.
/// </summary>
public sealed class CatalogWriteLock : IDisposable
{
    private FileStream? _stream;

    public string LockFilePath { get; }

    internal CatalogWriteLock(string lockFilePath, FileStream stream)
    {
        LockFilePath = lockFilePath;
        _stream = stream;
    }

    public void Dispose()
    {
        FileStream? stream = Interlocked.Exchange(ref _stream, null);
        stream?.Dispose();
    }
}

/// <summary>
/// Bounded filesystem safety primitives for the local asset catalog: path normalization,
/// containment checks, reparse-point rejection, 64 KiB streaming SHA-256 with TOCTOU checks,
/// <see cref="FileStream.Flush(bool)"/> atomic writes, and <c>catalog.lock</c> process write locks.
/// </summary>
public static class AssetCatalogFileSystem
{
    public const string CatalogLockFileName = "catalog.lock";

    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string NormalizeFullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path must not be null or whitespace.", nameof(path));

        ValidatePathCharacters(path, nameof(path));

        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            throw new AssetCatalogSecurityException($"Drive-relative or partially rooted path is rejected: '{path}'.", path);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new AssetCatalogSecurityException($"Invalid filesystem path: '{path}'.", path, ex);
        }

        ValidateSegmentsNotReserved(fullPath, fullPath);
        return TrimTrailingDirectorySeparators(fullPath);
    }

    public static string NormalizeRelativePath(string relativePath)
    {
        if (!TryNormalizeRelativePath(relativePath, out string? normalized, out string? reason))
            throw new AssetCatalogSecurityException(reason ?? "Invalid relative path.", relativePath);

        return normalized!;
    }

    public static bool TryNormalizeRelativePath(
        string? relativePath,
        out string? normalizedRelativePath,
        out string? rejectionReason)
    {
        normalizedRelativePath = null;
        rejectionReason = null;

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            rejectionReason = "Relative path must not be null or empty.";
            return false;
        }

        if (HasControlOrInvalidPathChars(relativePath))
        {
            rejectionReason = "Relative path contains control or invalid path characters.";
            return false;
        }

        if (Path.IsPathRooted(relativePath) || HasDrivePrefix(relativePath) ||
            relativePath.StartsWith('/') || relativePath.StartsWith('\\'))
        {
            rejectionReason = $"Rooted or drive-qualified path is not allowed as a relative path: '{relativePath}'.";
            return false;
        }

        string unified = relativePath.Replace('\\', '/');
        string[] rawSegments = unified.Split('/');
        var resolved = new List<string>(rawSegments.Length);

        foreach (string rawSegment in rawSegments)
        {
            if (rawSegment.Length == 0 || rawSegment == ".")
                continue;

            if (rawSegment == "..")
            {
                if (resolved.Count == 0)
                {
                    rejectionReason = $"Relative path traverses outside root: '{relativePath}'.";
                    return false;
                }

                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }

            if (rawSegment.EndsWith(' ') || rawSegment.EndsWith('.'))
            {
                rejectionReason = $"Path segment with trailing space or dot is rejected: '{rawSegment}'.";
                return false;
            }

            if (rawSegment.Contains(':') || IsWindowsReservedDeviceName(rawSegment))
            {
                rejectionReason = $"Reserved or illegal path segment is rejected: '{rawSegment}'.";
                return false;
            }

            resolved.Add(rawSegment);
        }

        if (resolved.Count == 0)
        {
            rejectionReason = $"Relative path resolves to empty target: '{relativePath}'.";
            return false;
        }

        normalizedRelativePath = string.Join('/', resolved);
        return true;
    }

    /// <summary>
    /// Resolves <paramref name="referencePath"/> relative to <paramref name="baseDirectory"/> and verifies
    /// that the resulting full path remains strictly within <paramref name="rootDirectory"/> without
    /// traversing <c>..</c> outside the root or passing through reparse points.
    /// </summary>
    public static bool TryResolveContainedPath(
        string rootDirectory,
        string baseDirectory,
        string referencePath,
        bool rejectReparsePoints,
        out string? resolvedFullPath,
        out string? normalizedRelativePath,
        out string? rejectionReason)
    {
        resolvedFullPath = null;
        normalizedRelativePath = null;
        rejectionReason = null;

        if (string.IsNullOrWhiteSpace(referencePath))
        {
            rejectionReason = "Reference path must not be empty.";
            return false;
        }

        if (HasControlOrInvalidPathChars(referencePath))
        {
            rejectionReason = "Reference path contains control or invalid characters.";
            return false;
        }

        string canonicalRoot;
        string canonicalBase;
        try
        {
            canonicalRoot = NormalizeFullPath(rootDirectory);
            canonicalBase = NormalizeFullPath(baseDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or AssetCatalogSecurityException)
        {
            rejectionReason = ex.Message;
            return false;
        }

        if (!IsPathWithinRoot(canonicalRoot, canonicalBase))
        {
            rejectionReason = "Base directory is outside the allowed root directory.";
            return false;
        }

        string candidate;
        if (Path.IsPathRooted(referencePath))
        {
            if (!Path.IsPathFullyQualified(referencePath))
            {
                rejectionReason = $"Drive-relative path is rejected: '{referencePath}'.";
                return false;
            }

            candidate = referencePath;
        }
        else if (HasDrivePrefix(referencePath))
        {
            rejectionReason = $"Drive-relative path is rejected: '{referencePath}'.";
            return false;
        }
        else
        {
            string platformRef = referencePath
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            candidate = Path.Combine(canonicalBase, platformRef);
        }

        string fullCandidate;
        try
        {
            fullCandidate = NormalizeFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or AssetCatalogSecurityException)
        {
            rejectionReason = ex.Message;
            return false;
        }

        if (!IsPathWithinRoot(canonicalRoot, fullCandidate))
        {
            rejectionReason = $"Resolved path escapes root directory: '{referencePath}'.";
            return false;
        }

        string rel = Path.GetRelativePath(canonicalRoot, fullCandidate);
        if (!TryNormalizeRelativePath(rel, out string? normRel, out string? relErr))
        {
            rejectionReason = relErr ?? "Resolved relative path is invalid.";
            return false;
        }

        if (rejectReparsePoints)
        {
            try
            {
                EnsureNoReparsePoints(fullCandidate, canonicalRoot);
            }
            catch (AssetCatalogSecurityException secEx)
            {
                rejectionReason = secEx.Message;
                return false;
            }
        }

        resolvedFullPath = fullCandidate;
        normalizedRelativePath = normRel;
        return true;
    }

    public static bool IsPathWithinRoot(string rootDirectory, string candidatePath)
    {
        string normalizedRoot = TrimTrailingDirectorySeparators(Path.GetFullPath(rootDirectory));
        string normalizedCandidate = TrimTrailingDirectorySeparators(Path.GetFullPath(candidatePath));

        if (string.Equals(normalizedRoot, normalizedCandidate, PathComparison))
            return true;

        string rootWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        return normalizedCandidate.StartsWith(rootWithSep, PathComparison);
    }

    public static bool IsReparsePoint(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        try
        {
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                return false;

            FileAttributes attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return true;

            FileSystemInfo info = Directory.Exists(fullPath)
                ? new DirectoryInfo(fullPath)
                : new FileInfo(fullPath);
            return info.LinkTarget is not null;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static void EnsureNoReparsePoints(string fullPath, string? stopAtRoot = null)
    {
        string canonical = TrimTrailingDirectorySeparators(Path.GetFullPath(fullPath));
        string? canonicalStop = string.IsNullOrWhiteSpace(stopAtRoot)
            ? null
            : TrimTrailingDirectorySeparators(Path.GetFullPath(stopAtRoot));

        var chain = new List<string>();
        string? current = canonical;
        while (!string.IsNullOrEmpty(current))
        {
            chain.Add(current);
            if (canonicalStop is not null && string.Equals(current, canonicalStop, PathComparison))
                break;

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
                break;

            current = TrimTrailingDirectorySeparators(parent);
        }

        for (int i = chain.Count - 1; i >= 0; i--)
        {
            string segment = chain[i];
            if (!File.Exists(segment) && !Directory.Exists(segment))
                continue;

            FileAttributes attrs = File.GetAttributes(segment);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new AssetCatalogSecurityException($"Reparse point or symbolic link rejected at '{segment}'.", segment);

            FileSystemInfo info = Directory.Exists(segment)
                ? new DirectoryInfo(segment)
                : new FileInfo(segment);
            if (info.LinkTarget is not null)
                throw new AssetCatalogSecurityException($"Symbolic link target rejected at '{segment}'.", segment);
        }
    }

    public static string ComputeBytesSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Computes bounded 64 KiB streaming SHA-256 over <paramref name="stream"/> without full-file heap allocation.
    /// Enforces <see cref="AssetCatalogLimits.MaxAssetFileBytes"/> and optional <paramref name="expectedLength"/>.
    /// </summary>
    public static AssetContentDigest ComputeStreamDigest(
        Stream stream,
        AssetCatalogLimits? limits = null,
        long? expectedLength = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("Input stream must be readable.", nameof(stream));

        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        if (expectedLength.HasValue && expectedLength.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedLength), expectedLength.Value, "ExpectedLength must be non-negative.");
        if (expectedLength.HasValue && expectedLength.Value > effective.MaxAssetFileBytes)
            throw new InvalidDataException($"Declared length {expectedLength.Value} exceeds MaxAssetFileBytes {effective.MaxAssetFileBytes}.");

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[effective.HashBufferSize];
        long totalRead = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;

            totalRead = checked(totalRead + read);
            if (totalRead > effective.MaxAssetFileBytes)
                throw new InvalidDataException($"Stream size exceeds MaxAssetFileBytes ({effective.MaxAssetFileBytes} bytes).");
            if (expectedLength.HasValue && totalRead > expectedLength.Value)
                throw new AssetCatalogSecurityException($"TOCTOU violation: stream grew beyond declared length ({expectedLength.Value} bytes).");

            hasher.AppendData(buffer, 0, read);
        }

        if (expectedLength.HasValue && totalRead != expectedLength.Value)
            throw new AssetCatalogSecurityException($"TOCTOU violation: stream truncated ({totalRead} bytes read vs expected {expectedLength.Value} bytes).");

        string hex = Convert.ToHexStringLower(hasher.GetHashAndReset());
        return AssetContentDigest.CreateSha256(totalRead, hex);
    }

    /// <summary>
    /// Opens a file with reparse-point pre/post checks, computes streaming 64 KiB SHA-256 over the open handle,
    /// and verifies post-read length and timestamp consistency against TOCTOU replacement.
    /// </summary>
    public static (AssetContentDigest Digest, DateTimeOffset LastWriteTimeUtc) ComputeFileDigestVerified(
        string fullPath,
        AssetCatalogLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        string canonical = NormalizeFullPath(fullPath);
        if (effective.RejectReparsePoints)
            EnsureNoReparsePoints(canonical);

        if (!File.Exists(canonical))
            throw new FileNotFoundException($"Asset file not found: '{canonical}'.", canonical);

        var preInfo = new FileInfo(canonical);
        long preLength = preInfo.Length;
        DateTime preWriteUtc = preInfo.LastWriteTimeUtc;

        if (preLength > effective.MaxAssetFileBytes)
            throw new InvalidDataException($"File '{canonical}' ({preLength} bytes) exceeds MaxAssetFileBytes ({effective.MaxAssetFileBytes} bytes).");

        using var stream = new FileStream(
            canonical,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: effective.HashBufferSize,
            FileOptions.SequentialScan);

        long handleLength = stream.Length;
        if (handleLength != preLength)
            throw new AssetCatalogSecurityException($"TOCTOU violation: file length changed between stat ({preLength}) and open ({handleLength}).", canonical);

        AssetContentDigest digest = ComputeStreamDigest(stream, effective, expectedLength: handleLength, cancellationToken);

        if (effective.RejectReparsePoints)
            EnsureNoReparsePoints(canonical);

        var postInfo = new FileInfo(canonical);
        if (!postInfo.Exists || postInfo.Length != digest.ByteLength || postInfo.LastWriteTimeUtc != preWriteUtc)
            throw new AssetCatalogSecurityException($"TOCTOU violation: file metadata changed during hashing for '{canonical}'.", canonical);

        return (digest, new DateTimeOffset(DateTime.SpecifyKind(preWriteUtc, DateTimeKind.Utc)));
    }

    public static FileStream OpenReadVerified(string fullPath, AssetCatalogLimits? limits = null)
    {
        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        string canonical = NormalizeFullPath(fullPath);
        if (effective.RejectReparsePoints)
            EnsureNoReparsePoints(canonical);

        var stream = new FileStream(
            canonical,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: effective.HashBufferSize,
            FileOptions.SequentialScan);

        if (stream.Length > effective.MaxAssetFileBytes)
        {
            stream.Dispose();
            throw new InvalidDataException($"File '{canonical}' exceeds MaxAssetFileBytes ({effective.MaxAssetFileBytes} bytes).");
        }

        return stream;
    }

    /// <summary>
    /// Atomically writes bytes via a unique sibling temp file, flushes to disk via <c>Flush(true)</c>,
    /// and replaces the destination via <see cref="File.Move(string, string, bool)"/>.
    /// </summary>
    public static void WriteBytesAtomically(string destinationPath, ReadOnlySpan<byte> content, bool rejectReparsePoints = true)
    {
        string canonical = NormalizeFullPath(destinationPath);
        string? directory = Path.GetDirectoryName(canonical);
        if (string.IsNullOrEmpty(directory))
            throw new AssetCatalogSecurityException("Destination path must have a parent directory.", canonical);

        Directory.CreateDirectory(directory);
        if (rejectReparsePoints)
            EnsureNoReparsePoints(canonical);

        string tempPath = Path.Combine(directory, Path.GetFileName(canonical) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: AssetCatalogSchema.DefaultHashBufferSize,
                FileOptions.None))
            {
                output.Write(content);
                output.Flush(flushToDisk: true);
            }

            File.Move(tempPath, canonical, overwrite: true);
        }
        finally
        {
            TryDeleteSilently(tempPath);
        }
    }

    /// <summary>
    /// Streams a source file in 64 KiB chunks into an atomic temp destination while hashing,
    /// verifies TOCTOU invariants, calls <c>Flush(true)</c>, and atomically publishes the destination.
    /// </summary>
    public static AssetContentDigest CopyFileAtomicallyWithDigest(
        string sourceFullPath,
        string destinationFullPath,
        AssetCatalogLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        string canonicalSource = NormalizeFullPath(sourceFullPath);
        string canonicalDest = NormalizeFullPath(destinationFullPath);

        if (effective.RejectReparsePoints)
            EnsureNoReparsePoints(canonicalSource);

        string? destDir = Path.GetDirectoryName(canonicalDest);
        if (string.IsNullOrEmpty(destDir))
            throw new AssetCatalogSecurityException("Destination path must have a parent directory.", canonicalDest);

        Directory.CreateDirectory(destDir);
        if (effective.RejectReparsePoints)
            EnsureNoReparsePoints(canonicalDest);

        var preInfo = new FileInfo(canonicalSource);
        if (!preInfo.Exists)
            throw new FileNotFoundException($"Source file not found: '{canonicalSource}'.", canonicalSource);

        long expectedLength = preInfo.Length;
        DateTime preWriteUtc = preInfo.LastWriteTimeUtc;
        if (expectedLength > effective.MaxAssetFileBytes)
            throw new InvalidDataException($"Source file '{canonicalSource}' exceeds MaxAssetFileBytes ({effective.MaxAssetFileBytes} bytes).");

        string tempPath = Path.Combine(destDir, Path.GetFileName(canonicalDest) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            AssetContentDigest digest;
            using (var input = new FileStream(
                canonicalSource,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: effective.HashBufferSize,
                FileOptions.SequentialScan))
            {
                if (input.Length != expectedLength)
                    throw new AssetCatalogSecurityException($"TOCTOU violation: source length changed on open for '{canonicalSource}'.", canonicalSource);

                using var output = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: effective.HashBufferSize,
                    FileOptions.None);
                using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                byte[] buffer = new byte[effective.HashBufferSize];
                long totalCopied = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;

                    totalCopied = checked(totalCopied + read);
                    if (totalCopied > effective.MaxAssetFileBytes || totalCopied > expectedLength)
                        throw new AssetCatalogSecurityException($"TOCTOU violation: source file grew during copy for '{canonicalSource}'.", canonicalSource);

                    hasher.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }

                if (totalCopied != expectedLength)
                    throw new AssetCatalogSecurityException($"TOCTOU violation: source file truncated during copy for '{canonicalSource}'.", canonicalSource);

                output.Flush(flushToDisk: true);
                digest = AssetContentDigest.CreateSha256(totalCopied, Convert.ToHexStringLower(hasher.GetHashAndReset()));
            }

            if (effective.RejectReparsePoints)
                EnsureNoReparsePoints(canonicalSource);

            var postInfo = new FileInfo(canonicalSource);
            if (!postInfo.Exists || postInfo.Length != digest.ByteLength || postInfo.LastWriteTimeUtc != preWriteUtc)
                throw new AssetCatalogSecurityException($"TOCTOU violation: source file changed during copy for '{canonicalSource}'.", canonicalSource);

            File.Move(tempPath, canonicalDest, overwrite: true);
            return digest;
        }
        finally
        {
            TryDeleteSilently(tempPath);
        }
    }

    public static byte[] ReadBoundedBytes(string fullPath, int maxBytes, bool rejectReparsePoints = true)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "maxBytes must be positive.");

        string canonical = NormalizeFullPath(fullPath);
        if (rejectReparsePoints)
            EnsureNoReparsePoints(canonical);

        using var stream = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes)
            throw new InvalidDataException($"File '{canonical}' ({stream.Length} bytes) exceeds limit ({maxBytes} bytes).");

        using var ms = new MemoryStream((int)Math.Min(stream.Length, maxBytes));
        byte[] buffer = new byte[Math.Min(AssetCatalogSchema.DefaultHashBufferSize, maxBytes)];
        while (true)
        {
            int remaining = maxBytes - (int)ms.Length;
            int toRead = Math.Min(buffer.Length, remaining + 1);
            int read = stream.Read(buffer, 0, toRead);
            if (read == 0)
                break;

            if (ms.Length + read > maxBytes)
                throw new InvalidDataException($"File '{canonical}' grew beyond limit ({maxBytes} bytes).");

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    /// <summary>Acquires an exclusive cross-process OS lock on <c>&lt;catalogDirectory&gt;/catalog.lock</c>.</summary>
    public static CatalogWriteLock AcquireCatalogWriteLock(
        string catalogDirectory,
        TimeSpan? timeout = null,
        bool rejectReparsePoints = true,
        CancellationToken cancellationToken = default)
    {
        string canonicalDir = NormalizeFullPath(catalogDirectory);
        Directory.CreateDirectory(canonicalDir);
        if (rejectReparsePoints)
            EnsureNoReparsePoints(canonicalDir);

        string lockPath = Path.Combine(canonicalDir, CatalogLockFileName);
        if (rejectReparsePoints)
            EnsureNoReparsePoints(lockPath, canonicalDir);

        TimeSpan effectiveTimeout = timeout ?? AssetCatalogLimits.Default.LockTimeout;
        if (effectiveTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), effectiveTimeout, "Lock timeout must be non-negative.");

        DateTimeOffset deadline = DateTimeOffset.UtcNow + effectiveTimeout;
        int delayMs = 10;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.None);

                try
                {
                    string lockMetadata = string.Create(
                        CultureInfo.InvariantCulture,
                        $"pid={Environment.ProcessId}\nutc={DateTimeOffset.UtcNow:O}\n");
                    byte[] payload = StrictUtf8.GetBytes(lockMetadata);
                    stream.SetLength(0);
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush(flushToDisk: true);
                    return new CatalogWriteLock(lockPath, stream);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch (IOException ex)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new AssetCatalogLockException($"Timed out acquiring catalog write lock '{lockPath}' after {effectiveTimeout.TotalMilliseconds:0} ms.", ex);

                TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
                int sleepMs = (int)Math.Min(delayMs, Math.Max(1, remaining.TotalMilliseconds));
                if (cancellationToken.CanBeCanceled)
                {
                    if (cancellationToken.WaitHandle.WaitOne(sleepMs))
                        cancellationToken.ThrowIfCancellationRequested();
                }
                else
                {
                    Thread.Sleep(sleepMs);
                }

                delayMs = Math.Min(delayMs * 2, 100);
            }
        }
    }

    public static bool IsWindowsReservedDeviceName(string segment)
    {
        if (string.IsNullOrEmpty(segment))
            return false;

        int dotIndex = segment.IndexOf('.');
        string stem = (dotIndex >= 0 ? segment[..dotIndex] : segment).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            return true;

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3')
        {
            return true;
        }

        return false;
    }

    private static void ValidatePathCharacters(string path, string paramName)
    {
        if (HasControlOrInvalidPathChars(path))
            throw new AssetCatalogSecurityException($"Path contains invalid or control characters: '{path}'.", path);

        try
        {
            _ = StrictUtf8.GetByteCount(path);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException("Path must contain valid Unicode characters.", paramName, ex);
        }
    }

    private static bool HasControlOrInvalidPathChars(string path)
    {
        char[] invalidChars = Path.GetInvalidPathChars();
        foreach (char c in path)
        {
            if (c < 0x20 || Array.IndexOf(invalidChars, c) >= 0)
                return true;
        }

        return false;
    }

    private static bool HasDrivePrefix(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static void ValidateSegmentsNotReserved(string fullPath, string originalPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        string remainder = string.IsNullOrEmpty(root) ? fullPath : fullPath[root.Length..];
        foreach (string segment in remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsWindowsReservedDeviceName(segment))
                throw new AssetCatalogSecurityException($"Reserved device name segment '{segment}' is rejected.", originalPath);
        }
    }

    private static string TrimTrailingDirectorySeparators(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, PathComparison))
            return fullPath;

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static void TryDeleteSilently(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
