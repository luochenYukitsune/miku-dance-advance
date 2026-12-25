// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using System.ComponentModel;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Yukiori.Application;
using Mda.App.Controls;
using Yukiori.Core;
using Yukiori.ViewOutput;

namespace Mda.App;

public partial class EditorWindow : Window
{
    private EditorShellViewModel? _shell;
    private bool _outputSettingsOpen;
    private CancellationTokenSource? _operationCancellation;
    private readonly bool _persistPreferences;
    private readonly bool _recoveryEnabled;
    private EditorPreferences _preferences = new();
    private bool _applyingPreferences;
    private long _mappedRevision = -1;
    private long _mappedBindingRevision = -1;
    private SceneProjectSession? _mappedSession;
    private ViewOutputPresetMigrationInfo _previewQualityMigration = ViewOutputPresetMigrationInfo.None;
    private CancellationTokenSource? _startupPreviewMigrationProbeCts;
    private Task _startupPreviewMigrationTask = Task.CompletedTask;
    private (EditorPreviewCapabilities Capabilities, string RequestedAdapter, string? ObservedAdapter, int Width, int Height)? _overrideCachedCapabilities;

    public EditorWindow() : this(true) { }
    public EditorWindow(bool persistPreferences) : this(persistPreferences, null, null) { }
    internal EditorWindow(bool persistPreferences, EditorPreferences? initialPreferences)
        : this(persistPreferences, initialPreferences, null) { }
    internal EditorWindow(bool persistPreferences, EditorPreferences? initialPreferences, string? workspaceLayoutPath)
    {
        _persistPreferences = persistPreferences;
        _recoveryEnabled = persistPreferences || initialPreferences is not null;
        if (initialPreferences is not null) _preferences = initialPreferences;
        else if (persistPreferences) _preferences = EditorPreferences.Load();
        EditorLocalization.SetLanguage(_preferences.Language);
        InitializeComponent();
        var trackLightRow = this.FindControl<ListBoxItem>("OutlineTrackLight")!;
        trackLightRow.AddHandler(PointerPressedEvent, SelectTrackLight, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        trackLightRow.KeyDown += (_, args) =>
        {
            if (args.Key is Key.Enter or Key.Space) { ActivateTrackLight(); args.Handled = true; }
        };
        InitializeAnimationDock();
        InitializeWorkspaces(workspaceLayoutPath);
        this.FindControl<Expander>("MainLightSection")!.PropertyChanged += (_, args) =>
        {
            if (args.Property == Expander.IsExpandedProperty) RefreshLightingInspector();
        };
        InitializeFileDrop();
        InitializeRecentProjects();
        InitializeClassicEffects();
        var modelBrowser = this.FindControl<EditorModelBrowser>("ModelBrowserSurface")!;
        modelBrowser.OpenModelPropertiesRequested += (_, _) => OpenModelProperties(this, new Avalonia.Interactivity.RoutedEventArgs());
        InitializeOutlineContextMenus();
        this.FindControl<MenuItem>("PluginsMenuItem")!.IsEnabled = persistPreferences;
        if (this.FindControl<MenuItem>("PluginsTopMenuItem") is { } pluginsTopMenu)
            pluginsTopMenu.IsEnabled = persistPreferences;
        EnsureTopBarMenuHooks();
        InitializeRecovery();
        DataContextChanged += (_, _) => AttachShell(DataContext as EditorShellViewModel);
        Closed += async (_, _) =>
        {
            CancelStartupPreviewMigrationProbe();
            FlushWorkspaceLayoutSave(captureCurrent: true);
            var old = _shell;
            AttachShell(null);
            this.FindControl<EditorViewportHost>("SceneViewport")!.Dispose();
            try { await ReleasePluginsAsync(); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
            finally { old?.Dispose(); }
        };
        Closing += CheckClosing;
        AddHandler(KeyDownEvent, OnEditorPreviewKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        KeyDown += OnEditorKeyDown;
        AddHandler(EditorNumericUpDown.InputValidityChangedEvent, (_, _) =>
        { _shell?.Animation.RefreshInputValidation(); _shell?.SceneInspector.RefreshInputValidation(); });
        this.FindControl<EditorViewportHost>("SceneViewport")!.Error += error =>
        {
            if (_shell?.Workspace.RenderEngine is EditorClassicRenderEngine) LogClassicEffect(error.ToString());
            _shell?.ReportActivityFailure(error, previewUnavailable: true);
        };
        this.FindControl<EditorViewportHost>("SceneViewport")!.CameraPoseChanged += pose => _shell?.SceneInspector.SetCameraDraft(pose);
        this.FindControl<EditorViewportHost>("SceneViewport")!.CameraPilotModeChanged += OnViewportCameraPilotModeChanged;
        this.FindControl<EditorViewportHost>("SceneViewport")!.EditorKeyPressed += OnViewportKeyPressed;
        if (this.FindControl<EditorSceneInspector>("SceneInspectorView") is { } sceneInspectorView)
        {
            sceneInspectorView.PilotCameraToggled += OnSceneInspectorPilotToggled;
            sceneInspectorView.CameraHelpersToggled += OnSceneInspectorHelpersToggled;
        }
        this.FindControl<EditorViewportHost>("SceneViewport")!.ContextClick += OpenViewportContextMenu;
    }

    private void AttachShell(EditorShellViewModel? shell)
    {
        if (_shell is not null)
        {
            _shell.PluginPanels.ActiveDockedPanelContentInvalidated -= OnDockedPluginPanelInvalidated;
            _shell.StyleInspector.RenderingSectionsInvalidated -= OnStyleRenderingSectionsInvalidated;
            _shell.SceneInspector.PropertyChanged -= OnDockSceneTrackChanged;
            _shell.Animation.PropertyChanged -= OnCurveSelectionChanged;
            _shell.MorphDock.Detach();
            _shell.Workspace.Changed -= OnDockWorkspaceChanged;
            _shell.Workspace.Changed -= OnRecoveryWorkspaceChanged;
            _shell.Workspace.Changed -= OnClassicMappingChanged;
            _shell.PropertyChanged -= OnShellPropertyChanged;
            _shell.ViewStateChanged -= RefreshViewport;
            _shell.PlayheadDiscontinuity -= InvalidateViewportPlayhead;
            _shell.SceneInspector.CameraPoseChanged -= PreviewCamera;
            _shell.SceneInspector.LightPoseChanged -= PreviewLight;
            _shell.SceneInspector.SelfShadowPoseChanged -= PreviewSelfShadow;
            DetachLoadingState(_shell);
            _shell.AttachPluginService(null);
        }
        if (lightController is not null) lightController.Changed -= LightToolsChanged;
        ClearPreviewQualityMigration();
        _overrideCachedCapabilities = null;
        _shell = shell;
        RefreshClassicEffectsMenu();
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.SetPlaybackActive(shell?.IsPlaying == true);
        viewport.SetInteractiveScrubbing(false);
        viewport.SnapshotProvider = null; viewport.FrameDecorator = null; viewport.PoseInputPending = null; viewport.PlaybackAdvance = null;
        viewport.MainLightViewport = null; viewport.LightController = null; viewport.BoneController = null;
        DetachCameraController(viewport);
        if (shell is null || _shell is null)
        {
            viewport.SetSelfShadowPose(null);
            AttachWorkspaceShell(null);
            _lightParentContextKey = null;
            RefreshDockedPluginPanelHost();
            RefreshStyleRenderingHosts();
            return;
        }
        shell.PluginPanels.ActiveDockedPanelContentInvalidated += OnDockedPluginPanelInvalidated;
        shell.StyleInspector.RenderingSectionsInvalidated += OnStyleRenderingSectionsInvalidated;
        shell.SceneInspector.PropertyChanged += OnDockSceneTrackChanged;
        shell.Animation.PropertyChanged += OnCurveSelectionChanged;
        shell.Workspace.Changed += OnDockWorkspaceChanged;
        RefreshDockContext();
        shell.Workspace.Changed += OnRecoveryWorkspaceChanged;
        shell.Workspace.Changed += OnClassicMappingChanged;
        viewport.SetRenderEngine(shell.Workspace.RenderEngine);
        _mappedRevision = -1; _mappedBindingRevision = -1; _mappedSession = null; _lightParentContextKey = null;
        shell.Animation.ValidateInput = () => !EditorNumericUpDown.HasInvalidInputs(this);
        shell.MorphDock.Attach(shell, ScheduleElementRefresh);
        ScheduleElementRefresh();
        shell.SceneInspector.ValidateInput = () => !EditorNumericUpDown.HasInvalidInputs(this);
        this.FindControl<EditorViewportHost>("SceneViewport")!.SnapshotProvider = CaptureEditorSnapshot;
        viewport.PoseInputPending = () => shell.PosePreview.IsPreparingPreview && !shell.PosePreview.HasLatestInputSnapshot;
        viewport.PlaybackAdvance = shell.AdvancePlaybackForFrame;
        InitializeLightController(shell);
        InitializeCameraController(shell);
        AttachLoadingState(shell);
        _shell.PropertyChanged += OnShellPropertyChanged;
        _shell.ViewStateChanged += RefreshViewport;
        _shell.PlayheadDiscontinuity += InvalidateViewportPlayhead;
        _shell.SceneInspector.CameraPoseChanged += PreviewCamera;
        _shell.SceneInspector.LightPoseChanged += PreviewLight;
        _shell.SceneInspector.SelfShadowPoseChanged += PreviewSelfShadow;
        _shell.SceneInspector.ConfirmSceneOverwriteAsync = plan => EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("覆盖场景关键帧"),
            EditorLocalization.Format("目标位置已有 {0} 个关键帧。覆盖后可以撤销。", plan.Conflicts.Count), "覆盖");
        _shell.ImportModelRequested = ImportModelAsync;
        _shell.ImportMotionRequested = ImportMotionAsync;
        _shell.RemoveModelRequested = RemoveSelectedModelAsync;
        _shell.ReplaceModelRequested = ReplaceSelectedModelAsync;
        _shell.OpenProjectRequested = OpenProjectAsync;
        _shell.SaveProjectRequested = () => SaveProjectAsync(false);
        _shell.SaveAsRequested = () => SaveProjectAsync(true);
        _shell.ConvertProjectRequested = ConvertProjectCopyAsync;
        _shell.NewProjectRequested = NewProjectAsync;
        _shell.Animation.ConfirmOverwriteAsync = plan => EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("覆盖关键帧"),
            EditorLocalization.Format("目标位置已有 {0} 个关键帧。覆盖后可以撤销。", plan.Conflicts.Count), "覆盖");
        if (_persistPreferences)
        {
            ApplyPreferences(_preferences);
            if (EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine))
            {
                var loadedQuality = EditorPreferences.LoadPreviewQuality(out var previewMigration);
                _previewQualityMigration = previewMigration;
                viewport.Quality = loadedQuality;
                if (previewMigration.RetiredDlssInPreview)
                    BeginStartupRetiredDlssFallback(viewport, shell, loadedQuality, previewMigration);
                var output = EditorPreferences.LoadOutputSettings(out var diagnostic);
                if (output is not null) _shell.ApplyOutputSettings(output);
                if (diagnostic is not null) _shell.OperationStatus = diagnostic;
            }
        }
        else if (_recoveryEnabled) ApplyPreferences(_preferences);
        if (Plugins is not null) _shell.AttachPluginService(Plugins);
        RefreshPluginUiSurfaces();
        RefreshStyleRenderingHosts();
        AttachWorkspaceShell(_shell);
        ApplyTheme(_shell);
        RefreshViewport(this, EventArgs.Empty);
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EditorShellViewModel.SelectedThemeIndex)
            && sender is EditorShellViewModel shell)
            ApplyTheme(shell);
        if (args.PropertyName is null or nameof(EditorShellViewModel.ActivityState)) RefreshActivityPresentation();
        if (args.PropertyName == nameof(EditorShellViewModel.ShowWorldGuides)) RefreshViewport(this, EventArgs.Empty);
        if (args.PropertyName == nameof(EditorShellViewModel.RightInspectorPageIndex)
            && sender is EditorShellViewModel pageShell)
        {
            OnInspectorPageChanged(pageShell);
            pageShell.RefreshWorkspaceModelSummary(refreshMaterials: false);
        }
        if (args.PropertyName == nameof(EditorShellViewModel.IsBusy))
            _shell?.RefreshWorkspaceCommandStates();
        if (args.PropertyName == nameof(EditorShellViewModel.SceneSelectionIndex)) OnSceneSelectionIndexChanged();
        if (args.PropertyName == nameof(EditorShellViewModel.ViewportPickedLightId)) RefreshLightSelectionHandles();
        if (args.PropertyName is nameof(EditorShellViewModel.SceneSelectionIndex) or nameof(EditorShellViewModel.IsPlaying) or nameof(EditorShellViewModel.IsBusy)
            || (args.PropertyName == nameof(EditorShellViewModel.CurrentFrame) && _shell is { IsCameraInspector: true, IsPlaying: false }))
            ScheduleDockRefresh();
        if (args.PropertyName == nameof(EditorShellViewModel.IsPlaying))
            this.FindControl<EditorViewportHost>("SceneViewport")!.SetPlaybackActive(_shell?.IsPlaying == true);
        if (args.PropertyName is nameof(EditorShellViewModel.IsPlaying) or nameof(EditorShellViewModel.IsBusy)
            or nameof(EditorShellViewModel.IsPreparingPreview)) RefreshPreviewFrameRate();
        if (!_applyingPreferences && _persistPreferences && _shell is { } active
            && args.PropertyName is nameof(EditorShellViewModel.SelectedThemeIndex) or nameof(EditorShellViewModel.ShowWorldGuides))
        {
            _preferences = _preferences with { ThemeIndex = active.SelectedThemeIndex, ShowWorldGuides = active.ShowWorldGuides };
            try { _preferences.Save(); } catch (IOException error) { active.ReportActivityFailure(error); }
        }
    }

    private void InvalidateViewportPlayhead(object? sender, EventArgs args)
        => this.FindControl<EditorViewportHost>("SceneViewport")!.InvalidateTemporalHistory();

    private async void OpenOutputSettings(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_outputSettingsOpen || _shell is not { IsBusy: false } shell) return;
        shell.StopPlayback();
        _outputSettingsOpen = true;
        try
        {
            var settings = shell.CreateOutputSettingsViewModel();
            if (sender is MenuItem { Tag: OutputMediaKind kind }) settings.MediaKindIndex = (int)kind;
            if (EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine) &&
                ObservedPreviewCapabilities(this.FindControl<EditorViewportHost>("SceneViewport")?.AdapterName) is
                    { PathTracingSoftwareAvailability: not EditorCapabilityAvailability.Unknown } observed)
                settings.ApplyGiCapabilities(observed);
            var dialog = new OutputSettingsWindow(settings, shell.HasProject);
            var result = await dialog.ShowDialog<OutputSettingsDraft?>(this);
            if (result is not null && ReferenceEquals(shell, _shell))
            {
                shell.ApplyOutputSettings(result);
                if (_persistPreferences && EditorRenderEngineOptions.UsesModernQualityPreferences(shell.Workspace.RenderEngine))
                    EditorPreferences.SaveOutputSettings(result);
                if (dialog.ExportRequested)
                {
                    if (!await CheckPoseDraftsAsync()) return;
                    if (File.Exists(result.Destination) && !await EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("覆盖输出文件"),
                        EditorLocalization.Text("输出文件已存在，是否覆盖？"), EditorLocalization.Text("覆盖"), destructive: true)) return;
                    await RunExportWithStatusAsync(shell, result);
                }
            }
        }
        catch (Exception error) { await ShowErrorAsync(error); }
        finally { _outputSettingsOpen = false; }
    }

    private void RefreshViewport(object? sender, EventArgs args)
    {
        if (_shell is not { } shell || shell.IsBusy) return;
        RefreshClassicEffectsMenu();
        using var measure = InteractionDiagnostics.Measure("view.refresh-viewport");
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.Project = shell.Workspace.Session;
        viewport.EmptyCamera = shell.Camera;
        viewport.ShowWorldGuides = shell.ShowWorldGuides;
        viewport.SetLightPose(shell.SceneInspector.HasLightDraft ? shell.SceneInspector.LightPose : null);
        viewport.SetSelfShadowPose(shell.SceneInspector.HasSelfShadowDraft ? shell.SceneInspector.SelfShadowPose : null);
        if (_mappedRevision != shell.ContentRevision || _mappedBindingRevision != shell.RenderBindingRevision || !ReferenceEquals(_mappedSession, shell.Workspace.Session))
        {
            if (_mappedBindingRevision != shell.RenderBindingRevision || !ReferenceEquals(_mappedSession, shell.Workspace.Session))
            {
                try
                {
                    viewport.SetRenderBinding(shell.Workspace.CaptureRenderBinding());
                }
                catch (Exception error) when (error is NotSupportedException or ArgumentException or InvalidDataException or InvalidOperationException)
                {
                    viewport.SetRenderBinding(shell.Workspace.RenderEngine.EmptyBinding);
                    shell.ReportActivityFailure(error, previewUnavailable: true);
                }
                _mappedBindingRevision = shell.RenderBindingRevision;
            }
            _mappedRevision = shell.ContentRevision; _mappedSession = shell.Workspace.Session;
            viewport.InvalidateTemporalHistory();
        }
        if (shell.Workspace.RenderEngine is EditorModernRenderEngine)
            viewport.SetPluginRenderState(shell.Workspace.CapturePluginRenderState());
        else
            viewport.SetPluginRenderState(null);
        // Authored lighting does not depend on the frame; a pure playback advance leaves it unchanged.
        if (!ReferenceEquals(args, EditorShellViewModel.PlaybackFrameAdvanced))
        {
            RefreshLightingInspector();
            RefreshPhysicalStageConflictBanner();
        }
        viewport.RequestRender();
    }

    private void PreviewCamera(PmmCameraPose pose) => this.FindControl<EditorViewportHost>("SceneViewport")!
        .SetCameraPose(_shell?.SceneInspector.HasCameraDraft == true ? pose : null);
    private void PreviewLight(PmmLightPose pose)
    {
        this.FindControl<EditorViewportHost>("SceneViewport")!.SetLightPose(
            _shell?.SceneInspector.HasLightDraft == true ? pose : null);
        if (lightController?.SelectedLightId is null)
            this.FindControl<ToggleButton>("ViewportLightEnabled")!.IsChecked = pose.Color != System.Numerics.Vector3.Zero;
    }
    private void PreviewSelfShadow(VmdSelfShadowPose pose) => this.FindControl<EditorViewportHost>("SceneViewport")!
        .SetSelfShadowPose(_shell?.SceneInspector.HasSelfShadowDraft == true ? pose : null);

    private void ApplyPreferences(EditorPreferences preferences)
    {
        if (_shell is null) return;
        _preferences = preferences; _shell.Workspace.Preferences = preferences;
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.InvertCameraOrbitX = preferences.InvertCameraOrbitX;
        viewport.InvertCameraOrbitY = preferences.InvertCameraOrbitY;
        viewport.InvertCameraPanX = preferences.InvertCameraPanX;
        viewport.InvertCameraPanY = preferences.InvertCameraPanY;
        viewport.InvertCameraZoom = preferences.InvertCameraZoom;
        viewport.CameraOrbitSensitivity = preferences.CameraOrbitSensitivity;
        viewport.CameraPanSensitivity = preferences.CameraPanSensitivity;
        viewport.CameraZoomSensitivity = preferences.CameraZoomSensitivity;
        EditorLocalization.SetLanguage(preferences.Language);
        _applyingPreferences = true;
        try { _shell.SelectedThemeIndex = preferences.ThemeIndex; _shell.ShowWorldGuides = preferences.ShowWorldGuides; }
        finally { _applyingPreferences = false; }
        ApplyTheme(_shell); RefreshViewport(this, EventArgs.Empty);
        RefreshRecoveryTimer();
    }

    private async void OpenPreferences(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false }) return;
        var dialog = new EditorPreferencesWindow(_preferences)
        {
            OpenPreviewQualityAsync = OpenPreviewSettingsAsync,
            GetPreviewRuntimeInfo = CapturePreviewRuntimeInfo,
            GetInteractionDiagnosticsMetadata = GetInteractionDiagnosticsMetadataAsync
        };
        var result = await dialog.ShowDialog<EditorPreferences?>(this);
        if (result is null) return;
        try
        {
            result = result.WithRecoveryDirectoryHistory(_preferences);
            if (_persistPreferences) result.Save();
            ApplyPreferences(result);
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }

    private void BeginTimelineScrub(object? sender, EventArgs args)
    {
        this.FindControl<EditorViewportHost>("SceneViewport")?.SetInteractiveScrubbing(true);
        _shell?.BeginScrub();
    }

    private void EndTimelineScrub(object? sender, EventArgs args)
    {
        _shell?.EndScrub();
        this.FindControl<EditorViewportHost>("SceneViewport")?.SetInteractiveScrubbing(false);
    }

    private void SelectTimelineKeys(object? sender, EventArgs args)
    {
        if (_shell is null || sender is not EditorTimeline timeline) return;
        // Range/clear commands update this same two-way selection binding. They only select
        // keys; the pointer-selection navigation below must not seek or change the channel.
        if (_shell.Animation.IsUpdatingTimelineSelectionWithoutNavigation) return;
        _shell.Animation.SelectTimelineKeys(timeline.SelectedKeyframes);
        _shell.CurrentFrame = _shell.Animation.CurrentFrame;
        if (_shell.Animation.SelectedBoneIndex is { } bone) { _shell.Browser.HierarchyTab = 0; _shell.Browser.SelectedBoneIndex = bone; }
        else if (_shell.Animation.SelectedMorphIndex is { } morph) { _shell.Browser.HierarchyTab = 1; _shell.Browser.SelectedMorphIndex = morph; }
    }

    /// <summary>Session UI-only row filter; it never edits, saves or dirties the authored motion.</summary>
    private void SelectTimelineFollowSelection(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        ApplyTimelineTrackMode(EditorTimelineTrackMode.FollowSelection);

    private void SelectTimelineAllTracks(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        ApplyTimelineTrackMode(EditorTimelineTrackMode.AllTracks);

    private void ApplyTimelineTrackMode(EditorTimelineTrackMode mode)
    {
        if (_shell is null) return;
        _shell.Animation.SetTimelineTrackMode(mode);
        // ToggleButton can toggle itself off; keep both entries bound to the actual projection mode.
        if (this.FindControl<ToggleButton>("TimelineFollowSelectionToggle") is { } follow)
            follow.IsChecked = mode == EditorTimelineTrackMode.FollowSelection;
        if (this.FindControl<ToggleButton>("TimelineAllTracksToggle") is { } all)
            all.IsChecked = mode == EditorTimelineTrackMode.AllTracks;
    }

    private async void OpenModelProperties(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => await OpenModelPropertiesAsync(0);

    private async void OpenModelMaterialProperties(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => await OpenModelPropertiesAsync(1);

    private async Task OpenModelPropertiesAsync(int initialTabIndex)
    {
        if (_shell is not { IsBusy: false } shell || shell.Browser.SelectedModel is not { } selected) return;
        shell.SynchronizePendingScrub();
        if (!await CheckPoseDraftsAsync()) return;
        try
        {
            var draft = await new EditorModelPropertiesWindow(shell.Workspace, selected.ObjectId, initialTabIndex).ShowDialog<EditorModelPropertiesDraft?>(this);
            if (draft is null) return;
            shell.Workspace.ApplyModelProperties(draft);
            shell.OperationStatus = EditorLocalization.Text("模型属性已应用。");
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }

    private Task ExecuteAsync(string status, Func<CancellationToken, Task> operation, Window? errorOwner = null)
        => ExecuteCoreAsync(status, operation, errorOwner, null);

    private async Task ExecuteCoreAsync(string status, Func<CancellationToken, Task> operation, Window? errorOwner,
        Action<Exception>? failureHandler)
    {
        if (_shell is not { } shell) return;
        _operationCancellation = new();
        var viewport = this.FindControl<EditorViewportHost>("SceneViewport")!;
        bool wasSuspended = viewport.IsSuspended;
        viewport.IsSuspended = true;
        _waitingForOperationFrame = true;
        RefreshLoadingState();
        lightController?.CancelDrag(); boneController?.CancelDrag();
        try { await shell.RunOperationAsync(status, () => operation(_operationCancellation.Token)); }
        catch (Exception error)
        {
            if (failureHandler is null) await ShowErrorAsync(error, errorOwner);
            else { shell.ReportActivityFailure(error); failureHandler(error); }
        }
        finally
        {
            _operationCancellation.Dispose(); _operationCancellation = null;
            viewport.IsSuspended = wasSuspended;
            _waitingForOperationFrame = true;
            viewport.PrepareNextFrame();
            RefreshViewport(this, EventArgs.Empty); RefreshLoadingState();
        }
    }

    private void CancelOperation(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_operationCancellation is not null && _shell?.RequestOperationCancellation() == true)
            _operationCancellation.Cancel();
    }
}