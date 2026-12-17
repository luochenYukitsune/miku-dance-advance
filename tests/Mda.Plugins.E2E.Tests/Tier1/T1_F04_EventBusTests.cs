// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Diagnostics;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F04")]
public sealed class T1_F04_EventBusTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F04_01_SubscriberReceivesDomainEventsInExactPublicationOrder()
    {
        await using var bus = new PluginEventBus();
        var scoped = bus.CreateScope("e2e.evt-order");

        var received = new List<string>();
        using var allDone = new CountdownEvent(8);
        using var sub = scoped.Subscribe<PluginEvent>(evt =>
        {
            received.Add(evt.GetType().Name);
            allDone.Signal();
        });

        Guid docId = Guid.NewGuid();
        Guid objId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        bus.Publish(new ProjectOpenedEvent(now, docId, "a.pma", "Modern"));
        bus.Publish(new SceneChangedEvent(now, docId, "add-model", objId));
        bus.Publish(new MaterialChangedEvent(now, docId, objId, 0, "cel"));
        bus.Publish(new LightingChangedEvent(now, docId, Guid.NewGuid(), null));
        bus.Publish(new AnimationChangedEvent(now, docId, objId, "keyframe"));
        bus.Publish(new SelectionChangedEvent(now, WorkspaceSelectionSummary.Empty));
        bus.Publish(new PlaybackStateChangedEvent(now, true, 12));
        bus.Publish(new ExportLifecycleEvent(now, PluginExportStage.Started, "out.mp4", 60));

        Assert.True(allDone.Wait(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(
        [
            nameof(ProjectOpenedEvent),
            nameof(SceneChangedEvent),
            nameof(MaterialChangedEvent),
            nameof(LightingChangedEvent),
            nameof(AnimationChangedEvent),
            nameof(SelectionChangedEvent),
            nameof(PlaybackStateChangedEvent),
            nameof(ExportLifecycleEvent)
        ], received);
    }

    [Fact]
    public async Task T1_F04_02_PublishReturnsImmediatelyWithoutBlockingOnSlowAsyncSubscriber()
    {
        await using var bus = new PluginEventBus();
        var scoped = bus.CreateScope("e2e.evt-nonblock");
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub = scoped.Subscribe<SceneChangedEvent>(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            completed.TrySetResult(true);
        });

        var sw = Stopwatch.StartNew();
        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "ping"));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(50), $"Publish took {sw.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.True(await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [Fact]
    public async Task T1_F04_03_RapidFrameChangedBurstCoalescesToLatestMonotonicFrame()
    {
        await using var bus = new PluginEventBus();
        var scoped = bus.CreateScope("e2e.evt-coalesce");
        var observedFrames = new ConcurrentQueue<double>();
        var finalReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new ManualResetEventSlim(false);

        using var sub = scoped.Subscribe<FrameChangedEvent>(async (evt, ct) =>
        {
            observedFrames.Enqueue(evt.CurrentFrame);
            if (evt.CurrentFrame == 0)
            {
                firstEntered.TrySetResult(true);
                gate.Wait(ct);
            }
            else
            {
                await Task.Delay(10, ct);
            }
            if (evt.CurrentFrame >= 199)
                finalReceived.TrySetResult(true);
        });

        bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, 0, 200, true));
        Assert.True(await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));

        for (int frame = 1; frame < 200; frame++)
            bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, frame, 200, true));

        gate.Set();
        Assert.True(await finalReceived.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));

        double[] frames = observedFrames.ToArray();
        Assert.True(frames.Length < 200, $"Expected coalescing (< 200), observed {frames.Length}.");
        Assert.Equal(199, frames[^1]);
        for (int i = 1; i < frames.Length; i++)
            Assert.True(frames[i] >= frames[i - 1], $"Non-monotonic frame order: {frames[i - 1]} -> {frames[i]}.");
    }

    [Fact]
    public async Task T1_F04_04_ManualDisposeAndPluginDisableStopEventDelivery()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string logFile = scope.FilePath("markers/events.log");

        string source = $$"""
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.EvtDispose;

            public sealed class EvtDisposePlugin : IMdaPlugin
            {
                private IDisposable? _sub1;
                private IDisposable? _sub2;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    var bus = context.Services.GetService<IPluginEventBus>();
                    _sub1 = bus.Subscribe<SceneChangedEvent>(evt =>
                        File.AppendAllText(@"{{logFile.Replace("\\", "\\\\")}}", $"S1:{evt.ChangeKind}\n"));
                    _sub2 = bus.Subscribe<SceneChangedEvent>(evt =>
                        File.AppendAllText(@"{{logFile.Replace("\\", "\\\\")}}", $"S2:{evt.ChangeKind}\n"));
                    _sub1.Dispose();
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync()
                {
                    _sub2?.Dispose();
                    return ValueTask.CompletedTask;
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.evt-dispose"),
            new PluginManifestSpec
            {
                Id = "e2e.evt-dispose",
                Name = "Event Dispose",
                EntryAssembly = "E2E.EvtDispose.dll",
                EntryType = "E2E.EvtDispose.EvtDisposePlugin",
                Capabilities = [PluginCapabilities.EditorEvents]
            },
            source,
            cancellationToken: Token);

        await using var bus = new PluginEventBus();
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.EditorEvents)],
            [new PluginServiceRegistration(typeof(IPluginEventBus), [PluginCapabilities.EditorEvents], s => bus.CreateScope(s.PluginId))]);

        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.evt-dispose", Token)).Succeeded);

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "E1"));
        for (int attempt = 0; attempt < 50 && (!File.Exists(logFile) || File.ReadAllLines(logFile).Length == 0); attempt++)
            await Task.Delay(20, Token);

        Assert.Equal(["S2:E1"], File.ReadAllLines(logFile));

        Assert.True((await manager.DisableAsync("e2e.evt-dispose", Token)).Succeeded);
        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "E2"));
        await Task.Delay(100, Token);

        Assert.Equal(["S2:E1"], File.ReadAllLines(logFile));
    }

    [Fact]
    public async Task T1_F04_05_TwoIndependentPluginsBothReceiveSameEventIndependently()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string logP1 = scope.FilePath("markers/p1.txt");
        string logP2 = scope.FilePath("markers/p2.txt");

        static string MakePluginSource(string ns, string outPath) => $$"""
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace {{ns}};
            public sealed class SubscriberPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    var bus = context.Services.GetService<IPluginEventBus>();
                    bus.Subscribe<SceneChangedEvent>(evt =>
                        File.WriteAllText(@"{{outPath.Replace("\\", "\\\\")}}", $"{evt.DocumentId}:{evt.ChangeKind}"));
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.sub.p1"),
            new PluginManifestSpec
            {
                Id = "e2e.sub.p1",
                Name = "Sub P1",
                EntryAssembly = "E2E.SubP1.dll",
                EntryType = "E2E.SubP1.SubscriberPlugin",
                Capabilities = [PluginCapabilities.EditorEvents]
            },
            MakePluginSource("E2E.SubP1", logP1),
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.sub.p2"),
            new PluginManifestSpec
            {
                Id = "e2e.sub.p2",
                Name = "Sub P2",
                EntryAssembly = "E2E.SubP2.dll",
                EntryType = "E2E.SubP2.SubscriberPlugin",
                Capabilities = [PluginCapabilities.EditorEvents]
            },
            MakePluginSource("E2E.SubP2", logP2),
            cancellationToken: Token);

        await using var bus = new PluginEventBus();
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.EditorEvents)],
            [new PluginServiceRegistration(typeof(IPluginEventBus), [PluginCapabilities.EditorEvents], s => bus.CreateScope(s.PluginId))]);

        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.sub.p1", Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.sub.p2", Token)).Succeeded);

        Guid docId = Guid.NewGuid();
        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, docId, "shared-edit"));

        for (int i = 0; i < 50 && (!File.Exists(logP1) || !File.Exists(logP2)); i++)
            await Task.Delay(20, Token);

        Assert.True(File.Exists(logP1));
        Assert.True(File.Exists(logP2));
        Assert.Equal($"{docId}:shared-edit", File.ReadAllText(logP1));
        Assert.Equal($"{docId}:shared-edit", File.ReadAllText(logP2));
    }
}
