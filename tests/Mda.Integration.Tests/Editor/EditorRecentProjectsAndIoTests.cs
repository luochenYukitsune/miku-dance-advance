// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorRecentProjectsAndIoTests : IAsyncDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mda-recent-io-" + Guid.NewGuid().ToString("N"));
    private readonly HeadlessUnitTestSession _session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void RecentProjectsStoreEnforcesLruDeduplicationLimitAndDirectoryMemoryRoundTrip()
    {
        Directory.CreateDirectory(_directory);
        string storePath = Path.Combine(_directory, "editor-recent.json");
        var store = new EditorRecentProjectsStore(storePath, persistToDisk: true, maxRecentProjects: 3);

        string p1 = Path.Combine(_directory, "alpha.pma");
        string p2 = Path.Combine(_directory, "beta.pma");
        string p3 = Path.Combine(_directory, "gamma.pma");
        string p4 = Path.Combine(_directory, "delta.pma");
        string openDir = Path.Combine(_directory, "open-assets");
        string exportDir = Path.Combine(_directory, "export-out");
        string relinkDir = Path.Combine(_directory, "relink-models");

        store.RecordProject(p1);
        store.RecordProject(p2);
        store.RecordProject(p3);
        // Re-recording alpha (with different casing) promotes it to index 0 without duplicating.
        store.RecordProject(p1.ToUpperInvariant());
        Assert.Equal([p1, p3, p2], store.Current.RecentProjects, StringComparer.OrdinalIgnoreCase);

        // Recording a 4th item evicts the oldest (beta).
        store.RecordProject(p4);
        Assert.Equal([p4, p1, p3], store.Current.RecentProjects, StringComparer.OrdinalIgnoreCase);

        store.RecordOpenDirectory(Path.Combine(openDir, "miku.pmx"));
        store.RecordExportDirectory(Path.Combine(exportDir, "dance.vmd"));
        store.RecordRelinkDirectory(Path.Combine(relinkDir, "stage.pmx"));

        // Fresh store instance reloads persisted JSON cleanly.
        var reloaded = new EditorRecentProjectsStore(storePath, persistToDisk: true, maxRecentProjects: 3);
        var snapshot = reloaded.Load(out bool recovered);
        Assert.False(recovered);
        Assert.Equal([p4, p1, p3], snapshot.RecentProjects, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(_directory, snapshot.LastProjectDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(openDir, snapshot.LastOpenDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(exportDir, snapshot.LastExportDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(relinkDir, snapshot.LastRelinkDirectory, StringComparer.OrdinalIgnoreCase);

        // Removing one project updates the list; clearing preserves directory memory.
        reloaded.RemoveProject(p1);
        Assert.Equal([p4, p3], reloaded.Load().RecentProjects, StringComparer.OrdinalIgnoreCase);
        reloaded.ClearRecentProjects();
        var afterClear = reloaded.Load();
        Assert.Empty(afterClear.RecentProjects);
        Assert.Equal(exportDir, afterClear.LastExportDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(relinkDir, afterClear.LastRelinkDirectory, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{not-valid-json")]
    [InlineData("")]
    [InlineData("{\"schemaVersion\": 99, \"recentProjects\": []}")]
    [InlineData("null")]
    public void RecentProjectsStoreFallsBackSafelyOnCorruptOrUnsupportedFilesWithoutOverwritingOnRead(string corruptContent)
    {
        Directory.CreateDirectory(_directory);
        string storePath = Path.Combine(_directory, "corrupt-recent.json");
        File.WriteAllText(storePath, corruptContent);

        var store = new EditorRecentProjectsStore(storePath, persistToDisk: true);
        var snapshot = store.Load(out bool recovered);

        Assert.True(recovered);
        Assert.Empty(snapshot.RecentProjects);
        Assert.Null(snapshot.LastProjectDirectory);
        Assert.Null(snapshot.LastOpenDirectory);
        Assert.Null(snapshot.LastExportDirectory);
        Assert.Null(snapshot.LastRelinkDirectory);
        // Read-only load leaves the corrupt file untouched for inspection.
        Assert.Equal(corruptContent, File.ReadAllText(storePath));

        // Subsequent explicit write heals the store cleanly.
        string validProject = Path.Combine(_directory, "healed.pma");
        store.RecordProject(validProject);
        var healed = new EditorRecentProjectsStore(storePath, persistToDisk: true).Load(out bool recoveredAfterHeal);
        Assert.False(recoveredAfterHeal);
        Assert.Equal([validProject], healed.RecentProjects, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecentProjectsStoreSanitizesMixedEntriesAndIgnoresDiskWhenNonPersisted()
    {
        Directory.CreateDirectory(_directory);
        string storePath = Path.Combine(_directory, "mixed-recent.json");
        string good = Path.Combine(_directory, "good.pma");
        string json = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            recentProjects = new[] { "", "relative/path.pma", good, good.ToUpperInvariant(), "bad\0name.pma" },
            lastProjectDirectory = "relative/dir",
            lastExportDirectory = _directory
        });
        File.WriteAllText(storePath, json);

        var store = new EditorRecentProjectsStore(storePath, persistToDisk: true);
        var loaded = store.Load(out bool recovered);
        Assert.False(recovered);
        Assert.Equal([good], loaded.RecentProjects, StringComparer.OrdinalIgnoreCase);
        Assert.Null(loaded.LastProjectDirectory);
        Assert.Equal(_directory, loaded.LastExportDirectory, StringComparer.OrdinalIgnoreCase);

        string nonPersistedPath = Path.Combine(_directory, "must-not-exist.json");
        var memoryOnly = new EditorRecentProjectsStore(nonPersistedPath, persistToDisk: false);
        memoryOnly.RecordProject(good);
        Assert.Equal([good], memoryOnly.Load().RecentProjects, StringComparer.OrdinalIgnoreCase);
        Assert.False(File.Exists(nonPersistedPath));
    }

    [Theory]
    [InlineData("Miku: Ver/2*?", "motion", "Miku_ Ver_2__")]
    [InlineData("  bad<name>|test\"1\\2  ...", "motion", "bad_name__test_1_2")]
    [InlineData("   ***///:::...   ", "motion", "motion")]
    [InlineData("", "pose", "pose")]
    [InlineData(null, "pose", "pose")]
    [InlineData("CON", "motion", "_CON")]
    [InlineData("nul.vmd", "motion", "_nul.vmd")]
    [InlineData("LPT1", "pose", "_LPT1")]
    public void SanitizeFileNameReplacesIllegalCharsGuardsReservedNamesAndFallsBackSafely(
        string? rawName, string fallback, string expected)
    {
        string actual = EditorFilePickerHelpers.SanitizeFileName(rawName, fallback);
        Assert.Equal(expected, actual);
        Assert.DoesNotContain(actual, ch => ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' || char.IsControl(ch));
    }

    [Fact]
    public void BuildSuggestedProjectFileNameUsesActiveOrUpgradeSourceAndNeverHardcodesUntitledOrProjectPmm()
    {
        string activePma = Path.Combine(_directory, "StageShow.pma");
        string legacyPma = Path.Combine(_directory, "OldShow.pma");
        string legacyPmm = Path.Combine(_directory, "ClassicDance.pmm");

        Assert.Equal("StageShow.pma",
            EditorFilePickerHelpers.BuildSuggestedProjectFileName(activePma, null, ".pma", "未命名工程.pma", isUpgradeCopy: false));
        Assert.Equal("OldShow-upgraded.pma",
            EditorFilePickerHelpers.BuildSuggestedProjectFileName(null, legacyPma, ".pma", "未命名工程.pma", isUpgradeCopy: true));
        Assert.Equal("ClassicDance.pma",
            EditorFilePickerHelpers.BuildSuggestedProjectFileName(null, legacyPmm, ".pma", "未命名工程.pma", isUpgradeCopy: true));
        Assert.Equal("未命名工程.pma",
            EditorFilePickerHelpers.BuildSuggestedProjectFileName(null, null, ".pma", "未命名工程.pma", isUpgradeCopy: false));
        Assert.Equal("StageShow.pmm",
            EditorFilePickerHelpers.BuildSuggestedProjectFileName(activePma, null, ".pmm", "未命名工程.pma"));
        Assert.Equal("未命名工程.pmm",
            EditorFilePickerHelpers.BuildSuggestedProjectFileName(null, null, ".pmm", "未命名工程.pma"));
        Assert.Equal("Miku_Dance.vmd",
            EditorFilePickerHelpers.BuildSuggestedFileName("Miku/Dance", "vmd", "motion"));
        Assert.Equal("pose.vpd",
            EditorFilePickerHelpers.BuildSuggestedFileName("???", ".vpd", "pose"));
    }

    [Fact]
    public void ResolveStartDirectoryAndPmmRelinkStartDirectorySelectFirstExistingCandidateInPriorityOrder()
    {
        Directory.CreateDirectory(_directory);
        string missingDir = Path.Combine(_directory, "does-not-exist");
        string relinkDir = Path.Combine(_directory, "relink-dir");
        string openDir = Path.Combine(_directory, "open-dir");
        string pmmDir = Path.Combine(_directory, "pmm-project");
        string modelDir = Path.Combine(_directory, "pmm-models");
        Directory.CreateDirectory(relinkDir);
        Directory.CreateDirectory(openDir);
        var (pmmPath, modelPath) = CreateDiskPmmWithModel(pmmDir, modelDir, "stage.pmm", "actor.pmx");
        var plan = EditorProjectInterchange.PreparePmm(pmmPath, token: Token);

        Assert.Equal(relinkDir, EditorFilePickerHelpers.ResolveStartDirectory(null, "relative\\dir", missingDir, relinkDir, openDir),
            StringComparer.OrdinalIgnoreCase);
        Assert.Null(EditorFilePickerHelpers.ResolveStartDirectory(null, "", missingDir, "relative"));

        // Model #0 is resolved on disk -> prioritizes its resolved directory.
        Assert.Equal(Path.GetDirectoryName(modelPath)!,
            EditorFilePickerHelpers.ResolvePmmRelinkStartDirectory(plan, 0, relinkDir, fallbackOpenDirectory: openDir),
            StringComparer.OrdinalIgnoreCase);
        // For an unresolved row (or row whose original folder is missing) -> falls back to lastRelinkDirectory, then PMM project dir.
        Assert.Equal(relinkDir,
            EditorFilePickerHelpers.ResolvePmmRelinkStartDirectory(plan, 999, relinkDir, fallbackOpenDirectory: openDir),
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(pmmDir,
            EditorFilePickerHelpers.ResolvePmmRelinkStartDirectory(plan, 999, missingDir, fallbackOpenDirectory: openDir),
            StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PmmImportWindowResolvesDefaultRelinkStartDirectoryFromStoreAndPlan()
        => await _session.Dispatch(() =>
        {
            Directory.CreateDirectory(_directory);
            string relinkDir = Path.Combine(_directory, "relink-store-dir");
            string pmmDir = Path.Combine(_directory, "pmm-window-project");
            string modelDir = Path.Combine(_directory, "pmm-window-models");
            Directory.CreateDirectory(relinkDir);
            var store = new EditorRecentProjectsStore(Path.Combine(_directory, "recent.json"), persistToDisk: true);
            store.RecordRelinkDirectory(Path.Combine(relinkDir, "picked.pmx"));
            var (pmmPath, modelPath) = CreateDiskPmmWithModel(pmmDir, modelDir, "scene.pmm", "hero.pmx");
            var plan = EditorProjectInterchange.PreparePmm(pmmPath, token: Token);

            var dialog = new EditorPmmImportWindow(plan, options: null, classic: false, recentStore: store);
            dialog.Show();
            try
            {
                Assert.Equal(Path.GetDirectoryName(modelPath)!, dialog.ResolveRelinkStartDirectory(0), StringComparer.OrdinalIgnoreCase);
                Assert.Equal(relinkDir, dialog.ResolveRelinkStartDirectory(999), StringComparer.OrdinalIgnoreCase);
                return true;
            }
            finally
            {
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token).WaitAsync(Timeout, Token);

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    [InlineData("ja")]
    public async Task RecentProjectsMenuRendersLocalizedEmptyPopulatedMissingPromptAndClearFlows(string language)
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string previousLanguage = EditorLocalization.CurrentLanguage;
            string storePath = Path.Combine(_directory, $"recent-{language}.json");
            var store = new EditorRecentProjectsStore(storePath, persistToDisk: true);
            var (window, shell) = CreateEditor(language);
            using (shell)
            try
            {
                window.SetRecentProjectsStore(store);
                var menu = window.FindControl<MenuItem>("RecentProjectsMenuItem")!;
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));
                Assert.Equal(EditorLocalization.Text("Mda.Text.Ux.File.RecentProjects"), menu.Header);

                var emptyItem = Assert.Single(menu.Items.OfType<MenuItem>());
                Assert.Equal("RecentProjectsEmptyMenuItem", emptyItem.Name);
                Assert.False(emptyItem.IsEnabled);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Ux.File.RecentProjectsEmpty"), emptyItem.Header);

                string projectA = CreatePackage(Path.Combine(_directory, "dirA"), "miku_scene_01.pma");
                string projectB = CreatePackage(Path.Combine(_directory, "dirB"), "miku_scene_01.pma");
                string missingProject = Path.Combine(_directory, "deleted_project.pma");

                store.RecordProject(projectA);
                store.RecordProject(projectB);
                store.RecordProject(missingProject);
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));

                var projectItems = menu.Items.OfType<MenuItem>().Where(item => item.Tag is string).ToArray();
                Assert.Equal(3, projectItems.Length);
                Assert.Equal(missingProject, (string)projectItems[0].Tag!, ignoreCase: true);
                Assert.Equal(projectB, (string)projectItems[1].Tag!, ignoreCase: true);
                Assert.Equal(projectA, (string)projectItems[2].Tag!, ignoreCase: true);
                // Duplicate filenames are disambiguated by parent folder, and underscores stay intact inside TextBlock.
                var dupHeader = Assert.IsType<TextBlock>(projectItems[1].Header);
                Assert.Contains("miku_scene_01.pma", dupHeader.Text);
                Assert.Contains("dirB", dupHeader.Text);
                Assert.Equal(projectB, ToolTip.GetTip(projectItems[1]));

                // Opening a missing recent project shows a friendly prompt and removes it on confirmation.
                Task<bool> openMissingTask = window.OpenRecentProjectAsync(missingProject);
                var dialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Ux.File.RecentProjectMissingTitle"), dialog.Title);
                Assert.Equal(EditorLocalization.Format("Mda.Text.Ux.File.RecentProjectMissingStatus", Path.GetFileName(missingProject)),
                    shell.OperationStatus);
                ClickConfirm(dialog);
                Assert.False(await openMissingTask.WaitAsync(Timeout, Token));
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain(missingProject, store.Load().RecentProjects, StringComparer.OrdinalIgnoreCase);

                // Opening a valid recent project opens it, updates observable UI/scene state, and moves it to the top of LRU.
                Assert.True(await window.OpenRecentProjectAsync(projectA).WaitAsync(Timeout, Token));
                Assert.Equal(Path.GetFullPath(projectA), shell.Workspace.ProjectPath, StringComparer.OrdinalIgnoreCase);
                Assert.False(shell.Workspace.IsDirty);
                Assert.Equal(Path.GetFileName(projectA), shell.ProjectTitle);
                Assert.Single(shell.Browser.Models);
                Assert.Equal(5u, Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes).Frame);
                Assert.Equal(projectA, store.Load().RecentProjects[0], StringComparer.OrdinalIgnoreCase);
                var refreshedItems = menu.Items.OfType<MenuItem>().Where(item => item.Tag is string).ToArray();
                Assert.Equal(projectA, (string)refreshedItems[0].Tag!, ignoreCase: true);

                // Clear item empties the menu and sets localized confirmation status.
                var clearItem = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Name == "ClearRecentProjectsMenuItem");
                clearItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(store.Load().RecentProjects);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Ux.File.RecentProjectsCleared"), shell.OperationStatus);
                Assert.Equal("RecentProjectsEmptyMenuItem", Assert.Single(menu.Items.OfType<MenuItem>()).Name);
                return true;
            }
            finally
            {
                CloseEditor(window);
                EditorLocalization.SetLanguage(previousLanguage);
            }
        }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

    [Fact]
    public async Task SaveAsAndUpgradeCopySuggestProjectNamesStartDirectoriesAndRepickOccupiedUpgradeDestinations()
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string storePath = Path.Combine(_directory, "save-recent.json");
            var store = new EditorRecentProjectsStore(storePath, persistToDisk: true);
            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                window.SetRecentProjectsStore(store);

                // 1) SaveAs on an opened project suggests its current filename and parent folder.
                string projectDir = Path.Combine(_directory, "existing-project");
                string openedProject = CreatePackage(projectDir, "MyStageShow.pma");
                Assert.True(await window.OpenRecentProjectAsync(openedProject).WaitAsync(Timeout, Token));

                FilePickerSaveOptions? capturedSaveAs = null;
                string saveAsTarget = Path.Combine(projectDir, "MyStageShow-copy.pma");
                window.SaveFilePickerOverride = options =>
                {
                    capturedSaveAs = options;
                    return Task.FromResult<string?>(saveAsTarget);
                };
                await window.SaveProjectAsync(saveAs: true).WaitAsync(Timeout, Token);

                Assert.NotNull(capturedSaveAs);
                Assert.Equal("MyStageShow.pma", capturedSaveAs!.SuggestedFileName);
                Assert.True(capturedSaveAs.ShowOverwritePrompt);
                Assert.Equal(projectDir, capturedSaveAs.SuggestedStartLocation?.TryGetLocalPath(), StringComparer.OrdinalIgnoreCase);
                Assert.True(File.Exists(saveAsTarget));
                Assert.Equal("MyStageShow-copy.pma", shell.ProjectTitle);
                Assert.False(shell.Workspace.IsDirty);
                Assert.Equal(saveAsTarget, store.Load().RecentProjects[0], StringComparer.OrdinalIgnoreCase);
                using (var verifySaveAs = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(_directory, "verify-saveas-cache") })
                {
                    verifySaveAs.Open(saveAsTarget, Token);
                    Assert.Equal(5u, Assert.Single(Assert.Single(verifySaveAs.Motions).Motion.BoneKeyframes).Frame);
                }

                // 2) Upgrade copy on a legacy v9 project suggests <name>-upgraded.pma and re-picks when an existing file is chosen.
                string legacyDir = Path.Combine(_directory, "legacy-v9");
                string legacyPath = CreateLegacyV9Package(legacyDir, "LegacyDance.pma");
                Assert.True(await window.OpenRecentProjectAsync(legacyPath).WaitAsync(Timeout, Token));
                Assert.True(shell.Workspace.NeedsUpgradeCopy);

                string occupiedTarget = Path.Combine(legacyDir, "already-here.pma");
                File.WriteAllText(occupiedTarget, "occupied");
                string freshUpgradeTarget = Path.Combine(legacyDir, "LegacyDance-upgraded.pma");

                var capturedUpgradeCalls = new List<FilePickerSaveOptions>();
                window.SaveFilePickerOverride = options =>
                {
                    capturedUpgradeCalls.Add(options);
                    return Task.FromResult<string?>(capturedUpgradeCalls.Count == 1 ? occupiedTarget : freshUpgradeTarget);
                };

                Task upgradeSaveTask = window.SaveProjectAsync(saveAs: false);
                var repickDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"), repickDialog.Title);
                ClickConfirm(repickDialog);
                await upgradeSaveTask.WaitAsync(Timeout, Token);

                Assert.Equal(2, capturedUpgradeCalls.Count);
                Assert.Equal("LegacyDance-upgraded.pma", capturedUpgradeCalls[0].SuggestedFileName);
                Assert.False(capturedUpgradeCalls[0].ShowOverwritePrompt);
                Assert.Equal(legacyDir, capturedUpgradeCalls[0].SuggestedStartLocation?.TryGetLocalPath(), StringComparer.OrdinalIgnoreCase);
                Assert.True(File.Exists(freshUpgradeTarget));
                Assert.Equal("occupied", File.ReadAllText(occupiedTarget));
                Assert.False(shell.Workspace.NeedsUpgradeCopy);
                Assert.Equal(freshUpgradeTarget, shell.Workspace.ProjectPath, StringComparer.OrdinalIgnoreCase);
                Assert.Equal("LegacyDance-upgraded.pma", shell.ProjectTitle);
                Assert.Equal(freshUpgradeTarget, store.Load().RecentProjects[0], StringComparer.OrdinalIgnoreCase);
                using (var verifyUpgrade = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(_directory, "verify-upgrade-cache") })
                {
                    verifyUpgrade.Open(freshUpgradeTarget, Token);
                    Assert.False(verifyUpgrade.NeedsUpgradeCopy);
                    Assert.Single(verifyUpgrade.Motions);
                }
                return true;
            }
            finally
            {
                CloseEditor(window);
            }
        }, Token).WaitAsync(TimeSpan.FromSeconds(35), Token);

    [Fact]
    public async Task InterchangeOperationsSanitizeFileNamesRememberDirectoriesAndReportConcreteFileNameCompletionStatuses()
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string storePath = Path.Combine(_directory, "interchange-recent.json");
            var store = new EditorRecentProjectsStore(storePath, persistToDisk: true);
            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                window.SetRecentProjectsStore(store);
                string projectDir = Path.Combine(_directory, "show-project");
                string projectPath = Path.Combine(projectDir, "ConcertLive.pma");
                PopulateWorkspaceWithIllegalModelNameAndCamera(shell, projectDir, "Miku: Ver/2*?");
                window.SaveFilePickerOverride = _ => Task.FromResult<string?>(projectPath);
                await window.SaveProjectAsync(saveAs: true).WaitAsync(Timeout, Token);
                Assert.Equal(projectPath, shell.Workspace.ProjectPath, StringComparer.OrdinalIgnoreCase);
                shell.Browser.SelectedModel = Assert.Single(shell.Browser.Models);

                string exportDir = Path.Combine(_directory, "exported-files");
                Directory.CreateDirectory(exportDir);
                string poseDir = Path.Combine(_directory, "poses");
                Directory.CreateDirectory(poseDir);
                string genericFallback = EditorLocalization.Text("操作已完成。");

                // 1) ExportPose: sanitizes illegal model name chars, remembers export directory, reports concrete filename.
                FilePickerSaveOptions? poseExportOptions = null;
                string exportedPosePath = Path.Combine(exportDir, "miku-exported.vpd");
                window.SaveFilePickerOverride = options =>
                {
                    poseExportOptions = options;
                    return Task.FromResult<string?>(exportedPosePath);
                };
                Assert.True(await window.ExportPoseAsync().WaitAsync(Timeout, Token));
                Assert.NotNull(poseExportOptions);
                Assert.Equal("Miku_ Ver_2__.vpd", poseExportOptions!.SuggestedFileName);
                Assert.Equal(projectDir, poseExportOptions.SuggestedStartLocation?.TryGetLocalPath(), StringComparer.OrdinalIgnoreCase);
                Assert.True(File.Exists(exportedPosePath));
                using (var vpdStream = File.OpenRead(exportedPosePath))
                {
                    var parsedVpd = VpdReader.Read(vpdStream);
                    Assert.NotEmpty(parsedVpd.Bones);
                }
                Assert.Equal(EditorLocalization.Format("Mda.Text.Ux.Io.PoseExported", "miku-exported.vpd"), shell.OperationStatus);
                Assert.NotEqual(genericFallback, shell.OperationStatus);
                Assert.Equal(exportDir, store.Load().LastExportDirectory, StringComparer.OrdinalIgnoreCase);

                // 2) ExportMotion: sanitizes illegal model name chars, starts in remembered exportDir, reports concrete filename.
                FilePickerSaveOptions? motionExportOptions = null;
                string exportedMotionPath = Path.Combine(exportDir, "miku-dance.vmd");
                window.SaveFilePickerOverride = options =>
                {
                    motionExportOptions = options;
                    return Task.FromResult<string?>(exportedMotionPath);
                };
                Assert.True(await window.ExportMotionAsync().WaitAsync(Timeout, Token));
                Assert.NotNull(motionExportOptions);
                Assert.Equal("Miku_ Ver_2__.vmd", motionExportOptions!.SuggestedFileName);
                Assert.Equal(exportDir, motionExportOptions.SuggestedStartLocation?.TryGetLocalPath(), StringComparer.OrdinalIgnoreCase);
                Assert.True(File.Exists(exportedMotionPath));
                using (var motionStream = File.OpenRead(exportedMotionPath))
                {
                    var parsedMotion = VmdReader.Read(motionStream);
                    Assert.Single(parsedMotion.BoneKeyframes);
                }
                Assert.Equal(EditorLocalization.Format("Mda.Text.Ux.Io.MotionExported", "miku-dance.vmd"), shell.OperationStatus);
                Assert.NotEqual(genericFallback, shell.OperationStatus);

                // 3) ExportSceneMotion: starts in remembered exportDir, reports concrete filename.
                FilePickerSaveOptions? sceneExportOptions = null;
                string exportedScenePath = Path.Combine(exportDir, "stage-cam.vmd");
                window.SaveFilePickerOverride = options =>
                {
                    sceneExportOptions = options;
                    return Task.FromResult<string?>(exportedScenePath);
                };
                Assert.True(await window.ExportSceneMotionAsync().WaitAsync(Timeout, Token));
                Assert.NotNull(sceneExportOptions);
                Assert.Equal("camera.vmd", sceneExportOptions!.SuggestedFileName);
                Assert.Equal(exportDir, sceneExportOptions.SuggestedStartLocation?.TryGetLocalPath(), StringComparer.OrdinalIgnoreCase);
                Assert.True(File.Exists(exportedScenePath));
                using (var sceneStream = File.OpenRead(exportedScenePath))
                {
                    var parsedScene = VmdReader.Read(sceneStream);
                    Assert.Single(parsedScene.CameraKeyframes);
                }
                Assert.Equal(EditorLocalization.Format("Mda.Text.Ux.Io.SceneMotionExported", "stage-cam.vmd"), shell.OperationStatus);
                Assert.NotEqual(genericFallback, shell.OperationStatus);

                // 4) SavePmm: suggests project stem (ConcertLive.pmm, NOT hardcoded project.pmm), reports concrete filename.
                FilePickerSaveOptions? savePmmOptions = null;
                string savedPmmPath = Path.Combine(exportDir, "ConcertLive.pmm");
                window.SaveFilePickerOverride = options =>
                {
                    savePmmOptions = options;
                    return Task.FromResult<string?>(savedPmmPath);
                };
                Assert.True(await window.SavePmmAsync().WaitAsync(Timeout, Token));
                Assert.NotNull(savePmmOptions);
                Assert.Equal("ConcertLive.pmm", savePmmOptions!.SuggestedFileName);
                Assert.True(File.Exists(savedPmmPath));
                using (var pmmStream = File.OpenRead(savedPmmPath))
                {
                    var parsedPmm = PmmReader.Read(pmmStream);
                    Assert.Single(parsedPmm.Models);
                }
                Assert.Equal(EditorLocalization.Format("Mda.Text.Ux.Io.PmmSaved", "ConcertLive.pmm"), shell.OperationStatus);
                Assert.NotEqual(genericFallback, shell.OperationStatus);

                // 5) ImportPose: imports the exported VPD at a fresh frame, remembers openDir, reports concrete filename.
                string importPosePath = Path.Combine(poseDir, "stage-pose.vpd");
                File.Copy(exportedPosePath, importPosePath, overwrite: true);
                shell.CurrentFrame = 12;
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { importPosePath });
                Assert.True(await window.ImportPoseAsync(null).WaitAsync(Timeout, Token));
                Assert.Contains(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes, key => key.Frame == 12u);
                Assert.Equal(EditorLocalization.Format("Mda.Text.Ux.Io.PoseImported", "stage-pose.vpd"), shell.OperationStatus);
                Assert.NotEqual(genericFallback, shell.OperationStatus);
                Assert.Equal(poseDir, store.Load().LastOpenDirectory, StringComparer.OrdinalIgnoreCase);
                return true;
            }
            finally
            {
                CloseEditor(window);
            }
        }, Token).WaitAsync(TimeSpan.FromSeconds(35), Token);

    [Fact]
    public async Task ReopeningCurrentProjectAfterSavingUsesTheNewSnapshotAndCancelKeepsTheOldSession()
        => await _session.Dispatch(async () =>
        {
            string path = CreatePackage(Path.Combine(_directory, "reopen"), "original.pma");
            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                window.SetRecentProjectsStore(new EditorRecentProjectsStore(
                    Path.Combine(_directory, "reopen-recent.json"), persistToDisk: true));
                Assert.True(await window.OpenRecentProjectAsync(path).WaitAsync(Timeout, Token));
                var previous = shell.Workspace.Session;
                var actor = Assert.Single(shell.Workspace.Motions);
                shell.Workspace.CommitMotion(actor.ObjectId, new()
                {
                    ModelName = "actor",
                    BoneKeyframes = [new() { BoneName = "root", Frame = 17 }]
                });
                Task<bool> cancelled = window.OpenRecentProjectAsync(path);
                ClickCloseOrCancel(await WaitForDialogAsync(window));
                Assert.False(await cancelled.WaitAsync(Timeout, Token));
                Assert.Same(previous, shell.Workspace.Session);
                Assert.True(shell.Workspace.IsDirty);

                Task<bool> reopen = window.OpenRecentProjectAsync(path);
                ClickConfirm(await WaitForDialogAsync(window));
                Assert.True(await reopen.WaitAsync(Timeout, Token));
                Assert.NotSame(previous, shell.Workspace.Session);
                Assert.False(shell.Workspace.IsDirty);
                Assert.Equal(17u, Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes).Frame);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(40), Token);

    [Fact]
    public async Task OpeningIncompatibleOrCorruptRecentProjectRejectsBeforePromptingToDiscardDraftsAndPreservesCurrentSession()
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string classicPackage = CreateMinimalNativePackage(Path.Combine(_directory, "compat"), "classic-only.pmc", PmcProjectStore.Format);
            string modernPackage = CreatePackage(Path.Combine(_directory, "modern-target"), "modern-only.pma");
            string corruptPackage = Path.Combine(_directory, "corrupt.pma");
            File.WriteAllText(corruptPackage, "not-a-valid-zip-pma");
            string missingPackage = Path.Combine(_directory, "missing-recent.pma");

            // 1) Modern mode with unsaved project + unregistered bone/camera/light/self-shadow drafts.
            var store = new EditorRecentProjectsStore(Path.Combine(_directory, "recent-guard-modern.json"), persistToDisk: true);
            store.RecordProject(classicPackage);
            store.RecordProject(corruptPackage);
            store.RecordProject(missingPackage);

            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                window.SetRecentProjectsStore(store);
                PopulateWorkspaceWithIllegalModelNameAndCamera(shell, Path.Combine(_directory, "active-modern"), "ActiveActor");
                var actor = Assert.Single(shell.Workspace.Motions);
                shell.Browser.SelectedModel = Assert.Single(shell.Browser.Models);
                shell.Browser.SelectedBoneIndex = 0;
                shell.Animation.PositionX = 7.25m;
                shell.SceneInspector.CameraCenterX = 11.5m;
                shell.SceneInspector.LightColorR = 0.85m;
                shell.SceneInspector.SetSelfShadowDraft(new VmdSelfShadowPose(2, 0.042f));

                var beforeSession = shell.Workspace.Session;
                Guid beforeDocument = shell.Workspace.DocumentId;
                string beforeTitle = shell.ProjectTitle;

                void AssertModernSessionIntact()
                {
                    Assert.Same(beforeSession, shell.Workspace.Session);
                    Assert.Equal(beforeDocument, shell.Workspace.DocumentId);
                    Assert.Null(shell.Workspace.ProjectPath);
                    Assert.True(shell.Workspace.IsDirty);
                    Assert.Equal(beforeTitle, shell.ProjectTitle);
                    Assert.Equal(actor.ObjectId, Assert.Single(shell.Workspace.Motions).ObjectId);
                    Assert.True(shell.Animation.HasAnyDraft);
                    Assert.Equal(7.25m, shell.Animation.PositionX);
                    Assert.True(shell.SceneInspector.HasCameraDraft);
                    Assert.Equal(11.5m, shell.SceneInspector.CameraCenterX);
                    Assert.True(shell.SceneInspector.HasLightDraft);
                    Assert.Equal(0.85m, shell.SceneInspector.LightColorR);
                    Assert.True(shell.SceneInspector.HasSelfShadowDraft);
                    Assert.Equal(new VmdSelfShadowPose(2, 0.042f), shell.SceneInspector.SelfShadowPose);
                }

                // 1a) Classic .pmc opened from Recent Projects while in Modern mode must reject immediately with EngineMismatch,
                //     NEVER showing "未登记姿态" or "保存更改" prompts, and leaving all drafts intact.
                Task<bool> openClassicTask = window.OpenRecentProjectAsync(classicPackage);
                var mismatchDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), mismatchDialog.Title);
                Assert.Contains(mismatchDialog.GetVisualDescendants().OfType<TextBlock>(),
                    tb => tb.Text == EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"));
                ClickCloseOrCancel(mismatchDialog);
                Assert.False(await openClassicTask.WaitAsync(Timeout, Token));
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                Assert.Equal(EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"), shell.ActivityFailureSummary);
                Assert.Contains(EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"), shell.OperationStatus, StringComparison.Ordinal);
                AssertModernSessionIntact();
                Assert.Contains(classicPackage, store.Load().RecentProjects, StringComparer.OrdinalIgnoreCase);

                // 1b) Corrupt .pma opened from Recent Projects must reject before draft/unsaved prompts and keep all drafts intact.
                Task<bool> openCorruptTask = window.OpenRecentProjectAsync(corruptPackage);
                var corruptDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), corruptDialog.Title);
                ClickCloseOrCancel(corruptDialog);
                Assert.False(await openCorruptTask.WaitAsync(Timeout, Token));
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertModernSessionIntact();

                await AssertDigestFailureBeforeDiscardAsync(window, modernPackage);
                AssertModernSessionIntact();

                // 1c) Missing recent project shows missing-file prompt (not draft prompt) and preserves all drafts when canceled.
                Task<bool> openMissingTask = window.OpenRecentProjectAsync(missingPackage);
                var missingDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Ux.File.RecentProjectMissingTitle"), missingDialog.Title);
                ClickCloseOrCancel(missingDialog);
                Assert.False(await openMissingTask.WaitAsync(Timeout, Token));
                AssertModernSessionIntact();
            }
            finally
            {
                CloseEditor(window);
            }

            // 2) Reverse direction: Classic (.pmc) mode with unsaved project + drafts opening a Modern (.pma) recent project.
            string runtimeDir = Path.Combine(_directory, "classic-runtime");
            Directory.CreateDirectory(runtimeDir);
            string nativeDll = Path.Combine(runtimeDir, "Mda.D3D9.Compatibility.dll");
            string d3dxDll = Path.Combine(runtimeDir, "d3dx9_43.dll");
            string compilerDll = Path.Combine(runtimeDir, "d3dcompiler_43.dll");
            File.WriteAllBytes(nativeDll, [1]);
            File.WriteAllBytes(d3dxDll, [1]);
            File.WriteAllBytes(compilerDll, [1]);
            var classicEngine = new EditorCompatibilityRenderEngine(
                new EditorCompatibilityRuntimeSource(nativeDll, d3dxDll, compilerDll),
                Yukiori.ViewOutput.ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm);
            var classicShell = new EditorShellViewModel(new PmmCameraPose(new Vector3(0, 10, 0), Vector3.Zero, -45, 30, true), classicEngine);
            classicShell.Workspace.PackageCacheDirectory = Path.Combine(_directory, "classic-workspace-cache");
            var classicWindow = new EditorWindow(false, new EditorPreferences { Language = "zh-CN" }) { DataContext = classicShell };
            classicWindow.Show();
            classicWindow.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true;
            Dispatcher.UIThread.RunJobs();
            using (classicShell)
            try
            {
                var classicStore = new EditorRecentProjectsStore(Path.Combine(_directory, "recent-guard-classic.json"), persistToDisk: true);
                classicStore.RecordProject(modernPackage);
                classicWindow.SetRecentProjectsStore(classicStore);

                PopulateWorkspaceWithIllegalModelNameAndCamera(classicShell, Path.Combine(_directory, "active-classic"), "ClassicActor");
                classicShell.Browser.SelectedModel = Assert.Single(classicShell.Browser.Models);
                classicShell.Browser.SelectedBoneIndex = 0;
                classicShell.Animation.PositionX = -3.5m;
                classicShell.SceneInspector.CameraCenterX = 9m;

                Guid classicDoc = classicShell.Workspace.DocumentId;
                await AssertDigestFailureBeforeDiscardAsync(classicWindow, classicPackage);
                Assert.Equal(classicDoc, classicShell.Workspace.DocumentId);
                Assert.Equal(9m, classicShell.SceneInspector.CameraCenterX);
                Assert.True(classicShell.SceneInspector.HasCameraDraft);
                Task<bool> openModernTask = classicWindow.OpenRecentProjectAsync(modernPackage);
                var reverseDialog = await WaitForDialogAsync(classicWindow);
                Assert.Equal(EditorLocalization.Text("操作失败"), reverseDialog.Title);
                Assert.Contains(reverseDialog.GetVisualDescendants().OfType<TextBlock>(),
                    tb => tb.Text == EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"));
                ClickCloseOrCancel(reverseDialog);
                Assert.False(await openModernTask.WaitAsync(Timeout, Token));
                Assert.Equal(classicDoc, classicShell.Workspace.DocumentId);
                Assert.True(classicShell.Animation.HasAnyDraft);
                Assert.Equal(-3.5m, classicShell.Animation.PositionX);
                Assert.True(classicShell.SceneInspector.HasCameraDraft);
                Assert.Equal(9m, classicShell.SceneInspector.CameraCenterX);
            }
            finally
            {
                CloseEditor(classicWindow);
            }

            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(40), Token);

    [Fact]
    public async Task FileMenuOpenCorruptPmmAndCancelledPickersPreserveCurrentDraftsWithoutPrompting()
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string classicPackage = CreateMinimalNativePackage(Path.Combine(_directory, "menu-compat"), "menu-classic.pmc", PmcProjectStore.Format);
            string corruptPmm = Path.Combine(_directory, "corrupt.pmm");
            File.WriteAllText(corruptPmm, "not-a-valid-pmm-header");
            string corruptVpd = Path.Combine(_directory, "corrupt.vpd");
            File.WriteAllText(corruptVpd, "not-a-valid-vpd");

            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                PopulateWorkspaceWithIllegalModelNameAndCamera(shell, Path.Combine(_directory, "menu-active"), "MenuActor");
                shell.Browser.SelectedModel = Assert.Single(shell.Browser.Models);
                shell.Browser.SelectedBoneIndex = 0;
                shell.Animation.PositionX = 5.5m;
                shell.SceneInspector.CameraCenterX = 14m;
                shell.SceneInspector.LightColorR = 0.75m;
                Guid docId = shell.Workspace.DocumentId;

                void AssertDraftsIntact()
                {
                    Assert.Equal(docId, shell.Workspace.DocumentId);
                    Assert.True(shell.Animation.HasAnyDraft);
                    Assert.Equal(5.5m, shell.Animation.PositionX);
                    Assert.True(shell.SceneInspector.HasCameraDraft);
                    Assert.Equal(14m, shell.SceneInspector.CameraCenterX);
                    Assert.True(shell.SceneInspector.HasLightDraft);
                    Assert.Equal(0.75m, shell.SceneInspector.LightColorR);
                    Assert.Empty(window.OwnedWindows);
                }

                // 1) File menu OpenProject cancelled at picker must never prompt to discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(Array.Empty<string>());
                await shell.OpenProjectRequested!().WaitAsync(Timeout, Token);
                AssertDraftsIntact();

                // 2) File menu OpenProject picking an incompatible .pmc must reject with EngineMismatch before draft prompt.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { classicPackage });
                Task openIncompatible = shell.OpenProjectRequested!();
                var mismatch = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), mismatch.Title);
                Assert.Contains(mismatch.GetVisualDescendants().OfType<TextBlock>(),
                    tb => tb.Text == EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"));
                ClickCloseOrCancel(mismatch);
                await openIncompatible.WaitAsync(Timeout, Token);
                AssertDraftsIntact();

                // 3) Opening a corrupt .pmm via Recent Projects must fail during PMM preflight before prompting to discard drafts.
                Task<bool> openCorruptPmm = window.OpenRecentProjectAsync(corruptPmm);
                var pmmError = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), pmmError.Title);
                ClickCloseOrCancel(pmmError);
                Assert.False(await openCorruptPmm.WaitAsync(Timeout, Token));
                AssertDraftsIntact();

                // 4) Cancelling ImportPose picker or picking a corrupt VPD must not discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(Array.Empty<string>());
                Assert.False(await window.ImportPoseAsync(null).WaitAsync(Timeout, Token));
                AssertDraftsIntact();

                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { corruptVpd });
                Task<bool> importCorruptVpd = window.ImportPoseAsync(null);
                var vpdError = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), vpdError.Title);
                ClickCloseOrCancel(vpdError);
                Assert.False(await importCorruptVpd.WaitAsync(Timeout, Token));
                AssertDraftsIntact();

                // 5) Cancelling ImportModel picker must not discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(Array.Empty<string>());
                await shell.ImportModelRequested!().WaitAsync(Timeout, Token);
                AssertDraftsIntact();
                return true;
            }
            finally
            {
                CloseEditor(window);
            }
        }, Token).WaitAsync(TimeSpan.FromSeconds(40), Token);

    [Fact]
    public async Task ImportingCorruptOrMissingModelPreservesCurrentDraftsAndGuardsConcurrentDocumentSwitch()
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string corruptPmx = Path.Combine(_directory, "corrupt-model.pmx");
            File.WriteAllText(corruptPmx, "not-a-valid-pmx-binary");
            string corruptPmd = Path.Combine(_directory, "corrupt-model.pmd");
            File.WriteAllText(corruptPmd, "not-a-valid-pmd-binary");
            string missingPmx = Path.Combine(_directory, "missing-model.pmx");
            string validPmx = Path.Combine(_directory, "valid-extra.pmx");
            File.WriteAllBytes(validPmx, PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model()));

            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                PopulateWorkspaceWithIllegalModelNameAndCamera(shell, Path.Combine(_directory, "active-import-model"), "ActiveModel");
                var initialActor = Assert.Single(shell.Workspace.Motions);
                shell.Browser.SelectedModel = Assert.Single(shell.Browser.Models);
                shell.Browser.SelectedBoneIndex = 0;
                shell.Animation.PositionX = 6.25m;
                shell.SceneInspector.CameraCenterX = 13.5m;
                shell.SceneInspector.LightColorR = 0.8m;
                shell.SceneInspector.SetSelfShadowDraft(new VmdSelfShadowPose(2, 0.038f));

                var beforeSession = shell.Workspace.Session;
                Guid beforeDocument = shell.Workspace.DocumentId;
                string beforeTitle = shell.ProjectTitle;

                void AssertSessionAndDraftsIntact()
                {
                    Assert.Same(beforeSession, shell.Workspace.Session);
                    Assert.Equal(beforeDocument, shell.Workspace.DocumentId);
                    Assert.Null(shell.Workspace.ProjectPath);
                    Assert.True(shell.Workspace.IsDirty);
                    Assert.Equal(beforeTitle, shell.ProjectTitle);
                    Assert.Equal(initialActor.ObjectId, Assert.Single(shell.Workspace.Motions).ObjectId);
                    Assert.True(shell.Animation.HasAnyDraft);
                    Assert.Equal(6.25m, shell.Animation.PositionX);
                    Assert.True(shell.SceneInspector.HasCameraDraft);
                    Assert.Equal(13.5m, shell.SceneInspector.CameraCenterX);
                    Assert.True(shell.SceneInspector.HasLightDraft);
                    Assert.Equal(0.8m, shell.SceneInspector.LightColorR);
                    Assert.True(shell.SceneInspector.HasSelfShadowDraft);
                    Assert.Equal(new VmdSelfShadowPose(2, 0.038f), shell.SceneInspector.SelfShadowPose);
                    Assert.Empty(window.OwnedWindows);
                }

                // 1) Corrupt .pmx via File Menu must fail directly with error dialog, never opening model-import or draft prompts.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { corruptPmx });
                Task importCorruptPmx = shell.ImportModelRequested!();
                var corruptPmxDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), corruptPmxDialog.Title);
                ClickCloseOrCancel(corruptPmxDialog);
                await importCorruptPmx.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSessionAndDraftsIntact();

                // 2) Corrupt .pmd via OS file association must fail directly and keep all drafts intact.
                var pmdRequest = EditorFileOpenRequest.Prepare([corruptPmd], new EditorPreferences { Language = "zh-CN" }, Token)!;
                Task<bool> importCorruptPmd = window.OpenAssociatedFileAsync(pmdRequest);
                var corruptPmdDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), corruptPmdDialog.Title);
                ClickCloseOrCancel(corruptPmdDialog);
                Assert.False(await importCorruptPmd.WaitAsync(Timeout, Token));
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSessionAndDraftsIntact();

                // 3) Missing .pmx via File Menu must fail directly and keep all drafts intact.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { missingPmx });
                Task importMissingPmx = shell.ImportModelRequested!();
                var missingPmxDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), missingPmxDialog.Title);
                ClickCloseOrCancel(missingPmxDialog);
                await importMissingPmx.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSessionAndDraftsIntact();

                // 4) Corrupt .pmx via drag-and-drop must fail directly and keep all drafts intact.
                Task<bool> dropCorruptPmx = window.ImportDroppedFilesAsync([corruptPmx]);
                var dropErrorDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), dropErrorDialog.Title);
                ClickCloseOrCancel(dropErrorDialog);
                Assert.False(await dropCorruptPmx.WaitAsync(Timeout, Token));
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSessionAndDraftsIntact();

                // 5) Valid .pmx where user cancels the model-import purpose dialog must mark cancelled and preserve all drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { validPmx });
                Task cancelChooseTask = shell.ImportModelRequested!();
                var chooseDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Context.Room.ImportTitle"), chooseDialog.Title);
                ClickCloseOrCancel(chooseDialog);
                await cancelChooseTask.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Cancelled, shell.ActivityState);
                AssertSessionAndDraftsIntact();

                // 6) Valid .pmx where user confirms import options but cancels the unregistered-pose draft prompt must mark cancelled and preserve all drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { validPmx });
                Task cancelDraftTask = shell.ImportModelRequested!();
                var chooseForDraft = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Context.Room.ImportTitle"), chooseForDraft.Title);
                Assert.Single(chooseForDraft.GetVisualDescendants().OfType<RadioButton>(), r => r.Name == "ModelImportPurpose0").IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                ClickConfirm(chooseForDraft);
                var draftPrompt = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("未登记姿态"), draftPrompt.Title);
                ClickCloseOrCancel(draftPrompt);
                await cancelDraftTask.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Cancelled, shell.ActivityState);
                AssertSessionAndDraftsIntact();

                // 7) Concurrent document switch while ChooseModelImportAsync is open must NOT prompt or add the model into the new document.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { validPmx });
                Task concurrentSwitchTask = shell.ImportModelRequested!();
                var chooseDuringSwitch = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Context.Room.ImportTitle"), chooseDuringSwitch.Title);
                shell.Workspace.New();
                Guid switchedDocument = shell.Workspace.DocumentId;
                Assert.NotEqual(beforeDocument, switchedDocument);
                Assert.Single(chooseDuringSwitch.GetVisualDescendants().OfType<RadioButton>(), r => r.Name == "ModelImportPurpose0").IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                ClickConfirm(chooseDuringSwitch);
                await concurrentSwitchTask.WaitAsync(Timeout, Token);
                Assert.Equal(switchedDocument, shell.Workspace.DocumentId);
                Assert.Empty(shell.Workspace.Motions);
                Assert.False(shell.Workspace.IsDirty);
                Assert.Empty(window.OwnedWindows);
                return true;
            }
            finally
            {
                CloseEditor(window);
            }
        }, Token).WaitAsync(TimeSpan.FromSeconds(45), Token);

    [Fact]
    public async Task SiblingModelReplacementMotionImportAndSpoofedPackagePreserveCurrentDraftsBeforeValidation()
        => await _session.Dispatch(async () =>
        {
            Directory.CreateDirectory(_directory);
            string corruptPmx = Path.Combine(_directory, "replace-corrupt.pmx");
            File.WriteAllText(corruptPmx, "corrupt-replacement-pmx");
            string missingPmx = Path.Combine(_directory, "replace-missing.pmx");
            string corruptVmd = Path.Combine(_directory, "import-corrupt.vmd");
            File.WriteAllText(corruptVmd, "corrupt-vmd-payload");
            string missingVmd = Path.Combine(_directory, "import-missing.vmd");
            string spoofedPma = CreateMinimalNativePackage(Path.Combine(_directory, "spoofed"), "disguised-classic.pma", PmcProjectStore.Format);

            var (window, shell) = CreateEditor("zh-CN");
            using (shell)
            try
            {
                var store = new EditorRecentProjectsStore(Path.Combine(_directory, "recent-sibling-guard.json"), persistToDisk: true);
                store.RecordProject(spoofedPma);
                window.SetRecentProjectsStore(store);

                PopulateWorkspaceWithIllegalModelNameAndCamera(shell, Path.Combine(_directory, "active-sibling"), "SiblingActor");
                var actor = Assert.Single(shell.Workspace.Motions);
                shell.Browser.SelectedModel = Assert.Single(shell.Browser.Models);
                shell.Browser.SelectedBoneIndex = 0;
                shell.Animation.PositionX = -4.75m;
                shell.SceneInspector.CameraCenterX = 8.25m;
                shell.SceneInspector.LightColorR = 0.65m;
                shell.SceneInspector.SetSelfShadowDraft(new VmdSelfShadowPose(1, 0.031f));

                var beforeSession = shell.Workspace.Session;
                Guid beforeDocument = shell.Workspace.DocumentId;

                void AssertSiblingDraftsIntact()
                {
                    Assert.Same(beforeSession, shell.Workspace.Session);
                    Assert.Equal(beforeDocument, shell.Workspace.DocumentId);
                    Assert.True(shell.Workspace.IsDirty);
                    Assert.Equal(actor.ObjectId, Assert.Single(shell.Workspace.Motions).ObjectId);
                    Assert.True(shell.Animation.HasAnyDraft);
                    Assert.Equal(-4.75m, shell.Animation.PositionX);
                    Assert.True(shell.SceneInspector.HasCameraDraft);
                    Assert.Equal(8.25m, shell.SceneInspector.CameraCenterX);
                    Assert.True(shell.SceneInspector.HasLightDraft);
                    Assert.Equal(0.65m, shell.SceneInspector.LightColorR);
                    Assert.True(shell.SceneInspector.HasSelfShadowDraft);
                    Assert.Equal(new VmdSelfShadowPose(1, 0.031f), shell.SceneInspector.SelfShadowPose);
                    Assert.Empty(window.OwnedWindows);
                }

                // 1) ReplaceSelectedModel cancelled at picker must never prompt to discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(Array.Empty<string>());
                await shell.ReplaceModelRequested!().WaitAsync(Timeout, Token);
                AssertSiblingDraftsIntact();

                // 2) ReplaceSelectedModel picking a corrupt .pmx must fail directly without prompting to discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { corruptPmx });
                Task replaceCorrupt = shell.ReplaceModelRequested!();
                var replaceCorruptDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), replaceCorruptDialog.Title);
                ClickCloseOrCancel(replaceCorruptDialog);
                await replaceCorrupt.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSiblingDraftsIntact();

                // 3) ReplaceSelectedModel picking a missing .pmx must fail directly without prompting to discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { missingPmx });
                Task replaceMissing = shell.ReplaceModelRequested!();
                var replaceMissingDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), replaceMissingDialog.Title);
                ClickCloseOrCancel(replaceMissingDialog);
                await replaceMissing.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSiblingDraftsIntact();

                // 4) ImportMotion picking a corrupt or missing .vmd must fail directly without prompting to discard drafts.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { corruptVmd });
                Task importCorruptVmd = shell.ImportMotionRequested!();
                var corruptVmdDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), corruptVmdDialog.Title);
                ClickCloseOrCancel(corruptVmdDialog);
                await importCorruptVmd.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSiblingDraftsIntact();

                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { missingVmd });
                Task importMissingVmd = shell.ImportMotionRequested!();
                var missingVmdDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), missingVmdDialog.Title);
                ClickCloseOrCancel(missingVmdDialog);
                await importMissingVmd.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSiblingDraftsIntact();

                // 5) Classic .pmc manifest disguised with .pma extension must be rejected by content inspection before any draft prompt.
                Task<bool> openSpoofedRecent = window.OpenRecentProjectAsync(spoofedPma);
                var spoofedRecentDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), spoofedRecentDialog.Title);
                Assert.Contains("Unsupported PMA format", shell.ActivityDetails, StringComparison.Ordinal);
                ClickCloseOrCancel(spoofedRecentDialog);
                Assert.False(await openSpoofedRecent.WaitAsync(Timeout, Token));
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSiblingDraftsIntact();

                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { spoofedPma });
                Task openSpoofedMenu = shell.OpenProjectRequested!();
                var spoofedMenuDialog = await WaitForDialogAsync(window);
                Assert.Equal(EditorLocalization.Text("操作失败"), spoofedMenuDialog.Title);
                Assert.Contains("Unsupported PMA format", shell.ActivityDetails, StringComparison.Ordinal);
                ClickCloseOrCancel(spoofedMenuDialog);
                await openSpoofedMenu.WaitAsync(Timeout, Token);
                Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                AssertSiblingDraftsIntact();
                return true;
            }
            finally
            {
                CloseEditor(window);
            }
        }, Token).WaitAsync(TimeSpan.FromSeconds(45), Token);

    private async Task AssertDigestFailureBeforeDiscardAsync(EditorWindow window, string package)
    {
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Update))
        {
            using var blob = zip.Entries.First(e => e.FullName.StartsWith("blobs/", StringComparison.Ordinal)).Open();
            int first = blob.ReadByte();
            Assert.NotEqual(-1, first);
            blob.Position = 0;
            blob.WriteByte((byte)(first ^ 1));
        }
        // Archive structure and lengths still pass routing. The full loader must run before draft prompts.
        Assert.NotEmpty(PmaProjectStore.InspectPackageFormat(package, cancellationToken: Token));
        var open = window.OpenRecentProjectAsync(package);
        var dialog = await WaitForDialogAsync(window);
        string? title = dialog.Title;
        ClickCloseOrCancel(dialog);
        Assert.False(await open.WaitAsync(Timeout, Token));
        Assert.Equal(EditorLocalization.Text("操作失败"), title);
    }

    private string CreateMinimalNativePackage(string targetDir, string fileName, string format)
    {
        Directory.CreateDirectory(targetDir);
        string path = Path.Combine(targetDir, fileName);
        byte[] project = System.Text.Encoding.UTF8.GetBytes("{}");
        string hash = Convert.ToHexStringLower(SHA256.HashData(project));
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var stream = zip.CreateEntry("manifest.json").Open())
            JsonSerializer.Serialize(stream, new
            {
                format,
                version = 1,
                minimumReaderVersion = 1,
                producer = "recent-io-test",
                projectId = Guid.NewGuid(),
                projectPath = "project.mmdscene",
                projectSchema = SceneAnimationProjectStore.Version,
                files = new[] { new { path = "project.mmdscene", length = project.Length, sha256 = hash } },
                models = Array.Empty<object>(),
                requiredExtensions = Array.Empty<string>(),
                optionalExtensions = new { }
            });
        using (var stream = zip.CreateEntry("blobs/" + hash).Open())
            stream.Write(project);
        return path;
    }

    private static void ClickCloseOrCancel(Window dialog)
    {
        var button = dialog.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsCancel)
            ?? Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.IsDefault);
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private (EditorWindow Window, EditorShellViewModel Shell) CreateEditor(string language)
    {
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(_directory, "workspace-cache");
        var window = new EditorWindow(false, new EditorPreferences { Language = language })
        {
            DataContext = shell
        };
        window.Show();
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true;
        Dispatcher.UIThread.RunJobs();
        return (window, shell);
    }

    private string CreatePackage(string targetDir, string fileName)
    {
        Directory.CreateDirectory(targetDir);
        using var workspace = new EditorProjectWorkspace
        {
            PackageCacheDirectory = Path.Combine(_directory, "package-cache")
        };
        string modelPath = Path.Combine(targetDir, "model.pmx");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model()));
        var model = EditorRecoveryPmaIntegrationTests.Model();
        Guid id = workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Prop);
        workspace.CommitMotion(id, new()
        {
            ModelName = "actor",
            BoneKeyframes = [new() { BoneName = "root", Frame = 5 }]
        });
        string packagePath = Path.Combine(targetDir, fileName);
        workspace.Save(packagePath, Token);
        return packagePath;
    }

    private void PopulateWorkspaceWithIllegalModelNameAndCamera(EditorShellViewModel shell, string targetDir, string modelName)
    {
        Directory.CreateDirectory(targetDir);
        var baseModel = EditorRecoveryPmaIntegrationTests.Model();
        var model = new PmxModel
        {
            Header = baseModel.Header,
            Name = modelName,
            EnglishName = "Miku",
            Comment = baseModel.Comment,
            EnglishComment = baseModel.EnglishComment,
            Vertices = baseModel.Vertices,
            Faces = baseModel.Faces,
            Textures = baseModel.Textures,
            Materials = baseModel.Materials,
            Bones = baseModel.Bones,
            Morphs = baseModel.Morphs,
            DisplayFrames = baseModel.DisplayFrames,
            RigidBodies = baseModel.RigidBodies,
            Joints = baseModel.Joints,
            SoftBodies = baseModel.SoftBodies
        };
        string modelPath = Path.Combine(targetDir, "miku.pmx");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
        Guid id = shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Character);
        shell.Workspace.SetPhysicsBackend(ProjectPhysicsBackend.Bullet);
        shell.Workspace.CommitMotion(id, new()
        {
            ModelName = "Miku",
            BoneKeyframes = [new() { BoneName = "root", Frame = 0 }]
        });
        shell.Workspace.CommitSceneMotion(new VmdMotion
        {
            ModelName = "カメラ・照明",
            CameraKeyframes = [new() { Frame = 0, Distance = -45f, Interest = new Vector3(0, 10, 0), ViewAngle = 30, Perspective = true }]
        });
        shell.RefreshWorkspace(id);
    }

    private (string PmmPath, string ModelPath) CreateDiskPmmWithModel(string pmmDir, string modelDir, string pmmName, string modelName)
    {
        Directory.CreateDirectory(pmmDir);
        Directory.CreateDirectory(modelDir);
        using var workspace = new EditorProjectWorkspace
        {
            PackageCacheDirectory = Path.Combine(_directory, "pmm-export-cache")
        };
        var model = EditorRecoveryPmaIntegrationTests.Model();
        string modelPath = Path.Combine(modelDir, modelName);
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
        Guid id = workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Character);
        workspace.SetPhysicsBackend(ProjectPhysicsBackend.Bullet);
        workspace.CommitMotion(id, new()
        {
            ModelName = "hero",
            BoneKeyframes = [new() { BoneName = "root", Frame = 0 }]
        });
        string pmmPath = Path.Combine(pmmDir, pmmName);
        EditorProjectInterchange.ExportPmm(pmmPath, workspace.Session!, new PmmSessionExportOptions(), Token);
        return (pmmPath, modelPath);
    }

    private string CreateLegacyV9Package(string targetDir, string fileName)
    {
        Directory.CreateDirectory(targetDir);
        string path = Path.Combine(targetDir, fileName);
        byte[] model = PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model());
        Guid actor = Guid.NewGuid();
        byte[] motion = VmdWriter.ToBytes(new VmdMotion { ModelName = "legacy", BoneKeyframes = [new() { BoneName = "root" }] });
        string motionHash = Convert.ToHexStringLower(SHA256.HashData(motion));
        string assetPath = $"assets/motions/{motionHash}.vmd";
        var scene = new
        {
            format = "mmd-modern-scene",
            version = 9,
            currentFrame = 0.0,
            layout = new
            {
                format = "mmd-modern-static-scene",
                version = 1,
                selectedObjectId = actor,
                objects = new[]
                {
                    new
                    {
                        id = actor,
                        name = "actor",
                        sourcePath = "edited/model.pmx",
                        purpose = new { role = "Unspecified", environmentIndoor = (bool?)null },
                        position = new[] { 0, 0, 0 },
                        rotation = new[] { 0, 0, 0, 1 },
                        scale = 1
                    }
                },
                lights = Array.Empty<object>(),
                selectedLightId = (Guid?)null
            },
            motions = new[]
            {
                new
                {
                    objectId = actor,
                    assetPath,
                    sha256 = motionHash,
                    name = "clip.vmd",
                    ikEnabled = true,
                    morphsEnabled = false,
                    physicsEnabled = true
                }
            },
            settings = new
            {
                width = 1280,
                height = 720,
                physics = new { backend = 0, gravityY = -72, groundEnabled = false }
            },
            media = Array.Empty<object>()
        };
        var data = new Dictionary<string, byte[]>
        {
            ["project.mmdscene"] = JsonSerializer.SerializeToUtf8Bytes(scene),
            ["original/base.pmx"] = model,
            ["sources/original.pmx"] = model,
            ["edited/model.pmx"] = model,
            [assetPath] = motion
        };
        var manifest = new
        {
            format = "mmd-modern-pma",
            version = 1,
            minimumReaderVersion = 1,
            producer = "test",
            projectId = Guid.NewGuid(),
            projectPath = "project.mmdscene",
            projectSchema = 9,
            files = data.Select(pair => new { path = pair.Key, length = pair.Value.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(pair.Value)) }),
            models = new[]
            {
                new
                {
                    objectId = actor,
                    originalSourcePath = "sources/original.pmx",
                    originalModelPath = "original/base.pmx",
                    editedModelPath = "edited/model.pmx"
                }
            },
            requiredExtensions = Array.Empty<string>(),
            optionalExtensions = new Dictionary<string, object>()
        };
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, byte[] value)
        {
            using var output = zip.CreateEntry(name).Open();
            output.Write(value);
        }
        Add("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        foreach (var blob in data.Values.DistinctBy(static value => Convert.ToHexStringLower(SHA256.HashData(value))))
            Add("blobs/" + Convert.ToHexStringLower(SHA256.HashData(blob)), blob);
        return path;
    }

    private static async Task<Window> WaitForDialogAsync(EditorWindow owner)
    {
        await UntilAsync(() => owner.OwnedWindows.Any(window => window.IsVisible));
        return Assert.Single(owner.OwnedWindows, window => window.IsVisible);
    }

    private static void ClickConfirm(Window dialog)
    {
        var confirm = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
        Assert.True(confirm.IsEffectivelyEnabled);
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Timeout);
        while (!ready())
        {
            await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void CloseEditor(EditorWindow window)
    {
        window.DataContext = null;
        foreach (var child in window.OwnedWindows.ToArray()) child.Close();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync()
    {
        try { await Task.Run(_session.Dispose).ConfigureAwait(false); }
        finally
        {
            if (Directory.Exists(_directory))
            {
                try { Directory.Delete(_directory, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
