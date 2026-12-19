// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    private static OutputSettingsDraft OutputDraft(OutputSettingsViewModel model)
    {
        Assert.True(model.TryCreate(out var draft), model.ValidationMessage);
        Assert.NotNull(draft);
        Assert.Equal(draft.Preset.Export.Quality, draft.Request.Quality);
        return draft;
    }

    [Fact]
    public async Task AutomaticExportAa_FollowsNewDocumentAndStageRatherThanLastMachineChoice()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            workspace.PackageCacheDirectory = files.Path("cache");
            Assert.Equal(FrameAntialiasing.Off, OutputDraft(shell.CreateOutputSettingsViewModel()).Request.Quality!.Antialiasing);
            files.AddModel(workspace, role: ModelRole.Character);
            var automatic = OutputDraft(shell.CreateOutputSettingsViewModel());
            Assert.True(automatic.AutomaticAntialiasing);
            Assert.Equal(FrameAntialiasing.Msaa4X, automatic.Request.Quality!.Antialiasing);
            Assert.Equal(1, automatic.Request.Quality.SpatialSamples);
            Assert.Equal(FrameAntialiasing.Smaa1X, EditorRenderEngineOptions.DefaultPreviewQuality(workspace.RenderEngine).Antialiasing);
            EditorPreferences.SaveOutputSettings(automatic, files.Path("settings.json"));
            shell.ApplyOutputSettings(EditorPreferences.LoadOutputSettings(out var diagnostic, files.Path("settings.json"))!);
            Assert.Null(diagnostic);
            Assert.True(shell.OutputSettings!.AutomaticAntialiasing);

            // A current-version PMA created without the editor's new-project defaults is still an old document.
            PmaProjectStore.Save(files.Path("legacy.pma"), workspace.Session!, cancellationToken: Token);
            workspace.Save(files.Path("new.pma"), Token);
            workspace.Open(files.Path("new.pma"), Token);
            Assert.Equal(FrameAntialiasing.Msaa4X, OutputDraft(shell.CreateOutputSettingsViewModel()).Request.Quality!.Antialiasing);

            string stage = files.Path("stage.pmx");
            var stageModel = EditorRecoveryPmaIntegrationTests.Model();
            File.WriteAllBytes(stage, PmxWriter.ToBytes(stageModel));
            workspace.AddModel(stage, EditorProjectWorkspace.CreateModelAsset(stageModel, stage, Token),
                new EditorModelImportOptions(new ModelPurpose(ModelRole.Environment, PhysicalStage: true)));
            var stageOutput = shell.CreateOutputSettingsViewModel();
            Assert.False(stageOutput.HasPhysicalStageConflict);
            var stageAuto = OutputDraft(stageOutput);
            Assert.True(stageAuto.AutomaticAntialiasing);
            Assert.Equal(FrameAntialiasing.Off, stageAuto.Request.Quality!.Antialiasing);
            shell.ApplyOutputSettings(stageAuto);
            Assert.True(workspace.Undo());
            Assert.Equal(FrameAntialiasing.Msaa4X, OutputDraft(shell.CreateOutputSettingsViewModel()).Request.Quality!.Antialiasing);
            workspace.Open(files.Path("legacy.pma"), Token);
            Assert.Equal(FrameAntialiasing.Off, OutputDraft(shell.CreateOutputSettingsViewModel()).Request.Quality!.Antialiasing);
            workspace.Save(files.Path("legacy-resaved.pma"), Token);
            workspace.Open(files.Path("legacy-resaved.pma"), Token);
            Assert.Equal(FrameAntialiasing.Off, OutputDraft(shell.CreateOutputSettingsViewModel()).Request.Quality!.Antialiasing);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticExportAa_FilteredModernSaveDoesNotReintroduceTheExtension(bool removeExplicitly)
    {
        using var files = new Fixture();
        using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
        files.AddModel(modern, role: ModelRole.Character);
        modern.Save(files.Path("source.pma"), Token);
        modern.Open(files.Path("source.pma"), Token);
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(modern));
        string filtered = files.Path("filtered.pma");
        var selection = new PmaContentSelection([PmaProjectStore.AutomaticExportAaExtensionName]);
        modern.RenderEngine.Persistence.Save(filtered, modern, new PmaSaveOptions
        {
            CacheDirectory = modern.PackageCacheDirectory,
            ContentSelection = removeExplicitly ? null : selection,
            RemovedOptionalExtensions = removeExplicitly ? new HashSet<string> { PmaProjectStore.AutomaticExportAaExtensionName } : null,
            ValidationOptions = new() { ContentSelection = selection }
        }, Token);
        modern.Open(filtered, Token);
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(modern));
    }

    [Fact]
    public async Task AutomaticExportAa_ClassicCopyOpensWithoutModernExtensionAndRoundTrips()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
            files.AddModel(modern, EditorExportPaletteGpuIntegrationTests.Model(), ModelRole.Character);
            var bitmap = EditorClassicToonPackageTests.Bitmap();
            string copy = files.Path("converted.pmc");
            var report = await modern.ExportConvertedCopyAsync(copy, Token, cancellation =>
                [new(0, "fixture", "default.bmp", bitmap, EditorTextureLoader.Decode(bitmap, "default.bmp", cancellation))]);
            using var classic = new EditorProjectWorkspace(files.ProductionEngine()) { PackageCacheDirectory = files.Path("classic-cache") };
            classic.Open(copy, Token);
            Assert.Single(classic.Session!.Objects);
            Assert.Null(EditorRenderEngineOptions.AutomaticExportAa(classic));
            Assert.Contains(PmaProjectStore.AutomaticExportAaExtensionName, report.OmittedExtensions);
            string back = files.Path("back.pma");
            Assert.True((await classic.ExportConvertedCopyAsync(back, Token)).RestoredArchive);
            using var restored = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("restored-cache") };
            restored.Open(back, Token);
            Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(restored));
            return true;
        }, Token);

    [Fact]
    public async Task AutomaticExportAa_OutputControlSeparatesOffAndExplicit4XFromAutomaticAfterReload()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            files.AddModel(shell.Workspace, role: ModelRole.Character);
            var initial = OutputDraft(shell.CreateOutputSettingsViewModel());
            Assert.True(initial.AutomaticAntialiasing);
            shell.ApplyOutputSettings(initial);
            EditorWindow.CopyPreviewQualityToExport(shell, new(Antialiasing: FrameAntialiasing.Msaa4X, SpatialSamples: 1),
                persistPreferences: false, isClassic: false);
            var model = shell.CreateOutputSettingsViewModel();
            var dialog = new OutputSettingsWindow(model, queryGiCapabilities: _ => Task.FromResult(new EditorPreviewCapabilities()));
            dialog.Show();
            try
            {
                dialog.FindControl<TabControl>("OutputTabs")!.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                var box = dialog.FindControl<ComboBox>("AntialiasingBox")!;
                var four = EditorLocalization.Text("Mda.Text.Preview.AaMsaa4x");
                Assert.Equal(four, box.SelectedItem?.ToString());
                Assert.False(OutputDraft(model).AutomaticAntialiasing);

                void Select(string label, FrameAntialiasing mode, bool automatic)
                {
                    box.SelectedItem = Assert.Single(box.Items.Cast<OutputSettingsChoice>(), choice => choice.Label == label);
                    Dispatcher.UIThread.RunJobs();
                    var draft = OutputDraft(model);
                    Assert.Equal(automatic, draft.AutomaticAntialiasing);
                    Assert.Equal(mode, draft.Request.Quality!.Antialiasing);
                    string path = files.Path("settings.json");
                    EditorPreferences.SaveOutputSettings(draft, path);
                    shell.ApplyOutputSettings(EditorPreferences.LoadOutputSettings(out var diagnostic, path)!);
                    Assert.Null(diagnostic);
                    var restored = shell.CreateOutputSettingsViewModel();
                    Assert.Equal(label, restored.AntialiasingModes[restored.AntialiasingIndex].Label);
                    Assert.Equal(automatic, OutputDraft(restored).AutomaticAntialiasing);
                }

                Select(EditorLocalization.Text("Mda.Text.Context.OptionOff"), FrameAntialiasing.Off, false);
                Select(EditorLocalization.Text("自动"), FrameAntialiasing.Msaa4X, true);
                Select(four, FrameAntialiasing.Msaa4X, false);
            }
            finally { dialog.Close(); Dispatcher.UIThread.RunJobs(); }
            return true;
        }, Token);

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, FrameAntialiasing.Off)]
    [InlineData(2, FrameAntialiasing.Smaa1X)]
    public async Task AutomaticExportAa_ExplicitSettingsAndOlderSnapshotsStayExplicit(int index, FrameAntialiasing? expected)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            files.AddModel(shell.Workspace, role: ModelRole.Character);
            var model = shell.CreateOutputSettingsViewModel();
            model.AntialiasingIndex = index;
            var manual = OutputDraft(model);
            Assert.False(manual.AutomaticAntialiasing);
            Assert.Equal(expected, manual.Request.Quality!.Antialiasing);
            string path = files.Path("manual.json");
            EditorPreferences.SaveOutputSettings(manual, path);
            var old = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            Assert.False(old.ContainsKey("automaticAntialiasing"));
            shell.ApplyOutputSettings(EditorPreferences.LoadOutputSettings(out var diagnostic, path)!);
            Assert.Null(diagnostic);
            var reopened = shell.CreateOutputSettingsViewModel();
            Assert.Equal(index, reopened.AntialiasingIndex);
            Assert.Equal(expected, OutputDraft(reopened).Request.Quality!.Antialiasing);
            return true;
        }, Token);

    [Fact]
    public async Task AutomaticExportAa_HonorsSpatialSamplingMemoryAndCopyFromPreview()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            files.AddModel(shell.Workspace, role: ModelRole.Character);
            var model = shell.CreateOutputSettingsViewModel();
            model.SpatialIndex = 2;
            var spatial = OutputDraft(model);
            Assert.Equal(2, spatial.Request.Quality!.SpatialSamples);
            Assert.Equal(FrameAntialiasing.Off, spatial.Request.Quality.Antialiasing);
            model.SpatialIndex = 1;
            model.CaptureMemoryIndex = (int)ViewCaptureMemoryMode.LowMemory;
            Assert.Equal(FrameAntialiasing.Off, OutputDraft(model).Request.Quality!.Antialiasing);
            model.CaptureMemoryIndex = (int)ViewCaptureMemoryMode.Auto;
            var automatic = OutputDraft(model);
            Assert.Equal(FrameAntialiasing.Msaa4X, automatic.Request.Quality!.Antialiasing);
            shell.ApplyOutputSettings(automatic);
            EditorWindow.CopyPreviewQualityToExport(shell, new(Antialiasing: FrameAntialiasing.Msaa2X),
                persistPreferences: false, isClassic: false);
            var copied = OutputDraft(shell.CreateOutputSettingsViewModel());
            Assert.False(copied.AutomaticAntialiasing);
            Assert.Equal(FrameAntialiasing.Msaa2X, copied.Request.Quality!.Antialiasing);
            return true;
        }, Token);

    [Fact]
    [Trait("Category", "Gpu")]
    public async Task AutomaticExportAa_DefaultPngPreservesSubpixelCoverageAndExplicitOffDoesNot()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            files.AddModel(shell.Workspace, EditorExportPaletteGpuIntegrationTests.Model(), ModelRole.Character);
            var model = shell.CreateOutputSettingsViewModel();
            model.MediaKindIndex = (int)OutputMediaKind.PngImage;
            model.TransparentBackground = true;
            model.Width = model.Height = 96;

            async Task<byte[]> ExportAlpha(string name)
            {
                model.Destination = files.Path(name);
                var draft = OutputDraft(model);
                var result = await EditorExportService.ExportAsync(shell.Workspace, draft, null, null, token: Token);
                Assert.Equal(1, result.CompletedFrames);
                using var bitmap = SkiaSharp.SKBitmap.Decode(model.Destination);
                Assert.Equal(96, bitmap.Width);
                var alpha = bitmap.Pixels.Select(pixel => pixel.Alpha).ToArray();
                Assert.Contains((byte)0, alpha);
                Assert.Contains((byte)255, alpha);
                return alpha;
            }

            var automatic = await ExportAlpha("automatic.png");
            model.AntialiasingIndex = 1;
            var manual = await ExportAlpha("manual.png");
            Assert.Contains(automatic, value => value is > 0 and < 255);
            Assert.DoesNotContain(manual, value => value is > 0 and < 255);
            return true;
        }, Token);

    [Fact]
    public void AutomaticExportAa_BudgetsAllFiveV2AttachmentsAtCaptureResolution()
    {
        const int width = 1920, height = 1080;
        var quality = new ViewQualityOptions(Antialiasing: FrameAntialiasing.Msaa4X, SpatialSamples: 1);
        var request = new ViewRenderRequest(width, height, quality) { AllowMsaaFallback = true };
        var baseBytes = PreviewQualityResourceEstimator.Estimate(quality with { Antialiasing = FrameAntialiasing.Off },
            width, height).EstimatedRenderBufferBytes;
        const ulong perSample = (8 + 8 + 8 + 4 + 8) * 3UL * width * height;
        ulong four = (ulong)baseBytes + 4 * perSample, two = (ulong)baseBytes + 2 * perSample;
        Assert.Same(request, D3D12ViewRenderer.AdmitAutomaticMsaa(request, four));
        Assert.Equal(FrameAntialiasing.Msaa2X, D3D12ViewRenderer.AdmitAutomaticMsaa(request, four - 1).EffectiveQuality.Antialiasing);
        Assert.Equal(FrameAntialiasing.Msaa2X, D3D12ViewRenderer.AdmitAutomaticMsaa(request, two).EffectiveQuality.Antialiasing);
        Assert.Equal(FrameAntialiasing.Off, D3D12ViewRenderer.AdmitAutomaticMsaa(request, two - 1).EffectiveQuality.Antialiasing);
        Assert.Equal(FrameAntialiasing.Off, D3D12ViewRenderer.AdmitAutomaticMsaa(request, 0).EffectiveQuality.Antialiasing);
        Assert.Equal(FrameAntialiasing.Off, D3D12ViewRenderer.AdmitAutomaticMsaa(
            request with { Width = width * 2, Height = height * 2 }, four).EffectiveQuality.Antialiasing);
        Assert.Same(quality, request.Quality);
    }
}
