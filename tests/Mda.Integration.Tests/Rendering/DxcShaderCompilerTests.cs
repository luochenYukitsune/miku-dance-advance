// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category", "Toolchain")]
public sealed class DxcShaderCompilerTests : IDisposable
{
    private readonly List<string> temporaryCacheDirectories = [];
    private const string Compute = """
        #ifndef VALUE
        #define VALUE 1
        #endif
        RWStructuredBuffer<uint> Output : register(u0);
        [numthreads(1, 1, 1)]
        void CSMain(uint3 id : SV_DispatchThreadID) { Output[id.x] = VALUE; }
        [numthreads(1, 1, 1)]
        void Alternate(uint3 id : SV_DispatchThreadID) { Output[id.x] = VALUE + 1; }
        """;

    private const string RayQuery = """
        RaytracingAccelerationStructure Scene : register(t0);
        RWStructuredBuffer<uint> Output : register(u0);
        [numthreads(1, 1, 1)]
        void CSMain(uint3 id : SV_DispatchThreadID)
        {
            RayDesc ray;
            ray.Origin = float3(0, 0, 0);
            ray.Direction = float3(0, 0, 1);
            ray.TMin = 0.001;
            ray.TMax = 100;
            RayQuery<RAY_FLAG_FORCE_OPAQUE> query;
            query.TraceRayInline(Scene, RAY_FLAG_NONE, 255, ray);
            while (query.Proceed()) { }
            Output[id.x] = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 1 : 0;
        }
        """;

    [Theory]
    [InlineData("cs_6_0", false)]
    [InlineData("cs_6_5", true)]
    public void ActualDxcProducesDxilForComputeAndInlineRayQuery(string profile, bool rayQuery)
    {
        var compiler = CreateCompiler();
        var result = compiler.CompileCompute(rayQuery ? RayQuery : Compute, profile: profile);

        Assert.Equal("DXBC"u8.ToArray(), result.Dxil[..4]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(result.Dxil)), result.OutputHash);
        Assert.Equal(compiler.CompilerVersion, result.CompilerVersion);
        Assert.Equal(compiler.CompilerHash, result.CompilerHash);
        Assert.Equal(profile, result.Profile);
        Assert.False(result.CacheHit);
        Assert.Equal(1, compiler.CompileInvocationCount);
        Assert.Contains(compiler.CompilerFiles, file => file.Name == "dxcompiler.dll" && file.Sha256.Length == 64);
    }

    [Fact]
    public void CacheOwnsDxilAndCanonicalizesMacrosWithoutStartingAnotherProcess()
    {
        var compiler = CreateCompiler();
        var first = compiler.CompileCompute(Compute, defines: new Dictionary<string, string?> { ["VALUE"] = "7", ["UNUSED"] = null });
        first.Dxil[0] = 0;
        var second = compiler.CompileCompute(Compute, defines: new Dictionary<string, string?> { ["UNUSED"] = null, ["VALUE"] = "7" });

        Assert.True(second.CacheHit);
        Assert.Equal(1, compiler.CompileInvocationCount);
        Assert.Equal(first.CacheKey, second.CacheKey);
        Assert.Equal("DXBC"u8.ToArray(), second.Dxil[..4]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(second.Dxil)), second.OutputHash);
    }

    [Fact]
    public void IndependentCacheDirectoriesProduceTheSameKeyAndDxil()
    {
        var first = CreateCompiler().CompileCompute(Compute, profile: "cs_6_0");
        var second = CreateCompiler().CompileCompute(Compute, profile: "cs_6_0");
        Assert.Equal(first.CacheKey, second.CacheKey);
        Assert.Equal(first.OutputHash, second.OutputHash);
        Assert.Equal(first.Dxil, second.Dxil);
    }

    [Fact]
    public void SourceMacroEntryAndProfileEachInvalidateTheRequest()
    {
        var compiler = CreateCompiler();
        var original = compiler.CompileCompute(Compute);
        var source = compiler.CompileCompute(Compute + "\n// exact source bytes participate");
        var macro = compiler.CompileCompute(Compute, defines: new Dictionary<string, string?> { ["VALUE"] = "3" });
        var entry = compiler.CompileCompute(Compute, entryPoint: "Alternate");
        var profile = compiler.CompileCompute(Compute, profile: "cs_6_0");

        Assert.Equal(5, new[] { original, source, macro, entry, profile }.Select(result => result.CacheKey).Distinct().Count());
        Assert.Equal(5, compiler.CompileInvocationCount);
    }

    [Fact]
    public void InvalidEntryPreservesActualDxcDiagnosticsAndFailuresAreNotCached()
    {
        var compiler = CreateCompiler();
        var error = Assert.Throws<DxcShaderCompilationException>(() => compiler.CompileCompute(Compute, "NoSuchEntry"));
        Assert.NotEqual(0, error.ExitCode);
        Assert.Contains("entry", error.Diagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<DxcShaderCompilationException>(() => compiler.CompileCompute(Compute, "NoSuchEntry"));
        Assert.Equal(2, compiler.CompileInvocationCount);
    }

    [Fact]
    public void MissingExplicitCompilerIsAnActionableFailure()
    {
        string cacheDirectory = CreateCacheDirectory();
        string path = Path.Combine(cacheDirectory, "intentionally-absent-dxc.exe");
        var error = Assert.Throws<FileNotFoundException>(() => new DxcShaderCompiler(path, cacheDirectory));
        Assert.Equal(path, error.FileName);
        Assert.Contains("setup-dxc.ps1", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#include \"outside.hlsl\"\n")]
    [InlineData("/* prefix */ # /* comment */ include \"outside.hlsl\"\n")]
    [InlineData("#inc\\\nlude \"outside.hlsl\"\n")]
    public void UntrackedIncludesAreRejectedBeforeStartingTheCompiler(string directive)
    {
        var compiler = CreateCompiler();
        Assert.Throws<ArgumentException>(() => compiler.CompileCompute(directive + Compute));
        Assert.Equal(0, compiler.CompileInvocationCount);
    }

    [Fact]
    public void ResolveCompilerPathDiscoversSetupDxcUnderModernCacheRootBeforePath()
    {
        string root = CreateCacheDirectory();
        string modernCacheRoot = Path.Combine(root, "cache");
        string olderDxc = TouchDummyFile(Path.Combine(modernCacheRoot, "dxc", "tools", "dxc", "v1.8.2505.1", "bin", "x64", "dxc.exe"));
        string newerDxc = TouchDummyFile(Path.Combine(modernCacheRoot, "dxc", "tools", "dxc", "v1.10.0.1", "bin", "x64", "dxc.exe"));
        string pathDir = Path.Combine(root, "path");
        TouchDummyFile(Path.Combine(pathDir, OperatingSystem.IsWindows() ? "dxc.exe" : "dxc"));

        string resolved = DxcShaderCompiler.ResolveCompilerPath(
            compilerPath: null,
            modernCacheRoot: modernCacheRoot,
            workspaceRoot: null,
            pathEnv: pathDir,
            appBaseDirectory: Path.Combine(root, "missing-app"));

        Assert.Equal(Path.GetFullPath(newerDxc), resolved);
        Assert.NotEqual(Path.GetFullPath(olderDxc), resolved);
    }

    [Fact]
    public void ResolveCompilerPathDiscoversSetupDxcUnderWorkspaceDevCacheBeforePath()
    {
        string root = CreateCacheDirectory();
        string workspaceRoot = Path.Combine(root, "workspace");
        string expectedDxc = TouchDummyFile(Path.Combine(workspaceRoot, ".dev-cache", "dxc", "tools", "dxc", "v1.8.2505.1", "bin", "x64", "dxc.exe"));
        string pathDir = Path.Combine(root, "path");
        TouchDummyFile(Path.Combine(pathDir, OperatingSystem.IsWindows() ? "dxc.exe" : "dxc"));

        string resolved = DxcShaderCompiler.ResolveCompilerPath(
            compilerPath: null,
            modernCacheRoot: null,
            workspaceRoot: workspaceRoot,
            pathEnv: pathDir,
            appBaseDirectory: Path.Combine(root, "missing-app"));

        Assert.Equal(Path.GetFullPath(expectedDxc), resolved);
    }

    [Fact]
    public void ResolveCompilerPathExplicitPriorityAndMissingFailure()
    {
        string root = CreateCacheDirectory();
        string modernCacheRoot = Path.Combine(root, "cache");
        TouchDummyFile(Path.Combine(modernCacheRoot, "dxc", "tools", "dxc", "v1.8.2505.1", "bin", "x64", "dxc.exe"));
        string explicitDxc = TouchDummyFile(Path.Combine(root, "explicit", "dxc.exe"));

        string resolved = DxcShaderCompiler.ResolveCompilerPath(
            compilerPath: explicitDxc,
            modernCacheRoot: modernCacheRoot,
            workspaceRoot: null,
            pathEnv: null,
            appBaseDirectory: null);
        Assert.Equal(Path.GetFullPath(explicitDxc), resolved);

        string missingExplicit = Path.Combine(root, "explicit", "missing-dxc.exe");
        var error = Assert.Throws<FileNotFoundException>(() => DxcShaderCompiler.ResolveCompilerPath(
            compilerPath: missingExplicit,
            modernCacheRoot: modernCacheRoot,
            workspaceRoot: null,
            pathEnv: null,
            appBaseDirectory: null));
        Assert.Equal(Path.GetFullPath(missingExplicit), error.FileName);
    }

    [Fact]
    public void FindWorkspaceRootSupportsSingleRepoAndWorktreeParentDevCacheLayouts()
    {
        string root = CreateCacheDirectory();

        string singleRepo = Path.Combine(root, "single-repo");
        Directory.CreateDirectory(Path.Combine(singleRepo, ".dev-cache"));
        Directory.CreateDirectory(Path.Combine(singleRepo, "src", "Yukiori.Rendering.D3D12"));
        TouchDummyFile(Path.Combine(singleRepo, "AGENTS.md"));
        string singleRepoNested = Path.Combine(singleRepo, "tests", "Mda.Integration.Tests", "bin");
        Directory.CreateDirectory(singleRepoNested);
        Assert.Equal(singleRepo, D3D12RuntimePaths.FindWorkspaceRoot([singleRepoNested]));

        string multiWorktree = Path.Combine(root, "multi-worktree");
        Directory.CreateDirectory(Path.Combine(multiWorktree, ".dev-cache"));
        string worktreeNested = Path.Combine(multiWorktree, "wt-task", "tests", "Mda.Integration.Tests", "bin");
        Directory.CreateDirectory(Path.Combine(multiWorktree, "wt-task", "src", "Yukiori.Rendering.D3D12"));
        Directory.CreateDirectory(worktreeNested);
        Assert.Equal(multiWorktree, D3D12RuntimePaths.FindWorkspaceRoot([worktreeNested]));
    }

    private static string TouchDummyFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }

    private DxcShaderCompiler CreateCompiler() => new(
        DxcShaderCompiler.ResolveCompilerPath(), CreateCacheDirectory());

    private string CreateCacheDirectory()
    {
        string directory = Path.Combine(CacheRoot(), Guid.NewGuid().ToString("N"));
        temporaryCacheDirectories.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (string directory in temporaryCacheDirectories)
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string CacheRoot()
    {
        string? configured = Environment.GetEnvironmentVariable("MMD_DXC_TEST_CACHE");
        return !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(Path.GetTempPath(), "mda-dxc-shader-compiler-tests");
    }
}
