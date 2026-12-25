// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class EditorWindow
{
    private EditorLightViewportController? lightController;
    private EditorBoneViewportController? boneController;
    internal Func<EditorPreviewRuntimeInfo, bool, CancellationToken, Task<EditorPreviewCapabilities>>? PreviewCapabilitiesQueryOverride { get; set; }
    internal Task StartupPreviewMigrationTask => _startupPreviewMigrationTask;

    private async void OpenRigSettings(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || shell.Browser.SelectedModel is not { } selected) return;
        if (!await CheckPoseDraftsAsync()) return;
        shell.StopPlayback();
        try
        {
            shell.CancelPendingScrub(); var session = shell.Workspace.Session!; session.Seek(shell.CurrentFrame);
            var dialog = new EditorRigSettingsWindow(shell.Workspace, selected.ObjectId, shell.Browser.SelectedBoneIndex)
            { ConfirmOverwriteAsync = plan => EditorDialogs.ConfirmAsync(this, Text("覆盖关键帧"),
                Format("目标位置已有 {0} 个关键帧。覆盖后可以撤销。", plan.Conflicts.Count), Text("覆盖")) };
            var draft = await dialog.ShowDialog<EditorRigSettingsDraft?>(this);
            if (draft is not null && ReferenceEquals(session, shell.Workspace.Session)) shell.Workspace.ApplyRigSettings(draft);
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }

    private async void ShowAbout(object? sender, RoutedEventArgs args) =>
        await new EditorAboutWindow().ShowDialog(this);
    internal static (string Title, string Body) BuildShortcutsGuide() => (
        Text("Mda.Text.b6e77060db53"),
        string.Join('\n',
            "Ctrl+N — " + Text("新建工程"),
            "Ctrl+O — " + Text("打开工程…"),
            "Ctrl+S — " + Text("保存工程"),
            "Ctrl+Shift+S — " + Text("另存为…"),
            "Ctrl+Z / Ctrl+Y — " + Text("撤销") + " / " + Text("重做"),
            Text("Mda.Text.Shortcuts.RegisterKeyframe"),
            Text("Mda.Text.Shortcuts.Playback"),
            Text("Mda.Text.Shortcuts.Timeline"),
            Text("Mda.Text.Ux.Shortcuts.Gizmo"),
            Text("Mda.Text.Shortcuts.Keyframes"),
            Text("Mda.Text.Shortcuts.ViewportMouse"),
            Text("Mda.Text.Shortcuts.CameraPilot"),
            Text("Mda.Text.Shortcuts.TimelineEscape"),
            Text("Mda.Text.Shortcuts.ClassicEffects"),
            Text("Mda.Text.Shortcuts.Slider")));

    private async void ShowShortcuts(object? sender, RoutedEventArgs args)
    {
        var (title, body) = BuildShortcutsGuide();
        await EditorDialogs.ChooseAsync(this, title, body, [Text("关闭")]);
    }

    private async void OpenPreviewSettings(object? sender, RoutedEventArgs args) => await OpenPreviewSettingsAsync(this);

    private EditorPreviewRuntimeInfo CapturePreviewRuntimeInfo()
    {
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        double scaling = TopLevel.GetTopLevel(viewport)?.RenderScaling ?? 1;
        int width = Math.Clamp((int)Math.Ceiling(viewport.Bounds.Width * scaling),
            EditorPreviewCapabilities.MinDisplayDimension, EditorPreviewCapabilities.MaxDisplayDimension);
        int height = Math.Clamp((int)Math.Ceiling(viewport.Bounds.Height * scaling),
            EditorPreviewCapabilities.MinDisplayDimension, EditorPreviewCapabilities.MaxDisplayDimension);
        ulong? budget = viewport.AdapterLuid != 0
            ? EditorPreviewCapabilities.QueryLocalVideoMemoryBudget(viewport.AdapterLuid, viewport.IsWarp)
            : null;
        return new(viewport.AdapterName, viewport.IsWarp, width, height, viewport.Statistics, budget);
    }

    private async Task OpenPreviewSettingsAsync(Window owner)
    {
        if (_shell is not { IsBusy: false } shell) return;
        shell.StopPlayback();
        if (!owner.IsVisible) return;
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        var runtime = CapturePreviewRuntimeInfo();
        bool isClassic = !EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine);
        var cached = ObservedPreviewCapabilities(runtime);
        ViewQualityOptions? GetExportQuality()
        {
            var draft = shell.OutputSettings ?? (_persistPreferences ? EditorPreferences.LoadOutputSettings(out _) : null);
            var quality = draft?.Preset.Export.Quality ?? EditorRenderEngineOptions.DefaultExportQuality(shell.Workspace.RenderEngine);
            return EditorRenderEngineOptions.ResolveExportAa(shell.Workspace, draft, quality);
        }
        void CopyToExportQuality(ViewQualityOptions previewQuality)
            => CopyPreviewQualityToExport(shell, previewQuality, _persistPreferences, isClassic);
        var (inheritedAa, inheritedSpatial) = CaptureInheritedSceneQuality(shell.Workspace.Session);
        var viewModel = new EditorPreviewSettingsViewModel(
            viewport.Quality,
            cached,
            runtime,
            capabilitiesPending: cached is null,
            isClassicEngine: isClassic,
            customPresetsPath: null,
            getExportQuality: GetExportQuality,
            copyToExportQuality: CopyToExportQuality,
            persistCustomPresets: _persistPreferences,
            hasPhysicalStageMaterial: HasPhysicalStageMaterial(shell.Workspace.Session),
            previewMigration: isClassic ? null : _previewQualityMigration)
        {
            InheritedAntialiasing = inheritedAa,
            InheritedSpatialSamples = inheritedSpatial
        };
        var dialog = new EditorPreviewSettingsWindow(viewModel,
            (forceRefresh, token) => QueryPreviewCapabilitiesAsync(runtime, forceRefresh, token))
        {
            CapabilitiesCacheMode = PreviewCapabilitiesQueryOverride is not null
                ? PreviewCapabilitiesWindowCacheMode.Disabled
                : PreviewCapabilitiesWindowCacheMode.CacheFallbackFailuresOnly
        };
        var quality = await dialog.ShowDialog<ViewQualityOptions?>(owner);
        if (quality is null)
        {
            RefreshPhysicalStageConflictBanner();
            return;
        }
        try
        {
            if (_persistPreferences && !isClassic)
            {
                EditorPreferences.SavePreviewQuality(quality);
                ClearPreviewQualityMigration();
            }
            else if (!isClassic)
            {
                ClearPreviewQualityMigration();
            }
            ApplyPreviewQuality(viewport, quality);
        }
        catch (Exception error) { await ShowErrorAsync(error, owner); }
    }

    internal static void CopyPreviewQualityToExport(
        EditorShellViewModel shell,
        ViewQualityOptions previewQuality,
        bool persistPreferences,
        bool isClassic,
        string? outputSettingsPath = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(previewQuality);
        var exportQuality = StripPreviewOnlyForExport(previewQuality);
        exportQuality.Validate();
        var baseDraft = shell.OutputSettings ?? (persistPreferences ? EditorPreferences.LoadOutputSettings(out _, outputSettingsPath) : null);
        if (baseDraft is null)
        {
            if (!shell.CreateOutputSettingsViewModel().TryCreate(out baseDraft) || baseDraft is null)
                throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Preview.ExportCopyUnavailable"));
        }
        var nextExport = baseDraft.Preset.Export with { Quality = exportQuality };
        var nextPreset = new ViewOutputPresetDefinition(baseDraft.Preset.StableId, baseDraft.Preset.Name,
            baseDraft.Preset.Preview, nextExport, baseDraft.Preset.Encoding, baseDraft.Preset.SchemaVersion);
        var nextRequest = baseDraft.Request with { Quality = exportQuality };
        nextRequest.Validate();
        var updatedDraft = baseDraft with { Preset = nextPreset, Request = nextRequest, AutomaticAntialiasing = false };
        updatedDraft.Validate();
        if (persistPreferences && !isClassic)
            EditorPreferences.SaveOutputSettings(updatedDraft, outputSettingsPath);
        shell.ApplyOutputSettings(updatedDraft);
    }

    private static ViewQualityOptions StripPreviewOnlyForExport(ViewQualityOptions quality)
    {
        var gi = quality.Gi is { PreviewAcceleration: true } g ? g with { PreviewAcceleration = false } : quality.Gi;
        var pt = quality.PathTracing is { } p ? p.StripRuntimeState() : null;
        return quality with { Gi = gi, PathTracing = pt };
    }

    internal void ApplyPreviewQuality(EditorViewportHost viewport, ViewQualityOptions quality)
    {
        _shell?.BeginPreviewAttempt();
        viewport.Quality = quality;
        if (viewport.HasRendererError) viewport.RestartRenderer();
        RefreshPhysicalStageConflictBanner();
    }

    internal static bool HasPhysicalStageMaterial(SceneProjectSession? session)
    {
        if (session is null || session.IsFaulted)
            return false;
        var frame = session.Frame;
        int count = Math.Min(frame.Materials.Count, frame.Surface.Snapshot.Materials.Count);
        for (int i = 0; i < count; i++)
        {
            if (frame.Materials[i].PhysicalStage
                && frame.Materials[i].SurfaceEnabled
                && frame.Surface.Snapshot.Materials[i].IndexCount > 0)
            {
                return true;
            }
        }
        return false;
    }

    internal static (global::Yukiori.Core.FrameAntialiasing? Antialiasing, int? SpatialSamples) CaptureInheritedSceneQuality(SceneProjectSession? session)
    {
        if (session is null || session.IsFaulted)
            return (null, null);
        var options = session.Frame.Options;
        return (options?.Antialiasing, options?.SpatialSamples);
    }

    private PhysicalStageConflictEvaluation EvaluateWindowPhysicalStageConflict()
    {
        if (_shell is not { } shell || !EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine))
            return new(false, false, PhysicalStageConflictReasonKind.None, false);
        bool hasPhysicalStage = HasPhysicalStageMaterial(shell.Workspace.Session);
        if (!hasPhysicalStage)
            return new(false, false, PhysicalStageConflictReasonKind.None, false);
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport");
        if (viewport is null)
            return new(false, false, PhysicalStageConflictReasonKind.None, false);
        // Unknown does not report a device failure. A completed failure remains unavailable
        // even when the preview dialog was closed without applying quality settings.
        bool ptAvailable = ObservedPreviewCapabilities(viewport.AdapterName)?.PathTracingSoftwareAvailability
            != EditorCapabilityAvailability.Unavailable;
        var (inheritedAa, inheritedSpatial) = CaptureInheritedSceneQuality(shell.Workspace.Session);
        return ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            viewport.Quality, hasPhysicalStage, ptAvailable, inheritedAa, inheritedSpatial);
    }

    // Resolution-independent lookup retained for adapter-level GI/PT checks
    // (EvaluateWindowPhysicalStageConflict and OpenOutputSettings).
    private EditorPreviewCapabilities? ObservedPreviewCapabilities(string? adapterName)
        => PreviewCapabilitiesQueryOverride is not null
            ? (_overrideCachedCapabilities is { } cached && MatchesOverrideAdapter(cached, adapterName)
                ? cached.Capabilities : null)
            : EditorPreviewCapabilities.TryGetCached(EditorOptionalRuntimePaths.Resolve(), adapterName, out var capabilities)
                ? capabilities : null;

    private EditorPreviewCapabilities? ObservedPreviewCapabilities(EditorPreviewRuntimeInfo runtime)
        => PreviewCapabilitiesQueryOverride is not null
            ? (_overrideCachedCapabilities is { } cached
                && cached.Width == runtime.Width
                && cached.Height == runtime.Height
                && MatchesOverrideAdapter(cached, runtime.AdapterName)
                ? cached.Capabilities : null)
            : EditorPreviewCapabilities.TryGetCached(EditorOptionalRuntimePaths.Resolve(), runtime.AdapterName, runtime.Width, runtime.Height, out var capabilities)
                ? capabilities : null;

    private static bool MatchesOverrideAdapter(
        (EditorPreviewCapabilities Capabilities, string RequestedAdapter, string? ObservedAdapter, int Width, int Height) cached,
        string? adapterName)
    {
        string normalized = EditorPreviewCapabilities.NormalizeAdapterName(adapterName);
        return normalized == cached.RequestedAdapter
            || (cached.ObservedAdapter is not null && normalized == cached.ObservedAdapter);
    }

    private async Task<EditorPreviewCapabilities> QueryPreviewCapabilitiesAsync(
        EditorPreviewRuntimeInfo runtime, bool forceRefresh, CancellationToken token)
    {
        if (PreviewCapabilitiesQueryOverride is { } queryOverride)
        {
            if (!forceRefresh && _overrideCachedCapabilities is { } cachedOverride
                && cachedOverride.Width == runtime.Width
                && cachedOverride.Height == runtime.Height
                && MatchesOverrideAdapter(cachedOverride, runtime.AdapterName))
                return cachedOverride.Capabilities;
            var resolved = await queryOverride(runtime, forceRefresh, token);
            if (!token.IsCancellationRequested)
            {
                _overrideCachedCapabilities = (
                    resolved,
                    EditorPreviewCapabilities.NormalizeAdapterName(runtime.AdapterName),
                    string.IsNullOrWhiteSpace(resolved.AdapterName)
                        ? null
                        : EditorPreviewCapabilities.NormalizeAdapterName(resolved.AdapterName),
                    runtime.Width,
                    runtime.Height);
            }
            return resolved;
        }
        return await Task.Run(() =>
            EditorPreviewCapabilities.QueryInstalledCached(runtime.Width, runtime.Height, runtime.AdapterName, forceRefresh, token), token);
    }

    private void ClearPreviewQualityMigration()
    {
        _previewQualityMigration = ViewOutputPresetMigrationInfo.None;
        CancelStartupPreviewMigrationProbe();
    }

    private void CancelStartupPreviewMigrationProbe()
    {
        var cts = Interlocked.Exchange(ref _startupPreviewMigrationProbeCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    private void BeginStartupRetiredDlssFallback(
        EditorViewportHost viewport,
        EditorShellViewModel shell,
        ViewQualityOptions loadedQuality,
        ViewOutputPresetMigrationInfo previewMigration)
    {
        var runtime = CapturePreviewRuntimeInfo();
        if (ObservedPreviewCapabilities(runtime) is { } cached)
        {
            ApplyStartupRetiredDlssFallback(viewport, shell, loadedQuality, previewMigration, cached);
            _startupPreviewMigrationTask = Task.CompletedTask;
            return;
        }
        CancelStartupPreviewMigrationProbe();
        var cts = new CancellationTokenSource();
        _startupPreviewMigrationProbeCts = cts;
        _startupPreviewMigrationTask = ProbeStartupRetiredDlssFallbackAsync(viewport, shell, loadedQuality, previewMigration, runtime, cts);
    }

    private async Task ProbeStartupRetiredDlssFallbackAsync(
        EditorViewportHost viewport,
        EditorShellViewModel shell,
        ViewQualityOptions loadedQuality,
        ViewOutputPresetMigrationInfo previewMigration,
        EditorPreviewRuntimeInfo runtime,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var capabilities = await QueryPreviewCapabilitiesAsync(runtime, forceRefresh: false, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_startupPreviewMigrationProbeCts, cts))
                return;
            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplyStartupRetiredDlssFallback(viewport, shell, loadedQuality, previewMigration, capabilities);
                return;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || !ReferenceEquals(_startupPreviewMigrationProbeCts, cts))
                    return;
                ApplyStartupRetiredDlssFallback(viewport, shell, loadedQuality, previewMigration, capabilities);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    private void ApplyStartupRetiredDlssFallback(
        EditorViewportHost viewport,
        EditorShellViewModel shell,
        ViewQualityOptions loadedQuality,
        ViewOutputPresetMigrationInfo previewMigration,
        EditorPreviewCapabilities capabilities)
    {
        if (!ReferenceEquals(_shell, shell) || !_previewQualityMigration.RetiredDlssInPreview)
            return;
        if (viewport.Quality != loadedQuality)
            return;
        var fallback = EditorPreferences.ResolveRetiredDlssFallback(loadedQuality, previewMigration, capabilities, out _);
        if (fallback != viewport.Quality)
        {
            viewport.Quality = fallback;
            RefreshPhysicalStageConflictBanner();
        }
    }

    private void RefreshPhysicalStageConflictBanner()
    {
        if (this.FindControl<Border>("PhysicalStageConflictBanner") is not { } banner) return;
        var eval = EvaluateWindowPhysicalStageConflict();
        banner.IsVisible = eval.HasConflict;
        if (!eval.HasConflict) return;
        if (this.FindControl<TextBlock>("PhysicalStageConflictText") is { } text)
            text.Text = Text(eval.LocalizationKey ?? eval.DefaultMessage ?? "");
        if (this.FindControl<Button>("PhysicalStageConflictFixButton") is { } button)
            button.IsVisible = eval.CanAutoResolveByDisablingIncompatibleFeatures;
    }

    private async void ResolvePhysicalStageConflictClicked(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { } shell) return;
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        var eval = EvaluateWindowPhysicalStageConflict();
        if (!eval.HasConflict || !eval.CanAutoResolveByDisablingIncompatibleFeatures) return;
        var resolved = eval.CreateResolvedQuality(viewport.Quality);
        try
        {
            if (_persistPreferences && EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine))
            {
                EditorPreferences.SavePreviewQuality(resolved);
                ClearPreviewQualityMigration();
            }
            ApplyPreviewQuality(viewport, resolved);
        }
        catch (Exception error)
        {
            await ShowErrorAsync(error, this);
        }
    }

    private SceneProjectRenderSnapshot CaptureEditorSnapshot(IReadOnlyList<Yukiori.Application.SceneObjectRenderRequest> requests)
    {
        var shell = _shell!;
        requests = boneController?.SnapshotRequests(requests) ?? requests;
        try
        {
            var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
            return shell.PosePreview.TryGetOrRequest(shell.Workspace.Session, shell.Animation, requests,
                viewport.RequestRender, error => shell.ReportActivityFailure(error, previewUnavailable: true),
                interactive: viewport.BoneController?.IsDragging == true,
                prewarm: !shell.IsPlaying && shell.Animation.IsBoneSelected)
                ?? shell.Workspace.Session!.CaptureRenderSnapshot(requests);
        }
        catch (Exception error)
        {
            shell.ReportActivityFailure(error, previewUnavailable: true);
            return shell.Workspace.Session!.CaptureRenderSnapshot(requests);
        }
    }

    private void InitializeLightController(EditorShellViewModel shell)
    {
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        lightController = new(shell.Workspace, CommitViewportLighting, viewport.RequestRender, shell.SupportsModernLightingWorkspace)
        { SelectionActivated = id => shell.ViewportPickedLightId = id };
        InitializeLightHelperTools(shell);
        if (boneController is not null) boneController.Changed -= BoneToolsChanged;
        boneController = new(shell, viewport.RequestRender)
        { ShowBones = this.FindControl<ToggleButton>("BoneGuidesToggle")!.IsChecked == true };
        boneController.Changed += BoneToolsChanged;
        viewport.BoneController = boneController;
        viewport.LightController = lightController;
        viewport.FrameDecorator = frame => boneController.DecorateFrame(lightController.DecorateFrame(frame), publishPicking: false,
            lightDragging: lightController.IsDragging || viewport.MainLightViewport?.IsDragging == true);
        SynchronizeBoneTools();
        InitializeLightingInspector(shell);
    }

    private void ToggleBoneGuides(object? sender, RoutedEventArgs args)
    { if (boneController is not null) boneController.ShowBones = (sender as ToggleButton)?.IsChecked == true; }
    private void ToggleSelectionBounds(object? sender, RoutedEventArgs args)
    { if (boneController is not null) boneController.ShowSelectionBounds = (sender as ToggleButton)?.IsChecked == true; }
    private void SelectBoneSelection(object? sender, RoutedEventArgs args)
    { if (!LeaveLightContext()) return; if (boneController is not null) boneController.IsManipulationEnabled = false; SynchronizeBoneTools(); }
    private void SelectBoneMove(object? sender, RoutedEventArgs args)
    { if (!LeaveLightContext()) return; if (boneController is not null) { boneController.IsManipulationEnabled = true; boneController.RotateHandle = false; } SynchronizeBoneTools(); }
    private void ToggleBoneRotation(object? sender, RoutedEventArgs args)
    { if (!LeaveLightContext()) return; if (boneController is not null) { boneController.IsManipulationEnabled = true; boneController.RotateHandle = true; } SynchronizeBoneTools(); }
    private void ToggleBoneSpace(object? sender, RoutedEventArgs args)
    {
        if (boneController is not null)
            boneController.EditingSpace = BoneSpaceToggle.IsChecked == true ? BoneEditingSpace.Global : BoneEditingSpace.Local;
    }

    private void BoneToolsChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess()) SynchronizeBoneTools();
        else Dispatcher.UIThread.Post(SynchronizeBoneTools);
    }
    private void SynchronizeBoneTools()
    {
        if (boneController is not { } controller) return;
        this.FindControl<ToggleButton>("BoneGuidesToggle")!.IsChecked = controller.ShowBones;
        BoneSpaceToggle.IsChecked = controller.EditingSpace == BoneEditingSpace.Global;
        this.FindControl<ToggleButton>("BoneSelectMode")!.IsChecked = !controller.IsManipulationEnabled;
        this.FindControl<ToggleButton>("BoneMoveMode")!.IsChecked = controller.IsManipulationEnabled && !controller.RotateHandle;
        this.FindControl<ToggleButton>("BoneRotateMode")!.IsChecked = controller.IsManipulationEnabled && controller.RotateHandle;
    }

    private async void OpenInterpolation(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false, IsPlaying: false } shell) return;
        try
        {
            if (shell.SceneSelectionIndex == 1 && shell.Workspace.Session?.CaptureAuthoredContent().SceneMotion is { } scene)
            {
                uint frame = (uint)shell.CurrentFrame;
                if (!scene.Motion.CameraKeyframes.Any(key => key.Frame == frame)) return;
                var draft = await new EditorInterpolationWindow(EditorInterpolationViewModel.ForCamera(scene.Motion, [frame])).ShowDialog<EditorInterpolationDraft?>(this);
                if (draft is not null && ReferenceEquals(scene, shell.Workspace.Session?.CaptureAuthoredContent().SceneMotion))
                    shell.Workspace.CommitSceneMotion(draft.ApplyTo(scene.Motion));
                return;
            }
            if (!shell.IsAnimationInspector || shell.Browser.SelectedModel is not { } selected) return;
            var actor = shell.Workspace.Motions.Single(item => item.ObjectId == selected.ObjectId);
            var selection = shell.Animation.SelectedKeyframes.Where(key => key.Kind == KeyframeTrackKind.Bone).ToArray();
            if (selection.Length == 0) { shell.OperationStatus = Text("请选择一个骨骼关键帧。"); return; }
            // The dialog must never edit keys the current row projection hides without the user
            // explicitly seeing them: require the explicit All tracks view instead.
            if (shell.Animation.HasHiddenSelectedBoneKeyframes)
            { shell.OperationStatus = Text("Mda.Text.Context.Timeline.InterpolationBlocked"); return; }
            var result = await new EditorInterpolationWindow(new(actor.Motion, selection)).ShowDialog<EditorInterpolationDraft?>(this);
            if (result is not null && ReferenceEquals(actor.Motion, shell.Workspace.Motions.FirstOrDefault(item => item.ObjectId == actor.ObjectId)?.Motion))
                shell.Workspace.CommitMotion(actor.ObjectId, result.ApplyTo(actor.Motion));
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }

    private async void MoveTimelineKeys(object? sender, TimelineKeysMoveRequestedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || args.FrameDelta == 0 || args.Selection.Count == 0) return;
        shell.Animation.SelectTimelineKeys(args.Selection);
        long target = args.Selection.Min(key => (long)key.Frame) + args.FrameDelta;
        if (target < 0 || target > int.MaxValue) return;
        shell.Animation.MoveTargetFrame = (int)target;
        await shell.Animation.MoveKeyframesAsync();
    }
}
