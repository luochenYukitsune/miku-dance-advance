// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.ViewOutput;

namespace Mda.App;

public sealed partial class EditorViewportHost
{
    private void InvalidateRecordingAheadLocked()
    {
        recordingEpoch++;
        recordingAheadReady = false;
        if (aheadCancellation is not null)
        {
            aheadCancellation.Cancel();
            poseFrameAdmission.Clear();
        }
    }

    private bool CanRecordAheadLocked() => playbackActive && recordingAheadReady
        && quality.EffectiveTemporalUpscaling.Mode == ViewTemporalUpscalingMode.Off;

    /// <summary>Coalesces requests behind UI mutations/layout; captures the project only on the UI thread.</summary>
    public void RequestRender()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RequestRender, DispatcherPriority.Background);
            return;
        }
        if (!disposing && !disposed) ObserveDiagnosticTimeline();
        if (disposing || disposed || IsSuspended || !HasCaptureSurface || TryRetryLightingFrame()) return;
        lock (workerGate)
        {
            if (!accepting || failed) return;
            demandSequence++;
            // A not-yet-dequeued snapshot must not delay a newer demand.
            pending = null;
            ScheduleCaptureLocked();
        }
    }

    // Caller holds workerGate. Posting is a notification only; the worker never waits for UI.
    private void ScheduleCaptureLocked()
    {
        if (!accepting || failed || disposed || IsSuspended || !HasCaptureSurface ||
            workerRunning || captureInProgress || capturePosted || demandSequence == capturedDemandSequence) return;
        // Wait before borrowing the UI-owned scene, not after capturing an already aging pose.
        // During this wait only demand is coalesced; no snapshot or UI callback is retained.
        if (rendererReady && !framePermitReady && !CanRecordAheadLocked())
        {
            workerRunning = true;
            var cancellation = frameWaitCancellation = new CancellationTokenSource();
            long permitRevision = revision;
            workerTask = Task.Run(() => WaitForFramePermitAsync(permitRevision, cancellation));
            return;
        }
        capturePosted = true;
        long version = revision, token = ++capturePostToken;
        capturePostedAt = InteractionDiagnostics.IsEnabled ? Stopwatch.GetTimestamp() : 0;
        InteractionDiagnostics.Record("capture.post", EditorInteractionTrace.CurrentInput);
        Dispatcher.UIThread.Post(() => CapturePendingFrame(version, token), DispatcherPriority.Background);
    }

    private bool TryRetryLightingFrame()
    {
        if (!HasRendererError || !canRetryLightingFrame || CurrentLightingInputs() == lightingAtCapture) return false;
        RestartRenderer();
        LightingFrameRetrying?.Invoke();
        return true;
    }

    /// <summary>Retries a failed backend or rebuilds it after explicit mapping changes.</summary>
    public void RestartRenderer()
    {
        Dispatcher.UIThread.VerifyAccess();
        lock (workerGate) { InvalidateRecordingAheadLocked(); frameWaitCancellation?.Cancel(); framePermitReady = false; revision++; rendererReady = false; failed = false; pending = null; capturePosted = false; capturePostToken++; capturedDemandSequence = demandSequence; sceneInputRequests = []; poseFrameAdmission.Clear(); }
        HasRendererError = false; canRetryLightingFrame = false; PrepareNextFrame();
    }

    /// <summary>Releases preview GPU resources before offline export while retaining the native
    /// viewport and its editing state. The caller keeps preview capture suspended until export ends.</summary>
    public async Task SuspendAndReleaseResourcesAsync(CancellationToken cancellationToken = default)
    {
        Dispatcher.UIThread.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposing || disposed, this);
        if (!IsSuspended) throw new InvalidOperationException("Suspend preview capture before releasing its resources.");
        cancellationToken.ThrowIfCancellationRequested();
        Task<Exception?> release;
        lock (workerGate)
        {
            InvalidateRecordingAheadLocked();
            frameWaitCancellation?.Cancel(); framePermitReady = false;
            pending = null; revision++; rendererReady = false; capturePosted = false; capturePostToken++; capturedDemandSequence = demandSequence; sceneInputRequests = []; poseFrameAdmission.Clear();
            var running = workerTask;
            // Track cleanup as the worker too: native teardown must join it before destroying
            // the HWND. No UI callback is awaited by either the render worker or this cleanup.
            release = Task.Run(async () =>
            {
                try
                {
                    try { await running.ConfigureAwait(false); }
                    finally { await ReleaseRendererAsync().ConfigureAwait(false); }
                    return (Exception?)null;
                }
                // The awaiting operation reports cleanup errors. Keep the lifetime join task
                // successful so an already reported error cannot interrupt later HWND teardown.
                catch (Exception error) { return error; }
            });
            workerTask = release;
        }
        // Resource disposal is atomic. Finish it before observing cancellation so the caller
        // cannot resume preview capture while the old renderer is still being released.
        var releaseError = await release;
        ObjectDisposedException.ThrowIf(disposed, this);
        AdapterName = null; AdapterLuid = 0; Statistics = null;
        if (releaseError is not null) ExceptionDispatchInfo.Capture(releaseError).Throw();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void CapturePendingFrame(long version, long token)
        => RunCapture(version, token, CapturePendingFrameCore);

    // Shared by the real callback and deterministic headless tests. Capture is always UI-owned.
    private void RunCapture(long version, long token, Action capture)
    {
        bool advance;
        lock (workerGate)
        {
            if (!capturePosted || token != capturePostToken || version != revision) return;
            advance = playbackActive && rendererReady && presentationPaced && accepting && !failed && !disposed && !IsSuspended
                && !workerRunning && !captureInProgress && PlaybackAdvance is not null;
        }
        // Advance before this capture records its demand, so the advance's own RequestRender is
        // coalesced into this capture instead of superseding it. All checks below run again.
        if (advance) PlaybackAdvance!();
        lock (workerGate)
        {
            if (!capturePosted || token != capturePostToken || version != revision) return;
            capturePosted = false;
            if (!accepting || failed || disposed || IsSuspended || !HasCaptureSurface) return;
            if (workerRunning || captureInProgress) return;
            captureInProgress = true;
            capturedDemandSequence = demandSequence;
        }
        try
        {
            lightingAtCapture = CurrentLightingInputs();
            capture();
        }
        catch (Exception error)
        {
            LogFailure?.Invoke(error, lightingAtCapture.Draft ?? lightingAtCapture.Authored);
            long failureToken;
            lock (workerGate)
            {
                // Suspension invalidates the capture even if it resumes synchronously
                // without changing the renderer revision before this callback throws.
                if (revision != version || token != capturePostToken || !accepting || disposed || IsSuspended) return;
                failed = true; pending = null; capturedDemandSequence = demandSequence; capturePosted = false;
                failureToken = ++capturePostToken; poseFrameAdmission.Clear();
            }
            if (IsCurrentCapture(version, failureToken))
            {
                canRetryLightingFrame = true;
                HasRendererError = true;
                if (!TryRetryLightingFrame())
                {
                    SetPreparingFrame(false);
                    if (IsCurrentCapture(version, failureToken)) Error?.Invoke(error);
                }
            }
        }
        finally
        {
            lock (workerGate) { captureInProgress = false; ScheduleCaptureLocked(); }
        }
    }

    private void CapturePendingFrameCore()
    {
        using var captureMeasure = InteractionDiagnostics.Measure("capture.execute", EditorInteractionTrace.CurrentInput);
        if (capturePostedAt != 0) InteractionDiagnostics.Record("capture.queue-wait", EditorInteractionTrace.CurrentInput,
            elapsedTicks: Stopwatch.GetTimestamp() - capturePostedAt);
        if (disposed || IsSuspended || !TryGetCaptureSize(out int width, out int height)) return;
        long version;
        long epoch;
        bool ready;
        bool recordAhead;
        bool playback;
        IReadOnlyList<SceneObjectRenderRequest> requests;
        lock (workerGate)
        {
            if (!accepting || failed) return;
            version = revision; epoch = recordingEpoch; ready = rendererReady; requests = sceneInputRequests;
            playback = playbackActive;
            recordAhead = ready && !framePermitReady;
            if (recordAhead && (!CanRecordAheadLocked() || width != presentedWidth || height != presentedHeight))
            {
                InvalidateRecordingAheadLocked();
                demandSequence++;
                return;
            }
        }
        {
            // Initialization discovers the renderer's selected input requests first. Never
            // present a dedicated material with an incomplete first-frame input snapshot.
            SceneProjectRenderSnapshot? origin = null;
            long diagnosticSession = InteractionDiagnostics.SessionId;
            long captureStartedAt = diagnosticSession == 0 ? 0 : Stopwatch.GetTimestamp();
            if (cameraGizmoCaptured && CameraController?.IsDragging != true) ReleaseCameraGizmoCapture();
            if (mainLightCaptured && MainLightViewport?.IsDragging != true) ReleaseMainLightCapture();
            bool interactive = playback || IsInteractiveGestureActive();
            var frame = ready ? CaptureFrame(width, height, requests, interactive, out origin) : null;
            if (frame is not null && requireCurrentPoseInput)
            {
                if ((currentPoseInputPending ?? PoseInputPending)?.Invoke() == true) return;
                requireCurrentPoseInput = false;
                currentPoseInputPending = null;
            }
            long captureCompletedAt = diagnosticSession == 0 ? 0 : Stopwatch.GetTimestamp();
            var timeline = ObserveDiagnosticTimeline();
            var previewQuality = EffectivePreviewQuality;
            var candidate = new EditorPoseFrameCandidate(childWindow, width, height, version, previewQuality, renderBinding,
                frame, preparationToken, origin, BoneController?.PresentationIdentity, LightController?.PresentationIdentity,
                BoneController?.IsDragging == true, LightController?.IsDragging == true,
                BoneController?.IsDragging == true && PoseInputPending?.Invoke() == true);
            var work = new RenderWork(childWindow, width, height, version, previewQuality, renderBinding, frame, preparationToken, candidate,
                EditorInteractionTrace.InputFor(origin), diagnosticSession == 0 ? 0 : InteractionDiagnostics.NextId(),
                diagnosticSession == 0 ? 0 : Stopwatch.GetTimestamp(), diagnosticSession,
                diagnosticSession == 0 ? null : new(captureStartedAt, captureCompletedAt,
                    timeline.SessionId == diagnosticSession && timeline.Revision == version ? timeline.SourceFrame : null,
                    timeline.SessionId == diagnosticSession && timeline.Revision == version ? timeline.InputId : 0))
            { RecordingEpoch = epoch, RecordAhead = recordAhead, PluginRenderState = pluginRenderState };
            if (frame is not null) RecordWorkStage("capture.snapshot", work,
                elapsedTicks: captureStartedAt == 0 ? 0 : captureCompletedAt - captureStartedAt);
            QueueWork(work);
        }
    }

    private PreviewFrame CaptureFrame(int width, int height, IReadOnlyList<SceneObjectRenderRequest> requests,
        bool interactive, out SceneProjectRenderSnapshot? origin)
    {
        origin = null;
        PreviewFrame frame;
        if (project is { } owner)
        {
            var snapshot = SnapshotProvider?.Invoke(requests) ?? owner.CaptureRenderSnapshot(requests);
            origin = snapshot;
            // Keep this transport aligned with ViewPlaybackOwner.ProjectOwner.Snapshot.
            frame = new(width, height, snapshot.SourceFrame, snapshot.Scene, snapshot.Camera, snapshot.Light, snapshot.SelfShadow)
            {
                ResolvedCamera = snapshot.ResolvedCamera,
                CameraParentTransform = snapshot.CameraParentTransform,
                MorphChannels = snapshot.MorphChannels,
                RenderingStyles = snapshot.RenderingStyles,
                SceneInputs = snapshot.SceneInputs
            };
        }
        else
        {
            var empty = new OriginalFrameScene(new(SceneSnapshot.CreateEmpty(emptyCamera), []));
            frame = new(width, height, 0, empty, null, null, null) { ResolvedCamera = emptyCamera };
        }
        sampledCameraPose = frame.Camera;
        if (manualLightPose is { } light) frame = frame with { Light = light };
        if (manualSelfShadowPose is { } selfShadow) frame = frame with { SelfShadow = selfShadow };
        if (isPilotingCamera)
        {
            if (manualCameraPose is { } editorCamera)
                frame = frame with
                {
                    Camera = editorCamera, ResolvedCamera = ResolveCamera(editorCamera),
                    CameraParentTransform = editorCamera.ParentModelIndex >= 0 ? project?.ResolveCameraParentTransform(editorCamera) : null
                };
            else if (frame.Camera is null && frame.ResolvedCamera is null)
                frame = frame with { ResolvedCamera = emptyCamera };
        }
        else
        {
            var freePose = EnsureFreeEditorCameraPose();
            frame = frame with
            {
                Camera = freePose, ResolvedCamera = ResolveCamera(freePose),
                CameraParentTransform = null
            };
        }

        currentCamera = frame.ResolvedCamera ?? frame.Camera?.CreateCamera() ?? emptyCamera;
        var scene = frame.Scene;
        var options = (scene.Options ?? new(OriginalAlphaBlendMode.Normal, true, false)) with { BackgroundColor = Vector4.One };
        var overlay = scene.EditorOverlay;
        if (showWorldGuides)
        {
            var guides = WorldGuides.BuildOverlay(currentCamera, width, height);
            var existing = overlay?.Lines.ToArray() ?? [];
            overlay = new(guides.Lines.Take(ViewportOverlaySnapshot.MaxLines - existing.Length).Concat(existing));
        }
        scene = new(scene.Surface, scene.Outline, scene.OutlineOptions, options, scene.Materials, scene.Lighting, overlay);
        frame = frame with
        {
            Scene = scene,
            TemporalState = new() { HistoryGeneration = historyGeneration, CameraCutKey = cameraCutKey, Interactive = interactive }
        };
        frame = CameraController?.Decorate(frame, currentCamera) ?? frame;
        if (cameraGizmoCaptured && CameraController?.IsDragging != true) ReleaseCameraGizmoCapture();
        frame = FrameDecorator?.Invoke(frame) ?? frame;
        frame = MainLightViewport?.Decorate(frame, currentCamera) ?? frame;
        if (mainLightCaptured && MainLightViewport?.IsDragging != true) ReleaseMainLightCapture();
        return frame;
    }

    private void QueueWork(RenderWork work)
    {
        lock (workerGate)
        {
            if (!accepting || failed || disposed || IsSuspended || work.Revision != revision) return;
            if (pending is { } replaced) RecordWorkStage("render.superseded", replaced);
            pending = work;
            if (workerRunning) return;
            workerRunning = true;
            workerTask = Task.Run(RenderPendingAsync);
        }
    }

    // Admission belongs to the snapshot actually taken by the worker. A pending snapshot
    // superseded before dequeue must never become the last admitted pose.
    private RenderWork? TakePendingWork()
    {
        lock (workerGate)
        {
            var work = pending; pending = null;
            if (work is null || !accepting || failed || disposed || IsSuspended ||
                work.Revision != revision || demandSequence != capturedDemandSequence) return null;
            if (work.RecordAhead && (work.RecordingEpoch != recordingEpoch || !CanRecordAheadLocked())) return null;
            if (!poseFrameAdmission.TryAdmit(work.PoseCandidate))
            { RecordWorkStage("render.suppressed", work); return null; }
            if (work.Frame is not null) framePermitReady = false;
            if (work.RecordAhead) aheadCancellation = new();
            RecordWorkStage("render.admitted", work);
            return work;
        }
    }

    private async Task WaitForFramePermitAsync(long version, CancellationTokenSource cancellation)
    {
        try
        {
            long startedAt = InteractionDiagnostics.IsEnabled ? Stopwatch.GetTimestamp() : 0;
            await renderer!.WaitForNextFrameAsync(cancellation.Token).ConfigureAwait(false);
            if (startedAt != 0) InteractionDiagnostics.Record("render.frame-permit-wait", 0,
                elapsedTicks: Stopwatch.GetTimestamp() - startedAt);
            lock (workerGate)
            {
                if (!cancellation.IsCancellationRequested && accepting && !disposed && !IsSuspended && revision == version)
                    framePermitReady = true;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { await FailRendererAsync(error, version).ConfigureAwait(false); }
        finally
        {
            lock (workerGate)
            {
                frameWaitCancellation = null;
                cancellation.Dispose();
                CompleteActiveWorkLocked();
            }
        }
    }

    private async Task RenderPendingAsync()
    {
        {
            var work = TakePendingWork();
            if (work is null) { CompleteActiveWork(); return; }
            var cancellation = work.RecordAhead ? aheadCancellation! : null;
            RecordWorkStage("render.dequeued", work,
                elapsedTicks: work.QueuedAt == 0 ? 0 : Stopwatch.GetTimestamp() - work.QueuedAt);
            try
            {
                if (renderer is null || rendererRevision != work.Revision)
                {
                    await ReleaseRendererAsync().ConfigureAwait(false);
                    RendererInitializationStarted?.Invoke();
                    try
                    {
                        renderer = headlessRendererFactory is { } factory
                            ? factory(new(work.Width, work.Height, work.Quality))
                                ?? throw new InvalidOperationException("The viewport renderer factory returned null.")
                            : work.Binding.CreatePreview(work.Window, new(work.Width, work.Height, work.Quality))
                                ?? throw new InvalidOperationException("The selected render engine returned no viewport renderer.");
                    }
                    catch (Exception error)
                    {
                        if (error is IEditorRenderInitializationCleanup cleanup) failedCreationCleanup = cleanup;
                        throw;
                    }
                    rendererRevision = work.Revision; rendererWidth = work.Width; rendererHeight = work.Height;
                    var requests = Array.AsReadOnly(renderer.SceneInputRequests.ToArray());
                    string adapter = renderer.AdapterName;
                    long adapterLuid = renderer.AdapterLuid;
                    bool warp = renderer.IsWarp, paced = renderer.PacesPresentation;
                    lock (workerGate)
                    {
                        if (accepting && revision == work.Revision) { sceneInputRequests = requests; rendererReady = true; presentationPaced = paced; framePermitReady = false; demandSequence++; }
                    }
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsCurrent(work.Revision)) return;
                        AdapterName = adapter; AdapterLuid = adapterLuid; IsWarp = warp;
                    }, DispatcherPriority.Background);
                    return;
                }
                if (work.Frame is not { } frame) return;
                await renderer.UpdateQualityAsync(work.Quality).ConfigureAwait(false);
                if (work.PluginRenderState is { } prs && appliedPluginRenderRevision != prs.Revision)
                {
                    await renderer.UpdateStyleGlobalParametersAsync(prs.StyleGlobalParameters).ConfigureAwait(false);
                    await renderer.UpdatePostProcessStackAsync(prs.PostProcessStack, prs.PostProcessCatalog).ConfigureAwait(false);
                    await renderer.UpdateSkyEnvironmentAsync(prs.SkyEnvironment, prs.SkyCatalog).ConfigureAwait(false);
                    appliedPluginRenderRevision = prs.Revision;
                }
                if (rendererWidth != work.Width || rendererHeight != work.Height)
                {
                    await renderer.ResizeAsync(work.Width, work.Height).ConfigureAwait(false);
                    rendererWidth = work.Width; rendererHeight = work.Height;
                }
                long presentStarted = InteractionDiagnostics.IsEnabled ? Stopwatch.GetTimestamp() : 0;
                RecordWorkStage("render.present-start", work);
                if (cancellation is not null)
                    await renderer.PresentAheadAsync(frame, cancellation.Token).ConfigureAwait(false);
                else await renderer.PresentAsync(frame).ConfigureAwait(false);
                RecordWorkStage("render.present-return", work,
                    elapsedTicks: presentStarted == 0 ? 0 : Stopwatch.GetTimestamp() - presentStarted);
                var statistics = renderer.Statistics;
                lock (workerGate)
                {
                    if (work.RecordingEpoch == recordingEpoch)
                    {
                        recordingAheadReady = renderer.SupportsRecordingAhead;
                        presentedWidth = work.Width; presentedHeight = work.Height;
                    }
                }
                if (InteractionDiagnostics.IsEnabled)
                {
                    void Stage(string name, double milliseconds, long value = 0, long bytes = 0)
                        => RecordWorkStage(name, work, value,
                            elapsedTicks: (long)(milliseconds * Stopwatch.Frequency / 1000d), allocatedBytes: bytes);
                    if (statistics.Frame is { } gpu)
                    {
                        if (gpu.RecordCpuMilliseconds is { } record)
                            Stage("render.record", record, gpu.FrameId ?? 0, gpu.RecordAllocatedBytes ?? 0);
                        if (gpu.LastSlotWaitMilliseconds is { } slotWait) Stage("render.slot-fence-wait", slotWait);
                        if (gpu.SubmitCpuMilliseconds is { } submit) Stage("render.submit", submit, gpu.SubmissionCount ?? 0);
                        if (gpu.SubmittedFence is { } submittedFence) Stage("gpu.submitted-fence", 0, unchecked((long)submittedFence));
                        if (gpu.CompletedFence is { } completedFence) Stage("gpu.completed-fence", 0, unchecked((long)completedFence));
                        if (gpu.PendingFrames is { } pendingFrames) Stage("gpu.pending-frames", 0, pendingFrames);
                        if (gpu.SceneRecordCpu is { } scene)
                        {
                            Stage("render.surface-bounds", scene.SurfaceBoundsBuild.CpuMilliseconds);
                            Stage("render.outline-bounds", scene.OutlineBoundsBuild.CpuMilliseconds);
                        }
                    }
                    if (statistics.Timing is { } timing) Stage("render.present-wait", timing.PresentWaitMilliseconds);
                }
                long callbackPostedAt = InteractionDiagnostics.IsEnabled ? Stopwatch.GetTimestamp() : 0;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsCurrent(work.Revision) || work.RecordAhead && !IsCurrentRecordingEpoch(work.RecordingEpoch)) return;
                    backendRetryUsed = false; // A rebuilt device has recovered only after it presents a frame.
                    ObserveDiagnosticTimeline(); // UI-only clock refresh; this is not a scan-out observation.
                    RecordWorkStage("render.ui-presented", work,
                        elapsedTicks: callbackPostedAt == 0 ? 0 : Stopwatch.GetTimestamp() - callbackPostedAt);
                    BoneController?.FramePresented(frame);
                    LightController?.FramePresented(frame);
                    MainLightViewport?.FramePresented(frame);
                    CameraController?.FramePresented(frame);
                    Statistics = statistics;
                    if (work.PreparationToken == preparationToken) SetPreparingFrame(false);
                    FramePresented?.Invoke(statistics);
                    // Playback keeps one demand behind each present; the next frame permit paces it.
                    // Stationary progressive path tracing also continues frame-by-frame until converged.
                    if (ShouldRequestNextFrameAfterPresent(frame, statistics)) RequestRender();
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true) { }
            catch (Exception error)
            {
                await FailRendererAsync(error, work.Revision, work.Frame?.Scene.Lighting).ConfigureAwait(false);
            }
            finally
            {
                lock (workerGate)
                {
                    aheadCancellation = null;
                    cancellation?.Dispose();
                    CompleteActiveWorkLocked();
                }
            }
        }
    }

    private async Task FailRendererAsync(Exception error, long version, SceneLightingSnapshot? lights = null)
    {
        // Keep the original failure even if GPU cleanup hangs or device recreation fails.
        LogFailure?.Invoke(error, lights);
        bool released = true;
        try { await ReleaseRendererAsync().ConfigureAwait(false); }
        catch (Exception cleanupError)
        {
            released = false;
            error.Data["ViewportCleanupError"] = cleanupError;
        }
        lock (workerGate)
        {
            if (revision == version) { failed = true; rendererReady = false; framePermitReady = false; pending = null; capturedDemandSequence = demandSequence; capturePosted = false; capturePostToken++; poseFrameAdmission.Clear(); }
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(version)) return;
            // Device removal, a failed frame permit, and factory/presentation failures can
            // leave the swapchain black even when no user input changes. Rebuild once and
            // capture the current scene again. Keep ownership of incomplete native cleanup.
            if (released && !backendRetryUsed)
            {
                backendRetryUsed = true;
                RestartRenderer();
                return;
            }
            canRetryLightingFrame = released;
            HasRendererError = true;
            // A newer edit can arrive while the old frame is presenting or releasing GPU resources.
            if (TryRetryLightingFrame()) return;
            SetPreparingFrame(false);
            if (IsCurrent(version)) Error?.Invoke(error);
        }, DispatcherPriority.Background);
    }

    private void CompleteActiveWork()
    {
        lock (workerGate) CompleteActiveWorkLocked();
    }

    private void CompleteActiveWorkLocked()
    {
        workerRunning = false;
        ScheduleCaptureLocked();
    }

    // Only the UI thread reads the borrowed project clock. A worker sees the latest published
    // observation, not an assertion about the timeline at GPU execution or physical scan-out.
    private DiagnosticTimelineObservation ObserveDiagnosticTimeline()
    {
        long session = InteractionDiagnostics.SessionId;
        if (session == 0) return default;
        Dispatcher.UIThread.VerifyAccess();
        double? sourceFrame;
        try { sourceFrame = project?.CurrentFrame; }
        catch (ObjectDisposedException) { sourceFrame = null; } // Diagnostics must not fault teardown.
        long observedAt = Stopwatch.GetTimestamp(), input = EditorInteractionTrace.CurrentInput;
        lock (workerGate)
        {
            var observation = new DiagnosticTimelineObservation(session, revision, sourceFrame, observedAt, input);
            latestDiagnosticTimeline = observation;
            return observation;
        }
    }

    private void RecordWorkStage(string stage, RenderWork work, long value = 0,
        long elapsedTicks = 0, long allocatedBytes = 0)
    {
        long session = work.InputSessionId;
        if (!InteractionDiagnostics.IsEnabled || session == 0 || session != InteractionDiagnostics.SessionId) return;
        DiagnosticTimelineObservation timeline;
        lock (workerGate) timeline = latestDiagnosticTimeline;
        if (timeline.SessionId != session || timeline.Revision != work.Revision) timeline = default;
        long observedAt = Stopwatch.GetTimestamp();
        var capture = work.DiagnosticCapture;
        long completedAt = capture?.CompletedAt ?? 0;
        static string Number(double? frame) => frame?.ToString("R", CultureInfo.InvariantCulture) ?? "n/a";
        // These are Host transport creation timestamps, not the original pose/storage creation
        // time. Existing stage ElapsedTicks keep their original duration meanings. GPU statistics
        // are emitted after Present returns; stageObservedAt is the metadata observation time.
        string detail = string.Create(CultureInfo.InvariantCulture,
            $"sourceFrame={Number(work.Frame?.SourceFrame)};timelineAtCapture={Number(capture?.TimelineFrameAtCapture)};latestObservedTimelineFrame={Number(timeline.SourceFrame)};timelineObservedAt={timeline.ObservedAt};timelineInputId={timeline.InputId};captureInputId={capture?.ObservedInputId ?? 0};captureStartedAt={capture?.StartedAt ?? 0};captureCompletedAt={completedAt};queuedAt={work.QueuedAt};stageObservedAt={observedAt};captureAgeTicks={(completedAt == 0 ? -1 : observedAt - completedAt)};queueAgeTicks={(work.QueuedAt == 0 ? -1 : observedAt - work.QueuedAt)}");
        // RecordForSession pins one session reference before writing, closing the Start/Stop
        // race between the fast guard above and insertion into the bounded diagnostic ring.
        InteractionDiagnostics.RecordForSession(session, stage, work.InputId, work.FrameId, value,
            detail, elapsedTicks, allocatedBytes);
    }

    private bool IsCurrent(long version)
    {
        lock (workerGate) return !disposed && accepting && version == revision;
    }
    private bool IsPacedPlayback()
    {
        lock (workerGate) return playbackActive && rendererReady && presentationPaced;
    }

    private bool IsInteractiveGestureActive() =>
        interactiveScrubbing
        || dragButton != 0
        || CameraController?.IsDragging == true
        || BoneController?.IsDragging == true
        || LightController?.IsDragging == true
        || MainLightViewport?.IsDragging == true;

    private bool ShouldRequestNextFrameAfterPresent(PreviewFrame presentedFrame, EditorViewportPresentationStatistics statistics)
    {
        if (disposing || disposed || IsSuspended) return false;
        if (PlaybackAdvance is not null && IsPacedPlayback()) return true;
        if (IsInteractiveGestureActive()) return false;
        lock (workerGate)
        {
            if (playbackActive) return false;
        }
        if (statistics.Frame?.PathTracing is not { Active: true } pathTracing) return false;
        if (pathTracing.CanContinueProgressiveAccumulation) return true;
        return presentedFrame.TemporalState.Interactive
            && pathTracing.CanUpgradeInteractiveSamples;
    }

    private void ResumePathTracingAfterInteractionIfNeeded()
    {
        if (disposing || disposed || IsSuspended || IsInteractiveGestureActive()) return;
        lock (workerGate)
        {
            if (playbackActive) return;
        }
        if (Statistics?.Frame?.PathTracing is not { Active: true } pathTracing) return;
        if (pathTracing.CanContinueProgressiveAccumulation
            || pathTracing.CanUpgradeInteractiveSamples)
            RequestRender();
    }

    private bool IsCurrentRecordingEpoch(long epoch)
    {
        lock (workerGate) return epoch == recordingEpoch;
    }

    private bool IsCurrentCapture(long version, long token)
    {
        lock (workerGate) return !disposed && accepting && !IsSuspended && version == revision && token == capturePostToken;
    }

    private async ValueTask ReleaseRendererAsync()
    {
        if (failedCreationCleanup is { } cleanup)
        {
            await cleanup.DisposeAsync().ConfigureAwait(false);
            failedCreationCleanup = null;
        }
        if (renderer is { } previous)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
            renderer = null;
        }
        rendererRevision = -1;
        appliedPluginRenderRevision = -1;
    }

    private void StopRenderer()
    {
        Task running;
        lock (workerGate)
        {
            accepting = false; pending = null; rendererReady = false; revision++; capturePosted = false; capturePostToken++; capturedDemandSequence = demandSequence; poseFrameAdmission.Clear();
            InvalidateRecordingAheadLocked();
            frameWaitCancellation?.Cancel(); framePermitReady = false;
            running = workerTask;
        }
        running.GetAwaiter().GetResult(); // Worker never awaits a UI callback.
        ReleaseRendererAsync().AsTask().GetAwaiter().GetResult();
        lock (workerGate) sceneInputRequests = [];
        AdapterName = null; AdapterLuid = 0; Statistics = null;
        SetPreparingFrame(false);
    }
}
