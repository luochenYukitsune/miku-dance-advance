// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Yukiori.Application;

/// <summary>Immutable normalized content fingerprint consisting of canonical algorithm identifier, exact byte length,
/// and 64-character lowercase SHA-256 hexadecimal digest.</summary>
public readonly record struct AssetContentFingerprint
{
    public const string Sha256Algorithm = "sha256";
    public const int Sha256HexLength = 64;

    private readonly string? algorithm;
    private readonly long length;
    private readonly string? digest;

    [JsonRequired]
    public string Algorithm
    {
        get => algorithm ?? string.Empty;
        init => algorithm = ValidateAlgorithm(value, nameof(value));
    }

    [JsonRequired]
    public long Length
    {
        get => length;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            length = value;
        }
    }

    [JsonRequired]
    public string Digest
    {
        get => digest ?? string.Empty;
        init => digest = ValidateDigest(value, nameof(value));
    }

    [JsonConstructor]
    public AssetContentFingerprint(string algorithm, long length, string digest)
    {
        this.algorithm = ValidateAlgorithm(algorithm, nameof(algorithm));
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        this.length = length;
        this.digest = ValidateDigest(digest, nameof(digest));
    }

    internal bool IsValid =>
        string.Equals(algorithm, Sha256Algorithm, StringComparison.Ordinal)
        && length >= 0
        && IsValidSha256Hex(digest);

    public void Validate()
    {
        _ = ValidateAlgorithm(algorithm, nameof(Algorithm));
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _ = ValidateDigest(digest, nameof(Digest));
    }

    private static string ValidateAlgorithm(string? value, string paramName)
    {
        if (!string.Equals(value, Sha256Algorithm, StringComparison.Ordinal))
            throw new ArgumentException($"Unsupported fingerprint algorithm '{value}'. Only '{Sha256Algorithm}' is supported.", paramName);
        return Sha256Algorithm;
    }

    private static string ValidateDigest(string? value, string paramName)
    {
        if (!IsValidSha256Hex(value))
            throw new ArgumentException("SHA-256 digest must be 64 lowercase hexadecimal characters.", paramName);
        return value!;
    }

    public bool Matches(AssetContentFingerprint other)
        => IsValid && other.IsValid && Equals(other);

    public static AssetContentFingerprint CreateSha256(long length, string sha256Hex)
        => new(Sha256Algorithm, length, sha256Hex);

    public static bool IsValidSha256Hex(string? value)
    {
        if (value is not { Length: Sha256HexLength })
            return false;

        foreach (char c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }

        return true;
    }

    public static bool TryNormalizeSha256Hex(string? value, [NotNullWhen(true)] out string? normalized)
    {
        if (value is not { Length: Sha256HexLength })
        {
            normalized = null;
            return false;
        }

        bool hasUpper = false;
        foreach (char c in value)
        {
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
                continue;
            if (c is >= 'A' and <= 'F')
            {
                hasUpper = true;
                continue;
            }
            normalized = null;
            return false;
        }

        if (!hasUpper)
        {
            normalized = value;
            return true;
        }

        Span<char> lower = stackalloc char[Sha256HexLength];
        for (int i = 0; i < Sha256HexLength; i++)
        {
            char c = value[i];
            lower[i] = c is >= 'A' and <= 'F' ? (char)(c + ('a' - 'A')) : c;
        }
        normalized = new string(lower);
        return true;
    }
}

/// <summary>Safety and buffering configuration for streaming asset hashing and file inspection.</summary>
public sealed record AssetHashOptions
{
    public const long DefaultMaxBytes = 256L * 1024 * 1024;
    public const int MinBufferSize = 4 * 1024;
    public const int DefaultBufferSize = 64 * 1024;
    public const int MaxBufferSize = 1024 * 1024;

    internal static AssetHashOptions Default { get; } = new();

    internal static AssetHashOptions UnboundedStream { get; } = new()
    {
        MaxBytes = long.MaxValue,
        BufferSize = DefaultBufferSize,
    };

    /// <summary>Maximum allowed byte count for a single asset. Defaults to 256 MiB.</summary>
    public long MaxBytes { get; init; } = DefaultMaxBytes;

    /// <summary>Optional exact byte length assertion. When set, the stream must yield exactly this many bytes.</summary>
    public long? ExpectedLength { get; init; }

    /// <summary>When hashing by path, reject reparse points and symbolic links across the full path chain before and after reading.</summary>
    public bool RejectReparsePoints { get; init; } = true;

    /// <summary>Optional custom file-attribute reader used when inspecting paths for reparse points.
    /// Defaults to <see cref="File.GetAttributes(string)"/> when null.</summary>
    public Func<string, FileAttributes>? FileAttributeReader { get; init; }

    /// <summary>Streaming chunk buffer size in bytes, bounded to [4 KiB, 1 MiB]. Defaults to 64 KiB.</summary>
    public int BufferSize { get; init; } = DefaultBufferSize;

    internal void Validate()
    {
        if (MaxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxBytes), MaxBytes, "Maximum byte limit must be positive.");
        if (ExpectedLength is < 0)
            throw new ArgumentOutOfRangeException(nameof(ExpectedLength), ExpectedLength, "Expected length cannot be negative.");
        if (BufferSize is < MinBufferSize or > MaxBufferSize)
            throw new ArgumentOutOfRangeException(nameof(BufferSize), BufferSize, $"Buffer size must be between {MinBufferSize} and {MaxBufferSize} bytes.");
    }
}

/// <summary>Controlled streaming SHA-256 asset fingerprinting service with bounded memory, exact length enforcement,
/// cancellation support, and before/after reparse-point checks.</summary>
public static class AssetContentHasher
{
    private enum StreamReadStatus
    {
        Ok,
        ExceededMaxBytes,
        ExceededExpectedLength,
        ShortOfExpectedLength,
    }

    /// <summary>Computes a SHA-256 content fingerprint directly from an in-memory byte span.</summary>
    public static AssetContentFingerprint Compute(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        return AssetContentFingerprint.CreateSha256(data.Length, Convert.ToHexStringLower(digest));
    }

    /// <summary>Computes a bounded streaming SHA-256 fingerprint from an open readable stream.</summary>
    public static AssetContentFingerprint Compute(
        Stream input,
        AssetHashOptions? options = null,
        CancellationToken cancellationToken = default)
        => ComputeAndCopy(input, output: null, options, cancellationToken);

    /// <summary>Opens a local file with <see cref="FileShare.Read"/>, checks reparse points before and after reading when enabled,
    /// enforces exact file length throughout the read, and computes its SHA-256 fingerprint.</summary>
    public static AssetContentFingerprint ComputeFile(
        string path,
        AssetHashOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        AssetHashOptions effective = options ?? AssetHashOptions.Default;
        effective.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (effective.ExpectedLength is long expectedBeforeOpen && expectedBeforeOpen > effective.MaxBytes)
            throw new InvalidDataException($"Expected asset length ({expectedBeforeOpen} bytes) exceeds the configured limit ({effective.MaxBytes} bytes).");

        string fullPath = Path.GetFullPath(path);
        if (effective.RejectReparsePoints)
            AssetPathSafety.RejectReparsePoints(fullPath, stopAtDirectory: null, effective.FileAttributeReader);

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long fileLength = stream.Length;
        if (fileLength > effective.MaxBytes)
            throw new InvalidDataException($"Asset file exceeds the configured limit of {effective.MaxBytes} bytes: {fullPath}");
        if (effective.ExpectedLength is long expected && fileLength != expected)
            throw new InvalidDataException($"Asset file length ({fileLength} bytes) does not match expected length ({expected} bytes): {fullPath}");

        AssetContentFingerprint fingerprint = ComputeExactOrThrow(
            stream,
            output: null,
            effective.MaxBytes,
            expectedLength: fileLength,
            effective.BufferSize,
            cancellationToken);

        if (effective.RejectReparsePoints)
            AssetPathSafety.RejectReparsePoints(fullPath, stopAtDirectory: null, effective.FileAttributeReader);

        return fingerprint;
    }

    /// <summary>Verifies whether an open readable stream matches an expected content fingerprint,
    /// short-circuiting on seekable length mismatches and bounding reads to the expected length.</summary>
    public static bool Verify(
        Stream input,
        AssetContentFingerprint expected,
        AssetHashOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead)
            throw new ArgumentException("Input stream must be readable.", nameof(input));
        if (!expected.IsValid)
            throw new ArgumentException("Expected fingerprint must be initialized with algorithm 'sha256', non-negative length, and a 64-character lowercase hexadecimal digest.", nameof(expected));

        AssetHashOptions effective = options ?? AssetHashOptions.Default;
        effective.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (expected.Length > effective.MaxBytes)
            throw new InvalidDataException($"Expected asset length ({expected.Length} bytes) exceeds the configured limit ({effective.MaxBytes} bytes).");
        if (effective.ExpectedLength is long optionLength && optionLength != expected.Length)
            return false;

        if (input.CanSeek)
        {
            long remaining = Math.Max(0L, input.Length - input.Position);
            if (remaining != expected.Length)
                return false;
        }

        StreamReadStatus status = TryComputeCore(
            input,
            output: null,
            effective.MaxBytes,
            expected.Length,
            effective.BufferSize,
            cancellationToken,
            out AssetContentFingerprint actual,
            out _);

        return status == StreamReadStatus.Ok && actual == expected;
    }

    internal static AssetContentFingerprint ComputeAndCopy(
        Stream input,
        Stream? output,
        AssetHashOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead)
            throw new ArgumentException("Input stream must be readable.", nameof(input));
        if (output is not null && !output.CanWrite)
            throw new ArgumentException("Output stream must be writable.", nameof(output));

        AssetHashOptions effective = options ?? AssetHashOptions.Default;
        effective.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (effective.ExpectedLength is long expected && expected > effective.MaxBytes)
            throw new InvalidDataException($"Expected asset length ({expected} bytes) exceeds the configured limit ({effective.MaxBytes} bytes).");

        return ComputeExactOrThrow(input, output, effective.MaxBytes, effective.ExpectedLength, effective.BufferSize, cancellationToken);
    }

    private static AssetContentFingerprint ComputeExactOrThrow(
        Stream input,
        Stream? output,
        long maxBytes,
        long? expectedLength,
        int bufferSize,
        CancellationToken cancellationToken)
    {
        StreamReadStatus status = TryComputeCore(
            input,
            output,
            maxBytes,
            expectedLength,
            bufferSize,
            cancellationToken,
            out AssetContentFingerprint fingerprint,
            out long bytesRead);

        return status switch
        {
            StreamReadStatus.Ok => fingerprint,
            StreamReadStatus.ExceededExpectedLength => throw new InvalidDataException(
                $"Asset input grew beyond its expected length of {expectedLength!.Value} bytes."),
            StreamReadStatus.ExceededMaxBytes => throw new InvalidDataException(
                $"Asset input exceeds the configured limit of {maxBytes} bytes."),
            StreamReadStatus.ShortOfExpectedLength => throw new InvalidDataException(
                $"Asset input length ({bytesRead} bytes) does not match expected length ({expectedLength!.Value} bytes)."),
            _ => throw new InvalidOperationException($"Unexpected stream read status: {status}."),
        };
    }

    private static StreamReadStatus TryComputeCore(
        Stream input,
        Stream? output,
        long maxBytes,
        long? expectedLength,
        int bufferSize,
        CancellationToken cancellationToken,
        out AssetContentFingerprint fingerprint,
        out long bytesRead)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long upperBound = expectedLength.HasValue ? Math.Min(maxBytes, expectedLength.Value) : maxBytes;
        long totalRead = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, bufferSize);
                if (count == 0)
                    break;
                if (count > upperBound - totalRead)
                {
                    fingerprint = default;
                    bytesRead = totalRead;
                    return expectedLength.HasValue && expectedLength.Value <= maxBytes
                        ? StreamReadStatus.ExceededExpectedLength
                        : StreamReadStatus.ExceededMaxBytes;
                }

                totalRead += count;
                hash.AppendData(buffer, 0, count);
                output?.Write(buffer, 0, count);
            }

            if (expectedLength.HasValue && totalRead != expectedLength.Value)
            {
                fingerprint = default;
                bytesRead = totalRead;
                return StreamReadStatus.ShortOfExpectedLength;
            }

            cancellationToken.ThrowIfCancellationRequested();
            bytesRead = totalRead;
            fingerprint = AssetContentFingerprint.CreateSha256(totalRead, Convert.ToHexStringLower(hash.GetHashAndReset()));
            return StreamReadStatus.Ok;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
