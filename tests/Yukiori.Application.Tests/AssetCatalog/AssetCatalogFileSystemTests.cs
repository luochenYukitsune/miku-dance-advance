// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Text;
using Xunit;
using Yukiori.Application.AssetCatalog;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class AssetCatalogFileSystemTests
{
    // === Group 01: NIST SHA-256 vectors, 64 KiB streaming boundary, and TOCTOU verification ===

    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")]
    [InlineData("abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu", "cf5b16a778af8380036ce59e7b0492370b249b11e8f07a51afac45037afee9d1")]
    public void Group01_NistSha256VectorsMatchExactlyViaStreamingAndBytes(string asciiInput, string expectedHex)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(asciiInput);
        Assert.Equal(expectedHex, AssetCatalogFileSystem.ComputeBytesSha256Hex(bytes));

        using var ms = new MemoryStream(bytes, writable: false);
        AssetContentDigest digest = AssetCatalogFileSystem.ComputeStreamDigest(ms, expectedLength: bytes.Length, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AssetContentDigest.Sha256Algorithm, digest.Algorithm);
        Assert.Equal(bytes.LongLength, digest.ByteLength);
        Assert.Equal(expectedHex, digest.Sha256Hex);
    }

    [Fact]
    public void Group01_NistOneMillionAAnd64KiBBoundaryStreamingHashMatchesExpected()
    {
        // NIST FIPS 180-4 long vector: 1,000,000 repetitions of 'a' (crosses 16 x 64 KiB chunks)
        const string expectedOneMillionA = "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0";
        byte[] millionA = new byte[1_000_000];
        Array.Fill(millionA, (byte)'a');

        using (var ms = new MemoryStream(millionA, writable: false))
        {
            AssetContentDigest digest = AssetCatalogFileSystem.ComputeStreamDigest(ms, expectedLength: millionA.LongLength, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1_000_000L, digest.ByteLength);
            Assert.Equal(expectedOneMillionA, digest.Sha256Hex);
        }

        // Exact 64 KiB boundary (-1, 0, +1) on real disk files
        using var ws = new TempCatalogWorkspace("fs-64k");
        foreach (int size in new[] { 65535, 65536, 65537 })
        {
            byte[] payload = new byte[size];
            for (int i = 0; i < size; i++)
                payload[i] = (byte)((i * 31 + 17) & 0xFF);

            string file = ws.SubPath($"chunk_{size}.bin");
            File.WriteAllBytes(file, payload);

            string expected = AssetCatalogFileSystem.ComputeBytesSha256Hex(payload);
            (AssetContentDigest actual, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(file, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(size, actual.ByteLength);
            Assert.Equal(expected, actual.Sha256Hex);
        }
    }

    [Fact]
    public void Group01_StreamToctouTruncationGrowthAndBudgetOverflowAreRejected()
    {
        byte[] data = Encoding.ASCII.GetBytes("0123456789");

        // Truncated relative to declared length
        using (var ms = new MemoryStream(data))
        {
            Assert.Throws<AssetCatalogSecurityException>(() =>
                AssetCatalogFileSystem.ComputeStreamDigest(ms, expectedLength: 12, cancellationToken: TestContext.Current.CancellationToken));
        }

        // Grew relative to declared length
        using (var ms = new MemoryStream(data))
        {
            Assert.Throws<AssetCatalogSecurityException>(() =>
                AssetCatalogFileSystem.ComputeStreamDigest(ms, expectedLength: 8, cancellationToken: TestContext.Current.CancellationToken));
        }

        // Exceeds MaxAssetFileBytes
        var tightLimits = new AssetCatalogLimits { MaxAssetFileBytes = 5 };
        using (var ms = new MemoryStream(data))
        {
            Assert.Throws<InvalidDataException>(() =>
                AssetCatalogFileSystem.ComputeStreamDigest(ms, tightLimits, cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    // === Group 02: Path normalization, reparse-point rejection, atomic Flush(true), catalog.lock ===

    [Fact]
    public void Group02_PathNormalizationContainmentAndDeviceNameRejection()
    {
        Assert.Equal("models/hero/body.png", AssetCatalogFileSystem.NormalizeRelativePath(@"models\hero\.\body.png"));
        Assert.Equal("models/body.png", AssetCatalogFileSystem.NormalizeRelativePath(@"models/sub/../body.png"));

        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("../escape.png", out _, out _));
        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("a/../../escape.png", out _, out _));
        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("CON.png", out _, out _));
        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("dir/NUL", out _, out _));
        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("dir/COM1.txt", out _, out _));
        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("dir/LPT1.txt", out _, out _));
        Assert.False(AssetCatalogFileSystem.TryNormalizeRelativePath("C:relative.pmx", out _, out _));

        using var ws = new TempCatalogWorkspace("fs-contain");
        string root = ws.CreateSubDirectory("root");
        string sub = ws.CreateSubDirectory("root", "chars");
        string sibling = ws.CreateSubDirectory("root2");

        Assert.True(AssetCatalogFileSystem.TryResolveContainedPath(root, sub, "../tex/a.png", true, out string? full, out string? rel, out _));
        Assert.Equal("tex/a.png", rel);
        Assert.StartsWith(root, full!, AssetCatalogFileSystem.PathComparison);

        // Prefix collision check: root2 must NOT be considered inside root
        Assert.False(AssetCatalogFileSystem.IsPathWithinRoot(root, sibling));
        Assert.False(AssetCatalogFileSystem.TryResolveContainedPath(root, sub, "../../root2/evil.png", true, out _, out _, out string? reason));
        Assert.Contains("escapes", reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Group02_ReparsePointJunctionIsRejected()
    {
        using var ws = new TempCatalogWorkspace("fs-reparse");
        string realDir = ws.CreateSubDirectory("real");
        string targetFile = Path.Combine(realDir, "secret.txt");
        File.WriteAllText(targetFile, "secret");

        string linkDir = ws.SubPath("junction_link");
        bool linkCreated = TryCreateDirectoryJunctionOrSymlink(linkDir, realDir);
        Assert.True(linkCreated, "Expected directory junction or symlink creation to succeed for reparse-point verification.");

        Assert.True(AssetCatalogFileSystem.IsReparsePoint(linkDir));
        string linkedFile = Path.Combine(linkDir, "secret.txt");
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.ComputeFileDigestVerified(linkedFile, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.EnsureNoReparsePoints(linkedFile));
    }

    [Fact]
    public void Group02_AtomicWriteAndCatalogWriteLockExclusivity()
    {
        using var ws = new TempCatalogWorkspace("fs-atomic-lock");
        string target = ws.SubPath("state.json");

        byte[] v1 = Encoding.UTF8.GetBytes("{\"v\":1}");
        byte[] v2 = Encoding.UTF8.GetBytes("{\"v\":2}");

        AssetCatalogFileSystem.WriteBytesAtomically(target, v1);
        Assert.Equal(v1, File.ReadAllBytes(target));

        AssetCatalogFileSystem.WriteBytesAtomically(target, v2);
        Assert.Equal(v2, File.ReadAllBytes(target));
        Assert.Empty(Directory.GetFiles(ws.RootPath, "*.tmp"));

        // Process write lock contention
        string lockDir = ws.CreateSubDirectory("catalog");
        using (CatalogWriteLock first = AssetCatalogFileSystem.AcquireCatalogWriteLock(lockDir, TimeSpan.FromMilliseconds(200), cancellationToken: TestContext.Current.CancellationToken))
        {
            Assert.True(File.Exists(first.LockFilePath));
            Assert.Throws<AssetCatalogLockException>(() =>
                AssetCatalogFileSystem.AcquireCatalogWriteLock(lockDir, TimeSpan.FromMilliseconds(60), cancellationToken: TestContext.Current.CancellationToken));
        }

        // Acquirable again immediately after release
        using CatalogWriteLock second = AssetCatalogFileSystem.AcquireCatalogWriteLock(lockDir, TimeSpan.FromMilliseconds(200), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(File.Exists(second.LockFilePath));
    }

    private static bool TryCreateDirectoryJunctionOrSymlink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            process?.WaitForExit(5000);
            return process?.ExitCode == 0 && Directory.Exists(linkPath);
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
        return Directory.Exists(linkPath);
    }
}
