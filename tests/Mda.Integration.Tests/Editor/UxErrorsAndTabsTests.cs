// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class UxErrorsAndTabsTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DescribeActivityFailureSurfacesLocalizedBusinessErrorsAndKeepsFallbackForUnknownExceptions()
        => await session.Dispatch(() =>
        {
            string previousLanguage = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("zh-CN");
                string genericFallback = EditorLocalization.Text("操作未完成。请查看技术详情。");
                string previewFallback = EditorLocalization.Text("预览暂不可用。请重试，或查看技术详情。");

                Exception[] localizedErrors =
                [
                    EditorLocalization.Error("Mda.Text.FileDrop.InvalidSelection"),
                    EditorLocalization.OutOfRange("draft", "输出区间超出工程的最后关键帧。"),
                    EditorLocalization.InvalidOperation("Mda.Text.SceneVmd.NoTracks"),
                    EditorLocalization.InvalidData("Mda.Text.Recovery.ForeignFormat", ".pmc"),
                    EditorLocalization.NotSupported("Mda.Text.FileOpen.EngineMismatch"),
                    new AggregateException(EditorLocalization.InvalidOperation("Mda.Text.Project.StaleUpgrade"))
                ];

                foreach (var error in localizedErrors)
                {
                    string summary = EditorShellViewModel.DescribeActivityFailure(error, previewFailure: false);
                    string expected = error is AggregateException agg ? agg.InnerException!.Message : error.Message;
                    Assert.Equal(expected, summary);
                    Assert.NotEqual(genericFallback, summary);
                }

                // Dynamic re-localization on language switch (both IEditorLocalizedException and attached InvalidData).
                var mismatch = EditorLocalization.NotSupported("Mda.Text.FileOpen.EngineMismatch");
                var foreignFormat = EditorLocalization.InvalidData("Mda.Text.Recovery.ForeignFormat", ".pmc");
                string zhForeignFormat = EditorShellViewModel.DescribeActivityFailure(foreignFormat, previewFailure: false);
                EditorLocalization.SetLanguage("en");
                Assert.Equal(EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"),
                    EditorShellViewModel.DescribeActivityFailure(mismatch, previewFailure: false));
                string enForeignFormat = EditorShellViewModel.DescribeActivityFailure(foreignFormat, previewFailure: false);
                Assert.Equal(EditorLocalization.Format("Mda.Text.Recovery.ForeignFormat", ".pmc"), enForeignFormat);
                Assert.NotEqual(zhForeignFormat, enForeignFormat);
                EditorLocalization.SetLanguage("zh-CN");
                Assert.Equal(zhForeignFormat,
                    EditorShellViewModel.DescribeActivityFailure(foreignFormat, previewFailure: false));

                // Blank localized template must fall back rather than surface whitespace.
                var blankLocalized = EditorLocalization.InvalidData("   ");
                Assert.Null(EditorLocalization.TryGetLocalizedMessage(blankLocalized));
                Assert.Equal(genericFallback, EditorShellViewModel.DescribeActivityFailure(blankLocalized, previewFailure: false));

                // Strict whitelist: TryGetLocalizedMessageArg never falls back to raw Exception.Message.
                Assert.False(EditorLocalization.TryGetLocalizedMessageArg(new IOException("private/path/access denied"), out object? unannotatedArg));
                Assert.Null(unannotatedArg);

                // Preserved domain exception classifications: PmaTextureAliasException and PmxFormatException.
                var aliasError = new PmaTextureAliasException("model.pmx", "tex/body.png", "body.png");
                string expectedAlias = EditorLocalization.Format("Mda.Text.Project.TextureShortName", "model.pmx", "tex/body.png", "body.png");
                Assert.Equal(expectedAlias, EditorShellViewModel.DescribeActivityFailure(aliasError, previewFailure: false));
                Assert.Equal(expectedAlias, EditorShellViewModel.DescribeActivityFailure(aliasError, previewFailure: true));

                var pmxError = new PmxFormatException("header.magic", 0, "invalid magic");
                Assert.Equal(EditorLocalization.Text("无法读取模型文件。"),
                    EditorShellViewModel.DescribeActivityFailure(pmxError, previewFailure: false));
                Assert.Equal(previewFallback,
                    EditorShellViewModel.DescribeActivityFailure(pmxError, previewFailure: true));

                // Unknown system exceptions must keep the generic fallback and never leak internal details.
                Exception[] unknownErrors =
                [
                    new InvalidOperationException("internal secret stack context"),
                    new InvalidDataException("raw decoder offset 0x1234"),
                    new NotSupportedException("internal unsupported codec"),
                    new ArgumentException("raw parameter detail"),
                    new IOException("private/path/access denied"),
                    new AggregateException(
                        EditorLocalization.InvalidOperation("Mda.Text.SceneVmd.NoTracks"),
                        new InvalidOperationException("secondary unknown"))
                ];

                foreach (var error in unknownErrors)
                {
                    Assert.Equal(genericFallback, EditorShellViewModel.DescribeActivityFailure(error, previewFailure: false));
                    Assert.Equal(previewFallback, EditorShellViewModel.DescribeActivityFailure(error, previewFailure: true));
                }

                return true;
            }
            finally
            {
                EditorLocalization.SetLanguage(previousLanguage);
            }
        }, Token);

    [Fact]
    public async Task TextureLoaderAndExportServiceThrowLocalizedExceptionsRecognizedByActivitySummary()
        => await session.Dispatch(async () =>
        {
            string previousLanguage = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("zh-CN");
                string genericFallback = EditorLocalization.Text("操作未完成。请查看技术详情。");

                var outsideError = Assert.ThrowsAny<InvalidDataException>(() =>
                    EditorTextureLoader.ResolveLocalPath(AppContext.BaseDirectory, "../outside.png"));
                Assert.Equal(EditorLocalization.Format("贴图路径超出模型目录：{0}", "../outside.png"),
                    EditorShellViewModel.DescribeActivityFailure(outsideError, previewFailure: false));

                string absPath = Path.Combine(AppContext.BaseDirectory, "abs.png");
                var absoluteError = Assert.ThrowsAny<InvalidDataException>(() =>
                    EditorTextureLoader.ResolveLocalPath(AppContext.BaseDirectory, absPath));
                Assert.Equal(EditorLocalization.Format("贴图路径必须是模型目录内的相对路径：{0}", absPath),
                    EditorShellViewModel.DescribeActivityFailure(absoluteError, previewFailure: false));

                var decodeError = Assert.ThrowsAny<InvalidDataException>(() =>
                    EditorTextureLoader.Decode(new byte[] { 1, 2, 3, 4 }, "corrupt.png", Token));
                string decodeSummary = EditorShellViewModel.DescribeActivityFailure(decodeError, previewFailure: false);
                Assert.Equal(decodeError.Message, decodeSummary);
                Assert.Contains("corrupt.png", decodeSummary);
                Assert.NotEqual(genericFallback, decodeSummary);

                // Export service: empty workspace (no session) -> localized InvalidOperationException.
                using var emptyWorkspace = new EditorProjectWorkspace();
                var imageDraft = CreateImageDraft(Path.Combine(AppContext.BaseDirectory, "unused.png"), endFrame: 0);
                var noModelError = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                    EditorExportService.ExportAsync(emptyWorkspace, imageDraft, null, null, token: Token));
                Assert.Equal(EditorLocalization.Text("请先载入模型。"),
                    EditorShellViewModel.DescribeActivityFailure(noModelError, previewFailure: false));

                // Export service: end frame beyond duration -> localized ArgumentOutOfRangeException.
                using var workspace = new EditorProjectWorkspace();
                string modelPath = Path.Combine(AppContext.BaseDirectory, "export-range-model.pmx");
                workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(EditorRecoveryPmaIntegrationTests.Model(), modelPath, Token), ModelRole.Prop);
                var outOfRangeDraft = CreateImageDraft(Path.Combine(AppContext.BaseDirectory, "unused-range.png"), endFrame: 999);
                var rangeError = await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(() =>
                    EditorExportService.ExportAsync(workspace, outOfRangeDraft, null, null, token: Token));
                Assert.Equal(EditorLocalization.Text("输出区间超出工程的最后关键帧。"),
                    EditorShellViewModel.DescribeActivityFailure(rangeError, previewFailure: false));

                // Export service: invalid video FFmpeg path -> localized ArgumentException.
                var videoDraft = CreateVideoDraft(Path.Combine(AppContext.BaseDirectory, "unused-video.mp4"));
                var toolError = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                    EditorExportService.ExportAsync(workspace, videoDraft, "relative\\ffmpeg.exe", null, token: Token));
                Assert.Equal(EditorLocalization.Format("请在设置中选择 {0} 的完整可执行文件路径。", "FFmpeg"),
                    EditorShellViewModel.DescribeActivityFailure(toolError, previewFailure: false));

                return true;
            }
            finally
            {
                EditorLocalization.SetLanguage(previousLanguage);
            }
        }, Token);

    [Fact]
    public async Task TextureLoaderDecodeKeepsUnknownExceptionsSafeAndLocalizesTgaRleTruncation()
        => await session.Dispatch(() =>
        {
            string previousLanguage = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("zh-CN");
                string genericFallback = EditorLocalization.Text("操作未完成。请查看技术详情。");
                string previewFallback = EditorLocalization.Text("预览暂不可用。请重试，或查看技术详情。");

                // 1. Unknown IOException with private path must NOT be promoted to localized UI summary.
                using var ioStream = new ThrowingReadStream(new IOException("private/vault/texture-secret.png: access denied"));
                var ioDecodeError = Assert.Throws<InvalidDataException>(() =>
                    EditorTextureLoader.Decode(ioStream, "secret.png", Token));
                Assert.IsType<IOException>(ioDecodeError.InnerException);
                Assert.Null(EditorLocalization.TryGetLocalizedMessage(ioDecodeError));
                string ioSummary = EditorShellViewModel.DescribeActivityFailure(ioDecodeError, previewFailure: false);
                Assert.Equal(genericFallback, ioSummary);
                Assert.DoesNotContain("private/vault", ioSummary, StringComparison.Ordinal);
                Assert.DoesNotContain("access denied", ioSummary, StringComparison.Ordinal);
                Assert.Equal(previewFallback, EditorShellViewModel.DescribeActivityFailure(ioDecodeError, previewFailure: true));

                // 2. Other unknown system exceptions (e.g. OverflowException) must also fall back safely.
                using var overflowStream = new ThrowingReadStream(new OverflowException("internal arithmetic overflow"));
                var overflowDecodeError = Assert.Throws<InvalidDataException>(() =>
                    EditorTextureLoader.Decode(overflowStream, "overflow.png", Token));
                Assert.IsType<OverflowException>(overflowDecodeError.InnerException);
                Assert.Null(EditorLocalization.TryGetLocalizedMessage(overflowDecodeError));
                Assert.Equal(genericFallback, EditorShellViewModel.DescribeActivityFailure(overflowDecodeError, previewFailure: false));

                // 3. Truncated TGA RLE packet header (EOF before packet byte) carries localized carrier and re-localizes on language switch.
                byte[] rleHeaderOnly = BuildRle32BitTgaHeader(width: 2, height: 1);
                var rlePacketEof = Assert.Throws<InvalidDataException>(() =>
                    EditorTextureLoader.Decode(rleHeaderOnly, "rle-packet-eof.tga", Token));
                Assert.IsType<EndOfStreamException>(rlePacketEof.InnerException);
                string zhPacketSummary = EditorShellViewModel.DescribeActivityFailure(rlePacketEof, previewFailure: false);
                Assert.Equal(EditorLocalization.Format("无法载入贴图“{0}”：{1}", "rle-packet-eof.tga", EditorLocalization.Text("TGA RLE 数据不完整。")),
                    zhPacketSummary);
                EditorLocalization.SetLanguage("en");
                string enPacketSummary = EditorShellViewModel.DescribeActivityFailure(rlePacketEof, previewFailure: false);
                Assert.Equal(EditorLocalization.Format("无法载入贴图“{0}”：{1}", "rle-packet-eof.tga", EditorLocalization.Text("TGA RLE 数据不完整。")),
                    enPacketSummary);
                Assert.NotEqual(zhPacketSummary, enPacketSummary);
                EditorLocalization.SetLanguage("zh-CN");

                // 4. Truncated TGA RLE pixel payload (EOF mid-packet) carries localized carrier and re-localizes on language switch.
                byte[] rleTruncatedPixel = [.. rleHeaderOnly, 0x81, 0x11, 0x22]; // RLE repeat 2 pixels (needs 4 bytes), only 2 present.
                var rlePixelEof = Assert.Throws<InvalidDataException>(() =>
                    EditorTextureLoader.Decode(rleTruncatedPixel, "rle-pixel-eof.tga", Token));
                Assert.IsType<EndOfStreamException>(rlePixelEof.InnerException);
                string zhPixelSummary = EditorShellViewModel.DescribeActivityFailure(rlePixelEof, previewFailure: false);
                Assert.Equal(EditorLocalization.Format("无法载入贴图“{0}”：{1}", "rle-pixel-eof.tga", EditorLocalization.Text("TGA RLE 像素数据不完整。")),
                    zhPixelSummary);
                EditorLocalization.SetLanguage("en");
                string enPixelSummary = EditorShellViewModel.DescribeActivityFailure(rlePixelEof, previewFailure: false);
                Assert.Equal(EditorLocalization.Format("无法载入贴图“{0}”：{1}", "rle-pixel-eof.tga", EditorLocalization.Text("TGA RLE 像素数据不完整。")),
                    enPixelSummary);
                Assert.NotEqual(zhPixelSummary, enPixelSummary);

                return true;
            }
            finally
            {
                EditorLocalization.SetLanguage(previousLanguage);
            }
        }, Token);

    [Fact]
    public async Task EditorWindowSurfacesLocalizedErrorInPopupAndStatusBarForEngineMismatchAndInvalidDraft()
        => await session.Dispatch(async () =>
        {
            using var shell = new EditorShellViewModel();
            var window = new EditorWindow(false) { DataContext = shell };
            window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
            window.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // 1. Engine mismatch in OpenAssociatedFileAsync surfaces localized message in popup + status bar.
                var mismatchRequest = new EditorFileOpenRequest("classic.pmc", EditorFileOpenKind.Project, EditorProjectFormat.Classic);
                Task<bool> openTask = window.OpenAssociatedFileAsync(mismatchRequest);
                var errorDialog = await WaitForOwnedWindowAsync(window);
                string expectedMismatch = EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch");
                Assert.Equal(expectedMismatch, shell.ActivityFailureSummary);
                Assert.Contains(errorDialog.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Text == expectedMismatch);
                errorDialog.Close();
                Assert.False(await openTask.WaitAsync(TimeSpan.FromSeconds(10), Token));
                Dispatcher.UIThread.RunJobs();

                // 2. Invalid numeric input in CheckPoseDraftsAsync surfaces localized message instead of generic fallback.
                string modelPath = Path.Combine(AppContext.BaseDirectory, "draft-error-model.pmx");
                Guid id = shell.Workspace.AddModel(modelPath,
                    EditorProjectWorkspace.CreateModelAsset(EditorRecoveryPmaIntegrationTests.Model(), modelPath, Token), ModelRole.Prop);
                shell.RefreshWorkspace(id);
                shell.Browser.SelectedBoneIndex = 0;
                Dispatcher.UIThread.RunJobs();
                var boneX = window.FindControl<EditorAnimationInspector>("AnimationInspector")!
                    .FindControl<EditorNumericUpDown>("BonePositionX")!;
                boneX.Text = "not-a-number";
                Dispatcher.UIThread.RunJobs();

                Task<bool> draftTask = window.CheckPoseDraftsAsync();
                var draftDialog = await WaitForOwnedWindowAsync(window);
                string expectedInvalid = EditorLocalization.Text("请先修正标出的输入值，再应用设置。");
                Assert.Equal(expectedInvalid, shell.ActivityFailureSummary);
                Assert.Contains(draftDialog.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Text == expectedInvalid);
                draftDialog.Close();
                Assert.False(await draftTask.WaitAsync(TimeSpan.FromSeconds(10), Token));
                return true;
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close();
                window.DataContext = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Fact]
    public async Task OutputSettingsWindowBlocksCrossTabAndCollapsedExpanderInvalidInputsAndRevealsThem()
        => await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            var model = new OutputSettingsViewModel
            {
                MediaKindIndex = 2, // Video
                BloomEnabled = true
            };
            var dialog = new OutputSettingsWindow(model, canExport: true,
                queryGiCapabilities: _ => Task.FromResult(new EditorPreviewCapabilities()));
            try
            {
                var result = dialog.ShowDialog<OutputSettingsDraft?>(owner);
                Dispatcher.UIThread.RunJobs();
                var tabs = dialog.FindControl<TabControl>("OutputTabs")!;

                // 1. Invalid numeric input on Tab 1 (Quality) -> switch back to Tab 0 -> Apply blocked & switches to Tab 1 + focuses control.
                tabs.SelectedIndex = 1;
                dialog.UpdateLayout();
                var bloomThreshold = dialog.FindControl<EditorNumericUpDown>("OutputBloomThresholdBox")!;
                bloomThreshold.Text = "invalid-bloom";
                Assert.False(bloomThreshold.IsInputValid);

                tabs.SelectedIndex = 0;
                dialog.UpdateLayout();
                dialog.FindControl<Button>("ApplyOutputSettingsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.Equal(1, tabs.SelectedIndex);
                Assert.True(model.HasValidationMessage);
                Assert.True(bloomThreshold.IsKeyboardFocusWithin || bloomThreshold.IsFocused);
                Assert.Equal("invalid-bloom", bloomThreshold.Text);

                // Fix Tab 1, now test Tab 2 (Video) inside collapsed VideoAdvancedExpander.
                bloomThreshold.Text = "1.05";
                Assert.True(bloomThreshold.IsInputValid);

                tabs.SelectedIndex = 2;
                dialog.UpdateLayout();
                var videoExpander = dialog.FindControl<Expander>("VideoAdvancedExpander")!;
                videoExpander.IsExpanded = true;
                dialog.UpdateLayout();
                var threadsBox = dialog.FindControl<EditorNumericUpDown>("VideoThreadsBox")!;
                threadsBox.Text = "bad-threads";
                Assert.False(threadsBox.IsInputValid);

                videoExpander.IsExpanded = false;
                tabs.SelectedIndex = 0;
                dialog.UpdateLayout();

                dialog.FindControl<Button>("StartExportButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.False(dialog.ExportRequested);
                Assert.Equal(2, tabs.SelectedIndex);
                Assert.True(videoExpander.IsExpanded);
                Assert.True(threadsBox.IsKeyboardFocusWithin || threadsBox.IsFocused);

                // Switching MediaKind back to PNG disables the Video tab's controls so stale invalid Video text does not soft-lock Apply.
                model.MediaKindIndex = 0; // PngImage
                tabs.SelectedIndex = 0;
                dialog.UpdateLayout();

                // 3. Collapsed OutputAdvancedExpander (PreRollBox) on Tab 0 while viewing Tab 1 -> Apply switches to Tab 0, expands, and focuses PreRollBox.
                var outputAdvanced = dialog.FindControl<Expander>("OutputAdvancedExpander")!;
                outputAdvanced.IsExpanded = true;
                dialog.UpdateLayout();
                var preRollBox = dialog.FindControl<EditorNumericUpDown>("PreRollBox")!;
                preRollBox.Text = "bad-preroll";
                Assert.False(preRollBox.IsInputValid);
                outputAdvanced.IsExpanded = false;
                tabs.SelectedIndex = 1;
                dialog.UpdateLayout();

                dialog.FindControl<Button>("ApplyOutputSettingsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.True(outputAdvanced.IsExpanded);
                Assert.True(preRollBox.IsKeyboardFocusWithin || preRollBox.IsFocused);

                preRollBox.Text = "0";
                dialog.FindControl<Button>("ApplyOutputSettingsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.True(result.IsCompletedSuccessfully);
                Assert.NotNull(result.Result);
                return true;
            }
            finally
            {
                foreach (var child in owner.OwnedWindows.ToArray()) child.Close(null);
                owner.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Theory]
    [InlineData(2, "PreferencesPmxBudgetBox", "abc")]
    [InlineData(2, "PreferencesPmaPackageBudgetBox", "abc")]
    [InlineData(2, "PreferencesPmaExpandedBudgetBox", "-5")]
    [InlineData(2, "PreferencesPmaEntryBudgetBox", "0")]
    [InlineData(3, "RecoveryIntervalBox", "invalid")]
    public async Task PreferencesWindowBlocksCrossTabInvalidNumericInputsAndRevealsTabAndFocusesBox(
        int tabIndex, string controlName, string invalidText)
        => await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            var source = new EditorPreferences
            {
                RecoveryDirectory = Path.Combine(AppContext.BaseDirectory, "prefs-tab-test-recovery")
            };
            var dialog = new EditorPreferencesWindow(source);
            try
            {
                var result = dialog.ShowDialog<EditorPreferences?>(owner);
                Dispatcher.UIThread.RunJobs();
                var tabs = dialog.FindControl<TabControl>("PreferencesTabs")!;

                tabs.SelectedIndex = tabIndex;
                dialog.UpdateLayout();
                var budgetBox = dialog.FindControl<EditorNumericUpDown>(controlName)!;
                budgetBox.Text = invalidText;
                Assert.False(budgetBox.IsInputValid);

                tabs.SelectedIndex = 0;
                dialog.UpdateLayout();
                dialog.FindControl<Button>("ApplyPreferencesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.Equal(tabIndex, tabs.SelectedIndex);
                Assert.Equal(invalidText, budgetBox.Text);
                Assert.True(dialog.FindControl<TextBlock>("PreferencesValidationMessage")!.IsVisible);
                Assert.True(budgetBox.IsKeyboardFocusWithin || budgetBox.IsFocused);
                return true;
            }
            finally
            {
                foreach (var child in owner.OwnedWindows.ToArray()) child.Close(null);
                owner.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Fact]
    public async Task ModelPropertiesWindowBlocksCrossTabInvalidInputInBothDirectionsAndRevealsControl()
        => await session.Dispatch(() =>
        {
            using var workspace = new EditorProjectWorkspace();
            string modelPath = Path.Combine(AppContext.BaseDirectory, "model-props-tab-test.pmx");
            Guid modelId = workspace.AddModel(modelPath,
                EditorProjectWorkspace.CreateModelAsset(EditorRecoveryPmaIntegrationTests.Model(), modelPath, Token), ModelRole.Character);

            var owner = new Window();
            owner.Show();
            var dialog = new EditorModelPropertiesWindow(workspace, modelId, initialTabIndex: 1);
            try
            {
                var result = dialog.ShowDialog<EditorModelPropertiesDraft?>(owner);
                Dispatcher.UIThread.RunJobs();
                dialog.UpdateLayout();
                var tabs = dialog.FindControl<TabControl>("ModelPropertiesTabs")!;
                Assert.Equal(1, tabs.SelectedIndex);

                // 1. Invalid input on Tab 1 (Materials DataTemplate) -> switch back to Tab 0 -> Apply blocked & switches back to Tab 1 + focuses box.
                var outlineBox = Assert.Single(dialog.GetVisualDescendants().OfType<EditorNumericUpDown>(),
                    box => box.Name == "MaterialOutlineScaleBox");
                outlineBox.Text = "bad-outline";
                Assert.False(outlineBox.IsInputValid);

                tabs.SelectedIndex = 0;
                dialog.UpdateLayout();
                dialog.FindControl<Button>("ApplyModelPropertiesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.Equal(1, tabs.SelectedIndex);
                Assert.True(dialog.ViewModel.HasValidationMessage);
                Assert.Equal("bad-outline", outlineBox.Text);
                Assert.True(outlineBox.IsKeyboardFocusWithin || outlineBox.IsFocused);

                // 2. Fix Tab 1, corrupt a numeric input on Tab 0, switch to Tab 1, click Apply -> switches back to Tab 0 + focuses box.
                outlineBox.Text = "100";
                Assert.True(outlineBox.IsInputValid);

                tabs.SelectedIndex = 0;
                dialog.UpdateLayout();
                var posXBox = dialog.GetVisualDescendants().OfType<EditorNumericUpDown>().First();
                posXBox.Text = "bad-pos";
                Assert.False(posXBox.IsInputValid);

                tabs.SelectedIndex = 1;
                dialog.UpdateLayout();
                dialog.FindControl<Button>("ApplyModelPropertiesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Equal("bad-pos", posXBox.Text);
                Assert.True(posXBox.IsKeyboardFocusWithin || posXBox.IsFocused);

                // Fix Tab 0 -> Apply succeeds cleanly.
                posXBox.Text = "0";
                dialog.FindControl<Button>("ApplyModelPropertiesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(result.IsCompletedSuccessfully);
                Assert.NotNull(result.Result);
                return true;
            }
            finally
            {
                foreach (var child in owner.OwnedWindows.ToArray()) child.Close(null);
                owner.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Fact]
    public async Task PreviewSettingsWindowStillRevealsCategoryAndCollapsedExpanderViaSharedHelper()
        => await session.Dispatch(() =>
        {
            var owner = new Window();
            owner.Show();
            var vm = new EditorPreviewSettingsViewModel { DiffusionEnabled = true };
            var dialog = new EditorPreviewSettingsWindow(vm);
            try
            {
                var result = dialog.ShowDialog<ViewQualityOptions?>(owner);
                Dispatcher.UIThread.RunJobs();

                vm.SelectedCategoryIndex = 4; // CategoryPostPanel
                dialog.UpdateLayout();
                var expander = dialog.FindControl<Expander>("PreviewAdvancedDiffusion")!;
                expander.IsExpanded = true;
                dialog.UpdateLayout();
                var extentBox = dialog.FindControl<EditorNumericUpDown>("PreviewDiffusionExtentBox")!;
                extentBox.Text = "bad-extent";
                Assert.False(extentBox.IsInputValid);

                expander.IsExpanded = false;
                vm.SelectedCategoryIndex = 0; // CategoryOverviewPanel
                dialog.UpdateLayout();

                dialog.FindControl<Button>("ApplyPreviewSettingsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.False(result.IsCompleted);
                Assert.Equal(4, vm.SelectedCategoryIndex);
                Assert.True(expander.IsExpanded);
                Assert.True(vm.HasValidationMessage);
                Assert.True(extentBox.IsKeyboardFocusWithin || extentBox.IsFocused);
                return true;
            }
            finally
            {
                foreach (var child in owner.OwnedWindows.ToArray()) child.Close(null);
                owner.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    private static byte[] BuildRle32BitTgaHeader(ushort width, ushort height)
    {
        byte[] header = new byte[18];
        header[2] = 10; // RunLengthTrueColor
        header[12] = (byte)(width & 0xff);
        header[13] = (byte)(width >> 8);
        header[14] = (byte)(height & 0xff);
        header[15] = (byte)(height >> 8);
        header[16] = 32; // 32-bit BGRA
        header[17] = 0x08; // 8 alpha bits, bottom-left, non-interleaved
        return header;
    }

    private sealed class ThrowingReadStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => 64;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override int Read(Span<byte> buffer) => throw exception;
        public override long Seek(long offset, SeekOrigin origin) => Position = offset;
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static OutputSettingsDraft CreateImageDraft(string destination, uint endFrame)
    {
        var vm = new OutputSettingsViewModel
        {
            MediaKindIndex = 0, // PngImage
            Destination = destination,
            StartFrame = endFrame,
            EndFrame = endFrame
        };
        Assert.True(vm.TryCreate(out var draft), vm.ValidationMessage);
        return draft!;
    }

    private static OutputSettingsDraft CreateVideoDraft(string destination)
    {
        var vm = new OutputSettingsViewModel
        {
            MediaKindIndex = 2, // Video
            Destination = destination,
            StartFrame = 0,
            EndFrame = 0
        };
        Assert.True(vm.TryCreate(out var draft), vm.ValidationMessage);
        return draft!;
    }

    private static async Task<Window> WaitForOwnedWindowAsync(Window owner)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!owner.OwnedWindows.Any(w => w.IsVisible))
        {
            await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
        }
        return Assert.Single(owner.OwnedWindows, w => w.IsVisible);
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
