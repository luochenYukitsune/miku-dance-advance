// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F09")]
public sealed class T1_F09_OfflineExportHooksTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class TintFrameProcessor(string id, int order, Action<ExportFrameProcessorContext> action)
        : IPluginExportFrameProcessor
    {
        public string ProcessorId => id;
        public LocalizedText DisplayName => LocalizedText.From(id);
        public int Order => order;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            action(context);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPluginExportSink : IPluginExportSink
    {
        public List<string> Calls { get; } = [];
        public List<ExportSinkFrame> Frames { get; } = [];
        public ExportSinkBeginContext? BeginContext { get; private set; }

        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
        {
            BeginContext = context;
            Calls.Add("Begin");
            return Task.CompletedTask;
        }

        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
        {
            Calls.Add($"Write:{frame.FrameIndex}");
            Frames.Add(frame with { RgbaPixels = frame.RgbaPixels.ToArray() });
            return Task.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("Complete");
            return Task.CompletedTask;
        }

        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default)
        {
            Calls.Add("Abort");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Calls.Add("Dispose");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSinkProvider(RecordingPluginExportSink sink) : IPluginExportSinkProvider
    {
        public ExportSinkMetadata Metadata { get; } = new("e2e.sink", LocalizedText.From("E2E Sink"), ".e2ebin");
        public IPluginExportSink CreateSink(ExportSinkCreateContext context) => sink;
    }

    [Fact]
    public async Task T1_F09_01_FrameProcessorDeterministicallyModifiesExportedRgbaPixels()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        harness.Renderer.PixelGenerator = _ => Enumerable.Repeat((byte)40, 16 * 16 * 4).ToArray();

        var processor = new TintFrameProcessor("e2e.invert", 0, ctx =>
        {
            var span = ctx.RgbaPixels.Span;
            for (int i = 0; i < span.Length; i += 4)
            {
                span[i] = (byte)(255 - span[i]);
                span[i + 1] = 123;
            }
        });

        var coordinator = harness.CreateCoordinator();
        var sink = new RecordingFrameSink();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 2));
        var hooks = OfflineExportHarness.CreateExportRunHooks([processor], scope.Subdir("out"));

        var result = await coordinator.RunAsync(request, sink, hooks, cancellationToken: Token);
        Assert.Equal(3, result.CompletedFrames);
        Assert.Equal(3, sink.Frames.Count);
        foreach (var (_, pixels) in sink.Frames)
        {
            Assert.Equal((byte)215, pixels[0]);
            Assert.Equal((byte)123, pixels[1]);
        }
    }

    [Fact]
    public async Task T1_F09_02_SidecarFrameProcessorReceivesRationalTimestampsAndSceneMetadataWithoutPixelChanges()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        string outDir = scope.Subdir("out");
        var sidecarPaths = new List<string>();

        var sidecarProcessor = new TintFrameProcessor("e2e.sidecar", 0, ctx =>
        {
            string sidecarFile = Path.Combine(ctx.OutputDirectory, $"frame-{ctx.FrameIndex:D4}.json");
            string payload = JsonSerializer.Serialize(new
            {
                ctx.FrameIndex,
                PtsNum = ctx.PresentationTimeNumerator.ToString(),
                PtsDen = ctx.PresentationTimeDenominator.ToString(),
                ModelCount = ctx.Models.Count,
                CameraPos = new[] { ctx.Camera.LookAt.X, ctx.Camera.LookAt.Y, ctx.Camera.LookAt.Z },
                MainLightDir = new[] { ctx.MainLight.Direction.X, ctx.MainLight.Direction.Y, ctx.MainLight.Direction.Z }
            });
            File.WriteAllText(sidecarFile, payload);
            sidecarPaths.Add(sidecarFile);
        });

        var coordinator = harness.CreateCoordinator();
        var sink = new RecordingFrameSink();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 3));
        var hooks = OfflineExportHarness.CreateExportRunHooks([sidecarProcessor], outDir);

        await coordinator.RunAsync(request, sink, hooks, cancellationToken: Token);

        Assert.Equal(4, sidecarPaths.Count);
        for (int i = 0; i < 4; i++)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecarPaths[i]));
            Assert.Equal(i, doc.RootElement.GetProperty("FrameIndex").GetInt64());
            Assert.True(doc.RootElement.GetProperty("ModelCount").GetInt32() >= 1);
            Assert.Equal((byte)(i + 1), sink.Frames[i].Pixels[0]);
        }
    }

    [Fact]
    public async Task T1_F09_03_PluginExportSinkAdapterExecutesExactLifecycleOrderAndPublishesOutput()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        var pluginSink = new RecordingPluginExportSink();
        var provider = new RecordingSinkProvider(pluginSink);
        string destPath = scope.FilePath("out/movie.e2ebin");
        IFrameSink hostSink = OfflineExportHarness.AdaptSink(
            provider.CreateSink(new ExportSinkCreateContext(destPath)),
            destPath);

        var coordinator = harness.CreateCoordinator();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 4));
        var result = await coordinator.RunAsync(request, hostSink, cancellationToken: Token);

        Assert.Equal(5, result.CompletedFrames);
        Assert.True(coordinator.OutputPublished);
        Assert.NotNull(pluginSink.BeginContext);
        Assert.Equal(["Begin", "Write:0", "Write:1", "Write:2", "Write:3", "Write:4", "Complete", "Dispose"], pluginSink.Calls);
        Assert.Equal(5, pluginSink.Frames.Count);
    }

    [Fact]
    public async Task T1_F09_04_MultipleFrameProcessorsExecuteSequentiallyByOrder()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        harness.Renderer.PixelGenerator = _ => new byte[8 * 8 * 4];

        var p2 = new TintFrameProcessor("e2e.p2", order: 20, ctx =>
        {
            var span = ctx.RgbaPixels.Span;
            for (int i = 0; i < span.Length; i += 4)
                span[i] = (byte)(span[i] + 20);
        });
        var p1 = new TintFrameProcessor("e2e.p1", order: 10, ctx =>
        {
            var span = ctx.RgbaPixels.Span;
            for (int i = 0; i < span.Length; i += 4)
                span[i] = 200;
        });

        var coordinator = harness.CreateCoordinator();
        var sink = new RecordingFrameSink();
        var request = new ExportRequest(new OfflineFramePlan(8, 8, new(30), 0, 0));
        var hooks = OfflineExportHarness.CreateExportRunHooks([p2, p1], scope.Subdir("out"));

        await coordinator.RunAsync(request, sink, hooks, cancellationToken: Token);
        Assert.Equal((byte)220, Assert.Single(sink.Frames).Pixels[0]);
    }

    [Fact]
    public async Task T1_F09_05_MidRunCancellationAbortsAndDisposesPluginSinkWithOutputPublishedFalse()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        var pluginSink = new RecordingPluginExportSink();
        var provider = new RecordingSinkProvider(pluginSink);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);

        int written = 0;
        string destPath = scope.FilePath("out/cancel.e2ebin");
        var cancellingSink = new DelegateWrapSink(
            OfflineExportHarness.AdaptSink(provider.CreateSink(new ExportSinkCreateContext(destPath)), destPath),
            onWrite: () =>
            {
                if (Interlocked.Increment(ref written) == 2)
                    cts.Cancel();
            });

        var coordinator = harness.CreateCoordinator();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 6));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunAsync(request, cancellingSink, cancellationToken: cts.Token));
        Assert.False(coordinator.OutputPublished);
        Assert.Equal(ExportTaskState.Cancelled, coordinator.State);
        Assert.Contains("Abort", pluginSink.Calls);
        Assert.Contains("Dispose", pluginSink.Calls);
    }

    private sealed class DelegateWrapSink(IFrameSink inner, Action onWrite) : IFrameSink
    {
        public ValueTask BeginAsync(ExportRequest request, CancellationToken cancellationToken = default)
            => inner.BeginAsync(request, cancellationToken);
        public async ValueTask WriteAsync(OfflineFrameSample sample, FrameBufferLease frame, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(sample, frame, cancellationToken).ConfigureAwait(false);
            onWrite();
        }
        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
            => inner.CompleteAsync(cancellationToken);
        public ValueTask AbortAsync(Exception? error, CancellationToken cancellationToken = default)
            => inner.AbortAsync(error, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
