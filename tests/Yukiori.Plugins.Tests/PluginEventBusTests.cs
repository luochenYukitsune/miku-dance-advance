// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginEventBusTests
{
    [Fact(Timeout = 15_000)]
    public async Task Publish_is_non_blocking_and_preserves_fifo_order_per_subscriber()
    {
        await using var bus = new PluginEventBus();
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowFirstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fastReceived = new List<int>();
        var slowReceived = new List<int>();

        using var _ = bus.Subscribe<SceneChangedEvent>(async (evt, ct) =>
        {
            if (evt.ChangeKind == "0")
            {
                slowFirstEntered.TrySetResult();
                await slowGate.Task.WaitAsync(ct);
            }
            slowReceived.Add(int.Parse(evt.ChangeKind));
        });

        using var __ = bus.Subscribe<SceneChangedEvent>(evt =>
        {
            fastReceived.Add(int.Parse(evt.ChangeKind));
            if (fastReceived.Count == 100)
                fastDone.TrySetResult();
        });

        var docId = Guid.NewGuid();
        for (var i = 0; i < 100; i++)
            bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, docId, i.ToString()));

        // Fast subscriber finishes even while slow subscriber is blocked on item 0.
        await fastDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await slowFirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(Enumerable.Range(0, 100), fastReceived);
        Assert.Empty(slowReceived);

        slowGate.SetResult();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (slowReceived.Count < 100 && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        Assert.Equal(Enumerable.Range(0, 100), slowReceived);
    }

    [Fact(Timeout = 15_000)]
    public async Task FrameChanged_coalesces_to_latest_frame_while_preserving_causal_order_with_other_events()
    {
        await using var bus = new PluginEventBus();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var log = new List<string>();
        using var sub = bus.Subscribe<PluginEvent>(async (evt, ct) =>
        {
            if (evt is FrameChangedEvent { CurrentFrame: 0 })
            {
                firstEntered.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            switch (evt)
            {
                case FrameChangedEvent f:
                    log.Add($"frame:{(int)f.CurrentFrame}");
                    if ((int)f.CurrentFrame == 500)
                        lastReceived.TrySetResult();
                    break;
                case SelectionChangedEvent s:
                    log.Add($"sel:{s.Selection.CurrentFrame}");
                    break;
            }
        });

        // Frame 0 starts executing and blocks on gate.
        bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, 0, 1000, true));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Publish frames 1..250, then a SelectionChangedEvent, then frames 251..500.
        for (var i = 1; i <= 250; i++)
            bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, i, 1000, true));
        bus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, WorkspaceSelectionSummary.Empty with { CurrentFrame = 250 }));
        for (var i = 251; i <= 500; i++)
            bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, i, 1000, true));

        gate.SetResult();
        await lastReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Frame 0 ran first, SelectionChangedEvent ran next, and unconsumed frames 1..500 coalesced to frame 500 after SelectionChangedEvent!
        Assert.Equal(["frame:0", "sel:250", "frame:500"], log);
    }

    [Fact(Timeout = 15_000)]
    public async Task Throwing_subscriber_is_isolated_and_does_not_block_other_subscribers_or_subsequent_events()
    {
        var recordedErrors = new List<PluginEventError>();
        await using var bus = new PluginEventBus(err => recordedErrors.Add(err));
        var scope = bus.CreateScope("faulty.plugin");
        var healthyDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultyRecovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyCount = 0;

        using var faultySub = scope.Subscribe<LightingChangedEvent>(evt =>
        {
            if (evt.LightId == Guid.Empty)
                throw new InvalidOperationException("boom-from-plugin");
            faultyRecovered.TrySetResult();
        });

        using var healthySub = bus.Subscribe<LightingChangedEvent>(_ =>
        {
            if (Interlocked.Increment(ref healthyCount) == 2)
                healthyDone.TrySetResult();
        });

        var docId = Guid.NewGuid();
        bus.Publish(new LightingChangedEvent(DateTimeOffset.UtcNow, docId, Guid.Empty));
        bus.Publish(new LightingChangedEvent(DateTimeOffset.UtcNow, docId, Guid.NewGuid()));

        await healthyDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await faultyRecovered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var err = Assert.Single(bus.GetErrors());
        Assert.Equal("faulty.plugin", err.PluginId);
        Assert.Equal(nameof(LightingChangedEvent), err.EventType);
        Assert.Equal(nameof(InvalidOperationException), err.ExceptionType);
        Assert.Contains("boom-from-plugin", err.Message);
        Assert.Single(recordedErrors);
    }

    [Fact(Timeout = 15_000)]
    public async Task Unsubscribe_and_PluginManager_DisableAsync_auto_clean_leaked_subscriptions()
    {
        var workspace = new EventBusWorkspace();
        var pluginDir = workspace.AddPlugin("leaker", "Yukiori.PluginFixture.LeakingSubscriptionPlugin",
            [PluginCapabilities.EditorCommands, PluginCapabilities.EditorEvents]);

        await using var bus = new PluginEventBus();
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 1, 22), 3, "zh-CN"),
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.EditorEvents)
            ],
            [
                new PluginServiceRegistration(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    scope => bus.CreateScope(scope.PluginId))
            ]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("leaker", TestContext.Current.CancellationToken)).Succeeded);

        bus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, WorkspaceSelectionSummary.Empty with { CurrentFrame = 11 }));
        var logFile = Path.Combine(pluginDir, "events.log");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(logFile) && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(logFile));

        // DisableAsync must dispose the plugin's ScopedPluginEventBus even though the plugin leaked the subscription handle.
        Assert.True((await manager.DisableAsync("leaker", TestContext.Current.CancellationToken)).Succeeded);
        var before = File.ReadAllText(logFile);

        bus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, WorkspaceSelectionSummary.Empty with { CurrentFrame = 99 }));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(before, File.ReadAllText(logFile));
    }

    private sealed class EventBusWorkspace
    {
        public EventBusWorkspace([CallerMemberName] string testName = "")
        {
            Root = Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", $"{testName}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string AddPlugin(string id, string entryType, string[] capabilities)
        {
            var source = Path.Combine(AppContext.BaseDirectory, "PluginFixtures");
            var dir = Path.Combine(Root, id);
            Directory.CreateDirectory(dir);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(dir, "mda-plugin.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                id,
                name = id,
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType,
                apiVersion = 3,
                minimumHostVersion = "0.1.0",
                dependencies = Array.Empty<object>(),
                capabilities
            }));
            return dir;
        }
    }
}
