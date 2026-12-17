// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;

namespace Mda.Plugins.E2E.Tests.Harness;

public sealed class MockViewRenderer : IViewRenderer
{
    public ViewRendererCapabilities Capabilities { get; set; } = new("e2e-mock-cpu", 4096, 4096, true, false);
    public int Captures { get; private set; }
    public int Releases { get; private set; }
    public int Outstanding { get; private set; }
    public int MaximumOutstanding { get; private set; }
    public int Disposals { get; private set; }
    public bool WrongSize { get; set; }
    public bool DisposeFailure { get; set; }
    public Exception? CaptureFailure { get; set; }
    public Func<OfflineFrame, byte[]>? PixelGenerator { get; set; }

    public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Captures++;
        if (CaptureFailure is not null)
            throw CaptureFailure;

        int width = WrongSize ? 1 : frame.Width;
        int height = frame.Height;
        Outstanding++;
        MaximumOutstanding = Math.Max(MaximumOutstanding, Outstanding);

        byte[] buffer;
        if (PixelGenerator is not null)
        {
            buffer = PixelGenerator(frame);
        }
        else
        {
            buffer = new byte[width * height * 4];
            byte tag = (byte)(Captures & 0xFF);
            for (int i = 0; i < buffer.Length; i += 4)
            {
                buffer[i] = tag;
                buffer[i + 1] = 100;
                buffer[i + 2] = 150;
                buffer[i + 3] = 255;
            }
        }

        return ValueTask.FromResult(new FrameBufferLease(width, height, width * 4, buffer, () =>
        {
            Releases++;
            Outstanding--;
        }));
    }

    public ValueTask DisposeAsync()
    {
        Disposals++;
        if (DisposeFailure)
            throw new IOException("Mock renderer disposal failure.");
        return ValueTask.CompletedTask;
    }
}

public sealed class RecordingFrameSink : IFrameSink
{
    public bool Begun { get; private set; }
    public bool Completed { get; private set; }
    public bool Aborted { get; private set; }
    public bool Disposed { get; private set; }
    public bool AbortTokenWasCancelled { get; private set; }
    public string? FailureStage { get; set; }
    public Exception? Failure { get; set; }
    public bool AbortFailure { get; set; }
    public Func<OfflineFrameSample, FrameBufferLease, CancellationToken, ValueTask>? OnWrite { get; set; }
    public List<string> CallLog { get; } = [];
    public List<(OfflineFrameSample Sample, byte[] Pixels)> Frames { get; } = [];

    public ValueTask BeginAsync(ExportRequest request, CancellationToken cancellationToken = default)
    {
        Begun = true;
        CallLog.Add("Begin");
        FailIf("begin");
        return ValueTask.CompletedTask;
    }

    public async ValueTask WriteAsync(OfflineFrameSample sample, FrameBufferLease frame, CancellationToken cancellationToken = default)
    {
        CallLog.Add($"Write:{sample.Index}");
        FailIf("write");
        if (OnWrite is not null)
            await OnWrite(sample, frame, cancellationToken).ConfigureAwait(false);
        Frames.Add((sample, frame.Pixels.ToArray()));
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        CallLog.Add("Complete");
        FailIf("complete");
        Completed = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask AbortAsync(Exception? error, CancellationToken cancellationToken = default)
    {
        Aborted = true;
        AbortTokenWasCancelled = cancellationToken.IsCancellationRequested;
        CallLog.Add("Abort");
        if (AbortFailure)
            throw new IOException("Recording sink abort failure.");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        CallLog.Add("Dispose");
        return ValueTask.CompletedTask;
    }

    private void FailIf(string stage)
    {
        if (string.Equals(FailureStage, stage, StringComparison.Ordinal))
            throw Failure ?? new InvalidOperationException($"Simulated sink failure at '{stage}'.");
    }
}

public sealed class RecordingExportProgress(Action<ExportTaskProgress>? onReport = null) : IProgress<ExportTaskProgress>
{
    public List<ExportTaskProgress> Reports { get; } = [];

    public void Report(ExportTaskProgress value)
    {
        Reports.Add(value);
        onReport?.Invoke(value);
    }
}

public sealed class OfflineExportHarness
{
    public MockViewRenderer Renderer { get; } = new();
    public SceneAnimationSession? Session { get; private set; }

    public ExportCoordinator CreateCoordinator()
        => new(CreateSessionAsync, (_, _) => ValueTask.FromResult<IViewRenderer>(Renderer));

    public ExportCoordinator CreateCoordinator(Func<ViewRenderRequest, CancellationToken, ValueTask<IViewRenderer>> rendererFactory)
    {
        ArgumentNullException.ThrowIfNull(rendererFactory);
        return new(CreateSessionAsync, rendererFactory);
    }

    public static ExportCoordinator CreateProjectCoordinator(
        EditorProjectWorkspace workspace,
        Func<ViewRenderRequest, CancellationToken, ValueTask<IViewRenderer>>? rendererFactory = null,
        IProjectPhysicsBackendProvider? physicsProvider = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var source = workspace.Session ?? throw new InvalidOperationException("Workspace has no active project session.");
        var snapshot = source.CapturePosePreviewRequestWithCancellation(new Dictionary<Guid, VmdMotion>(), CancellationToken.None);
        return ExportCoordinator.ForProject(
            token =>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(snapshot.CreateSession(physicsProvider ?? new NoPhysicsProvider(), token));
            },
            rendererFactory ?? ((_, _) => ValueTask.FromResult<IViewRenderer>(new MockViewRenderer())));
    }

    public static ExportRequest CreateExportRequest(
        OfflineFramePlan plan,
        ViewQualityOptions? quality = null,
        ViewCaptureMemoryMode captureMemory = ViewCaptureMemoryMode.Auto)
        => new(plan, quality, captureMemory);

    public static IExportFrameProcessor AdaptFrameProcessor(
        IPluginExportFrameProcessor processor,
        StyleMaterialBindingData? parameters = null,
        IReadOnlyDictionary<Guid, WorkspaceModelRole>? modelRoles = null)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return new PluginExportFrameProcessorAdapter(new ExportFrameProcessorBinding(processor, parameters), modelRoles);
    }

    public static ExportRunHooks CreateExportRunHooks(
        IEnumerable<IPluginExportFrameProcessor> processors,
        string outputDirectory = "",
        IReadOnlyDictionary<string, StyleMaterialBindingData>? parametersByProcessorId = null,
        IReadOnlyDictionary<Guid, WorkspaceModelRole>? modelRoles = null)
    {
        ArgumentNullException.ThrowIfNull(processors);
        var adapters = new List<IExportFrameProcessor>();
        foreach (var processor in processors)
        {
            ArgumentNullException.ThrowIfNull(processor);
            StyleMaterialBindingData? paramOverride = null;
            parametersByProcessorId?.TryGetValue(processor.ProcessorId, out paramOverride);
            adapters.Add(new PluginExportFrameProcessorAdapter(new ExportFrameProcessorBinding(processor, paramOverride), modelRoles));
        }
        return new ExportRunHooks(adapters, outputDirectory);
    }

    public static IFrameSink AdaptSink(
        IPluginExportSink sink,
        string destinationPath,
        bool hasAudio = false,
        int audioSampleRate = 0,
        int audioChannels = 0)
        => new PluginExportSinkAdapter(sink, destinationPath, hasAudio, audioSampleRate, audioChannels);

    public static OutputSettingsDraft CreatePluginOutputDraft(
        OfflineFramePlan plan,
        string destination,
        OutputMediaKind mediaKind = OutputMediaKind.PngSequence,
        IPluginExportSinkProvider? directSinkProvider = null,
        IReadOnlyList<IPluginExportFrameProcessor>? directFrameProcessors = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? frameProcessorParameters = null,
        StyleMaterialBindingData? sinkOptions = null,
        ViewQualityOptions? quality = null,
        bool transparentBackground = false,
        string? sinkPluginId = null,
        string? sinkRegistrationId = null,
        IReadOnlyList<string>? frameProcessorRegistrationIds = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var renderRequest = new ViewRenderRequest(plan.Width, plan.Height, quality);
        var exportPreset = new ViewExportPreset(plan.Width, plan.Height, plan.FrameRate, quality);
        var preset = new ViewOutputPresetDefinition("local.e2e-export", "E2E Export", renderRequest, exportPreset);
        var request = new ExportRequest(plan, quality);
        var pluginOptions = new EditorExportPluginOptions(
            SinkPluginId: sinkPluginId,
            SinkRegistrationId: sinkRegistrationId,
            SinkOptions: sinkOptions,
            FrameProcessorRegistrationIds: frameProcessorRegistrationIds,
            FrameProcessorParameters: frameProcessorParameters,
            DirectSinkProvider: directSinkProvider,
            DirectFrameProcessors: directFrameProcessors);
        var bg = transparentBackground ? Vector4.Zero : new Vector4(0f, 0f, 0f, 1f);
        return new OutputSettingsDraft(
            preset,
            request,
            mediaKind,
            destination,
            transparentBackground,
            bg,
            VideoOptions: null,
            EndFrameFollowsAnimation: false,
            PluginOptions: pluginOptions);
    }

    public static Task<ExportResult> ExportWithEditorServiceAsync(
        EditorProjectWorkspace workspace,
        OutputSettingsDraft draft,
        IProgress<ExportTaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => EditorExportService.ExportAsync(workspace, draft, ffmpegPath: null, ffprobePath: null, progress: progress, token: cancellationToken);

    public ValueTask<SceneAnimationSession> CreateSessionAsync(CancellationToken token)
    {
        var model = SyntheticAssetBuilders.CreateMinimalPmxModel();
        var rest = SyntheticAssetBuilders.CreateRestScene(model);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("export-actor", "export-actor.pmx", ModelRole.Character, rest);
        var motion = SyntheticAssetBuilders.CreateMinimalVmdMotion();
        Session = new SceneAnimationSession(
            layout.Objects,
            [new(actor.Id, model, motion, PhysicsEnabled: false)],
            _ => throw new InvalidOperationException("Physics is disabled in OfflineExportHarness."),
            cancellationToken: token);
        return ValueTask.FromResult(Session);
    }
}
