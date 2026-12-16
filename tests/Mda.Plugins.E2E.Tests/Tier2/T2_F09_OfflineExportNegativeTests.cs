// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F09")]
public sealed class T2_F09_OfflineExportNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class ThrowingProcessor(int failAtFrame) : IPluginExportFrameProcessor
    {
        public string ProcessorId => "e2e.throw-proc";
        public LocalizedText DisplayName => LocalizedText.From("Throw Proc");
        public int Order => 0;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
        {
            if (context.FrameIndex == failAtFrame)
                throw new InvalidOperationException("Processor failed at frame " + failAtFrame);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FaultyPluginSink(string failStage) : IPluginExportSink
    {
        public bool Aborted { get; private set; }
        public bool Disposed { get; private set; }
        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
            => failStage == "begin" ? throw new IOException("Begin failed") : Task.CompletedTask;
        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
            => failStage == "write" ? throw new IOException("Write failed") : Task.CompletedTask;
        public Task CompleteAsync(CancellationToken cancellationToken = default)
            => failStage == "complete" ? throw new IOException("Complete failed") : Task.CompletedTask;
        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default) { Aborted = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FaultySinkProvider(FaultyPluginSink sink) : IPluginExportSinkProvider
    {
        public ExportSinkMetadata Metadata { get; } = new("e2e.faulty", LocalizedText.From("Faulty"), ".bad");
        public IPluginExportSink CreateSink(ExportSinkCreateContext context) => sink;
    }

    [Fact]
    public async Task T2_F09_01_ThrowingFrameProcessorAbortsSinkWithOutputPublishedFalse()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        var coordinator = harness.CreateCoordinator();
        var sink = new RecordingFrameSink();

        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 5));
        var hooks = OfflineExportHarness.CreateExportRunHooks([new ThrowingProcessor(failAtFrame: 2)], scope.Subdir("out"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(request, sink, hooks, cancellationToken: Token));
        Assert.Contains("frame 2", ex.Message);
        Assert.False(coordinator.OutputPublished);
        Assert.True(sink.Aborted);
        Assert.True(sink.Disposed);
    }

    [Fact]
    public async Task T2_F09_02_ProcessorViolatingPixelBufferBoundsIsRejectedAndAbortsExport()
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        var coordinator = harness.CreateCoordinator();
        var sink = new RecordingFrameSink();

        var badProcessor = new BadBufferProcessor();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 2));
        var hooks = OfflineExportHarness.CreateExportRunHooks([badProcessor], scope.Subdir("out"));

        await Assert.ThrowsAnyAsync<Exception>(() => coordinator.RunAsync(request, sink, hooks, cancellationToken: Token));
        Assert.False(coordinator.OutputPublished);
        Assert.True(sink.Aborted);
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("write")]
    [InlineData("complete")]
    public async Task T2_F09_03_PluginExportSinkFailureAtEachLifecycleStageCleansUpWithoutLeaks(string stage)
    {
        using var scope = new E2ETempScope();
        var harness = new OfflineExportHarness();
        var coordinator = harness.CreateCoordinator();
        var pluginSink = new FaultyPluginSink(stage);
        string destPath = scope.FilePath("out/x.bad");
        var hostSink = OfflineExportHarness.AdaptSink(
            new FaultySinkProvider(pluginSink).CreateSink(new ExportSinkCreateContext(destPath)),
            destPath);
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 2));

        await Assert.ThrowsAsync<IOException>(() => coordinator.RunAsync(request, hostSink, cancellationToken: Token));
        Assert.False(coordinator.OutputPublished);
        if (stage != "complete")
            Assert.True(pluginSink.Aborted);
        Assert.True(pluginSink.Disposed);
    }

    [Fact]
    public async Task T2_F09_04_OutOfRangeFrameIntervalRejectsAndCleansUpSink()
    {
        var harness = new OfflineExportHarness();
        var coordinator = harness.CreateCoordinator();
        var sink = new RecordingFrameSink();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 9999));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => coordinator.RunAsync(request, sink, cancellationToken: Token));
        Assert.True(sink.Aborted);
        Assert.True(sink.Disposed);
    }

    [Fact]
    public async Task T2_F09_05_SingleUseCoordinatorRejectsSecondRunAsyncInvocation()
    {
        var harness = new OfflineExportHarness();
        var coordinator = harness.CreateCoordinator();
        var sink1 = new RecordingFrameSink();
        var request = new ExportRequest(new OfflineFramePlan(16, 16, new(30), 0, 2));

        await coordinator.RunAsync(request, sink1, cancellationToken: Token);
        Assert.True(coordinator.OutputPublished);

        var sink2 = new RecordingFrameSink();
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(request, sink2, cancellationToken: Token));
    }

    private sealed class BadBufferProcessor : IPluginExportFrameProcessor
    {
        public string ProcessorId => "e2e.bad-buf";
        public LocalizedText DisplayName => LocalizedText.From("BadBuf");
        public int Order => 0;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
            => throw new ArgumentOutOfRangeException(nameof(context), "Simulated out-of-bounds buffer write.");
    }
}
