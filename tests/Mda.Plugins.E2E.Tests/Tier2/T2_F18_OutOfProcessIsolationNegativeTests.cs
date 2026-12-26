// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Reflection;
using System.Text;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Plugins.Isolation;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F18")]
public sealed class T2_F18_OutOfProcessIsolationNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IsolatedPluginWorkerLaunchSpec ResolveWorkerLaunchSpec() =>
        IsolatedPluginWorkerLaunchSpec.ForAppDirectory(RepoGateRunner.ResolveAppOutputDirectory(), "Mda.App");

    private static PluginHostInfo CreateHostInfo() =>
        new(new Version(1, 0, 0), PluginHostInfo.CurrentApiVersion, "en");

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_01_FailFastCrashIsolatesHostWithdrawsProxiesAndBoundsStderrTo16KiB()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.failfast");
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopFailFast;

            public sealed class FailFastPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "crash", new CrashCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class CrashCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Crash");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        Console.Error.Write("STDERR_BEGIN:");
                        Console.Error.Write(new string('E', 32 * 1024));
                        Console.Error.Flush();
                        Environment.FailFast("t2-f18-intentional-failfast");
                        return ValueTask.FromResult(new PluginCommandResult("unreachable"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.failfast",
                Name = "OOP FailFast",
                EntryAssembly = "E2eOopFailFast.dll",
                EntryType = "E2eOopFailFast.FailFastPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var faultEventTcs = new TaskCompletionSource<IsolatedPluginFaultEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault);
        supervisor.PluginFaulted += (_, args) => faultEventTcs.TrySetResult(args);

        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await supervisor.EnableAsync("e2e.oop.failfast", Token)).Succeeded);

        int workerPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.failfast"));
        var proxy = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;

        var faultEx = await Assert.ThrowsAsync<IsolatedPluginFaultException>(() =>
            proxy.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token).AsTask());
        Assert.Equal("e2e.oop.failfast", faultEx.PluginId);
        Assert.Equal(workerPid, faultEx.WorkerProcessId);

        var faultArgs = await faultEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal("e2e.oop.failfast", faultArgs.PluginId);
        Assert.Equal(workerPid, faultArgs.WorkerProcessId);

        // Crash immediately withdraws proxies and marks plugin Failed.
        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(PluginState.Failed, Assert.Single(supervisor.Plugins).State);
        Assert.Null(supervisor.GetWorkerProcessId("e2e.oop.failfast"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            proxy.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token).AsTask());

        string stderr = supervisor.GetLastStderr("e2e.oop.failfast") ?? string.Empty;
        Assert.Contains("STDERR_BEGIN:", stderr, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(stderr) <= PluginExecutionPolicy.DefaultMaxStderrBytes,
            $"Captured stderr exceeded 16 KiB cap: {Encoding.UTF8.GetByteCount(stderr)} bytes.");

        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_02_StartupTimeoutKillsHangingWorkerProcessTree()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.hangstart");
        string pidFile = scope.FilePath("hang-start-pid.txt");
        string source = $$"""
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopHangStart;

            public sealed class HangStartPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    File.WriteAllText({{FormatLiteral(pidFile)}}, Environment.ProcessId.ToString());
                    Thread.Sleep(Timeout.Infinite);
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
                Id = "e2e.oop.hangstart",
                Name = "OOP Hang Start",
                EntryAssembly = "E2eOopHangStart.dll",
                EntryType = "E2eOopHangStart.HangStartPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var policy = PluginExecutionPolicy.OutOfProcessDefault with
        {
            StartupTimeout = TimeSpan.FromSeconds(2),
            PipeConnectTimeout = TimeSpan.FromSeconds(2)
        };

        await using var supervisor = new IsolatedPluginSupervisor(CreateHostInfo(), ResolveWorkerLaunchSpec(), policy);
        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);

        var enable = await supervisor.EnableAsync("e2e.oop.hangstart", Token);
        Assert.False(enable.Succeeded);
        Assert.Contains("timed out", enable.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PluginState.Failed, Assert.Single(supervisor.Plugins).State);
        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));

        if (File.Exists(pidFile) && int.TryParse(await File.ReadAllTextAsync(pidFile, Token), out int workerPid))
            await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public Task T2_F18_03_CommandTimeoutKillsWorkerProcessTreeAndWithdrawsProxies() =>
        VerifyCommandTimeoutAsync(null);

    [Theory(Timeout = 60_000)]
    [InlineData(nameof(IsolatedPluginSupervisor.PluginFaulted))]
    [InlineData(nameof(IsolatedPluginSupervisor.PluginsChanged))]
    public Task T2_F18_03_CommandTimeoutDisposesDetachedSessionWhenObserverThrows(string observer) =>
        VerifyCommandTimeoutAsync(observer);

    private static async Task VerifyCommandTimeoutAsync(string? throwingObserver)
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.hangcmd");
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopHangCmd;

            public sealed class HangCommandPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "hang", new HangCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class HangCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Hang");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        Thread.Sleep(Timeout.Infinite);
                        return ValueTask.FromResult(new PluginCommandResult("never"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.hangcmd",
                Name = "OOP Hang Cmd",
                EntryAssembly = "E2eOopHangCmd.dll",
                EntryType = "E2eOopHangCmd.HangCommandPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var policy = PluginExecutionPolicy.OutOfProcessDefault with
        {
            CommandTimeout = TimeSpan.FromMilliseconds(1200)
        };

        await using var supervisor = new IsolatedPluginSupervisor(CreateHostInfo(), ResolveWorkerLaunchSpec(), policy);
        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await supervisor.EnableAsync("e2e.oop.hangcmd", Token)).Succeeded);

        int workerPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.hangcmd"));
        var proxy = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;

        // Once failed, the supervisor deliberately exposes no session. Keep the actual
        // worker session through its proxy so a detached but undisposed session is observable.
        var sessionField = Assert.Single(proxy.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
            field => field.FieldType == typeof(IsolatedPluginSession));
        var session = Assert.IsType<IsolatedPluginSession>(sessionField.GetValue(proxy));
        Assert.Equal(IsolatedPluginSessionState.Running, session.State);
        int throws = 0;
        void FailObserver()
        {
            Interlocked.Increment(ref throws);
            throw new InvalidOperationException("Fault observer failed.");
        }

        if (throwingObserver == nameof(IsolatedPluginSupervisor.PluginFaulted))
            supervisor.PluginFaulted += (_, _) => FailObserver();
        if (throwingObserver == nameof(IsolatedPluginSupervisor.PluginsChanged))
            supervisor.PluginsChanged += (_, _) =>
            {
                if (supervisor.Plugins.Single().State == PluginState.Failed)
                    FailObserver();
            };

        await Assert.ThrowsAsync<TimeoutException>(() =>
            proxy.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token).AsTask());

        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(PluginState.Failed, Assert.Single(supervisor.Plugins).State);
        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
        Assert.Equal(throwingObserver is null ? 0 : 1, Volatile.Read(ref throws));
        Assert.Null(supervisor.GetSessionState("e2e.oop.hangcmd"));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.State != IsolatedPluginSessionState.Disposed && DateTime.UtcNow < deadline)
            await Task.Delay(25, Token);
        Assert.Equal(IsolatedPluginSessionState.Disposed, session.State);
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_04_ShutdownTimeoutKillsHangingWorkerOnDisable()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.hangstop");
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopHangStop;

            public sealed class HangStopPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "noop", new NoopCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    Thread.Sleep(Timeout.Infinite);
                    return ValueTask.CompletedTask;
                }

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class NoopCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Noop");
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new PluginCommandResult("ok"));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.hangstop",
                Name = "OOP Hang Stop",
                EntryAssembly = "E2eOopHangStop.dll",
                EntryType = "E2eOopHangStop.HangStopPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var policy = PluginExecutionPolicy.OutOfProcessDefault with
        {
            ShutdownTimeout = TimeSpan.FromMilliseconds(1200)
        };

        await using var supervisor = new IsolatedPluginSupervisor(CreateHostInfo(), ResolveWorkerLaunchSpec(), policy);
        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await supervisor.EnableAsync("e2e.oop.hangstop", Token)).Succeeded);

        int workerPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.hangstop"));
        var disable = await supervisor.DisableAsync("e2e.oop.hangstop", Token);

        Assert.False(disable.Succeeded);
        Assert.Contains("timed out", disable.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Null(supervisor.GetWorkerProcessId("e2e.oop.hangstop"));
        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_05_NonCooperativeCancellationKillsWorkerProcessTree()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.noncoop");
        string enteredMarker = scope.FilePath("noncoop-entered.txt");
        string source = $$"""
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopNonCoop;

            public sealed class NonCoopPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "spin", new SpinCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class SpinCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Spin");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        File.WriteAllText({{FormatLiteral(enteredMarker)}}, Environment.ProcessId.ToString());
                        // Intentionally ignore cancellationToken to exercise host non-cooperative cancellation kill.
                        using var never = new ManualResetEventSlim(false);
                        never.Wait();
                        return ValueTask.FromResult(new PluginCommandResult("unreachable"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.noncoop",
                Name = "OOP NonCoop",
                EntryAssembly = "E2eOopNonCoop.dll",
                EntryType = "E2eOopNonCoop.NonCoopPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var policy = PluginExecutionPolicy.OutOfProcessDefault with
        {
            CommandTimeout = TimeSpan.FromSeconds(20),
            CancellationGracePeriod = TimeSpan.FromMilliseconds(350)
        };

        await using var supervisor = new IsolatedPluginSupervisor(CreateHostInfo(), ResolveWorkerLaunchSpec(), policy);
        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await supervisor.EnableAsync("e2e.oop.noncoop", Token)).Succeeded);

        int workerPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.noncoop"));
        var proxy = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var execTask = proxy.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), callerCts.Token).AsTask();

        // Wait until the worker definitely entered the non-cooperative command, then cancel.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!File.Exists(enteredMarker) && DateTime.UtcNow < deadline)
            await Task.Delay(25, Token);
        Assert.True(File.Exists(enteredMarker), "Worker command did not start before timeout.");

        var sw = Stopwatch.StartNew();
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
            $"Non-cooperative cancellation should kill worker promptly after grace period, took {sw.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(PluginState.Failed, Assert.Single(supervisor.Plugins).State);
        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_06_WrongOrMissingAuthTokenIsRejectedByRealWorkerProcess()
    {
        var launch = ResolveWorkerLaunchSpec();

        // 1. Missing YUKIORI_PLUGIN_WORKER_TOKEN env var -> immediate non-zero exit.
        {
            var psi = CreateWorkerPsi(launch, PluginIpcChannel.CreateUniquePipeName("e2e-notoken"), envToken: null);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch worker.");
            string stderr = await proc.StandardError.ReadToEndAsync(Token);
            await proc.WaitForExitAsync(Token);
            Assert.Equal(IsolatedPluginWorkerHost.ExitCodeInvalidArguments, proc.ExitCode);
            Assert.Contains(PluginIpcProtocol.AuthTokenEnvVar, stderr, StringComparison.Ordinal);
        }

        // 2. Wrong handshake auth token -> HelloResponse(Accepted=false) and ExitCodeAuthenticationFailed.
        {
            string pipeName = PluginIpcChannel.CreateUniquePipeName("e2e-badtoken");
            await using var server = PluginIpcChannel.CreateServer(pipeName);
            var psi = CreateWorkerPsi(launch, pipeName, envToken: "real-expected-secret");
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch worker.");
            try
            {
                await server.WaitForConnectionAsync(TimeSpan.FromSeconds(10), Token);
                await server.SendAsync(
                    PluginIpcProtocol.CreateEnvelope(
                        PluginIpcMessageKind.HelloRequest,
                        "hello-bad",
                        new HelloRequestPayload("wrong-attacker-token", Environment.ProcessId)),
                    Token);

                var reply = await server.ReceiveAsync(Token);
                Assert.NotNull(reply);
                Assert.Equal(PluginIpcMessageKind.HelloResponse, reply!.Kind);
                var hello = PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(reply);
                Assert.False(hello.Accepted);

                await proc.WaitForExitAsync(Token);
                Assert.Equal(IsolatedPluginWorkerHost.ExitCodeAuthenticationFailed, proc.ExitCode);
            }
            finally
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_07_ExistingInProcessPluginManagerContractsAndRepoGatesRemainIntact()
    {
        // 1. Contracts 4.0.0.0 ABI matches the current host.
        Assert.Equal(new Version(4, 0, 0, 0), typeof(IMdaPlugin).Assembly.GetName().Version);

        // 2. Existing in-process PluginManager remains 100% compatible.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("inproc-plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.inproc.compat");
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eInProcCompat;

            public sealed class InProcPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "ping", new PingCmd());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class PingCmd : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Ping");
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new PluginCommandResult($"inproc-pid={Environment.ProcessId}"));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.inproc.compat",
                Name = "InProc Compat",
                EntryAssembly = "E2eInProcCompat.dll",
                EntryType = "E2eInProcCompat.InProcPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(
            CreateHostInfo(),
            [new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);
        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.inproc.compat", Token)).Succeeded);
        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        Assert.Equal($"inproc-pid={Environment.ProcessId}", (await cmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token)).Message);
        Assert.True((await manager.DisableAsync("e2e.inproc.compat", Token)).Succeeded);

        // 3. RepoGates remain green.
        RepoGateRunner.VerifyCoreNeutrality();
        RepoGateRunner.VerifyD3D12RenderingDecoupling();
        RepoGateRunner.VerifyD3D12ViewOutputBoundary();
        RepoGateRunner.VerifyClassicIsolation();
        RepoGateRunner.VerifyAppDepsJsonZeroPluginCoupling();
        RepoGateRunner.VerifySourceIndex(verifyHashes: true);
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_08_DisableOrDisposeWhileCommandInFlightTerminatesPendingCallPromptlyWithoutFault()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.inflight");
        string markerDir = scope.Subdir("markers");
        string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopInFlight;

            public sealed class InFlightBlockingPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "block", new BlockingCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class BlockingCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Block");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        string marker = context.TargetMetadata!["marker"];
                        File.WriteAllText(marker, Environment.ProcessId.ToString());
                        // Intentionally ignore cancellation so worker StopAsync/Shutdown completes while command is still pending.
                        using var never = new ManualResetEventSlim(false);
                        never.Wait();
                        return ValueTask.FromResult(new PluginCommandResult("unreachable"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.inflight",
                Name = "OOP InFlight",
                EntryAssembly = "E2eOopInFlight.dll",
                EntryType = "E2eOopInFlight.InFlightBlockingPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        // Use full 30s CommandTimeout to prove DisableAsync/DisposeAsync terminate pending requests promptly
        // rather than hanging until CommandTimeout or triggering FaultAndTerminate.
        var policy = PluginExecutionPolicy.OutOfProcessDefault with
        {
            CommandTimeout = TimeSpan.FromSeconds(30),
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        };

        int faultedEvents = 0;
        await using var supervisor = new IsolatedPluginSupervisor(CreateHostInfo(), ResolveWorkerLaunchSpec(), policy);
        supervisor.PluginFaulted += (_, _) => Interlocked.Increment(ref faultedEvents);

        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);

        // 1. DisableAsync while command is in flight.
        Assert.True((await supervisor.EnableAsync("e2e.oop.inflight", Token)).Succeeded);
        int pid1 = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.inflight"));
        var proxy1 = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;

        string marker1 = Path.Combine(markerDir, "entered-1.txt");
        var exec1 = proxy1.ExecuteAsync(
            new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, new Dictionary<string, string> { ["marker"] = marker1 }),
            Token).AsTask();

        await WaitForFileAsync(marker1, TimeSpan.FromSeconds(10), Token);

        var sw1 = Stopwatch.StartNew();
        var disableResult = await supervisor.DisableAsync("e2e.oop.inflight", Token);
        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() => exec1.WaitAsync(TimeSpan.FromSeconds(10), Token));
        sw1.Stop();

        Assert.True(disableResult.Succeeded, disableResult.Diagnostic);
        Assert.IsNotType<IsolatedPluginFaultException>(ex1);
        Assert.True(sw1.Elapsed < TimeSpan.FromSeconds(8), $"In-flight command should terminate promptly on DisableAsync, took {sw1.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.Equal(0, Volatile.Read(ref faultedEvents));
        Assert.Equal(PluginState.Disabled, Assert.Single(supervisor.Plugins).State);
        await AssertProcessExitedAsync(pid1, TimeSpan.FromSeconds(5));

        // 2. Supervisor.DisposeAsync while command is in flight.
        Assert.True((await supervisor.EnableAsync("e2e.oop.inflight", Token)).Succeeded);
        int pid2 = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.inflight"));
        var proxy2 = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;

        string marker2 = Path.Combine(markerDir, "entered-2.txt");
        var exec2 = proxy2.ExecuteAsync(
            new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, new Dictionary<string, string> { ["marker"] = marker2 }),
            Token).AsTask();

        await WaitForFileAsync(marker2, TimeSpan.FromSeconds(10), Token);

        var sw2 = Stopwatch.StartNew();
        await supervisor.DisposeAsync();
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() => exec2.WaitAsync(TimeSpan.FromSeconds(10), Token));
        sw2.Stop();

        Assert.IsNotType<IsolatedPluginFaultException>(ex2);
        Assert.True(sw2.Elapsed < TimeSpan.FromSeconds(8), $"In-flight command should terminate promptly on DisposeAsync, took {sw2.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.Equal(0, Volatile.Read(ref faultedEvents));
        await AssertProcessExitedAsync(pid2, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_09_ThrowingCancellationCallbackDoesNotBypassHostExitForcedTermination()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.throwcancel");
        string enteredMarker = scope.FilePath("throw-cancel-entered.txt");
        string source = $$"""
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopThrowCancel;

            public sealed class ThrowingCancelCallbackPlugin : IMdaPlugin
            {
                private CancellationTokenRegistration _startReg;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    _startReg = cancellationToken.Register(() => throw new InvalidOperationException("faulty-start-cancel-callback"));
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "hang", new ThrowingCancelCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    // Hang StopAsync so host-gone recovery must rely on the 2s grace timer and forced Environment.Exit(5).
                    Thread.Sleep(Timeout.Infinite);
                    return ValueTask.CompletedTask;
                }

                public ValueTask DisposeAsync()
                {
                    _startReg.Dispose();
                    return ValueTask.CompletedTask;
                }

                private sealed class ThrowingCancelCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("ThrowCancel");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        using var cmdReg = cancellationToken.Register(() => throw new InvalidOperationException("faulty-cmd-cancel-callback"));
                        File.WriteAllText({{FormatLiteral(enteredMarker)}}, Environment.ProcessId.ToString());
                        Thread.Sleep(Timeout.Infinite);
                        return ValueTask.FromResult(new PluginCommandResult("unreachable"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.throwcancel",
                Name = "OOP ThrowCancel",
                EntryAssembly = "E2eOopThrowCancel.dll",
                EntryType = "E2eOopThrowCancel.ThrowingCancelCallbackPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var discovery = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault with { BindWorkerToJobObject = false });
        Assert.True((await discovery.RefreshAsync([pluginsRoot], Token)).Succeeded);
        string expectedDigest = Assert.Single(discovery.Plugins).Package!.Digest;

        using var dummyHost = Process.Start(new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/c ping -n 30 127.0.0.1 >nul" : "-c \"sleep 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start dummy host process.");

        string pipeName = PluginIpcChannel.CreateUniquePipeName("e2e-throw-cancel");
        string authToken = "throw-cancel-secret";
        await using var server = PluginIpcChannel.CreateServer(pipeName);

        var psi = CreateWorkerPsi(ResolveWorkerLaunchSpec(), pipeName, authToken);
        psi.Environment[PluginIpcProtocol.ExpectedDigestEnvVar] = expectedDigest;

        using var workerProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker process.");
        try
        {
            await server.WaitForConnectionAsync(TimeSpan.FromSeconds(10), Token);
            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.HelloRequest, "h1", new HelloRequestPayload(authToken, dummyHost.Id)),
                Token);
            var helloReply = await server.ReceiveAsync(Token);
            Assert.NotNull(helloReply);
            Assert.True(PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(helloReply!).Accepted);

            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.StartPluginRequest,
                    "s1",
                    new StartPluginRequestPayload("e2e.oop.throwcancel", pluginDir, expectedDigest, "1.0.0", PluginHostInfo.CurrentApiVersion, "en", [PluginCapabilities.EditorCommands])),
                Token);
            var startReply = await server.ReceiveAsync(Token);
            Assert.NotNull(startReply);
            Assert.True(PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(startReply!).Succeeded);

            // Launch command so both cmdCts and _workerCts hold throwing cancellation callbacks.
            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandRequest,
                    "c1",
                    new ExecuteCommandRequestPayload("hang", "en", WorkspaceSelectionDto.FromSummary(WorkspaceSelectionSummary.Empty))),
                Token);

            await WaitForFileAsync(enteredMarker, TimeSpan.FromSeconds(10), Token);
            Assert.False(workerProc.HasExited);

            // Kill dummy host while keeping pipe open: throwing callbacks must NOT bypass 2s grace forced exit (exit code 5).
            dummyHost.Kill(entireProcessTree: true);
            await dummyHost.WaitForExitAsync(Token);

            await workerProc.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(IsolatedPluginWorkerHost.ExitCodeHostExited, workerProc.ExitCode);
        }
        finally
        {
            if (!dummyHost.HasExited)
                dummyHost.Kill(entireProcessTree: true);
            if (!workerProc.HasExited)
                workerProc.Kill(entireProcessTree: true);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task T2_F18_10_StartPluginResponseSendFailureRollsBackWorkerStateWithoutDoubleCleanup()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string oversizedDir = Path.Combine(pluginsRoot, "e2e.oop.oversized");
        string smallDir = Path.Combine(pluginsRoot, "e2e.oop.small");
        string stopLogFile = scope.FilePath("oversized-stop-log.txt");
        string disposeLogFile = scope.FilePath("oversized-dispose-log.txt");

        string oversizedSource = $$"""
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopOversized;

            public sealed class OversizedResponsePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "huge", new HugeCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    File.AppendAllText({{FormatLiteral(stopLogFile)}}, "stop\n");
                    return ValueTask.CompletedTask;
                }

                public ValueTask DisposeAsync()
                {
                    File.AppendAllText({{FormatLiteral(disposeLogFile)}}, "dispose\n");
                    return ValueTask.CompletedTask;
                }

                private sealed class HugeCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From(new string('T', 5000));
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new PluginCommandResult("ok"));
                }
            }
            """;

        string smallSource = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopSmall;

            public sealed class SmallPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "ok", new OkCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class OkCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Ok");
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new PluginCommandResult("small-ok"));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            oversizedDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.oversized",
                Name = "OOP Oversized",
                EntryAssembly = "E2eOopOversized.dll",
                EntryType = "E2eOopOversized.OversizedResponsePlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            oversizedSource,
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            smallDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.small",
                Name = "OOP Small",
                EntryAssembly = "E2eOopSmall.dll",
                EntryType = "E2eOopSmall.SmallPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            smallSource,
            cancellationToken: Token);

        await using var discovery = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault);
        Assert.True((await discovery.RefreshAsync([pluginsRoot], Token)).Succeeded);
        string oversizedDigest = Assert.Single(discovery.Plugins, p => p.Id == "e2e.oop.oversized").Package!.Digest;
        string smallDigest = Assert.Single(discovery.Plugins, p => p.Id == "e2e.oop.small").Package!.Digest;

        const int cap = PluginExecutionPolicy.MinIpcFrameBytes;
        string pipeName = PluginIpcChannel.CreateUniquePipeName("e2e-start-rollback");
        await using var server = PluginIpcChannel.CreateServer(pipeName, maxFrameBytes: cap);

        var workerTask = IsolatedPluginWorkerHost.RunNamedPipeAsync(
            pipeName,
            expectedAuthToken: "rollback-secret",
            expectedEnvDigest: null,
            Token,
            maxFrameBytes: cap);

        await server.WaitForConnectionAsync(TimeSpan.FromSeconds(5), Token);
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.HelloRequest, "h1", new HelloRequestPayload("rollback-secret", Environment.ProcessId)),
            Token);
        var helloReply = await server.ReceiveAsync(Token);
        Assert.NotNull(helloReply);
        Assert.True(PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(helloReply!).Accepted);

        // 1. StartPluginResponse exceeds 4096-byte cap -> SendAsync throws InvalidDataException, worker rolls back runtime & sends failure response.
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.StartPluginRequest,
                "s-oversized",
                new StartPluginRequestPayload("e2e.oop.oversized", oversizedDir, oversizedDigest, "1.0.0", PluginHostInfo.CurrentApiVersion, "en", [PluginCapabilities.EditorCommands])),
            Token);

        var oversizedReply = await server.ReceiveAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.NotNull(oversizedReply);
        Assert.Equal(PluginIpcMessageKind.StartPluginResponse, oversizedReply!.Kind);
        var oversizedResp = PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(oversizedReply);
        Assert.False(oversizedResp.Succeeded);
        Assert.Contains("exceeds", oversizedResp.Diagnostic, StringComparison.OrdinalIgnoreCase);

        Assert.Single(await File.ReadAllLinesAsync(stopLogFile, Token));
        Assert.Single(await File.ReadAllLinesAsync(disposeLogFile, Token));

        // 2. Sending StopPluginRequest must NOT double-clean the rolled-back runtime.
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.StopPluginRequest, "stop-1", new StopPluginRequestPayload("e2e.oop.oversized")),
            Token);
        var stopReply = await server.ReceiveAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.NotNull(stopReply);
        Assert.True(PluginIpcProtocol.DeserializePayload<StopPluginResponsePayload>(stopReply!).Succeeded);
        Assert.Single(await File.ReadAllLinesAsync(stopLogFile, Token));
        Assert.Single(await File.ReadAllLinesAsync(disposeLogFile, Token));

        // 3. Subsequent valid StartPluginRequest on the same worker must succeed (proving _activeRuntime & _commands were rolled back).
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.StartPluginRequest,
                "s-small",
                new StartPluginRequestPayload("e2e.oop.small", smallDir, smallDigest, "1.0.0", PluginHostInfo.CurrentApiVersion, "en", [PluginCapabilities.EditorCommands])),
            Token);
        var smallReply = await server.ReceiveAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.NotNull(smallReply);
        var smallResp = PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(smallReply!);
        Assert.True(smallResp.Succeeded, smallResp.Diagnostic);

        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.ExecuteCommandRequest,
                "c-small",
                new ExecuteCommandRequestPayload("ok", "en", WorkspaceSelectionDto.FromSummary(WorkspaceSelectionSummary.Empty))),
            Token);
        var cmdReply = await server.ReceiveAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.NotNull(cmdReply);
        var cmdResp = PluginIpcProtocol.DeserializePayload<ExecuteCommandResponsePayload>(cmdReply!);
        Assert.True(cmdResp.Succeeded, cmdResp.ErrorMessage);
        Assert.Equal("small-ok", cmdResp.Message);

        // 4. Clean shutdown still leaves the failed plugin cleaned up exactly once.
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ShutdownRequest, "q1", new ShutdownRequestPayload("done")),
            Token);
        _ = await server.ReceiveAsync(Token);
        Assert.Equal(IsolatedPluginWorkerHost.ExitCodeSuccess, await workerTask.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Single(await File.ReadAllLinesAsync(stopLogFile, Token));
        Assert.Single(await File.ReadAllLinesAsync(disposeLogFile, Token));
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!File.Exists(path) && DateTime.UtcNow < deadline)
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        Assert.True(File.Exists(path), $"Expected marker file '{path}' to appear within {timeout.TotalMilliseconds:F0} ms.");
    }

    private static ProcessStartInfo CreateWorkerPsi(IsolatedPluginWorkerLaunchSpec launch, string pipeName, string? envToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = launch.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = launch.WorkingDirectory ?? Environment.CurrentDirectory
        };
        foreach (string arg in launch.BaseArguments)
            psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add(PluginIpcProtocol.WorkerSwitch);
        psi.ArgumentList.Add(PluginIpcProtocol.PipeNameArg);
        psi.ArgumentList.Add(pipeName);

        if (envToken is null)
            psi.Environment.Remove(PluginIpcProtocol.AuthTokenEnvVar);
        else
            psi.Environment[PluginIpcProtocol.AuthTokenEnvVar] = envToken;

        return psi;
    }

    private static string FormatLiteral(string path) =>
        "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static async Task AssertProcessExitedAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            Assert.True(proc.HasExited, $"Expected worker process {pid} to exit within {timeout.TotalMilliseconds:F0} ms.");
        }
        catch (ArgumentException)
        {
        }
    }
}
