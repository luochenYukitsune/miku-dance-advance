// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class Issue156ProjectDataIntegrityTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
    }

    // Item 1: Long / unencodable model name autosaves continuously, restores edits & original name,
    // keeps manual save strict, and retains last valid recovery on true VMD channel name limits.
    [Theory]
    [InlineData("VeryLongCharacterModelNameExceedingTwentyBytes")]
    [InlineData("Miku\U0001F338UnencodableName")]
    public async Task Item1_LongOrUnencodableModelName_AutoSaveContinuesAndPreservesOriginalName(string modelName)
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item1");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var model = CreateSimpleModel(modelName);
            string pmxPath = Path.Combine(dir, "model.pmx");
            await File.WriteAllBytesAsync(pmxPath, PmxWriter.ToBytes(model), Token);
            Guid actorId = shell.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath), ModelRole.Character);
            shell.RefreshWorkspace(actorId);
            window.Show();

            Assert.Single(shell.Workspace.GetMotionHeaderRequirements());

            // Edit 1 + first autosave
            var motion1 = new VmdMotion
            {
                ModelName = modelName,
                BoneKeyframes = [new VmdBoneKeyframe { BoneName = "root", Frame = 5, Translation = new Vector3(1, 2, 3), Rotation = Quaternion.Identity }]
            };
            shell.Workspace.CommitMotion(actorId, motion1);
            var save1 = await window.SaveRecoveryCheckpointAsync();
            Assert.NotNull(save1);
            Assert.Equal(EditorAutoSaveStatus.Saved, save1!.Status);
            Assert.NotNull(save1.Checkpoint);

            // Edit 2 + second autosave
            var motion2 = new VmdMotion
            {
                ModelName = modelName,
                BoneKeyframes =
                [
                    new VmdBoneKeyframe { BoneName = "root", Frame = 5, Translation = new Vector3(1, 2, 3), Rotation = Quaternion.Identity },
                    new VmdBoneKeyframe { BoneName = "root", Frame = 12, Translation = new Vector3(4, 5, 6), Rotation = Quaternion.Identity }
                ]
            };
            shell.Workspace.CommitMotion(actorId, motion2);
            var save2 = await window.SaveRecoveryCheckpointAsync();
            Assert.NotNull(save2);
            Assert.Equal(EditorAutoSaveStatus.Saved, save2!.Status);
            var latestCheckpoint = Assert.IsType<EditorRecoveryCheckpoint>(save2.Checkpoint);

            // Restore into a fresh workspace and verify both edits, original model name, and unconfirmed header state
            using var restored = new EditorProjectWorkspace();
            restored.PackageCacheDirectory = Path.Combine(dir, "restore-cache");
            _ = restored.OpenRecovery(latestCheckpoint, Token);

            var restoredActor = Assert.Single(restored.Motions);
            Assert.Equal(modelName, restoredActor.Model.Name);
            Assert.Equal(modelName, restoredActor.Motion.ModelName);
            Assert.Equal(2, restoredActor.Motion.BoneKeyframes.Count);
            Assert.Contains(restoredActor.Motion.BoneKeyframes, k => k.Frame == 5 && k.Translation == new Vector3(1, 2, 3));
            Assert.Contains(restoredActor.Motion.BoneKeyframes, k => k.Frame == 12 && k.Translation == new Vector3(4, 5, 6));
            Assert.Single(restored.GetMotionHeaderRequirements());

            // Manual save still requires an explicit short VMD header
            string manualPath = Path.Combine(dir, "manual.pma");
            Assert.Throws<InvalidOperationException>(() => restored.Save(manualPath, Token));

            // After providing a short header, manual save, Save As, and reopen succeed while keeping original PMX name
            restored.SetMotionHeader(restoredActor.ObjectId, "ShortHeader");
            restored.Save(manualPath, Token);
            string saveAsPath = Path.Combine(dir, "saveas.pma");
            restored.Save(saveAsPath, Token);

            using var reopened = new EditorProjectWorkspace();
            reopened.PackageCacheDirectory = Path.Combine(dir, "reopen-cache");
            reopened.Open(saveAsPath, Token);
            var reopenedActor = Assert.Single(reopened.Motions);
            Assert.Equal(modelName, reopenedActor.Model.Name);
            Assert.Equal("ShortHeader", reopenedActor.Motion.ModelName);
            Assert.Equal(2, reopenedActor.Motion.BoneKeyframes.Count);
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    [Fact]
    public async Task Item1_LongMotionHeaderAfterModelReplacementToShortName_PreservesOriginalHeaderAcrossRecovery()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item1-replace");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            const string longHeader = "VeryLongOriginalHeaderExceedingTwentyBytes";
            var originalModel = CreateSimpleModel(longHeader);
            string origPath = Path.Combine(dir, "orig.pmx");
            await File.WriteAllBytesAsync(origPath, PmxWriter.ToBytes(originalModel), Token);
            Guid actorId = shell.Workspace.AddModel(origPath, EditorProjectWorkspace.CreateModelAsset(originalModel, origPath), ModelRole.Character);

            var shortModel = CreateSimpleModel("Miku");
            string shortPath = Path.Combine(dir, "miku.pmx");
            await File.WriteAllBytesAsync(shortPath, PmxWriter.ToBytes(shortModel), Token);
            var replacement = EditorProjectWorkspace.CreateModelAsset(shortModel, shortPath);
            var plan = shell.Workspace.Session!.PrepareModelReplacement(actorId, shortPath, replacement, Token);
            shell.Workspace.ApplyModelReplacement(plan, false, false, Token);
            shell.RefreshWorkspace(actorId);
            window.Show();

            // Original long header is preserved even though the active model name is now short ("Miku")
            var before = Assert.Single(shell.Workspace.Motions);
            Assert.Equal("Miku", before.Model.Name);
            Assert.Equal(longHeader, before.Motion.ModelName);
            Assert.Single(shell.Workspace.GetMotionHeaderRequirements());

            var saved = await window.SaveRecoveryCheckpointAsync();
            Assert.NotNull(saved);
            Assert.Equal(EditorAutoSaveStatus.Saved, saved!.Status);

            using var restored = new EditorProjectWorkspace();
            restored.PackageCacheDirectory = Path.Combine(dir, "restore-cache");
            _ = restored.OpenRecovery(saved.Checkpoint!, Token);
            var after = Assert.Single(restored.Motions);
            Assert.Equal("Miku", after.Model.Name);
            Assert.Equal(longHeader, after.Motion.ModelName);
            Assert.Single(restored.GetMotionHeaderRequirements());
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    [Fact]
    public async Task Item1_UnsupportedBoneName_AutoSaveRetainsLastValidCopyAndResumesAfterFix()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item1-bone");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var model = CreateSimpleModel("ShortModel", extraBoneName: "BoneNameExceedingFifteenBytesLimit");
            string pmxPath = Path.Combine(dir, "short.pmx");
            await File.WriteAllBytesAsync(pmxPath, PmxWriter.ToBytes(model), Token);
            Guid actorId = shell.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath), ModelRole.Character);
            shell.RefreshWorkspace(actorId);
            window.Show();

            var validSave = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, validSave!.Status);
            var validCheckpoint = Assert.IsType<EditorRecoveryCheckpoint>(validSave.Checkpoint);

            // Commit a bone name > 15 bytes (true VMD format restriction)
            shell.Workspace.CommitMotion(actorId, new VmdMotion
            {
                ModelName = "ShortModel",
                BoneKeyframes = [new VmdBoneKeyframe { BoneName = "BoneNameExceedingFifteenBytesLimit", Frame = 3, Translation = Vector3.One, Rotation = Quaternion.Identity }]
            });
            var failedSave = await window.SaveRecoveryCheckpointAsync();
            Assert.NotNull(failedSave);
            Assert.Equal(EditorAutoSaveStatus.Failed, failedSave!.Status);
            Assert.IsType<NotSupportedException>(failedSave.Error);
            Assert.True(File.Exists(validCheckpoint.PackagePath));
            Assert.Contains("VMD", shell.OperationStatus, StringComparison.OrdinalIgnoreCase);

            // Fix the motion and confirm autosave resumes
            shell.Workspace.CommitMotion(actorId, new VmdMotion
            {
                ModelName = "ShortModel",
                BoneKeyframes = [new VmdBoneKeyframe { BoneName = "root", Frame = 3, Translation = Vector3.One, Rotation = Quaternion.Identity }]
            });
            var resumedSave = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, resumedSave!.Status);
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    // Item 2: Plugin storage write / replace / remove triggers autosave while unchanged still skips.
    [Fact]
    public async Task Item2_PluginStorageOnlyMutations_TriggerAutoSaveAndRestoreAccurately()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item2");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var model = CreateSimpleModel("PluginModel");
            string pmxPath = Path.Combine(dir, "plugin.pmx");
            await File.WriteAllBytesAsync(pmxPath, PmxWriter.ToBytes(model), Token);
            Guid actorId = shell.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath), ModelRole.Character);
            shell.RefreshWorkspace(actorId);
            window.Show();

            var initial = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, initial!.Status);

            // Unchanged still skips
            var skipped = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Unchanged, skipped!.Status);

            var backend = shell.Workspace.PluginStorageBackend;
            const string extKey = "org.example.plugin.notes";
            const string resPath = "render-resources/plugins/org.example.plugin/data.bin";

            // Write extension
            await backend.WriteOptionalExtensionJsonAsync(extKey, """{"step":1}""", Token);
            var afterWrite = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, afterWrite!.Status);

            // Replace extension + write resource
            await backend.WriteOptionalExtensionJsonAsync(extKey, """{"step":2}""", Token);
            await backend.WriteAdditionalResourceAsync(resPath, Encoding.UTF8.GetBytes("payload-v2"), Token);
            var afterReplace = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, afterReplace!.Status);

            using (var restoredMid = new EditorProjectWorkspace())
            {
                restoredMid.PackageCacheDirectory = Path.Combine(dir, "restore-mid");
                _ = restoredMid.OpenRecovery(afterReplace.Checkpoint!, Token);
                string? json = await restoredMid.PluginStorageBackend.ReadOptionalExtensionJsonAsync(extKey, Token);
                Assert.NotNull(json);
                Assert.Equal(2, JsonDocument.Parse(json!).RootElement.GetProperty("step").GetInt32());
                byte[]? bytes = await restoredMid.PluginStorageBackend.ReadAdditionalResourceAsync(resPath, Token);
                Assert.Equal("payload-v2", Encoding.UTF8.GetString(bytes!));
            }

            // Delete extension & resource
            Assert.True(await backend.RemoveOptionalExtensionAsync(extKey, Token));
            Assert.True(await backend.RemoveAdditionalResourceAsync(resPath, Token));
            var afterDelete = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, afterDelete!.Status);

            // Unchanged after delete skips again
            var skippedAgain = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Unchanged, skippedAgain!.Status);

            using (var restoredFinal = new EditorProjectWorkspace())
            {
                restoredFinal.PackageCacheDirectory = Path.Combine(dir, "restore-final");
                _ = restoredFinal.OpenRecovery(afterDelete.Checkpoint!, Token);
                Assert.Null(await restoredFinal.PluginStorageBackend.ReadOptionalExtensionJsonAsync(extKey, Token));
                Assert.Null(await restoredFinal.PluginStorageBackend.ReadAdditionalResourceAsync(resPath, Token));
            }
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    // Item 3: Disabling GuessMaterialRoles survives importing B, deleting A, undo/redo, save/reopen/save-as/recovery.
    [Fact]
    public async Task Item3_GuessMaterialRolesDisabled_PersistsAcrossActorReplacementUndoSaveAndRecovery()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item3");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var modelA = CreateCharacterModelWithNamedMaterial("ActorA", "Face");
            var modelB = CreateCharacterModelWithNamedMaterial("ActorB", "Face");
            string pathA = Path.Combine(dir, "a.pmx");
            string pathB = Path.Combine(dir, "b.pmx");
            await File.WriteAllBytesAsync(pathA, PmxWriter.ToBytes(modelA), Token);
            await File.WriteAllBytesAsync(pathB, PmxWriter.ToBytes(modelB), Token);

            Guid idA = shell.Workspace.AddModel(pathA, EditorProjectWorkspace.CreateModelAsset(modelA, pathA), ModelRole.Character);
            Assert.True(shell.Workspace.SetGuessMaterialRoles(false));
            Assert.False(shell.Workspace.GuessMaterialRoles);

            Guid idB = shell.Workspace.AddModel(pathB, EditorProjectWorkspace.CreateModelAsset(modelB, pathB), ModelRole.Character);
            Assert.False(shell.Workspace.GuessMaterialRoles);
            Assert.True(shell.Workspace.MaterialBindings.TryGetValue(idB, out var bindingB));
            Assert.False(bindingB.GuessMaterialRoles);

            // Delete A, then test Undo & Redo
            shell.Workspace.RemoveModel(idA);
            Assert.False(shell.Workspace.GuessMaterialRoles);
            Assert.False(shell.Workspace.MaterialBindings.ContainsKey(idA));
            Assert.True(shell.Workspace.MaterialBindings.ContainsKey(idB));

            Assert.True(shell.Workspace.Undo());
            Assert.False(shell.Workspace.GuessMaterialRoles);
            Assert.True(shell.Workspace.MaterialBindings.ContainsKey(idA));
            Assert.True(shell.Workspace.MaterialBindings.ContainsKey(idB));

            Assert.True(shell.Workspace.Redo());
            Assert.False(shell.Workspace.GuessMaterialRoles);
            Assert.False(shell.Workspace.MaterialBindings.ContainsKey(idA));
            Assert.True(shell.Workspace.MaterialBindings.ContainsKey(idB));

            // Save PMA, reopen, Save As, reopen
            string pma1 = Path.Combine(dir, "first.pma");
            string pma2 = Path.Combine(dir, "second.pma");
            shell.Workspace.Save(pma1, Token);
            shell.Workspace.Save(pma2, Token);

            foreach (string savedPath in new[] { pma1, pma2 })
            {
                using var reopened = new EditorProjectWorkspace();
                reopened.PackageCacheDirectory = Path.Combine(dir, "reopen-" + Path.GetFileNameWithoutExtension(savedPath));
                reopened.Open(savedPath, Token);
                Assert.False(reopened.GuessMaterialRoles);
                Assert.True(reopened.MaterialBindings.TryGetValue(idB, out var reopenedB));
                Assert.False(reopenedB.GuessMaterialRoles);
                var objB = Assert.Single(reopened.Session!.Objects);
                var resolved = D3D12MaterialBindingProfileResolver.Resolve(reopenedB, objB.Source, objB.Id, "mmd");
                // With GuessMaterialRoles=false and no explicit override, "Face" material is NOT guessed as Face (stays Body).
                Assert.DoesNotContain(resolved.CharacterMaterials, m => m.Role == D3D12CharacterMaterialRole.Face);
            }

            // Also verify autosave recovery preserves GuessMaterialRoles == false
            shell.RefreshWorkspace(idB);
            window.Show();
            var checkpoint = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, checkpoint!.Status);
            using var recovered = new EditorProjectWorkspace();
            recovered.PackageCacheDirectory = Path.Combine(dir, "recovered-cache");
            _ = recovered.OpenRecovery(checkpoint.Checkpoint!, Token);
            Assert.False(recovered.GuessMaterialRoles);
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    // Item 4: Exporting only A's VMD does not prompt for B's long name, while B & project save still check.
    [Fact]
    public async Task Item4_ExportSingleActorVmd_DoesNotRequireOtherActorsMotionHeader()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item4");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery"), AutoSaveEnabled = false };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var modelA = CreateSimpleModel("ActorA");
            var modelB = CreateSimpleModel("VeryLongUnencodableActorBNameExceedingTwentyBytes");
            string pathA = Path.Combine(dir, "a.pmx");
            string pathB = Path.Combine(dir, "b.pmx");
            await File.WriteAllBytesAsync(pathA, PmxWriter.ToBytes(modelA), Token);
            await File.WriteAllBytesAsync(pathB, PmxWriter.ToBytes(modelB), Token);

            Guid idA = shell.Workspace.AddModel(pathA, EditorProjectWorkspace.CreateModelAsset(modelA, pathA), ModelRole.Character);
            Guid idB = shell.Workspace.AddModel(pathB, EditorProjectWorkspace.CreateModelAsset(modelB, pathB), ModelRole.Character);
            shell.Workspace.CommitMotion(idA, new VmdMotion
            {
                ModelName = "ActorA",
                BoneKeyframes = [new VmdBoneKeyframe { BoneName = "root", Frame = 7, Translation = new Vector3(2, 0, 0), Rotation = Quaternion.Identity }]
            });
            shell.RefreshWorkspace(idA);
            window.Show();

            Assert.Empty(shell.Workspace.GetMotionHeaderRequirements(idA));
            Assert.Single(shell.Workspace.GetMotionHeaderRequirements(idB));
            Assert.Single(shell.Workspace.GetMotionHeaderRequirements());

            string exportedVmd = Path.Combine(dir, "actorA.vmd");
            bool exported = await window.ExportMotionAsync(exportedVmd);
            Assert.True(exported);
            Assert.True(File.Exists(exportedVmd));
            using var vmdStream = new MemoryStream(await File.ReadAllBytesAsync(exportedVmd, Token));
            var readBack = VmdReader.Read(vmdStream);
            Assert.Equal("ActorA", readBack.ModelName);
            Assert.Single(readBack.BoneKeyframes);
            Assert.Equal(7u, readBack.BoneKeyframes[0].Frame);

            // B still untouched and still requires header for project save
            Assert.Single(shell.Workspace.GetMotionHeaderRequirements(idB));
            Assert.Throws<InvalidOperationException>(() => shell.Workspace.Save(Path.Combine(dir, "project.pma"), Token));
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    // Item 5: Plugin self-shadow draft survives recovery, and prompts (cancel / discard / register) on save & close.
    [Fact]
    public async Task Item5_PluginSelfShadowDraft_PreservedInRecoveryAndCheckedOnSaveAndClose()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("issue156-item5");
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") };
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, preferences) { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var model = CreateSimpleModel("ShadowActor");
            string pmxPath = Path.Combine(dir, "shadow.pmx");
            await File.WriteAllBytesAsync(pmxPath, PmxWriter.ToBytes(model), Token);
            Guid actorId = shell.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath), ModelRole.Character);
            shell.RefreshWorkspace(actorId);
            shell.CurrentFrame = 10;
            window.Show();

            // Set self-shadow draft via plugin staged transaction with registerKeyframe=false
            var pluginWorkspace = shell.Workspace.CreateScopedWorkspaceService(
                new PluginServiceScope(
                    "com.test.issue156",
                    new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
                    new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal)));
            var editResult = await pluginWorkspace.EditAsync("test-self-shadow-draft", edit =>
            {
                edit.SetSelfShadowPose(new SelfShadowSnapshot(2, 0.015f), registerKeyframe: false);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(editResult.Succeeded);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal((byte)2, shell.SceneInspector.SelfShadowPose.Mode);
            Assert.Equal(0.015f, shell.SceneInspector.SelfShadowPose.Distance, 5);
            Assert.Empty(shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion?.Motion.SelfShadowKeyframes ?? []);

            // Autosave + restore preserves frame, mode, distance, and unregistered draft status
            var recoverySave = await window.SaveRecoveryCheckpointAsync();
            Assert.Equal(EditorAutoSaveStatus.Saved, recoverySave!.Status);
            using (var restoredShell = new EditorShellViewModel())
            {
                restoredShell.Workspace.PackageCacheDirectory = Path.Combine(dir, "restore-cache");
                var restoredWindow = new EditorWindow(false, preferences) { DataContext = restoredShell };
                SuspendViewport(restoredWindow);
                try
                {
                    restoredWindow.Show();
                    Assert.True(await restoredWindow.RestoreRecoveryCheckpointAsync(recoverySave.Checkpoint!));
                    Assert.Equal(10, restoredShell.CurrentFrame);
                    Assert.True(restoredShell.SceneInspector.HasSelfShadowDraft);
                    Assert.Equal((byte)2, restoredShell.SceneInspector.SelfShadowPose.Mode);
                    Assert.Equal(0.015f, restoredShell.SceneInspector.SelfShadowPose.Distance, 5);
                    Assert.Empty(restoredShell.Workspace.Session!.CaptureAuthoredContent().SceneMotion?.Motion.SelfShadowKeyframes ?? []);
                }
                finally
                {
                    restoredWindow.DataContext = null;
                    restoredWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            // Manual save prompts for unregistered self-shadow draft; choosing Cancel keeps draft and does not register
            string pmaPath = Path.Combine(dir, "shadow.pma");
            shell.Workspace.Save(pmaPath, Token); // establish ProjectPath first via direct workspace save
            var saveTask = window.SaveProjectAsync(saveAs: false);
            var dialog = await WaitForOwnedWindowAsync(window);
            Assert.NotNull(dialog);
            // Click "取消" (button 0)
            dialog!.GetVisualDescendants().OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await saveTask.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Empty(shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion?.Motion.SelfShadowKeyframes ?? []);
        }
        finally
        {
            CleanupWindow(window, shell, dir);
        }
        return true;
    }, Token);

    [Fact]
    public async Task CancelHeaderAfterShadowRegistrationUndoOnAnotherFrameRestoresOnlyOriginalDraft()
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("shadow-undo");
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") })
            { DataContext = shell };
        SuspendViewport(window);
        try
        {
            void Add(string name)
            {
                var model = CreateSimpleModel(name);
                string path = Path.Combine(dir, name + ".pmx");
                File.WriteAllBytes(path, PmxWriter.ToBytes(model));
                var id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path), ModelRole.Character);
                shell.RefreshWorkspace(id);
            }

            Add("short");
            string target = Path.Combine(dir, "project.pma");
            shell.Workspace.Save(target, Token);
            var saved = File.ReadAllBytes(target);
            Add("UnencodableLongNameForShadowUndo");
            Assert.Single(shell.Workspace.GetMotionHeaderRequirements());
            window.Show();
            shell.CurrentFrame = 10;
            var shadow = new VmdSelfShadowPose(2, .015f);
            shell.SceneInspector.SetSelfShadowDraft(shadow);
            var save = window.SaveProjectAsync(saveAs: false);
            var choice = await WaitForOwnedWindowAsync(window);
            Assert.NotNull(choice);
            choice.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, EditorLocalization.Text("登记后继续")))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var header = await WaitForOwnedWindowAsync(window);
            Assert.NotNull(header);
            Assert.NotEmpty(header.GetVisualDescendants().OfType<TextBox>());
            header.Close();
            await save.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Equal(saved, File.ReadAllBytes(target));
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(10u, Assert.Single(shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion!.Motion.SelfShadowKeyframes).Frame);

            shell.CurrentFrame = 20;
            var later = new VmdSelfShadowPose(1, .03f);
            shell.SceneInspector.SetSelfShadowDraft(later);
            Assert.True(shell.Workspace.Undo());
            Assert.Empty(shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion?.Motion.SelfShadowKeyframes ?? []);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(later, shell.SceneInspector.SelfShadowPose);
            shell.CurrentFrame = 10;
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(shadow, shell.SceneInspector.SelfShadowPose);
            shell.CurrentFrame = 20;
            Assert.True(shell.Workspace.Redo());
            shell.CurrentFrame = 10;
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(10u, Assert.Single(shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion!.Motion.SelfShadowKeyframes).Frame);
            shell.CurrentFrame = 20;
            Assert.True(shell.Workspace.Undo());
            Assert.True(shell.Workspace.Redo());
            shell.CurrentFrame = 10;
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            shell.CurrentFrame = 20;
            Assert.True(shell.Workspace.Undo());
            shell.Workspace.New();
            shell.RefreshWorkspace();
            shell.CurrentFrame = 10;
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
        }
        finally { CleanupWindow(window, shell, dir); }
        return true;
    }, Token);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, -1)]
    public async Task DeferredShadowBeforeRevisitRequiresDecision(bool localDraft, int choice)
        => await session.Dispatch(async () =>
    {
        string dir = CreateTempDir("pending-shadow");
        var shell = new EditorShellViewModel();
        var workspace = shell.Workspace;
        workspace.PackageCacheDirectory = Path.Combine(dir, "cache");
        var window = new EditorWindow(false, new EditorPreferences { RecoveryDirectory = Path.Combine(dir, "recovery") })
            { DataContext = shell };
        SuspendViewport(window);
        try
        {
            var model = CreateSimpleModel("actor");
            string path = Path.Combine(dir, "actor.pmx");
            File.WriteAllBytes(path, PmxWriter.ToBytes(model));
            var id = workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path), ModelRole.Character);
            shell.RefreshWorkspace(id);
            string saved = Path.Combine(dir, "saved.pma");
            workspace.Save(saved, Token);
            var original = File.ReadAllBytes(saved);
            window.Show();
            void Answer(int index)
            {
                var dialog = Assert.Single(window.OwnedWindows, w => w.IsVisible);
                Assert.Equal(EditorLocalization.Text("未登记姿态"), dialog.Title);
                dialog.Close(index);
            }
            shell.CurrentFrame = 10;
            var shadow = new VmdSelfShadowPose(2, .015f);
            shell.SceneInspector.SetSelfShadowDraft(shadow);
            var registration = window.CheckPoseDraftsAsync(includeSelfShadowDraft: true);
            Answer(2);
            Assert.True(await registration.WaitAsync(Token));
            shell.CurrentFrame = 20;
            Assert.True(workspace.Undo());
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            if (localDraft) shell.SceneInspector.SetSelfShadowDraft(new(1, .03f));

            if (choice == -1)
            {
                window.Close();
                Answer(0);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.True(window.IsVisible);
            }
            else
            {
                var save = window.SaveProjectAsync(false);
                if (!window.OwnedWindows.Any()) await save.WaitAsync(Token);
                Answer(choice);
                await save.WaitAsync(Token);
            }
            if (choice <= 0)
            {
                Assert.Equal(original, File.ReadAllBytes(saved));
                shell.CurrentFrame = 10;
                Assert.True(shell.SceneInspector.HasSelfShadowDraft);
                Assert.Equal(shadow, shell.SceneInspector.SelfShadowPose);
                shell.CurrentFrame = 20;
                var discard = window.CheckPoseDraftsAsync(includeSelfShadowDraft: true);
                Answer(1);
                Assert.True(await discard.WaitAsync(Token));
                shell.CurrentFrame = 10;
                Assert.False(shell.SceneInspector.HasSelfShadowDraft);
                return true;
            }

            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            shell.CurrentFrame = 10;
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            using var reopened = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(dir, "fresh") };
            reopened.Open(saved, Token);
            var keys = reopened.Session!.CaptureAuthoredContent().SceneMotion?.Motion.SelfShadowKeyframes ?? [];
            if (choice == 1) Assert.Empty(keys);
            else
            {
                Assert.Equal(localDraft ? 2 : 1, keys.Count);
                Assert.Equal((10u, (byte)2, .015f), (keys[0].Frame, keys[0].Mode, keys[0].Distance));
                if (localDraft) Assert.Equal((20u, (byte)1, .03f), (keys[1].Frame, keys[1].Mode, keys[1].Distance));
                shell.CurrentFrame = 30;
                Assert.True(workspace.Undo());
                Assert.False(shell.SceneInspector.HasSelfShadowDraft);
                Assert.True(workspace.Redo());
                shell.CurrentFrame = 10;
                Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            }
            return true;
        }
        finally { CleanupWindow(window, shell, dir); }
    }, Token);

    // Item 6: Classic dialogs cancel consistently on Esc, window close, and clicking Cancel.
    [Theory]
    [InlineData("esc")]
    [InlineData("close")]
    [InlineData("button")]
    public async Task Item6_ClassicToonStartupPicker_CancelModesDoNotProceed(string cancelMode)
        => await session.Dispatch(async () =>
    {
        var owner = new Window { Width = 300, Height = 200 };
        try
        {
            owner.Show();
            var task = EditorClassicToonResourcePicker.ChooseForStartupAsync(owner, Token);
            var dialog = await WaitForOwnedWindowAsync(owner);
            Assert.NotNull(dialog);

            if (cancelMode == "esc")
            {
                var cancelButton = dialog!.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel);
                Assert.Equal(EditorLocalization.Text("取消"), cancelButton.Content);
                dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
            }
            else if (cancelMode == "close")
            {
                dialog!.Close();
            }
            else
            {
                dialog!.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            var choice = await task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.False(choice.Proceed);
            Assert.Null(choice.Resources);
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token);

    [Fact]
    public async Task Item6_ChooseAsync_CustomCancelIndexReturnsCancelOnWindowClose()
        => await session.Dispatch(async () =>
    {
        var owner = new Window { Width = 300, Height = 200 };
        try
        {
            owner.Show();
            var task = EditorDialogs.ChooseAsync(owner, "Title", "Message", ["Opt0", "Opt1", "Cancel"], cancel: 2);
            var dialog = await WaitForOwnedWindowAsync(owner);
            Assert.NotNull(dialog);
            Assert.Equal("Cancel", dialog!.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel).Content);
            dialog.Close();
            int result = await task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Equal(2, result);
        }
        finally
        {
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token);

    private static async Task<Window?> WaitForOwnedWindowAsync(Window owner)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Token);
            Dispatcher.UIThread.RunJobs();
            if (owner.OwnedWindows.FirstOrDefault() is { } child)
                return child;
        }
        return null;
    }

    private static void SuspendViewport(EditorWindow window)
    {
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsSuspended = true;
        viewport.IsVisible = false;
    }

    private static void CleanupWindow(EditorWindow window, EditorShellViewModel shell, string dir)
    {
        foreach (var child in window.OwnedWindows.ToArray()) child.Close();
        window.DataContext = null;
        window.Close();
        shell.Dispose();
        Dispatcher.UIThread.RunJobs();
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mda-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PmxModel CreateSimpleModel(string name, string? extraBoneName = null)
        => CreateCharacterModelWithNamedMaterial(name, "surface", extraBoneName);

    private static PmxModel CreateCharacterModelWithNamedMaterial(string name, string materialName, string? extraBoneName = null)
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        var bones = extraBoneName is null
            ? template.Bones
            :
            [
                .. template.Bones,
                new PmxBone
                {
                    Name = extraBoneName,
                    EnglishName = "",
                    Position = Vector3.Zero,
                    DeformDepth = 0,
                    ParentIndex = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
                }
            ];
        return new PmxModel
        {
            Header = template.Header,
            Name = name,
            EnglishName = name,
            Comment = template.Comment,
            EnglishComment = template.EnglishComment,
            Vertices = template.Vertices,
            Faces = template.Faces,
            Textures = template.Textures,
            Materials =
            [
                new PmxMaterial
                {
                    Name = materialName,
                    EnglishName = materialName,
                    Diffuse = Vector4.One,
                    SpecularPower = 1,
                    Specular = Vector3.Zero,
                    Ambient = Vector3.Zero,
                    DrawMode = 0,
                    EdgeColor = Vector4.One,
                    EdgeSize = 0,
                    TextureIndex = -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonTextureIndex = -1,
                    ToonMode = PmxToonMode.Separate,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = bones,
            Morphs = template.Morphs,
            DisplayFrames = template.DisplayFrames,
            RigidBodies = template.RigidBodies,
            Joints = template.Joints,
            SoftBodies = template.SoftBodies
        };
    }
}
