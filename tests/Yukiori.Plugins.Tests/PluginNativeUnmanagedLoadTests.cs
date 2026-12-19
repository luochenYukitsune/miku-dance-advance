// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginNativeUnmanagedLoadTests : IDisposable
{
    private const string NativeLibBaseName = "yukiori_native_probe";
    private const string NativeEntryType = "Yukiori.PluginFixture.NativeProbePlugin";
    private static readonly Lazy<Task<CompiledNativeLibrary?>> CompiledProbe = new(CompileTemporaryNativeLibraryAsync);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yukiori-native-probe-tests-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PluginNativeUnmanagedLoadTests() => Directory.CreateDirectory(_root);

    [Fact(Timeout = 60_000)]
    public async Task Native_dll_compiled_at_test_time_loads_via_PluginLoadContext_and_executes_PInvoke()
    {
        var nativeLib = await RequireCompiledNativeLibraryAsync();
        string relPath = GetRelativeNativePath(nativeLib.FileName);
        string pluginDir = StageNativePlugin(Path.Combine(_root, "happy"), "native.happy", nativeLib, relPath);

        await using var manager = CreateManager();
        Assert.True((await manager.RefreshAsync([Path.Combine(_root, "happy")], Ct)).Succeeded);
        var enable = await manager.EnableAsync("native.happy", Ct);
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var result1 = await command.Value.ExecuteAsync(
            new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, new Dictionary<string, string> { ["a"] = "19", ["b"] = "23" }), Ct);
        Assert.Equal("42", result1.Message);

        var result2 = await command.Value.ExecuteAsync(
            new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, new Dictionary<string, string> { ["a"] = "100", ["b"] = "-58" }), Ct);
        Assert.Equal("42", result2.Message);

        Assert.True((await manager.DisableAsync("native.happy", Ct)).Succeeded);
        Assert.True(File.Exists(pluginDir + ".disposed.txt"));
    }

    [Fact(Timeout = 60_000)]
    public async Task Tampered_native_dll_is_rejected_both_before_enable_and_during_lazy_LoadUnmanagedDll()
    {
        var nativeLib = await RequireCompiledNativeLibraryAsync();
        string relPath = GetRelativeNativePath(nativeLib.FileName);

        // Case 1: Tamper after RefreshAsync before EnableAsync -> rejected by PluginPackage.Verify.
        string root1 = Path.Combine(_root, "tamper-pre");
        string pluginDir1 = StageNativePlugin(root1, "native.tamper.pre", nativeLib, relPath);
        string nativePath1 = Path.Combine(pluginDir1, relPath.Replace('/', Path.DirectorySeparatorChar));
        await using (var manager1 = CreateManager())
        {
            Assert.True((await manager1.RefreshAsync([root1], Ct)).Succeeded);
            AppendTamperByte(nativePath1);
            var enable = await manager1.EnableAsync("native.tamper.pre", Ct);
            Assert.False(enable.Succeeded);
            Assert.Contains("changed after discovery", enable.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }

        // Case 2: Tamper after EnableAsync before lazy P/Invoke -> rejected by PluginLoadContext.LoadUnmanagedDll -> OpenVerified.
        string root2 = Path.Combine(_root, "tamper-lazy");
        string pluginDir2 = StageNativePlugin(root2, "native.tamper.lazy", nativeLib, relPath);
        string nativePath2 = Path.Combine(pluginDir2, relPath.Replace('/', Path.DirectorySeparatorChar));
        await using (var manager2 = CreateManager())
        {
            Assert.True((await manager2.RefreshAsync([root2], Ct)).Succeeded);
            var enable = await manager2.EnableAsync("native.tamper.lazy", Ct);
            Assert.True(enable.Succeeded, enable.Diagnostic);

            AppendTamperByte(nativePath2);
            var command = Assert.Single(manager2.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
            var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await command.Value.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Ct));
            Assert.Contains("changed after discovery", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task Escaping_native_deps_path_and_reparse_point_junction_are_rejected()
    {
        var nativeLib = await RequireCompiledNativeLibraryAsync();
        string relPath = GetRelativeNativePath(nativeLib.FileName);

        // Case 1: .deps.json native entry escapes the plugin directory ("../outside/...").
        string rootEscape = Path.Combine(_root, "escape");
        string outsideDir = Directory.CreateDirectory(Path.Combine(rootEscape, "outside")).FullName;
        File.WriteAllBytes(Path.Combine(outsideDir, nativeLib.FileName), nativeLib.Bytes);
        StageNativePlugin(rootEscape, "native.escape", nativeLib, $"../outside/{nativeLib.FileName}", writeNativeFile: false);

        await using (var manager = CreateManager())
        {
            Assert.True((await manager.RefreshAsync([rootEscape], Ct)).Succeeded);
            var enable = await manager.EnableAsync("native.escape", Ct);
            Assert.True(enable.Succeeded, enable.Diagnostic);
            var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
            var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await command.Value.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Ct));
            Assert.Contains("escapes its plugin directory", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Case 2: Reparse point rejected both at discovery and on post-discovery TOCTOU swap
        // via the additive AsyncLocal test seam (all platforms, zero hidden shell subprocesses).
        string nativeSubdirRel = Path.GetDirectoryName(relPath.Replace('/', Path.DirectorySeparatorChar))!;

        // 2a: Discovery-time reparse point inside plugin directory -> Incompatible.
        string rootScanReparse = Path.Combine(_root, "reparse-scan");
        string pluginScanDir = StageNativePlugin(rootScanReparse, "native.reparse.scan", nativeLib, relPath, writeNativeFile: true);
        string scanNativeDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(pluginScanDir, nativeSubdirRel)));
        using (PluginPaths.PushAdditionalReparsePointDetectorForTests(
            candidate => PluginPaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(candidate), scanNativeDir)))
        {
            await using var manager = CreateManager();
            Assert.True((await manager.RefreshAsync([rootScanReparse], Ct)).Succeeded);
            var rejected = Assert.Single(manager.Plugins);
            Assert.Equal(PluginState.Incompatible, rejected.State);
            Assert.Contains("reparse", rejected.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }

        // 2b: Post-discovery TOCTOU reparse swap with byte-identical native DLL -> rejected by LoadUnmanagedDll.
        string rootLazyReparse = Path.Combine(_root, "reparse-lazy");
        string pluginLazyDir = StageNativePlugin(rootLazyReparse, "native.reparse.lazy", nativeLib, relPath, writeNativeFile: true);
        string lazyNativeDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(pluginLazyDir, nativeSubdirRel)));
        await using (var manager = CreateManager())
        {
            Assert.True((await manager.RefreshAsync([rootLazyReparse], Ct)).Succeeded);
            var enable = await manager.EnableAsync("native.reparse.lazy", Ct);
            Assert.True(enable.Succeeded, enable.Diagnostic);

            using (PluginPaths.PushAdditionalReparsePointDetectorForTests(
                candidate => PluginPaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(candidate), lazyNativeDir)))
            {
                var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
                var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                    await command.Value.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Ct));
                Assert.Contains("reparse", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
        }

        // On non-Windows platforms, also exercise real OS symlink detection via Directory.CreateSymbolicLink.
        if (!OperatingSystem.IsWindows())
        {
            string symlinkTarget = Directory.CreateDirectory(Path.Combine(_root, "symlink-target")).FullName;
            File.WriteAllBytes(Path.Combine(symlinkTarget, nativeLib.FileName), nativeLib.Bytes);

            string rootScanSymlink = Path.Combine(_root, "symlink-scan");
            string pluginScanSymlinkDir = StageNativePlugin(rootScanSymlink, "native.symlink.scan", nativeLib, relPath, writeNativeFile: false);
            string scanNativeLink = Path.Combine(pluginScanSymlinkDir, nativeSubdirRel);
            Directory.CreateDirectory(Path.GetDirectoryName(scanNativeLink)!);
            Directory.CreateSymbolicLink(scanNativeLink, symlinkTarget);

            await using (var manager = CreateManager())
            {
                Assert.True((await manager.RefreshAsync([rootScanSymlink], Ct)).Succeeded);
                var rejected = Assert.Single(manager.Plugins);
                Assert.Equal(PluginState.Incompatible, rejected.State);
                Assert.Contains("reparse", rejected.Diagnostic, StringComparison.OrdinalIgnoreCase);
            }

            string rootLazySymlink = Path.Combine(_root, "symlink-lazy");
            string pluginLazySymlinkDir = StageNativePlugin(rootLazySymlink, "native.symlink.lazy", nativeLib, relPath, writeNativeFile: true);
            string lazyNativeLink = Path.Combine(pluginLazySymlinkDir, nativeSubdirRel);

            await using (var manager = CreateManager())
            {
                Assert.True((await manager.RefreshAsync([rootLazySymlink], Ct)).Succeeded);
                var enable = await manager.EnableAsync("native.symlink.lazy", Ct);
                Assert.True(enable.Succeeded, enable.Diagnostic);

                Directory.Delete(lazyNativeLink, recursive: true);
                Directory.CreateSymbolicLink(lazyNativeLink, symlinkTarget);

                var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
                var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                    await command.Value.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Ct));
                Assert.Contains("reparse", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task Native_dll_stays_os_locked_while_alc_pinned_and_becomes_deletable_after_gc_collection()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "OS file-handle locking of mapped native DLLs is Windows-specific.");
        var nativeLib = await RequireCompiledNativeLibraryAsync();
        string relPath = GetRelativeNativePath(nativeLib.FileName);

        // Arm A (Pinned): Holding a strong reference after DisableAsync keeps ALC alive and OS file lock held.
        string pinnedRoot = Path.Combine(_root, "lock-pinned");
        string pinnedDir = StageNativePlugin(pinnedRoot, "native.pinned", nativeLib, relPath);
        string pinnedDllPath = Path.Combine(pinnedDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        await using (var pinnedManager = CreateManager())
        {
            Assert.True((await pinnedManager.RefreshAsync([pinnedRoot], Ct)).Succeeded);
            Assert.True((await pinnedManager.EnableAsync("native.pinned", Ct)).Succeeded);

            var pinnedCommand = Assert.Single(pinnedManager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
            var pinnedResult = await pinnedCommand.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Ct);
            Assert.Equal("42", pinnedResult.Message);
            var pinnedAlcWeak = new WeakReference(AssemblyLoadContext.GetLoadContext(pinnedCommand.GetType().Assembly)!);

            Assert.True((await pinnedManager.DisableAsync("native.pinned", Ct)).Succeeded);
            Assert.Empty(pinnedManager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));

            for (int i = 0; i < 5; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }

            Assert.True(pinnedAlcWeak.IsAlive, "Strong reference must keep collectible ALC alive after DisableAsync.");
            var lockEx = Assert.ThrowsAny<Exception>(() => File.Delete(pinnedDllPath));
            Assert.True(
                lockEx is UnauthorizedAccessException or IOException,
                $"Expected OS lock exception deleting pinned native DLL, got {lockEx.GetType().FullName}: {lockEx.Message}");
            Assert.True(File.Exists(pinnedDllPath));
            GC.KeepAlive(pinnedCommand);
        }

        // Arm B (Released with NoInlining): After DisableAsync and GC collection (while PluginManager stays alive),
        // CoreCLR unloads the native DLL handle so File.Delete succeeds cleanly.
        string releasedRoot = Path.Combine(_root, "lock-released");
        string releasedDir = StageNativePlugin(releasedRoot, "native.collectible", nativeLib, relPath);
        string releasedDllPath = Path.Combine(releasedDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        await using var manager = CreateManager();
        var (alcWeakRef, pinvokeResult) = RunNativePluginLifecycleNoInlining(manager, releasedRoot, "native.collectible");
        Assert.Equal("42", pinvokeResult);

        bool collected = false;
        for (int round = 0; round < 30; round++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.KeepAlive(manager);
            if (!alcWeakRef.IsAlive)
            {
                collected = true;
                break;
            }
        }

        Assert.True(collected, "Collectible ALC hosting the native probe plugin must be GC-collected after DisableAsync.");
        // Drain deferred CriticalFinalizerObject cleanup cycles after the owning ALC is reclaimed.
        DrainDeferredFinalizers(manager);
        File.Delete(releasedDllPath);
        Assert.False(File.Exists(releasedDllPath));
        GC.KeepAlive(manager);
    }

    [Fact(Timeout = 60_000)]
    public async Task Explicit_NativeLibrary_load_free_and_plugin_SafeHandle_finalization_do_not_double_free_or_unload_early()
    {
        var nativeLib = await RequireCompiledNativeLibraryAsync();
        string relPath = GetRelativeNativePath(nativeLib.FileName);

        // Arm 1: Explicit NativeLibrary.Load + NativeLibrary.Free is caller-owned; ALC tracker must not double-free.
        string explicitRoot = Path.Combine(_root, "explicit-load-free");
        string explicitDir = StageNativePlugin(explicitRoot, "native.explicit", nativeLib, relPath);
        string explicitDllPath = Path.Combine(explicitDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        await using (var manager = CreateManager())
        {
            var (alcWeakRef, output) = RunNativePluginCommandNoInlining(
                manager,
                explicitRoot,
                "native.explicit",
                new Dictionary<string, string> { ["mode"] = "explicit-load-free", ["a"] = "17", ["b"] = "25" });
            Assert.Equal("42", output);
            Assert.True(WaitForCollected(alcWeakRef, manager), "Collectible ALC after explicit NativeLibrary.Load/Free must be GC-collected.");
            DrainDeferredFinalizers(manager);
            if (OperatingSystem.IsWindows())
            {
                File.Delete(explicitDllPath);
                Assert.False(File.Exists(explicitDllPath));
            }
            GC.KeepAlive(manager);
        }

        // Arm 2: Plugin SafeHandle (CriticalFinalizerObject) calling P/Invoke in ReleaseHandle() must execute
        // while the native library is still mapped, and the ALC tracker must free the library afterward.
        string safeHandleRoot = Path.Combine(_root, "safehandle-order");
        string safeHandleDir = StageNativePlugin(safeHandleRoot, "native.safehandle", nativeLib, relPath);
        string safeHandleDllPath = Path.Combine(safeHandleDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        string safeHandleMarker = Path.Combine(_root, "safehandle-release-marker.txt");
        await using (var manager = CreateManager())
        {
            var (alcWeakRef, output) = RunNativePluginCommandNoInlining(
                manager,
                safeHandleRoot,
                "native.safehandle",
                new Dictionary<string, string> { ["mode"] = "arm-safehandle", ["marker"] = safeHandleMarker });
            Assert.Equal("42", output);
            Assert.True(WaitForCollected(alcWeakRef, manager), "Collectible ALC hosting SafeHandle probe plugin must be GC-collected.");
            DrainDeferredFinalizers(manager);
            Assert.True(File.Exists(safeHandleMarker), "Plugin SafeHandle.ReleaseHandle() must run while native DLL is still loaded.");
            Assert.Equal("42", File.ReadAllText(safeHandleMarker));
            if (OperatingSystem.IsWindows())
            {
                File.Delete(safeHandleDllPath);
                Assert.False(File.Exists(safeHandleDllPath));
            }
            GC.KeepAlive(manager);
        }
    }

    private static bool WaitForCollected(WeakReference alcWeakRef, object keepAliveTarget)
    {
        for (int round = 0; round < 30; round++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.KeepAlive(keepAliveTarget);
            if (!alcWeakRef.IsAlive)
                return true;
        }
        return !alcWeakRef.IsAlive;
    }

    private static void DrainDeferredFinalizers(object keepAliveTarget)
    {
        for (int round = 0; round < 3; round++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.KeepAlive(keepAliveTarget);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference AlcWeakRef, string Output) RunNativePluginLifecycleNoInlining(
        PluginManager manager,
        string root,
        string pluginId)
        => RunNativePluginCommandNoInlining(manager, root, pluginId, targetMetadata: null);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference AlcWeakRef, string Output) RunNativePluginCommandNoInlining(
        PluginManager manager,
        string root,
        string pluginId,
        IReadOnlyDictionary<string, string>? targetMetadata)
    {
        Assert.True(manager.RefreshAsync([root]).GetAwaiter().GetResult().Succeeded);
        var enable = manager.EnableAsync(pluginId).GetAwaiter().GetResult();
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var output = command.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, targetMetadata), CancellationToken.None)
            .GetAwaiter().GetResult().Message;
        var alc = AssemblyLoadContext.GetLoadContext(command.GetType().Assembly)
            ?? throw new InvalidOperationException("Native probe plugin must belong to a load context.");
        Assert.True(alc.IsCollectible);
        var alcWeakRef = new WeakReference(alc, trackResurrection: true);

        Assert.True(manager.DisableAsync(pluginId).GetAwaiter().GetResult().Succeeded);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        return (alcWeakRef, output);
    }

    private static PluginManager CreateManager() => new(
        new PluginHostInfo(new Version(0, 2, 0), PluginHostInfo.CurrentApiVersion, "en"),
        [new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);

    private static string StageNativePlugin(
        string root,
        string id,
        CompiledNativeLibrary nativeLib,
        string depsNativeRelativePath,
        bool writeNativeFile = true)
    {
        string pluginDir = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        string fixtureDir = Path.Combine(AppContext.BaseDirectory, "PluginFixtures");
        foreach (string file in Directory.EnumerateFiles(fixtureDir))
            File.Copy(file, Path.Combine(pluginDir, Path.GetFileName(file)), overwrite: true);

        if (writeNativeFile)
        {
            string targetFile = Path.GetFullPath(Path.Combine(pluginDir, depsNativeRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.WriteAllBytes(targetFile, nativeLib.Bytes);
        }

        string depsPath = Path.Combine(pluginDir, "Yukiori.PluginFixture.deps.json");
        PatchDepsJsonWithNativeAsset(depsPath, depsNativeRelativePath);

        File.WriteAllBytes(Path.Combine(pluginDir, "mda-plugin.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            id,
            name = id,
            version = "1.0.0",
            apiVersion = PluginHostInfo.CurrentApiVersion,
            minimumHostVersion = "0.1.0",
            entryAssembly = "Yukiori.PluginFixture.dll",
            entryType = NativeEntryType,
            capabilities = new[] { PluginCapabilities.EditorCommands }
        }));
        return pluginDir;
    }

    private static string GetProbeRid()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64"
        };
        return $"{os}-{arch}";
    }

    private static string GetRelativeNativePath(string fileName) => $"runtimes/{GetProbeRid()}/native/{fileName}";

    private static void PatchDepsJsonWithNativeAsset(string depsJsonPath, string relativeNativePath)
    {
        var rootNode = JsonNode.Parse(File.ReadAllText(depsJsonPath, Encoding.UTF8))?.AsObject()
            ?? throw new InvalidDataException("Invalid deps.json.");
        var targets = rootNode["targets"]?.AsObject()
            ?? throw new InvalidDataException("Missing targets section in deps.json.");
        string rid = GetProbeRid();
        foreach (var (_, targetNode) in targets)
        {
            if (targetNode is not JsonObject targetObj) continue;
            foreach (var (pkgName, pkgNode) in targetObj)
            {
                if (pkgName.StartsWith("Yukiori.PluginFixture/", StringComparison.OrdinalIgnoreCase) &&
                    pkgNode is JsonObject pkgObj)
                {
                    var runtimeTargets = pkgObj["runtimeTargets"] as JsonObject ?? new JsonObject();
                    runtimeTargets[relativeNativePath] = new JsonObject
                    {
                        ["rid"] = rid,
                        ["assetType"] = "native"
                    };
                    pkgObj["runtimeTargets"] = runtimeTargets;
                }
            }
        }
        File.WriteAllText(depsJsonPath, rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static void AppendTamperByte(string path)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
        stream.WriteByte(0x00);
    }

    private static async Task<CompiledNativeLibrary> RequireCompiledNativeLibraryAsync()
    {
        var compiled = await CompiledProbe.Value.ConfigureAwait(false);
        if (compiled is null && string.Equals(Environment.GetEnvironmentVariable("MDA_REQUIRE_NATIVE_PROBE"), "1", StringComparison.Ordinal))
            Assert.Fail("MDA_REQUIRE_NATIVE_PROBE=1 is set, but no portable Zig or C compiler (clang/gcc) was found.");
        Assert.SkipWhen(compiled is null, "No portable Zig or C compiler (clang/gcc) found to compile temporary native probe DLL.");
        return compiled!;
    }

    private static async Task<CompiledNativeLibrary?> CompileTemporaryNativeLibraryAsync()
    {
        var compiler = FindNativeCompiler();
        if (compiler is null)
            return null;

        string buildDir = Path.Combine(Path.GetTempPath(), "yukiori-native-build-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(buildDir);
        try
        {
            string fileName = OperatingSystem.IsWindows()
                ? NativeLibBaseName + ".dll"
                : OperatingSystem.IsMacOS() ? $"lib{NativeLibBaseName}.dylib" : $"lib{NativeLibBaseName}.so";
            string sourcePath = Path.Combine(buildDir, "probe.c");
            string outputPath = Path.Combine(buildDir, fileName);
            string exportAttr = OperatingSystem.IsWindows()
                ? "__declspec(dllexport)"
                : "__attribute__((visibility(\"default\")))";
            File.WriteAllText(
                sourcePath,
                $"{exportAttr} int yukiori_probe_add(int a, int b) {{ return a + b; }}\n",
                new UTF8Encoding(false));

            var psi = new ProcessStartInfo(compiler.Executable)
            {
                WorkingDirectory = buildDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (compiler.IsZig)
            {
                string zigCacheRoot = Path.Combine(Path.GetTempPath(), "yukiori-zig-probe-cache");
                Directory.CreateDirectory(zigCacheRoot);
                psi.Environment["ZIG_GLOBAL_CACHE_DIR"] = Path.Combine(zigCacheRoot, "global");
                psi.Environment["ZIG_LOCAL_CACHE_DIR"] = Path.Combine(buildDir, "zig-local");
                psi.ArgumentList.Add("cc");
            }

            psi.ArgumentList.Add("-shared");
            psi.ArgumentList.Add("-O2");
            if (!OperatingSystem.IsWindows())
                psi.ArgumentList.Add("-fPIC");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outputPath);
            psi.ArgumentList.Add(sourcePath);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{compiler.Executable}'.");
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            string stdout;
            string stderr;
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                stdout = await stdoutTask.ConfigureAwait(false);
                stderr = await stderrTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                throw new TimeoutException($"Native probe compiler timed out after 50s: {compiler.Executable}");
            }
            if (proc.ExitCode != 0 || !File.Exists(outputPath))
                throw new InvalidOperationException($"Native probe compilation failed ({proc.ExitCode}): {stdout} {stderr}");

            return new CompiledNativeLibrary(fileName, File.ReadAllBytes(outputPath));
        }
        finally
        {
            try { Directory.Delete(buildDir, recursive: true); } catch { }
        }
    }

    private static NativeCompiler? FindNativeCompiler()
    {
        string zigExeName = OperatingSystem.IsWindows() ? "zig.exe" : "zig";
        string? envZig = Environment.GetEnvironmentVariable("MDA_ZIG_EXE");
        if (!string.IsNullOrWhiteSpace(envZig) && File.Exists(envZig))
            return new NativeCompiler(envZig, IsZig: true);

        foreach (string? seed in new[] { Environment.GetEnvironmentVariable("MDA_WORKSPACE"), AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            if (string.IsNullOrWhiteSpace(seed)) continue;
            var current = new DirectoryInfo(Path.GetFullPath(seed));
            for (int depth = 0; depth < 8 && current is not null; depth++, current = current.Parent)
            {
                string toolsDir = Path.Combine(current.FullName, ".tools");
                if (!Directory.Exists(toolsDir)) continue;
                foreach (string zigDir in Directory.EnumerateDirectories(toolsDir, "zig*").OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(zigDir, zigExeName);
                    if (File.Exists(candidate))
                        return new NativeCompiler(candidate, IsZig: true);
                }
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            string[] candidates = OperatingSystem.IsWindows()
                ? ["zig.exe", "clang.exe", "gcc.exe"]
                : ["zig", "clang", "gcc"];
            foreach (string exe in candidates)
            {
                foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    try
                    {
                        string full = Path.Combine(entry, exe);
                        if (File.Exists(full))
                            return new NativeCompiler(full, IsZig: exe.StartsWith("zig", StringComparison.OrdinalIgnoreCase));
                    }
                    catch { }
                }
            }
        }

        return null;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private sealed record NativeCompiler(string Executable, bool IsZig);
    private sealed record CompiledNativeLibrary(string FileName, byte[] Bytes);
}
