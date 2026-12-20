// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
        AssetContentFingerprint digest = AssetCatalogFileSystem.ComputeStreamDigest(ms, expectedLength: bytes.Length, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AssetContentFingerprint.Sha256Algorithm, digest.Algorithm);
        Assert.Equal(bytes.LongLength, digest.Length);
        Assert.Equal(expectedHex, digest.Digest);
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
            AssetContentFingerprint digest = AssetCatalogFileSystem.ComputeStreamDigest(ms, expectedLength: millionA.LongLength, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1_000_000L, digest.Length);
            Assert.Equal(expectedOneMillionA, digest.Digest);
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
            (AssetContentFingerprint actual, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(file, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(size, actual.Length);
            Assert.Equal(expected, actual.Digest);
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
        string linkDir = ws.CreateSubDirectory("junction_link");
        string linkedFile = Path.Combine(linkDir, "item.txt");
        File.WriteAllText(linkedFile, "payload");

        Func<string, FileAttributes> reader = AssetCatalogTestFixtures.CreateReparseAttributeReader(linkDir);
        var limits = new AssetCatalogLimits { FileAttributeReader = reader };

        Assert.True(AssetCatalogFileSystem.IsReparsePoint(linkDir, reader));
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.ComputeFileDigestVerified(linkedFile, limits, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.EnsureNoReparsePoints(linkedFile, fileAttributeReader: reader));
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

    [Fact]
    public void Group02_DanglingReparsePointAndWriteBeforeCreateDirectoryAreRejected()
    {
        using var ws = new TempCatalogWorkspace("fs-dangling");

        // A-BLK-1: Simulate a reparse point even when neither existence probe sees the entry.
        // It must be rejected without creating directories or lock files.
        string danglingLink = ws.SubPath("dangling-link");
        string danglingLock = ws.SubPath("dangling-catalog", AssetCatalogFileSystem.CatalogLockFileName);
        Assert.False(Directory.Exists(danglingLink));
        Assert.False(File.Exists(danglingLink));

        string liveLink = ws.CreateSubDirectory("live-reparse-dir");
        string srcFile = ws.SubPath("payload.bin");
        File.WriteAllBytes(srcFile, [1, 2, 3, 4]);

        Func<string, FileAttributes> reader = AssetCatalogTestFixtures.CreateReparseAttributeReader(danglingLink, danglingLock, liveLink);
        var limits = new AssetCatalogLimits { FileAttributeReader = reader };

        Assert.True(AssetCatalogFileSystem.IsReparsePoint(danglingLink, reader));
        Assert.Throws<AssetCatalogSecurityException>(() => AssetCatalogFileSystem.EnsureNoReparsePoints(danglingLink, fileAttributeReader: reader));
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.EnsureNoReparsePoints(Path.Combine(danglingLink, "nested", "catalog.lock"), fileAttributeReader: reader));
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.AcquireCatalogWriteLock(danglingLink, TimeSpan.FromMilliseconds(100), cancellationToken: TestContext.Current.CancellationToken, fileAttributeReader: reader));
        Assert.False(Directory.Exists(danglingLink));

        // Dangling catalog.lock directly inside an existing directory MUST also be rejected before FileMode.OpenOrCreate.
        string danglingCatalogDir = Path.GetDirectoryName(danglingLock)!;
        Directory.CreateDirectory(danglingCatalogDir);
        Assert.False(File.Exists(danglingLock));
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.AcquireCatalogWriteLock(danglingCatalogDir, TimeSpan.FromMilliseconds(100), cancellationToken: TestContext.Current.CancellationToken, fileAttributeReader: reader));
        Assert.False(File.Exists(danglingLock));

        // A-BLK-2: Live reparse-point ancestor MUST be rejected BEFORE Directory.CreateDirectory creates child directories.
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.WriteBytesAtomically(Path.Combine(liveLink, "sub_write", "out.json"), [1, 2, 3], fileAttributeReader: reader));
        Assert.False(Directory.Exists(Path.Combine(liveLink, "sub_write")));

        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.CopyFileAtomicallyWithDigest(srcFile, Path.Combine(liveLink, "sub_copy", "out.bin"), limits, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(liveLink, "sub_copy")));

        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.AcquireCatalogWriteLock(Path.Combine(liveLink, "sub_lock"), TimeSpan.FromMilliseconds(100), cancellationToken: TestContext.Current.CancellationToken, fileAttributeReader: reader));
        Assert.False(Directory.Exists(Path.Combine(liveLink, "sub_lock")));
    }

    [Fact]
    public void Group02_DanglingFileSymbolicLinkIsRejected()
    {
        using var ws = new TempCatalogWorkspace("fs-dangling-link");
        string osDanglingLink = ws.SubPath("os-dangling.link");
        string vanishedFileTarget = ws.SubPath("vanished-target.lock");
        const int privilegeNotHeld = unchecked((int)0x80070522); // HRESULT_FROM_WIN32(ERROR_PRIVILEGE_NOT_HELD)
        try
        {
            File.CreateSymbolicLink(osDanglingLink, vanishedFileTarget);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == privilegeNotHeld)
        {
            Assert.Skip("Windows denied file symbolic link creation (ERROR_PRIVILEGE_NOT_HELD).");
        }

        // Windows can report File.Exists for the link entry even when its target is absent.
        Assert.Throws<FileNotFoundException>(() => File.GetAttributes(vanishedFileTarget));
        Assert.Equal(vanishedFileTarget, new FileInfo(osDanglingLink).LinkTarget);
        Assert.Equal(FileAttributes.ReparsePoint,
            File.GetAttributes(osDanglingLink) & (FileAttributes.ReparsePoint | FileAttributes.Directory));
        Assert.False(Directory.Exists(osDanglingLink));
        Assert.True(AssetCatalogFileSystem.IsReparsePoint(osDanglingLink));
        var rejection = Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.EnsureNoReparsePoints(osDanglingLink));
        Assert.Equal(osDanglingLink, rejection.RejectedPath);
        Assert.Null(rejection.InnerException);
    }

    [Fact]
    public void Group02_StopAtRootBoundaryAllowsAncestorLinkWhileRejectingInnerReparsePoint()
    {
        // A-BLK-3: Simulate host ancestor symlink (like macOS /var -> /private/var) above a validated managed root.
        using var ws = new TempCatalogWorkspace("fs-stoproot");
        string hostAncestor = ws.CreateSubDirectory("host-ancestor");
        string managedRoot = Path.Combine(hostAncestor, "managed-root");
        string subDir = Path.Combine(managedRoot, "sub");
        string innerLink = Path.Combine(managedRoot, "nested-link");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(innerLink);

        string dataFile = Path.Combine(subDir, "data.bin");
        byte[] payload = Encoding.UTF8.GetBytes("bounded-root-content");
        File.WriteAllBytes(dataFile, payload);

        Func<string, FileAttributes> reader = AssetCatalogTestFixtures.CreateReparseAttributeReader(hostAncestor, innerLink);
        var limits = new AssetCatalogLimits { FileAttributeReader = reader };

        // Without stopAtRoot, hostAncestor reparse point IS detected.
        Assert.Throws<AssetCatalogSecurityException>(() => AssetCatalogFileSystem.EnsureNoReparsePoints(dataFile, fileAttributeReader: reader));

        // With stopAtRoot set to managedRoot, host-level ancestor symlink is NOT misclassified as an attack.
        AssetCatalogFileSystem.EnsureNoReparsePoints(dataFile, stopAtRoot: managedRoot, fileAttributeReader: reader);
        (AssetContentFingerprint digest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
            dataFile,
            limits,
            cancellationToken: TestContext.Current.CancellationToken,
            stopAtRoot: managedRoot);
        Assert.Equal(AssetCatalogFileSystem.ComputeBytesSha256Hex(payload), digest.Digest);
        Assert.Equal(payload, AssetCatalogFileSystem.ReadBoundedBytes(dataFile, 1024, stopAtRoot: managedRoot, fileAttributeReader: reader));

        string writeTarget = Path.Combine(managedRoot, "sub", "written.json");
        AssetCatalogFileSystem.WriteBytesAtomically(writeTarget, payload, stopAtRoot: managedRoot, fileAttributeReader: reader);
        Assert.Equal(payload, File.ReadAllBytes(writeTarget));

        using (CatalogWriteLock writeLock = AssetCatalogFileSystem.AcquireCatalogWriteLock(
            managedRoot,
            TimeSpan.FromMilliseconds(200),
            cancellationToken: TestContext.Current.CancellationToken,
            stopAtRoot: managedRoot,
            fileAttributeReader: reader))
        {
            Assert.True(File.Exists(writeLock.LockFilePath));
        }

        // An inner reparse point BELOW stopAtRoot MUST still be rejected.
        string innerEscape = Path.Combine(innerLink, "item.bin");
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.EnsureNoReparsePoints(innerEscape, stopAtRoot: managedRoot, fileAttributeReader: reader));
    }

    [Fact]
    public void Group02_ContractValidationAndWin32DevicePrefixRejection()
    {
        // A-NBLK-2: AssetCatalogSecurityException does not fabricate a synthetic InnerException.
        var secEx = new AssetCatalogSecurityException("blocked", "/bad");
        Assert.Null(secEx.InnerException);

        // Unified 4D+4E AssetContentFingerprint round-trips via [JsonConstructor] and rejects invalid hex under default STJ.
        var validDigest = AssetContentFingerprint.CreateSha256(3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        string json = JsonSerializer.Serialize(validDigest);
        AssetContentFingerprint deserialized = JsonSerializer.Deserialize<AssetContentFingerprint>(json);
        Assert.Equal(validDigest, deserialized);

        Assert.Throws<ArgumentException>(() =>
            JsonSerializer.Deserialize<AssetContentFingerprint>("{\"Algorithm\":\"sha256\",\"Length\":3,\"Digest\":\"not-valid\"}"));

        // Assembly encapsulation guard: Yukiori.Application MUST NOT expose InternalsVisibleTo to test assemblies.
        Assert.Empty(typeof(LocalAssetCatalogEngine).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>());

        // A-NBLK-4: Win32 device prefixes and NTFS ADS colons rejected by NormalizeFullPath.
        Assert.Throws<AssetCatalogSecurityException>(() => AssetCatalogFileSystem.NormalizeFullPath(@"\\?\C:\temp\a.png"));
        Assert.Throws<AssetCatalogSecurityException>(() => AssetCatalogFileSystem.NormalizeFullPath(@"\\.\C:\temp\a.png"));
        using var ws = new TempCatalogWorkspace("fs-ads");
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.NormalizeFullPath(Path.Combine(ws.RootPath, "file.png:hidden")));
    }
}
