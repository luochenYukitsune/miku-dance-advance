// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Formats.Interchange;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class MeshImportNoticeTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string PathIn(string file) => Path.Combine(scratch.FullName, file);

    private sealed class Importer(bool weights, bool partition) : IPluginAssetImporter
    {
        public string ImporterId => "test.mesh";
        public LocalizedText DisplayName => LocalizedText.From("Mesh");
        public IReadOnlyList<string> FileExtensions => [".mesh"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh;
        public int Calls { get; private set; }
        public float[] Weights { get; private set; } = [];

        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Weights = File.ReadAllBytes(request.SourcePath).Select(b => (float)b).ToArray();
            ImportedMeshMaterial red = new("Red", new(1, 0, 0, 1), Vector3.Zero, 5, Vector3.One);
            ImportedMeshMaterial blue = new("Blue", new(0, 0, 1, 1), Vector3.Zero, 5, Vector3.One);
            return Task.FromResult<ImportedAssetData>(new ImportedMeshAsset("Triangle",
                [new(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, weights ? [0, 1, 2, 3, 4] : [0], weights ? Weights : [1]),
                 new(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX, [0], [1]),
                 new(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY, [0], [1])],
                [0, 1, 2], partition ? [red, blue] : [red], [],
                Enumerable.Range(0, 5).Select(i => new ImportedBone($"B{i}", -1, Vector3.UnitY * i)).ToArray()));
        }
    }

    private Task WithWindowAsync(Func<EditorWindow, EditorShellViewModel, Task> run) => session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = PathIn("cache");
        var window = new EditorWindow(false, new EditorPreferences(), PathIn("layout.json"));
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsVisible = false;
        try
        {
            window.DataContext = shell;
            window.Show();
            await run(window, shell);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            window.DataContext = null;
            viewport.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token);

    private static string ReadNotice(Window dialog)
    {
        var text = string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.Equal(EditorLocalization.Text("Mda.Text.MeshImport.Title"), dialog.Title);
        Assert.Contains(EditorLocalization.Text("Mda.Text.MeshImport.Keep"), text);
        return text;
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public Task WindowReviewsBeforeStaging(bool weights, bool partition, bool accept) => WithWindowAsync(async (window, shell) =>
    {
        var importer = new Importer(weights, partition);
        string path = PathIn("source.mesh");
        byte[] source = [1, 2, 3, 4, 6];
        File.WriteAllBytes(path, source);
        window.OpenFilePickerOverride = _ => Task.FromResult(new[] { path });
        var ws = shell.Workspace;
        void AssertUnchanged()
        {
            Assert.False(Directory.Exists(PathIn("cache/imported-assets")));
            Assert.Null(ws.Session);
            Assert.False(ws.CanUndo);
            Assert.False(ws.IsDirty);
        }

        var operation = window.RunPluginImportAsync(importer);
        while (!operation.IsCompleted && !window.OwnedWindows.Any())
        {
            Token.ThrowIfCancellationRequested();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        if (weights || partition)
        {
            AssertUnchanged();
            var dialog = Assert.Single(window.OwnedWindows);
            var text = ReadNotice(dialog);
            Assert.Equal(weights, text.Contains(EditorLocalization.Format("Mda.Text.MeshImport.Weights", 1)));
            Assert.Equal(partition, text.Contains(EditorLocalization.Format("Mda.Text.MeshImport.Partition", 1)));
            // A second conversion after confirmation would select a different bone order.
            importer.Weights[0] = 100;
            var buttons = dialog.GetVisualDescendants().OfType<Button>();
            var button = accept ? Assert.Single(buttons, b => b.IsDefault) : Assert.Single(buttons, b => b.IsCancel);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        else Assert.Empty(window.OwnedWindows);
        await operation;
        Assert.Equal(1, importer.Calls);
        Assert.Equal(source, File.ReadAllBytes(path));
        if (!accept)
        {
            AssertUnchanged();
            Assert.Equal(EditorActivityState.Cancelled, shell.ActivityState);
            return;
        }

        var model = Assert.Single(ws.Motions).Model;
        if (weights)
        {
            Assert.Equal(new[] { 4, 3, 2, 1 }, model.Vertices[0].BoneIndices);
            // The dominant slot absorbs the binary32 residual after normalizing the other three.
            const float dominant = 1f - (4f / 15 + 3f / 15 + 2f / 15);
            Assert.Equal(new[] { dominant, 4f / 15, 3f / 15, 2f / 15 }, model.Vertices[0].BoneWeights);
        }
        Assert.Equal(partition ? new[] { 3, 0 } : new[] { 3 }, model.Materials.Select(m => m.FaceVertexCount));
        Assert.True(ws.Undo());
        Assert.Null(ws.Session);
        Assert.False(ws.CanUndo);
    });

    [Fact]
    public async Task RejectedPmxLoadReleasesOnlyItsOwnStagingDirectory() => await session.Dispatch(async () =>
    {
        string path = PathIn("source.mesh");
        byte[] source = [1, 2, 3, 4, 6];
        File.WriteAllBytes(path, source);
        using var ws = new EditorProjectWorkspace
        {
            PackageCacheDirectory = PathIn("cache"),
            Preferences = new EditorPreferences { PmxMaxBytes = 1 }
        };
        var parent = Directory.CreateDirectory(PathIn("cache/imported-assets"));
        string sentinel = Path.Combine(parent.FullName, "prior");
        File.WriteAllBytes(sentinel, source);
        await Assert.ThrowsAsync<InvalidDataException>(() => EditorPluginInterchangeService.ImportWithPluginReviewAsync(
            ws, new Importer(true, true), path, _ => Task.FromResult(true), cancellationToken: Token));
        Assert.Equal(sentinel, Assert.Single(parent.GetFileSystemInfos()).FullName);
        Assert.Equal(source, File.ReadAllBytes(sentinel));
        Assert.Equal(source, File.ReadAllBytes(path));
        Assert.Null(ws.Session);
        Assert.False(ws.CanUndo);
        Assert.False(ws.IsDirty);
        return true;
    }, Token);

    [Fact]
    public async Task CancelDuringReviewLeavesExistingModelAndUndoIntact() => await session.Dispatch(async () =>
    {
        string path = PathIn("source.mesh");
        File.WriteAllBytes(path, [1, 2, 3, 4, 6]);
        using var ws = new EditorProjectWorkspace { PackageCacheDirectory = PathIn("cache") };
        var original = await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws, new Importer(true, true), path, ImportedAssetKind.Mesh, cancellationToken: Token);
        string onlyFile = Assert.Single(Directory.GetFiles(PathIn("cache/imported-assets"), "*", SearchOption.AllDirectories));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var importer = new Importer(true, true);
        int reviews = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EditorPluginInterchangeService.ImportWithPluginReviewAsync(ws, importer, path, report =>
            {
                reviews++;
                Assert.True(Dispatcher.UIThread.CheckAccess());
                var weights = Assert.Single(report.Entries, e => e.Code == ConversionDiagnosticCodes.SkinningWeightsTruncated);
                Assert.Equal(1, weights.AffectedCount);
                Assert.Equal(1d / 16, weights.MaxDeviation);
                Assert.Equal(1, Assert.Single(report.Entries, e => e.Code == ConversionDiagnosticCodes.MaterialPartitionFallbackFirst).AffectedCount);
                Assert.Empty(report.GetByCategory(ConversionDiagnosticCategory.Physics));
                cancel.Cancel();
                return Task.FromResult(true);
            }, cancellationToken: cancel.Token));
        Assert.Equal(1, reviews);
        Assert.Equal(1, importer.Calls);
        Assert.Equal(onlyFile, Assert.Single(Directory.GetFiles(PathIn("cache/imported-assets"), "*", SearchOption.AllDirectories)));
        Assert.Single(Directory.GetDirectories(PathIn("cache/imported-assets")));
        Assert.Equal(original.ObjectId, Assert.Single(ws.Motions).ObjectId);
        Assert.True(ws.Undo());
        Assert.Null(ws.Session);
        Assert.False(ws.CanUndo);
        return true;
    }, Token);

    [Fact]
    public Task NeutralPhysicsLossIsReviewedAndOriginalExtensionSurvives() => WithWindowAsync(async (window, _) =>
    {
        // ImportedMeshAsset has no physics field. Use the richer neutral input, not a synthetic plugin property.
        const string feature = "test.spring";
        byte[] original = [13, 42, 75];
        var source = new ConversionSourceMetadata("test", "tri", proprietaryExtensions:
            [ProprietaryExtensionPayload.FromBytes(feature, original)]);
        var mesh = new NeutralImportedMesh("tri",
            [new(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, [0], [1]),
             new(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX, [0], [1]),
             new(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY, [0], [1])],
            [0, 1, 2], [new("red", Vector4.One, Vector3.Zero, 5, Vector3.One)], [],
            [new("root", -1, Vector3.Zero)]);
        var input = PluginAssetInterchangeConverters.ToConversionInput(mesh, sourceMetadata: source) with
        {
            UnmappedFeatures = [new(ConversionDiagnosticCategory.Physics, feature, "Custom spring", RetainedInExtensions: true)]
        };
        var conversion = NeutralMeshConversionCore.ConvertToPmx(input);
        var loss = Assert.Single(conversion.Diagnostics.GetByFidelity(ConversionFidelity.Lost));
        Assert.Equal(ConversionDiagnosticCodes.PhysicsExternalFeatureLost, loss.Code);
        Assert.True(loss.RecoverableFromSourceMetadata);
        string stage = PathIn("physics");
        var staging = PluginAssetInterchangeConverters.StageReviewedMeshAsync(conversion, stage, report =>
        {
            Assert.Same(conversion.Diagnostics, report);
            return window.ConfirmMeshImportAsync(report);
        }, Token);
        Assert.False(Directory.Exists(stage));
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.Contains(EditorLocalization.Format("Mda.Text.MeshImport.Physics", 1), ReadNotice(dialog));
        dialog.Close();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staging);
        Assert.False(Directory.Exists(stage));
        Assert.True(conversion.Diagnostics.SourceMetadata!.TryGetExtension(feature, out var payload));
        Assert.Equal(original, payload!.ToByteArray());
    });

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
        scratch.Delete(recursive: true);
    }
}
