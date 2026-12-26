// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class PluginM4UiTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "mda-m4-ui-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private static void CloseEditor(EditorWindow editor)
    {
        foreach (var dialog in editor.OwnedWindows.ToArray())
            dialog.Close();
        editor.DataContext = null;
        editor.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static T FindByName<T>(Visual root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().First(c => string.Equals(c.Name, name, StringComparison.Ordinal));

    private static T? TryFindByName<T>(Visual root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));

    private string StageSelfPlugin(
        string installDir,
        string pluginId,
        string dirName,
        IReadOnlyList<string>? capabilities = null,
        IReadOnlyList<string>? providedStyles = null,
        Dictionary<string, string>? nameTranslations = null,
        Type? entryType = null)
    {
        string pluginDir = Path.Combine(installDir, dirName);
        Directory.CreateDirectory(pluginDir);

        Type effectiveEntryType = entryType ?? typeof(M4ComprehensiveTestPlugin);
        string testAssemblyPath = effectiveEntryType.Assembly.Location;
        string targetAssemblyPath = Path.Combine(pluginDir, Path.GetFileName(testAssemblyPath));
        File.Copy(testAssemblyPath, targetAssemblyPath, overwrite: true);

        var depsPath = Path.ChangeExtension(testAssemblyPath, ".deps.json");
        if (File.Exists(depsPath))
            File.Copy(depsPath, Path.ChangeExtension(targetAssemblyPath, ".deps.json"), overwrite: true);

        var manifest = new
        {
            schemaVersion = 1,
            apiVersion = 3,
            id = pluginId,
            name = "M4 Comprehensive Test Plugin",
            version = "1.2.3",
            minimumHostVersion = "0.1.0",
            dependencies = Array.Empty<object>(),
            author = "MDA Test",
            description = "Validates API 2 M4 UI",
            localizedNames = nameTranslations ?? new Dictionary<string, string>
            {
                ["zh-CN"] = "M4 综合测试插件",
                ["en"] = "M4 Comprehensive Test Plugin",
                ["ja"] = "M4 総合テストプラグイン"
            },
            localizedDescriptions = new Dictionary<string, string>
            {
                ["zh-CN"] = "用于验证 API 2 M4 UI",
                ["en"] = "Validates API 2 M4 UI",
                ["ja"] = "API 2 M4 UI 検証用"
            },
            entryAssembly = Path.GetFileName(testAssemblyPath),
            entryType = effectiveEntryType.FullName!,
            capabilities = capabilities ?? PluginCapabilities.All.ToArray(),
            providesStyles = providedStyles ?? ["m4.toon"]
        };

        File.WriteAllText(
            Path.Combine(pluginDir, "mda-plugin.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return pluginDir;
    }

    private EditorPluginService CreatePluginService(
        string installDir,
        string prefsName,
        EditorProjectWorkspace? workspace = null,
        bool tracksLanguage = true)
    {
        Directory.CreateDirectory(installDir);
        string prefsPath = Path.Combine(tempRoot, prefsName + ".json");
        string settingsDir = Path.Combine(tempRoot, prefsName + "-settings");
        return new EditorPluginService(
            installDir,
            prefsPath,
            new PluginHostInfo(new Version(0, 2, 0), 3, EditorLocalization.CurrentLanguage),
            additionalRoots: null,
            isDefaultPlugin: null,
            tracksAppLanguage: tracksLanguage,
            workspace: workspace,
            settingsDirectory: settingsDir);
    }

    private string WriteTestPmx(string name)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 1,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1
            },
            Name = Path.GetFileNameWithoutExtension(name),
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = ["tex_a.png", "tex_b.png"],
            Faces = [new(0, 1, 2)],
            Materials =
            [
                new()
                {
                    Name = "MatBody",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.None,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 1,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones =
            [
                new()
                {
                    Name = "Root",
                    EnglishName = "Root",
                    Position = Vector3.Zero,
                    ParentIndex = -1,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
                }
            ],
            Morphs =
            [
                new()
                {
                    Name = "Smile",
                    EnglishName = "",
                    ControlPanel = 1,
                    Type = PmxMorphType.Position,
                    PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))]
                }
            ],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position,
                Normal = Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0],
                EdgeScale = 1
            }).ToArray()
        };

        string path = Path.Combine(tempRoot, "models", name);
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        byte[] oneByOnePng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(dir, "tex_a.png"), oneByOnePng);
        File.WriteAllBytes(Path.Combine(dir, "tex_b.png"), oneByOnePng);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private Guid AddTestModel(EditorProjectWorkspace ws, string pmxName)
    {
        string pmx = WriteTestPmx(pmxName);
        var model = PmxReader.Read(pmx);
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmx, Token);
        return ws.AddModel(pmx, asset, ModelRole.Character);
    }

    private EditorProjectWorkspace CreateTestWorkspace(string cacheName)
    {
        var ws = new EditorProjectWorkspace();
        ws.PackageCacheDirectory = Path.Combine(tempRoot, "cache-" + cacheName);
        ws.PhysicsProviderFactory = () => new NoPhysicsProvider();
        return ws;
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }

    private static string CapabilityResourceKey(string capability) => capability switch
    {
        PluginCapabilities.WorkspaceRead => "Mda.Text.Plugins.Capability.WorkspaceRead",
        PluginCapabilities.WorkspaceScene => "Mda.Text.Plugins.Capability.WorkspaceScene",
        PluginCapabilities.WorkspaceMaterials => "Mda.Text.Plugins.Capability.WorkspaceMaterials",
        PluginCapabilities.WorkspaceAnimation => "Mda.Text.Plugins.Capability.WorkspaceAnimation",
        PluginCapabilities.WorkspaceLighting => "Mda.Text.Plugins.Capability.WorkspaceLighting",
        PluginCapabilities.WorkspaceSettings => "Mda.Text.Plugins.Capability.WorkspaceSettings",
        PluginCapabilities.EditorCommands => "Mda.Text.Plugins.Capability.EditorCommands",
        PluginCapabilities.EditorMenus => "Mda.Text.Plugins.Capability.EditorMenus",
        PluginCapabilities.EditorPanels => "Mda.Text.Plugins.Capability.EditorPanels",
        PluginCapabilities.EditorUi => "Mda.Text.Plugins.Capability.EditorUi",
        PluginCapabilities.RenderingStyles => "Mda.Text.Plugins.Capability.RenderingStyles",
        PluginCapabilities.RenderingPostProcess => "Mda.Text.Plugins.Capability.RenderingPostProcess",
        PluginCapabilities.RenderingEnvironment => "Mda.Text.Plugins.Capability.RenderingEnvironment",
        PluginCapabilities.IoImporters => "Mda.Text.Plugins.Capability.IoImporters",
        PluginCapabilities.IoExporters => "Mda.Text.Plugins.Capability.IoExporters",
        PluginCapabilities.ExportFrameProcessors => "Mda.Text.Plugins.Capability.ExportFrameProcessors",
        PluginCapabilities.RequestPng => "Mda.Text.Plugins.Capability.RequestPng",
        PluginCapabilities.ExportSinks => "Mda.Text.Plugins.Capability.ExportSinks",
        PluginCapabilities.EditorEvents => "Mda.Text.Plugins.Capability.EditorEvents",
        PluginCapabilities.StorageSettings => "Mda.Text.Plugins.Capability.StorageSettings",
        PluginCapabilities.StorageProject => "Mda.Text.Plugins.Capability.StorageProject",
        _ => throw new ArgumentOutOfRangeException(nameof(capability), capability, null)
    };

    [Fact]
    public async Task EditorPluginsWindow_DisplaysAll21LocalizedCapabilities_AndRunsCommandWithFullContext()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string installDir = Path.Combine(tempRoot, "install-win");
                string pluginDir = StageSelfPlugin(installDir, "com.example.m4.win", "m4-win");

                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(tempRoot, "cache-win");
                shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
                Guid modelId = AddTestModel(shell.Workspace, "win_model.pmx");

                var wsApi = shell.Workspace.CreateScopedWorkspaceService(new PluginServiceScope(
                    "test.sel",
                    new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
                    new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal)));
                await wsApi.EditAsync("Select model", tx =>
                {
                    tx.SetSelection(new SelectionUpdate(SelectedObjectId: modelId));
                    return ValueTask.CompletedTask;
                }, Token);

                await using var service = CreatePluginService(installDir, "prefs-win", shell.Workspace);
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-win")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();
                editor.AttachPlugins(service);

                try
                {
                    await service.InitializeAsync(Token);
                    var enableRes = await service.EnablePluginAsync("com.example.m4.win", Token);
                    Assert.True(enableRes.Succeeded, enableRes.Diagnostic);

                    var mgrWin = new EditorPluginsWindow(editor, service, shell.Workspace);
                    mgrWin.Show();
                    mgrWin.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    try
                    {
                        var list = FindByName<ListBox>(mgrWin, "InstalledPlugins");
                        Assert.Single(list.Items);
                        list.SelectedIndex = 0;
                        mgrWin.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();

                        var badges = mgrWin.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)).ToList();
                        Assert.All(PluginCapabilities.All, cap =>
                        {
                            string key = CapabilityResourceKey(cap);
                            string localized = EditorLocalization.Text(key);
                            Assert.NotEqual(key, localized);
                            Assert.DoesNotContain(cap, badges);
                            Assert.Contains(localized, badges);
                        });

                        foreach (string lang in new[] { "zh-CN", "ja", "en" })
                        {
                            EditorLocalization.SetLanguage(lang);
                            Dispatcher.UIThread.RunJobs();
                            foreach (string cap in PluginCapabilities.All)
                            {
                                string key = CapabilityResourceKey(cap);
                                string label = EditorLocalization.Text(key);
                                Assert.False(string.IsNullOrWhiteSpace(label));
                                Assert.NotEqual(key, label);
                            }
                        }

                        EditorLocalization.SetLanguage("en");
                        Dispatcher.UIThread.RunJobs();

                        var cmdBox = FindByName<ComboBox>(mgrWin, "PluginCommands");
                        var items = cmdBox.ItemsSource!.Cast<object>().ToList();
                        Assert.NotEmpty(items);
                        Assert.Equal("Inspect Context Command", items[0].ToString());
                        cmdBox.SelectedIndex = 0;

                        var runBtn = FindByName<Button>(mgrWin, "RunPluginCommandButton");
                        runBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                        string markerPath = Path.Combine(pluginDir, "cmd-context.txt");
                        for (int i = 0; i < 60 && !File.Exists(markerPath); i++)
                        {
                            await Task.Delay(25, Token);
                            Dispatcher.UIThread.RunJobs();
                        }
                        Assert.True(File.Exists(markerPath), "Command marker file should have been written by plugin execution.");
                        string marker = File.ReadAllText(markerPath);
                        Assert.Contains("lang=en", marker);
                        Assert.Contains("hasUi=True", marker);
                        Assert.Contains("selectedModel=" + modelId.ToString("D"), marker);
                        Assert.Contains("status-from-plugin", shell.OperationStatus);
                    }
                    finally
                    {
                        mgrWin.Close();
                    }
                }
                finally
                {
                    await editor.ReleasePluginsAsync();
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task EditorHostUiService_MarshalsFormProgressAndStatusFromBackgroundThread()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                using var shell = new EditorShellViewModel();
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-ui")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();

                try
                {
                    var ui = new EditorHostUiService(editor, () => shell);

                    await Task.Run(() => ui.NotifyStatus(LocalizedText.From("BG status ok"), PluginNotificationSeverity.Warning), Token);
                    for (int i = 0; i < 20 && shell.OperationStatus != "BG status ok"; i++)
                    {
                        await Task.Delay(20, Token);
                        Dispatcher.UIThread.RunJobs();
                    }
                    Assert.Equal("BG status ok", shell.OperationStatus);
                    Assert.Equal(PluginNotificationSeverity.Warning, shell.PluginNotificationSeverity);

                    int progressResult = await Task.Run(() =>
                        ui.RunWithProgressAsync(
                            LocalizedText.From("Background Job"),
                            async (reporter, ct) =>
                            {
                                reporter.Report(0.4, LocalizedText.From("Step 1"));
                                await Task.Delay(30, ct);
                                reporter.Report(1.0, LocalizedText.From("Done"));
                                return 42;
                            },
                            isCancellable: true,
                            Token),
                        Token);
                    Assert.Equal(42, progressResult);

                    using var progCts = new CancellationTokenSource(50);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    {
                        await Task.Run(() =>
                            ui.RunWithProgressAsync(
                                LocalizedText.From("Cancel Job"),
                                async (_, ct) =>
                                {
                                    await Task.Delay(5000, ct);
                                    return 1;
                                },
                                isCancellable: true,
                                progCts.Token),
                            Token);
                    });

                    var formTask = Task.Run(() => ui.ShowFormAsync(new PluginFormRequest(
                        LocalizedText.From("Test Form"),
                        [
                            new PluginUiTextInput("name", LocalizedText.From("Name"), "Initial"),
                            new PluginUiNumberBox("count", LocalizedText.From("Count"), 5, 0, 100, 1, 0)
                        ]), Token), Token);

                    Window? dialog = null;
                    for (int i = 0; i < 60 && dialog is null; i++)
                    {
                        await Task.Delay(20, Token);
                        Dispatcher.UIThread.RunJobs();
                        dialog = editor.OwnedWindows.FirstOrDefault(w => w.IsVisible && w is not EditorPluginToolWindow);
                    }
                    Assert.NotNull(dialog);

                    var num = dialog!.GetVisualDescendants().OfType<EditorNumericUpDown>().Single();
                    var okBtn = FindByName<Button>(dialog, "PluginFormConfirmButton");
                    var textBox = dialog.GetVisualDescendants().OfType<TextBox>().First(t => !t.IsReadOnly);

                    num.Text = "abc-not-a-number";
                    Dispatcher.UIThread.RunJobs();
                    okBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(dialog.IsVisible);
                    Assert.False(formTask.IsCompleted);

                    num.Text = "12";
                    num.Value = 12m;
                    textBox.Text = "Updated";
                    Dispatcher.UIThread.RunJobs();
                    okBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    var formRes = await formTask;
                    Assert.NotNull(formRes);
                    Assert.True(formRes!.Confirmed);
                    Assert.Equal("Updated", formRes.Values["name"]);
                    Assert.Equal(12d, Convert.ToDouble(formRes.Values["count"]));

                    using var formCts = new CancellationTokenSource(80);
                    var cancelFormTask = Task.Run(() => ui.ShowFormAsync(new PluginFormRequest(
                        LocalizedText.From("Cancelled Form"),
                        [new PluginUiTextInput("k", LocalizedText.From("Key"), "v")]), formCts.Token), Token);
                    for (int i = 0; i < 40 && !cancelFormTask.IsCompleted; i++)
                    {
                        await Task.Delay(20, Token);
                        Dispatcher.UIThread.RunJobs();
                    }
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelFormTask);
                }
                finally
                {
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task TopBarAndAllFiveContextMenus_InjectContributionsHonorOrderVisibilityAndMetadata()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string installDir = Path.Combine(tempRoot, "install-menus");
                string pluginDir = StageSelfPlugin(installDir, "com.example.m4.menus", "m4-menus");

                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(tempRoot, "cache-menus");
                shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

                Guid modelId = AddTestModel(shell.Workspace, "menu_model.pmx");
                var wsApi = shell.Workspace.CreateScopedWorkspaceService(new PluginServiceScope(
                    "test.menus",
                    new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
                    new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal)));
                await wsApi.EditAsync("Add light and select", tx =>
                {
                    Guid lightId = tx.AddNativeLight(new NativeLightSnapshot(
                        Guid.Empty, "KeyLight", NativeLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One));
                    tx.SetSelection(new SelectionUpdate(
                        SelectedObjectId: modelId,
                        SelectedBoneIndices: [0],
                        SelectedLightIds: [lightId]));
                    return ValueTask.CompletedTask;
                }, Token);

                await using var service = CreatePluginService(installDir, "prefs-menus", shell.Workspace);
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-menus")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();
                editor.AttachPlugins(service);

                try
                {
                    await service.InitializeAsync(Token);
                    Assert.True((await service.EnablePluginAsync("com.example.m4.menus", Token)).Succeeded);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    var pluginsTop = editor.FindControl<MenuItem>("PluginsTopMenuItem")!;
                    var helpMenu = editor.FindControl<MenuItem>("HelpMenuItem")!;
                    Assert.NotNull(editor.FindControl<MenuItem>("PluginsMenuItem"));
                    Assert.Contains(editor.FindControl<MenuItem>("PluginsTopManageMenuItem"), pluginsTop.Items.OfType<MenuItem>());
                    Assert.Contains(editor.FindControl<MenuItem>("PluginsMenuItem"), helpMenu.Items.OfType<MenuItem>());

                    string[] topMenuNames =
                    [
                        "PluginsTopMenuItem", "FileMenuItem", "EditMenuItem", "ModelMenuItem",
                        "MotionMenuItem", "ViewMenuItem", "ExportMenuItem", "HelpMenuItem"
                    ];
                    foreach (string name in topMenuNames)
                    {
                        var menu = editor.FindControl<MenuItem>(name)!;
                        var labels = menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
                        Assert.Contains(labels, l => l != null && l.Contains(name.Replace("MenuItem", "").Replace("PluginsTop", "Group"), StringComparison.OrdinalIgnoreCase));
                    }

                    var pluginMenuItems = pluginsTop.Items.Cast<object>().ToList();
                    var visibleHeaders = pluginMenuItems.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
                    Assert.DoesNotContain("Hidden Top Item", visibleHeaders);
                    Assert.DoesNotContain("Throwing Predicate Item", visibleHeaders);
                    int idxA = visibleHeaders.IndexOf("Group A Item");
                    int idxB = visibleHeaders.IndexOf("Group B Item");
                    Assert.True(idxA >= 0 && idxB > idxA);
                    Assert.Contains(pluginMenuItems, item => item is Separator);

                    var disabledItem = pluginMenuItems.OfType<MenuItem>().Single(m => m.Header?.ToString() == "Disabled Top Item");
                    Assert.False(disabledItem.IsEnabled);

                    var gestureItem = pluginMenuItems.OfType<MenuItem>().Single(m => m.Header?.ToString() == "Group A Item");
                    Assert.NotNull(gestureItem.InputGesture);
                    var subParent = pluginMenuItems.OfType<MenuItem>().Single(m => m.Header?.ToString() == "SubMenu Parent");
                    Assert.Single(subParent.Items.OfType<MenuItem>());

                    var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                    var modelItem = shell.Browser.Models.First();

                    var modelMenuControls = (Control[])typeof(EditorWindow).GetMethod("ModelContextItems", flags)!.Invoke(editor, [modelItem])!;
                    Assert.Contains("M4 Model Context", modelMenuControls.OfType<MenuItem>().Select(m => m.Header?.ToString()));

                    var boneNode = shell.Browser.BoneGroups.SelectMany(g => g.Children).First();
                    var boneControls = (Control[])typeof(EditorWindow).GetMethod("TreeContextItems", flags)!.Invoke(editor, [boneNode, true])!;
                    Assert.Contains("M4 Bone Context", boneControls.OfType<MenuItem>().Select(m => m.Header?.ToString()));

                    var animControls = editor.AnimationContextItems(shell.Animation);
                    Assert.DoesNotContain("M4 Bone Context", animControls.OfType<MenuItem>().Select(m => m.Header?.ToString()));

                    var lightRowControls = (Control[])typeof(EditorWindow).GetMethod("LightRowContextItems", flags)!.Invoke(editor, [null])!;
                    Assert.Contains("M4 Light Context", lightRowControls.OfType<MenuItem>().Select(m => m.Header?.ToString()));

                    var outlineTrackLight = editor.FindControl<ListBoxItem>("OutlineTrackLight")!;
                    var sceneTrackLightControls = (Control[])typeof(EditorWindow).GetMethod("SceneContextItems", flags)!.Invoke(editor, [outlineTrackLight])!;
                    Assert.Contains("M4 Light Context", sceneTrackLightControls.OfType<MenuItem>().Select(m => m.Header?.ToString()));

                    var selectedLightViewportControls = (Control[])typeof(EditorWindow).GetMethod("SelectedLightContextItems", flags)!.Invoke(editor, null)!;
                    Assert.DoesNotContain("M4 Light Context", selectedLightViewportControls.OfType<MenuItem>().Select(m => m.Header?.ToString()));

                    var viewportControls = editor.ViewportMenuItems();
                    var vpItem = viewportControls.OfType<MenuItem>().Single(m => m.Header?.ToString() == "M4 Viewport Context");
                    vpItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

                    var timeline = editor.GetVisualDescendants().OfType<EditorTimeline>().First();
                    var timelineControls = (Control[])typeof(EditorWindow).GetMethod("TimelineMenuItems", flags)!.Invoke(
                        editor, [shell, timeline, new TimelineContextTarget(TimelineContextArea.Ruler, 12u)])!;
                    var tlItem = timelineControls.OfType<MenuItem>().Single(m => m.Header?.ToString() == "M4 Timeline Context");
                    tlItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

                    string vpMarker = Path.Combine(pluginDir, "cmd-viewport.txt");
                    string tlMarker = Path.Combine(pluginDir, "cmd-timeline.txt");
                    for (int i = 0; i < 60 && (!File.Exists(vpMarker) || !File.Exists(tlMarker)); i++)
                    {
                        await Task.Delay(25, Token);
                        Dispatcher.UIThread.RunJobs();
                    }
                    Assert.True(File.Exists(vpMarker));
                    Assert.Contains("executed=true", File.ReadAllText(vpMarker));
                    Assert.True(File.Exists(tlMarker));
                    Assert.Contains("frame=12", File.ReadAllText(tlMarker));
                    Assert.NotNull(helpMenu);
                }
                finally
                {
                    await editor.ReleasePluginsAsync();
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task Domain4Ui_FileInterchangeAndOutputSettings_WireImportersExportersSinksAndOrderedProcessors()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string installDir = Path.Combine(tempRoot, "install-d4");
                StageSelfPlugin(installDir, "com.example.m4.d4", "m4-d4");

                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(tempRoot, "cache-d4");
                shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

                await using var service = CreatePluginService(installDir, "prefs-d4", shell.Workspace);
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-d4")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();
                editor.AttachPlugins(service);

                try
                {
                    var importItem = editor.FindControl<MenuItem>("PluginImportMenuItem")!;
                    var exportItem = editor.FindControl<MenuItem>("PluginExportMenuItem")!;
                    Assert.False(importItem.IsVisible);
                    Assert.False(exportItem.IsVisible);

                    await service.InitializeAsync(Token);
                    Assert.True((await service.EnablePluginAsync("com.example.m4.d4", Token)).Succeeded);
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(importItem.IsVisible);
                    Assert.True(exportItem.IsVisible);
                    Assert.Contains(importItem.Items.OfType<MenuItem>(), m => m.Header?.ToString()!.Contains("M4 Import") == true);
                    Assert.Contains(exportItem.Items.OfType<MenuItem>(), m => m.Header?.ToString()!.Contains("M4 Export") == true);

                    var vm = new OutputSettingsViewModel(
                        current: null,
                        currentFrame: 0,
                        lastKeyframe: 10,
                        hasPaletteReceiver: false,
                        defaultQuality: new ViewQualityOptions(),
                        supportsCaptureMemory: true,
                        pluginService: service);

                    Assert.True(vm.HasPluginExportExtensions);
                    Assert.Equal(2, vm.ExportSinks.Count);
                    Assert.Equal(2, vm.FrameProcessors.Count);
                    Assert.Equal("m4.proc.first", vm.FrameProcessors[0].RegistrationId);
                    Assert.Equal("m4.proc.second", vm.FrameProcessors[1].RegistrationId);

                    Assert.True(vm.TryCreate(out var draftNone));
                    Assert.NotNull(draftNone?.PluginOptions);
                    Assert.NotNull(draftNone!.PluginOptions!.FrameProcessorRegistrationIds);
                    Assert.Empty(draftNone.PluginOptions.FrameProcessorRegistrationIds!);

                    vm.SelectedSinkIndex = 1;
                    Assert.True(vm.IsCustomPluginSink);
                    Assert.Equal(".m4vid", vm.RequiredExtension);

                    vm.FrameProcessors[1].IsEnabled = true;
                    vm.MoveFrameProcessor(1, -1);
                    vm.FrameProcessors[1].IsEnabled = true;

                    Assert.True(vm.TryCreate(out var draftSelected));
                    Assert.NotNull(draftSelected?.PluginOptions);
                    Assert.Equal("com.example.m4.d4", draftSelected!.PluginOptions!.SinkPluginId);
                    Assert.Equal("m4.sink.vid", draftSelected.PluginOptions.SinkRegistrationId);
                    Assert.Equal(["m4.proc.second", "m4.proc.first"], draftSelected.PluginOptions.FrameProcessorRegistrationIds);

                    var outWin = new OutputSettingsWindow(vm, canExport: true, _ => Task.FromResult(new EditorPreviewCapabilities()));
                    outWin.Show();
                    outWin.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Assert.NotNull(outWin.FindControl<TabItem>("PluginHooksTab"));
                    Assert.True(outWin.FindControl<TabItem>("PluginHooksTab")!.IsVisible);
                    outWin.Close();
                }
                finally
                {
                    await editor.ReleasePluginsAsync();
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task DeclarativePanels_All19NodesThemeLanguageReactivityConditionalTabAndPopOutRedock()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string installDir = Path.Combine(tempRoot, "install-panels");
                StageSelfPlugin(installDir, "com.example.m4.panels", "m4-panels");

                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(tempRoot, "cache-panels");
                shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
                AddTestModel(shell.Workspace, "panel_model.pmx");

                await using var service = CreatePluginService(installDir, "prefs-panels", shell.Workspace);
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-panels")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();
                editor.AttachPlugins(service);

                try
                {
                    var pluginsTab = editor.FindControl<TabItem>("PluginsTab")!;
                    Assert.False(pluginsTab.IsVisible);

                    await service.InitializeAsync(Token);
                    Assert.True((await service.EnablePluginAsync("com.example.m4.panels", Token)).Succeeded);
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(pluginsTab.IsVisible);
                    Assert.True(shell.PluginPanels.HasDockedPluginPanels);
                    Assert.True(shell.PluginPanels.HasMultipleDockedPanels);
                    Assert.Equal(2, shell.PluginPanels.DockedPanels.Count);

                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    var dockedHost = editor.FindControl<ContentControl>("DockedPluginPanelHost")!;
                    Assert.NotNull(dockedHost.Content);

                    var visualNames = dockedHost.GetVisualDescendants()
                        .Select(v => (v as Control)?.Name)
                        .Where(n => !string.IsNullOrEmpty(n))
                        .ToHashSet(StringComparer.Ordinal);
                    string[] expectedNodes =
                    [
                        "n_col", "n_row", "n_sec", "n_text", "n_sep", "n_btn", "n_toggle",
                        "n_slider", "n_num", "n_drop", "n_color", "n_vec", "n_textin",
                        "n_tex", "n_model", "n_mat", "n_bone", "n_list", "n_status"
                    ];
                    foreach (string nodeId in expectedNodes)
                        Assert.Contains(nodeId, visualNames);

                    EditorLocalization.SetLanguage("ja");
                    Dispatcher.UIThread.RunJobs();
                    var jaText = FindByName<TextBlock>((Control)dockedHost.Content!, "n_text");
                    Assert.Equal("テキストJA", jaText.Text);

                    editor.RequestedThemeVariant = ThemeVariant.Light;
                    Dispatcher.UIThread.RunJobs();
                    editor.RequestedThemeVariant = ThemeVariant.Dark;
                    Dispatcher.UIThread.RunJobs();

                    var actionBtn = FindByName<Button>((Control)dockedHost.Content!, "n_btn");
                    actionBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (int i = 0; i < 40; i++)
                    {
                        await Task.Delay(20, Token);
                        Dispatcher.UIThread.RunJobs();
                        var card = TryFindByName<Border>((Control)dockedHost.Content!, "n_status");
                        if (card is not null && card.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("clicked") == true))
                            break;
                    }
                    Assert.Contains(
                        FindByName<Border>((Control)dockedHost.Content!, "n_status").GetVisualDescendants().OfType<TextBlock>(),
                        t => t.Text?.Contains("clicked") == true);

                    var firstPanel = shell.PluginPanels.DockedPanels[0];
                    var floatWin1 = shell.PluginPanels.PopOut(firstPanel, editor);
                    Assert.NotNull(floatWin1);
                    Assert.True(floatWin1!.IsVisible);
                    Assert.True(pluginsTab.IsVisible);

                    var canDrop = (bool)typeof(EditorWindow).GetProperty("CanReceiveFileDrop", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
                    Assert.True(canDrop);

                    var secondPanel = shell.PluginPanels.DockedPanels[0];
                    var floatWin2 = shell.PluginPanels.PopOut(secondPanel, editor);
                    Assert.NotNull(floatWin2);
                    Assert.False(pluginsTab.IsVisible);
                    Assert.Equal(EditorInspectorPage.Style, shell.InspectorPage);

                    shell.PluginPanels.Redock(firstPanel, selectPluginsTab: true);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(pluginsTab.IsVisible);
                    Assert.Equal(EditorInspectorPage.Plugins, shell.InspectorPage);

                    Assert.True((await service.DisablePluginAsync("com.example.m4.panels", Token)).Succeeded);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(floatWin2!.IsVisible);
                    Assert.False(pluginsTab.IsVisible);
                    Assert.Equal(EditorInspectorPage.Style, shell.InspectorPage);
                }
                finally
                {
                    await editor.ReleasePluginsAsync();
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task StyleInspector_GlobalParamsPostProcessStackAndSkyEnvironment_UndoRedoPmaAndRenderEngineBinding()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string installDir = Path.Combine(tempRoot, "install-style");
                StageSelfPlugin(installDir, "com.example.m4.style", "m4-style");

                using var ws = CreateTestWorkspace("style-pma");
                await using var service = CreatePluginService(installDir, "prefs-style", ws);
                await service.InitializeAsync(Token);
                Assert.True((await service.EnablePluginAsync("com.example.m4.style", Token)).Succeeded);
                ws.AttachPluginService(service);
                AddTestModel(ws, "style_model.pmx");

                Assert.True(string.IsNullOrEmpty(service.Diagnostic), service.Diagnostic);
                Assert.NotEmpty(service.Styles);
                Assert.NotEmpty(service.CurrentStyleCatalog.Styles);
                Assert.True(ws.SetDefaultRenderingStyle(new RenderingPresetReference("m4.toon")));

                var inspector = new EditorStyleInspectorViewModel();
                inspector.AttachWorkspace(ws);
                inspector.AttachPluginService(service);
                inspector.Refresh(ws.Session, null, canEditValue: true, hasProjectValue: true);

                Assert.True(inspector.HasStyleGlobalParameters);
                Assert.True(inspector.CanEditStyleGlobalParameters);
                var updatedGlobal = new StyleMaterialBindingData(
                    "m4.toon",
                    "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.85 });
                inspector.UpdateStyleGlobalParameters(updatedGlobal);
                Assert.Equal(0.85, ws.StyleGlobalParameters["m4.toon"].NumberValues!["rimStrength"]);
                inspector.ResetStyleGlobalParameters();
                Assert.False(ws.StyleGlobalParameters.ContainsKey("m4.toon"));
                Assert.True(ws.Undo());
                Assert.Equal(0.85, ws.StyleGlobalParameters["m4.toon"].NumberValues!["rimStrength"]);

                Assert.True(inspector.HasAvailablePostProcessEffects);
                inspector.AddPostProcessEffect("fx.alpha");
                inspector.AddPostProcessEffect("fx.beta");
                Assert.Equal(["fx.alpha", "fx.beta"], ws.PostProcessStack.Select(e => e.EffectId));

                inspector.MovePostProcessEntry(1, -1);
                Assert.Equal(["fx.beta", "fx.alpha"], ws.PostProcessStack.Select(e => e.EffectId));
                inspector.SetPostProcessEntryEnabled(0, false);
                Assert.False(ws.PostProcessStack[0].Enabled);

                var ppParams = new StyleMaterialBindingData(
                    "fx.alpha",
                    "postprocess",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["intensity"] = 1.75 });
                inspector.UpdatePostProcessEntryParameters(1, ppParams);
                Assert.Equal(1.75, ws.PostProcessStack[1].Parameters!.NumberValues!["intensity"]);

                Assert.False(ws.SkyEnvironment.Enabled);
                Assert.False(inspector.SkyEnabled);
                inspector.SkyEnabled = true;
                Assert.True(ws.SkyEnvironment.Enabled);
                Assert.Equal("sky.studio", ws.SkyEnvironment.EnvironmentId);
                var skyParams = new StyleMaterialBindingData(
                    "sky.studio",
                    "sky",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["exposure"] = 2.0 });
                inspector.UpdateSkyParameters(skyParams);
                Assert.Equal(2.0, ws.SkyEnvironment.Parameters!.NumberValues!["exposure"]);

                // Verify ModernBinding captures non-empty PostProcess & Sky state & hot-update state
                var binding = EditorModernRenderEngine.Instance.Bind(ws);
                var bindFlags = BindingFlags.Instance | BindingFlags.NonPublic;
                var boundPpStack = (IReadOnlyList<PostProcessEntrySnapshot>)binding.GetType().GetField("postProcessStack", bindFlags)!.GetValue(binding)!;
                var boundSky = (SkyEnvironmentStateSnapshot?)binding.GetType().GetField("skyEnvironment", bindFlags)!.GetValue(binding);
                Assert.Equal(2, boundPpStack.Count);
                Assert.True(boundSky?.Enabled);
                Assert.Equal("sky.studio", boundSky?.EnvironmentId);
                Assert.Equal(2, ws.CapturePluginRenderState().PostProcessStack.Count);

                Assert.True(ws.SetDefaultRenderingStyle(RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd)));
                string pmaPath = Path.Combine(tempRoot, "project.pma");
                ws.Save(pmaPath, Token);

                Assert.True((await service.DisablePluginAsync("com.example.m4.style", Token)).Succeeded);
                using var wsReload = CreateTestWorkspace("style-reload");
                wsReload.AttachPluginService(service);
                wsReload.Open(pmaPath, Token);

                var reloadInspector = new EditorStyleInspectorViewModel();
                reloadInspector.AttachWorkspace(wsReload);
                reloadInspector.AttachPluginService(service);
                reloadInspector.Refresh(wsReload.Session, null, canEditValue: true, hasProjectValue: true);
                Assert.Equal(2, reloadInspector.PostProcessEntries.Count);
                Assert.All(reloadInspector.PostProcessEntries, e => Assert.True(e.IsPluginMissing));
                Assert.Equal(1.75, wsReload.PostProcessStack[1].Parameters!.NumberValues!["intensity"]);
                Assert.True(reloadInspector.IsSkyPluginMissing);
                Assert.True(wsReload.SkyEnvironment.Enabled);
                Assert.Equal("sky.studio", wsReload.SkyEnvironment.EnvironmentId);
                Assert.Equal(2.0, wsReload.SkyEnvironment.Parameters!.NumberValues!["exposure"]);
                Assert.Equal(0.85, wsReload.StyleGlobalParameters["m4.toon"].NumberValues!["rimStrength"]);

                var missingBind = EditorModernRenderEngine.Instance.Bind(wsReload);
                Assert.Single(wsReload.CapturePostProcessEntrySnapshots(), s => s.EffectId == "fx.alpha" && s.IsPluginMissing);
                Assert.True(wsReload.CaptureSkyEnvironmentSnapshot().IsPluginMissing);
                Assert.NotNull(missingBind);
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task LanguageSwitch_WithDropdownListPickersAndStyleParameters_EmitsZeroSpuriousActionsOrUndoSteps_AndKeepsInlineControlsSynced()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("zh-CN");
                string installDir = Path.Combine(tempRoot, "install-lang-repro");
                string pluginDir = StageSelfPlugin(
                    installDir,
                    "com.example.m4.langrepro",
                    "m4-langrepro",
                    providedStyles: ["m4.toon.enum_bone"],
                    entryType: typeof(M4LanguageSwitchRegressionPlugin));

                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(tempRoot, "cache-lang-repro");
                shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
                AddTestModel(shell.Workspace, "lang_repro_model.pmx");

                await using var service = CreatePluginService(installDir, "prefs-lang-repro", shell.Workspace);
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-lang-repro")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();
                editor.AttachPlugins(service);

                try
                {
                    await service.InitializeAsync(Token);
                    Assert.True((await service.EnablePluginAsync("com.example.m4.langrepro", Token)).Succeeded);
                    Assert.True(shell.Workspace.SetDefaultRenderingStyle(new RenderingPresetReference("m4.toon.enum_bone")));

                    var initialData = new StyleMaterialBindingData(
                        "m4.toon.enum_bone",
                        "global",
                        NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.3 },
                        StringValues: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["mode"] = "soft",
                            ["focusBone"] = "Root"
                        });
                    shell.StyleInspector.UpdateStyleGlobalParameters(initialData);

                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    var styleGlobalHost = editor.FindControl<ContentControl>("StyleGlobalParametersHost")!;
                    Assert.NotNull(styleGlobalHost.Content);
                    var initialSlider = styleGlobalHost.GetVisualDescendants().OfType<EditorValueSlider>().Single();
                    Assert.Equal(0.3m, initialSlider.Number);

                    // Programmatic UpdateStyleGlobalParameters must synchronize the inline editor controls.
                    var programmaticData = new StyleMaterialBindingData(
                        "m4.toon.enum_bone",
                        "global",
                        NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.75 },
                        StringValues: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["mode"] = "soft",
                            ["focusBone"] = "Root"
                        });
                    shell.StyleInspector.UpdateStyleGlobalParameters(programmaticData);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    var syncedSlider = styleGlobalHost.GetVisualDescendants().OfType<EditorValueSlider>().Single();
                    Assert.Equal(0.75m, syncedSlider.Number);

                    // Also verify EditAsync + Undo synchronize the inline editor controls.
                    var wsApi = shell.Workspace.CreateScopedWorkspaceService(new PluginServiceScope(
                        "test.sync",
                        new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
                        new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal)));
                    await wsApi.EditAsync("Edit global params", tx =>
                    {
                        tx.SetStyleGlobalParameters("m4.toon.enum_bone", new StyleMaterialBindingData(
                            "m4.toon.enum_bone",
                            "global",
                            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 1.25 },
                            StringValues: new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["mode"] = "soft",
                                ["focusBone"] = "Root"
                            }));
                        return ValueTask.CompletedTask;
                    }, Token);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(1.25m, styleGlobalHost.GetVisualDescendants().OfType<EditorValueSlider>().Single().Number);

                    Assert.True(shell.Workspace.Undo());
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(0.75m, styleGlobalHost.GetVisualDescendants().OfType<EditorValueSlider>().Single().Number);

                    // Switch to the Plugins tab so the declarative panel with Dropdown, List, and Pickers is live too.
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    var dockedHost = editor.FindControl<ContentControl>("DockedPluginPanelHost")!;
                    Assert.NotNull(dockedHost.Content);

                    // Also exercise an in-process declarative panel to capture exact PluginUiActionEvent payloads.
                    var directActions = new List<PluginUiActionEvent>();
                    var directPanel = new InProcessLanguagePanel();
                    var directControl = EditorPluginUiRenderer.BuildPanel(
                        directPanel,
                        new PluginPanelContext(EditorLocalization.CurrentLanguage, WorkspaceSelectionSummary.Empty, null),
                        shell.Workspace,
                        evt =>
                        {
                            directActions.Add(evt);
                            return Task.CompletedTask;
                        });
                    var directWin = new Window { Width = 320, Height = 480, Content = directControl };
                    directWin.Show();
                    try
                    {
                        directWin.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();

                        var historyLedger = (WorkspaceHistoryLedger)typeof(EditorProjectWorkspace)
                            .GetField("history", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .GetValue(shell.Workspace)!;
                        int undoCountBefore = historyLedger.UndoCount;
                        string actionLogPath = Path.Combine(pluginDir, "lang-actions.log");
                        if (File.Exists(actionLogPath))
                            File.Delete(actionLogPath);

                        foreach (string lang in new[] { "en", "ja", "en", "zh-CN" })
                        {
                            EditorLocalization.SetLanguage(lang);
                            editor.UpdateLayout();
                            directWin.UpdateLayout();
                            Dispatcher.UIThread.RunJobs();

                            // Verify labels updated cleanly on declarative panel controls.
                            var drop = FindByName<Control>((Control)dockedHost.Content!, "drop_lang").GetVisualDescendants().OfType<ComboBox>().Single();
                            var list = FindByName<Control>((Control)dockedHost.Content!, "list_lang").GetVisualDescendants().OfType<ListBox>().Single();
                            var modelPicker = FindByName<Control>((Control)dockedHost.Content!, "model_lang").GetVisualDescendants().OfType<ComboBox>().Single();
                            string expectedDrop = lang switch { "en" => "Alpha", "ja" => "アルファ", _ => "甲" };
                            string expectedList = lang switch { "en" => "Item 1", "ja" => "項目1", _ => "项目1" };
                            string expectedNone = lang switch { "en" => "(None)", "ja" => "（なし）", _ => "（无）" };
                            Assert.Equal(expectedDrop, drop.SelectedItem?.ToString());
                            Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == expectedList);
                            Assert.Equal(expectedNone, modelPicker.SelectedItem?.ToString());

                            // Verify direct BuildPanel controls also updated labels cleanly.
                            var directDrop = FindByName<Control>(directControl, "direct_drop").GetVisualDescendants().OfType<ComboBox>().Single();
                            var directModel = FindByName<Control>(directControl, "direct_model").GetVisualDescendants().OfType<ComboBox>().Single();
                            Assert.Equal(expectedDrop, directDrop.SelectedItem?.ToString());
                            Assert.Equal(expectedNone, directModel.SelectedItem?.ToString());

                            // Verify StyleInspectorPage Enum parameter label updated cleanly too.
                            var styleDrop = styleGlobalHost.GetVisualDescendants().OfType<ComboBox>().First();
                            string expectedMode = lang switch { "en" => "Soft", "ja" => "ソフト", _ => "柔和" };
                            Assert.Equal(expectedMode, styleDrop.SelectedItem?.ToString());
                        }

                        int undoCountAfter = historyLedger.UndoCount;
                        Assert.Equal(undoCountBefore, undoCountAfter);
                        Assert.False(File.Exists(actionLogPath), "Language switch must not fire spurious OnActionAsync calls on plugin panels.");
                        Assert.Empty(directActions);

                        var retained = shell.Workspace.StyleGlobalParameters["m4.toon.enum_bone"];
                        Assert.Equal(0.75, retained.NumberValues!["rimStrength"]);
                        Assert.Equal("soft", retained.StringValues!["mode"]);
                        Assert.Equal("Root", retained.StringValues!["focusBone"]);

                        // Single Undo must revert 0.75 -> 0.3 directly (no spurious Undo steps injected).
                        Assert.True(shell.Workspace.Undo());
                        Assert.Equal(0.3, shell.Workspace.StyleGlobalParameters["m4.toon.enum_bone"].NumberValues!["rimStrength"]);
                    }
                    finally
                    {
                        directWin.Close();
                    }
                }
                finally
                {
                    await editor.ReleasePluginsAsync();
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    [Fact]
    public async Task MenuGroupsWithHiddenOrThrowingSubItems_EmitZeroOrphanSeparatorsAndNoEmptySubmenus()
    {
        await session.Dispatch<bool>(async () =>
        {
            string prevLang = EditorLocalization.CurrentLanguage;
            try
            {
                EditorLocalization.SetLanguage("en");
                string installDir = Path.Combine(tempRoot, "install-menu-repro");
                StageSelfPlugin(
                    installDir,
                    "com.example.m4.menurepro",
                    "m4-menurepro",
                    providedStyles: [],
                    entryType: typeof(M4HiddenSubItemsMenuRegressionPlugin));

                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(tempRoot, "cache-menu-repro");
                shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
                AddTestModel(shell.Workspace, "menu_repro_model.pmx");

                await using var service = CreatePluginService(installDir, "prefs-menu-repro", shell.Workspace);
                var editor = new EditorWindow(false, new EditorPreferences
                {
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery-menu-repro")
                });
                var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                viewport.IsVisible = false;
                editor.DataContext = shell;
                editor.Show();
                editor.AttachPlugins(service);

                try
                {
                    await service.InitializeAsync(Token);
                    Assert.True((await service.EnablePluginAsync("com.example.m4.menurepro", Token)).Succeeded);
                    editor.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    static void AssertNoOrphanSeparators(System.Collections.IEnumerable rawItems, string surface)
                    {
                        var visible = rawItems.OfType<Control>().Where(c => c.IsVisible).ToList();
                        Assert.NotEmpty(visible);
                        Assert.False(visible[0] is Separator, $"{surface}: leading orphan separator detected.");
                        Assert.False(visible[^1] is Separator, $"{surface}: trailing orphan separator detected.");
                        for (int i = 1; i < visible.Count; i++)
                        {
                            Assert.False(
                                visible[i - 1] is Separator && visible[i] is Separator,
                                $"{surface}: consecutive orphan separators detected at index {i}.");
                        }
                    }

                    static IReadOnlyList<string> CollectHeaders(System.Collections.IEnumerable rawItems)
                        => rawItems.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList();

                    string[] forbiddenEmptyParents =
                    [
                        "Empty Group A", "Empty Group B", "Empty Group C",
                        "Leading Empty", "Middle Empty", "Trailing Empty",
                        "Context Leading Empty", "Context Middle Empty", "Context Trailing Empty"
                    ];

                    var viewMenu = editor.FindControl<MenuItem>("ViewMenuItem")!;
                    AssertNoOrphanSeparators(viewMenu.Items, "ViewMenuItem");
                    var viewHeaders = CollectHeaders(viewMenu.Items);
                    foreach (string forbidden in forbiddenEmptyParents)
                        Assert.DoesNotContain(forbidden, viewHeaders);

                    var mixedSubmenu = viewMenu.Items.OfType<MenuItem>().Single(m => m.Header?.ToString() == "Mixed Submenu");
                    AssertNoOrphanSeparators(mixedSubmenu.Items, "Mixed Submenu");
                    var mixedHeaders = CollectHeaders(mixedSubmenu.Items);
                    Assert.Equal(["Sub Visible 1", "Sub Visible 2"], mixedHeaders);
                    Assert.Single(mixedSubmenu.Items.OfType<Separator>());

                    var pluginsTop = editor.FindControl<MenuItem>("PluginsTopMenuItem")!;
                    AssertNoOrphanSeparators(pluginsTop.Items, "PluginsTopMenuItem");
                    var pluginsHeaders = CollectHeaders(pluginsTop.Items);
                    foreach (string forbidden in forbiddenEmptyParents)
                        Assert.DoesNotContain(forbidden, pluginsHeaders);
                    Assert.Contains("Plugins Visible 1", pluginsHeaders);
                    Assert.Contains("Plugins Visible 2", pluginsHeaders);

                    var viewportItems = editor.ViewportMenuItems();
                    AssertNoOrphanSeparators(viewportItems, "ViewportContextMenu");
                    var vpHeaders = CollectHeaders(viewportItems);
                    foreach (string forbidden in forbiddenEmptyParents)
                        Assert.DoesNotContain(forbidden, vpHeaders);
                    Assert.Contains("Context Visible Action", vpHeaders);

                    var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                    var modelItem = shell.Browser.Models.First();
                    var modelItems = (Control[])typeof(EditorWindow).GetMethod("ModelContextItems", flags)!.Invoke(editor, [modelItem])!;
                    AssertNoOrphanSeparators(modelItems, "ModelContextMenu");
                    var modelHeaders = CollectHeaders(modelItems);
                    foreach (string forbidden in forbiddenEmptyParents)
                        Assert.DoesNotContain(forbidden, modelHeaders);
                    Assert.Contains("Model Visible Action", modelHeaders);
                }
                finally
                {
                    await editor.ReleasePluginsAsync();
                    CloseEditor(editor);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(prevLang);
            }
            return true;
        }, Token);
    }

    private sealed class InProcessLanguagePanel : IPluginPanelDefinition
    {
        public string PanelId => "panel.direct.lang";
        public LocalizedText Title => LocalizedText.From("Direct");
        public LocalizedText? Description => null;
        public int PreferredOrder => 0;
        public bool CanPopOut => false;
        public event EventHandler? StateChanged { add { } remove { } }

        public PluginUiNode BuildContent(PluginPanelContext context) => new PluginUiColumn("direct_col",
        [
            new PluginUiDropdown(
                "direct_drop",
                LocalizedText.From("Drop"),
                [
                    new("a", new LocalizedText("甲", new Dictionary<string, string> { ["zh-CN"] = "甲", ["en"] = "Alpha", ["ja"] = "アルファ" })),
                    new("b", new LocalizedText("乙", new Dictionary<string, string> { ["zh-CN"] = "乙", ["en"] = "Beta", ["ja"] = "ベータ" }))
                ],
                "a"),
            new PluginUiList(
                "direct_list",
                LocalizedText.From("List"),
                [
                    new PluginUiListItem(
                        "i1",
                        new LocalizedText("项目1", new Dictionary<string, string> { ["zh-CN"] = "项目1", ["en"] = "Item 1", ["ja"] = "項目1" }),
                        new LocalizedText("子项1", new Dictionary<string, string> { ["zh-CN"] = "子项1", ["en"] = "Sub 1", ["ja"] = "サブ1" }))
                ],
                "i1"),
            new PluginUiModelPicker("direct_model", LocalizedText.From("Model"), null),
            new PluginUiMaterialPicker("direct_mat", LocalizedText.From("Mat"), null, null),
            new PluginUiBonePicker("direct_bone", LocalizedText.From("Bone"), null, null),
            new PluginUiTextureSlotPicker("direct_tex", LocalizedText.From("Tex"), null, null)
        ]);

        public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}

internal abstract class PanelStyle : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
{
    public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
    public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [new("default", """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                return EvaluateBuiltInModernV2Surface(input);
            }
            """)];
    public StyleV2DrawData BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole role)
        => new("default", new(role));
}

public sealed class M4LanguageSwitchRegressionPlugin : IMdaPlugin
{
    private readonly string pluginDir;

    public M4LanguageSwitchRegressionPlugin()
    {
        pluginDir = Path.GetDirectoryName(GetType().Assembly.Location) ?? Path.GetTempPath();
    }

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterExtension(PluginCapabilities.RenderingStyles, "m4.toon.enum_bone", new EnumBoneStyleProvider());
        context.RegisterExtension(PluginCapabilities.EditorPanels, "panels.lang", new LangPanelProvider(pluginDir));
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class EnumBoneStyleProvider : IRenderingStyleProvider
    {
        public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [new EnumBoneStyle()];

        private sealed class EnumBoneStyle : PanelStyle
        {
            private static readonly StyleStylizedShadingParameters ValidShading = new(
                0.5f, 0.85f, 0f, new Vector3(0.95f, 0.9f, 0.95f), 0.35f,
                new Vector3(1f, 0.96f, 0.9f), 0.1f, 0.5f, 0f, 1f, 0f, 1f);

            public override string StyleId => "m4.toon.enum_bone";
            public override LocalizedText DisplayName => LocalizedText.From("M4 Enum Bone Style");
            public override StyleStylizedShadingParameters DefaultStylizedShading => ValidShading;
            public override IReadOnlyList<StyleParameterDescriptor> StyleParameters =>
            [
                new("rimStrength", LocalizedText.From("Rim Strength"), StyleParameterKind.Float, DefaultNumber: 0.3, MinNumber: 0.0, MaxNumber: 2.0, Step: 0.05),
                new("mode", LocalizedText.From("Mode"), StyleParameterKind.Enum, DefaultString: "soft", EnumOptions:
                [
                    new StyleEnumOption("soft", new LocalizedText("柔和", new Dictionary<string, string> { ["zh-CN"] = "柔和", ["en"] = "Soft", ["ja"] = "ソフト" })),
                    new StyleEnumOption("crisp", new LocalizedText("锐利", new Dictionary<string, string> { ["zh-CN"] = "锐利", ["en"] = "Crisp", ["ja"] = "シャープ" }))
                ]),
                new("focusBone", LocalizedText.From("Focus Bone"), StyleParameterKind.BoneName, DefaultString: "Root")
            ];
        }
    }

    private sealed class LangPanelProvider(string pluginDir) : IPluginPanelProvider
    {
        public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [new LangPanel(pluginDir)];

        private sealed class LangPanel(string pluginDir) : IPluginPanelDefinition
        {
            public string PanelId => "panel.lang.repro";
            public LocalizedText Title => LocalizedText.From("Lang Repro Panel");
            public LocalizedText? Description => null;
            public int PreferredOrder => 0;
            public bool CanPopOut => false;
            public event EventHandler? StateChanged { add { } remove { } }

            public PluginUiNode BuildContent(PluginPanelContext context) => new PluginUiColumn("lang_col",
            [
                new PluginUiDropdown(
                    "drop_lang",
                    LocalizedText.From("Dropdown"),
                    [
                        new("a", new LocalizedText("甲", new Dictionary<string, string> { ["zh-CN"] = "甲", ["en"] = "Alpha", ["ja"] = "アルファ" })),
                        new("b", new LocalizedText("乙", new Dictionary<string, string> { ["zh-CN"] = "乙", ["en"] = "Beta", ["ja"] = "ベータ" }))
                    ],
                    "a"),
                new PluginUiList(
                    "list_lang",
                    LocalizedText.From("List"),
                    [
                        new PluginUiListItem(
                            "i1",
                            new LocalizedText("项目1", new Dictionary<string, string> { ["zh-CN"] = "项目1", ["en"] = "Item 1", ["ja"] = "項目1" }),
                            new LocalizedText("子项1", new Dictionary<string, string> { ["zh-CN"] = "子项1", ["en"] = "Sub 1", ["ja"] = "サブ1" }))
                    ],
                    "i1"),
                new PluginUiModelPicker("model_lang", LocalizedText.From("Model"), null),
                new PluginUiMaterialPicker("mat_lang", LocalizedText.From("Mat"), null, null),
                new PluginUiBonePicker("bone_lang", LocalizedText.From("Bone"), null, null),
                new PluginUiTextureSlotPicker("tex_lang", LocalizedText.From("Tex"), null, null)
            ]);

            public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken)
            {
                File.AppendAllText(
                    Path.Combine(pluginDir, "lang-actions.log"),
                    $"{action.NodeId}:{action.ActionId}:{action.Value ?? "<null>"}\n");
                return ValueTask.CompletedTask;
            }
        }
    }
}

public sealed class M4HiddenSubItemsMenuRegressionPlugin : IMdaPlugin
{
    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterExtension(PluginCapabilities.EditorCommands, "cmd.ok", new OkCommand());
        context.RegisterExtension(PluginCapabilities.EditorMenus, "menu.repro", new ReproMenuContributor());
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class OkCommand : IPluginCommand
    {
        public LocalizedText Title => LocalizedText.From("OK");
        public LocalizedText? Description => null;
        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new PluginCommandResult("ok"));
    }

    private sealed class ReproMenuContributor : IPluginMenuContributor
    {
        public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
        [
            new("v.emptyA", PluginMenuLocation.ViewMenu, LocalizedText.From("Empty Group A"), "", GroupId: "v.gA", Order: 10,
                SubItems: [new PluginMenuContribution("v.emptyA.c1", PluginMenuLocation.ViewMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)]),
            new("v.emptyB", PluginMenuLocation.ViewMenu, LocalizedText.From("Empty Group B"), "", GroupId: "v.gB", Order: 20,
                SubItems: [new PluginMenuContribution("v.emptyB.c1", PluginMenuLocation.ViewMenu, LocalizedText.From("Throw"), "cmd.ok", IsVisible: _ => throw new InvalidOperationException("boom"))]),
            new("v.mixed", PluginMenuLocation.ViewMenu, LocalizedText.From("Mixed Submenu"), "", GroupId: "v.gC", Order: 30,
                SubItems:
                [
                    new PluginMenuContribution("v.m.e0", PluginMenuLocation.ViewMenu, LocalizedText.From("Sub Empty 0"), "cmd.ok", GroupId: "sub.e0", Order: 1, IsVisible: _ => false),
                    new PluginMenuContribution("v.m.v1", PluginMenuLocation.ViewMenu, LocalizedText.From("Sub Visible 1"), "cmd.ok", GroupId: "sub.v1", Order: 2),
                    new PluginMenuContribution("v.m.e1", PluginMenuLocation.ViewMenu, LocalizedText.From("Sub Throw"), "cmd.ok", GroupId: "sub.e1", Order: 3, IsVisible: _ => throw new InvalidOperationException("boom")),
                    new PluginMenuContribution("v.m.v2", PluginMenuLocation.ViewMenu, LocalizedText.From("Sub Visible 2"), "cmd.ok", GroupId: "sub.v2", Order: 4),
                    new PluginMenuContribution("v.m.e2", PluginMenuLocation.ViewMenu, LocalizedText.From("Sub Empty 2"), "cmd.ok", GroupId: "sub.e2", Order: 5, IsVisible: _ => false)
                ]),
            new("v.emptyC", PluginMenuLocation.ViewMenu, LocalizedText.From("Empty Group C"), "", GroupId: "v.gD", Order: 40,
                SubItems: [new PluginMenuContribution("v.emptyC.c1", PluginMenuLocation.ViewMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)]),

            new("p.leadingEmpty", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Leading Empty"), "", GroupId: "p.g0", Order: -100,
                SubItems: [new PluginMenuContribution("p.l.c", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)]),
            new("p.vis1", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Plugins Visible 1"), "cmd.ok", GroupId: "p.g1", Order: 10),
            new("p.middleEmpty", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Middle Empty"), "", GroupId: "p.g2", Order: 20,
                SubItems: [new PluginMenuContribution("p.m.c", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Throw"), "cmd.ok", IsVisible: _ => throw new InvalidOperationException("boom"))]),
            new("p.vis2", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Plugins Visible 2"), "cmd.ok", GroupId: "p.g3", Order: 30),
            new("p.trailingEmpty", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Trailing Empty"), "", GroupId: "p.g4", Order: 99,
                SubItems: [new PluginMenuContribution("p.t.c", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)]),

            new("vp.lead", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("Context Leading Empty"), "", GroupId: "vp.g0", Order: -10,
                SubItems: [new PluginMenuContribution("vp.l.c", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)]),
            new("vp.vis", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("Context Visible Action"), "cmd.ok", GroupId: "vp.g1", Order: 10),
            new("vp.trail", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("Context Trailing Empty"), "", GroupId: "vp.g2", Order: 99,
                SubItems: [new PluginMenuContribution("vp.t.c", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("Throw"), "cmd.ok", IsVisible: _ => throw new InvalidOperationException("boom"))]),

            new("mdl.lead", PluginMenuLocation.ModelContextMenu, LocalizedText.From("Context Leading Empty"), "", GroupId: "m.g0", Order: -10,
                SubItems: [new PluginMenuContribution("m.l.c", PluginMenuLocation.ModelContextMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)]),
            new("mdl.vis", PluginMenuLocation.ModelContextMenu, LocalizedText.From("Model Visible Action"), "cmd.ok", GroupId: "m.g1", Order: 10),
            new("mdl.trail", PluginMenuLocation.ModelContextMenu, LocalizedText.From("Context Trailing Empty"), "", GroupId: "m.g2", Order: 99,
                SubItems: [new PluginMenuContribution("m.t.c", PluginMenuLocation.ModelContextMenu, LocalizedText.From("Hidden"), "cmd.ok", IsVisible: _ => false)])
        ];
    }
}

public sealed class M4ComprehensiveTestPlugin : IMdaPlugin
{
    private readonly string pluginDir;
    private string panelStatusLine = "initial";

    public M4ComprehensiveTestPlugin()
    {
        pluginDir = Path.GetDirectoryName(GetType().Assembly.Location) ?? Path.GetTempPath();
    }

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterExtension(PluginCapabilities.EditorCommands, "cmd.context", new M4Command(
            new LocalizedText("Inspect Context Command", new Dictionary<string, string>
            {
                ["zh-CN"] = "检查上下文命令",
                ["en"] = "Inspect Context Command",
                ["ja"] = "コンテキスト検査コマンド"
            }),
            new LocalizedText("Verifies PluginCommandContext fields", new Dictionary<string, string>
            {
                ["zh-CN"] = "验证命令上下文字段",
                ["en"] = "Verifies PluginCommandContext fields",
                ["ja"] = "コマンドコンテキスト検証"
            }),
            (cmdCtx, _) =>
            {
                string targetMeta = cmdCtx.TargetMetadata is { Count: > 0 }
                    ? string.Join(";", cmdCtx.TargetMetadata.Select(kv => $"{kv.Key}={kv.Value}"))
                    : "";
                string summary = $"lang={cmdCtx.Language}|hasUi={cmdCtx.Ui is not null}|selectedModel={cmdCtx.Selection.SelectedObjectId:D}|meta={targetMeta}";
                File.WriteAllText(Path.Combine(pluginDir, "cmd-context.txt"), summary);
                cmdCtx.Ui?.NotifyStatus(LocalizedText.From("status-from-plugin"), PluginNotificationSeverity.Success);
                return ValueTask.FromResult(new PluginCommandResult("ok"));
            }));

        context.RegisterExtension(PluginCapabilities.EditorCommands, "cmd.viewport", new M4Command(
            LocalizedText.From("M4 Viewport Context"), null,
            (cmdCtx, _) =>
            {
                string meta = string.Join(";", (cmdCtx.TargetMetadata ?? new Dictionary<string, string>()).Select(kv => $"{kv.Key}={kv.Value}"));
                File.WriteAllText(Path.Combine(pluginDir, "cmd-viewport.txt"), $"executed=true|meta={meta}");
                return ValueTask.FromResult(new PluginCommandResult("vp"));
            }));

        context.RegisterExtension(PluginCapabilities.EditorCommands, "cmd.timeline", new M4Command(
            LocalizedText.From("M4 Timeline Context"), null,
            (cmdCtx, _) =>
            {
                string meta = string.Join(";", (cmdCtx.TargetMetadata ?? new Dictionary<string, string>()).Select(kv => $"{kv.Key}={kv.Value}"));
                File.WriteAllText(Path.Combine(pluginDir, "cmd-timeline.txt"), meta);
                return ValueTask.FromResult(new PluginCommandResult("tl"));
            }));

        context.RegisterExtension(PluginCapabilities.EditorCommands, "cmd.noop", new M4Command(
            LocalizedText.From("Noop Command"), null,
            (_, _) => ValueTask.FromResult(new PluginCommandResult("noop"))));

        context.RegisterExtension(PluginCapabilities.EditorMenus, "menu.all", new M4MenuContributor());
        context.RegisterExtension(PluginCapabilities.EditorPanels, "panels.main", new M4PanelProvider(
            () => panelStatusLine,
            next => panelStatusLine = next));

        context.RegisterExtension(PluginCapabilities.IoImporters, "m4.importer", new M4Importer());
        context.RegisterExtension(PluginCapabilities.IoExporters, "m4.exporter", new M4Exporter());
        context.RegisterExtension(PluginCapabilities.ExportFrameProcessors, "m4.proc.second", new M4FrameProcessor("m4.proc.second", "Second Proc", 20));
        context.RegisterExtension(PluginCapabilities.ExportFrameProcessors, "m4.proc.first", new M4FrameProcessor("m4.proc.first", "First Proc", 10));
        context.RegisterExtension(PluginCapabilities.ExportSinks, "m4.sink.vid", new M4SinkProvider());

        context.RegisterExtension(PluginCapabilities.RenderingStyles, "m4.toon", new M4StyleProvider());
        context.RegisterExtension(PluginCapabilities.RenderingPostProcess, "m4.pp", new M4PostProcessProvider());
        context.RegisterExtension(PluginCapabilities.RenderingEnvironment, "m4.sky", new M4SkyProvider());

        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class M4Command(
        LocalizedText title,
        LocalizedText? description,
        Func<PluginCommandContext, CancellationToken, ValueTask<PluginCommandResult>> handler) : IPluginCommand
    {
        public LocalizedText Title => title;
        public LocalizedText? Description => description;
        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
            => handler(context, cancellationToken);
    }

    private sealed class M4MenuContributor : IPluginMenuContributor
    {
        public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
        [
            new("top.groupB", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Group B Item"), "cmd.noop", GroupId: "groupB", Order: 20),
            new("top.groupA", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Group A Item"), "cmd.noop", GroupId: "groupA", Order: 10, InputGesture: "Ctrl+Shift+P"),
            new("top.disabled", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Disabled Top Item"), "cmd.noop", GroupId: "groupA", Order: 15, IsEnabled: _ => false),
            new("top.hidden", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Hidden Top Item"), "cmd.noop", GroupId: "groupA", Order: 16, IsVisible: _ => false),
            new("top.throwing", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Throwing Predicate Item"), "cmd.noop", GroupId: "groupA", Order: 17, IsVisible: _ => throw new InvalidOperationException("boom")),
            new("top.sub", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("SubMenu Parent"), "", GroupId: "groupB", Order: 30,
                SubItems: [new PluginMenuContribution("top.sub.child", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("SubMenu Child"), "cmd.noop")]),

            new("top.file", PluginMenuLocation.FileMenu, LocalizedText.From("File Plugin Action"), "cmd.noop"),
            new("top.edit", PluginMenuLocation.EditMenu, LocalizedText.From("Edit Plugin Action"), "cmd.noop"),
            new("top.model", PluginMenuLocation.ModelMenu, LocalizedText.From("Model Plugin Action"), "cmd.noop"),
            new("top.motion", PluginMenuLocation.MotionMenu, LocalizedText.From("Motion Plugin Action"), "cmd.noop"),
            new("top.view", PluginMenuLocation.ViewMenu, LocalizedText.From("View Plugin Action"), "cmd.noop"),
            new("top.export", PluginMenuLocation.ExportMenu, LocalizedText.From("Export Plugin Action"), "cmd.noop"),
            new("top.help", PluginMenuLocation.HelpMenu, LocalizedText.From("Help Plugin Action"), "cmd.noop"),

            new("ctx.model", PluginMenuLocation.ModelContextMenu, LocalizedText.From("M4 Model Context"), "cmd.noop"),
            new("ctx.bone", PluginMenuLocation.BoneContextMenu, LocalizedText.From("M4 Bone Context"), "cmd.noop"),
            new("ctx.light", PluginMenuLocation.LightContextMenu, LocalizedText.From("M4 Light Context"), "cmd.noop"),
            new("ctx.vp", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("M4 Viewport Context"), "cmd.viewport"),
            new("ctx.tl", PluginMenuLocation.TimelineContextMenu, LocalizedText.From("M4 Timeline Context"), "cmd.timeline")
        ];
    }

    private sealed class M4PanelProvider(Func<string> getStatus, Action<string> setStatus) : IPluginPanelProvider
    {
        public IReadOnlyList<IPluginPanelDefinition> GetPanels() =>
        [
            new ShowcasePanel(getStatus, setStatus),
            new SecondaryPanel()
        ];

        private sealed class ShowcasePanel(Func<string> getStatus, Action<string> setStatus) : IPluginPanelDefinition
        {
            public string PanelId => "panel.showcase";
            public LocalizedText Title => LocalizedText.From("Showcase Panel");
            public LocalizedText? Description => LocalizedText.From("Covers all 19 PluginUiNode types.");
            public int PreferredOrder => 1;
            public bool CanPopOut => true;
            public event EventHandler? StateChanged;

            public PluginUiNode BuildContent(PluginPanelContext context)
            {
                var localizedSample = new LocalizedText("TextEN", new Dictionary<string, string>
                {
                    ["zh-CN"] = "文本ZH",
                    ["en"] = "TextEN",
                    ["ja"] = "テキストJA"
                });

                return new PluginUiColumn("n_col",
                [
                    new PluginUiSection("n_sec", LocalizedText.From("Showcase Section"),
                    [
                        new PluginUiRow("n_row",
                        [
                            new PluginUiText("n_text", localizedSample, PluginUiTextStyle.Heading),
                            new PluginUiSeparator("n_sep")
                        ]),
                        new PluginUiButton("n_btn", LocalizedText.From("Trigger Update"), "update", PluginUiButtonVariant.Primary),
                        new PluginUiToggle("n_toggle", LocalizedText.From("Enable Feature"), true),
                        new PluginUiSlider("n_slider", LocalizedText.From("Intensity"), 0.5, 0, 1, 0.05),
                        new PluginUiNumberBox("n_num", LocalizedText.From("Iterations"), 4, 1, 16, 1, 0),
                        new PluginUiDropdown("n_drop", LocalizedText.From("Mode"), [new("a", LocalizedText.From("Alpha")), new("b", LocalizedText.From("Beta"))], "a"),
                        new PluginUiColorPicker("n_color", LocalizedText.From("Tint"), new Vector4(1, 0.5f, 0.25f, 1), IncludeAlpha: true),
                        new PluginUiVectorInput("n_vec", LocalizedText.From("Offset"), [1f, 2f, 3f], Dimension: 3),
                        new PluginUiTextInput("n_textin", LocalizedText.From("Tag"), "hello"),
                        new PluginUiTextureSlotPicker("n_tex", LocalizedText.From("Texture"), context.Selection.SelectedObjectId, 0),
                        new PluginUiModelPicker("n_model", LocalizedText.From("Target Model"), context.Selection.SelectedObjectId),
                        new PluginUiMaterialPicker("n_mat", LocalizedText.From("Target Material"), context.Selection.SelectedObjectId, 0),
                        new PluginUiBonePicker("n_bone", LocalizedText.From("Target Bone"), context.Selection.SelectedObjectId, 0),
                        new PluginUiList("n_list", LocalizedText.From("Presets"), [new PluginUiListItem("i1", LocalizedText.From("Item 1"), LocalizedText.From("Sub 1"))], "i1"),
                        new PluginUiStatusCard("n_status", LocalizedText.From("Status"), LocalizedText.From(getStatus()), PluginNotificationSeverity.Info)
                    ], IsCollapsible: true, IsExpanded: true)
                ]);
            }

            public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken)
            {
                if (action.NodeId == "n_btn")
                {
                    setStatus("clicked:" + action.ActionId);
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
                return ValueTask.CompletedTask;
            }
        }

        private sealed class SecondaryPanel : IPluginPanelDefinition
        {
            public string PanelId => "panel.secondary";
            public LocalizedText Title => LocalizedText.From("Secondary Panel");
            public LocalizedText? Description => null;
            public int PreferredOrder => 2;
            public bool CanPopOut => true;
            public event EventHandler? StateChanged { add { } remove { } }
            public PluginUiNode BuildContent(PluginPanelContext context) => new PluginUiText("sec_txt", LocalizedText.From("Second panel body"));
            public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        }
    }

    private sealed class M4Importer : IPluginAssetImporter
    {
        public string ImporterId => "m4.importer";
        public LocalizedText DisplayName => LocalizedText.From("M4 Import");
        public IReadOnlyList<string> FileExtensions => [".m4in"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Motion;
        public IReadOnlyList<StyleParameterDescriptor> Options => [new("scale", LocalizedText.From("Scale"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.1, MaxNumber: 10.0, Step: 0.1)];
        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedMotionAsset("imported", [], []));
    }

    private sealed class M4Exporter : IPluginAssetExporter
    {
        public string ExporterId => "m4.exporter";
        public LocalizedText DisplayName => LocalizedText.From("M4 Export");
        public IReadOnlyList<string> FileExtensions => [".m4out"];
        public IReadOnlyList<StyleParameterDescriptor> Options => [];
        public Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class M4FrameProcessor(string id, string name, int order) : IPluginExportFrameProcessor
    {
        public string ProcessorId => id;
        public LocalizedText DisplayName => LocalizedText.From(name);
        public int Order => order;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [new("gain", LocalizedText.From("Gain"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.1)];
        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class M4SinkProvider : IPluginExportSinkProvider
    {
        public ExportSinkMetadata Metadata { get; } = new("m4.sink.vid", LocalizedText.From("M4 Custom Sink"), ".m4vid", SupportsAudio: true,
            Options: [new("crf", LocalizedText.From("CRF"), StyleParameterKind.Int, DefaultNumber: 18, MinNumber: 0, MaxNumber: 51, Step: 1)]);
        public IPluginExportSink CreateSink(ExportSinkCreateContext context) => throw new NotSupportedException();
    }

    private sealed class M4StyleProvider : IRenderingStyleProvider
    {
        public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [new M4ToonStyle()];

        private sealed class M4ToonStyle : PanelStyle
        {
            private static readonly StyleStylizedShadingParameters ValidShading = new(
                ShadowStrength: 0.5f,
                ShadowValue: 0.85f,
                ShadowHue: 0f,
                ShadowTint: new Vector3(0.95f, 0.9f, 0.95f),
                FaceFlatten: 0.35f,
                WarmColor: new Vector3(1f, 0.96f, 0.9f),
                WarmStrength: 0.1f,
                RimEdge: 0.5f,
                RimStrength: 0f,
                Saturation: 1f,
                Contrast: 0f,
                Brightness: 1f);

            public override string StyleId => "m4.toon";
            public override LocalizedText DisplayName => LocalizedText.From("M4 Toon");
            public override LocalizedText? Description => LocalizedText.From("M4 test toon style");
            public override string? Author => "MDA Test";
            public override Version Version => new(1, 0, 0);
            public override StyleStylizedShadingParameters DefaultStylizedShading => ValidShading;
            public override IReadOnlyList<StyleParameterDescriptor> StyleParameters =>
            [
                new("rimStrength", LocalizedText.From("Rim Strength"), StyleParameterKind.Float, DefaultNumber: 0.35, MinNumber: 0.0, MaxNumber: 2.0, Step: 0.05)
            ];
        }
    }

    private sealed class M4PostProcessProvider : IPostProcessEffectProvider
    {
        public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() =>
        [
            new SimpleEffect("fx.alpha", PostProcessHookPoint.BeforeBloom, LocalizedText.From("Alpha FX"),
                [new StyleParameterDescriptor("intensity", LocalizedText.From("Intensity"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 3.0, Step: 0.05)]),
            new SimpleEffect("fx.beta", PostProcessHookPoint.FinalOutput, LocalizedText.From("Beta FX"), [])
        ];

        private sealed class SimpleEffect(
            string effectId,
            PostProcessHookPoint hook,
            LocalizedText displayName,
            IReadOnlyList<StyleParameterDescriptor> parameters) : IPostProcessEffectDefinition
        {
            public string EffectId => effectId;
            public LocalizedText DisplayName => displayName;
            public LocalizedText? Description => null;
            public string? Author => "MDA Test";
            public Version Version => new(1, 0, 0);
            public PostProcessHookPoint HookPoint => hook;
            public bool NeedsSceneDepth => false;
            public IReadOnlyList<StyleParameterDescriptor> Parameters => parameters;
            public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                [new PostProcessSubPassDefinition("p0", "Texture2D<float4> SourceTex : register(t0, space2); SamplerState LinearSamp : register(s0, space2); float4 PSMain(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return SourceTex.Sample(LinearSamp, uv); }")];
            public PostProcessRenderData BuildRenderData(PostProcessBuildContext context) =>
                new([new PostProcessSubPassDrawData("p0")]);
        }
    }

    private sealed class M4SkyProvider : ISkyEnvironmentProvider
    {
        public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => [new StudioSky()];

        private sealed class StudioSky : ISkyEnvironmentDefinition
        {
            public string EnvironmentId => "sky.studio";
            public LocalizedText DisplayName => LocalizedText.From("Studio Sky");
            public LocalizedText? Description => null;
            public string? Author => "MDA Test";
            public Version Version => new(1, 0, 0);
            public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
            public IReadOnlyList<StyleParameterDescriptor> Parameters =>
                [new("exposure", LocalizedText.From("Exposure"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.1, MaxNumber: 5.0, Step: 0.1)];
            public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context) =>
                new(SkyEnvironmentSourceKind.Procedural, ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.2, 0.4, 0.8); }", Intensity: 1.0f);
        }
    }
}
