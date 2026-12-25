// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class EditorWindow
{
    private async Task<bool> OpenPmmAsync(string path, bool checkUnsavedBeforeAdopt = false)
    {
        if (_shell is not { } shell) return false;
        var document = shell.Workspace.DocumentId;
        PmmProjectImportPlan? plan = null;
        await ExecuteAsync(Text("正在检查模型资源…"), async token =>
            plan = await Task.Run(() => EditorProjectInterchange.PreparePmm(path, token: token), token));
        if (plan is null) return false;
        var classicEngine = shell.Workspace.RenderEngine as EditorClassicRenderEngine;
        var dialog = new EditorPmmImportWindow(plan, options: null, classic: classicEngine is not null, recentStore: _recentProjects);
        var confirmed = await dialog.ShowDialog<PmmProjectImportPlan?>(this);
        if (confirmed is null) return false;
        string? emmPath = null;
        if (classicEngine is not null)
        {
            int choice = await EditorDialogs.ChooseAsync(this, Text("Mda.Text.Classic.Import.EffectsTitle"),
                Text("Mda.Text.Classic.Import.EffectsPrompt"),
                [Text("Mda.Text.Classic.Import.ImplicitEffects"), Text("Mda.Text.Classic.Import.ChooseEmm"), Text("取消")],
                cancel: 2);
            if (choice == 1)
            {
                using var emmStartFolder = await TryGetStartLocationAsync(
                    EditorFilePickerHelpers.GetParentDirectory(path),
                    _recentProjects.Current.LastOpenDirectory,
                    _recentProjects.Current.LastProjectDirectory);
                var files = await PickOpenFilesAsync(new()
                {
                    Title = Text("Mda.Text.Classic.Import.ChooseEmm"), AllowMultiple = false,
                    SuggestedStartLocation = emmStartFolder,
                    FileTypeFilter = [new("EMM") { Patterns = ["*.emm"] }]
                });
                if (files.FirstOrDefault() is not { } selectedEmm) return false;
                emmPath = Path.GetFullPath(selectedEmm);
                RememberOpenDirectory(emmPath);
            }
            else if (choice != 0) return false;
        }
        if (!ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return false;
        if (checkUnsavedBeforeAdopt && (!await CheckUnsavedAsync()
            || !ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document)) return false;
        bool committed = false;
        await ExecuteAsync(Text("正在打开工程…"), async token =>
        {
            var assets = new EditorPmmAssetLoader();
            using var candidate = await Task.Run(() =>
            {
                var physics = EditorProjectWorkspace.CreatePhysicsProvider();
                if (classicEngine is null)
                    return EditorProjectInterchange.CreatePmmCandidate(confirmed, assets.Load,
                        physics, dialog.ImportOptions, token, displayNameOverrides: dialog.DisplayNameOverrides);
                ReadOnlyMemory<byte>? emmBytes = emmPath is null ? null
                    : EditorProjectInterchange.ReadPmmImportBytes(emmPath, 16L * 1024 * 1024, token);
                return EditorProjectInterchange.CreateClassicPmmCandidate(confirmed, assets.Load,
                    physics, classicEngine, dialog.ImportOptions, token, displayNameOverrides: dialog.DisplayNameOverrides,
                    emmBytes: emmBytes, absoluteEmmPath: emmPath);
            }, token);
            shell.Workspace.Adopt(candidate);
            // Busy suppresses the usual viewport refresh. Adopt the new parent owner before
            // restoring its saved local camera draft, which can refer to a different parent
            // than the authored key at the current frame.
            var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.Project = shell.Workspace.Session;
            shell.CurrentFrame = checked((int)confirmed.CurrentFrame);
            shell.Animation.RestoreSavedPoses(shell.Workspace.Motions, candidate.SavedPoses, shell.CurrentFrame);
            shell.SceneInspector.SetCameraDraft(candidate.SavedCamera);
            shell.SceneInspector.SetLightDraft(candidate.SavedLight);
            viewport.SetCameraPose(candidate.SavedCamera);
            shell.OperationStatus = string.Join(Environment.NewLine, candidate.Diagnostics);
            committed = true;
        });
        return committed;
    }

    private async Task<bool> EnsureMotionHeadersAsync(Guid? targetObjectId = null)
    {
        if (_shell is not { } shell) return false;
        var requirements = targetObjectId is { } objectId
            ? shell.Workspace.GetMotionHeaderRequirements(objectId)
            : shell.Workspace.GetMotionHeaderRequirements();
        foreach (var actor in requirements)
        {
            while (true)
            {
                var name = await EditorDialogs.PromptAsync(this, "VMD 模型头",
                    Format("模型“{0}”的完整名称无法写入 VMD 的 20 字节模型头。请填写一个较短的名称；模型名称与原文件保持不变。", actor.Model.Name));
                if (name is null) return false;
                try { shell.Workspace.SetMotionHeader(actor.ObjectId, name); break; }
                catch (ArgumentException error) { await ShowErrorAsync(error); if (error.ParamName != "header.modelName") return false; }
            }
        }
        return true;
    }

    private async void ImportPose(object? sender, RoutedEventArgs args) => await ImportPoseAsync(null);

    internal async Task<bool> ImportPoseAsync(string? requestedPath)
    {
        if (_shell is not { IsBusy: false } shell || shell.Browser.SelectedModel is not { } selected) return false;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        var document = shell.Workspace.DocumentId;
        var session = shell.Workspace.Session;
        if (session is null) return false;
        uint frame = (uint)shell.CurrentFrame;
        bool IsCurrent() => ReferenceEquals(_shell, shell) && shell.Workspace.DocumentId == document
            && ReferenceEquals(session, shell.Workspace.Session) && frame == (uint)shell.CurrentFrame
            && shell.Browser.SelectedModel is { } current && current.ObjectId == selected.ObjectId
            && ReferenceEquals(current.PmxModel, selected.PmxModel);
        SceneActorMotion? CurrentActor() =>
            shell.Workspace.Motions.SingleOrDefault(item => item.ObjectId == selected.ObjectId);
        var initial = CurrentActor();
        if (initial is null) return false;
        bool SameMotion() => IsCurrent() && ReferenceEquals(initial.Motion, CurrentActor()?.Motion);

        string? path = requestedPath;
        if (path is null)
        {
            using var startFolder = await TryGetStartLocationAsync(
                _recentProjects.Current.LastOpenDirectory, CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            if (!SameMotion()) return false;
            var files = await PickOpenFilesAsync(new()
            {
                Title = Text("导入姿态…"),
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
                FileTypeFilter = [new("VPD") { Patterns = ["*.vpd"] }]
            });
            path = files.FirstOrDefault();
        }
        if (path is null || !SameMotion()) return false;
        VmdMotion? preparedPose = null;
        await ExecuteAsync(Text("正在载入动作…"), async token =>
        {
            var prepared = await Task.Run(() => EditorVpdImport.Prepare(path, selected.PmxModel, frame, token), token);
            token.ThrowIfCancellationRequested();
            if (!SameMotion()) { shell.MarkOperationCancelled(); return; }
            var pose = await ChoosePoseEncodingAsync(prepared);
            token.ThrowIfCancellationRequested();
            if (pose is null || !SameMotion()) { shell.MarkOperationCancelled(); return; }
            preparedPose = pose;
        });
        if (preparedPose is not { } records || !SameMotion()) return false;
        if (!await CheckPoseDraftsAsync(targetIsCurrent: SameMotion))
        {
            if (shell.ActivityState != EditorActivityState.Failed) shell.MarkOperationCancelled();
            return false;
        }

        // Registering drafts may have replaced the motion. Prepare the import from that result.
        if (!IsCurrent() || CurrentActor() is not { } actor) return false;
        bool committed = false;
        try
        {
            await ExecuteAsync(Text("正在载入动作…"), async token =>
            {
                var staged = new MotionEditor(actor.Motion); var plan = staged.PrepareRegister(records);
                if (plan.Conflicts.Count != 0 && !await EditorDialogs.ConfirmAsync(this, "覆盖关键帧",
                    Format("目标位置已有 {0} 个关键帧。覆盖后可以撤销。", plan.Conflicts.Count), Text("覆盖")))
                { shell.MarkOperationCancelled(); return; }
                token.ThrowIfCancellationRequested();
                if (!IsCurrent() || !ReferenceEquals(actor.Motion, CurrentActor()?.Motion))
                { shell.MarkOperationCancelled(); return; }
                staged.Apply(plan, confirmOverwrite: true); shell.Workspace.CommitMotion(actor.ObjectId, staged.ExportMotion());
                RememberOpenDirectory(path);
                shell.OperationStatus = Format("Mda.Text.Ux.Io.PoseImported", Path.GetFileName(path));
                committed = true;
            });
        }
        catch (Exception error) { await ShowErrorAsync(error); }
        return committed;
    }

    private async Task<VmdMotion?> ChoosePoseEncodingAsync(EditorVpdImport prepared)
    {
        if (prepared.Alternative is not { } cp932) return prepared.Automatic;
        var utf8 = prepared.Automatic;
        string message = Format("Mda.Text.Vpd.EncodingPrompt",
            utf8?.BoneKeyframes.Count ?? 0, utf8?.MorphKeyframes.Count ?? 0, prepared.Utf8Example ?? "—",
            cp932.BoneKeyframes.Count, cp932.MorphKeyframes.Count, prepared.Cp932Example ?? "—");
        int choice = await EditorDialogs.ChooseAsync(this, Text("Mda.Text.Vpd.EncodingTitle"), message,
            utf8 is null ? [Text("取消"), "CP932"] : [Text("取消"), "UTF-8", "CP932"]);
        if (choice == 1) return utf8 ?? cp932;
        return choice == 2 && utf8 is not null ? cp932 : null;
    }

    private async void ImportSceneMotion(object? sender, RoutedEventArgs args)
        => await ImportMotionAsync(null, sceneOnly: true);

    private async void ExportSceneMotion(object? sender, RoutedEventArgs args)
        => await ExportSceneMotionAsync(null);

    internal async Task<bool> ExportSceneMotionAsync(string? requestedPath = null)
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell) return false;
        if (!await CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true)) return false;
        var session = shell.Workspace.Session!;
        var motion = session.CaptureAuthoredContent().SceneMotion?.Motion;
        if (motion is null || !EditorProjectInterchange.HasSceneKeys(motion))
        {
            await ShowErrorAsync(InvalidOperation("Mda.Text.SceneVmd.NoTracks"));
            return false;
        }
        if (motion.CameraKeyframes.Count > 0 && session.PmmControls?.HasRegisteredCameraParent == true
            && !await EditorDialogs.ConfirmAsync(this, Text("Mda.Text.SceneVmd.Export"),
                Text("Mda.Text.SceneVmd.ExportParent"), Text("Mda.Text.SceneVmd.UseLocal"))) return false;
        string? path = requestedPath;
        if (path is null)
        {
            using var startFolder = await TryGetStartLocationAsync(
                _recentProjects.Current.LastExportDirectory, CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            path = await PickSaveFileAsync(new()
            {
                Title = Text("Mda.Text.SceneVmd.Export"),
                DefaultExtension = "vmd",
                SuggestedFileName = "camera.vmd",
                SuggestedStartLocation = startFolder,
                ShowOverwritePrompt = true,
                FileTypeChoices = [new("VMD") { Patterns = ["*.vmd"] }]
            });
        }
        if (path is null || !ReferenceEquals(session, shell.Workspace.Session)
            || !ReferenceEquals(motion, session.CaptureAuthoredContent().SceneMotion?.Motion)) return false;
        bool exported = false;
        await ExecuteAsync(Text("Mda.Text.SceneVmd.Export"), async token =>
        {
            await Task.Run(() => EditorProjectInterchange.ExportSceneVmd(path, motion, token), token);
            RememberExportDirectory(path);
            shell.OperationStatus = Format("Mda.Text.Ux.Io.SceneMotionExported", Path.GetFileName(path));
            exported = true;
        });
        return exported;
    }

    private async void ExportMotion(object? sender, RoutedEventArgs args)
        => await ExportMotionAsync(null);

    internal async Task<bool> ExportMotionAsync(string? requestedPath = null)
    {
        if (_shell is not { IsBusy: false } shell || shell.Browser.SelectedModel is not { } selected) return false;
        if (!await CheckPoseDraftsAsync() || !await EnsureMotionHeadersAsync(selected.ObjectId)) return false;
        string? path = requestedPath;
        if (path is null)
        {
            using var startFolder = await TryGetStartLocationAsync(
                _recentProjects.Current.LastExportDirectory, CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            path = await PickSaveFileAsync(new()
            {
                Title = Text("导出动作…"),
                DefaultExtension = "vmd",
                SuggestedFileName = EditorFilePickerHelpers.BuildSuggestedFileName(selected.Name, ".vmd", "motion"),
                SuggestedStartLocation = startFolder,
                ShowOverwritePrompt = true,
                FileTypeChoices = [new("VMD") { Patterns = ["*.vmd"] }]
            });
        }
        if (path is null) return false;
        bool exported = false;
        await ExecuteAsync(Text("正在导出…"), async token =>
        {
            await Task.Run(() =>
            {
                var actor = shell.Workspace.Motions.Single(value => value.ObjectId == selected.ObjectId);
                EditorProjectInterchange.ExportVmd(path, actor.Motion, actor.Asset?.AnsiCodePage ?? actor.BindingMetadata?.AnsiCodePage ?? 932, token: token);
            }, token);
            RememberExportDirectory(path);
            shell.OperationStatus = Format("Mda.Text.Ux.Io.MotionExported", Path.GetFileName(path));
            exported = true;
        });
        return exported;
    }

    private async void ExportPose(object? sender, RoutedEventArgs args)
        => await ExportPoseAsync(null);

    internal async Task<bool> ExportPoseAsync(string? requestedPath = null)
    {
        if (_shell is not { IsBusy: false } shell || shell.Browser.SelectedModel is not { } selected) return false;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        string? path = requestedPath;
        if (path is null)
        {
            using var startFolder = await TryGetStartLocationAsync(
                _recentProjects.Current.LastExportDirectory, CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            path = await PickSaveFileAsync(new()
            {
                Title = Text("导出姿态…"),
                DefaultExtension = "vpd",
                SuggestedFileName = EditorFilePickerHelpers.BuildSuggestedFileName(selected.Name, ".vpd", "pose"),
                SuggestedStartLocation = startFolder,
                ShowOverwritePrompt = true,
                FileTypeChoices = [new("VPD") { Patterns = ["*.vpd"] }]
            });
        }
        if (path is null) return false;
        bool exported = false;
        try
        {
            var actor = shell.Workspace.Motions.Single(value => value.ObjectId == selected.ObjectId);
            var pose = shell.Animation.CaptureLocalPose(actor, shell.CurrentFrame);
            await ExecuteAsync(Text("正在导出…"), async token =>
            {
                await Task.Run(() => EditorProjectInterchange.ExportVpd(path,
                    actor.Model, pose.Bones, pose.MorphWeights, Path.GetFileName(selected.SourcePath), token: token), token);
                RememberExportDirectory(path);
                shell.OperationStatus = Format("Mda.Text.Ux.Io.PoseExported", Path.GetFileName(path));
                exported = true;
            });
        }
        catch (Exception error) { await ShowErrorAsync(error); }
        return exported;
    }

    internal async Task ConvertProjectCopyAsync()
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell) return;
        var workspace = shell.Workspace;
        string extension = workspace.ConversionFormat.Extension;
        string suggestedFileName = EditorFilePickerHelpers.BuildSuggestedProjectFileName(
            workspace.ProjectPath, workspace.UpgradeSourcePath, extension, Text("未命名工程.pma"));
        string path;
        while (true)
        {
            using var startFolder = await TryGetStartLocationAsync(
                CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            string? selected = await PickSaveFileAsync(new()
            {
                Title = shell.ConvertProjectLabel, DefaultExtension = extension[1..],
                SuggestedFileName = suggestedFileName, SuggestedStartLocation = startFolder, ShowOverwritePrompt = false,
                FileTypeChoices = [new(Text("MDA 便携工程")) { Patterns = ["*" + extension] }]
            });
            if (selected is null) return;
            if (!File.Exists(selected) && !Directory.Exists(selected)) { path = selected; break; }
            if (!await EditorDialogs.ConfirmAsync(this, shell.ConvertProjectLabel, Text("Mda.Text.Project.ConversionNewFile"),
                Text("Mda.Text.Project.ChooseAnotherName"))) return;
        }
        if (!CommitPendingInlineLighting() || !await CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true) || !await EnsureMotionHeadersAsync()) return;
        shell.SynchronizePendingScrub();
        await ExecuteAsync(Text("Mda.Text.Project.Converting"), async token =>
        {
            try
            {
                var report = await workspace.ExportConvertedCopyAsync(path, token, cancellation =>
                    Dispatcher.UIThread.InvokeAsync(() => SelectConversionToonsAsync(cancellation)).GetAwaiter().GetResult());
                RememberProjectDirectory(path);
                string status = Format(workspace.ConversionFormat == EditorProjectFormat.Classic
                    ? "Mda.Text.Project.ClassicCopyCreated" : "Mda.Text.Project.ModernCopyCreated", Path.GetFileName(path));
                if (report.RestoredArchive) status += " " + Text("Mda.Text.Project.RestoredArchive");
                if (report.DeferredArchive) status += " " + Text("Mda.Text.Project.DeferredArchive");
                if (report.OmittedLights > 0 || report.OmittedGroups > 0 || report.OmittedLightingSettings
                    || report.OmittedModelPurposes > 0 || report.OmittedExtensions.Count > 0 || report.OmittedResources.Count > 0)
                    status += " " + Text("Mda.Text.Project.InactiveArchive");
                shell.OperationStatus = status;
            }
            catch (PmaSaveCommittedException error) when (StringComparer.OrdinalIgnoreCase.Equals(error.DestinationPath, Path.GetFullPath(path)))
            {
                RememberProjectDirectory(path);
                shell.OperationStatus = Format("Mda.Text.Project.SavedCleanupFailed", error.InnerException?.Message ?? error.Message);
            }
        });
    }

    private async Task<IReadOnlyList<EditorClassicToonResources.Resource>> SelectConversionToonsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (await EditorDialogs.ConfirmAsync(this, Text("Mda.Text.Classic.Resources.Title"),
            Text("Mda.Text.Project.ConversionToonSource"), Text("Mda.Text.Classic.Resources.ChooseLocal")))
        {
            var selected = await EditorClassicToonResourcePicker.SelectAsync(this, token);
            if (selected is not null) return selected.Entries;
        }
        throw new OperationCanceledException(token);
    }

    private async void SavePmm(object? sender, RoutedEventArgs args)
        => await SavePmmAsync(null);

    internal async Task<bool> SavePmmAsync(string? requestedPath = null)
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell || !await CheckPoseDraftsAsync(includeSelfShadowDraft: true)) return false;
        shell.StopPlayback(); shell.CancelPendingScrub(); shell.Workspace.Session!.Seek(shell.CurrentFrame);
        var options = new PmmSessionExportOptions();
        var report = EditorProjectInterchange.InspectPmmExport(shell.Workspace.Session, options);
        if (report.Issues.Any(issue => issue.Code == "pmm-name-encoding"))
        {
            int choice = await EditorDialogs.ChooseAsync(this, Text("工程文字编码"),
                Text("模型名称或路径无法按 CP932（日文）保存。可选择 CP936（中文）重试，名称与原文件保持不变。"),
                [Text("取消"), Text("使用 CP936 重试")], primary: 1);
            if (choice != 1) return false;
            options = new() { AnsiCodePage = 936 };
            report = EditorProjectInterchange.InspectPmmExport(shell.Workspace.Session, options);
        }
        if (!report.CanExport) { await ShowErrorAsync(new PmaPmmExportException(report)); return false; }
        string? path = requestedPath;
        if (path is null)
        {
            using var startFolder = await TryGetStartLocationAsync(
                CurrentProjectDirectory, _recentProjects.Current.LastExportDirectory, _recentProjects.Current.LastProjectDirectory);
            path = await PickSaveFileAsync(new()
            {
                Title = Text("保存为 PMM…"),
                DefaultExtension = "pmm",
                SuggestedFileName = EditorFilePickerHelpers.BuildSuggestedProjectFileName(
                    shell.Workspace.ProjectPath, shell.Workspace.UpgradeSourcePath, ".pmm", Text("未命名工程.pma")),
                SuggestedStartLocation = startFolder,
                ShowOverwritePrompt = true,
                FileTypeChoices = [new("PMM") { Patterns = ["*.pmm"] }]
            });
        }
        if (path is null) return false;
        bool saved = false;
        await ExecuteAsync(Text("正在保存工程…"), async token =>
        {
            await Task.Run(() => EditorProjectInterchange.ExportPmm(path, shell.Workspace.Session, options, token), token);
            RememberExportDirectory(path);
            shell.OperationStatus = Format("Mda.Text.Ux.Io.PmmSaved", Path.GetFileName(path));
            saved = true;
        });
        return saved;
    }
}
