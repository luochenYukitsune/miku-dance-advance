// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.FFmpeg;
using Yukiori.ViewOutput.Images;

namespace Mda.App;

/// <summary>Exports a detached project snapshot through the existing offline pipeline. Call on the
/// workspace's UI owner while editing is blocked; the live workspace is never advanced or disposed.</summary>
public static partial class EditorExportService
{
    public static Task<ExportResult> ExportAsync(EditorProjectWorkspace workspace, OutputSettingsDraft draft,
        string? ffmpegPath, string? ffprobePath, IProgress<ExportTaskProgress>? progress = null,
        CancellationToken token = default)
        => ExportCoreAsync(workspace, draft, ffmpegPath, ffprobePath, progress, null, token, null);

    internal static Task<ExportResult> ExportWithDocumentGuardAsync(EditorProjectWorkspace workspace, OutputSettingsDraft draft,
        string? ffmpegPath, string? ffprobePath, Action<Guid> validateDocumentId,
        IProgress<ExportTaskProgress>? progress = null, CancellationToken token = default)
        => ExportCoreAsync(workspace, draft, ffmpegPath, ffprobePath, progress, null, token, null,
            validateDocumentId ?? throw new ArgumentNullException(nameof(validateDocumentId)));

    internal static Task<ExportResult> ExportWithResourcesAsync(EditorProjectWorkspace workspace, OutputSettingsDraft draft,
        string? ffmpegPath, string? ffprobePath, IProgress<ExportTaskProgress>? progress,
        IProgress<ViewRendererDeviceInfo>? devices, CancellationToken token, ExportDiagnosticSession? diagnostics = null)
        => ExportCoreAsync(workspace, draft, ffmpegPath, ffprobePath, progress, devices, token, diagnostics);

    private static async Task<ExportResult> ExportCoreAsync(EditorProjectWorkspace workspace, OutputSettingsDraft draft,
        string? ffmpegPath, string? ffprobePath, IProgress<ExportTaskProgress>? progress,
        IProgress<ViewRendererDeviceInfo>? devices, CancellationToken token, ExportDiagnosticSession? diagnostics,
        Action<Guid>? validateDocumentId = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(draft);
        validateDocumentId?.Invoke(workspace.DocumentId);
        bool ownsDiagnostics = diagnostics is null;
        diagnostics ??= ExportDiagnosticSession.Start(workspace, draft);
        EditorRenderCleanupLedger.ExportLease? cleanupLease = null;
        Exception? failure = null;
        bool rejectedBeforeStart = false;
        try
        {
            diagnostics.ReportPhase("request.validate");
            draft.Validate(); token.ThrowIfCancellationRequested();
            // Await on the caller's UI context: project binding below still belongs to that owner.
            // A retained native owner must be destroyed before any new detached session is created.
            cleanupLease = await workspace.RenderCleanup.EnterExportAsync(token);
            var (tools, binding, effectiveRequest, snapshot, audioTrack, runHooks, pluginSinkProvider, pluginService) =
                await workspace.CaptureExportInputsAsync(() =>
                {
                    if (validateDocumentId is not null)
                    {
                        try { validateDocumentId(workspace.DocumentId); }
                        catch { rejectedBeforeStart = true; throw; }
                    }
                    var source = workspace.Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
                    if (draft.Request.Plan.EndFrame > source.DurationFrames)
                        throw new ArgumentOutOfRangeException(nameof(draft), EditorLocalization.Text("输出区间超出工程的最后关键帧。"));
                    // Resolve tools before preparing the solver graph. Never install tools or search PATH.
                    FfmpegToolchain? resolvedTools = draft.MediaKind == OutputMediaKind.Video
                        ? new(RequireToolPath(ffmpegPath, "FFmpeg"), RequireToolPath(ffprobePath, "FFprobe")) : null;
                    var capturedBinding = workspace.CaptureRenderBinding();
                    var requested = draft.Request;
                    // A saved draft may be reused after importing another model or opening another PMA.
                    if (draft.AutomaticAntialiasing && requested.Quality is { } quality)
                        requested = requested with { Quality = EditorRenderEngineOptions.ResolveExportAa(workspace, draft, quality) };
                    var preparedRequest = capturedBinding.PrepareExport(requested);
                    diagnostics.ReportEffectiveRequest(preparedRequest);
                    diagnostics.ReportPhase("snapshot.freeze");
                    var capturedSnapshot = source.CapturePosePreviewRequestWithCancellation(new Dictionary<Guid, Yukiori.Formats.VmdMotion>(), token);
                    // Freeze the immutable selected track on its UI owner. PCM parsing and the private
                    // range crop stay on the export worker; PNG outputs never consume audio.
                    var capturedAudio = draft.MediaKind == OutputMediaKind.Video
                        ? EditorSceneAudioInputs.CaptureEnabled(source.Media) : null;
                    var modelRoles = source.Objects.ToDictionary(
                        obj => obj.Id,
                        obj => (WorkspaceModelRole)source.GetModelPurpose(obj.Id).Role);
                    var activePluginService = workspace.PluginService;
                    var sinkProvider = ResolvePluginSinkProvider(draft, activePluginService);
                    var hooks = BuildExportRunHooks(draft, activePluginService, modelRoles, sinkProvider is not null);
                    return (resolvedTools, capturedBinding, preparedRequest, capturedSnapshot, capturedAudio, hooks, sinkProvider, activePluginService);
                }, token);
            pluginService?.EventBus.Publish(new ExportLifecycleEvent(
                DateTimeOffset.UtcNow,
                PluginExportStage.Started,
                draft.Destination,
                effectiveRequest.Plan.FrameCount));
            // The owner suspends editing/preview capture while an independent solver graph is prepared.
            // Immutable model/texture assets can be shared; authored motions, physics and playback clocks cannot.
            // This also permits rendering a valid PMM motion whose names do not fit VMD serialization fields.
            var result = await Task.Run(async () =>
            {
                var videoOptions = draft.VideoOptions is null ? null
                    : draft.VideoOptions with { AudioInput = audioTrack is null ? null : new SceneAudioExportInput(audioTrack) };
                diagnostics.CaptureFileIdentities();
                diagnostics.ReportPhase("session.create");
                var coordinator = ExportCoordinator.ForProject(cancellation =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    diagnostics.ReportPhase("session.create");
                    return ValueTask.FromResult(snapshot.CreateSession(EditorProjectWorkspace.CreatePhysicsProvider(), cancellation));
                }, async (request, cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    diagnostics.ReportPhase("renderer.create");
                    IViewRenderer renderer;
                    if (draft.AutomaticAntialiasing)
                        request = request with { AllowMsaaFallback = true };
                    try { renderer = workspace.RenderCleanup.Track(binding.CreateCapture(request, draft.BackgroundColor)); }
                    catch (Exception error)
                    {
                        if (error is IEditorRenderInitializationCleanup cleanup) workspace.RenderCleanup.Retain(cleanup);
                        throw;
                    }
                    try
                    {
                        diagnostics.ReportRenderer(renderer.Capabilities.BackendId);
                        if (renderer is IViewRendererDeviceInfoProvider provider)
                        {
                            var device = provider.DeviceInfo;
                            diagnostics.ReportDevice(device);
                            devices?.Report(device);
                        }
                        return renderer;
                    }
                    catch (Exception error)
                    {
                        try { await renderer.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception cleanup) { try { error.Data["ViewOutputRendererNotificationCleanupError"] = cleanup; } catch { } }
                        throw;
                    }
                });
                IFrameSink sink;
                if (pluginSinkProvider is not null)
                {
                    var sinkOpts = draft.PluginOptions;
                    var pluginSink = pluginSinkProvider.CreateSink(new ExportSinkCreateContext(draft.Destination, sinkOpts?.SinkOptions));
                    sink = new PluginExportSinkAdapter(
                        pluginSink,
                        draft.Destination,
                        sinkOpts?.HasAudio ?? false,
                        sinkOpts?.AudioSampleRate ?? 0,
                        sinkOpts?.AudioChannels ?? 0);
                }
                else
                {
                    sink = draft.MediaKind switch
                    {
                        OutputMediaKind.PngImage => new PngFrameSink(draft.Destination),
                        OutputMediaKind.PngSequence => new PngSequenceSink(draft.Destination),
                        OutputMediaKind.Video => new FfmpegFrameSink(tools!, videoOptions!),
                        _ => throw new ArgumentOutOfRangeException(nameof(draft))
                    };
                }
                var recordedProgress = new ExportDiagnosticProgress(diagnostics, progress);
                diagnostics.ReportPhase("export.run");
                try
                {
                    return await coordinator.RunAsync(effectiveRequest, new ExportDiagnosticSink(sink, diagnostics), runHooks, recordedProgress, token).ConfigureAwait(false);
                }
                finally { diagnostics.CaptureFinalNativeModules(); }
            }, token).ConfigureAwait(false);
            pluginService?.EventBus.Publish(new ExportLifecycleEvent(
                DateTimeOffset.UtcNow,
                PluginExportStage.Completed,
                draft.Destination,
                result.CompletedFrames));
            return result;
        }
        catch (Exception error)
        {
            failure = error;
            diagnostics.RecordFailure(error);
            if (!rejectedBeforeStart)
            {
                var stage = error is OperationCanceledException && token.IsCancellationRequested
                    ? PluginExportStage.Canceled
                    : PluginExportStage.Failed;
                workspace.PluginService?.EventBus.Publish(new ExportLifecycleEvent(
                    DateTimeOffset.UtcNow,
                    stage,
                    draft.Destination,
                    draft.Request.Plan.FrameCount,
                    error.Message));
            }
            throw;
        }
        finally
        {
            try
            {
                if (cleanupLease is not null)
                    await cleanupLease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                // Preserve the export/creation failure. The workspace keeps the actual owner,
                // independently of this diagnostic reference, for a later bounded retry.
                if (failure is not null)
                { try { failure.Data["EditorRenderCleanupRetryError"] = cleanup; } catch { } }
                else
                {
                    failure = cleanup;
                    if (diagnostics.OutputPublished)
                    {
                        try { cleanup.Data[ExportCoordinator.OutputPublishedDataKey] = true; } catch { }
                    }
                    diagnostics.RecordFailure(cleanup);
                    throw;
                }
            }
            finally
            {
                if (ownsDiagnostics)
                {
                    var finalState = failure is null ? ExportTaskState.Completed
                        : !diagnostics.OutputPublished && failure is OperationCanceledException && token.IsCancellationRequested
                            ? ExportTaskState.Cancelled : ExportTaskState.Failed;
                    diagnostics.Finish(finalState, failure);
                    diagnostics.Dispose();
                }
            }
        }
    }

    // Observe coordinator progress synchronously before forwarding to a possibly queued UI Progress<T>.
    private sealed class ExportDiagnosticProgress(ExportDiagnosticSession diagnostics, IProgress<ExportTaskProgress>? target)
        : IProgress<ExportTaskProgress>
    {
        public void Report(ExportTaskProgress value)
        { diagnostics.ReportProgress(value); target?.Report(value); }
    }

    private sealed class ExportDiagnosticSink(IFrameSink inner, ExportDiagnosticSession diagnostics) : IFrameSink
    {
        public ValueTask BeginAsync(ExportRequest request, CancellationToken token = default)
        { diagnostics.ReportPhase("sink.begin"); return inner.BeginAsync(request, token); }
        public ValueTask WriteAsync(Yukiori.Application.OfflineFrameSample sample, FrameBufferLease frame, CancellationToken token = default)
            => inner.WriteAsync(sample, frame, token);
        public async ValueTask CompleteAsync(CancellationToken token = default)
        {
            diagnostics.ReportPhase("sink.complete");
            await inner.CompleteAsync(token).ConfigureAwait(false);
            diagnostics.RecordPublication();
        }
        public ValueTask AbortAsync(Exception? error, CancellationToken token = default)
        { diagnostics.ReportPhase("sink.abort"); return inner.AbortAsync(error, token); }
        public ValueTask DisposeAsync()
        { diagnostics.ReportPhase("sink.dispose"); return inner.DisposeAsync(); }
    }

    private static ExportRunHooks? BuildExportRunHooks(
        OutputSettingsDraft draft,
        EditorPluginService? pluginService,
        IReadOnlyDictionary<Guid, WorkspaceModelRole> modelRoles,
        bool hasPluginSink = false)
    {
        var opts = draft.PluginOptions;
        var adapters = new List<IExportFrameProcessor>();

        if (opts?.DirectFrameProcessors is { Count: > 0 } direct)
        {
            foreach (var proc in direct)
            {
                if (proc is null) continue;
                StyleMaterialBindingData? paramOverride = null;
                opts.FrameProcessorParameters?.TryGetValue(proc.ProcessorId, out paramOverride);
                adapters.Add(new PluginExportFrameProcessorAdapter(new ExportFrameProcessorBinding(proc, paramOverride), modelRoles));
            }
        }

        if (pluginService is not null)
        {
            var registered = pluginService.ExportFrameProcessors;
            HashSet<string>? filter = opts?.FrameProcessorRegistrationIds is { Count: > 0 } ids
                ? new HashSet<string>(ids, StringComparer.Ordinal)
                : null;
            foreach (var ext in registered)
            {
                if (filter is not null
                    && !filter.Contains(ext.RegistrationId)
                    && !filter.Contains($"{ext.PluginId}:{ext.RegistrationId}"))
                    continue;
                if (opts?.FrameProcessorRegistrationIds is { Count: 0 })
                    continue;
                StyleMaterialBindingData? paramOverride = null;
                opts?.FrameProcessorParameters?.TryGetValue(ext.Value.ProcessorId, out paramOverride);
                adapters.Add(new PluginExportFrameProcessorAdapter(new ExportFrameProcessorBinding(ext.Value, paramOverride), modelRoles));
            }
        }

        if (adapters.Count == 0)
            return null;

        string fullDest = Path.GetFullPath(draft.Destination);
        string outputDir = !hasPluginSink && draft.MediaKind == OutputMediaKind.PngSequence
            ? Path.TrimEndingDirectorySeparator(fullDest)
            : (hasPluginSink && Directory.Exists(fullDest)
                ? Path.TrimEndingDirectorySeparator(fullDest)
                : (Path.GetDirectoryName(fullDest) ?? string.Empty));
        return new ExportRunHooks(adapters, outputDir);
    }

    private static IPluginExportSinkProvider? ResolvePluginSinkProvider(
        OutputSettingsDraft draft,
        EditorPluginService? pluginService)
    {
        var opts = draft.PluginOptions;
        if (opts?.DirectSinkProvider is { } direct)
            return direct;
        if (opts is null || (string.IsNullOrWhiteSpace(opts.SinkPluginId) && string.IsNullOrWhiteSpace(opts.SinkRegistrationId)))
            return null;
        if (pluginService is null)
            throw new InvalidOperationException("Plugin export sink requested but no EditorPluginService is attached.");

        foreach (var ext in pluginService.ExportSinkProviders)
        {
            bool pluginMatch = string.IsNullOrWhiteSpace(opts.SinkPluginId)
                || string.Equals(ext.PluginId, opts.SinkPluginId, StringComparison.Ordinal);
            bool regMatch = string.IsNullOrWhiteSpace(opts.SinkRegistrationId)
                || string.Equals(ext.RegistrationId, opts.SinkRegistrationId, StringComparison.Ordinal)
                || string.Equals(ext.Value.Metadata.SinkId, opts.SinkRegistrationId, StringComparison.Ordinal);
            if (pluginMatch && regMatch)
                return ext.Value;
        }
        throw new InvalidOperationException($"Export sink provider '{opts.SinkPluginId ?? opts.SinkRegistrationId}' is not active.");
    }

    private static string RequireToolPath(string? path, string name)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", name.ToLowerInvariant() + ".exe");
            if (File.Exists(bundled)) path = bundled;
        }
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException(EditorLocalization.Format("请在设置中选择 {0} 的完整可执行文件路径。", name));
        return path;
    }

}
