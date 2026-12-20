// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EditorPluginServiceHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mda-p5a-host-hardening-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public EditorPluginServiceHardeningTests() => Directory.CreateDirectory(_root);

    [Fact(Timeout = 15_000)]
    public async Task WorkspacePluginStorageBackend_AppliesBatchesAtomicallyWithSingleOnMutatedNotification()
    {
        var backend = new WorkspacePluginStorageBackend();
        int mutationCount = 0;
        backend.OnMutated = () => Interlocked.Increment(ref mutationCount);

        using var storage = new ScopedPluginProjectStorage(backend, "host.atomic");

        // Writing a modern-exclusive extension writes both the extension key and org.mda.modern-plugin-extensions in 1 batch -> 1 OnMutated.
        await storage.WriteExtensionJsonAsync("state", "{\"bloom\":0.5}", isModernExclusive: true, Token);
        Assert.Equal(1, Volatile.Read(ref mutationCount));
        Assert.Equal("{\"bloom\":0.5}", await backend.ReadOptionalExtensionJsonAsync("plugin.host.atomic.state", Token));
        Assert.NotNull(await backend.ReadOptionalExtensionJsonAsync(PluginProjectNamespace.ModernPluginExtensionsName, Token));

        // Demoting to neutral updates key + removes org.mda.modern-plugin-extensions in 1 batch -> +1 OnMutated.
        await storage.WriteExtensionJsonAsync("state", "{\"bloom\":0.25}", isModernExclusive: false, Token);
        Assert.Equal(2, Volatile.Read(ref mutationCount));
        Assert.Null(await backend.ReadOptionalExtensionJsonAsync(PluginProjectNamespace.ModernPluginExtensionsName, Token));

        // Writing and flipping a resource between modern and neutral fires 1 OnMutated per operation.
        await storage.WriteResourceAsync("luts/grade.bin", new byte[] { 1, 2, 3 }, isModernExclusive: true, Token);
        Assert.Equal(3, Volatile.Read(ref mutationCount));
        await storage.WriteResourceAsync("luts/grade.bin", new byte[] { 4, 5 }, isModernExclusive: false, Token);
        Assert.Equal(4, Volatile.Read(ref mutationCount));
        Assert.Null(await backend.ReadAdditionalResourceAsync("render-resources/plugins/_modern/host.atomic/luts/grade.bin", Token));
        Assert.Equal(new byte[] { 4, 5 }, await backend.ReadAdditionalResourceAsync("render-resources/plugins/host.atomic/luts/grade.bin", Token));

        // Removing resource and extension each fire 1 OnMutated.
        Assert.True(await storage.RemoveResourceAsync("luts/grade.bin", Token));
        Assert.Equal(5, Volatile.Read(ref mutationCount));
        Assert.True(await storage.RemoveExtensionAsync("state", Token));
        Assert.Equal(6, Volatile.Read(ref mutationCount));

        // Removing absent keys/resources must not trigger spurious OnMutated.
        Assert.False(await storage.RemoveExtensionAsync("state", Token));
        Assert.False(await storage.RemoveResourceAsync("luts/grade.bin", Token));
        Assert.Equal(6, Volatile.Read(ref mutationCount));
    }

    [Fact(Timeout = 15_000)]
    public async Task CorruptGrantsBlockAutoStartUntilSuccessfulSaveResetsPreferencesBlocked()
    {
        string packages = Path.Combine(_root, "corrupt-recover", "packages");
        string bundle = Path.Combine(_root, "corrupt-recover", "bundle");
        string grants = Path.Combine(_root, "corrupt-recover", "grants.json");
        StageFixturePlugin(packages, "user.probe");
        StageFixturePlugin(packages, "failing.start", entryType: "Yukiori.PluginFixture.FailingStartPlugin");
        StageBundledStylePlugin(bundle, "mda.style.star-rail");
        Directory.CreateDirectory(Path.GetDirectoryName(grants)!);
        const string corruptPayload = "{ corrupt json";
        File.WriteAllText(grants, corruptPayload);

        await using var service = CreateService(packages, grants, [bundle],
            PluginPackage.CreateBundlePolicy(typeof(EditorPluginService).Assembly, bundle));
        await service.InitializeAsync(Token);

        Assert.NotNull(service.Diagnostic);
        Assert.All(service.Manager.Plugins, plugin => Assert.Equal(PluginState.Disabled, plugin.State));

        // While preferencesBlocked is true, RefreshAsync must still refuse auto-starting bundled defaults.
        var blockedRefresh = await service.RefreshAsync(Token);
        Assert.True(blockedRefresh.Succeeded, blockedRefresh.Diagnostic);
        Assert.Equal(PluginState.Disabled, service.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);

        // B2: Failed EnablePluginAsync while preferencesBlocked == true must NEVER overwrite grants.json
        // or reset preferencesBlocked (covering both failing StartAsync and unknown plugin IDs).
        var failedStart = await service.EnablePluginAsync("failing.start", Token);
        Assert.False(failedStart.Succeeded);
        Assert.Equal(corruptPayload, File.ReadAllText(grants));
        Assert.NotNull(service.Diagnostic);
        Assert.True(service.GetPluginUnloadToken("failing.start").IsCancellationRequested);

        var failedMissing = await service.EnablePluginAsync("does.not.exist", Token);
        Assert.False(failedMissing.Succeeded);
        Assert.Equal(corruptPayload, File.ReadAllText(grants));
        Assert.NotNull(service.Diagnostic);

        var stillBlockedRefresh = await service.RefreshAsync(Token);
        Assert.True(stillBlockedRefresh.Succeeded, stillBlockedRefresh.Diagnostic);
        Assert.Equal(PluginState.Disabled, service.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);

        // Explicit user enable writes a fresh valid grants.json and resets preferencesBlocked = false.
        var enableUser = await service.EnablePluginAsync("user.probe", Token);
        Assert.True(enableUser.Succeeded, enableUser.Diagnostic);
        Assert.Null(service.Diagnostic);
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(grants)))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Contains(doc.RootElement.GetProperty("enabled").EnumerateArray(),
                item => item.GetProperty("id").GetString() == "user.probe");
        }

        // Now RefreshAsync sees preferencesBlocked == false and restores the bundled default style plugin.
        var recoveredRefresh = await service.RefreshAsync(Token);
        Assert.True(recoveredRefresh.Succeeded, recoveredRefresh.Diagnostic);
        Assert.Equal(PluginState.Active, service.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);
        Assert.Equal(PluginState.Active, service.Manager.Plugins.Single(p => p.Id == "user.probe").State);
    }

    [Fact(Timeout = 15_000)]
    public async Task SaveEnabledNeverSwallowsWriteFailureAndRejectsReparsePointPreferencesPath()
    {
        // Part 1: Blocking destination (directory at grants.json path) causes SaveEnabled failure that must never be swallowed.
        string case1 = Path.Combine(_root, "save-fail");
        string packages1 = Path.Combine(case1, "packages");
        string blockedGrantsDir = Path.Combine(case1, "grants.json");
        StageFixturePlugin(packages1, "save.probe");
        Directory.CreateDirectory(blockedGrantsDir);

        await using (var service = CreateService(packages1, blockedGrantsDir))
        {
            await service.InitializeAsync(Token);
            var enable = await service.EnablePluginAsync("save.probe", Token);
            Assert.False(enable.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(enable.Diagnostic));
            Assert.False(string.IsNullOrWhiteSpace(service.Diagnostic));
            Assert.Empty(Directory.EnumerateFiles(case1, ".enabled-*.tmp"));
        }

        // Part 2: Reparse point on preferences parent directory is rejected across all platforms
        // via the additive AsyncLocal test seam (no hidden shell subprocesses or sensitive P/Invokes).
        string case2 = Path.Combine(_root, "reparse-grants");
        string packages2 = Path.Combine(case2, "packages");
        string simulatedReparseDir = Directory.CreateDirectory(Path.Combine(case2, "prefs-reparse")).FullName;
        StageFixturePlugin(packages2, "reparse.probe");
        string trimmedReparseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(simulatedReparseDir));

        using (PluginPaths.PushAdditionalReparsePointDetectorForTests(
            candidate => PluginPaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(candidate), trimmedReparseDir)))
        {
            string reparseGrants = Path.Combine(simulatedReparseDir, "grants.json");
            await using var service = CreateService(packages2, reparseGrants);
            await service.InitializeAsync(Token);
            Assert.Contains("reparse", service.Diagnostic, StringComparison.OrdinalIgnoreCase);

            var enable = await service.EnablePluginAsync("reparse.probe", Token);
            Assert.False(enable.Succeeded);
            Assert.Contains("reparse", enable.Diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(reparseGrants));
        }

        // On non-Windows platforms, also exercise real OS symlink detection via Directory.CreateSymbolicLink.
        if (!OperatingSystem.IsWindows())
        {
            string case3 = Path.Combine(_root, "symlink-grants");
            string packages3 = Path.Combine(case3, "packages");
            string realOutside = Directory.CreateDirectory(Path.Combine(case3, "outside")).FullName;
            string symlinkDir = Path.Combine(case3, "prefs-symlink");
            StageFixturePlugin(packages3, "symlink.probe");
            Directory.CreateSymbolicLink(symlinkDir, realOutside);

            string symlinkGrants = Path.Combine(symlinkDir, "grants.json");
            await using var service = CreateService(packages3, symlinkGrants);
            await service.InitializeAsync(Token);
            Assert.Contains("reparse", service.Diagnostic, StringComparison.OrdinalIgnoreCase);

            var enable = await service.EnablePluginAsync("symlink.probe", Token);
            Assert.False(enable.Succeeded);
            Assert.Contains("reparse", enable.Diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(realOutside, "grants.json")));
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task ImportAsyncRollsBackExtractedDirectoryAndRescansWhenIncompatibleOrRefreshFails()
    {
        // Case 1: Incompatible plugin (minimumHostVersion = 99.0.0) passes ZIP extraction then fails compatibility scan.
        string case1 = Path.Combine(_root, "import-incompat");
        string packages1 = Path.Combine(case1, "packages");
        string src1 = StageFixturePlugin(Path.Combine(case1, "src"), "too.new", minimumHostVersion: "99.0.0");
        string zip1 = Path.Combine(case1, "too-new.zip");
        ZipFile.CreateFromDirectory(src1, zip1);

        await using (var service = CreateService(packages1, Path.Combine(case1, "grants.json")))
        {
            await service.InitializeAsync(Token);
            var import = await service.ImportAsync(zip1, Token);
            Assert.False(import.Succeeded);
            Assert.Contains("99.0.0", import.Diagnostic, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(packages1, "too.new")));
            Assert.Empty(service.Manager.Plugins);
        }

        // Case 2: Post-install RefreshAsync fails because an already-active plugin's manifest changed on disk.
        string case2 = Path.Combine(_root, "import-refresh-fail");
        string packages2 = Path.Combine(case2, "packages");
        string existingDir = StageFixturePlugin(packages2, "existing.active");
        string src2 = StageFixturePlugin(Path.Combine(case2, "src"), "incoming.valid");
        string zip2 = Path.Combine(case2, "incoming.zip");
        ZipFile.CreateFromDirectory(src2, zip2);

        await using (var service = CreateService(packages2, Path.Combine(case2, "grants.json")))
        {
            await service.InitializeAsync(Token);
            Assert.True((await service.EnablePluginAsync("existing.active", Token)).Succeeded);

            // Mutate active plugin manifest on disk so preserving refresh rejects the scan.
            File.AppendAllText(Path.Combine(existingDir, "mda-plugin.json"), " ");

            var import = await service.ImportAsync(zip2, Token);
            Assert.False(import.Succeeded);
            Assert.Contains("existing.active", import.Diagnostic, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(packages2, "incoming.valid")));
            var onlyPlugin = Assert.Single(service.Manager.Plugins);
            Assert.Equal("existing.active", onlyPlugin.Id);
            Assert.Equal(PluginState.Active, onlyPlugin.State);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task ActiveDependentDisableRejectionDoesNotCancelInFlightTokenAndRedundantEnableDoesNotOrphanIt()
    {
        string caseDir = Path.Combine(_root, "d2bc");
        string packages = Path.Combine(caseDir, "packages");
        StageFixturePlugin(
            packages,
            "d2.base",
            entryType: "Yukiori.PluginFixture.BlockingUiCommandPlugin",
            capabilities: [PluginCapabilities.EditorCommands, PluginCapabilities.EditorUi]);
        StageFixturePlugin(
            packages,
            "d2.consumer",
            dependency: "d2.base");

        var gateUi = new BlockingGateUiService();
        await using var service = CreateService(packages, Path.Combine(caseDir, "grants.json"));
        service.SetUiServiceFactory(_ => gateUi);
        await service.InitializeAsync(Token);
        // B1: Inactive and unknown plugins must return already-canceled tokens without creating CTS entries.
        Assert.True(service.GetPluginUnloadToken("d2.base").IsCancellationRequested);
        Assert.True(service.GetPluginUnloadToken("never.loaded").IsCancellationRequested);
        var enableConsumer = await service.EnablePluginAsync("d2.consumer", Token);
        Assert.True(enableConsumer.Succeeded, enableConsumer.Diagnostic);

        // Start an in-flight command on d2.base and wait until it blocks inside ShowFormAsync.
        var ctx1 = service.CreateCommandContext("d2.base", targetMetadata: new Dictionary<string, string> { ["catchCancel"] = "true" });
        var cmdTask1 = service.RunCommandAsync("d2.base", "blocking-probe", ctx1, Token);
        await gateUi.Entered.WaitAsync(TimeSpan.FromSeconds(5), Token);

        var unloadTokenBefore = service.GetPluginUnloadToken("d2.base");
        Assert.False(unloadTokenBefore.IsCancellationRequested);

        // D2b: Disabling d2.base while d2.consumer is active must fail WITHOUT canceling d2.base's unload token.
        var disableRejected = await service.DisablePluginAsync("d2.base", Token);
        Assert.False(disableRejected.Succeeded);
        Assert.Contains("d2.consumer", disableRejected.Diagnostic, StringComparison.Ordinal);
        Assert.False(unloadTokenBefore.IsCancellationRequested);
        Assert.False(cmdTask1.IsCompleted);

        // D2c: Redundantly enabling an already-active plugin must NOT replace or orphan its live CTS.
        var redundantEnable = await service.EnablePluginAsync("d2.base", Token);
        Assert.True(redundantEnable.Succeeded, redundantEnable.Diagnostic);
        var unloadTokenAfterRedundantEnable = service.GetPluginUnloadToken("d2.base");
        Assert.Equal(unloadTokenBefore, unloadTokenAfterRedundantEnable);
        Assert.False(unloadTokenBefore.IsCancellationRequested);

        // Disabling consumer keeps d2.base running; then disabling d2.base cancels the original in-flight command token!
        Assert.True((await service.DisablePluginAsync("d2.consumer", Token)).Succeeded);
        Assert.False(unloadTokenBefore.IsCancellationRequested);

        var disableBase = await service.DisablePluginAsync("d2.base", Token);
        Assert.True(disableBase.Succeeded, disableBase.Diagnostic);
        Assert.True(unloadTokenBefore.IsCancellationRequested);
        // B1: Re-querying GetPluginUnloadToken after disable must return an already-canceled token.
        Assert.True(service.GetPluginUnloadToken("d2.base").IsCancellationRequested);

        var cmdResult = await cmdTask1.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal("canceled=True", cmdResult.Message);
    }

    [Fact(Timeout = 30_000)]
    public async Task BundledStylePluginsEnforceHashPolicyAndReleaseCollectibleAlcsAfterDisposeAsync()
    {
        // Arm 1: Valid hash policy auto-starts all 3 bundled style plugins; tampered hash is rejected.
        string validBundle = Path.Combine(_root, "styles-valid", "bundle");
        string tamperedBundle = Path.Combine(_root, "styles-tampered", "bundle");
        foreach (string id in EditorPluginService.BundledDefaultPluginIds)
        {
            StageBundledStylePlugin(validBundle, id);
            StageBundledStylePlugin(tamperedBundle, id);
        }

        File.AppendAllText(Path.Combine(tamperedBundle, "mda.style.star-rail", "mda-plugin.json"), " ");
        await using (var tamperedService = CreateService(
            Path.Combine(_root, "styles-tampered", "packages"),
            Path.Combine(_root, "styles-tampered", "grants.json"),
            [tamperedBundle],
            PluginPackage.CreateBundlePolicy(typeof(EditorPluginService).Assembly, tamperedBundle)))
        {
            await tamperedService.InitializeAsync(Token);
            Assert.False(tamperedService.IsBundledDefaultPlugin("mda.style.star-rail"));
            Assert.Equal(PluginState.Disabled, tamperedService.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);
            Assert.True(tamperedService.IsBundledDefaultPlugin("mda.style.wuthering-waves"));
            Assert.Equal(PluginState.Active, tamperedService.Manager.Plugins.Single(p => p.Id == "mda.style.wuthering-waves").State);
            Assert.True(tamperedService.IsBundledDefaultPlugin("mda.style.endfield"));
            Assert.Equal(PluginState.Active, tamperedService.Manager.Plugins.Single(p => p.Id == "mda.style.endfield").State);
        }

        // Arm 2A (Pinned control): External strong ref to a plugin style definition prevents ALC collection even after DisposeAsync.
        var pinnedService = CreateService(
            Path.Combine(_root, "styles-pinned", "packages"),
            Path.Combine(_root, "styles-pinned", "grants.json"),
            [validBundle],
            PluginPackage.CreateBundlePolicy(typeof(EditorPluginService).Assembly, validBundle));
        await pinnedService.InitializeAsync(Token);
        var pinnedHandle = CaptureSingleStrongStyleAndWeakAlc(pinnedService);
        await pinnedService.DisposeAsync();
        Assert.Empty(pinnedService.CurrentStyleCatalog.Styles);
        Assert.Empty(pinnedService.CurrentPostProcessCatalog.Effects);
        Assert.Empty(pinnedService.CurrentSkyCatalog.Environments);
        ForceGcRounds(5);
        Assert.True(pinnedHandle.AlcWeakRef.IsAlive);
        GC.KeepAlive(pinnedHandle.StrongStyleRef);

        // Arm 2B (Released control while keeping EditorPluginService instance alive!):
        // DisposeAsync clears all 3 rendering catalogs so collectible ALCs for all 3 bundled style plugins are GC-collected.
        var releasedService = CreateService(
            Path.Combine(_root, "styles-released", "packages"),
            Path.Combine(_root, "styles-released", "grants.json"),
            [validBundle],
            PluginPackage.CreateBundlePolicy(typeof(EditorPluginService).Assembly, validBundle));
        await releasedService.InitializeAsync(Token);
        WeakReference[] alcWeakRefs = VerifyBundledCatalogsAndCaptureWeakAlcsNoInlining(releasedService);
        Assert.Equal(3, alcWeakRefs.Length);

        // A diagnostic export can still be hashing files when the editor releases the plugins.
        var modules = ExportDiagnosticSession.CaptureManagedModulePaths();
        Assert.Contains(modules, module => module.Location is not null &&
            module.Location.StartsWith(validBundle + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        await releasedService.DisposeAsync();
        Assert.Empty(releasedService.Styles);
        Assert.Empty(releasedService.CurrentStyleCatalog.Styles);
        Assert.Empty(releasedService.CurrentPostProcessCatalog.Effects);
        Assert.Empty(releasedService.CurrentSkyCatalog.Environments);
        // NB1: Explicit BuildActive*Catalog calls after DisposeAsync must return empty catalogs and never re-pin ALCs.
        Assert.Empty(releasedService.BuildActiveStyleCatalog().Styles);
        Assert.Empty(releasedService.BuildActivePostProcessCatalog().Effects);
        Assert.Empty(releasedService.BuildActiveSkyCatalog().Environments);

        bool allCollected = WaitForAllCollected(alcWeakRefs, maxRounds: 30, keepAliveTarget: releasedService);
        Assert.True(allCollected, "All 3 bundled style plugin collectible ALCs must be GC-collected after DisposeAsync even while EditorPluginService remains referenced.");
        GC.KeepAlive(modules);
        GC.KeepAlive(releasedService);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (object StrongStyleRef, WeakReference AlcWeakRef) CaptureSingleStrongStyleAndWeakAlc(EditorPluginService service)
    {
        var ext = service.Styles.First();
        var alc = AssemblyLoadContext.GetLoadContext(ext.Value.GetType().Assembly)
            ?? throw new InvalidOperationException("Style provider must belong to a load context.");
        Assert.True(alc.IsCollectible);
        return (ext.Value, new WeakReference(alc));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] VerifyBundledCatalogsAndCaptureWeakAlcsNoInlining(EditorPluginService service)
    {
        foreach (string id in EditorPluginService.BundledDefaultPluginIds)
        {
            Assert.True(service.IsBundledDefaultPlugin(id));
            Assert.Equal(PluginState.Active, service.Manager.Plugins.Single(p => p.Id == id).State);
        }

        // Populate all 3 rendering catalog caches before DisposeAsync.
        Assert.Equal(3, service.CurrentStyleCatalog.Styles.Count);
        _ = service.CurrentPostProcessCatalog;
        _ = service.CurrentSkyCatalog;

        var weakRefs = new List<WeakReference>();
        foreach (var ext in service.Styles)
        {
            var alc = AssemblyLoadContext.GetLoadContext(ext.Value.GetType().Assembly)
                ?? throw new InvalidOperationException("Style provider must belong to a load context.");
            Assert.True(alc.IsCollectible);
            weakRefs.Add(new WeakReference(alc));
        }
        return weakRefs.ToArray();
    }

    private static bool WaitForAllCollected(WeakReference[] weakRefs, int maxRounds, object keepAliveTarget)
    {
        for (int round = 0; round < maxRounds; round++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.KeepAlive(keepAliveTarget);
            if (weakRefs.All(w => !w.IsAlive))
                return true;
        }
        return weakRefs.All(w => !w.IsAlive);
    }

    private static void ForceGcRounds(int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private static EditorPluginService CreateService(
        string packagesDir,
        string preferencesPath,
        IEnumerable<string>? additionalRoots = null,
        Func<PluginInfo, bool>? isDefaultPlugin = null) =>
        new(
            packagesDir,
            preferencesPath,
            new PluginHostInfo(new Version(0, 2, 0), PluginHostInfo.CurrentApiVersion, "en"),
            additionalRoots,
            isDefaultPlugin,
            settingsDirectory: Path.Combine(Path.GetDirectoryName(preferencesPath)!, "settings"));

    private static string StageFixturePlugin(
        string parent,
        string id,
        string entryType = "Yukiori.PluginFixture.CommandPlugin",
        string minimumHostVersion = "0.1.0",
        string? dependency = null,
        string[]? capabilities = null)
    {
        string target = Directory.CreateDirectory(Path.Combine(parent, id)).FullName;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "PluginFixtures")))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        File.WriteAllBytes(Path.Combine(target, "mda-plugin.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            id,
            name = id,
            version = "1.0.0",
            apiVersion = PluginHostInfo.CurrentApiVersion,
            minimumHostVersion,
            entryAssembly = "Yukiori.PluginFixture.dll",
            entryType,
            dependencies = dependency is null ? Array.Empty<object>() : [new { id = dependency, minimumVersion = "1.0.0" }],
            capabilities = capabilities ?? [PluginCapabilities.EditorCommands]
        }));
        return target;
    }

    private static string StageBundledStylePlugin(string bundleRoot, string id)
    {
        string source = Path.Combine(AppContext.BaseDirectory, "plugins", id);
        string dest = Directory.CreateDirectory(Path.Combine(bundleRoot, id)).FullName;
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        return dest;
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

    private sealed class BlockingGateUiService : IEditorUiService
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();

        public async Task<PluginFormResult?> ShowFormAsync(PluginFormRequest request, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new PluginFormResult(true, new Dictionary<string, object?>());
        }

        public Task<IReadOnlyList<string>?> PickOpenFilesAsync(PluginFilePickerOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>?>(null);
        public Task<string?> PickSaveFileAsync(PluginSaveFilePickerOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(PluginFolderPickerOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
        public Task<T> RunWithProgressAsync<T>(LocalizedText title, Func<IPluginProgressReporter, CancellationToken, Task<T>> work, bool isCancellable = true, CancellationToken cancellationToken = default)
            => work(NoopProgress.Instance, cancellationToken);
        public void NotifyStatus(LocalizedText message, PluginNotificationSeverity severity = PluginNotificationSeverity.Info) { }

        private sealed class NoopProgress : IPluginProgressReporter
        {
            public static readonly NoopProgress Instance = new();
            public void Report(double? progress, LocalizedText? statusMessage = null) { }
        }
    }
}
