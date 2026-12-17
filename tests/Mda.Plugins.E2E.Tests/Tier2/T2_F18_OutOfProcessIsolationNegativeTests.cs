// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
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
        IsolatedPluginWorkerLaunchSpec.ForAppDirectory(RepoGateRunner.ResolveAppOutputDirectory());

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
    public async Task T2_F18_03_CommandTimeoutKillsWorkerProcessTreeAndWithdrawsProxies()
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

        await Assert.ThrowsAsync<TimeoutException>(() =>
            proxy.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token).AsTask());

        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(PluginState.Failed, Assert.Single(supervisor.Plugins).State);
        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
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
        // 1. Contracts 3.0.0.0 ABI remains unchanged.
        Assert.Equal(new Version(3, 0, 0, 0), typeof(IMdaPlugin).Assembly.GetName().Version);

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
