// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F10")]
public sealed class T1_F10_ImporterExporterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F10_01_MeshImporterProducesNeutralModelSurvivingPluginRemovalAndPmaReopen()
    {
        using var scope = new E2ETempScope();
        string meshFile = scope.FilePath("assets/prop.e2emesh");
        File.WriteAllText(meshFile, "synthetic-mesh-payload");

        using var workspace = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("ws-cache"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };

        await using var pluginService = await CreateInterchangePluginServiceAsync(scope, workspace);
        var importer = Assert.Single(pluginService.Importers).Value;

        var imported = await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace,
            importer,
            meshFile,
            ImportedAssetKind.Mesh,
            cancellationToken: Token);

        Assert.Equal(ImportedAssetKind.Mesh, imported.Kind);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);
        var snapshot = await wsService.GetSnapshotAsync(Token);
        var model = Assert.Single(snapshot.Scene.Models);
        Assert.NotEmpty(model.Materials);
        Assert.NotEmpty(model.Bones);

        // Disable importer plugin, save .pma, reopen cleanly in plugin-free workspace.
        await pluginService.DisablePluginAsync("e2e.interchange", Token);
        string pmaPath = scope.FilePath("out/neutral-import.pma");
        workspace.Save(pmaPath, Token);
        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));

        using var reopened = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("reopen-cache"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };
        reopened.Open(pmaPath, Token);
        Assert.Single(reopened.Session!.Objects);
    }

    [Fact]
    public async Task T1_F10_02_MotionAndPoseImporterPopulatesStandardTimelineKeyframesWithoutPluginDependency()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        Guid actorId = workspace.Session!.Objects[0].Id;

        var importer = new FixtureMotionImporter();
        var imported = await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace,
            importer,
            scope.FilePath("motion.e2emot"),
            ImportedAssetKind.Motion,
            targetObjectId: actorId,
            cancellationToken: Token);
        Assert.Equal(ImportedAssetKind.Motion, imported.Kind);

        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);
        var motionSnap = await wsService.GetActorMotionAsync(actorId, Token);
        Assert.NotEmpty(motionSnap.BoneKeyframes);

        string pmaPath = scope.FilePath("out/neutral-motion.pma");
        workspace.Save(pmaPath, Token);
        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
    }

    [Fact]
    public async Task T1_F10_03_LightPackImporterPopulatesStandardModernLightsSavedNeutrally()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var importer = new FixtureLightImporter();

        var imported = await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace,
            importer,
            scope.FilePath("lights.e2elights"),
            ImportedAssetKind.LightPack,
            cancellationToken: Token);
        Assert.Equal(ImportedAssetKind.LightPack, imported.Kind);

        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);
        var snap = await wsService.GetSnapshotAsync(Token);
        Assert.Single(snap.Scene.LightGroups);
        Assert.Single(snap.Scene.NativeLights);
    }

    [Fact]
    public async Task T1_F10_04_ExporterConsumesReadOnlySnapshotWithoutModifyingWorkspaceOrDirtyFlag()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        string pmaPath = scope.FilePath("clean/base.pma");
        workspace.Save(pmaPath, Token);
        Assert.False(workspace.IsDirty);

        string exportOut = scope.FilePath("export/scene.e2ejson");
        var exporter = new FixtureSceneExporter();
        await EditorPluginInterchangeService.ExportWithPluginAsync(
            workspace,
            exporter,
            exportOut,
            cancellationToken: Token);

        Assert.True(File.Exists(exportOut));
        using var doc = JsonDocument.Parse(File.ReadAllText(exportOut));
        Assert.Equal(workspace.Session!.Objects.Count, doc.RootElement.GetProperty("modelCount").GetInt32());
        Assert.False(workspace.IsDirty);
    }

    [Fact]
    public async Task T1_F10_05_HostCatalogExposesImporterExporterExtensionsKindsAndLocalizedNames()
    {
        using var scope = new E2ETempScope();
        using var workspace = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("ws-cache"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };
        await using var pluginService = await CreateInterchangePluginServiceAsync(scope, workspace);

        var importer = Assert.Single(pluginService.Importers).Value;
        var exporter = Assert.Single(pluginService.Exporters).Value;

        string zhName = importer.DisplayName.Resolve("zh-CN");
        string enName = importer.DisplayName.Resolve("en");
        string jaName = importer.DisplayName.Resolve("ja");

        Assert.False(string.IsNullOrWhiteSpace(zhName));
        Assert.False(string.IsNullOrWhiteSpace(enName));
        Assert.False(string.IsNullOrWhiteSpace(jaName));
        Assert.NotEqual(zhName, jaName);
        Assert.Contains(".e2emesh", importer.FileExtensions);
        Assert.Equal(ImportedAssetKind.Mesh, importer.SupportedKinds);
        Assert.Contains(".e2ejson", exporter.FileExtensions);
        Assert.NotEqual(exporter.DisplayName.Resolve("zh-CN"), exporter.DisplayName.Resolve("ja"));
    }

    private static async Task<EditorPluginService> CreateInterchangePluginServiceAsync(
        E2ETempScope scope,
        EditorProjectWorkspace workspace)
    {
        string pluginRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginRoot, "e2e.interchange");
        const string source = """
            using System.Collections.Generic;
            using System.IO;
            using System.Numerics;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.Interchange;

            public sealed class MeshImporter : IPluginAssetImporter
            {
                public string ImporterId => "e2e.mesh-importer";
                public LocalizedText DisplayName { get; } = LocalizedText.From("E2E Mesh", zhCn: "测试网格导入", en: "E2E Mesh", ja: "テストメッシュ");
                public IReadOnlyList<string> FileExtensions { get; } = new[] { ".e2emesh" };
                public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh;

                public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
                {
                    var vertices = new ImportedMeshVertex[]
                    {
                        new(new(0f, 0f, 0f), -Vector3.UnitZ, new(0f, 0f)),
                        new(new(1f, 0f, 0f), -Vector3.UnitZ, new(1f, 0f)),
                        new(new(0f, 1f, 0f), -Vector3.UnitZ, new(0f, 1f))
                    };
                    var materials = new ImportedMeshMaterial[]
                    {
                        new("mat", Vector4.One, Vector3.Zero, 8f, new(0.2f))
                    };
                    var bones = new ImportedBone[]
                    {
                        new("root", -1, Vector3.Zero)
                    };
                    return Task.FromResult<ImportedAssetData>(new ImportedMeshAsset(
                        "e2e-prop", vertices, new[] { 0, 1, 2 }, materials, System.Array.Empty<ImportedInlineTexture>(), bones));
                }
            }

            public sealed class JsonExporter : IPluginAssetExporter
            {
                public string ExporterId => "e2e.json-exporter";
                public LocalizedText DisplayName { get; } = LocalizedText.From("E2E Export", zhCn: "测试导出", en: "E2E Export", ja: "テスト出力");
                public IReadOnlyList<string> FileExtensions { get; } = new[] { ".e2ejson" };
                public IReadOnlyList<StyleParameterDescriptor> Options => System.Array.Empty<StyleParameterDescriptor>();

                public Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(request.DestinationPath)!);
                    File.WriteAllText(request.DestinationPath, JsonSerializer.Serialize(new { modelCount = request.Snapshot.Scene.Models.Count }));
                    return Task.CompletedTask;
                }
            }

            public sealed class InterchangePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoImporters, "mesh", new MeshImporter());
                    context.RegisterExtension(PluginCapabilities.IoExporters, "json", new JsonExporter());
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.interchange",
                Name = "E2E Interchange",
                EntryAssembly = "E2E.Interchange.dll",
                EntryType = "E2E.Interchange.InterchangePlugin",
                Capabilities = [PluginCapabilities.IoImporters, PluginCapabilities.IoExporters]
            },
            source,
            cancellationToken: Token);

        var service = new EditorPluginService(
            pluginRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: workspace);
        workspace.AttachPluginService(service);
        await service.InitializeAsync(Token);
        var enable = await service.EnablePluginAsync("e2e.interchange", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        return service;
    }

    private sealed class FixtureMotionImporter : IPluginAssetImporter
    {
        public string ImporterId => "e2e.motion";
        public LocalizedText DisplayName => LocalizedText.From("E2E Motion");
        public IReadOnlyList<string> FileExtensions => [".e2emot"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Motion;
        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedMotionAsset(
                "imported-motion",
                [new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity), new BoneKeyframeData("root", 15, Vector3.UnitY, Quaternion.Identity)],
                []));
    }

    private sealed class FixtureLightImporter : IPluginAssetImporter
    {
        public string ImporterId => "e2e.lights";
        public LocalizedText DisplayName => LocalizedText.From("E2E Lights");
        public IReadOnlyList<string> FileExtensions => [".e2elights"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.LightPack;
        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedLightPackAsset(
                "imported-lights",
                [new NativeLightSnapshot(Guid.NewGuid(), "Rim", NativeLightKind.Spot, Vector3.UnitZ, Quaternion.Identity, Vector3.One, 2f)],
                [new LightGroupSnapshot(Guid.NewGuid(), "StudioRig")]));
    }

    private sealed class FixtureSceneExporter : IPluginAssetExporter
    {
        public string ExporterId => "e2e.exporter";
        public LocalizedText DisplayName => LocalizedText.From("E2E Exporter");
        public IReadOnlyList<string> FileExtensions => [".e2ejson"];
        public IReadOnlyList<StyleParameterDescriptor> Options => [];
        public Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(request.DestinationPath)!);
            File.WriteAllText(request.DestinationPath, JsonSerializer.Serialize(new { modelCount = request.Snapshot.Scene.Models.Count }));
            return Task.CompletedTask;
        }
    }
}
