// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Yukiori.Application.History;

/// <summary>
/// Single-owner filesystem layout, path containment, reparse-point safety (delegated to <see cref="AssetPathSafety"/>),
/// exclusive store locking, and atomic bounded file I/O collaborator for <see cref="ProjectHistoryStore"/>.
/// </summary>
internal sealed class HistoryStoreFileSystem
{
    internal const string ObjectsDirName = "objects";
    internal const string Sha256DirName = "sha256";
    internal const string StagingDirName = ".staging";
    internal const string CheckpointsDirName = "checkpoints";
    internal const string PrimaryIndexFileName = "index.json";
    internal const string BackupIndexFileName = "index.prev.json";
    internal const string StoreLockFileName = "store.lock";
    private const string SecurityViolationMarkerKey = "Yukiori.History.SecurityViolation";

    private readonly TimeSpan lockTimeout;
    private readonly Func<string, FileAttributes>? effectiveFileAttributeReader;

    public HistoryStoreFileSystem(string rootDirectory, ProjectHistoryStoreOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(options);

        RootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        lockTimeout = options.LockTimeout;
        effectiveFileAttributeReader = BuildAdditiveAttributeReader(options.FileAttributeReader);
    }

    public string RootDirectory { get; }

    public string PrimaryIndexPath => Path.Combine(RootDirectory, PrimaryIndexFileName);

    public string BackupIndexPath => Path.Combine(RootDirectory, BackupIndexFileName);

    public string LockPath => Path.Combine(RootDirectory, StoreLockFileName);

    public string ObjectsDirectory => Path.Combine(RootDirectory, ObjectsDirName);

    public string Sha256ObjectsDirectory => Path.Combine(RootDirectory, ObjectsDirName, Sha256DirName);

    public string StagingDirectory => Path.Combine(RootDirectory, ObjectsDirName, Sha256DirName, StagingDirName);

    public string CheckpointsDirectory => Path.Combine(RootDirectory, CheckpointsDirName);

    public string GetBlobPath(string sha256)
        => Path.Combine(RootDirectory, ObjectsDirName, Sha256DirName, sha256[..2], sha256);

    public string GetCheckpointPath(CheckpointId id)
        => Path.Combine(RootDirectory, CheckpointsDirName, id.Value + ".json");

    public void EnsureStoreDirectoriesSafe()
    {
        EnsureDirectorySafe(RootDirectory);
        EnsureDirectorySafe(ObjectsDirectory);
        EnsureDirectorySafe(Sha256ObjectsDirectory);
        EnsureDirectorySafe(CheckpointsDirectory);
    }

    public void EnsureDirectorySafe(string directoryPath)
    {
        EnsureSafeStorePath(directoryPath);
        Directory.CreateDirectory(directoryPath);
        EnsureSafeStorePath(directoryPath);
    }

    public void EnsureSafeStorePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!AssetPathSafety.IsPathWithinDirectory(full, RootDirectory))
        {
            throw CreateSecurityViolationException("History store path escapes its configured root directory.");
        }

        RejectReparseAncestors(full);
    }

    public void RejectReparseAncestors(string fullPath)
    {
        ReparsePointCheckResult check = AssetPathSafety.CheckReparsePoints(
            fullPath,
            stopAtDirectory: null,
            effectiveFileAttributeReader);

        switch (check.Status)
        {
            case ReparsePointCheckStatus.Safe:
                return;
            case ReparsePointCheckStatus.ReparsePointDetected:
                throw CreateSecurityViolationException("History store refuses to follow symbolic links, junctions, or reparse points.");
            case ReparsePointCheckStatus.InvalidPath:
                throw new ArgumentException($"History store path could not be inspected: {check.Error?.Message}", nameof(fullPath), check.Error);
            case ReparsePointCheckStatus.AccessOrIoError:
                if (check.Error is not null)
                {
                    ExceptionDispatchInfo.Capture(check.Error).Throw();
                }

                throw new IOException($"History store path attributes could not be inspected: {check.OffendingPath}");
            default:
                throw CreateSecurityViolationException($"Unexpected reparse point check status '{check.Status}' for path: {fullPath}");
        }
    }

    public FileStream AcquireStoreLock(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureStoreDirectoriesSafe();
        string lockPath = LockPath;
        long startTimestamp = Stopwatch.GetTimestamp();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeStorePath(lockPath);
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContentionException(ex))
            {
                TimeSpan elapsed = Stopwatch.GetElapsedTime(startTimestamp);
                if (elapsed >= lockTimeout)
                {
                    throw new TimeoutException(
                        $"Timed out after {lockTimeout} waiting to acquire history store lock.");
                }

                TimeSpan remaining = lockTimeout - elapsed;
                int delayMs = (int)Math.Min(15, Math.Max(1, remaining.TotalMilliseconds));
                if (cancellationToken.CanBeCanceled)
                {
                    if (cancellationToken.WaitHandle.WaitOne(delayMs))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                else
                {
                    Thread.Sleep(delayMs);
                }
            }
        }
    }

    public void WriteFileAtomically(
        string destinationPath,
        byte[] content,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSafeStorePath(destinationPath);

        string parent = Path.GetDirectoryName(destinationPath)!;
        EnsureDirectorySafe(parent);

        string tempPath = destinationPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            EnsureSafeStorePath(tempPath);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeStorePath(destinationPath);
            File.Move(tempPath, destinationPath, overwrite);
        }
        finally
        {
            TryDeleteStoreTempFile(tempPath);
        }
    }

    // Only a failed open with a missing path proves absence. File.Exists also hides access failures.
    public FileStream? OpenReadIfPresent(string path)
    {
        EnsureSafeStorePath(path);
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public byte[]? ReadBoundedBytesIfPresent(string path, int maxBytes)
    {
        using var stream = OpenReadIfPresent(path);
        if (stream is null)
            return null;

        if (stream.Length > maxBytes)
        {
            throw new IOException($"File exceeds maximum allowed size of {maxBytes} bytes.");
        }

        using var output = new MemoryStream((int)stream.Length);
        int bufferSize = Math.Min(AssetHashOptions.DefaultBufferSize, Math.Max(AssetHashOptions.MinBufferSize, maxBytes));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (true)
            {
                long remaining = (long)maxBytes - output.Length + 1;
                int toRead = (int)Math.Min(bufferSize, remaining);
                int read = stream.Read(buffer, 0, toRead);
                if (read == 0)
                {
                    break;
                }

                if (output.Length + read > maxBytes)
                {
                    throw new IOException($"File grew beyond maximum allowed size of {maxBytes} bytes.");
                }

                output.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        EnsureSafeStorePath(path);
        return output.ToArray();
    }

    public void TryDeleteStoreTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                EnsureSafeStorePath(path);
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // Boolean probes may report an inconclusive read as false. Recovery must propagate it.
    public static bool IsVerificationFailure(Exception ex)
        => !ex.Data.Contains(SecurityViolationMarkerKey)
            && ex is IOException
                or InvalidDataException
                or JsonException
                or FormatException
                or ArgumentException
                or UnauthorizedAccessException
                or NotSupportedException
                or OverflowException;

    private static bool IsLockContentionException(IOException ex)
        => !ex.Data.Contains(SecurityViolationMarkerKey)
            && (ex.HResult & 0xffff) is 11 or 32 or 33 or 35;

    private static IOException CreateSecurityViolationException(string message)
    {
        var exception = new IOException(message);
        exception.Data[SecurityViolationMarkerKey] = true;
        return exception;
    }

    private static Func<string, FileAttributes>? BuildAdditiveAttributeReader(Func<string, FileAttributes>? customReader)
    {
        if (customReader is null)
        {
            return null;
        }

        // Additive-only composition: short-circuit immediately on real OS FileAttributes.ReparsePoint
        // so a custom reader can neither mask it nor hide/downgrade it by throwing an exception.
        return path =>
        {
            FileAttributes realAttributes = File.GetAttributes(path);
            if ((realAttributes & FileAttributes.ReparsePoint) != 0)
            {
                return realAttributes;
            }

            return realAttributes | customReader(path);
        };
    }
}
