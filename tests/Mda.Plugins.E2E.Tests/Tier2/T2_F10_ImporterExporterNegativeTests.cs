// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F10")]
public sealed class T2_F10_ImporterExporterNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F10_01_ThrowingOrCorruptImporterLeavesWorkspaceSceneSelectionAndDirtyFlagUntouched()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        string cleanPma = scope.FilePath("clean.pma");
        workspace.Save(cleanPma, Token);
        Assert.False(workspace.IsDirty);

        string corruptFile = scope.FilePath("corrupt.e2emesh");
        File.WriteAllBytes(corruptFile, [0xFF, 0x00, 0xFE]);

        var failingImporter = new FaultyImporter(_ => throw new InvalidDataException("Corrupt mesh header."));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            EditorPluginInterchangeService.ImportWithPluginAsync(workspace, failingImporter, corruptFile, cancellationToken: Token));

        Assert.Single(workspace.Session!.Objects);
        Assert.False(workspace.IsDirty);
    }

    [Fact]
    public async Task T2_F10_02_EmptyFileOrUnsupportedExtensionRejectedWithoutPartialModelsOrArtifacts()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        string emptyFile = scope.FilePath("empty.xyz");
        File.WriteAllBytes(emptyFile, []);

        var importer = new FaultyImporter(req =>
        {
            if (new FileInfo(req.SourcePath).Length == 0 || !req.SourcePath.EndsWith(".e2emesh", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Unsupported or empty asset file.");
            return Task.FromResult<ImportedAssetData>(new ImportedPoseAsset("empty", [], []));
        });

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            EditorPluginInterchangeService.ImportWithPluginAsync(workspace, importer, emptyFile, cancellationToken: Token));
        Assert.Single(workspace.Session!.Objects);
    }

    [Fact]
    public async Task T2_F10_03_ImporterProducesNeutralDataWithZeroRequiredExtensionsInSavedPma()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var importer = new FaultyImporter(_ => Task.FromResult<ImportedAssetData>(
            new ImportedPoseAsset("neutral-pose", [new ImportedBonePose("root", Vector3.UnitY, Quaternion.Identity)], [])));

        await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace,
            importer,
            scope.FilePath("pose.e2epose"),
            ImportedAssetKind.Pose,
            cancellationToken: Token);

        string pmaPath = scope.FilePath("out/after-import.pma");
        workspace.Save(pmaPath, Token);

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
    }

    [Fact]
    public async Task T2_F10_04_ThrowingExporterProvidesImmutableSnapshotOnlyAndLeavesWorkspaceUntouched()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        string cleanPma = scope.FilePath("clean.pma");
        workspace.Save(cleanPma, Token);
        Assert.False(workspace.IsDirty);

        string outPath = scope.FilePath("export/failed.e2ejson");
        var exporter = new FaultyExporter(req =>
        {
            Assert.Single(req.Snapshot.Scene.Models);
            throw new IOException("Disk full mid-export");
        });

        await Assert.ThrowsAsync<IOException>(() =>
            EditorPluginInterchangeService.ExportWithPluginAsync(workspace, exporter, outPath, cancellationToken: Token));
        Assert.False(File.Exists(outPath));
        Assert.Single(workspace.Session!.Objects);
        Assert.False(workspace.IsDirty);
    }

    [Fact]
    public async Task T2_F10_05_PreCanceledTokenAbortsImportAndExportCleanly()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var importer = new FaultyImporter(async _ =>
        {
            await Task.Delay(50, cts.Token);
            return new ImportedPoseAsset("never", [], []);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EditorPluginInterchangeService.ImportWithPluginAsync(
                workspace,
                importer,
                scope.FilePath("a.e2epose"),
                cancellationToken: cts.Token));

        var exporter = new FaultyExporter(async _ => await Task.Delay(50, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EditorPluginInterchangeService.ExportWithPluginAsync(
                workspace,
                exporter,
                scope.FilePath("never.e2ejson"),
                cancellationToken: cts.Token));
    }

    private sealed class FaultyImporter(Func<PluginAssetImportRequest, Task<ImportedAssetData>> handler) : IPluginAssetImporter
    {
        public string ImporterId => "e2e.faulty-imp";
        public LocalizedText DisplayName => LocalizedText.From("Faulty Imp");
        public IReadOnlyList<string> FileExtensions => [".e2emesh", ".e2epose"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh | ImportedAssetKind.Pose;
        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => handler(request);
    }

    private sealed class FaultyExporter(Func<PluginAssetExportRequest, Task> handler) : IPluginAssetExporter
    {
        public string ExporterId => "e2e.faulty-exp";
        public LocalizedText DisplayName => LocalizedText.From("Faulty Exp");
        public IReadOnlyList<string> FileExtensions => [".e2ejson"];
        public IReadOnlyList<StyleParameterDescriptor> Options => [];
        public Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
            => handler(request);
    }
}
