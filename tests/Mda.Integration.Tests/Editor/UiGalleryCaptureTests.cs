// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Numerics;
using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using Mda.App;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Mda.Rendering.D3D9.Compatibility;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>界面总览截图：把主窗口各页和所有对话框按深色／浅色各截一张，供美化对照。
/// 只在设置了 MDA_UI_GALLERY_DIRECTORY 时截图；没设置时立即返回，不影响常规测试。</summary>
[Collection(QualityLoadingCollection.Name)]
public sealed class UiGalleryCaptureTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CaptureStartup() => await session.Dispatch(() =>
    {
        if (Environment.GetEnvironmentVariable("MDA_UI_GALLERY_DIRECTORY") is not { Length: > 0 } output) return true;
        output = Path.Combine(output, "startup");
        string previous = EditorLocalization.CurrentLanguage;
        string language = Environment.GetEnvironmentVariable("MDA_UI_GALLERY_LANGUAGE") ?? "zh-CN";
        Directory.CreateDirectory(output);
        var failures = new List<string>();
        try
        {
            EditorLocalization.SetLanguage(language);
            foreach (bool light in new[] { false, true })
            {
                string theme = light ? "light" : "dark";
                var clock = new StartupFrameClock();
                var window = new EditorStartupWindow(clock) { RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
                window.Show();
                try
                {
                    int[] samples =
                    [
                        0, 350, 700, 856, 916, 976, 1090, 1150, 1210, 1324, 1384, 1444, 1506, 1600,
                        1920, 2100, 2600, 2900, 3200, 3600, 4200, 4400, 4600, 5200, 5900, 6800, 7600, 8400
                    ];
                    foreach (int ms in samples)
                    {
                        clock.Milliseconds = ms;
                        using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                        frame.Save(Path.Combine(output, $"startup-{theme}-{ms}-100.png"));
                        // Sample the same visual tree at higher pixel densities without changing the desktop.
                        foreach (int percent in new[] { 125, 150, 175, 200 })
                        {
                            double scale = percent / 100d;
                            using var scaled = new Avalonia.Media.Imaging.RenderTargetBitmap(
                                Avalonia.PixelSize.FromSize(window.ClientSize, scale), new Avalonia.Vector(96 * scale, 96 * scale));
                            scaled.Render(window);
                            scaled.Save(Path.Combine(output, $"startup-{theme}-{ms}-{percent}.png"));
                        }
                    }
                }
                catch (Exception error) { failures.Add($"{theme}-{clock.Milliseconds}: {error}"); }
                finally { window.Close(); Dispatcher.UIThread.RunJobs(); }
            }
        }
        finally { EditorLocalization.SetLanguage(previous); }
        File.WriteAllLines(Path.Combine(output, "failures.txt"), failures);
        Assert.Empty(failures);
        return true;
    }, Token);

    [Fact]
    public async Task CaptureEveryWindow() => await session.Dispatch(async () =>
    {
        if (Environment.GetEnvironmentVariable("MDA_UI_GALLERY_DIRECTORY") is not { Length: > 0 } output) return true;
        string language = Environment.GetEnvironmentVariable("MDA_UI_GALLERY_LANGUAGE") is { Length: > 0 } value ? value : "zh-CN";
        string before = EditorLocalization.CurrentLanguage;
        string scratch = Path.Combine(MdaWorkRoot.Path("ui-gallery-scratch"), Guid.NewGuid().ToString("N"));
        var failures = new List<string>();
        var shotNames = new List<string>();
        var seenShots = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            EditorLocalization.SetLanguage(language);
            Directory.CreateDirectory(output);
            Directory.CreateDirectory(scratch);
            var corpus = SyntheticCreatorCorpus.MaterializeCorpus(Path.Combine(scratch, "corpus"));
            string pluginsDir = Path.Combine(scratch, "plugins");
            await using var pluginService = new EditorPluginService(
                pluginsDir,
                Path.Combine(pluginsDir, "enabled.json"),
                new(new(0, 1, 29), 3, language),
                [TestStylePlugins.BundledPluginsRoot],
                EditorPluginAuthorization.IsBundled,
                tracksAppLanguage: true);
            await pluginService.InitializeAsync(Token);

            foreach (bool light in new[] { false, true })
            {
                string theme = light ? "light" : "dark";
                var variant = light ? ThemeVariant.Light : ThemeVariant.Dark;
                async Task Shot(string name, Func<Window, Task<Window>> open, bool editorOwner = false)
                {
                    if (seenShots.Add(name)) shotNames.Add(name);
                    // 代码构建的对话框从所有者取配色，生产中所有者是主窗口。
                    Window owner = editorOwner ? Editor(language, variant) : new Window { RequestedThemeVariant = variant, Width = 400, Height = 300 };
                    owner.Show(); Pump(owner);
                    Window? window = null;
                    try
                    {
                        window = await open(owner);
                        window.RequestedThemeVariant = variant;
                        if (!window.IsVisible) window.Show(owner);
                        Pump(window);
                        using var frame = window.CaptureRenderedFrame();
                        if (frame is null)
                            throw new InvalidOperationException("CaptureRenderedFrame returned null.");
                        if (frame.PixelSize.Width <= 0 || frame.PixelSize.Height <= 0)
                            throw new InvalidOperationException($"Captured frame has empty size {frame.PixelSize.Width}x{frame.PixelSize.Height}.");
                        string pngPath = Path.Combine(output, $"{name}-{theme}.png");
                        frame.Save(pngPath);
                        if (new FileInfo(pngPath).Length < 64)
                            throw new InvalidOperationException($"Captured PNG is unexpectedly empty: {pngPath}");
                    }
                    catch (Exception error) { failures.Add($"{name}-{theme}: {error.GetType().Name}: {error.Message}"); }
                    finally
                    {
                        if (window is EditorWindow editor) CloseEditor(editor); else window?.Close();
                        if (owner is EditorWindow editorOwnerWindow) CloseEditor(editorOwnerWindow); else owner.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                }

                // 主窗口：真实复杂度双角色 + 舞台工程（含关键帧、官方画风、语义材质表与补光灯组）。
                foreach (var (page, shot) in new[] { (EditorInspectorPage.Animation, ""), (EditorInspectorPage.Style, ""), (EditorInspectorPage.Material, ""),
                             (EditorInspectorPage.Lighting, ""), (EditorInspectorPage.Lighting, "4-mainlight") })
                    await Shot(shot.Length > 0 ? "01-main-" + shot : $"01-main-{(int)page}-{page.ToString().ToLowerInvariant()}", _ =>
                    {
                        var window = new EditorWindow(false, new EditorPreferences { Language = language }) { RequestedThemeVariant = variant, Width = 1480, Height = 940 };
                        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
                        viewport.IsSuspended = true;
                        var shell = new EditorShellViewModel();
                        shell.Workspace.PackageCacheDirectory = Path.Combine(scratch, $"main-{theme}-{(int)page}-{shot}");
                        shell.AttachPluginService(pluginService);
                        window.DataContext = shell;
                        shell.SelectedThemeIndex = light ? 1 : 0;
                        window.Show();
                        Guid leadId = PopulateCreatorProject(shell.Workspace, corpus, pluginService);
                        shell.RefreshWorkspace(leadId);
                        shell.ShowInspectorPage(page);
                        if (shot.Length > 0)
                        {
                            Pump(window);
                            window.FindControl<Expander>("MainLightSection")!.IsExpanded = true;
                        }
                        return Task.FromResult<Window>(window);
                    });
                // 三种任务工作空间（默认尺寸 1480×940 与最小安全尺寸 1100×720）；离屏视口保持挂起空白，仅验 UI 排版与三语。
                foreach (var (mode, slug) in new[]
                         {
                             (EditorWorkspaceMode.Animation, "animation"),
                             (EditorWorkspaceMode.ModelEditing, "model"),
                             (EditorWorkspaceMode.SceneAndRendering, "scene")
                         })
                {
                    foreach (var (w, h, suffix) in new[] { (1480d, 940d, ""), (1100d, 720d, "-1100") })
                    {
                        await Shot($"01-main-ws-{slug}{suffix}", _ =>
                        {
                            var window = new EditorWindow(false, new EditorPreferences { Language = language }) { RequestedThemeVariant = variant, Width = w, Height = h };
                            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
                            viewport.IsSuspended = true;
                            var shell = new EditorShellViewModel();
                            shell.Workspace.PackageCacheDirectory = Path.Combine(scratch, $"ws-{theme}-{slug}{suffix}");
                            shell.AttachPluginService(pluginService);
                            window.DataContext = shell;
                            shell.SelectedThemeIndex = light ? 1 : 0;
                            window.Show();
                            Guid leadId = PopulateCreatorProject(shell.Workspace, corpus, pluginService);
                            shell.RefreshWorkspace(leadId);
                            shell.RequestWorkspaceMode(mode);
                            return Task.FromResult<Window>(window);
                        });
                    }
                }
                await Shot("02-startup", _ => Task.FromResult<Window>(new EditorStartupWindow()));
                await Shot("03-render-engine", _ => Task.FromResult(EditorRenderEngineSelectionUiProbe.CreateWindow(language, !light, 520, 440)));
                await Shot("04-preferences", _ => Task.FromResult<Window>(new EditorPreferencesWindow(new EditorPreferences())));
                await Shot("05-preview-settings", _ => Task.FromResult<Window>(new EditorPreviewSettingsWindow()));
                for (int tab = 0; tab < 3; tab++)
                {
                    int index = tab;
                    await Shot($"06-output-settings-tab{tab}", _ =>
                    {
                        var window = new OutputSettingsWindow(new OutputSettingsViewModel(), queryGiCapabilities: _ => Task.FromResult(new EditorPreviewCapabilities()));
                        window.Show(); Pump(window);
                        if (FirstTabControl(window) is { } tabs) tabs.SelectedIndex = index;
                        return Task.FromResult<Window>(window);
                    });
                }
                await Shot("07-export-status", _ => Task.FromResult<Window>(new ExportRenderStatusWindow(CreateProgressExportStatus())));
                await Shot("08-about", _ => Task.FromResult<Window>(new EditorAboutWindow(new("0.1.29", "abcdef123456", ".NET 10"), AppContext.BaseDirectory)));
                await Shot("09-lighting", _ => Task.FromResult<Window>(new EditorLightingWindow(new SceneLightingSnapshot([
                    new NativeSceneLight(Guid.NewGuid(), "主光", SceneLightKind.Directional, new(2, 3, 4), System.Numerics.Quaternion.Identity, System.Numerics.Vector3.One),
                    new NativeSceneLight(Guid.NewGuid(), "柔光箱", SceneLightKind.Area, new(-2, 3, 4), System.Numerics.Quaternion.Identity, System.Numerics.Vector3.One,
                        AreaSize: new(2, 3))]))));
                await Shot("10-interpolation", _ =>
                {
                    var motion = new VmdMotion { ModelName = "m", BoneKeyframes = [new VmdBoneKeyframe { BoneName = "センター", Frame = 0 }, new VmdBoneKeyframe { BoneName = "センター", Frame = 30 }] };
                    return Task.FromResult<Window>(new EditorInterpolationWindow(new EditorInterpolationViewModel(motion,
                        [new KeyframeAddress(KeyframeTrackKind.Bone, "センター", 30)])));
                });
                await Shot("11-pmm-import", _ =>
                {
                    var playback = ResolvedOutputCameraFixture.Playback();
                    return Task.FromResult<Window>(new EditorPmmImportWindow(playback.Plan));
                });
                using (var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(scratch, theme + "-cache") })
                {
                    Guid modelId = PopulateCreatorProject(workspace, corpus, pluginService);
                    for (int tab = 0; tab < 3; tab++)
                        await Shot($"12-model-properties-tab{tab}", _ => Task.FromResult<Window>(new EditorModelPropertiesWindow(workspace, modelId, tab)));
                    await Shot("13-rig-settings", _ => Task.FromResult<Window>(new EditorRigSettingsWindow(workspace, modelId)));
                }
                await Shot("14-plugins", owner => Task.FromResult<Window>(new EditorPluginsWindow(owner, pluginService)), true);
                await Shot("15-recovery", owner =>
                {
                    using var state = System.Text.Json.JsonDocument.Parse("{}");
                    var checkpoint = new EditorRecoveryCheckpoint(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                        "recovery/checkpoint-01.pma", 86_064_938, new string('0', 64), "projects/creator-showcase.pma", "creator-showcase.pma", 1, state.RootElement.Clone(), 1);
                    return Task.FromResult<Window>(new EditorRecoveryWindow(owner, [new EditorRecoverySessionInfo(checkpoint.SessionId,
                        checkpoint.CreatedUtc, checkpoint.OriginalProjectPath, checkpoint.DisplayName, [checkpoint])]) { Width = 560, Height = 420 });
                }, true);
                await Shot("16-confirm-dialog", owner =>
                {
                    _ = EditorDialogs.ConfirmAsync(owner, "删除分配页", "分配页 GlowRT 属于要替换的特效，但其中有分配内容。\n\n要连同内容一起删除这些页吗？删除后可以撤销。", "删除这些页", destructive: true);
                    Dispatcher.UIThread.RunJobs();
                    return Task.FromResult(owner.OwnedWindows.Last());
                }, true);
                await Shot("17-mme-assignment", owner => Task.FromResult<Window>(ClassicEffects(owner, scratch)), true);
                await Shot("18-toon-slots", owner => Task.FromResult<Window>(ToonSlots(owner, scratch)), true);
            }
        }
        finally
        {
            EditorLocalization.SetLanguage(before);
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
        File.WriteAllLines(Path.Combine(output, "failures.txt"), failures);
        Assert.Empty(failures);
        string? baselineDirectory = Environment.GetEnvironmentVariable("MDA_UI_GALLERY_BASELINE_DIRECTORY");
        WriteGalleryIndexHtml(output, baselineDirectory, language, shotNames);
        return true;
    }, Token);

    private static Guid PopulateCreatorProject(
        EditorProjectWorkspace workspace,
        SyntheticCreatorCorpus.CreatorCorpusBundle corpus,
        EditorPluginService plugins)
    {
        workspace.AttachPluginService(plugins);
        Guid leadId = workspace.AddModel(corpus.LeadPmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.LeadPmxPath, Token), ModelRole.Character);
        Guid partnerId = workspace.AddModel(corpus.PartnerPmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.PartnerPmxPath, Token), ModelRole.Character);
        Guid stageId = workspace.AddModel(corpus.StagePmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.StagePmxPath, Token), ModelRole.Environment);
        workspace.BindMotion(leadId, SceneMotionAsset.FromMotion(corpus.LeadMotion, "duo_lead.vmd"));
        workspace.BindMotion(partnerId, SceneMotionAsset.FromMotion(corpus.PartnerMotion, "duo_partner.vmd"));
        workspace.CommitSceneMotion(corpus.SceneMotion);
        workspace.SetDefaultRenderingStyle(RenderingPresetReference.BuiltIn(RenderingStyleId.StarRail));
        var group = new SceneLightGroup(Guid.NewGuid(), "主舞台补光组", Enabled: true, Intensity: 1.1f);
        var keyArea = new NativeSceneLight(Guid.NewGuid(), "柔光主补光", SceneLightKind.Area,
            new Vector3(-5.5f, 13.5f, -9f), Quaternion.Identity, new Vector3(1f, 0.96f, 0.92f),
            Intensity: 1.8f, Range: 42f, AreaSize: new Vector2(4.5f, 3f), GroupId: group.Id);
        var rimPoint = new NativeSceneLight(Guid.NewGuid(), "轮廓点光", SceneLightKind.Point,
            new Vector3(5f, 14f, 4.5f), Quaternion.Identity, new Vector3(0.75f, 0.88f, 1f),
            Intensity: 1.4f, Range: 35f, GroupId: group.Id);
        var stageFill = new NativeSceneLight(Guid.NewGuid(), "舞台环境补光", SceneLightKind.Point,
            new Vector3(0f, 9f, 2f), Quaternion.Identity, new Vector3(0.82f, 0.86f, 0.96f),
            Intensity: 0.25f, Range: 48f, CastShadows: false,
            Receivers: new(SceneLightReceiverMode.Include, [stageId]));
        workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot([keyArea, rimPoint, stageFill], [group])));
        workspace.Session!.Seek(15, Token);
        return leadId;
    }

    private static ExportRenderStatusViewModel CreateProgressExportStatus()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var status = new ExportRenderStatusViewModel("exports/creator-showcase.mp4", 1200, clock);
        status.ReportStage(ExportRenderStage.Rendering);
        foreach (long completed in new long[] { 90, 180, 270, 360 })
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            status.ReportProgress(new ExportTaskProgress(ExportTaskState.Running, completed, 1200, 0, new OfflineFrameTime(completed, 30)));
        }
        status.ApplyResourceSnapshot(new RenderResourceSnapshot
        {
            SampledAtUtc = clock.GetUtcNow(),
            VideoMemorySampledAtUtc = clock.GetUtcNow(),
            AdapterName = "Synthetic D3D12 Adapter",
            AdapterLuid = 1,
            ProcessCpuPercent = 38.4,
            GpuUtilizationPercent = 74.2,
            ProcessWorkingSetBytes = 640UL * 1024 * 1024,
            ProcessPeakWorkingSetBytes = 712UL * 1024 * 1024,
            ProcessLocalVideoMemoryUsageBytes = 1536UL * 1024 * 1024,
            PeakProcessLocalVideoMemoryUsageBytes = 1720UL * 1024 * 1024,
            LocalVideoMemoryBudgetBytes = 8192UL * 1024 * 1024,
        });
        return status;
    }

    internal static void WriteGalleryIndexHtml(string outputDirectory, string? baselineDirectory, string language, IReadOnlyList<string> shots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        Directory.CreateDirectory(outputDirectory);
        string outputFull = Path.GetFullPath(outputDirectory);
        string? baselineFull = null;
        string? copiedBaselineFull = null;
        bool hasBaseline = !string.IsNullOrWhiteSpace(baselineDirectory) && Directory.Exists(baselineDirectory);
        if (hasBaseline)
        {
            baselineFull = Path.GetFullPath(baselineDirectory!);
            if ((File.GetAttributes(baselineFull) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Baseline directory must not be a reparse point.");
            copiedBaselineFull = Path.GetFullPath(Path.Combine(outputFull, "baseline"));
            if (!IsUnderDirectory(copiedBaselineFull, outputFull))
                throw new InvalidOperationException("Copied baseline directory escapes gallery output directory.");
            if (!IsSamePath(baselineFull, copiedBaselineFull))
                Directory.CreateDirectory(copiedBaselineFull);
        }

        var sb = new StringBuilder(4096);
        string lang = WebUtility.HtmlEncode(language);
        sb.AppendLine("<!DOCTYPE html><html lang=\"" + lang + "\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<title>MDA UI Gallery" + (hasBaseline ? " — Baseline Comparison" : "") + "</title>");
        sb.AppendLine("<style>body{margin:0;padding:20px;font:14px/1.45 system-ui,sans-serif;background:#12141a;color:#e6e9f0}");
        sb.AppendLine("header{display:flex;flex-wrap:wrap;gap:12px;align-items:center;margin-bottom:18px}button{padding:6px 12px;border:1px solid #394052;background:#1d2230;color:#e6e9f0;border-radius:6px;cursor:pointer}button.on{background:#3b6ef6;border-color:#5a87ff}");
        sb.AppendLine(".grid{display:grid;gap:16px}.card{background:#191d28;border:1px solid #2b3242;border-radius:10px;padding:12px}.row{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:10px}");
        sb.AppendLine("figure{margin:0;background:#0e1016;border:1px solid #252b39;border-radius:8px;padding:8px}figcaption{font-size:12px;color:#9aa4b8;margin-bottom:6px}img{width:100%;height:auto;display:block;border-radius:4px}.hide{display:none}</style></head><body>");
        sb.AppendLine("<header><strong>MDA UI Gallery</strong><span>" + shots.Count + " views · lang=" + lang + (hasBaseline ? " · baseline compare" : "") + "</span>");
        sb.AppendLine("<button class=\"on\" onclick=\"f('all',this)\">All</button><button onclick=\"f('dark',this)\">Dark</button><button onclick=\"f('light',this)\">Light</button></header><main class=\"grid\">");
        foreach (string shot in shots)
        {
            string safeShot = WebUtility.HtmlEncode(shot);
            sb.AppendLine("<section class=\"card\"><h3 style=\"margin:0 0 10px;font-size:15px\">" + safeShot + "</h3><div class=\"row\">");
            foreach (string theme in new[] { "dark", "light" })
            {
                string fileName = $"{shot}-{theme}.png";
                ValidateSingleSegmentFileName(fileName);
                string encodedFile = Uri.EscapeDataString(fileName);
                if (hasBaseline)
                {
                    string baseSourceFull = Path.GetFullPath(Path.Combine(baselineFull!, fileName));
                    string baseDestFull = Path.GetFullPath(Path.Combine(copiedBaselineFull!, fileName));
                    if (!IsUnderDirectory(baseSourceFull, baselineFull!) || !IsUnderDirectory(baseDestFull, copiedBaselineFull!))
                        throw new InvalidOperationException($"Gallery baseline file path escapes root: {fileName}");
                    if (File.Exists(baseSourceFull))
                    {
                        if ((File.GetAttributes(baseSourceFull) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidOperationException($"Gallery baseline file must not be a reparse point: {fileName}");
                        if (!IsSamePath(baseSourceFull, baseDestFull))
                            File.Copy(baseSourceFull, baseDestFull, overwrite: true);
                        sb.AppendLine($"<figure data-t=\"{theme}\"><figcaption>{theme} · baseline</figcaption><a href=\"baseline/{encodedFile}\" target=\"_blank\" rel=\"noopener noreferrer\"><img loading=\"lazy\" src=\"baseline/{encodedFile}\" alt=\"{safeShot} {theme} baseline\"></a></figure>");
                    }
                    else
                        sb.AppendLine($"<figure data-t=\"{theme}\"><figcaption>{theme} · baseline (new view)</figcaption></figure>");
                }
                sb.AppendLine($"<figure data-t=\"{theme}\"><figcaption>{theme} · current</figcaption><a href=\"{encodedFile}\" target=\"_blank\" rel=\"noopener noreferrer\"><img loading=\"lazy\" src=\"{encodedFile}\" alt=\"{safeShot} {theme} current\"></a></figure>");
            }
            sb.AppendLine("</div></section>");
        }
        sb.AppendLine("</main><script>function f(t,b){document.querySelectorAll('header button').forEach(x=>x.classList.remove('on'));b.classList.add('on');document.querySelectorAll('figure[data-t]').forEach(e=>e.classList.toggle('hide',t!=='all'&&e.dataset.t!==t));}</script></body></html>");
        File.WriteAllText(Path.Combine(outputFull, "index.html"), sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void ValidateSingleSegmentFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
            || fileName.Contains(Path.DirectorySeparatorChar)
            || fileName.Contains(Path.AltDirectorySeparatorChar)
            || fileName.Contains("..", StringComparison.Ordinal)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException($"Invalid single-segment gallery filename: {fileName}");
    }

    private static bool IsUnderDirectory(string candidateFull, string rootFull)
    {
        string prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSamePath(string leftFull, string rightFull)
        => string.Equals(
            leftFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            rightFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static EditorWindow Editor(string language, ThemeVariant variant)
    {
        var window = new EditorWindow(false, new EditorPreferences { Language = language }) { RequestedThemeVariant = variant, Width = 900, Height = 700 };
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true;
        var shell = new EditorShellViewModel(); window.DataContext = shell;
        // 主题只在属性变化时应用，先赋 DataContext 再切换。
        shell.SelectedThemeIndex = variant == ThemeVariant.Light ? 1 : 0;
        return window;
    }

    private static TabControl? FirstTabControl(Control root)
        => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<TabControl>().FirstOrDefault();

    private static Window ClassicEffects(Window owner, string scratch)
    {
        string path = Path.Combine(scratch, "mme-model.pmx");
        var model = EditorRecoveryPmaIntegrationTests.Model();
        var asset = EditorProjectWorkspace.CreateModelAsset(model, path, Token);
        var composition = new SceneCompositionEditor();
        Guid id = composition.Add("初音ミク", path, ModelRole.Character, asset.Source).Id;
        var project = new SceneProjectSession(composition, new(),
            [new(id, model, new VmdMotion { ModelName = model.Name }, PhysicsEnabled: false)], new NoPhysics());
        var document = EmmReader.Read(System.Text.Encoding.UTF8.GetBytes($"[Info]\nVersion=3\n[Object]\nPmd0={path}\n[Effect]\nDefault=none\n[Effect@GlowRT]\nOwner=Pmd0\n"));
        var plan = EmmImportPlan.Create(document, Path.Combine(scratch, "draft.emm"), [new(id, true, path, 0)]);
        var effects = D3D9ClassicCompatRuntimeFactory.WrapEffects(
            D3D9ClassicEffectsPreparation.Capture(plan, _ => null, new NoopEffectInspector(), cancellationToken: Token).Preparation!);
        var metadata = EditorClassicDocumentState.Capture(project, effects, compatFactory: new D3D9ClassicCompatRuntimeFactory());
        var workspace = new EditorProjectWorkspace();
        typeof(EditorProjectWorkspace).GetProperty("Session")!.SetValue(workspace, project);
        typeof(EditorProjectWorkspace).GetProperty("ProjectMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(workspace, metadata);
        return new EditorClassicEffectsWindow(owner, workspace) { Width = 760, Height = 520 };
    }

    private static Window ToonSlots(Window owner, string scratch)
    {
        var model = EditorClassicToonPackageTests.SlotModel();
        string path = Path.Combine(scratch, "toon-model.pmx"); File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, path, Token);
        var composition = new SceneCompositionEditor();
        Guid id = composition.Add("Actor", path, ModelRole.Character, asset.Source).Id;
        var seed = EditorClassicToonPackageTests.SlotPackage([id]);
        var toons = seed.Replace(id, model, [1], EditorClassicToonPackageTests.SlotBitmap(200), "chosen.bmp", Token);
        composition.ReplaceMaterialSource(id, toons.Apply(id, asset, path, Token).Source);
        var project = new SceneProjectSession(composition, new(),
            [new(id, model, new VmdMotion { ModelName = model.Name }, PhysicsEnabled: false)], new NoPhysics());
        var metadata = EditorClassicDocumentState.CreateEmptyForTests(project).WithToons(project, toons);
        string[] names = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
        foreach (string name in names) File.WriteAllBytes(Path.Combine(scratch, name), [1]);
        var engine = new EditorClassicRenderEngine(new(Path.Combine(scratch, names[0]), Path.Combine(scratch, names[1]), Path.Combine(scratch, names[2])), scratch);
        var workspace = new EditorProjectWorkspace(engine);
        typeof(EditorProjectWorkspace).GetProperty("Session")!.SetValue(workspace, project);
        typeof(EditorProjectWorkspace).GetProperty("ProjectMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(workspace, metadata);
        return new EditorClassicToonSlotsWindow(owner, workspace, id);
    }

    private static void Pump(Window window)
    {
        // 选中／悬停的颜色过渡约 110 ms，按真实时钟推进；等过渡结束再截图。
        for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
        LoadingClockTestDriver.Pump(220);
        window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
    }

    private static void CloseEditor(EditorWindow window)
    {
        typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
        var shell = window.DataContext as EditorShellViewModel;
        window.DataContext = null;
        window.FindControl<EditorViewportHost>("SceneViewport")?.Dispose();
        window.Close(); Dispatcher.UIThread.RunJobs();
        shell?.Dispose();
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new InvalidOperationException();
    }

    private sealed class NoopEffectInspector : ID3D9EffectDependencyInspector
    {
        public D3D9EffectDependencyInspection Inspect(D3D9EffectDependencySnapshot topFx,
            Func<D3D9EffectDependencyIncludeRequest, D3D9EffectDependencySnapshot> captureInclude, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
