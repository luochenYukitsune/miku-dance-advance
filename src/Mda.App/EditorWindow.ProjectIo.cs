// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;

namespace Mda.App;

public partial class EditorWindow
{
    private bool _closingConfirmed;
    private bool _closingPrompt;

    private Task ImportModelAsync() => ImportModelAsync(null);

    private async Task<bool> ImportModelAsync(string? requestedPath, EditorLibraryModel? libraryModel = null)
    {
        if (_shell is not { IsBusy: false } shell) return false;
        var document = shell.Workspace.DocumentId;
        string[] paths;
        if (requestedPath is not null)
        {
            paths = [requestedPath];
        }
        else
        {
            using var startFolder = await TryGetStartLocationAsync(
                _recentProjects.Current.LastOpenDirectory, CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            paths = await PickOpenFilesAsync(new()
            {
                Title = EditorLocalization.Text("载入模型"),
                AllowMultiple = true,
                SuggestedStartLocation = startFolder,
                FileTypeFilter = [new(EditorLocalization.Text("MMD 模型")) { Patterns = ["*.pmx", "*.pmd"] }]
            });
        }
        if (paths.Length == 0 || !ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return false;
        bool committed = false;
        foreach (string path in paths)
        {
            if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return committed;
            SceneAnimationModelAsset? prepared = null;
            await ExecuteAsync(EditorLocalization.Text("正在载入模型…"), async token =>
                prepared = await Task.Run(() =>
                {
                    libraryModel?.Verify(token);
                    return EditorProjectWorkspace.LoadModelAssetWithLimits(path, _preferences.PmxMaxBytes, token);
                }, token));
            if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return committed;
            if (prepared is not { } model) continue;
            var options = await EditorDialogs.ChooseModelImportAsync(this, path, shell.Workspace.Session?.Lighting ?? SceneLightingSnapshot.Empty,
                EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine));
            if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return committed;
            if (options is null)
            {
                if (shell.ActivityState != EditorActivityState.Failed) shell.MarkOperationCancelled();
                continue;
            }
            if (!CommitPendingInlineLighting() || !await CheckPoseDraftsAsync())
            {
                if (ReferenceEquals(shell, _shell) && shell.Workspace.DocumentId == document && shell.ActivityState != EditorActivityState.Failed)
                    shell.MarkOperationCancelled();
                return committed;
            }
            if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return committed;
            Guid importedId = Guid.Empty;
            var workingFocus = shell.SceneInspector.CameraPose.LookAt;
            await ExecuteAsync(EditorLocalization.Text("正在载入模型…"), async token =>
            {
                token.ThrowIfCancellationRequested();
                if (libraryModel is not null)
                    await Task.Run(() => libraryModel.Verify(token), token);
                token.ThrowIfCancellationRequested();
                // Workspace commit and its physics preparation cannot be interrupted safely.
                shell.CanCancelOperation = false;
                if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document)
                { shell.MarkOperationCancelled(); return; }
                int oldLights = shell.Workspace.Session?.Lighting.Lights.Count ?? 0;
                var id = await Task.Run(() => shell.Workspace.AddModel(path, model, options, workingFocus));
                importedId = id;
                int addedLights = (shell.Workspace.Session?.Lighting.Lights.Count ?? 0) - oldLights;
                shell.RefreshWorkspace(id);
                shell.OperationStatus = options.Purpose switch
                {
                    { Role: ModelRole.Character } when shell.Workspace.RenderEngine is EditorModernRenderEngine =>
                        EditorLocalization.Text(addedLights == 0 ? "Mda.Text.Context.Room.CharacterImportedAtLimit"
                            : shell.Workspace.Session!.Lighting.Lights.Last().Enabled
                                ? "Mda.Text.Context.Room.CharacterImportedWithFill" : "Mda.Text.Context.Room.CharacterImportedWithDisabledFill"),
                    { PhysicalStage: true } => EditorLocalization.Format("Mda.Text.Context.Room.ImportedPhysicalStage", addedLights),
                    { EnvironmentIndoor: true } => EditorLocalization.Text(addedLights > 0
                        ? "Mda.Text.Context.Room.ImportedWithBasicLight" : "Mda.Text.Context.Room.ImportedUsingLights"),
                    _ => EditorLocalization.Text("模型已载入。选择骨骼或表情后开始编辑。")
                };
                committed = true;
                RememberOpenDirectory(path);
            });
            if (importedId != Guid.Empty && ReferenceEquals(shell, _shell) && shell.Workspace.DocumentId == document)
                await ReviewOrphanRestorationAsync(importedId);
        }
        return committed;
    }

    internal virtual Task<SceneMotionAsset> DecodeMotionAsync(string path, Yukiori.Formats.PmxModel? targetModel, int codePage, CancellationToken token)
        => Task.Run(() => EditorProjectInterchange.PrepareVmd(path, targetModel, ansiCodePage: codePage, token: token), token);

    private Task ImportMotionAsync() => ImportMotionAsync(null);

    private async Task<bool> ImportMotionAsync(string? requestedPath, bool sceneOnly = false)
    {
        if (_shell is not { HasProject: true } shell) return false;
        var document = shell.Workspace.DocumentId;
        var selected = shell.Browser.SelectedModel;
        string? path = requestedPath;
        if (path is null)
        {
            using var startFolder = await TryGetStartLocationAsync(
                _recentProjects.Current.LastOpenDirectory, CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            var files = await PickOpenFilesAsync(new()
            {
                Title = sceneOnly ? EditorLocalization.Text("Mda.Text.SceneVmd.Import") : EditorLocalization.Text("载入动作"),
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
                FileTypeFilter = [new(EditorLocalization.Text("VMD 动作")) { Patterns = ["*.vmd"] }]
            });
            path = files.FirstOrDefault();
        }
        if (path is null || !ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return false;
        SceneMotionAsset? prepared = null;
        await ExecuteAsync(EditorLocalization.Text("正在载入动作…"), async token =>
        {
            var targetModel = sceneOnly ? null : selected?.PmxModel;
            SceneMotionAsset decoded;
            try
            {
                decoded = await DecodeMotionAsync(path, targetModel, 932, token);
            }
            catch (Yukiori.Formats.VmdFormatException error) when (error.InnerException is System.Text.DecoderFallbackException)
            {
                token.ThrowIfCancellationRequested();
                int choice = await EditorDialogs.ChooseAsync(this, EditorLocalization.Text("动作文字编码"),
                    EditorLocalization.Text("动作中的名称无法按 CP932（日文）读取。若此文件使用中文编码，可选择 CP936 重试。") + "\n\n" + error.Message,
                    [EditorLocalization.Text("取消"), EditorLocalization.Text("使用 CP936 重试")], primary: 1);
                token.ThrowIfCancellationRequested();
                if (choice != 1)
                {
                    shell.MarkOperationCancelled();
                    return;
                }
                decoded = await DecodeMotionAsync(path, targetModel, 936, token);
            }
            token.ThrowIfCancellationRequested();
            prepared = decoded;
        });
        if (prepared is not { } motion || !ReferenceEquals(shell, _shell) || document != shell.Workspace.DocumentId) return false;
        bool toScene = sceneOnly || EditorProjectInterchange.IsStandaloneSceneMotion(motion.Motion);
        if (toScene && !EditorProjectInterchange.HasSceneKeys(motion.Motion))
        {
            await ShowErrorAsync(EditorLocalization.InvalidData("Mda.Text.SceneVmd.NoTracks"));
            return false;
        }
        if (!toScene && selected is null)
        {
            if (!await EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("载入模型"),
                EditorLocalization.Format("Mda.Text.FileOpen.NeedsModel", Path.GetFileName(path)),
                EditorLocalization.Text("载入模型")) || !await ImportModelAsync(null)) return false;
            selected = shell.Browser.SelectedModel;
            if (selected is null) return false;
            // Decode again with the newly selected model's names, as for an ordinary character import.
            return await ImportMotionAsync(path);
        }
        if (!await CheckPoseDraftsAsync(preserveModelDrafts: toScene, includeSelfShadowDraft: toScene && motion.Motion.SelfShadowKeyframes.Count != 0))
        {
            if (ReferenceEquals(shell, _shell) && shell.Workspace.DocumentId == document && shell.ActivityState != EditorActivityState.Failed)
                shell.MarkOperationCancelled();
            return false;
        }
        if (!ReferenceEquals(shell, _shell) || document != shell.Workspace.DocumentId) return false;
        bool committed = false;
        await ExecuteAsync(EditorLocalization.Text("正在载入动作…"), async token =>
        {
            if (toScene)
            {
                var session = shell.Workspace.Session!;
                var controls = session.PmmControls;
                var oldScene = session.CaptureAuthoredContent().SceneMotion?.Motion;
                var merged = EditorProjectInterchange.MergeSceneVmd(oldScene, motion.Motion);
                bool overlaps = oldScene is not null &&
                    ((oldScene.CameraKeyframes.Count > 0 && motion.Motion.CameraKeyframes.Count > 0)
                    || (oldScene.LightKeyframes.Count > 0 && motion.Motion.LightKeyframes.Count > 0)
                    || (oldScene.SelfShadowKeyframes.Count > 0 && motion.Motion.SelfShadowKeyframes.Count > 0));
                if (overlaps && !await EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("Mda.Text.SceneVmd.Import"),
                    EditorLocalization.Text("Mda.Text.SceneVmd.Replace"), EditorLocalization.Text("替换")))
                { shell.MarkOperationCancelled(); return; }
                if (motion.Motion.CameraKeyframes.Count > 0 && controls?.HasRegisteredCameraParent == true
                    && !await EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("Mda.Text.SceneVmd.Import"),
                        EditorLocalization.Text("Mda.Text.SceneVmd.ImportParent"), EditorLocalization.Text("Mda.Text.SceneVmd.UseLocal")))
                { shell.MarkOperationCancelled(); return; }
                if (!ReferenceEquals(session, shell.Workspace.Session) || !ReferenceEquals(controls, session.PmmControls)
                    || !ReferenceEquals(oldScene, session.CaptureAuthoredContent().SceneMotion?.Motion))
                { shell.MarkOperationCancelled(); return; }
                token.ThrowIfCancellationRequested();
                shell.CanCancelOperation = false;
                shell.Workspace.CommitSceneMotion(merged);
            }
            else
            {
                if (selected is null) throw EditorLocalization.InvalidOperation("请选择动作所属的模型。");
                var old = shell.Workspace.Motions.First(item => item.ObjectId == selected.ObjectId).Motion;
                if ((old.BoneKeyframes.Count != 0 || old.MorphKeyframes.Count != 0 || old.IkKeyframes.Count != 0)
                    && !await EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("替换模型动作"),
                        EditorLocalization.Text("将替换当前模型的动作，工程中的其他模型保持原样。此操作可以撤销。"), EditorLocalization.Text("替换")))
                { shell.MarkOperationCancelled(); return; }
                token.ThrowIfCancellationRequested();
                shell.CanCancelOperation = false;
                if (document != shell.Workspace.DocumentId || !ReferenceEquals(old,
                    shell.Workspace.Motions.FirstOrDefault(item => item.ObjectId == selected.ObjectId)?.Motion))
                { shell.MarkOperationCancelled(); return; }
                await Task.Run(() => shell.Workspace.BindMotion(selected.ObjectId, motion));
            }
            shell.OperationStatus = EditorLocalization.Text("动作已载入：") + Path.GetFileName(path);
            RememberOpenDirectory(path);
            committed = true;
        });
        return committed;
    }

    private async Task OpenProjectAsync()
    {
        if (_shell is not { IsBusy: false } shell) return;
        string extension = shell.Workspace.ProjectFormat.Extension;
        using var startFolder = await TryGetStartLocationAsync(
            CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory, _recentProjects.Current.LastOpenDirectory);
        var files = await PickOpenFilesAsync(new()
        {
            Title = EditorLocalization.Text("打开工程"),
            AllowMultiple = false,
            SuggestedStartLocation = startFolder,
            FileTypeFilter = [new(EditorLocalization.Text("MDA / MMD 工程")) { Patterns = ["*" + extension, "*.pmm"] }]
        });
        if (files.FirstOrDefault() is not { } path) return;
        await OpenGuardedProjectFileAsync(path);
    }

    private async Task<bool> OpenGuardedProjectFileAsync(string path)
    {
        if (_shell is not { IsBusy: false } shell) return false;
        var document = shell.Workspace.DocumentId;
        var preferences = _preferences;
        var format = shell.Workspace.ProjectFormat;
        EditorFileOpenRequest? request = null;
        EditorProjectWorkspace.PreparedOpen? candidate = null;
        await ExecuteAsync(EditorLocalization.Text("正在打开工程…"), async token =>
        {
            var selected = await Task.Run(() => EditorFileOpenRequest.PrepareProject(path, preferences, format, token), token);
            if (selected.Kind == EditorFileOpenKind.Project)
                candidate = await Task.Run(() => shell.Workspace.PrepareOpen(selected.FullPath, token), token);
            request = selected;
        });
        using var prepared = candidate;
        if (request is null || !ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return false;
        if (request.Kind == EditorFileOpenKind.Pmm)
        {
            bool openedPmm = await OpenPmmAsync(request.FullPath, checkUnsavedBeforeAdopt: true);
            if (openedPmm) RememberOpenedOrSavedProject(request.FullPath);
            else if (shell.ActivityState != EditorActivityState.Failed) shell.MarkOperationCancelled();
            return openedPmm;
        }
        if (prepared is null) return false;
        bool savedOverCandidate = false;
        if (!await CheckUnsavedAsync(saved => savedOverCandidate =
            string.Equals(saved, request.FullPath, StringComparison.OrdinalIgnoreCase)))
        {
            if (shell.ActivityState != EditorActivityState.Failed) shell.MarkOperationCancelled();
            return false;
        }
        if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return false;

        bool committed = false;
        shell.CancelPendingScrub();
        await ExecuteAsync(EditorLocalization.Text("正在打开工程…"), async token =>
        {
            // Saving over the file being reopened supersedes the previously prepared snapshot.
            if (savedOverCandidate)
                await Task.Run(() => shell.Workspace.Open(request.FullPath, token), token);
            else
                await Task.Run(() => prepared.Adopt(token), token);
            shell.RefreshWorkspace();
            shell.CurrentFrame = (int)shell.Workspace.Session!.CurrentFrame;
            shell.OperationStatus = shell.Workspace.NeedsUpgradeCopy
                ? EditorLocalization.Text("Mda.Text.Project.UpgradeOpened")
                : EditorLocalization.Text("工程已打开。");
            RememberOpenedOrSavedProject(request.FullPath);
            committed = true;
        });
        return committed;
    }

    internal async Task SaveProjectAsync(bool saveAs)
    {
        if (_shell is not { HasProject: true } shell || !CommitPendingInlineLighting()) return;
        shell.SynchronizePendingScrub();
        var document = shell.Workspace.DocumentId;
        bool upgrade = shell.Workspace.NeedsUpgradeCopy;
        string? path = saveAs ? null : shell.Workspace.ProjectPath;
        if (path is null)
        {
            string extension = shell.Workspace.ProjectFormat.Extension;
            string title = upgrade ? EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile") : EditorLocalization.Text("保存工程");
            string suggestedFileName = EditorFilePickerHelpers.BuildSuggestedProjectFileName(
                shell.Workspace.ProjectPath, shell.Workspace.UpgradeSourcePath, extension,
                EditorLocalization.Text("未命名工程.pma"), isUpgradeCopy: upgrade);
            while (true)
            {
                using var startFolder = await TryGetStartLocationAsync(
                    CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
                string? selected = await PickSaveFileAsync(new()
                {
                    Title = title,
                    DefaultExtension = extension[1..],
                    SuggestedFileName = suggestedFileName,
                    SuggestedStartLocation = startFolder,
                    ShowOverwritePrompt = !upgrade,
                    FileTypeChoices = [new(EditorLocalization.Text("MDA 便携工程")) { Patterns = ["*" + extension] }]
                });
                if (selected is null) return;
                if (!upgrade || (!File.Exists(selected) && !Directory.Exists(selected))) { path = selected; break; }
                if (!await EditorDialogs.ConfirmAsync(this, title, EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"),
                    EditorLocalization.Text("Mda.Text.Project.ChooseAnotherName"))) return;
            }
        }
        if (path is null || shell.Workspace.DocumentId != document || shell.Workspace.NeedsUpgradeCopy != upgrade) return;
        if (!await CheckPoseDraftsAsync(preserveModelDrafts: true, preserveLoneLightDraft: true, includeSelfShadowDraft: true) || !await EnsureMotionHeadersAsync()) return;
        if (shell.SceneInspector.HasLightDraft && !await shell.SceneInspector.TryRegisterLightKeyframeAsync()) return;
        var missing = await SaveProjectToAsync(shell, path, document, upgrade, leaveMissingModelDependenciesEmpty: false);
        if (missing is null || shell.Workspace.DocumentId != document || shell.Workspace.NeedsUpgradeCopy != upgrade) return;
        // A texture inside a model's folder disappeared after loading. The default save stays strict (the previous
        // project file is untouched); only this explicit manual choice keeps such textures as empty slots.
        string message = EditorLocalization.Format("Mda.Text.Project.MissingTextureMessage",
            Path.GetFileName(missing.ModelPath), missing.TextureReference, Path.GetDirectoryName(missing.ModelPath));
        int answer = await EditorDialogs.ChooseAsync(this, EditorLocalization.Text("Mda.Text.Project.MissingTextureTitle"), message,
            [EditorLocalization.Text("取消"), EditorLocalization.Text("Mda.Text.Project.MissingTextureSaveAnyway")], danger: 1);
        if (answer != 1 || shell.Workspace.DocumentId != document || shell.Workspace.NeedsUpgradeCopy != upgrade) return;
        await SaveProjectToAsync(shell, path, document, upgrade, leaveMissingModelDependenciesEmpty: true);
    }

    /// <summary>Runs one manual save. Returns the missing in-folder texture that stopped a strict save, so the
    /// caller can ask the user; any other failure goes through the regular error dialog.</summary>
    private async Task<MissingModelDependencyException?> SaveProjectToAsync(EditorShellViewModel shell, string path,
        Guid document, bool upgrade, bool leaveMissingModelDependenciesEmpty)
    {
        MissingModelDependencyException? missing = null;
        await ExecuteAsync(EditorLocalization.Text("正在保存工程…"), async token =>
        {
            try
            {
                if (shell.Workspace.DocumentId != document || shell.Workspace.NeedsUpgradeCopy != upgrade)
                    throw EditorLocalization.InvalidOperation("Mda.Text.Project.StaleUpgrade");
                using var snapshot = shell.Workspace.CaptureManualSaveSnapshot(leaveMissingModelDependenciesEmpty, token);
                await Task.Run(() => shell.Workspace.SaveCaptured(path, snapshot, token, release: true), token);
                RememberOpenedOrSavedProject(path);
                shell.OperationStatus = EditorLocalization.Text(leaveMissingModelDependenciesEmpty
                    ? "Mda.Text.Project.SavedWithMissingTexturesEmpty"
                    : "工程已保存。");
            }
            catch (PmaSaveCommittedException error)
            {
                RememberOpenedOrSavedProject(path);
                shell.OperationStatus = EditorLocalization.Format("Mda.Text.Project.SavedCleanupFailed", error.InnerException?.Message ?? error.Message);
            }
            catch (IOException error) when (!leaveMissingModelDependenciesEmpty && MissingModelDependencyException.Find(error) is { } cause)
            {
                // Nothing was written; the caller asks whether to save anyway. Leave the activity as not
                // completed so declining that prompt does not show a success indicator.
                missing = cause;
                shell.MarkOperationCancelled();
                shell.OperationStatus = EditorLocalization.Text("Mda.Text.Project.NotSavedMissingTexture");
            }
        });
        return missing;
    }

    private async Task NewProjectAsync()
    {
        if (!await CheckUnsavedAsync() || _shell is null) return;
        _shell.CancelPendingScrub();
        _shell.Workspace.New(); _shell.CurrentFrame = 0; _shell.OperationStatus = EditorLocalization.Text("新建空工程。");
    }

    private async Task<bool> CheckUnsavedAsync(Action<string>? onSaved = null)
    {
        if (_shell is not { } shell || !CommitPendingInlineLighting()
            || !await CheckPoseDraftsAsync(preserveModelDrafts: true, preserveLoneLightDraft: shell.HasProject, includeSelfShadowDraft: true)) return false;
        if (!shell.Workspace.IsDirty && !shell.SceneInspector.HasLightDraft) return true;
        var document = shell.Workspace.DocumentId;
        int answer = await EditorDialogs.ChooseAsync(this, EditorLocalization.Text("保存更改"), EditorLocalization.Text("当前工程有尚未保存的更改。"), [EditorLocalization.Text("取消"), EditorLocalization.Text("不保存"), EditorLocalization.Text("保存")], primary: 2);
        if (answer == 0 || shell.Workspace.DocumentId != document) return false;
        if (answer == 1) return true;
        await SaveProjectAsync(false);
        if (shell.Workspace.DocumentId != document || shell.Workspace.IsDirty
            || shell.SceneInspector.HasLightDraft || shell.SceneInspector.HasAnySelfShadowDraft)
            return false;
        if (shell.Workspace.ProjectPath is { } saved) onSaved?.Invoke(saved);
        return true;
    }

    private async void CheckClosing(object? sender, WindowClosingEventArgs args)
    {
        if (_closingConfirmed || _shell is null) return;
        if (_shell.IsBusy || IsFileDropInProgress) { args.Cancel = true; _shell.OperationStatus = EditorLocalization.Text("操作进行中，请先取消或等待完成。"); return; }
        if (!CommitPendingInlineLighting()) { args.Cancel = true; return; }
        if (!_shell.Workspace.IsDirty && !_shell.SceneInspector.HasCameraDraft && !_shell.SceneInspector.HasLightDraft && !_shell.SceneInspector.HasAnySelfShadowDraft && !EditorNumericUpDown.HasInvalidInputs(this)
            && recoveryOwners.Count == 0 && reviewedRecoverySessions.Count == 0 && !_shell.HasAudioPlaybackOwner && Plugins is null) return;
        args.Cancel = true;
        if (_closingPrompt) return;
        _closingPrompt = true;
        try
        {
            if (await CheckUnsavedAsync())
            {
                await _shell.ReleaseAudioPlaybackAsync();
                await ReleasePluginsAsync();
                await CompleteRecoveryShutdownAsync(); _closingConfirmed = true; Close();
            }
        }
        catch (Exception error) { await ShowErrorAsync(error); }
        finally { _closingPrompt = false; }
    }
}