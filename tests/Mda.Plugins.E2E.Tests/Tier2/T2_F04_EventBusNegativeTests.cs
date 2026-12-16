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

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F04")]
public sealed class T2_F04_EventBusNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F04_01_ThrowingSubscriberIsIsolatedAndHealthySubscriberStillReceivesEvent()
    {
        var recordedErrors = new ConcurrentQueue<PluginEventError>();
        await using var bus = new PluginEventBus(err => recordedErrors.Enqueue(err));

        var badScope = bus.CreateScope("e2e.bad-sub");
        var goodScope = bus.CreateScope("e2e.good-sub");
        var goodReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var s1 = badScope.Subscribe<SceneChangedEvent>(_ => throw new InvalidOperationException("Subscriber failure"));
        using var s2 = goodScope.Subscribe<SceneChangedEvent>(evt => goodReceived.TrySetResult(evt.ChangeKind));

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "isolated-ok"));

        Assert.Equal("isolated-ok", await goodReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        for (int i = 0; i < 50 && recordedErrors.IsEmpty; i++)
            await Task.Delay(20, Token);

        var err = Assert.Single(recordedErrors);
        Assert.Equal("e2e.bad-sub", err.PluginId);
        Assert.Equal(nameof(InvalidOperationException), err.ExceptionType);
    }

    [Fact]
    public async Task T2_F04_02_SlowBlockingSubscriberDoesNotBlockPublisherOrFastSubscriber()
    {
        await using var bus = new PluginEventBus();
        var slowScope = bus.CreateScope("e2e.slow-sub");
        var fastScope = bus.CreateScope("e2e.fast-sub");

        var fastCount = 0;
        var fastDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sSlow = slowScope.Subscribe<SceneChangedEvent>(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        });
        using var sFast = fastScope.Subscribe<SceneChangedEvent>(_ =>
        {
            if (Interlocked.Increment(ref fastCount) == 50)
                fastDone.TrySetResult(true);
        });

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
            bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), $"msg-{i}"));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(200));
        Assert.True(await fastDone.Task.WaitAsync(TimeSpan.FromSeconds(2), Token));
    }

    [Fact]
    public async Task T2_F04_03_ThousandRapidFrameChangedEventsDeliverLatestFrameMonotonically()
    {
        await using var bus = new PluginEventBus();
        var scope = bus.CreateScope("e2e.frame-burst");
        var frames = new ConcurrentQueue<double>();
        var gotFinal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub = scope.Subscribe<FrameChangedEvent>(evt =>
        {
            frames.Enqueue(evt.CurrentFrame);
            if (evt.CurrentFrame >= 999)
                gotFinal.TrySetResult(true);
        });

        for (int i = 0; i < 1000; i++)
            bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, i, 1000, true));

        Assert.True(await gotFinal.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        await Task.Delay(50, Token);

        double[] list = frames.ToArray();
        Assert.Equal(999, list[^1]);
        for (int i = 1; i < list.Length; i++)
            Assert.True(list[i] >= list[i - 1], $"Frame regressed from {list[i - 1]} to {list[i]}.");
    }

    [Fact]
    public async Task T2_F04_04_MissingEventCapabilityDeniedAndConcurrentPublishDuringDisposeIsSafe()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.no-events");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.NoEvents;
            public sealed class NoEventsPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    if (context.Services.TryGetService<IPluginEventBus>(out _))
                        throw new InvalidOperationException("TryGetService<IPluginEventBus> must return false.");
                    bool threw = false;
                    try { context.Services.GetService<IPluginEventBus>(); }
                    catch (UnauthorizedAccessException) { threw = true; }
                    if (!threw)
                        throw new InvalidOperationException("Expected UnauthorizedAccessException.");
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.no-events",
                Name = "No Events",
                EntryAssembly = "E2E.NoEvents.dll",
                EntryType = "E2E.NoEvents.NoEventsPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var bus = new PluginEventBus();
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)), new(PluginCapabilities.EditorEvents)],
            [new PluginServiceRegistration(typeof(IPluginEventBus), [PluginCapabilities.EditorEvents], s => bus.CreateScope(s.PluginId))]);

        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.no-events", Token)).Succeeded);

        // Concurrent publish while DisposeAsync runs must neither deadlock nor crash.
        var busScope = bus.CreateScope("e2e.shutdown-race");
        using var sub = busScope.Subscribe<SceneChangedEvent>(_ => { });
        var pubTask = Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
                bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), $"race-{i}"));
        }, Token);
        await Task.WhenAll(pubTask, bus.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task T2_F04_05_ReentrantPublishInsideEventHandlerDispatchesWithoutDeadlock()
    {
        await using var bus = new PluginEventBus();
        var scope = bus.CreateScope("e2e.reentrant");
        var followUpDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub = scope.Subscribe<SceneChangedEvent>(evt =>
        {
            if (evt.ChangeKind == "initial")
                bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, evt.DocumentId, "follow-up"));
            else if (evt.ChangeKind == "follow-up")
                followUpDone.TrySetResult(true);
        });

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "initial"));
        Assert.True(await followUpDone.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }
}
