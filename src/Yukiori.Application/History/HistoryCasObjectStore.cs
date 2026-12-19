// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;

namespace Yukiori.Application.History;

/// <summary>
/// Single-owner content-addressed SHA-256 object store under <c>objects/sha256/</c> for <see cref="ProjectHistoryStore"/>.
/// Delegates all streaming SHA-256 hashing and hex validation to <see cref="AssetContentHasher"/> and
/// <see cref="AssetContentFingerprint"/>, and all path/reparse-point safety to <see cref="HistoryStoreFileSystem"/>.
/// </summary>
internal sealed class HistoryCasObjectStore
{
    private readonly HistoryStoreFileSystem fs;
    private readonly ProjectHistoryStoreOptions options;
    private readonly AssetHashOptions blobHashOptions;
    private readonly AssetHashOptions inMemoryBlobHashOptions;

    public HistoryCasObjectStore(HistoryStoreFileSystem fs, ProjectHistoryStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(options);

        this.fs = fs;
        this.options = options;
        blobHashOptions = new AssetHashOptions
        {
            MaxBytes = options.MaxBlobBytes,
            BufferSize = AssetHashOptions.DefaultBufferSize,
        };
        inMemoryBlobHashOptions = new AssetHashOptions
        {
            MaxBytes = Math.Min(options.MaxBlobBytes, int.MaxValue),
            BufferSize = AssetHashOptions.DefaultBufferSize,
        };
    }

    public IReadOnlyList<HistoryAssetEntry> IngestEntries(
        IReadOnlyList<HistoryEntryInput> inputs,
        CancellationToken cancellationToken)
    {
        var seenKeys = new HashSet<HistoryEntryKey>();
        var result = new List<HistoryAssetEntry>(inputs.Count);

        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(input);

            var entryKey = new HistoryEntryKey(input.Domain, input.Key);
            if (!seenKeys.Add(entryKey))
            {
                throw new ArgumentException($"Duplicate entry key '{entryKey}' in checkpoint.", nameof(inputs));
            }

            (string sha256, long byteLength) = input.Kind switch
            {
                HistoryEntryInput.InputKind.Bytes => StoreBlobFromBytes(input.InlineBytes, cancellationToken),
                HistoryEntryInput.InputKind.File => StoreBlobFromFile(input.SourceFilePath!, cancellationToken),
                HistoryEntryInput.InputKind.ExistingBlob => VerifyExistingBlobReference(
                    input.ExistingBlobSha256!,
                    input.ExistingByteLength,
                    cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(inputs)),
            };

            result.Add(new HistoryAssetEntry(
                input.Domain,
                input.Key,
                sha256,
                byteLength,
                input.ContentType,
                input.Attributes));
        }

        return result.OrderBy(static e => e.EntryKey).ToArray();
    }

    public byte[] ReadBlobBytes(string blobSha256, CancellationToken cancellationToken)
    {
        HistoryValidation.ValidateSha256(blobSha256, nameof(blobSha256));
        cancellationToken.ThrowIfCancellationRequested();

        string path = fs.GetBlobPath(blobSha256);
        fs.EnsureSafeStorePath(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Content-addressed object '{blobSha256}' was not found.", path);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > options.MaxBlobBytes || stream.Length > int.MaxValue)
        {
            throw new InvalidDataException($"Blob '{blobSha256}' exceeds the in-memory read size limit.");
        }

        using var output = new MemoryStream((int)stream.Length);
        AssetContentFingerprint actual = AssetContentHasher.ComputeAndCopy(stream, output, inMemoryBlobHashOptions, cancellationToken);
        fs.EnsureSafeStorePath(path);

        if (!StringComparer.Ordinal.Equals(actual.Digest, blobSha256))
        {
            throw new InvalidDataException(
                $"Integrity check failed for blob '{blobSha256}': actual SHA-256 was '{actual.Digest}'.");
        }

        return output.ToArray();
    }

    public void CopyBlobTo(string blobSha256, Stream destination, CancellationToken cancellationToken)
    {
        HistoryValidation.ValidateSha256(blobSha256, nameof(blobSha256));
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();

        string path = fs.GetBlobPath(blobSha256);
        fs.EnsureSafeStorePath(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Content-addressed object '{blobSha256}' was not found.", path);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > options.MaxBlobBytes)
        {
            throw new InvalidDataException($"Blob '{blobSha256}' exceeds configured MaxBlobBytes.");
        }

        AssetContentFingerprint actual = AssetContentHasher.ComputeAndCopy(stream, destination, blobHashOptions, cancellationToken);
        fs.EnsureSafeStorePath(path);

        if (!StringComparer.Ordinal.Equals(actual.Digest, blobSha256))
        {
            throw new InvalidDataException(
                $"Integrity check failed for blob '{blobSha256}': actual SHA-256 was '{actual.Digest}'.");
        }
    }

    public bool VerifyBlobIntegrity(
        string blobSha256,
        long? expectedLength,
        HashSet<string>? verifiedBlobs,
        CancellationToken cancellationToken)
    {
        if (!AssetContentFingerprint.IsValidSha256Hex(blobSha256))
        {
            return false;
        }

        string path = fs.GetBlobPath(blobSha256);
        try
        {
            fs.EnsureSafeStorePath(path);
            if (!File.Exists(path))
            {
                return false;
            }

            if (verifiedBlobs is not null && verifiedBlobs.Contains(blobSha256))
            {
                if (!expectedLength.HasValue)
                {
                    return true;
                }

                return new FileInfo(path).Length == expectedLength.Value;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > options.MaxBlobBytes)
            {
                return false;
            }

            if (expectedLength.HasValue && stream.Length != expectedLength.Value)
            {
                return false;
            }

            bool matches;
            if (options.ComputeSha256 is not null)
            {
                string actualHash = InvokeCustomHasher(stream, cancellationToken);
                matches = StringComparer.Ordinal.Equals(actualHash, blobSha256);
            }
            else if (expectedLength.HasValue)
            {
                matches = AssetContentHasher.Verify(
                    stream,
                    AssetContentFingerprint.CreateSha256(expectedLength.Value, blobSha256),
                    blobHashOptions,
                    cancellationToken);
            }
            else
            {
                AssetContentFingerprint actual = AssetContentHasher.Compute(stream, blobHashOptions, cancellationToken);
                matches = StringComparer.Ordinal.Equals(actual.Digest, blobSha256);
            }

            fs.EnsureSafeStorePath(path);
            if (matches)
            {
                verifiedBlobs?.Add(blobSha256);
            }

            return matches;
        }
        catch (Exception ex) when (HistoryStoreFileSystem.IsRecoverableCorruptionException(ex))
        {
            return false;
        }
    }

    public (int UniqueBlobCount, long PhysicalBlobBytes) CollectPhysicalStats()
    {
        string shaRoot = fs.Sha256ObjectsDirectory;
        int uniqueBlobCount = 0;
        long physicalBlobBytes = 0;

        fs.EnsureSafeStorePath(shaRoot);
        if (!Directory.Exists(shaRoot))
        {
            return (0, 0);
        }

        foreach (string shardDir in Directory.EnumerateDirectories(shaRoot))
        {
            string shardName = Path.GetFileName(shardDir);
            if (StringComparer.Ordinal.Equals(shardName, HistoryStoreFileSystem.StagingDirName) || shardName.Length != 2)
            {
                continue;
            }

            fs.EnsureSafeStorePath(shardDir);
            foreach (string filePath in Directory.EnumerateFiles(shardDir))
            {
                string fileName = Path.GetFileName(filePath);
                if (!AssetContentFingerprint.IsValidSha256Hex(fileName)
                    || !fileName.StartsWith(shardName, StringComparison.Ordinal))
                {
                    continue;
                }

                fs.EnsureSafeStorePath(filePath);
                uniqueBlobCount++;
                physicalBlobBytes += new FileInfo(filePath).Length;
            }
        }

        return (uniqueBlobCount, physicalBlobBytes);
    }

    public static string ComputeCanonicalBytesSha256(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return AssetContentHasher.Compute(stream, AssetHashOptions.UnboundedStream).Digest;
    }

    private (string Sha256, long ByteLength) StoreBlobFromBytes(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (data.Length > options.MaxBlobBytes)
        {
            throw new InvalidDataException($"Payload exceeds configured MaxBlobBytes ({options.MaxBlobBytes}).");
        }

        string sha256 = ComputeBufferSha256(data, cancellationToken);
        string destination = fs.GetBlobPath(sha256);
        fs.EnsureSafeStorePath(destination);

        if (File.Exists(destination))
        {
            AssertExistingBlobMatches(destination, sha256, data.Length, cancellationToken);
            return (sha256, data.Length);
        }

        string shardDir = Path.GetDirectoryName(destination)!;
        fs.EnsureDirectorySafe(shardDir);

        string tempPath = destination + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            fs.EnsureSafeStorePath(tempPath);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete))
            {
                stream.Write(data.Span);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            fs.EnsureSafeStorePath(destination);
            try
            {
                File.Move(tempPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                AssertExistingBlobMatches(destination, sha256, data.Length, cancellationToken);
            }
        }
        finally
        {
            fs.TryDeleteStoreTempFile(tempPath);
        }

        return (sha256, data.Length);
    }

    private (string Sha256, long ByteLength) StoreBlobFromFile(
        string sourceFilePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullSource = Path.GetFullPath(sourceFilePath);
        fs.RejectReparseAncestors(fullSource);

        string stagingDir = fs.StagingDirectory;
        fs.EnsureDirectorySafe(stagingDir);

        string stagedPath = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            string sha256;
            long byteLength;

            using (var input = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (input.Length > options.MaxBlobBytes)
                {
                    throw new InvalidDataException($"Input file exceeds configured MaxBlobBytes ({options.MaxBlobBytes}).");
                }

                if (options.ComputeSha256 is not null)
                {
                    sha256 = InvokeCustomHasher(input, cancellationToken);
                    byteLength = input.Length;
                    string fastDest = fs.GetBlobPath(sha256);
                    fs.EnsureSafeStorePath(fastDest);
                    if (File.Exists(fastDest))
                    {
                        fs.RejectReparseAncestors(fullSource);
                        AssertExistingBlobMatches(fastDest, sha256, byteLength, cancellationToken);
                        return (sha256, byteLength);
                    }

                    input.Position = 0;
                    fs.EnsureSafeStorePath(stagedPath);
                    using var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
                    AssetContentFingerprint verifiedCopy = AssetContentHasher.ComputeAndCopy(
                        input,
                        output,
                        blobHashOptions,
                        cancellationToken);
                    if (!StringComparer.Ordinal.Equals(verifiedCopy.Digest, sha256) || verifiedCopy.Length != byteLength)
                    {
                        throw new InvalidDataException("Input file changed while staging into content-addressed storage.");
                    }

                    output.Flush(flushToDisk: true);
                }
                else
                {
                    fs.EnsureSafeStorePath(stagedPath);
                    using var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
                    AssetContentFingerprint copied = AssetContentHasher.ComputeAndCopy(
                        input,
                        output,
                        blobHashOptions,
                        cancellationToken);
                    sha256 = copied.Digest;
                    byteLength = copied.Length;
                    output.Flush(flushToDisk: true);
                }
            }

            fs.RejectReparseAncestors(fullSource);
            cancellationToken.ThrowIfCancellationRequested();

            string destination = fs.GetBlobPath(sha256);
            fs.EnsureSafeStorePath(destination);
            if (File.Exists(destination))
            {
                AssertExistingBlobMatches(destination, sha256, byteLength, cancellationToken);
                return (sha256, byteLength);
            }

            string shardDir = Path.GetDirectoryName(destination)!;
            fs.EnsureDirectorySafe(shardDir);

            try
            {
                File.Move(stagedPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                AssertExistingBlobMatches(destination, sha256, byteLength, cancellationToken);
            }

            return (sha256, byteLength);
        }
        finally
        {
            fs.TryDeleteStoreTempFile(stagedPath);
        }
    }

    private (string Sha256, long ByteLength) VerifyExistingBlobReference(
        string blobSha256,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        if (!VerifyBlobIntegrity(blobSha256, expectedLength, verifiedBlobs: null, cancellationToken))
        {
            throw new InvalidDataException(
                $"Referenced existing blob '{blobSha256}' is missing or failed integrity verification.");
        }

        return (blobSha256, expectedLength);
    }

    private void AssertExistingBlobMatches(
        string path,
        string expectedSha256,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        if (!VerifyBlobIntegrity(expectedSha256, expectedLength, verifiedBlobs: null, cancellationToken))
        {
            throw new InvalidDataException(
                $"Existing content-addressed object '{expectedSha256}' at '{Path.GetFileName(path)}' failed integrity verification and will not be silently overwritten.");
        }
    }

    private string ComputeBufferSha256(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        using MemoryStream stream = CreateReadOnlyMemoryStream(data);
        if (options.ComputeSha256 is not null)
        {
            return InvokeCustomHasher(stream, cancellationToken);
        }

        return AssetContentHasher.Compute(stream, blobHashOptions, cancellationToken).Digest;
    }

    private string InvokeCustomHasher(Stream stream, CancellationToken cancellationToken)
    {
        string digest = options.ComputeSha256!(stream, cancellationToken);
        if (!AssetContentFingerprint.IsValidSha256Hex(digest))
        {
            throw new InvalidDataException("Configured ComputeSha256 delegate returned a non-canonical SHA-256 digest.");
        }

        return digest;
    }

    private static MemoryStream CreateReadOnlyMemoryStream(ReadOnlyMemory<byte> data)
        => MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(data.ToArray(), writable: false);
}
