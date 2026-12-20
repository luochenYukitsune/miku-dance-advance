// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>
/// Formal editor viewport. The UI owns and evaluates the borrowed project; only detached
/// render snapshots cross to the serialized GPU worker. This host never advances or disposes it.
/// </summary>
public sealed partial class EditorViewportHost : NativeControlHost, IDisposable
{
    private static readonly PmmCameraPose OriginalCameraPose = new(new(0, 10, 0), Vector3.Zero, -45, 30, true);
    private readonly object workerGate = new();
    private readonly EditorPoseFrameAdmission poseFrameAdmission = new();
    private Task workerTask = Task.CompletedTask;
    private CancellationTokenSource? frameWaitCancellation;
    private CancellationTokenSource? aheadCancellation;
    private bool framePermitReady;
    private bool playbackActive, recordingAheadReady, presentationPaced;
    private long recordingEpoch;
    private int presentedWidth, presentedHeight;
    private RenderWork? pending;
    private bool workerRunning, accepting, rendererReady, failed, disposing, disposed, capturePosted, captureInProgress;
    private long demandSequence, capturedDemandSequence, capturePostToken;
    private long revision, historyGeneration, cameraCutKey, preparationToken;
    private long capturePostedAt;
    private DiagnosticTimelineObservation latestDiagnosticTimeline;
    private IReadOnlyList<SceneObjectRenderRequest> sceneInputRequests = [];
    // The renderer is accessed only by the worker, or after StopRenderer has joined it.
    private IEditorViewportRenderer? renderer;
    private IEditorRenderInitializationCleanup? failedCreationCleanup;
    private readonly Func<(int Width, int Height)>? captureSizeProvider;
    private readonly Func<ViewRenderRequest, IEditorViewportRenderer>? headlessRendererFactory;
    private long rendererRevision = -1;
    private int rendererWidth, rendererHeight;
    private nint childWindow, previousWindowProcedure;
    private WindowProcedure? inputProcedure;
    private SceneProjectSession? project;
    private SceneCamera emptyCamera = OriginalCameraPose.CreateCamera();
    private SceneCamera currentCamera = OriginalCameraPose.CreateCamera();
    private PmmCameraPose? manualCameraPose, sampledCameraPose, freeEditorCameraPose;
    private bool isPilotingCamera = true;
    private PmmLightPose? manualLightPose;
    private VmdSelfShadowPose? manualSelfShadowPose;
    // UI-owned immutable input identity from the last capture. An ordinary repaint of the same
    // failed frame stays stopped, while a corrected draft or Undo can start a fresh attempt.
    private readonly record struct LightingInputs(SceneLightingSnapshot? Authored, SceneLightingSnapshot? Draft,
        PmmLightPose? MainLight, VmdSelfShadowPose? SelfShadow, Vector3? DragDirection);
    private LightingInputs lightingAtCapture;
    private bool canRetryLightingFrame;
    private bool backendRetryUsed;
    internal event Action? LightingFrameRetrying;
    private LightingInputs CurrentLightingInputs() => new(project is { IsDisposed: false } ? project.Lighting : null,
        LightController?.TransientLighting, manualLightPose, manualSelfShadowPose, MainLightViewport?.PreviewDirection);
    private bool showWorldGuides = true;
    private ViewQualityOptions quality = EditorPreferences.DefaultPreviewQuality;
    private IEditorRenderEngine renderEngine = EditorModernRenderEngine.Instance;
    private IEditorRenderBinding renderBinding = EditorModernRenderEngine.Instance.EmptyBinding;
    private EditorModernPluginRenderState? pluginRenderState;
    private long appliedPluginRenderRevision = -1;
    private uint dragButton;
    private bool interactiveScrubbing;
    private readonly ViewportContextGesture rightClick;
    internal event Action<Avalonia.Point>? ContextClick;

    private int pointerX, pointerY;
    private PmmCameraPose dragCamera;
    private PmmCameraPose? cameraBeforeDrag;

    public EditorViewportHost()
    {
        Focusable = true;
        rightClick = new(this, BeginCameraDrag, PanViewport, point => ContextClick?.Invoke(point), RevertCameraDrag);
        SizeChanged += (_, _) => { lock (workerGate) InvalidateRecordingAheadLocked(); RequestRender(); };
    }

    internal EditorViewportHost(Func<(int Width, int Height)> captureSize,
        Func<ViewRenderRequest, IEditorViewportRenderer> rendererFactory) : this()
    {
        ArgumentNullException.ThrowIfNull(captureSize); ArgumentNullException.ThrowIfNull(rendererFactory);
        Dispatcher.UIThread.VerifyAccess();
        captureSizeProvider = captureSize; headlessRendererFactory = rendererFactory; accepting = true;
    }

    internal EditorViewportHost(Func<(int Width, int Height)> captureSize, IEditorRenderEngine engine) : this()
    {
        ArgumentNullException.ThrowIfNull(captureSize);
        Dispatcher.UIThread.VerifyAccess();
        captureSizeProvider = captureSize;
        SetRenderEngine(engine);
        accepting = true;
    }

    internal IEditorRenderEngine RenderEngine => renderEngine;
    internal long PresentationGeneration { get { lock (workerGate) return revision; } }

    internal void SetRenderEngine(IEditorRenderEngine engine)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(engine);
        if (ReferenceEquals(renderEngine, engine)) return;
        var empty = EditorRenderEngineBinding.Require(engine, engine.EmptyBinding);
        renderEngine = engine;
        renderBinding = empty;
        quality = EditorRenderEngineOptions.DefaultPreviewQuality(engine);
        RestartRenderer();
    }

    internal bool HasCaptureSurface => childWindow != nint.Zero || captureSizeProvider is not null;

    private bool TryGetCaptureSize(out int width, out int height)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (captureSizeProvider is not null) (width, height) = captureSizeProvider();
        else if (childWindow != nint.Zero && GetClientRect(childWindow, out var bounds))
        { width = bounds.Right - bounds.Left; height = bounds.Bottom - bounds.Top; }
        else { width = height = 0; }
        return width > 0 && height > 0;
    }

    /// <summary>Borrowed UI-thread session. Replacing it releases GPU caches, never the session.</summary>
    public SceneProjectSession? Project
    {
        get => project;
        set
        {
            Dispatcher.UIThread.VerifyAccess();
            if (ReferenceEquals(project, value)) return;
            CancelMainLightDrag(resumePathTracing: false);
            CancelCameraGizmoDrag(resumePathTracing: false);
            project = value; manualCameraPose = sampledCameraPose = freeEditorCameraPose = null;
            renderBinding = EditorRenderEngineBinding.Require(renderEngine, renderEngine.EmptyBinding);
            historyGeneration++; cameraCutKey++;
            RestartRenderer();
        }
    }

    public SceneCamera EmptyCamera
    {
        get => emptyCamera;
        set
        {
            Dispatcher.UIThread.VerifyAccess();
            ArgumentNullException.ThrowIfNull(value);
            _ = value.ViewProjection(1, 1);
            emptyCamera = value;
            if (project is null && manualCameraPose is null) currentCamera = value;
            RequestRender();
        }
    }

    public bool ShowWorldGuides
    {
        get => showWorldGuides;
        set { Dispatcher.UIThread.VerifyAccess(); if (showWorldGuides == value) return; showWorldGuides = value; RequestRender(); }
    }

    /// <summary>Per-view quality. Project rendering parameters remain unchanged.</summary>
    public ViewQualityOptions Quality
    {
        get => quality;
        set
        {
            Dispatcher.UIThread.VerifyAccess(); ArgumentNullException.ThrowIfNull(value); value.Validate();
            if (quality == value) return;
            quality = value; PrepareNextFrame();
        }
    }
    // Read only for realtime preview work. Capture/export factories never read this slot,
    // and the public Quality remains the user's complete per-view preference throughout a gesture.
    internal ViewQualityOptions EffectivePreviewQuality =>
        MainLightViewport?.IsDragging == true && quality.EffectiveGi.Enabled && EditorRenderEngineOptions.UsesModernQualityPreferences(renderEngine)
            ? quality with { Gi = RayGiOptions.Off }
            : LightController?.InteractionQuality(quality) ?? quality;

    public SceneCamera CurrentCamera => currentCamera;
    private float cameraOrbitSensitivity = EditorPreferences.DefaultCameraSensitivity;
    private float cameraPanSensitivity = EditorPreferences.DefaultCameraSensitivity;
    private float cameraZoomSensitivity = EditorPreferences.DefaultCameraSensitivity;

    /// <summary>Machine-local camera controls; object/bone/light gestures keep screen-space direction.</summary>
    public bool InvertCameraOrbitX { get; set; }
    public bool InvertCameraOrbitY { get; set; }
    public bool InvertCameraPanX { get; set; }
    public bool InvertCameraPanY { get; set; }
    public bool InvertCameraZoom { get; set; }
    public float CameraOrbitSensitivity
    {
        get => cameraOrbitSensitivity;
        set => cameraOrbitSensitivity = EditorPreferences.NormalizeCameraSensitivity(value);
    }
    public float CameraPanSensitivity
    {
        get => cameraPanSensitivity;
        set => cameraPanSensitivity = EditorPreferences.NormalizeCameraSensitivity(value);
    }
    public float CameraZoomSensitivity
    {
        get => cameraZoomSensitivity;
        set => cameraZoomSensitivity = EditorPreferences.NormalizeCameraSensitivity(value);
    }
    public bool InvertCameraMouseX
    {
        get => InvertCameraOrbitX && InvertCameraPanX;
        set { InvertCameraOrbitX = value; InvertCameraPanX = value; }
    }
    public bool InvertCameraMouseY
    {
        get => InvertCameraOrbitY && InvertCameraPanY;
        set { InvertCameraOrbitY = value; InvertCameraPanY = value; }
    }
    public PmmCameraPose? ManualCameraPose => manualCameraPose;
    public PmmCameraPose? FreeEditorCameraPose => freeEditorCameraPose;
    public bool IsPilotingCamera => isPilotingCamera;
    /// <summary>The current world-space orbit center, including a manual or sampled camera. Read only on the UI thread.</summary>
    public PmmCameraPose LightCreationCamera
    {
        get { Dispatcher.UIThread.VerifyAccess(); return EditableCamera(); }
    }
    public bool HasChildWindow => childWindow != nint.Zero;
    public string? AdapterName { get; private set; }
    public long AdapterLuid { get; private set; }
    public bool IsWarp { get; private set; }
    public EditorViewportPresentationStatistics? Statistics { get; private set; }
    public event Action<Exception>? Error;
    internal Action<Exception, SceneLightingSnapshot?>? LogFailure { get; set; }
    public event Action<SceneCamera>? CameraChanged;
    public event Action<PmmCameraPose>? CameraPoseChanged;
    public event Action<bool>? CameraPilotModeChanged;
    public event Action<EditorViewportPresentationStatistics>? FramePresented;
    internal event Action? RendererInitializationStarted;
    public event EventHandler<EditorViewportKeyEventArgs>? EditorKeyPressed;
    public Func<IReadOnlyList<SceneObjectRenderRequest>, SceneProjectRenderSnapshot>? SnapshotProvider { get; set; }
    // Read only after SnapshotProvider has requested the latest raw pose input on the UI thread.
    internal Func<bool>? PoseInputPending { get; set; }
    internal long RepeatedPoseFramesSuppressed { get { lock (workerGate) return poseFrameAdmission.SuppressedFrames; } }
    /// <summary>Advances the shell-owned playback clock on the UI thread right before a playback capture
    /// that follows a present-cadence frame permit. The view only paces it and never keeps time itself.</summary>
    internal Action? PlaybackAdvance { get; set; }
    public Func<PreviewFrame, PreviewFrame>? FrameDecorator { get; set; }
    public EditorLightViewportController? LightController { get; set; }
    public EditorBoneViewportController? BoneController { get; set; }
    internal void SetBoneToolsEnabled(bool enabled)
    {
        if (BoneController is not { } bones) return;
        // Finish a live gesture just like pointer release. Switching tools must retain
        // the user's unregistered pose, including the last movement before navigation.
        if (!enabled && bones.HasPointerGesture && bones.EndDrag(finishClick: false) && childWindow != nint.Zero && GetCapture() == childWindow)
            ReleaseCapture();
        bones.IsEnabled = enabled;
        if (!enabled) ResumePathTracingAfterInteractionIfNeeded();
    }
    public bool RotateLightHandle { get; set; }
    private EditorMainLightViewport? mainLightViewport;
    private bool mainLightCaptured;
    private EditorCameraViewportController? cameraController;
    private bool cameraGizmoCaptured;
    private long lastLeftDownTick;
    private int lastLeftDownX, lastLeftDownY;

    internal EditorMainLightViewport? MainLightViewport
    {
        get => mainLightViewport;
        set
        {
            if (ReferenceEquals(value, mainLightViewport)) return;
            CancelMainLightDrag();
            mainLightViewport?.ClearPresentation();
            mainLightViewport = value;
            RequestRender();
        }
    }

    public EditorCameraViewportController? CameraController
    {
        get => cameraController;
        set
        {
            if (ReferenceEquals(value, cameraController)) return;
            CancelCameraGizmoDrag();
            cameraController?.ClearPresentation();
            cameraController = value;
            if (cameraController is not null) cameraController.IsPiloting = isPilotingCamera;
            RequestRender();
        }
    }

    public void SetCameraPilotMode(bool pilot, bool initializeFreeViewOffset = true)
    {
        Dispatcher.UIThread.VerifyAccess();
        bool wasCameraDragging = dragButton != 0;
        if (wasCameraDragging)
        {
            dragButton = 0;
            if (childWindow != nint.Zero && GetCapture() == childWindow) ReleaseCapture();
        }
        CancelCameraGizmoDrag();
        if (isPilotingCamera == pilot)
        {
            if (cameraController is not null) cameraController.IsPiloting = pilot;
            if (wasCameraDragging) ResumePathTracingAfterInteractionIfNeeded();
            return;
        }
        if (!pilot && (freeEditorCameraPose is null || initializeFreeViewOffset))
        {
            var scenePose = manualCameraPose ?? sampledCameraPose ?? project?.CameraPose ?? OriginalCameraPose;
            Matrix4x4? parent = null;
            if (scenePose.ParentModelIndex >= 0)
            {
                try { parent = project?.ResolveCameraParentTransform(scenePose); }
                catch (Exception) { parent = null; }
            }
            freeEditorCameraPose = EditorCameraViewportInteraction.CreateObservationCameraAround(scenePose, parent);
        }
        isPilotingCamera = pilot;
        if (cameraController is not null) cameraController.IsPiloting = pilot;
        lock (workerGate) InvalidateRecordingAheadLocked();
        cameraCutKey++;
        CameraPilotModeChanged?.Invoke(pilot);
        RequestRender();
    }

    private void ReleaseMainLightCapture()
    {
        if (!mainLightCaptured) return;
        mainLightCaptured = false;
        if (childWindow != nint.Zero && GetCapture() == childWindow) ReleaseCapture();
    }

    private void CancelMainLightDrag(bool resumePathTracing = true)
    {
        bool wasDragging = mainLightCaptured || MainLightViewport?.IsDragging == true;
        MainLightViewport?.Cancel();
        ReleaseMainLightCapture();
        if (wasDragging && resumePathTracing) ResumePathTracingAfterInteractionIfNeeded();
    }

    private void ReleaseCameraGizmoCapture()
    {
        if (!cameraGizmoCaptured) return;
        cameraGizmoCaptured = false;
        if (childWindow != nint.Zero && GetCapture() == childWindow) ReleaseCapture();
    }

    private void CancelCameraGizmoDrag(bool resumePathTracing = true)
    {
        bool wasDragging = cameraGizmoCaptured || CameraController?.IsDragging == true;
        CameraController?.CancelDrag();
        ReleaseCameraGizmoCapture();
        if (wasDragging && resumePathTracing) ResumePathTracingAfterInteractionIfNeeded();
    }
    private bool isSuspended;
    private bool requireCurrentPoseInput;
    private Func<bool>? currentPoseInputPending;
    /// <summary>After restoring editor drafts, retain the previous image until the first snapshot
    /// contains the latest input. Pose publication already requests the next capture.</summary>
    internal void RequireCurrentPoseInputForNextFrame(Func<bool>? pendingInput = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!disposed) { requireCurrentPoseInput = true; currentPoseInputPending = pendingInput; }
    }
    public bool IsSuspended
    {
        get => isSuspended;
        set
        {
            if (isSuspended == value) return;
            if (value) CancelMainLightDrag(resumePathTracing: false);
            isSuspended = value;
            lock (workerGate)
            {
                poseFrameAdmission.Clear();
                if (value) { InvalidateRecordingAheadLocked(); frameWaitCancellation?.Cancel(); framePermitReady = false; pending = null; capturedDemandSequence = demandSequence; capturePosted = false; capturePostToken++; }
            }
            if (!value) RequestRender();
        }
    }
    public bool IsPreparingFrame { get; private set; }
    public bool HasRendererError { get; private set; }
    public event EventHandler? PreparationChanged;
    private void SetPreparingFrame(bool value)
    {
        if (IsPreparingFrame == value) return;
        IsPreparingFrame = value; PreparationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Keep preparation visible until a frame captured after this request is presented.</summary>
    public void PrepareNextFrame()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed || HasRendererError) return;
        lock (workerGate) InvalidateRecordingAheadLocked();
        preparationToken++;
        SetPreparingFrame(true);
        RequestRender();
    }

    public void SetLightPose(PmmLightPose? pose)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (manualLightPose != pose) lock (workerGate) InvalidateRecordingAheadLocked();
        manualLightPose = pose; RequestRender();
    }

    internal VmdSelfShadowPose? ManualSelfShadowPose => manualSelfShadowPose;

    public void SetSelfShadowPose(VmdSelfShadowPose? pose)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (manualSelfShadowPose != pose) lock (workerGate) InvalidateRecordingAheadLocked();
        manualSelfShadowPose = pose; RequestRender();
    }

    /// <summary>Freeze the selected engine's inputs after project load, edit or style changes.</summary>
    internal void SetRenderBinding(IEditorRenderBinding binding)
    {
        Dispatcher.UIThread.VerifyAccess();
        var selected = EditorRenderEngineBinding.Require(renderEngine, binding);
        if (ReferenceEquals(renderBinding, selected)) return;
        renderBinding = selected;
        RestartRenderer();
    }

    internal void SetPluginRenderState(EditorModernPluginRenderState? state)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (state is null)
        {
            pluginRenderState = null;
            return;
        }
        if (pluginRenderState?.Revision == state.Revision)
            return;
        pluginRenderState = state;
        lock (workerGate) InvalidateRecordingAheadLocked();
        RequestRender();
    }

    /// <summary>Null returns to the project's sampled camera. PMM parented drafts retain local
    /// camera-space values and resolve against the target's currently evaluated world transform.</summary>
    public void SetCameraPose(PmmCameraPose? pose)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (pose is { } camera)
        {
            _ = ResolveCamera(camera).ViewProjection(1, 1);
        }
        if (manualCameraPose != pose) lock (workerGate) InvalidateRecordingAheadLocked();
        manualCameraPose = pose; RequestRender();
    }

    /// <summary>Call after seek, Undo, reload, or a discontinuous camera edit.</summary>
    public void InvalidateTemporalHistory(bool cameraCut = false)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (cameraCut) cameraCutKey++; else historyGeneration++;
        lock (workerGate) InvalidateRecordingAheadLocked();
        RequestRender();
    }

    internal void SetPlaybackActive(bool active)
    {
        Dispatcher.UIThread.VerifyAccess();
        bool startPacedPlayback;
        lock (workerGate)
        {
            if (playbackActive == active) return;
            playbackActive = active;
            if (!active) InvalidateRecordingAheadLocked();
            startPacedPlayback = active && PlaybackAdvance is not null && rendererReady && presentationPaced;
        }
        if (startPacedPlayback)
        {
            RequestRender();
        }
        else if (!active)
        {
            // Stopping playback always requests a non-interactive frame so cancelled record-ahead
            // work and downsampled/unconverged path tracing recover even without an in-flight frame
            // or paced presentation.
            RequestRender();
        }
    }

    internal void SetInteractiveScrubbing(bool active)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (interactiveScrubbing == active) return;
        interactiveScrubbing = active;
        if (!active) ResumePathTracingAfterInteractionIfNeeded();
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (captureSizeProvider is not null) throw new InvalidOperationException("A headless viewport cannot attach a native child.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The MDA editor viewport requires Windows.");
        ObjectDisposedException.ThrowIf(disposing || disposed, this);
        // SS_NOTIFY makes the STATIC child accept real mouse hit testing.
        childWindow = CreateWindowExW(0, "STATIC", "MDA editor viewport", 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000 | 0x100,
            0, 0, 1, 1, parent.Handle, nint.Zero, nint.Zero, nint.Zero);
        if (childWindow == nint.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            inputProcedure = OnWindowMessage;
            previousWindowProcedure = SetWindowLongPtrW(childWindow, -4, Marshal.GetFunctionPointerForDelegate(inputProcedure));
            if (previousWindowProcedure == nint.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            lock (workerGate) { accepting = true; revision++; failed = false; poseFrameAdmission.Clear(); }
            RequestRender();
            return new PlatformHandle(childWindow, "HWND");
        }
        catch
        {
            DetachInput(); DestroyWindow(childWindow); childWindow = nint.Zero; throw;
        }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        // Explicit window disposal may already have destroyed this owned child. Never
        // destroy a stale handle that Windows could since have reused for another window.
        if (control.Handle != childWindow) return;
        DetachInput();
        StopRenderer(); // Present/resize and GPU disposal finish while the HWND is still valid.
        if (control.Handle != nint.Zero) DestroyWindow(control.Handle);
        childWindow = nint.Zero;
    }

    public void Dispose()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        currentPoseInputPending = null;
        disposing = true; DetachInput(); StopRenderer();
        var ownedChild = childWindow;
        childWindow = nint.Zero;
        if (ownedChild != nint.Zero) DestroyWindow(ownedChild);
        disposed = true;
        GC.SuppressFinalize(this);
    }

    private readonly record struct DiagnosticTimelineObservation(long SessionId, long Revision, double? SourceFrame, long ObservedAt, long InputId);
    private sealed record DiagnosticFrameCapture(long StartedAt, long CompletedAt, double? TimelineFrameAtCapture, long ObservedInputId);

    private sealed record RenderWork(nint Window, int Width, int Height, long Revision,
        ViewQualityOptions Quality, IEditorRenderBinding Binding, PreviewFrame? Frame,
        long PreparationToken, EditorPoseFrameCandidate PoseCandidate, long InputId = 0, long FrameId = 0,
        long QueuedAt = 0, long InputSessionId = 0, DiagnosticFrameCapture? DiagnosticCapture = null)
    {
        internal long DiagnosticInputId => InputSessionId == InteractionDiagnostics.SessionId ? InputId : 0;
        internal long RecordingEpoch { get; init; }
        internal bool RecordAhead { get; init; }
        internal EditorModernPluginRenderState? PluginRenderState { get; init; }
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRectangle { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern nint CallWindowProcW(nint previous, nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);
    [DllImport("user32.dll")] private static extern short GetKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern int GetMessageTime();
    [DllImport("user32.dll")] private static extern bool ValidateRect(nint window, nint rectangle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int extendedStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint window, out NativeRectangle rectangle);
}
