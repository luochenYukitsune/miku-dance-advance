// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Plugins.Isolation;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F18")]
public sealed class T1_F18_OutOfProcessIsolationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IsolatedPluginWorkerLaunchSpec ResolveWorkerLaunchSpec() =>
        IsolatedPluginWorkerLaunchSpec.ForAppDirectory(RepoGateRunner.ResolveAppOutputDirectory(), "Mda.App");

    private static PluginHostInfo CreateHostInfo() =>
        new(new Version(1, 0, 0), PluginHostInfo.CurrentApiVersion, "zh-CN");

    [Fact(Timeout = 60_000)]
    public async Task T1_F18_01_ZeroExecutionDiscoveryAndRealWorkerCommandAndLogRoundTrip()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.probe");
        string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopProbe;

            public sealed class ProbePlugin : IMdaPlugin
            {
                private readonly string _dir;

                public ProbePlugin()
                {
                    _dir = Path.GetDirectoryName(typeof(ProbePlugin).Assembly.Location)!;
                    File.WriteAllText(_dir + ".constructed.txt", Environment.ProcessId.ToString());
                }

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.Log.Write(PluginLogLevel.Info, $"oop-start:{context.PluginId}:pid={Environment.ProcessId}");
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "echo", new EchoCommand(context.Log));
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    File.WriteAllText(_dir + ".stopped.txt", Environment.ProcessId.ToString());
                    return ValueTask.CompletedTask;
                }

                public ValueTask DisposeAsync()
                {
                    File.WriteAllText(_dir + ".disposed.txt", Environment.ProcessId.ToString());
                    return ValueTask.CompletedTask;
                }

                private sealed class EchoCommand(IPluginLog log) : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Echo", zhCn: "回显命令", en: "Echo Command");
                    public LocalizedText? Description { get; } = LocalizedText.From("Echoes worker PID and metadata");

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        string tag = context.TargetMetadata is not null && context.TargetMetadata.TryGetValue("tag", out var v) ? v : "none";
                        log.Write(PluginLogLevel.Warning, $"oop-cmd-log:{tag}");
                        return ValueTask.FromResult(new PluginCommandResult(
                            $"pid={Environment.ProcessId}|lang={context.Language}|frame={context.Selection.CurrentFrame}|tag={tag}"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.probe",
                Name = "OOP Probe",
                EntryAssembly = "E2eOopProbe.dll",
                EntryType = "E2eOopProbe.ProbePlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        var logs = new ConcurrentQueue<PluginLogEntry>();
        int pluginsChangedCount = 0;

        await using var supervisor = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault,
            logSink: logs.Enqueue);
        supervisor.PluginsChanged += (_, _) => Interlocked.Increment(ref pluginsChangedCount);

        // 1. Zero-execution discovery: manifest read & hashed without spawning worker or running constructor.
        var refresh = await supervisor.RefreshAsync([pluginsRoot], Token);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);
        var discovered = Assert.Single(supervisor.Plugins);
        Assert.Equal("e2e.oop.probe", discovered.Id);
        Assert.Equal(PluginState.Disabled, discovered.State);
        Assert.False(File.Exists(pluginDir + ".constructed.txt"));
        Assert.Null(supervisor.GetWorkerProcessId("e2e.oop.probe"));
        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));

        // 2. Enable spawns a real separate worker process and registers command proxies.
        var enable = await supervisor.EnableAsync("e2e.oop.probe", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        int workerPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.probe"));
        Assert.NotEqual(Environment.ProcessId, workerPid);
        Assert.Equal(PluginState.Active, Assert.Single(supervisor.Plugins).State);
        Assert.Equal(workerPid.ToString(), File.ReadAllText(pluginDir + ".constructed.txt"));

        var ext = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal("e2e.oop.probe", ext.PluginId);
        Assert.Equal("echo", ext.RegistrationId);
        Assert.Equal("回显命令", ext.Value.Title.Resolve("zh-CN"));

        // 3. Execute command across NamedPipe IPC and confirm log forwarding.
        var selection = WorkspaceSelectionSummary.Empty with { CurrentFrame = 77 };
        var cmdResult = await ext.Value.ExecuteAsync(
            new PluginCommandContext("zh-CN", selection, null, new Dictionary<string, string> { ["tag"] = "alpha" }),
            Token);
        Assert.Equal($"pid={workerPid}|lang=zh-CN|frame=77|tag=alpha", cmdResult.Message);

        var capturedLogs = logs.ToArray();
        Assert.Contains(capturedLogs, l => l.PluginId == "e2e.oop.probe" && l.Level == PluginLogLevel.Info && l.Message.Contains($"pid={workerPid}", StringComparison.Ordinal));
        Assert.Contains(capturedLogs, l => l.PluginId == "e2e.oop.probe" && l.Level == PluginLogLevel.Warning && l.Message == "oop-cmd-log:alpha");

        // 4. Disable stops worker cleanly, withdraws proxies, and terminates OS process.
        var disable = await supervisor.DisableAsync("e2e.oop.probe", Token);
        Assert.True(disable.Succeeded, disable.Diagnostic);
        Assert.Equal(PluginState.Disabled, Assert.Single(supervisor.Plugins).State);
        Assert.Null(supervisor.GetWorkerProcessId("e2e.oop.probe"));
        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(workerPid.ToString(), File.ReadAllText(pluginDir + ".stopped.txt"));
        Assert.Equal(workerPid.ToString(), File.ReadAllText(pluginDir + ".disposed.txt"));
        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref pluginsChangedCount) >= 3);
    }

    [Fact(Timeout = 60_000)]
    public async Task T1_F18_02_HonestSecurityBoundaryProbeConfirmsSameUserIdentityAndHostFileAccess()
    {
        using var scope = new E2ETempScope();
        string outsideProbeFile = scope.FilePath("outside-host-data/user-probe.txt");
        string expectedNonce = $"boundary-probe-{Guid.NewGuid():N}";
        await File.WriteAllTextAsync(outsideProbeFile, expectedNonce, new UTF8Encoding(false), Token);

        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.boundary");
        string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopBoundary;

            public sealed class BoundaryProbePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "boundary", new BoundaryCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class BoundaryCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Boundary Probe");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        string path = context.TargetMetadata!["probePath"];
                        string content = File.ReadAllText(path);
                        return ValueTask.FromResult(new PluginCommandResult(
                            $"pid={Environment.ProcessId}|user={Environment.UserName}|content={content}"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.boundary",
                Name = "OOP Boundary Probe",
                EntryAssembly = "E2eOopBoundary.dll",
                EntryType = "E2eOopBoundary.BoundaryProbePlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var supervisor = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault);

        // Policy metadata must explicitly declare this is NOT an OS security boundary.
        Assert.True(supervisor.SecurityBoundary.ProvidesProcessFaultIsolation);
        Assert.False(supervisor.SecurityBoundary.ProvidesOsSecurityBoundary);
        Assert.True(supervisor.SecurityBoundary.SharesHostUserIdentity);
        Assert.False(supervisor.SecurityBoundary.EnforcesFilesystemRestriction);
        Assert.False(supervisor.SecurityBoundary.EnforcesNetworkRestriction);

        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        var enable = await supervisor.EnableAsync("e2e.oop.boundary", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);

        int workerPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.boundary"));
        Assert.NotEqual(Environment.ProcessId, workerPid);

        var cmd = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var result = await cmd.ExecuteAsync(
            new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, new Dictionary<string, string> { ["probePath"] = outsideProbeFile }),
            Token);

        // Honest runtime probe: worker is a distinct process, shares host OS user identity, and can read host-user files outside its plugin folder.
        Assert.Equal($"pid={workerPid}|user={Environment.UserName}|content={expectedNonce}", result.Message);

        Assert.True((await supervisor.DisableAsync("e2e.oop.boundary", Token)).Succeeded);
        await AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T1_F18_03_CrashRecoverySpawnsNewWorkerPidAndRestoresCommands()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.recover");
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopRecover;

            public sealed class RecoverablePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "op", new OpCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class OpCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Op");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        string mode = context.TargetMetadata is not null && context.TargetMetadata.TryGetValue("mode", out var m) ? m : "ping";
                        if (mode == "crash")
                            Environment.FailFast("e2e-recovery-crash");
                        return ValueTask.FromResult(new PluginCommandResult($"alive-pid={Environment.ProcessId}"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.recover",
                Name = "OOP Recoverable",
                EntryAssembly = "E2eOopRecover.dll",
                EntryType = "E2eOopRecover.RecoverablePlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var supervisor = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault);

        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await supervisor.EnableAsync("e2e.oop.recover", Token)).Succeeded);

        int pid1 = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.recover"));
        var proxy1 = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        Assert.Equal($"alive-pid={pid1}", (await proxy1.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token)).Message);

        // Crash worker #1; host survives and proxies are immediately withdrawn before caller resumes.
        await Assert.ThrowsAsync<IsolatedPluginFaultException>(() =>
            proxy1.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null, new Dictionary<string, string> { ["mode"] = "crash" }), Token).AsTask());

        Assert.Empty(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal(PluginState.Failed, Assert.Single(supervisor.Plugins).State);
        Assert.Null(supervisor.GetWorkerProcessId("e2e.oop.recover"));
        await AssertProcessExitedAsync(pid1, TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            proxy1.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token).AsTask());

        // Recover by restarting / re-enabling -> fresh worker process with a new PID.
        var restart = await supervisor.RestartAsync("e2e.oop.recover", Token);
        Assert.True(restart.Succeeded, restart.Diagnostic);

        int pid2 = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.recover"));
        Assert.NotEqual(pid1, pid2);
        Assert.NotEqual(Environment.ProcessId, pid2);
        Assert.Equal(PluginState.Active, Assert.Single(supervisor.Plugins).State);

        var proxy2 = Assert.Single(supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        Assert.Equal($"alive-pid={pid2}", (await proxy2.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token)).Message);

        Assert.True((await supervisor.DisableAsync("e2e.oop.recover", Token)).Succeeded);
        await AssertProcessExitedAsync(pid2, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T1_F18_04_PackageDigestMismatchIsRejectedByWorkerBeforeLoad()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.tamper");
        string source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopTamper;

            public sealed class TamperPlugin : IMdaPlugin
            {
                public TamperPlugin()
                {
                    string dir = Path.GetDirectoryName(typeof(TamperPlugin).Assembly.Location)!;
                    File.WriteAllText(dir + ".constructed.txt", "ran");
                }

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.tamper",
                Name = "OOP Tamper",
                EntryAssembly = "E2eOopTamper.dll",
                EntryType = "E2eOopTamper.TamperPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        // Launch the real worker directly with a deliberately mismatched expected SHA-256 digest.
        string pipeName = PluginIpcChannel.CreateUniquePipeName("e2e-digest");
        string authToken = "digest-check-secret";
        string wrongDigest = new('0', 64);

        await using var server = PluginIpcChannel.CreateServer(pipeName);
        var launch = ResolveWorkerLaunchSpec();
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
        psi.Environment[PluginIpcProtocol.AuthTokenEnvVar] = authToken;
        psi.Environment[PluginIpcProtocol.ExpectedDigestEnvVar] = wrongDigest;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker.");
        try
        {
            await server.WaitForConnectionAsync(TimeSpan.FromSeconds(10), Token);
            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.HelloRequest, "h1", new HelloRequestPayload(authToken, Environment.ProcessId)),
                Token);
            var helloReply = await server.ReceiveAsync(Token);
            Assert.NotNull(helloReply);
            Assert.True(PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(helloReply!).Accepted);

            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.StartPluginRequest,
                    "s1",
                    new StartPluginRequestPayload("e2e.oop.tamper", pluginDir, wrongDigest, "1.0.0", 3, "en", [PluginCapabilities.EditorCommands])),
                Token);

            var startReply = await server.ReceiveAsync(Token);
            Assert.NotNull(startReply);
            var startPayload = PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(startReply!);
            Assert.False(startPayload.Succeeded);
            Assert.Contains("SHA-256", startPayload.Diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(pluginDir + ".constructed.txt"));

            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ShutdownRequest, "q1", new ShutdownRequestPayload("done")),
                Token);
            _ = await server.ReceiveAsync(Token);
            await proc.WaitForExitAsync(Token);
            Assert.Equal(0, proc.ExitCode);
        }
        finally
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task T1_F18_05_RestartFailsWhenPluginIsRequiredByActiveDependentAndSucceedsAfterDependentDisabled()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string baseDir = Path.Combine(pluginsRoot, "e2e.oop.base");
        string childDir = Path.Combine(pluginsRoot, "e2e.oop.child");

        string baseSource = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopBase;

            public sealed class BasePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "base-op", new BaseCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class BaseCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Base Op");
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new PluginCommandResult($"base-pid={Environment.ProcessId}"));
                }
            }
            """;

        string childSource = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopChild;

            public sealed class ChildPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "child-op", new ChildCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class ChildCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("Child Op");
                    public LocalizedText? Description => null;
                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new PluginCommandResult($"child-pid={Environment.ProcessId}"));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            baseDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.base",
                Name = "OOP Base",
                Version = "1.0.0",
                EntryAssembly = "E2eOopBase.dll",
                EntryType = "E2eOopBase.BasePlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            baseSource,
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            childDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.child",
                Name = "OOP Child",
                Version = "1.0.0",
                EntryAssembly = "E2eOopChild.dll",
                EntryType = "E2eOopChild.ChildPlugin",
                Dependencies = [new PluginManifestDependencySpec("e2e.oop.base", "1.0.0")],
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            childSource,
            cancellationToken: Token);

        await using var supervisor = new IsolatedPluginSupervisor(
            CreateHostInfo(),
            ResolveWorkerLaunchSpec(),
            PluginExecutionPolicy.OutOfProcessDefault);

        Assert.True((await supervisor.RefreshAsync([pluginsRoot], Token)).Succeeded);
        var enableChild = await supervisor.EnableAsync("e2e.oop.child", Token);
        Assert.True(enableChild.Succeeded, enableChild.Diagnostic);

        int basePid1 = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.base"));
        int childPid = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.child"));
        Assert.NotEqual(basePid1, childPid);

        // Restarting base while active dependent child is running must fail rather than silently returning Success.
        var blockedRestart = await supervisor.RestartAsync("e2e.oop.base", Token);
        Assert.False(blockedRestart.Succeeded);
        Assert.Contains("e2e.oop.child", blockedRestart.Diagnostic, StringComparison.Ordinal);
        Assert.Equal(basePid1, supervisor.GetWorkerProcessId("e2e.oop.base"));
        Assert.Equal(PluginState.Active, Assert.Single(supervisor.Plugins, p => p.Id == "e2e.oop.base").State);
        Assert.Equal(PluginState.Active, Assert.Single(supervisor.Plugins, p => p.Id == "e2e.oop.child").State);

        var baseCmd1 = Assert.Single(
            supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands),
            e => e.PluginId == "e2e.oop.base").Value;
        Assert.Equal($"base-pid={basePid1}", (await baseCmd1.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token)).Message);

        // After disabling the dependent, restarting base succeeds with a fresh worker PID.
        Assert.True((await supervisor.DisableAsync("e2e.oop.child", Token)).Succeeded);
        await AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(5));

        var unblockedRestart = await supervisor.RestartAsync("e2e.oop.base", Token);
        Assert.True(unblockedRestart.Succeeded, unblockedRestart.Diagnostic);
        int basePid2 = Assert.NotNull(supervisor.GetWorkerProcessId("e2e.oop.base"));
        Assert.NotEqual(basePid1, basePid2);
        await AssertProcessExitedAsync(basePid1, TimeSpan.FromSeconds(5));

        var baseCmd2 = Assert.Single(
            supervisor.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands),
            e => e.PluginId == "e2e.oop.base").Value;
        Assert.Equal($"base-pid={basePid2}", (await baseCmd2.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token)).Message);

        Assert.True((await supervisor.DisableAsync("e2e.oop.base", Token)).Succeeded);
        await AssertProcessExitedAsync(basePid2, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 60_000)]
    public async Task T1_F18_06_HostExitWithoutJobObjectTriggersWorkerSelfExitIncludingHungPlugin()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.oop.hostexit");
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2eOopHostExit;

            public sealed class HungStopPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "envcheck", new EnvCheckCommand());
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    // Simulate a hung plugin blocking graceful teardown when the host disappears.
                    Thread.Sleep(Timeout.Infinite);
                    return ValueTask.CompletedTask;
                }

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                private sealed class EnvCheckCommand : IPluginCommand
                {
                    public LocalizedText Title { get; } = LocalizedText.From("EnvCheck");
                    public LocalizedText? Description => null;

                    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        string? token = Environment.GetEnvironmentVariable("YUKIORI_PLUGIN_WORKER_TOKEN");
                        string? digest = Environment.GetEnvironmentVariable("YUKIORI_PLUGIN_EXPECTED_DIGEST");
                        return ValueTask.FromResult(new PluginCommandResult($"tokenCleared={token is null}|digestCleared={digest is null}"));
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.oop.hostexit",
                Name = "OOP HostExit",
                EntryAssembly = "E2eOopHostExit.dll",
                EntryType = "E2eOopHostExit.HungStopPlugin",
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

        // Launch a real worker WITHOUT any Windows Job Object and point HelloRequest.HostProcessId at a dummy host process.
        using var dummyHost = Process.Start(new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/c ping -n 30 127.0.0.1 >nul" : "-c \"sleep 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start dummy host process.");

        string pipeName = PluginIpcChannel.CreateUniquePipeName("e2e-host-exit");
        string authToken = "host-exit-secret-token";
        await using var server = PluginIpcChannel.CreateServer(pipeName);

        var launch = ResolveWorkerLaunchSpec();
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
        psi.Environment[PluginIpcProtocol.AuthTokenEnvVar] = authToken;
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
                    new StartPluginRequestPayload("e2e.oop.hostexit", pluginDir, expectedDigest, "1.0.0", PluginHostInfo.CurrentApiVersion, "en", [PluginCapabilities.EditorCommands])),
                Token);
            var startReply = await server.ReceiveAsync(Token);
            Assert.NotNull(startReply);
            var startPayload = PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(startReply!);
            Assert.True(startPayload.Succeeded, startPayload.Diagnostic);

            // Confirm auth token and expected digest env vars were cleared before plugin execution.
            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.ExecuteCommandRequest,
                    "c1",
                    new ExecuteCommandRequestPayload("envcheck", "en", WorkspaceSelectionDto.FromSummary(WorkspaceSelectionSummary.Empty))),
                Token);
            var cmdReply = await server.ReceiveAsync(Token);
            Assert.NotNull(cmdReply);
            var cmdPayload = PluginIpcProtocol.DeserializePayload<ExecuteCommandResponsePayload>(cmdReply!);
            Assert.True(cmdPayload.Succeeded, cmdPayload.ErrorMessage);
            Assert.Equal("tokenCleared=True|digestCleared=True", cmdPayload.Message);

            Assert.False(workerProc.HasExited);

            // Kill the dummy host while keeping the pipe open: worker must self-exit via hostPid monitor
            // and bounded forced-exit fallback despite StopAsync hanging indefinitely.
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
