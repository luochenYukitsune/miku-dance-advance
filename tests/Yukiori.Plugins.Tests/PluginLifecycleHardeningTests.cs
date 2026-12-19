// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginLifecycleHardeningTests
{
    private const string CommandEntry = "Yukiori.PluginFixture.CommandPlugin";
    private const string FailingStartEntry = "Yukiori.PluginFixture.FailingStartPlugin";
    private const string FailingStopEntry = "Yukiori.PluginFixture.FailingStopPlugin";
    private const string CapabilityProbeEntry = "Yukiori.PluginFixture.CapabilityProbePlugin";
    private const int DefaultGcRounds = 12;

    private static readonly PluginHostInfo DefaultHost = new(new Version(0, 1, 22), PluginHostInfo.CurrentApiVersion, "zh-CN");

    [Fact(Timeout = 15_000)]
    public async Task D4a_ServiceRegistry_DisposeAsync_continues_in_reverse_order_after_first_throw_and_rethrows_single_exception()
    {
        var disposedOrder = new List<string>();
        var registry = CreateServiceRegistry(
            "d4a.single-throw",
            [PluginCapabilities.StorageSettings, PluginCapabilities.EditorEvents, PluginCapabilities.StorageProject],
            new Dictionary<Type, PluginServiceRegistration>
            {
                [typeof(IPluginSettingsStorage)] = new(
                    typeof(IPluginSettingsStorage),
                    [PluginCapabilities.StorageSettings],
                    _ => new RecordingSettingsStorage("settings", disposedOrder)),
                [typeof(IPluginEventBus)] = new(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    _ => new SyncDisposableEventBus("events", disposedOrder)),
                [typeof(IPluginProjectStorage)] = new(
                    typeof(IPluginProjectStorage),
                    [PluginCapabilities.StorageProject],
                    _ => new RecordingProjectStorage("project", disposedOrder, new InvalidOperationException("project-dispose-first-throw")))
            });

        _ = registry.GetService<IPluginSettingsStorage>();
        _ = registry.GetService<IPluginEventBus>();
        _ = registry.GetService<IPluginProjectStorage>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await registry.DisposeAsync());
        Assert.Equal("project-dispose-first-throw", ex.Message);
        Assert.Equal(["project", "events", "settings"], disposedOrder);

        // Second DisposeAsync must be idempotent and never invoke service disposal again.
        await registry.DisposeAsync();
        Assert.Equal(["project", "events", "settings"], disposedOrder);
        Assert.Throws<ObjectDisposedException>(() => registry.GetService<IPluginSettingsStorage>());
    }

    [Fact(Timeout = 15_000)]
    public async Task D4a_ServiceRegistry_DisposeAsync_aggregates_multiple_disposal_failures_without_leaking_remaining_services()
    {
        var disposedOrder = new List<string>();
        var registry = CreateServiceRegistry(
            "d4a.multi-throw",
            [PluginCapabilities.StorageSettings, PluginCapabilities.EditorEvents, PluginCapabilities.StorageProject],
            new Dictionary<Type, PluginServiceRegistration>
            {
                [typeof(IPluginSettingsStorage)] = new(
                    typeof(IPluginSettingsStorage),
                    [PluginCapabilities.StorageSettings],
                    _ => new RecordingSettingsStorage("settings", disposedOrder)),
                [typeof(IPluginEventBus)] = new(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    _ => new SyncDisposableEventBus("events", disposedOrder, new IOException("events-sync-dispose-failure"))),
                [typeof(IPluginProjectStorage)] = new(
                    typeof(IPluginProjectStorage),
                    [PluginCapabilities.StorageProject],
                    _ => new RecordingProjectStorage("project", disposedOrder, new InvalidOperationException("project-async-dispose-failure")))
            });

        _ = registry.GetService<IPluginSettingsStorage>();
        _ = registry.GetService<IPluginEventBus>();
        _ = registry.GetService<IPluginProjectStorage>();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(async () => await registry.DisposeAsync());
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[0]);
        Assert.Equal("project-async-dispose-failure", aggregate.InnerExceptions[0].Message);
        Assert.IsType<IOException>(aggregate.InnerExceptions[1]);
        Assert.Equal("events-sync-dispose-failure", aggregate.InnerExceptions[1].Message);
        Assert.Equal(["project", "events", "settings"], disposedOrder);
    }

    [Fact(Timeout = 15_000)]
    public async Task D4a_ServiceRegistry_DisposeAsync_deduplicates_shared_instance_by_reference_and_disposes_once()
    {
        var disposedOrder = new List<string>();
        var shared = new DualRoleService("shared", disposedOrder);
        var distinct = new RecordingProjectStorage("project", disposedOrder);
        var registry = CreateServiceRegistry(
            "d4a.shared",
            [PluginCapabilities.StorageSettings, PluginCapabilities.EditorEvents, PluginCapabilities.StorageProject],
            new Dictionary<Type, PluginServiceRegistration>
            {
                [typeof(IPluginSettingsStorage)] = new(
                    typeof(IPluginSettingsStorage),
                    [PluginCapabilities.StorageSettings],
                    _ => shared),
                [typeof(IPluginProjectStorage)] = new(
                    typeof(IPluginProjectStorage),
                    [PluginCapabilities.StorageProject],
                    _ => distinct),
                [typeof(IPluginEventBus)] = new(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    _ => shared)
            });

        Assert.Same(shared, registry.GetService<IPluginSettingsStorage>());
        Assert.Same(distinct, registry.GetService<IPluginProjectStorage>());
        Assert.Same(shared, registry.GetService<IPluginEventBus>());

        await registry.DisposeAsync();
        Assert.Equal(["project", "shared"], disposedOrder);
    }

    [Fact(Timeout = 15_000)]
    public async Task D4a_PluginManager_DisableAsync_disposes_remaining_services_in_reverse_order_and_unloads_alc_when_first_service_throws()
    {
        using var workspace = new HardeningWorkspace();
        workspace.AddPlugin(
            "probe",
            entryType: CapabilityProbeEntry,
            capabilities: [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings, PluginCapabilities.EditorEvents]);

        var disposedOrder = new List<string>();
        await using var manager = new PluginManager(
            DefaultHost,
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.StorageSettings),
                new PluginCapability(PluginCapabilities.EditorEvents)
            ],
            [
                new PluginServiceRegistration(
                    typeof(IPluginSettingsStorage),
                    [PluginCapabilities.StorageSettings],
                    _ => new RecordingSettingsStorage("settings", disposedOrder)),
                new PluginServiceRegistration(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    _ => new AsyncDisposableEventBus("events", disposedOrder, new InvalidOperationException("events-dispose-first-throw")))
            ]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);

        var extension = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var alc = AssemblyLoadContext.GetLoadContext(extension.Value.GetType().Assembly);
        Assert.NotNull(alc);
        var unloadingCount = 0;
        alc.Unloading += _ => Interlocked.Increment(ref unloadingCount);

        var settingsResult = await ExecuteCommandAsync(extension.Value, "get-settings");
        Assert.Equal("settings-ok", settingsResult);
        var eventsResult = await ExecuteCommandAsync(extension.Value, "get-events");
        Assert.Equal("events-ok", eventsResult);

        var disable = await manager.DisableAsync("probe", TestContext.Current.CancellationToken);
        Assert.False(disable.Succeeded);
        Assert.Contains("Service cleanup failed", disable.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("events-dispose-first-throw", disable.Diagnostic, StringComparison.Ordinal);
        Assert.Equal(["events", "settings"], disposedOrder);
        Assert.Equal(PluginState.Failed, Find(manager, "probe").State);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(1, Volatile.Read(ref unloadingCount));
    }

    [Fact(Timeout = 15_000)]
    public async Task D4b_StopAsync_failure_still_disposes_plugin_clears_registrations_and_triggers_alc_unload()
    {
        using var workspace = new HardeningWorkspace();
        var directory = workspace.AddPlugin("failing-stop", entryType: FailingStopEntry);
        await using var manager = CreateCommandManager();

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("failing-stop", TestContext.Current.CancellationToken)).Succeeded);

        var extension = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var alc = AssemblyLoadContext.GetLoadContext(extension.Value.GetType().Assembly);
        Assert.NotNull(alc);
        var unloadingCount = 0;
        alc.Unloading += _ => Interlocked.Increment(ref unloadingCount);

        var result = await manager.DisableAsync("failing-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("StopAsync failed", result.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("intentional-stop-failure", result.Diagnostic, StringComparison.Ordinal);
        Assert.Equal(PluginState.Failed, Find(manager, "failing-stop").State);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.True(File.Exists(directory + ".stopped.txt"));
        Assert.True(File.Exists(directory + ".disposed.txt"));
        Assert.Equal(1, Volatile.Read(ref unloadingCount));

        // Repeat disable after failed cleanup must be a no-op without re-invoking ALC unload.
        var repeatDisable = await manager.DisableAsync("failing-stop", TestContext.Current.CancellationToken);
        Assert.True(repeatDisable.Succeeded, repeatDisable.Diagnostic);
        Assert.Equal(1, Volatile.Read(ref unloadingCount));
    }

    [Fact(Timeout = 15_000)]
    public async Task S5_StartContext_rejects_duplicate_and_late_registrations_and_withdraws_partial_staged_extensions()
    {
        using var workspace = new HardeningWorkspace();
        var directory = workspace.AddPlugin("s5.context");
        var manifest = await PluginManifest.ReadAsync(directory, TestContext.Current.CancellationToken);
        var capabilities = new Dictionary<string, PluginCapability>(StringComparer.Ordinal)
        {
            [PluginCapabilities.EditorCommands] = new(PluginCapabilities.EditorCommands, typeof(IPluginCommand))
        };
        await using var services = CreateServiceRegistry("s5.context", [PluginCapabilities.EditorCommands], new Dictionary<Type, PluginServiceRegistration>());
        var log = new PluginDiagnosticLog("s5.context");
        var registry = new PluginExtensionRegistry();

        // S5a: duplicate registration throws and closing with keepRegistrations=false withdraws staged items.
        var duplicateContext = new PluginStartContext(manifest, DefaultHost, capabilities, services, log);
        duplicateContext.RegisterExtension(PluginCapabilities.EditorCommands, "dup", new StubCommand("first"));
        var dupEx = Assert.Throws<InvalidOperationException>(() =>
            duplicateContext.RegisterExtension(PluginCapabilities.EditorCommands, "dup", new StubCommand("second")));
        Assert.Contains("Duplicate extension registration 'editor.commands/dup'", dupEx.Message, StringComparison.Ordinal);
        var withdrawn = duplicateContext.Close(keepRegistrations: false);
        Assert.Empty(withdrawn);
        Assert.Empty(registry.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));

        // S5c: late RegisterExtension after StartAsync closes the context must be rejected.
        var closedContext = new PluginStartContext(manifest, DefaultHost, capabilities, services, log);
        closedContext.RegisterExtension(PluginCapabilities.EditorCommands, "ok", new StubCommand("ok"));
        registry.Commit(closedContext.Close(keepRegistrations: true));
        Assert.Single(registry.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));

        var lateEx = Assert.Throws<InvalidOperationException>(() =>
            closedContext.RegisterExtension(PluginCapabilities.EditorCommands, "late", new StubCommand("late")));
        Assert.Equal("Extensions may only be registered during StartAsync.", lateEx.Message);
        Assert.Single(registry.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
    }

    [Fact(Timeout = 15_000)]
    public async Task S5_Partial_start_failure_rolls_back_fresh_dependency_chain_without_touching_existing_active_dependency()
    {
        using var workspace = new HardeningWorkspace();
        var existingDir = workspace.AddPlugin("existing");
        var freshBaseDir = workspace.AddPlugin("fresh-base");
        var freshMidDir = workspace.AddPlugin(
            "fresh-mid",
            dependencies: [new Dependency("fresh-base", "1.0.0")]);
        var partialFailDir = workspace.AddPlugin(
            "partial-fail",
            entryType: FailingStartEntry,
            dependencies: [new Dependency("existing", "1.0.0"), new Dependency("fresh-mid", "1.0.0")]);

        await using var manager = CreateCommandManager();
        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("existing", TestContext.Current.CancellationToken)).Succeeded);

        var existingExt = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var existingAlc = AssemblyLoadContext.GetLoadContext(existingExt.Value.GetType().Assembly);
        Assert.NotNull(existingAlc);
        var existingUnloading = 0;
        existingAlc.Unloading += _ => Interlocked.Increment(ref existingUnloading);

        var result = await manager.EnableAsync("partial-fail", TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("intentional-start-failure", result.Diagnostic, StringComparison.Ordinal);
        Assert.Equal(PluginState.Failed, Find(manager, "partial-fail").State);
        Assert.Equal(PluginState.Disabled, Find(manager, "fresh-mid").State);
        Assert.Equal(PluginState.Disabled, Find(manager, "fresh-base").State);
        Assert.Equal(PluginState.Active, Find(manager, "existing").State);

        Assert.True(File.Exists(partialFailDir + ".started.txt"));
        Assert.True(File.Exists(partialFailDir + ".stopped.txt"));
        Assert.True(File.Exists(partialFailDir + ".disposed.txt"));
        Assert.True(File.Exists(freshMidDir + ".stopped.txt"));
        Assert.True(File.Exists(freshMidDir + ".disposed.txt"));
        Assert.True(File.Exists(freshBaseDir + ".stopped.txt"));
        Assert.True(File.Exists(freshBaseDir + ".disposed.txt"));
        Assert.False(File.Exists(existingDir + ".stopped.txt"));
        Assert.False(File.Exists(existingDir + ".disposed.txt"));
        Assert.Equal(0, Volatile.Read(ref existingUnloading));

        var remaining = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal("existing", remaining.PluginId);
        Assert.Same(existingExt.Value, remaining.Value);
    }

    [Fact(Timeout = 15_000)]
    public async Task L4_Repeated_disable_and_double_DisposeAsync_are_idempotent_and_reject_post_dispose_operations()
    {
        using var workspace = new HardeningWorkspace();
        workspace.AddPlugin("probe");

        await using var manager = CreateCommandManager();
        var pluginsChangedCount = 0;
        manager.PluginsChanged += (_, _) => Interlocked.Increment(ref pluginsChangedCount);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(1, Volatile.Read(ref pluginsChangedCount));

        Assert.True((await manager.EnableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(2, Volatile.Read(ref pluginsChangedCount));

        var firstCommand = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var firstAlc = AssemblyLoadContext.GetLoadContext(firstCommand.GetType().Assembly);
        Assert.NotNull(firstAlc);
        var firstUnloading = 0;
        firstAlc.Unloading += _ => Interlocked.Increment(ref firstUnloading);

        // Repeat enable must be idempotent and keep the same extension instance without extra PluginsChanged.
        Assert.True((await manager.EnableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Same(firstCommand, Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value);
        Assert.Equal(2, Volatile.Read(ref pluginsChangedCount));

        Assert.True((await manager.DisableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(PluginState.Disabled, Find(manager, "probe").State);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(1, Volatile.Read(ref firstUnloading));
        Assert.Equal(3, Volatile.Read(ref pluginsChangedCount));

        // Repeat disable must not emit another Unloading or PluginsChanged event.
        Assert.True((await manager.DisableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(PluginState.Disabled, Find(manager, "probe").State);
        Assert.Equal(1, Volatile.Read(ref firstUnloading));
        Assert.Equal(3, Volatile.Read(ref pluginsChangedCount));

        // Re-enable before double DisposeAsync to verify disposal tears down active plugins cleanly once.
        Assert.True((await manager.EnableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(4, Volatile.Read(ref pluginsChangedCount));
        var secondCommand = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var secondAlc = AssemblyLoadContext.GetLoadContext(secondCommand.GetType().Assembly);
        Assert.NotNull(secondAlc);
        var secondUnloading = 0;
        secondAlc.Unloading += _ => Interlocked.Increment(ref secondUnloading);

        await manager.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref secondUnloading));
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(4, Volatile.Read(ref pluginsChangedCount));

        await manager.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref secondUnloading));
        Assert.Equal(4, Volatile.Read(ref pluginsChangedCount));

        var refreshAfterDispose = await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken);
        var enableAfterDispose = await manager.EnableAsync("probe", TestContext.Current.CancellationToken);
        var disableAfterDispose = await manager.DisableAsync("probe", TestContext.Current.CancellationToken);

        Assert.False(refreshAfterDispose.Succeeded);
        Assert.Equal("The plugin manager is disposed.", refreshAfterDispose.Diagnostic);
        Assert.False(enableAfterDispose.Succeeded);
        Assert.Equal("The plugin manager is disposed.", enableAfterDispose.Diagnostic);
        Assert.False(disableAfterDispose.Succeeded);
        Assert.Equal("The plugin manager is disposed.", disableAfterDispose.Diagnostic);
    }

    [Fact(Timeout = 15_000)]
    public async Task D3a_PluginManager_DisableAsync_cancels_and_drains_cooperative_event_handler_before_returning()
    {
        using var workspace = new HardeningWorkspace();
        workspace.AddPlugin(
            "d3a",
            entryType: CapabilityProbeEntry,
            capabilities: [PluginCapabilities.EditorCommands, PluginCapabilities.EditorEvents]);

        await using var bus = new PluginEventBus();
        IPluginEventBus? capturedScope = null;
        await using var manager = new PluginManager(
            DefaultHost,
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.EditorEvents)
            ],
            [
                new PluginServiceRegistration(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    scope =>
                    {
                        capturedScope = bus.CreateScope(scope.PluginId);
                        return capturedScope;
                    })
            ]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("d3a", TestContext.Current.CancellationToken)).Succeeded);
        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        Assert.Equal("events-ok", await ExecuteCommandAsync(cmd, "get-events"));
        Assert.NotNull(capturedScope);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handledCount = 0;

        _ = capturedScope.Subscribe<SceneChangedEvent>(async (_, ct) =>
        {
            Interlocked.Increment(ref handledCount);
            entered.TrySetResult();
            try
            {
                await blocked.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                exited.TrySetResult();
            }
        });

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "d3a-1"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var disable = await manager.DisableAsync("d3a", TestContext.Current.CancellationToken);
        Assert.True(disable.Succeeded, disable.Diagnostic);
        Assert.True(exited.Task.IsCompleted);

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "d3a-2"));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, Volatile.Read(ref handledCount));
    }

    [Fact(Timeout = 15_000)]
    public async Task D3b_PluginManager_DisableAsync_waits_for_non_cooperative_event_handler_until_pump_exits()
    {
        using var workspace = new HardeningWorkspace();
        workspace.AddPlugin(
            "d3b",
            entryType: CapabilityProbeEntry,
            capabilities: [PluginCapabilities.EditorCommands, PluginCapabilities.EditorEvents]);

        await using var bus = new PluginEventBus();
        IPluginEventBus? capturedScope = null;
        await using var manager = new PluginManager(
            DefaultHost,
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.EditorEvents)
            ],
            [
                new PluginServiceRegistration(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    scope =>
                    {
                        capturedScope = bus.CreateScope(scope.PluginId);
                        return capturedScope;
                    })
            ]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("d3b", TestContext.Current.CancellationToken)).Succeeded);
        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        Assert.Equal("events-ok", await ExecuteCommandAsync(cmd, "get-events"));
        Assert.NotNull(capturedScope);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = capturedScope.Subscribe<SceneChangedEvent>(async (_, _) =>
        {
            entered.TrySetResult();
            try
            {
                // Deliberately ignore the CancellationToken to verify ScopedPluginEventBus.DisposeAsync awaits _pumpTask.
                await releaseGate.Task.ConfigureAwait(false);
            }
            finally
            {
                exited.TrySetResult();
            }
        });

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "d3b-1"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var disableTask = manager.DisableAsync("d3b", TestContext.Current.CancellationToken);
        var completedEarly = await Task.WhenAny(disableTask, Task.Delay(150, TestContext.Current.CancellationToken));
        Assert.NotSame(disableTask, completedEarly);
        Assert.False(disableTask.IsCompleted);
        Assert.False(exited.Task.IsCompleted);

        releaseGate.TrySetResult();
        var disableResult = await disableTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(disableResult.Succeeded, disableResult.Diagnostic);
        Assert.True(exited.Task.IsCompleted);
    }

    [Fact(Timeout = 15_000)]
    public async Task D3c_Synchronous_subscription_Dispose_returns_before_blocked_handler_completes()
    {
        await using var bus = new PluginEventBus();
        var scope = bus.CreateScope("d3c.plugin");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handledCount = 0;

        var subscription = scope.Subscribe<SceneChangedEvent>(async (_, _) =>
        {
            Interlocked.Increment(ref handledCount);
            entered.TrySetResult();
            try
            {
                await releaseGate.Task.ConfigureAwait(false);
            }
            finally
            {
                exited.TrySetResult();
            }
        });

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "d3c-1"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Synchronous unsubscribe stops future queueing immediately but does not wait for the in-flight handler.
        subscription.Dispose();
        Assert.False(exited.Task.IsCompleted);

        bus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "d3c-2"));
        releaseGate.TrySetResult();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await ((IAsyncDisposable)scope).DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref handledCount));
    }

    [Fact(Timeout = 30_000)]
    public async Task L5_Strong_reference_blocks_collectible_alc_collection_until_released_across_NoInlining_boundary()
    {
        using var workspace = new HardeningWorkspace();
        workspace.AddPlugin("probe");

        await using var manager = CreateCommandManager();
        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);

        // Arm A: hold a strong reference across forced GC rounds after DisableAsync (unload request != reclamation).
        var armA = RunArmAWithRetainedStrongReference(manager, DefaultGcRounds);
        Assert.Equal(1, armA.UnloadingCount);

        if (!Debugger.IsAttached)
        {
            // Once the NoInlining frame pops, no strong reference remains; verify collection while manager stays alive.
            var armACollected = CollectWeakReferences(armA.Targets, DefaultGcRounds);
            GC.KeepAlive(manager);
            Assert.True(armACollected, "All weak references should be collected once the retained strong reference leaves scope.");

            // Arm B: natural enable/execute/disable control without holding any strong reference.
            var armB = RunArmBNaturalRelease(manager);
            Assert.Equal(1, armB.UnloadingCount);
            var armBCollected = CollectWeakReferences(armB.Targets, DefaultGcRounds);
            GC.KeepAlive(manager);
            Assert.True(armBCollected, "Collectible plugin object, assemblies, and ALC should be collected while manager stays alive.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UnloadWeakProbe RunArmAWithRetainedStrongReference(PluginManager manager, int gcRounds)
    {
        var enable = manager.EnableAsync("probe").GetAwaiter().GetResult();
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var extension = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var strongCommand = extension.Value;
        var execResult = strongCommand
            .ExecuteAsync(new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null), CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        Assert.Equal("private-dependency:probe|collectible=True|privateSameContext=True", execResult.Message);

        var pluginAssembly = strongCommand.GetType().Assembly;
        var alc = AssemblyLoadContext.GetLoadContext(pluginAssembly);
        Assert.NotNull(alc);
        Assert.True(alc.IsCollectible);
        var privateAssembly = Assert.Single(alc.Assemblies, a => a.GetName().Name == "Yukiori.PluginFixture.PrivateDependency");

        var unloadingCounter = new int[1];
        alc.Unloading += _ => Interlocked.Increment(ref unloadingCounter[0]);

        var commandWeak = new WeakReference(strongCommand, trackResurrection: true);
        var pluginAsmWeak = new WeakReference(pluginAssembly, trackResurrection: true);
        var privateAsmWeak = new WeakReference(privateAssembly, trackResurrection: true);
        var alcWeak = new WeakReference(alc, trackResurrection: true);

        var disable = manager.DisableAsync("probe").GetAwaiter().GetResult();
        Assert.True(disable.Succeeded, disable.Diagnostic);
        Assert.Equal(PluginState.Disabled, Find(manager, "probe").State);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(1, Volatile.Read(ref unloadingCounter[0]));

        for (var round = 0; round < gcRounds; round++)
        {
            ForceFullCompactingGc();
            Assert.True(commandWeak.IsAlive, $"Strong reference should keep command alive on GC round {round + 1}.");
            Assert.True(pluginAsmWeak.IsAlive, $"Strong reference should keep plugin assembly alive on GC round {round + 1}.");
            Assert.True(privateAsmWeak.IsAlive, $"Strong reference should keep private dependency alive on GC round {round + 1}.");
            Assert.True(alcWeak.IsAlive, $"Strong reference should keep collectible ALC alive on GC round {round + 1}.");
        }

        GC.KeepAlive(strongCommand);
        return new UnloadWeakProbe([commandWeak, pluginAsmWeak, privateAsmWeak, alcWeak], Volatile.Read(ref unloadingCounter[0]));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UnloadWeakProbe RunArmBNaturalRelease(PluginManager manager)
    {
        var enable = manager.EnableAsync("probe").GetAwaiter().GetResult();
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var extension = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        var command = extension.Value;
        var execResult = command
            .ExecuteAsync(new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null), CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        Assert.Equal("private-dependency:probe|collectible=True|privateSameContext=True", execResult.Message);

        var pluginAssembly = command.GetType().Assembly;
        var alc = AssemblyLoadContext.GetLoadContext(pluginAssembly);
        Assert.NotNull(alc);
        Assert.True(alc.IsCollectible);
        var privateAssembly = Assert.Single(alc.Assemblies, a => a.GetName().Name == "Yukiori.PluginFixture.PrivateDependency");

        var unloadingCounter = new int[1];
        alc.Unloading += _ => Interlocked.Increment(ref unloadingCounter[0]);

        var targets = new[]
        {
            new WeakReference(command, trackResurrection: true),
            new WeakReference(pluginAssembly, trackResurrection: true),
            new WeakReference(privateAssembly, trackResurrection: true),
            new WeakReference(alc, trackResurrection: true)
        };

        var disable = manager.DisableAsync("probe").GetAwaiter().GetResult();
        Assert.True(disable.Succeeded, disable.Diagnostic);
        Assert.Equal(PluginState.Disabled, Find(manager, "probe").State);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(1, Volatile.Read(ref unloadingCounter[0]));

        return new UnloadWeakProbe(targets, Volatile.Read(ref unloadingCounter[0]));
    }

    private static bool CollectWeakReferences(WeakReference[] targets, int maxRounds)
    {
        for (var round = 0; round < maxRounds; round++)
        {
            ForceFullCompactingGc();
            if (targets.All(target => !target.IsAlive))
                return true;
        }
        return targets.All(target => !target.IsAlive);
    }

    private static void ForceFullCompactingGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static PluginServiceRegistry CreateServiceRegistry(
        string pluginId,
        string[] capabilities,
        IReadOnlyDictionary<Type, PluginServiceRegistration> registrations) =>
        new(
            new PluginServiceScope(
                pluginId,
                DefaultHost,
                new HashSet<string>(capabilities, StringComparer.Ordinal)),
            registrations);

    private static PluginManager CreateCommandManager() => new(
        DefaultHost,
        [new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);

    private static PluginInfo Find(PluginManager manager, string id) =>
        Assert.Single(manager.Plugins, plugin => plugin.Id == id);

    private static async Task<string> ExecuteCommandAsync(IPluginCommand command, string action)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["action"] = action };
        var ctx = new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null, metadata);
        return (await command.ExecuteAsync(ctx, TestContext.Current.CancellationToken)).Message;
    }

    private sealed record UnloadWeakProbe(WeakReference[] Targets, int UnloadingCount);
    private sealed record Dependency(string Id, string MinimumVersion, string? MaximumVersion = null);

    private sealed class StubCommand(string label) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From(label);
        public LocalizedText? Description => null;
        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PluginCommandResult(label));
    }

    private sealed class RecordingSettingsStorage(string name, List<string> disposedOrder, Exception? throwOnDispose = null)
        : IPluginSettingsStorage, IAsyncDisposable
    {
        public int MaxBytes => IPluginSettingsStorage.DefaultMaxBytes;
        public Task<string?> ReadRawJsonAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task WriteRawJsonAsync(string json, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<T?> ReadAsync<T>(CancellationToken cancellationToken = default) => Task.FromResult<T?>(default);
        public Task WriteAsync<T>(T value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            disposedOrder.Add(name);
            if (throwOnDispose is not null)
                return ValueTask.FromException(throwOnDispose);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingProjectStorage(string name, List<string> disposedOrder, Exception? throwOnDispose = null)
        : IPluginProjectStorage, IAsyncDisposable
    {
        public Task<string?> ReadExtensionJsonAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task WriteExtensionJsonAsync(string key, string json, bool isModernExclusive = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RemoveExtensionAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> ListExtensionKeysAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<byte[]?> ReadResourceAsync(string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task WriteResourceAsync(string relativePath, ReadOnlyMemory<byte> data, bool isModernExclusive = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RemoveResourceAsync(string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> ListResourcePathsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

        public ValueTask DisposeAsync()
        {
            disposedOrder.Add(name);
            if (throwOnDispose is not null)
                return ValueTask.FromException(throwOnDispose);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyncDisposableEventBus(string name, List<string> disposedOrder, Exception? throwOnDispose = null)
        : IPluginEventBus, IDisposable
    {
        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent => NoopDisposable.Instance;
        public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : PluginEvent => NoopDisposable.Instance;

        public void Dispose()
        {
            disposedOrder.Add(name);
            if (throwOnDispose is not null)
                throw throwOnDispose;
        }
    }

    private sealed class AsyncDisposableEventBus(string name, List<string> disposedOrder, Exception? throwOnDispose = null)
        : IPluginEventBus, IAsyncDisposable
    {
        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent => NoopDisposable.Instance;
        public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : PluginEvent => NoopDisposable.Instance;

        public ValueTask DisposeAsync()
        {
            disposedOrder.Add(name);
            if (throwOnDispose is not null)
                return ValueTask.FromException(throwOnDispose);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DualRoleService(string name, List<string> disposedOrder)
        : IPluginSettingsStorage, IPluginEventBus, IAsyncDisposable
    {
        public int MaxBytes => IPluginSettingsStorage.DefaultMaxBytes;
        public Task<string?> ReadRawJsonAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task WriteRawJsonAsync(string json, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<T?> ReadAsync<T>(CancellationToken cancellationToken = default) => Task.FromResult<T?>(default);
        public Task WriteAsync<T>(T value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent => NoopDisposable.Instance;
        public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : PluginEvent => NoopDisposable.Instance;

        public ValueTask DisposeAsync()
        {
            disposedOrder.Add(name);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class HardeningWorkspace : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public HardeningWorkspace([CallerMemberName] string testName = "")
        {
            Root = Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", $"{testName}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string AddPlugin(
            string id,
            string entryType = CommandEntry,
            string version = "1.0.0",
            Dependency[]? dependencies = null,
            string[]? capabilities = null,
            string? directoryName = null)
        {
            var source = Path.Combine(AppContext.BaseDirectory, "PluginFixtures");
            Assert.True(File.Exists(Path.Combine(source, "Yukiori.PluginFixture.dll")), "The actual compiled plugin fixture is missing.");
            Assert.True(File.Exists(Path.Combine(source, "Yukiori.PluginFixture.PrivateDependency.dll")), "The compiled private dependency is missing.");
            var directory = Path.Combine(Root, directoryName ?? id);
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(directory, "mda-plugin.json"), JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                Id = id,
                Name = $"Hardening fixture {id}",
                Version = version,
                EntryAssembly = "Yukiori.PluginFixture.dll",
                EntryType = entryType,
                ApiVersion = PluginHostInfo.CurrentApiVersion,
                MinimumHostVersion = "0.1.0",
                Dependencies = dependencies ?? [],
                Capabilities = capabilities ?? [PluginCapabilities.EditorCommands]
            }, JsonOptions));
            return directory;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup; Windows may retain brief file handles while collectible ALCs unload.
            }
        }
    }
}
