// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class AssetContentHasherTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "asset-hasher-tests-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public AssetContentHasherTests() => Directory.CreateDirectory(directory);

    [Fact]
    public void ComputeAndComputeFileMatchSha256ForNormalAndEmptyContent()
    {
        byte[] normal = CreateDeterministicBytes(1024);
        string normalPath = Path.Combine(directory, "normal.bin");
        File.WriteAllBytes(normalPath, normal);

        var expectedNormal = AssetContentFingerprint.CreateSha256(normal.LongLength, Convert.ToHexStringLower(SHA256.HashData(normal)));
        using (var stream = new MemoryStream(normal, writable: false))
            Assert.Equal(expectedNormal, AssetContentHasher.Compute(stream, cancellationToken: Token));
        Assert.Equal(expectedNormal, AssetContentHasher.ComputeFile(normalPath, cancellationToken: Token));
        using (var stream = new MemoryStream(normal, writable: false))
            Assert.True(AssetContentHasher.Verify(stream, expectedNormal, cancellationToken: Token));

        string emptyPath = Path.Combine(directory, "empty.bin");
        File.WriteAllBytes(emptyPath, []);
        var expectedEmpty = AssetContentFingerprint.CreateSha256(0, Convert.ToHexStringLower(SHA256.HashData([])));

        using (var emptyStream = new MemoryStream([], writable: false))
            Assert.Equal(expectedEmpty, AssetContentHasher.Compute(emptyStream, new AssetHashOptions { ExpectedLength = 0 }, Token));
        Assert.Equal(expectedEmpty, AssetContentHasher.ComputeFile(emptyPath, new AssetHashOptions { ExpectedLength = 0 }, Token));
        using (var emptyStream = new MemoryStream([], writable: false))
            Assert.True(AssetContentHasher.Verify(emptyStream, expectedEmpty, cancellationToken: Token));
    }

    [Theory]
    [InlineData(65535, AssetHashOptions.DefaultBufferSize)]
    [InlineData(65536, AssetHashOptions.DefaultBufferSize)]
    [InlineData(65537, AssetHashOptions.DefaultBufferSize)]
    [InlineData(131072, AssetHashOptions.DefaultBufferSize)]
    [InlineData(131089, AssetHashOptions.MinBufferSize)]
    [InlineData(65537, AssetHashOptions.MaxBufferSize)]
    public void ChunkBoundariesAround64KiBProduceExactSha256(int length, int bufferSize)
    {
        byte[] payload = CreateDeterministicBytes(length);
        string path = Path.Combine(directory, $"boundary-{length}-{bufferSize}.bin");
        File.WriteAllBytes(path, payload);

        var expected = AssetContentFingerprint.CreateSha256(payload.LongLength, Convert.ToHexStringLower(SHA256.HashData(payload)));
        var options = new AssetHashOptions { ExpectedLength = payload.LongLength, BufferSize = bufferSize };

        Assert.Equal(expected, AssetContentHasher.ComputeFile(path, options, Token));

        using var chunked = new ControlledReadStream(payload, maxBytesPerRead: 4093, canSeek: false);
        Assert.Equal(expected, AssetContentHasher.Compute(chunked, options, Token));

        using var verifyStream = new ControlledReadStream(payload, maxBytesPerRead: 251, canSeek: false);
        Assert.True(AssetContentHasher.Verify(verifyStream, expected, new AssetHashOptions { BufferSize = bufferSize }, Token));
    }

    [Fact]
    public void ComputeAndComputeFileRejectTruncatedInput()
    {
        byte[] payload = CreateDeterministicBytes(2048);
        string path = Path.Combine(directory, "truncated.bin");
        File.WriteAllBytes(path, payload);

        var options = new AssetHashOptions { ExpectedLength = payload.LongLength + 1 };

        using (var seekable = new MemoryStream(payload, writable: false))
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Compute(seekable, options, Token));

        using (var nonSeekable = new ControlledReadStream(payload, maxBytesPerRead: 512, canSeek: false))
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Compute(nonSeekable, options, Token));

        Assert.Throws<InvalidDataException>(() => AssetContentHasher.ComputeFile(path, options, Token));
    }

    [Fact]
    public void ComputeAndComputeFileRejectGrowingInputWithoutDrainingTail()
    {
        byte[] payload = CreateDeterministicBytes(70_000);
        string path = Path.Combine(directory, "growing.bin");
        File.WriteAllBytes(path, payload);

        var smallerExpected = new AssetHashOptions { ExpectedLength = 4096, BufferSize = AssetHashOptions.MinBufferSize };
        using (var stream = new ControlledReadStream(payload, maxBytesPerRead: 4096, canSeek: false))
        {
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Compute(stream, smallerExpected, Token));
            Assert.True(stream.TotalBytesDelivered <= 8192, $"Expected bounded read on growing stream, observed {stream.TotalBytesDelivered} bytes.");
        }

        Assert.Throws<InvalidDataException>(() => AssetContentHasher.ComputeFile(path, new AssetHashOptions { ExpectedLength = payload.LongLength - 1 }, Token));

        using (var oneByte = new MemoryStream([0x42], writable: false))
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Compute(oneByte, new AssetHashOptions { ExpectedLength = 0 }, Token));
    }

    [Fact]
    public void ComputeAndComputeFileRejectOversizedInput()
    {
        byte[] payload = CreateDeterministicBytes(10_000);
        string path = Path.Combine(directory, "oversized.bin");
        File.WriteAllBytes(path, payload);

        var exactLimit = new AssetHashOptions { MaxBytes = payload.LongLength };
        var expected = AssetContentFingerprint.CreateSha256(payload.LongLength, Convert.ToHexStringLower(SHA256.HashData(payload)));
        Assert.Equal(expected, AssetContentHasher.ComputeFile(path, exactLimit, Token));

        var tooSmall = new AssetHashOptions { MaxBytes = payload.LongLength - 1, BufferSize = AssetHashOptions.MinBufferSize };
        using (var stream = new ControlledReadStream(payload, maxBytesPerRead: 4096, canSeek: false))
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Compute(stream, tooSmall, Token));
        Assert.Throws<InvalidDataException>(() => AssetContentHasher.ComputeFile(path, tooSmall, Token));

        var impossibleExpectation = new AssetHashOptions { MaxBytes = 100, ExpectedLength = 101 };
        using (var stream = new MemoryStream(payload, writable: false))
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Compute(stream, impossibleExpectation, Token));
        Assert.Throws<InvalidDataException>(() => AssetContentHasher.ComputeFile(path, impossibleExpectation, Token));
    }

    [Fact]
    public void ComputeComputeFileAndVerifyHonorCancellationToken()
    {
        byte[] payload = CreateDeterministicBytes(16_384);
        string path = Path.Combine(directory, "cancel.bin");
        File.WriteAllBytes(path, payload);
        var expected = AssetContentFingerprint.CreateSha256(payload.LongLength, Convert.ToHexStringLower(SHA256.HashData(payload)));

        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            using var stream = new MemoryStream(payload, writable: false);
            Assert.Throws<OperationCanceledException>(() => AssetContentHasher.Compute(stream, cancellationToken: preCanceled.Token));
            Assert.Throws<OperationCanceledException>(() => AssetContentHasher.ComputeFile(path, cancellationToken: preCanceled.Token));
            Assert.Throws<OperationCanceledException>(() => AssetContentHasher.Verify(stream, expected, cancellationToken: preCanceled.Token));
        }

        using (var midStream = new CancellationTokenSource())
        using (var stream = new ControlledReadStream(payload, maxBytesPerRead: 4096, canSeek: false, onAfterRead: calls => { if (calls == 1) midStream.Cancel(); }))
        {
            Assert.Throws<OperationCanceledException>(() => AssetContentHasher.Compute(stream, new AssetHashOptions { BufferSize = AssetHashOptions.MinBufferSize }, midStream.Token));
            Assert.Equal(1, stream.ReadCalls);
        }

        using (var midVerify = new CancellationTokenSource())
        using (var stream = new ControlledReadStream(payload, maxBytesPerRead: 4096, canSeek: false, onAfterRead: calls => { if (calls == 1) midVerify.Cancel(); }))
        {
            Assert.Throws<OperationCanceledException>(() => AssetContentHasher.Verify(stream, expected, new AssetHashOptions { BufferSize = AssetHashOptions.MinBufferSize }, midVerify.Token));
            Assert.Equal(1, stream.ReadCalls);
        }
    }

    [Fact]
    public void ComputeFileRejectsReparsePointsByDefaultAndAllowsExplicitOptOut()
    {
        string targetDir = Path.Combine(directory, "target");
        Directory.CreateDirectory(targetDir);
        string realFile = Path.Combine(targetDir, "asset.bin");
        byte[] payload = CreateDeterministicBytes(4096);
        File.WriteAllBytes(realFile, payload);

        string reparseDir = Path.Combine(directory, "redirected");
        Directory.CreateDirectory(reparseDir);
        string redirectedFile = Path.Combine(reparseDir, "asset.bin");
        File.WriteAllBytes(redirectedFile, payload);
        string redirectedMissing = Path.Combine(reparseDir, "does-not-exist.bin");

        StringComparer pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string trimmedReparseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reparseDir));
        FileAttributes SimulatedReparseReader(string path)
        {
            FileAttributes attributes = File.GetAttributes(path);
            string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return pathComparer.Equals(trimmed, trimmedReparseDir)
                ? attributes | FileAttributes.ReparsePoint
                : attributes;
        }

        var defaultRejectOptions = new AssetHashOptions { FileAttributeReader = SimulatedReparseReader };

        var existingException = Assert.Throws<IOException>(() => AssetContentHasher.ComputeFile(redirectedFile, defaultRejectOptions, Token));
        Assert.IsNotType<FileNotFoundException>(existingException);

        // Missing target under a reparse directory must still fail on the pre-open reparse check rather than probing inside.
        var missingException = Assert.Throws<IOException>(() => AssetContentHasher.ComputeFile(redirectedMissing, defaultRejectOptions, Token));
        Assert.IsNotType<FileNotFoundException>(missingException);

        // Post-read TOCTOU reparse check catches a path that becomes a reparse point after the file was opened.
        int inspectedRedirectedDir = 0;
        var postReadToctouOptions = new AssetHashOptions
        {
            FileAttributeReader = path =>
            {
                FileAttributes attributes = File.GetAttributes(path);
                string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (pathComparer.Equals(trimmed, trimmedReparseDir) && ++inspectedRedirectedDir >= 2)
                    return attributes | FileAttributes.ReparsePoint;
                return attributes;
            },
        };
        var toctouException = Assert.Throws<IOException>(() => AssetContentHasher.ComputeFile(redirectedFile, postReadToctouOptions, Token));
        Assert.IsNotType<FileNotFoundException>(toctouException);
        Assert.True(inspectedRedirectedDir >= 2);

        var expected = AssetContentHasher.ComputeFile(realFile, defaultRejectOptions, Token);
        var optOut = AssetContentHasher.ComputeFile(
            redirectedFile,
            new AssetHashOptions { RejectReparsePoints = false, FileAttributeReader = SimulatedReparseReader },
            Token);
        Assert.Equal(expected, optOut);
    }

    [Fact]
    public void PublicHasherMatchesPmaProjectStoreManifestWithoutReflectionAndDetectsSameLengthSubstitution()
    {
        using var session = CreateSyntheticSession(out string modelPath, out string texturePath);
        AssetContentFingerprint modelFingerprint = AssetContentHasher.ComputeFile(modelPath, cancellationToken: Token);
        AssetContentFingerprint textureFingerprint = AssetContentHasher.ComputeFile(texturePath, cancellationToken: Token);

        string packagePath = Path.Combine(directory, "equivalence.pma");
        PmaProjectStore.Save(packagePath, session, cancellationToken: Token);

        using var archive = ZipFile.OpenRead(packagePath);
        JsonNode manifest;
        using (var manifestReader = new StreamReader(archive.GetEntry("manifest.json")!.Open()))
            manifest = JsonNode.Parse(manifestReader.ReadToEnd())!;

        var files = manifest["files"]!.AsArray();
        JsonNode modelEntry = files.Single(f => f!["path"]!.GetValue<string>().EndsWith("/model.pmx", StringComparison.Ordinal))!;
        JsonNode textureEntry = files.Single(f => f!["path"]!.GetValue<string>().EndsWith(".png", StringComparison.Ordinal))!;

        // Verify exact equivalence against PMA's recorded manifest digests without any private reflection on PmaProjectStore.Hash.
        Assert.Equal(textureFingerprint.Length, textureEntry["length"]!.GetValue<long>());
        Assert.Equal(textureFingerprint.Digest, textureEntry["sha256"]!.GetValue<string>());

        string modelBlobHash = modelEntry["sha256"]!.GetValue<string>();
        long modelBlobLength = modelEntry["length"]!.GetValue<long>();
        var packagedModelFingerprint = AssetContentFingerprint.CreateSha256(modelBlobLength, modelBlobHash);

        using (var modelBlobStream = archive.GetEntry("blobs/" + modelBlobHash)!.Open())
            Assert.True(AssetContentHasher.Verify(modelBlobStream, packagedModelFingerprint, cancellationToken: Token));
        using (var textureBlobStream = archive.GetEntry("blobs/" + textureFingerprint.Digest)!.Open())
            Assert.True(AssetContentHasher.Verify(textureBlobStream, textureFingerprint, cancellationToken: Token));

        // Original model source backup inside PMA must match the exact original source file fingerprint.
        string originalSourceLogicalPath = manifest["models"]!.AsArray().Single()!["originalSourcePath"]!.GetValue<string>();
        JsonNode originalSourceEntry = files.Single(f => f!["path"]!.GetValue<string>() == originalSourceLogicalPath)!;
        Assert.Equal(modelFingerprint.Length, originalSourceEntry["length"]!.GetValue<long>());
        Assert.Equal(modelFingerprint.Digest, originalSourceEntry["sha256"]!.GetValue<string>());

        // Same-name, same-length wrong asset (4E-04 scenario): identical Length, distinct SHA-256, rejected by Verify.
        byte[] originalBytes = File.ReadAllBytes(modelPath);
        byte[] wrongSameLength = (byte[])originalBytes.Clone();
        wrongSameLength[^1] ^= 0xFF;
        string substitutePath = Path.Combine(directory, "wrong-same-length.pmx");
        File.WriteAllBytes(substitutePath, wrongSameLength);

        AssetContentFingerprint substituteFingerprint = AssetContentHasher.ComputeFile(substitutePath, cancellationToken: Token);
        Assert.Equal(modelFingerprint.Length, substituteFingerprint.Length);
        Assert.NotEqual(modelFingerprint.Digest, substituteFingerprint.Digest);

        using (var substituteStream = File.OpenRead(substitutePath))
            Assert.False(AssetContentHasher.Verify(substituteStream, modelFingerprint, cancellationToken: Token));
    }

    [Fact]
    public void VerifyShortCircuitsSeekableLengthMismatchAndHandlesStreamOffsetsAndMismatches()
    {
        byte[] payload = CreateDeterministicBytes(1024);
        var expected = AssetContentFingerprint.CreateSha256(payload.LongLength, Convert.ToHexStringLower(SHA256.HashData(payload)));

        // Seekable stream with different length must short-circuit with zero reads.
        using (var longerSeekable = new ControlledReadStream(CreateDeterministicBytes(2048), maxBytesPerRead: 256, canSeek: true))
        {
            Assert.False(AssetContentHasher.Verify(longerSeekable, expected, cancellationToken: Token));
            Assert.Equal(0, longerSeekable.ReadCalls);
        }

        // Seekable stream starting at non-zero Position with matching tail succeeds.
        byte[] prefixed = [0xAA, 0xBB, 0xCC, .. payload];
        using (var offsetStream = new MemoryStream(prefixed, writable: false))
        {
            offsetStream.Position = 3;
            Assert.True(AssetContentHasher.Verify(offsetStream, expected, cancellationToken: Token));
        }

        // Seekable stream positioned past Length yields 0 remaining bytes and matches empty fingerprint.
        var emptyExpected = AssetContentFingerprint.CreateSha256(0, Convert.ToHexStringLower(SHA256.HashData([])));
        using (var pastEnd = new MemoryStream(payload, writable: false))
        {
            pastEnd.Position = payload.LongLength + 10;
            Assert.True(AssetContentHasher.Verify(pastEnd, emptyExpected, cancellationToken: Token));
        }

        // Seekable stream lying about Length (shorter actual data) still fails verification.
        using (var lyingShort = new ControlledReadStream(payload[..512], maxBytesPerRead: 256, canSeek: true, reportedLengthOverride: payload.LongLength))
            Assert.False(AssetContentHasher.Verify(lyingShort, expected, cancellationToken: Token));

        // Non-seekable stream with extra bytes returns false without draining the rest of the stream.
        using (var longerNonSeekable = new ControlledReadStream(CreateDeterministicBytes(32_768), maxBytesPerRead: 1024, canSeek: false))
        {
            Assert.False(AssetContentHasher.Verify(longerNonSeekable, expected, new AssetHashOptions { BufferSize = AssetHashOptions.MinBufferSize }, Token));
            Assert.True(longerNonSeekable.TotalBytesDelivered <= 4096);
        }

        // Non-seekable stream with a single flipped bit returns false.
        byte[] flipped = (byte[])payload.Clone();
        flipped[512] ^= 0x01;
        using (var flippedStream = new ControlledReadStream(flipped, maxBytesPerRead: 256, canSeek: false))
            Assert.False(AssetContentHasher.Verify(flippedStream, expected, cancellationToken: Token));

        // Conflicting ExpectedLength option returns false; ExpectedLength > MaxBytes throws InvalidDataException.
        using (var validStream = new MemoryStream(payload, writable: false))
            Assert.False(AssetContentHasher.Verify(validStream, expected, new AssetHashOptions { ExpectedLength = payload.LongLength + 1 }, Token));
        using (var validStream = new MemoryStream(payload, writable: false))
            Assert.Throws<InvalidDataException>(() => AssetContentHasher.Verify(validStream, expected, new AssetHashOptions { MaxBytes = payload.LongLength - 1 }, Token));
        using (var validStream = new MemoryStream(payload, writable: false))
            Assert.Throws<ArgumentException>(() => AssetContentHasher.Verify(validStream, default, cancellationToken: Token));
    }

    [Fact]
    public void FingerprintAndOptionsValidateContracts()
    {
        string validHex = new('a', 64);
        var fp1 = AssetContentFingerprint.CreateSha256(42, validHex);
        var fp2 = new AssetContentFingerprint("sha256", 42, validHex);
        Assert.Equal(fp1, fp2);
        Assert.True(AssetContentFingerprint.IsValidSha256Hex(validHex));

        Assert.False(AssetContentFingerprint.IsValidSha256Hex(null));
        Assert.False(AssetContentFingerprint.IsValidSha256Hex(""));
        Assert.False(AssetContentFingerprint.IsValidSha256Hex(new('A', 64)));
        Assert.False(AssetContentFingerprint.IsValidSha256Hex(new('a', 63)));
        Assert.False(AssetContentFingerprint.IsValidSha256Hex(new('a', 65)));
        Assert.False(AssetContentFingerprint.IsValidSha256Hex(new('g', 64)));
        Assert.True(AssetContentFingerprint.TryNormalizeSha256Hex(new('A', 64), out string? normalizedUpper));
        Assert.Equal(validHex, normalizedUpper);
        Assert.False(AssetContentFingerprint.TryNormalizeSha256Hex("not-hex", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => fp1 with { Length = -1 });
        Assert.Throws<ArgumentException>(() => fp1 with { Digest = "NOTHEX" });
        Assert.Throws<ArgumentException>(() => fp1 with { Algorithm = "SHA-256" });

        Assert.Throws<ArgumentException>(() => new AssetContentFingerprint("sha512", 1, validHex));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetContentFingerprint.CreateSha256(-1, validHex));
        Assert.Throws<ArgumentException>(() => AssetContentFingerprint.CreateSha256(1, new('A', 64)));

        using var stream = new MemoryStream([1, 2, 3], writable: false);
        Assert.Throws<ArgumentNullException>(() => AssetContentHasher.Compute(null!, cancellationToken: Token));
        Assert.Throws<ArgumentNullException>(() => AssetContentHasher.Verify(null!, fp1, cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => AssetContentHasher.Compute(new NonReadableStream(), cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => AssetContentHasher.Verify(new NonReadableStream(), fp1, cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => AssetContentHasher.ComputeFile("   ", cancellationToken: Token));

        Assert.Throws<ArgumentOutOfRangeException>(() => AssetContentHasher.Compute(stream, new AssetHashOptions { MaxBytes = 0 }, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetContentHasher.Compute(stream, new AssetHashOptions { MaxBytes = -5 }, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetContentHasher.Compute(stream, new AssetHashOptions { ExpectedLength = -1 }, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetContentHasher.Compute(stream, new AssetHashOptions { BufferSize = AssetHashOptions.MinBufferSize - 1 }, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssetContentHasher.Compute(stream, new AssetHashOptions { BufferSize = AssetHashOptions.MaxBufferSize + 1 }, Token));
    }

    private SceneProjectSession CreateSyntheticSession(out string modelPath, out string texturePath)
    {
        var template = PmmMotionAdapterTests.Pmx(["root"]);
        var model = new PmxModel
        {
            Header = template.Header,
            Name = "dancer",
            EnglishName = "",
            Comment = "synthetic-4e-phase1",
            EnglishComment = "",
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(p => new PmxVertex
            {
                Position = p,
                Normal = Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0],
                EdgeScale = 1,
            }).ToArray(),
            Faces = [new(0, 1, 2)],
            Textures = ["texture.png"],
            Materials =
            [
                new()
                {
                    Name = "mat",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 1,
                    DrawMode = PmxDrawModeFlags.None,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 3,
                },
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = [],
        };

        modelPath = Path.Combine(directory, "dancer.pmx");
        texturePath = Path.Combine(directory, "texture.png");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(texturePath, CreateDeterministicBytes(128));

        var rest = new OriginalFrameScene(
            PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));

        var layout = new SceneCompositionEditor();
        var actor = layout.Add("dancer", modelPath, ModelRole.Character, rest);
        var lights = new SceneLightingEditor();
        var motion = SceneMotionAsset.FromMotion(new() { BoneKeyframes = [new() { BoneName = "root" }] });

        return new(
            layout,
            lights,
            [new(actor.Id, model, motion.Motion, PhysicsEnabled: false, Asset: motion)],
            new NoPhysics(),
            new(),
            initialFrame: 0,
            cancellationToken: Token);
    }

    private static byte[] CreateDeterministicBytes(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 31 + 17) & 0xFF);
        return data;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private sealed class ControlledReadStream(
        byte[] data,
        int maxBytesPerRead,
        bool canSeek,
        long? reportedLengthOverride = null,
        Action<int>? onAfterRead = null) : Stream
    {
        private int position;

        public int ReadCalls { get; private set; }
        public long TotalBytesDelivered { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => canSeek;
        public override bool CanWrite => false;
        public override long Length => canSeek ? (reportedLengthOverride ?? data.LongLength) : throw new NotSupportedException();
        public override long Position
        {
            get => canSeek ? position : throw new NotSupportedException();
            set => position = canSeek ? checked((int)value) : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            int remaining = data.Length - position;
            int toCopy = Math.Min(Math.Min(count, maxBytesPerRead), remaining);
            if (toCopy > 0)
            {
                Buffer.BlockCopy(data, position, buffer, offset, toCopy);
                position += toCopy;
                TotalBytesDelivered += toCopy;
            }
            onAfterRead?.Invoke(ReadCalls);
            return toCopy;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NonReadableStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item) => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new InvalidOperationException();
    }
}
