// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Security.Cryptography;

namespace Yukiori.Application.Assets;

/// <summary>Streams a readable asset input and computes its content fingerprint without full-file buffering.</summary>
public delegate AssetFingerprintRecord AssetStreamFingerprintDelegate(Stream stream, CancellationToken cancellationToken = default);

/// <summary>Optional domain-level asset identity check used to distinguish local edits from substituted files.</summary>
public enum AssetIdentityProbeOutcome
{
    Unknown,
    SameAssetIdentity,
    SubstitutedAsset
}

public delegate AssetIdentityProbeOutcome AssetIdentityProbeDelegate(
    ExternalAssetBinding binding,
    string resolvedPath,
    AssetFingerprintRecord observedFingerprint,
    CancellationToken cancellationToken = default);

/// <summary>Optional semantic equivalence check so byte-different semantically equivalent inputs are not misclassified.</summary>
public delegate bool AssetSemanticEquivalenceDelegate(
    ExternalAssetBinding binding,
    string resolvedPath,
    AssetFingerprintRecord observedFingerprint,
    CancellationToken cancellationToken = default);

public enum AssetChangeState
{
    Unchanged,
    LocallyModified,
    Missing,
    SubstitutedMismatch
}

public sealed record AssetChangeDetectionOptions
{
    public const long DefaultMaxFileBytes = 10L * 1024 * 1024 * 1024;

    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    public bool RejectReparsePoints { get; init; } = true;

    /// <summary>When true, a same-length SHA-256 mismatch without an explicit SameAssetIdentity probe is flagged as SubstitutedMismatch even if AllowLocalModification is set.</summary>
    public bool FlagSameLengthMismatchAsSubstitution { get; init; } = true;

    public AssetIdentityProbeDelegate? IdentityProbe { get; init; }

    public AssetSemanticEquivalenceDelegate? SemanticEquivalenceCheck { get; init; }
}

public sealed record AssetChangeDetectionResult(
    StableAssetId AssetId,
    string ResolvedPath,
    AssetChangeState State,
    AssetFingerprintRecord ExpectedFingerprint,
    AssetFingerprintRecord? ObservedFingerprint,
    bool IsSemanticallyEquivalent,
    bool IsSameLengthHashMismatch,
    string DiagnosticMessage)
{
    public bool CanLoadDirectly => State == AssetChangeState.Unchanged;
}

public sealed record AssetChangeReport(IReadOnlyList<AssetChangeDetectionResult> Results)
{
    public int UnchangedCount => Results.Count(r => r.State == AssetChangeState.Unchanged);
    public int LocallyModifiedCount => Results.Count(r => r.State == AssetChangeState.LocallyModified);
    public int MissingCount => Results.Count(r => r.State == AssetChangeState.Missing);
    public int SubstitutedMismatchCount => Results.Count(r => r.State == AssetChangeState.SubstitutedMismatch);
    public bool HasBlockingIssues => Results.Any(r => !r.CanLoadDirectly);
}

public sealed class ExternalAssetVerificationException : IOException
{
    public StableAssetId AssetId { get; }
    public AssetChangeState State { get; }
    public string ResolvedPath { get; }
    public AssetChangeDetectionResult DetectionResult { get; }

    public ExternalAssetVerificationException(AssetChangeDetectionResult detectionResult)
        : base($"External asset '{detectionResult.AssetId}' failed pre-load verification ({detectionResult.State}): {detectionResult.DiagnosticMessage}")
    {
        ArgumentNullException.ThrowIfNull(detectionResult);
        AssetId = detectionResult.AssetId;
        State = detectionResult.State;
        ResolvedPath = detectionResult.ResolvedPath;
        DetectionResult = detectionResult;
    }
}

/// <summary>Detects local modifications, missing files, and substituted mismatches for externally referenced assets using an injected streaming hash delegate.</summary>
public sealed class AssetChangeDetector
{
    private const int StreamBufferSize = 64 * 1024;
    private readonly AssetStreamFingerprintDelegate streamHasher;
    private readonly AssetChangeDetectionOptions options;

    public AssetChangeDetectionOptions Options => options;

    public AssetChangeDetector(
        AssetStreamFingerprintDelegate? streamHasher = null,
        AssetChangeDetectionOptions? options = null)
    {
        this.streamHasher = streamHasher ?? ComputeStreamingSha256;
        this.options = options ?? new AssetChangeDetectionOptions();
        if (this.options.MaxFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFileBytes must be positive.");
    }

    /// <summary>Default streaming SHA-256 fingerprinter using IncrementalHash with bounded pooled buffer allocation.</summary>
    public static AssetFingerprintRecord ComputeStreamingSha256(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("Asset fingerprint stream must be readable.", nameof(stream));

        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            long totalBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    break;
                incremental.AppendData(buffer, 0, read);
                totalBytes += read;
            }
            cancellationToken.ThrowIfCancellationRequested();
            string sha256 = Convert.ToHexStringLower(incremental.GetHashAndReset());
            return AssetFingerprintRecord.FromSha256(totalBytes, sha256);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public AssetFingerprintRecord ComputeFileFingerprint(string path, CancellationToken cancellationToken = default)
        => ComputeFileFingerprintInternal(path, stopAtDirectory: null, cancellationToken);

    internal AssetFingerprintRecord ComputeFileFingerprintInternal(
        string path,
        string? stopAtDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = ExternalAssetPathSafety.ResolveBindingPath(path, baseDirectory: null);
        if (options.RejectReparsePoints)
            ExternalAssetPathSafety.RejectReparsePoints(fullPath, stopAtDirectory);

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long declaredLength = stream.Length;
        if (declaredLength > options.MaxFileBytes)
            throw new InvalidDataException($"External asset '{fullPath}' exceeds maximum allowed byte budget ({options.MaxFileBytes} bytes).");

        using var boundedStream = new BoundedReadStream(stream, options.MaxFileBytes);
        AssetFingerprintRecord? observed = streamHasher(boundedStream, cancellationToken);
        if (observed is null)
            throw new InvalidOperationException("Injected asset stream hash delegate returned null.");
        observed.Validate();
        if (observed.Length > options.MaxFileBytes)
            throw new InvalidDataException($"Observed asset length ({observed.Length} bytes) exceeds configured budget ({options.MaxFileBytes} bytes).");
        if (observed.Length != declaredLength || stream.Length != declaredLength)
            throw new InvalidDataException($"External asset '{fullPath}' changed length while hashing (declared={declaredLength}, hashed={observed.Length}).");

        if (options.RejectReparsePoints)
            ExternalAssetPathSafety.RejectReparsePoints(fullPath, stopAtDirectory);

        return observed;
    }

    public AssetChangeDetectionResult Detect(
        ExternalAssetBinding binding,
        string? baseDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        binding.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        string resolvedPath = ExternalAssetPathSafety.ResolveBindingPath(binding.SourcePath, baseDirectory);
        string? stopAtDirectory = ExternalAssetPathSafety.ResolveTrustedStopDirectory(resolvedPath, baseDirectory);
        if (options.RejectReparsePoints)
            ExternalAssetPathSafety.RejectReparsePoints(resolvedPath, stopAtDirectory);

        if (!File.Exists(resolvedPath))
        {
            string reason = Directory.Exists(resolvedPath)
                ? "Bound path points to a directory instead of a file."
                : "Bound external asset file does not exist.";
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.Missing,
                binding.ExpectedFingerprint,
                ObservedFingerprint: null,
                IsSemanticallyEquivalent: false,
                IsSameLengthHashMismatch: false,
                DiagnosticMessage: reason);
        }

        AssetFingerprintRecord observed;
        try
        {
            observed = ComputeFileFingerprintInternal(resolvedPath, stopAtDirectory, cancellationToken);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.Missing,
                binding.ExpectedFingerprint,
                ObservedFingerprint: null,
                IsSemanticallyEquivalent: false,
                IsSameLengthHashMismatch: false,
                DiagnosticMessage: "Bound external asset file disappeared before fingerprinting completed.");
        }
        if (observed.Matches(binding.ExpectedFingerprint))
        {
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.Unchanged,
                binding.ExpectedFingerprint,
                observed,
                IsSemanticallyEquivalent: false,
                IsSameLengthHashMismatch: false,
                DiagnosticMessage: "Asset content matches expected fingerprint.");
        }

        if (options.SemanticEquivalenceCheck is not null
            && options.SemanticEquivalenceCheck(binding, resolvedPath, observed, cancellationToken))
        {
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.Unchanged,
                binding.ExpectedFingerprint,
                observed,
                IsSemanticallyEquivalent: true,
                IsSameLengthHashMismatch: false,
                DiagnosticMessage: "Asset bytes differ but passed configured semantic equivalence check.");
        }

        bool sameLengthMismatch = observed.Length == binding.ExpectedFingerprint.Length;
        if (!binding.AllowLocalModification)
        {
            string message = sameLengthMismatch
                ? "Same-length content hash mismatch detected on strict external binding; possible substituted wrong file."
                : $"Content fingerprint mismatch detected on strict external binding (expected {binding.ExpectedFingerprint.Length} bytes, observed {observed.Length} bytes).";
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.SubstitutedMismatch,
                binding.ExpectedFingerprint,
                observed,
                IsSemanticallyEquivalent: false,
                IsSameLengthHashMismatch: sameLengthMismatch,
                DiagnosticMessage: message);
        }

        AssetIdentityProbeOutcome probeOutcome = options.IdentityProbe?.Invoke(binding, resolvedPath, observed, cancellationToken)
            ?? AssetIdentityProbeOutcome.Unknown;

        if (probeOutcome == AssetIdentityProbeOutcome.SubstitutedAsset)
        {
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.SubstitutedMismatch,
                binding.ExpectedFingerprint,
                observed,
                IsSemanticallyEquivalent: false,
                IsSameLengthHashMismatch: sameLengthMismatch,
                DiagnosticMessage: "Identity probe rejected the modified file as a substituted asset.");
        }

        if (sameLengthMismatch && options.FlagSameLengthMismatchAsSubstitution && probeOutcome != AssetIdentityProbeOutcome.SameAssetIdentity)
        {
            return new AssetChangeDetectionResult(
                binding.AssetId,
                resolvedPath,
                AssetChangeState.SubstitutedMismatch,
                binding.ExpectedFingerprint,
                observed,
                IsSemanticallyEquivalent: false,
                IsSameLengthHashMismatch: true,
                DiagnosticMessage: "Same-length hash mismatch detected without verified asset identity; intercepted as substituted mismatch.");
        }

        return new AssetChangeDetectionResult(
            binding.AssetId,
            resolvedPath,
            AssetChangeState.LocallyModified,
            binding.ExpectedFingerprint,
            observed,
            IsSemanticallyEquivalent: false,
            IsSameLengthHashMismatch: sameLengthMismatch,
            DiagnosticMessage: $"External asset was modified locally on disk (expected {binding.ExpectedFingerprint.Length} bytes, observed {observed.Length} bytes).");
    }

    public AssetChangeReport DetectAll(
        ExternalAssetManifest manifest,
        string? baseDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.Validate();
        var results = new AssetChangeDetectionResult[manifest.Bindings.Count];
        for (int i = 0; i < manifest.Bindings.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[i] = Detect(manifest.Bindings[i], baseDirectory, cancellationToken);
        }
        return new AssetChangeReport(Array.AsReadOnly(results));
    }

    /// <summary>Verifies an external binding before loading and throws ExternalAssetVerificationException on Missing, SubstitutedMismatch, or disallowed LocallyModified states.</summary>
    public AssetChangeDetectionResult VerifyBeforeLoad(
        ExternalAssetBinding binding,
        string? baseDirectory = null,
        bool allowLocallyModified = false,
        CancellationToken cancellationToken = default)
    {
        AssetChangeDetectionResult result = Detect(binding, baseDirectory, cancellationToken);
        if (result.State == AssetChangeState.Unchanged)
            return result;
        if (result.State == AssetChangeState.LocallyModified && allowLocallyModified)
            return result;
        throw new ExternalAssetVerificationException(result);
    }

    /// <summary>Guards a model or asset loader callback so substituted or missing files are intercepted before the loader is ever invoked.</summary>
    public T ExecuteGuardedLoad<T>(
        ExternalAssetBinding binding,
        Func<string, T> loader,
        string? baseDirectory = null,
        bool allowLocallyModified = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loader);
        AssetChangeDetectionResult verified = VerifyBeforeLoad(binding, baseDirectory, allowLocallyModified, cancellationToken);
        return loader(verified.ResolvedPath);
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long totalRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException("Bounded asset fingerprint stream is read-only.");

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Bounded asset fingerprint stream is read-only.");

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
                return 0;

            long remaining = maxBytes - totalRead;
            if (remaining <= 0)
            {
                Span<byte> probe = stackalloc byte[1];
                if (inner.Read(probe) > 0)
                    throw new InvalidDataException($"External asset stream exceeded maximum allowed byte budget ({maxBytes} bytes) while reading.");
                return 0;
            }

            int allowed = (int)Math.Min(buffer.Length, remaining);
            int read = inner.Read(buffer[..allowed]);
            totalRead += read;
            return read;
        }

        public override int ReadByte()
        {
            Span<byte> single = stackalloc byte[1];
            return Read(single) == 0 ? -1 : single[0];
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
                return 0;

            long remaining = maxBytes - totalRead;
            if (remaining <= 0)
            {
                byte[] probe = ArrayPool<byte>.Shared.Rent(1);
                try
                {
                    if (await inner.ReadAsync(probe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) > 0)
                        throw new InvalidDataException($"External asset stream exceeded maximum allowed byte budget ({maxBytes} bytes) while reading.");
                    return 0;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(probe);
                }
            }

            int allowed = (int)Math.Min(buffer.Length, remaining);
            int read = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            totalRead += read;
            return read;
        }
    }
}
