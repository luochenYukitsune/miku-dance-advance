// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier3;

[Trait("Tier", "Tier3")]
public sealed class T3_CoreDomainsPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void T3_28_FullSolutionArchitectureAndContractsBoundaryAudit()
    {
        // F1 + F8: Verify Contracts v4.0.0.0 neutrality and all Core/D3D12/Classic/App layering invariants.
        RepoGateRunner.VerifyCoreNeutrality();
        RepoGateRunner.VerifyD3D12RenderingDecoupling();
        RepoGateRunner.VerifyD3D12ViewOutputBoundary();
        RepoGateRunner.VerifyClassicIsolation();
        RepoGateRunner.VerifyAppDepsJsonZeroPluginCoupling();

        Assembly contractsAsm = typeof(IMdaPlugin).Assembly;
        Assert.Equal(new Version(4, 0, 0, 0), contractsAsm.GetName().Version);

        foreach (AssemblyName reference in contractsAsm.GetReferencedAssemblies())
        {
            string name = reference.Name ?? string.Empty;
            bool allowed = name.Equals("System.Runtime", StringComparison.Ordinal)
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.Equals("netstandard", StringComparison.Ordinal)
                || name.Equals("mscorlib", StringComparison.Ordinal);
            Assert.True(allowed, $"Yukiori.Plugins.Contracts must only reference BCL/System.Numerics, found '{name}'.");
            Assert.False(name.Contains("Avalonia", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Vortice", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Direct3D", StringComparison.OrdinalIgnoreCase)
                || RepoGateRunner.IsProductAssembly(name),
                $"Forbidden reference '{name}' in Contracts assembly.");
        }

        foreach (Type type in contractsAsm.GetExportedTypes())
        {
            AssertContractTypeNeutral(type);
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertContractTypeNeutral(method.ReturnType);
                foreach (ParameterInfo param in method.GetParameters())
                    AssertContractTypeNeutral(param.ParameterType);
            }
            foreach (ConstructorInfo ctor in type.GetConstructors())
            {
                foreach (ParameterInfo param in ctor.GetParameters())
                    AssertContractTypeNeutral(param.ParameterType);
            }
            foreach (PropertyInfo prop in type.GetProperties())
                AssertContractTypeNeutral(prop.PropertyType);
        }

        static void AssertContractTypeNeutral(Type type)
        {
            string asmName = type.Assembly.GetName().Name ?? string.Empty;
            Assert.False(asmName.Contains("Avalonia", StringComparison.OrdinalIgnoreCase)
                || asmName.Contains("Vortice", StringComparison.OrdinalIgnoreCase)
                || asmName.Contains("Direct3D", StringComparison.OrdinalIgnoreCase)
                || (RepoGateRunner.IsProductAssembly(asmName)
                    && !asmName.Equals("Yukiori.Plugins.Contracts", StringComparison.Ordinal)),
                $"Contracts exported signature leaks non-neutral type '{type.FullName}' from '{asmName}'.");
            if (type.HasElementType && type.GetElementType() is { } elem)
                AssertContractTypeNeutral(elem);
            if (type.IsGenericType)
            {
                foreach (Type arg in type.GetGenericArguments())
                    AssertContractTypeNeutral(arg);
            }
        }
    }

    [Fact]
    public async Task T3_01_ContractsV2CapabilityScopedServiceGatingAndCommandRegistration()
    {
        // F1 + F2: Plugin declaring workspace.read + editor.commands only gets read workspace service and command registration.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/t3-01-read-cmd");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T301Fixture;

            public sealed class ReadAndCommandPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    if (context.Host.ApiVersion != 3)
                        throw new InvalidOperationException("Expected ApiVersion 3.");
                    if (!context.Services.IsCapabilityGranted(PluginCapabilities.WorkspaceRead)
                        || !context.Services.IsCapabilityGranted(PluginCapabilities.EditorCommands))
                        throw new InvalidOperationException("Declared capabilities were not granted.");
                    if (context.Services.IsCapabilityGranted(PluginCapabilities.WorkspaceScene)
                        || context.Services.IsCapabilityGranted(PluginCapabilities.StorageSettings))
                        throw new InvalidOperationException("Undeclared capabilities were unexpectedly granted.");

                    if (!context.Services.TryGetService<IWorkspaceService>(out var workspace) || workspace is null)
                        throw new InvalidOperationException("Expected IWorkspaceService to resolve.");
                    _ = context.Services.GetService<IWorkspaceService>();

                    if (context.Services.TryGetService<IPluginSettingsStorage>(out _)
                        || context.Services.TryGetService<IPluginProjectStorage>(out _)
                        || context.Services.TryGetService<IPluginEventBus>(out _)
                        || context.Services.TryGetService<IEditorUiService>(out _))
                        throw new InvalidOperationException("Undeclared services must return false from TryGetService.");

                    AssertThrowsUnauthorized(() => context.Services.GetService<IPluginSettingsStorage>());
                    AssertThrowsUnauthorized(() => context.Services.GetService<IPluginProjectStorage>());
                    AssertThrowsUnauthorized(() => context.Services.GetService<IPluginEventBus>());
                    AssertThrowsUnauthorized(() => context.Services.GetService<IEditorUiService>());

                    context.RegisterExtension(PluginCapabilities.EditorCommands, "read-check", new ReadCommand(workspace));
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private static void AssertThrowsUnauthorized(Action act)
                {
                    try { act(); }
                    catch (UnauthorizedAccessException) { return; }
                    throw new InvalidOperationException("Expected UnauthorizedAccessException.");
                }

                private sealed class ReadCommand(IWorkspaceService workspace) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Read Check");
                    public LocalizedText? Description => null;

                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        var snapshot = await workspace.GetSnapshotAsync(cancellationToken);
                        bool writeBlocked = false;
                        try
                        {
                            var modelId = snapshot.Scene.Models[0].ObjectId;
                            await workspace.EditAsync("UnauthorizedWrite", tx =>
                            {
                                tx.RenameModel(modelId, "blocked");
                                return ValueTask.CompletedTask;
                            }, cancellationToken);
                        }
                        catch (UnauthorizedAccessException)
                        {
                            writeBlocked = true;
                        }
                        return new PluginCommandResult($"models={snapshot.Scene.Models.Count};writeBlocked={writeBlocked}");
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t301",
                Name = "T3-01 Read+Cmd",
                EntryAssembly = "T301Fixture.dll",
                EntryType = "T301Fixture.ReadAndCommandPlugin",
                Capabilities = [PluginCapabilities.WorkspaceRead, PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("Plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: scope.Subdir("Settings"));
        await host.InitializeAsync(Token);
        var enableResult = await host.Manager.EnableAsync("com.e2e.t301", Token);
        Assert.True(enableResult.Succeeded, enableResult.Diagnostic);

        var cmdExt = Assert.Single(host.Manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var result = await cmdExt.Value.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Contains("models=1", result.Message, StringComparison.Ordinal);
        Assert.Contains("writeBlocked=True", result.Message, StringComparison.Ordinal);
        Assert.NotEqual("blocked", workspace.Session!.Objects[0].Name);
    }

    [Fact]
    public async Task T3_02_CapabilityGatingAndSettingsPersistenceAcrossManifestReload()
    {
        // F2 + F3: Settings persist across enable/disable, then become denied when storage.settings is removed from manifest.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/t3-02-settings");
        string settingsDir = scope.Subdir("Plugins/settings");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T302Fixture;

            public sealed class SettingsTogglePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "settings-probe", new ProbeCommand(context));
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class ProbeCommand(IPluginContext context) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Probe");
                    public LocalizedText? Description => null;

                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext cmdCtx, CancellationToken cancellationToken)
                    {
                        if (cmdCtx.TargetMetadata?.TryGetValue("mode", out var mode) == true && mode == "write")
                        {
                            var storage = context.Services.GetService<IPluginSettingsStorage>();
                            await storage.WriteRawJsonAsync("{\"preset\":\"amber\",\"count\":7}", cancellationToken);
                            return new PluginCommandResult("written");
                        }
                        if (cmdCtx.TargetMetadata?.TryGetValue("mode", out var readMode) == true && readMode == "read")
                        {
                            var storage = context.Services.GetService<IPluginSettingsStorage>();
                            string? raw = await storage.ReadRawJsonAsync(cancellationToken);
                            return new PluginCommandResult(raw ?? "null");
                        }
                        bool granted = context.Services.IsCapabilityGranted(PluginCapabilities.StorageSettings);
                        bool tryOk = context.Services.TryGetService<IPluginSettingsStorage>(out _);
                        bool getThrew = false;
                        try { _ = context.Services.GetService<IPluginSettingsStorage>(); }
                        catch (UnauthorizedAccessException) { getThrew = true; }
                        return new PluginCommandResult($"granted={granted};tryOk={tryOk};getThrew={getThrew}");
                    }
                }
            }
            """;

        var fullSpec = new PluginManifestSpec
        {
            Id = "com.e2e.t302",
            Name = "T3-02 Settings",
            EntryAssembly = "T302Fixture.dll",
            EntryType = "T302Fixture.SettingsTogglePlugin",
            Capabilities = [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings]
        };

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(pluginDir, fullSpec, source, cancellationToken: Token);

        var capabilities = PluginCapabilities.All
            .Select(static id => id == PluginCapabilities.EditorCommands ? new PluginCapability(id, typeof(IPluginCommand)) : new PluginCapability(id))
            .ToArray();
        var settingsStore = new PluginSettingsStore(settingsDir);
        var serviceRegs = new[]
        {
            new PluginServiceRegistration(
                typeof(IPluginSettingsStorage),
                [PluginCapabilities.StorageSettings],
                s => settingsStore.CreateScopedStorage(s.PluginId))
        };

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), capabilities, serviceRegs);
        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("com.e2e.t302", Token)).Succeeded);

        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var writeMeta = new Dictionary<string, string> { ["mode"] = "write" };
        Assert.Equal("written", (await cmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, writeMeta), Token)).Message);
        string expectedSettingsFile = Path.Combine(settingsDir, "com.e2e.t302.json");
        Assert.True(File.Exists(expectedSettingsFile));

        // Disable and re-enable: settings persist.
        Assert.True((await manager.DisableAsync("com.e2e.t302", Token)).Succeeded);
        Assert.True((await manager.EnableAsync("com.e2e.t302", Token)).Succeeded);
        cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var readMeta = new Dictionary<string, string> { ["mode"] = "read" };
        string readBack = (await cmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, readMeta), Token)).Message;
        Assert.Contains("\"preset\":\"amber\"", readBack, StringComparison.Ordinal);

        // Remove storage.settings from manifest, refresh and re-enable: access denied.
        Assert.True((await manager.DisableAsync("com.e2e.t302", Token)).Succeeded);
        PluginPackageBuilder.WriteManifest(pluginDir, new PluginManifestSpec
        {
            Id = fullSpec.Id,
            Name = fullSpec.Name,
            EntryAssembly = fullSpec.EntryAssembly,
            EntryType = fullSpec.EntryType,
            Capabilities = [PluginCapabilities.EditorCommands]
        });
        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("com.e2e.t302", Token)).Succeeded);

        cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var denyRes = await cmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Equal("granted=False;tryOk=False;getThrew=True", denyRes.Message);
        Assert.True(File.Exists(expectedSettingsFile));
    }

    [Fact]
    public async Task T3_03_ProjectStorageModernExclusivePmaPmcPmaRoundTrip()
    {
        // F3 + F12: Modern-marked plugin extension + resource archive to org.mda.project-conversion in .pmc and restore in .pma2.
        using var scope = new E2ETempScope();
        var backend = new InMemoryPluginProjectStorageBackend();
        using var storage = new ScopedPluginProjectStorage(backend, "com.e2e.demo");

        byte[] lutPayload = [11, 22, 33, 44, 55, 66, 77, 88];
        await storage.WriteExtensionJsonAsync("data", "{\"preset\":\"neon\",\"gain\":1.5}", isModernExclusive: true, Token);
        await storage.WriteResourceAsync("lut.bin", lutPayload, isModernExclusive: true, Token);

        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);
        var extensions = backend.ExtensionsSnapshot.ToDictionary(
            static kv => kv.Key,
            static kv => JsonDocument.Parse(kv.Value).RootElement.Clone(),
            StringComparer.Ordinal);
        var resources = backend.ResourcesSnapshot.ToDictionary(
            static kv => kv.Key,
            static kv => (ReadOnlyMemory<byte>)kv.Value,
            StringComparer.Ordinal);

        string pma1 = scope.FilePath("out/source.pma");
        PmaProjectStore.Save(pma1, session, new PmaSaveOptions
        {
            CacheDirectory = scope.Subdir("save-pma1"),
            OptionalExtensions = extensions,
            AdditionalResources = resources
        }, Token);
        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pma1));

        string pmcPath = scope.FilePath("out/converted.pmc");
        PmaProjectStore.ConvertPackage(pma1, pmcPath, scope.Subdir("conv-to-pmc"), Token);
        string[] pmcKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmcPath);
        Assert.DoesNotContain("plugin.com.e2e.demo.data", pmcKeys);
        Assert.Contains(PmaProjectStore.ConversionExtensionName, pmcKeys);

        // Edit in Classic store and save back to .pmc.
        string pmcEdited = scope.FilePath("out/edited.pmc");
        using (var loadedClassic = D3D9ClassicProjectStore.Load(
            pmcPath,
            scope.Subdir("load-pmc"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token))
        {
            var actor = loadedClassic.Session.Objects[0];
            loadedClassic.Session.Edit(edit => edit.Composition.SetObjectMetadata(actor.Id, "classic-renamed", actor.Role), Token);
            D3D9ClassicProjectStore.Save(pmcEdited, loadedClassic.Session, new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-pmc2"),
                OptionalExtensions = loadedClassic.OptionalExtensions
            }, Token);
        }

        string pma2 = scope.FilePath("out/restored.pma");
        PmaProjectStore.ConvertPackage(pmcEdited, pma2, scope.Subdir("conv-to-pma"), Token);

        using var reopened = PmaProjectStore.Load(
            pma2,
            scope.Subdir("load-pma2"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);

        Assert.Equal("classic-renamed", reopened.Session.Objects[0].Name);
        Assert.True(reopened.OptionalExtensions.TryGetValue("plugin.com.e2e.demo.data", out var restoredJson));
        Assert.Equal("neon", restoredJson.GetProperty("preset").GetString());
        Assert.Equal(1.5, restoredJson.GetProperty("gain").GetDouble(), 4);

        string expectedResourcePath = PluginProjectNamespace.FormatResourcePath("com.e2e.demo", "lut.bin", isModernExclusive: true);
        Assert.Equal(lutPayload, reopened.ReadResource(expectedResourcePath));
    }

    [Fact]
    public async Task T3_04_EventBusOrderingEditAsyncRollbackZeroEventsAndSeekCoalescing()
    {
        // F4 + F11: Successful EditAsync emits ordered scene event; failed EditAsync emits zero mutation events; Seek burst coalesces FrameChanged.
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
        await using var host = new EditorPluginService(
            scope.Subdir("Plugins"),
            scope.FilePath("Plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: scope.Subdir("Settings"));
        await host.InitializeAsync(Token);
        workspace.AttachPluginService(host);
        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());

        var sceneEvents = new List<SceneChangedEvent>();
        var receivedFrames = new List<double>();
        var finalFrameReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var s1 = host.EventBus.Subscribe<SceneChangedEvent>(evt =>
        {
            lock (sceneEvents) sceneEvents.Add(evt);
        });
        using var s2 = host.EventBus.Subscribe<FrameChangedEvent>(async (evt, ct) =>
        {
            await Task.Delay(10, ct);
            lock (receivedFrames)
            {
                receivedFrames.Add(evt.CurrentFrame);
                if (Math.Abs(evt.CurrentFrame - 99.0) < 0.001)
                    finalFrameReached.TrySetResult();
            }
        });

        Guid actorId = workspace.Session!.Objects[0].Id;
        var okResult = await wsSvc.EditAsync("RenameCommit", tx =>
        {
            tx.RenameModel(actorId, "committed-name");
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(okResult.Succeeded);

        // Allow async subscriber queue to drain.
        await Task.Delay(100, Token);
        int countAfterCommit;
        lock (sceneEvents) countAfterCommit = sceneEvents.Count;
        Assert.True(countAfterCommit >= 1);

        // Failed throwing EditAsync must roll back and emit zero mutation events.
        var failResult = await wsSvc.EditAsync("FailTx", tx =>
        {
            tx.RenameModel(actorId, "rolled-back-name");
            throw new InvalidOperationException("tx abort");
        }, Token);
        Assert.False(failResult.Succeeded);
        await Task.Delay(100, Token);

        Assert.Equal("committed-name", workspace.Session.Objects[0].Name);
        lock (sceneEvents) Assert.Equal(countAfterCommit, sceneEvents.Count);

        // Burst 100 Seek calls: intermediate frames coalesce, strictly monotonic, final frame == 99.
        for (int f = 0; f < 100; f++)
            await wsSvc.SeekAsync(f, runPhysicsPreRoll: false, Token);

        await finalFrameReached.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        lock (receivedFrames)
        {
            Assert.True(receivedFrames.Count < 100, $"Expected coalesced frames < 100, got {receivedFrames.Count}.");
            Assert.Equal(99.0, receivedFrames[^1]);
            for (int i = 1; i < receivedFrames.Count; i++)
                Assert.True(receivedFrames[i] >= receivedFrames[i - 1], "FrameChanged events arrived out of order.");
        }
    }

    [Fact]
    public async Task T3_11_ImporterOutputsNeutralAssetsAndSurvivesPluginRemovalInPma()
    {
        // F10 + F12: Importer commits mesh/motion/light neutrally; after deleting importer plugin, reopened .pma retains full behavior.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string importerDir = scope.Subdir("Plugins/t3-11-importer");

        const string importerSource = """
            using System;
            using System.Collections.Generic;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T311Fixture;

            public sealed class NeutralImporterPlugin : IMdaPlugin, IPluginAssetImporter
            {
                public string ImporterId => "neutral-pack-importer";
                public LocalizedText DisplayName => LocalizedText.From("Neutral Pack");
                public IReadOnlyList<string> FileExtensions => [".npack"];
                public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh | ImportedAssetKind.Motion | ImportedAssetKind.LightPack;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoImporters, ImporterId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
                {
                    if (request.PreferredKind == ImportedAssetKind.Motion)
                    {
                        return Task.FromResult<ImportedAssetData>(new ImportedMotionAsset(
                            "imported-motion",
                            [new BoneKeyframeData("root", 20, new Vector3(1f, 2f, 3f), Quaternion.Identity)],
                            []));
                    }
                    if (request.PreferredKind == ImportedAssetKind.LightPack)
                    {
                        return Task.FromResult<ImportedAssetData>(new ImportedLightPackAsset(
                            "imported-lights",
                            [new NativeLightSnapshot(Guid.NewGuid(), "key-npack", NativeLightKind.Point, Vector3.UnitY * 3f, Quaternion.Identity, new Vector3(1f, 0.9f, 0.8f), 2.5f)],
                            []));
                    }
                    return Task.FromResult<ImportedAssetData>(new ImportedMeshAsset(
                        "imported-mesh",
                        [
                            new ImportedMeshVertex(new Vector3(-1, 0, 0), Vector3.UnitZ, Vector2.Zero),
                            new ImportedMeshVertex(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0.5f, 1f)),
                            new ImportedMeshVertex(new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX)
                        ],
                        [0, 1, 2],
                        [new ImportedMeshMaterial("mat0", Vector4.One, Vector3.One * 0.2f, 8f, Vector3.One * 0.3f)],
                        [],
                        [new ImportedBone("root", -1, Vector3.Zero)]));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            importerDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t311.importer",
                Name = "T3-11 Importer",
                EntryAssembly = "T311Fixture.dll",
                EntryType = "T311Fixture.NeutralImporterPlugin",
                Capabilities = [PluginCapabilities.IoImporters]
            },
            importerSource,
            cancellationToken: Token);

        string dummyPack = scope.FilePath("assets/sample.npack");
        Directory.CreateDirectory(Path.GetDirectoryName(dummyPack)!);
        File.WriteAllText(dummyPack, "neutral-pack");
        string pmaPath = scope.FilePath("out/imported.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

        await ImportWithFixturePluginAndSavePmaAsync(
            pluginsRoot,
            scope.FilePath("Plugins/enabled1.json"),
            scope.Subdir("Settings1"),
            scope.Subdir("ws-cache-1"),
            dummyPack,
            pmaPath,
            Token);

        // Delete importer plugin completely and reopen .pma with zero plugins installed.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            try
            {
                Directory.Delete(importerDir, recursive: true);
                break;
            }
            catch (UnauthorizedAccessException) when (attempt < 9)
            {
                await Task.Delay(50, Token);
            }
            catch (IOException) when (attempt < 9)
            {
                await Task.Delay(50, Token);
            }
        }
        Assert.False(Directory.Exists(importerDir));
        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));

        using var cleanWorkspace = new EditorProjectWorkspace();
        cleanWorkspace.PackageCacheDirectory = scope.Subdir("ws-cache-2");
        cleanWorkspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
        await using var cleanHost = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("Plugins/enabled2.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: cleanWorkspace,
            settingsDirectory: scope.Subdir("Settings2"));
        await cleanHost.InitializeAsync(Token);
        cleanWorkspace.AttachPluginService(cleanHost);
        Assert.Empty(cleanHost.Manager.Plugins);

        cleanWorkspace.Open(pmaPath, Token);
        var loadedObject = Assert.Single(cleanWorkspace.Session!.Objects);
        Assert.Equal("imported-mesh", loadedObject.Name);
        var loadedActor = Assert.Single(cleanWorkspace.Motions);
        var rootKey = Assert.Single(loadedActor.Motion.BoneKeyframes, static k => k.BoneName == "root" && k.Frame == 20u);
        Assert.Equal(new Vector3(1f, 2f, 3f), rootKey.Translation);
        var loadedLight = Assert.Single(cleanWorkspace.Session.Lighting.Lights);
        Assert.Equal("key-npack", loadedLight.Name);
        Assert.Equal(2.5f, loadedLight.Intensity, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ImportWithFixturePluginAndSavePmaAsync(
        string pluginsRoot,
        string enabledJsonPath,
        string settingsDirectory,
        string wsCacheDirectory,
        string dummyPack,
        string pmaPath,
        CancellationToken cancellationToken)
    {
        using var workspace = new EditorProjectWorkspace();
        workspace.PackageCacheDirectory = wsCacheDirectory;
        workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

        await using var host = new EditorPluginService(
            pluginsRoot,
            enabledJsonPath,
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: settingsDirectory);
        await host.InitializeAsync(cancellationToken);
        workspace.AttachPluginService(host);
        Assert.True((await host.Manager.EnableAsync("com.e2e.t311.importer", cancellationToken)).Succeeded);

        var importer = Assert.Single(host.Manager.Extensions.GetExtensions<IPluginAssetImporter>(PluginCapabilities.IoImporters)).Value;
        await EditorPluginInterchangeService.ImportWithPluginAsync(workspace, importer, dummyPack, ImportedAssetKind.Mesh, cancellationToken: cancellationToken);
        await EditorPluginInterchangeService.ImportWithPluginAsync(workspace, importer, dummyPack, ImportedAssetKind.Motion, cancellationToken: cancellationToken);
        await EditorPluginInterchangeService.ImportWithPluginAsync(workspace, importer, dummyPack, ImportedAssetKind.LightPack, cancellationToken: cancellationToken);
        workspace.Save(pmaPath, cancellationToken);

        Assert.True((await host.Manager.DisableAsync("com.e2e.t311.importer", cancellationToken)).Succeeded);
    }

    [Fact]
    public async Task T3_12_AssetImporterAndExporterWithSingleStepUndo()
    {
        // F10 + F11: Exercise F10 plugin importer/exporter + single-step Undo, AND multi-domain EditAsync("ImportAsset") + F10 exporter + single-step Undo.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/t3-12-interchange");

        const string pluginSource = """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Numerics;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T312Fixture;

            public sealed class InterchangePlugin : IMdaPlugin, IPluginAssetImporter, IPluginAssetExporter
            {
                public string ImporterId => "t312-importer";
                public string ExporterId => "t312-exporter";
                public LocalizedText DisplayName => LocalizedText.From("T3-12 Interchange");
                IReadOnlyList<string> IPluginAssetImporter.FileExtensions => [".t312"];
                IReadOnlyList<string> IPluginAssetExporter.FileExtensions => [".json"];
                public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh;
                public IReadOnlyList<StyleParameterDescriptor> Options => [];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoImporters, ImporterId, this);
                    context.RegisterExtension(PluginCapabilities.IoExporters, ExporterId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
                    => Task.FromResult<ImportedAssetData>(new ImportedMeshAsset(
                        "plugin-imported-mesh",
                        [
                            new ImportedMeshVertex(new Vector3(-1, 0, 0), Vector3.UnitZ, Vector2.Zero),
                            new ImportedMeshVertex(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0.5f, 1f)),
                            new ImportedMeshVertex(new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX)
                        ],
                        [0, 1, 2],
                        [new ImportedMeshMaterial("mat0", Vector4.One, Vector3.One * 0.2f, 8f, Vector3.One * 0.3f)],
                        [],
                        [new ImportedBone("root", -1, Vector3.Zero)]));

                public async Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
                {
                    string json = JsonSerializer.Serialize(new
                    {
                        models = request.Snapshot.Scene.Models.Select(static m => m.Name).ToArray(),
                        lights = request.Snapshot.Scene.NativeLights.Select(static l => l.Name).ToArray(),
                        actorBoneKeyCount = request.ActorMotion?.BoneKeyframes.Count ?? 0
                    });
                    await File.WriteAllTextAsync(request.DestinationPath, json, cancellationToken);
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t312.interchange",
                Name = "T3-12 Interchange",
                EntryAssembly = "T312Fixture.dll",
                EntryType = "T312Fixture.InterchangePlugin",
                Capabilities = [PluginCapabilities.IoImporters, PluginCapabilities.IoExporters]
            },
            pluginSource,
            cancellationToken: Token);

        string dummyMeshPath = scope.FilePath("assets/plugin-asset.t312");
        Directory.CreateDirectory(Path.GetDirectoryName(dummyMeshPath)!);
        File.WriteAllText(dummyMeshPath, "t312-mesh");

        string importedModelPath = scope.FilePath("assets/extra.pmx");
        File.WriteAllBytes(importedModelPath, SyntheticAssetBuilders.CreateMinimalPmxBytes("imported-extra"));
        File.WriteAllBytes(scope.FilePath("assets/texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220));

        string exportImportPath = scope.FilePath("export/after-plugin-import.json");
        string exportEditPath = scope.FilePath("export/after-edit-import.json");
        Directory.CreateDirectory(Path.GetDirectoryName(exportImportPath)!);

        await RunInterchangeWithSingleStepUndoAsync(
            scope,
            pluginsRoot,
            dummyMeshPath,
            importedModelPath,
            exportImportPath,
            exportEditPath,
            Token);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunInterchangeWithSingleStepUndoAsync(
        E2ETempScope scope,
        string pluginsRoot,
        string dummyMeshPath,
        string importedModelPath,
        string exportImportPath,
        string exportEditPath,
        CancellationToken cancellationToken)
    {
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, cancellationToken);
        workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("Plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: scope.Subdir("Settings"));
        await host.InitializeAsync(cancellationToken);
        workspace.AttachPluginService(host);
        Assert.True((await host.Manager.EnableAsync("com.e2e.t312.interchange", cancellationToken)).Succeeded);

        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());
        var importer = Assert.Single(host.Manager.Extensions.GetExtensions<IPluginAssetImporter>(PluginCapabilities.IoImporters)).Value;
        var exporter = Assert.Single(host.Manager.Extensions.GetExtensions<IPluginAssetExporter>(PluginCapabilities.IoExporters)).Value;

        var baseline = await wsSvc.GetSnapshotAsync(cancellationToken);
        int initialModels = baseline.Scene.Models.Count;
        int initialLights = baseline.Scene.NativeLights.Count;

        // 1. Plugin importer -> plugin exporter -> single-step Undo.
        var importedCommit = await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace,
            importer,
            dummyMeshPath,
            ImportedAssetKind.Mesh,
            defaultMeshRole: WorkspaceModelRole.Prop,
            cancellationToken: cancellationToken);
        Assert.Equal(ImportedAssetKind.Mesh, importedCommit.Kind);
        Assert.NotNull(importedCommit.ObjectId);

        var afterPluginImport = await wsSvc.GetSnapshotAsync(cancellationToken);
        Assert.Equal(initialModels + 1, afterPluginImport.Scene.Models.Count);

        await EditorPluginInterchangeService.ExportWithPluginAsync(
            workspace,
            exporter,
            exportImportPath,
            actorObjectId: importedCommit.ObjectId,
            cancellationToken: cancellationToken);
        using (var doc1 = JsonDocument.Parse(await File.ReadAllTextAsync(exportImportPath, cancellationToken)))
        {
            string[] models = doc1.RootElement.GetProperty("models").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Contains("plugin-imported-mesh", models);
        }

        Assert.True(workspace.Undo());
        var afterPluginUndo = await wsSvc.GetSnapshotAsync(cancellationToken);
        Assert.Equal(initialModels, afterPluginUndo.Scene.Models.Count);

        // 2. Multi-domain EditAsync("ImportAsset") -> plugin exporter -> single-step Undo across all 3 domains.
        Guid addedModelId = Guid.Empty;
        var editRes = await wsSvc.EditAsync("ImportAsset", async tx =>
        {
            var model = await tx.AddModelAsync(new WorkspaceAddModelRequest(importedModelPath, "imported-extra", WorkspaceModelRole.Prop), cancellationToken);
            addedModelId = model.ObjectId;
            tx.RegisterBoneKeyframes(model.ObjectId, [new BoneKeyframeData("root", 15, Vector3.UnitY, Quaternion.Identity)]);
            tx.AddNativeLight(new NativeLightSnapshot(Guid.NewGuid(), "imported-light", NativeLightKind.Spot, Vector3.UnitY * 4f, Quaternion.Identity, Vector3.One));
        }, cancellationToken);
        Assert.True(editRes.Succeeded, editRes.ErrorMessage);

        var afterImport = await wsSvc.GetSnapshotAsync(cancellationToken);
        Assert.Equal(initialModels + 1, afterImport.Scene.Models.Count);
        Assert.Equal(initialLights + 1, afterImport.Scene.NativeLights.Count);

        await EditorPluginInterchangeService.ExportWithPluginAsync(
            workspace,
            exporter,
            exportEditPath,
            actorObjectId: addedModelId,
            cancellationToken: cancellationToken);
        using (var doc2 = JsonDocument.Parse(await File.ReadAllTextAsync(exportEditPath, cancellationToken)))
        {
            string[] models = doc2.RootElement.GetProperty("models").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            string[] lights = doc2.RootElement.GetProperty("lights").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Contains("imported-extra", models);
            Assert.Contains("imported-light", lights);
            Assert.Equal(1, doc2.RootElement.GetProperty("actorBoneKeyCount").GetInt32());
        }

        // Single Undo reverts model, motion keyframes, and light in 1 step.
        Assert.True(workspace.Undo());
        var afterUndo = await wsSvc.GetSnapshotAsync(cancellationToken);
        Assert.Equal(initialModels, afterUndo.Scene.Models.Count);
        Assert.Equal(initialLights, afterUndo.Scene.NativeLights.Count);
        Assert.DoesNotContain(afterUndo.Scene.Models, m => m.ObjectId == addedModelId);

        Assert.True((await host.Manager.DisableAsync("com.e2e.t312.interchange", cancellationToken)).Succeeded);
    }

    [Fact]
    public async Task T3_17_PluginLifecycleWithEventBusSubscriptionIsolation()
    {
        // F2 + F4: Observer receives lifecycle/domain events in order; target stops receiving events once disabled.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string targetDir = scope.Subdir("Plugins/t3-17-target");

        const string targetSource = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T317Fixture;

            public sealed class TargetEventPlugin : IMdaPlugin
            {
                public static int ReceivedCount;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    var bus = context.Services.GetService<IPluginEventBus>();
                    bus.Subscribe<SceneChangedEvent>(_ => Interlocked.Increment(ref ReceivedCount));
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "ping", new PingCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class PingCommand : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Ping");
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext c, CancellationToken ct)
                        => ValueTask.FromResult(new PluginCommandResult($"count={Volatile.Read(ref ReceivedCount)}"));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            targetDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t317.target",
                Name = "T3-17 Target",
                EntryAssembly = "T317Fixture.dll",
                EntryType = "T317Fixture.TargetEventPlugin",
                Capabilities = [PluginCapabilities.EditorEvents, PluginCapabilities.EditorCommands]
            },
            targetSource,
            cancellationToken: Token);

        await using var eventBus = new PluginEventBus();
        var observerEvents = new List<string>();
        using var obsSub = eventBus.Subscribe<SceneChangedEvent>(evt =>
        {
            lock (observerEvents) observerEvents.Add(evt.ChangeKind);
        });

        var capabilities = PluginCapabilities.All
            .Select(static id => id == PluginCapabilities.EditorCommands ? new PluginCapability(id, typeof(IPluginCommand)) : new PluginCapability(id))
            .ToArray();
        var serviceRegs = new[]
        {
            new PluginServiceRegistration(typeof(IPluginEventBus), [PluginCapabilities.EditorEvents], s => eventBus.CreateScope(s.PluginId))
        };

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), capabilities, serviceRegs);
        int lifecycleChanges = 0;
        manager.PluginsChanged += (_, _) => Interlocked.Increment(ref lifecycleChanges);

        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("com.e2e.t317.target", Token)).Succeeded);

        eventBus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "step-1"));
        await Task.Delay(80, Token);

        var pingCmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var res1 = await pingCmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Equal("count=1", res1.Message);

        Assert.True((await manager.DisableAsync("com.e2e.t317.target", Token)).Succeeded);
        eventBus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "step-2"));
        await Task.Delay(80, Token);

        lock (observerEvents)
            Assert.Equal(["step-1", "step-2"], observerEvents);
        Assert.True(Volatile.Read(ref lifecycleChanges) >= 3);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
    }

    [Fact]
    public async Task T3_18_ProjectSavedEventTriggersSettingsAndProjectStorageWithoutDeadlock()
    {
        // F3 + F4: Plugin handles ProjectSavedEvent by writing settings and project extension without deadlocking.
        using var scope = new E2ETempScope();
        string settingsDir = scope.Subdir("Plugins/settings");
        var settingsStore = new PluginSettingsStore(settingsDir);
        var projectBackend = new InMemoryPluginProjectStorageBackend();

        using var scopedSettings = (IDisposable)settingsStore.CreateScopedStorage("com.e2e.t318");
        var settings = (IPluginSettingsStorage)scopedSettings;
        using var projectStorage = new ScopedPluginProjectStorage(projectBackend, "com.e2e.t318");

        await using var bus = new PluginEventBus();
        await using var scopedBus = (IAsyncDisposable)bus.CreateScope("com.e2e.t318");
        var typedBus = (IPluginEventBus)scopedBus;

        var savedHandled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = typedBus.Subscribe<ProjectSavedEvent>(async (evt, ct) =>
        {
            await settings.WriteRawJsonAsync($"{{\"lastSavedPath\":\"{Path.GetFileName(evt.ProjectPath)}\"}}", ct);
            savedHandled.TrySetResult(evt.ProjectPath ?? string.Empty);
        });

        await projectStorage.WriteExtensionJsonAsync("meta", "{\"savedBy\":\"t318\"}", isModernExclusive: false, Token);

        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);
        string pmaPath = scope.FilePath("out/t318.pma");
        PmaProjectStore.Save(pmaPath, session, new PmaSaveOptions
        {
            CacheDirectory = scope.Subdir("save-cache"),
            OptionalExtensions = projectBackend.ExtensionsSnapshot.ToDictionary(
                static kv => kv.Key,
                static kv => JsonDocument.Parse(kv.Value).RootElement.Clone(),
                StringComparer.Ordinal)
        }, Token);

        bus.Publish(new ProjectSavedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), pmaPath, "Modern"));
        string handledPath = await savedHandled.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(pmaPath, handledPath);

        string? settingsJson = await settings.ReadRawJsonAsync(Token);
        Assert.NotNull(settingsJson);
        Assert.Contains("t318.pma", settingsJson, StringComparison.Ordinal);
        Assert.Contains("plugin.com.e2e.t318.meta", SyntheticAssetBuilders.GetOptionalExtensionKeys(pmaPath));
    }

    [Fact]
    public async Task T3_24_EditAsyncUpdatesAllFourExtensionBlocksAndUndoRevertsPmaSnapshot()
    {
        // F11 + F12: Single EditAsync modifies StyleGlobalParameters, post-process stack, sky config + plugin.x.val; Undo reverts rendering blocks.
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

        await using var host = new EditorPluginService(
            scope.Subdir("Plugins"),
            scope.FilePath("Plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: scope.Subdir("Settings"));
        await host.InitializeAsync(Token);
        workspace.AttachPluginService(host);
        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());
        using var pluginStorage = new ScopedPluginProjectStorage(workspace.PluginStorageBackend, "x");

        string pmaBefore = scope.FilePath("out/before.pma");
        string pmaAfter = scope.FilePath("out/after.pma");
        string pmaUndone = scope.FilePath("out/undone.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaBefore)!);
        workspace.Save(pmaBefore, Token);

        var editResult = await wsSvc.EditAsync("LookDevAllExtensions", tx =>
        {
            tx.SetStyleGlobalParameters("org.mda.style.default", new StyleMaterialBindingData(
                "org.mda.style.default",
                "default",
                NumberValues: new Dictionary<string, double> { ["ShadowStrength"] = 0.88 }));
            tx.SetPostProcessStack([new PostProcessEntryConfig("fx.bloom.custom", true)]);
            tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.procedural.demo"));
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(editResult.Succeeded, editResult.ErrorMessage);
        await pluginStorage.WriteExtensionJsonAsync("val", "{\"step\":42}", isModernExclusive: false, Token);

        workspace.Save(pmaAfter, Token);
        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaAfter));
        string[] afterKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmaAfter);
        Assert.Contains(PmaProjectStore.StyleGlobalParametersExtensionName, afterKeys);
        Assert.Contains(PmaProjectStore.PostProcessStackExtensionName, afterKeys);
        Assert.Contains(PmaProjectStore.SkyEnvironmentExtensionName, afterKeys);
        Assert.Contains("plugin.x.val", afterKeys);

        Assert.True(workspace.Undo());
        workspace.Save(pmaUndone, Token);

        string[] undoneKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmaUndone);
        Assert.DoesNotContain(PmaProjectStore.StyleGlobalParametersExtensionName, undoneKeys);
        Assert.DoesNotContain(PmaProjectStore.PostProcessStackExtensionName, undoneKeys);
        Assert.DoesNotContain(PmaProjectStore.SkyEnvironmentExtensionName, undoneKeys);
    }
}
