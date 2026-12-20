// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Pipes;
using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Plugins.Isolation;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F18")]
public sealed class EditorPluginExecutionTests
{
    private const string Id = "example.execution";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static EditorPluginService Open(E2ETempScope scope) =>
        EditorPluginService.CreateForDataDirectory(scope.Root, new Version(1, 0, 0), "en");

    private static Task StageAsync(E2ETempScope scope, params string[] capabilities) =>
        PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            scope.Subdir(Path.Combine("packages", Id)),
            new PluginManifestSpec
            {
                Id = Id, Name = "Execution", EntryAssembly = "Probe.dll", EntryType = "Probe",
                Capabilities = capabilities
            },
            """
            using System;
            using System.IO;
            using System.IO.Pipes;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            public sealed class Probe : IMdaPlugin, IPluginCommand
            {
                public LocalizedText Title => LocalizedText.From("Probe");
                public LocalizedText? Description => null;
                public async ValueTask StartAsync(IPluginContext context, CancellationToken token)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "probe", this);
                    if (context.PluginId.StartsWith("example.wait.", StringComparison.Ordinal))
                    {
                        using var gate = new NamedPipeClientStream(".", context.PluginId,
                            PipeDirection.InOut, PipeOptions.Asynchronous);
                        await gate.ConnectAsync(token);
                        await gate.WriteAsync(BitConverter.GetBytes(Environment.ProcessId), token);
                        await gate.ReadExactlyAsync(new byte[1], token);
                    }
                }

                public ValueTask StopAsync(CancellationToken token) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken token)
                {
                    var args = context.TargetMetadata!;
                    if (args.TryGetValue("exitWorker", out var pid) && pid == Environment.ProcessId.ToString())
                        Environment.Exit(37);
                    var marker = args["marker"];
                    var value = File.ReadAllText(marker);
                    File.WriteAllText(marker, value + ":read");
                    return ValueTask.FromResult(new PluginCommandResult(Environment.ProcessId.ToString()));
                }
            }
            """, cancellationToken: Token);

    private static string StageConsumer(E2ETempScope scope, string consumer = "example.consumer", string? dependency = Id)
    {
        string dir = scope.Subdir(Path.Combine("packages", consumer));
        File.Copy(Path.Combine(scope.Root, "packages", Id, "Probe.dll"), Path.Combine(dir, "Probe.dll"));
        PluginPackageBuilder.WriteManifest(dir, new PluginManifestSpec
        {
            Id = consumer, Name = "Consumer", EntryAssembly = "Probe.dll", EntryType = "Probe",
            Capabilities = [PluginCapabilities.EditorCommands],
            Dependencies = dependency is null ? [] : [new PluginManifestDependencySpec(dependency, "1.0.0")]
        });
        return consumer;
    }

    private static async Task<int> ExecuteAsync(EditorPluginService host, E2ETempScope scope, string pluginId = Id)
    {
        string marker = scope.FilePath("outside-package.txt");
        string original = Guid.NewGuid().ToString("N");
        File.WriteAllText(marker, original);
        var result = await host.RunCommandAsync(pluginId, "probe",
            new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null,
                new Dictionary<string, string> { ["marker"] = marker }), Token);
        Assert.Equal(original + ":read", File.ReadAllText(marker));
        return int.Parse(result.Message!);
    }

    [Fact(Timeout = 60_000)]
    public async Task CommandDefaultsToWorkerWithRealAccessToHostTemporaryFile()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands);
        await using var host = Open(scope);
        await host.InitializeAsync(Token);
        var result = await host.EnablePluginAsync(Id, Token);
        Assert.True(result.Succeeded, result.Diagnostic);
        int pid = await ExecuteAsync(host, scope);
        Assert.NotEqual(Environment.ProcessId, pid);
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        if (OperatingSystem.IsWindows())
            Assert.Equal("Mda.App", process.ProcessName);
        Assert.True((await host.DisablePluginAsync(Id, Token)).Succeeded);
        await process.WaitForExitAsync(Token);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id);
    }

    [Fact(Timeout = 60_000)]
    public async Task UnsupportedWorkerCapabilityDoesNotSilentlyRunInHost()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings);
        await using var host = Open(scope);
        await host.InitializeAsync(Token);
        Assert.False((await host.EnablePluginAsync(Id, Token)).Succeeded);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id);
    }

    [Fact(Timeout = 60_000)]
    public async Task InProcessExecutionRequiresApprovalBoundToTheSelectedPackage()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings);
        string prefs = scope.FilePath("grants.json");
        // A real pre-worker host writes an ordinary enablement for exactly these bytes.
        await using (var old = new EditorPluginService(scope.Subdir("packages"), prefs,
            new(new Version(1, 0, 0), PluginHostInfo.CurrentApiVersion, "en")))
        {
            await old.InitializeAsync(Token);
            Assert.True((await old.EnablePluginAsync(Id, Token)).Succeeded);
        }

        byte[] original = File.ReadAllBytes(prefs);
        await using (var host = Open(scope))
        {
            await host.InitializeAsync(Token);
            var item = Assert.Single(host.Manager.Plugins, p => p.Id == Id);
            Assert.Equal(PluginState.Disabled, item.State);
            int confirmations = 0;
            var denied = await host.EnableFromWindowAsync(item, p =>
            {
                Assert.Equal(Id, p.Id);
                confirmations++;
                return Task.FromResult(false);
            }, Token);
            Assert.False(denied.Succeeded);
            Assert.Equal(1, confirmations);
            Assert.DoesNotContain(host.Commands, c => c.PluginId == Id);
            Assert.Equal(original, File.ReadAllBytes(prefs));

            var accepted = await host.EnableFromWindowAsync(item, _ => Task.FromResult(true), Token);
            Assert.True(accepted.Succeeded, accepted.Diagnostic);
            Assert.Equal(Environment.ProcessId, await ExecuteAsync(host, scope));
        }

        await using (var reopened = Open(scope))
        {
            await reopened.InitializeAsync(Token);
            Assert.Equal(Environment.ProcessId, await ExecuteAsync(reopened, scope));
            Assert.True((await reopened.DisablePluginAsync(Id, Token)).Succeeded);
        }

        await using var disabled = Open(scope);
        await disabled.InitializeAsync(Token);
        Assert.DoesNotContain(disabled.Commands, c => c.PluginId == Id);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConfirmationCannotTransferToReplacedPackageWhileDialogWasOpen()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings);
        await using var host = Open(scope);
        await host.InitializeAsync(Token);
        var selected = Assert.Single(host.Manager.Plugins, p => p.Id == Id);
        var result = await host.EnableFromWindowAsync(selected, async _ =>
        {
            string manifest = Path.Combine(selected.Directory, "mda-plugin.json");
            File.AppendAllText(manifest, " ");
            Assert.True((await host.RefreshAsync(Token)).Succeeded);
            return true;
        }, Token);

        Assert.False(result.Succeeded);
        Assert.NotEqual(selected.Package!.Digest, Assert.Single(host.Manager.Plugins, p => p.Id == Id).Package!.Digest);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id);
        Assert.False(File.Exists(scope.FilePath("grants.json")));
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkerLaunchFailureDoesNotFallBackToLocalExecution()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands);
        await using var host = new EditorPluginService(scope.Subdir("packages"), scope.FilePath("grants.json"),
            new(new Version(1, 0, 0), PluginHostInfo.CurrentApiVersion, "en"),
            defaultWorker: IsolatedPluginWorkerLaunchSpec.FromExecutable(scope.FilePath("missing-worker.exe")));
        await host.InitializeAsync(Token);
        Assert.False((await host.EnablePluginAsync(Id, Token)).Succeeded);
        Assert.Equal(PluginState.Failed, Assert.Single(host.Manager.Plugins).State);
        Assert.Empty(host.Commands);
        Assert.False(File.Exists(scope.FilePath("grants.json")));
    }

    [Fact(Timeout = 60_000)]
    public async Task CommandConsumerCannotImplyInProcessConsentForItsDependency()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings);
        string consumer = StageConsumer(scope);
        await using var host = Open(scope);
        await host.InitializeAsync(Token);
        var blocked = await host.EnablePluginAsync(consumer, Token);
        Assert.False(blocked.Succeeded);
        Assert.Contains(Id, blocked.Diagnostic);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id || c.PluginId == consumer);
        Assert.False(File.Exists(scope.FilePath("grants.json")));
        var dependency = Assert.Single(host.Manager.Plugins, p => p.Id == Id);
        Assert.True((await host.EnableFromWindowAsync(dependency, _ => Task.FromResult(true), Token)).Succeeded);
        Assert.True((await host.EnablePluginAsync(consumer, Token)).Succeeded);
        Assert.Equal(Environment.ProcessId, await ExecuteAsync(host, scope));
        Assert.NotEqual(Environment.ProcessId, await ExecuteAsync(host, scope, consumer));
        Assert.False((await host.DisablePluginAsync(Id, Token)).Succeeded);
        Assert.True((await host.DisablePluginAsync(consumer, Token)).Succeeded);
        Assert.True((await host.DisablePluginAsync(Id, Token)).Succeeded);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkerExitWithdrawsCommandAndAllowsFreshActivation()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands);
        string consumer = StageConsumer(scope);
        await using var host = Open(scope);
        await host.InitializeAsync(Token);
        Assert.True((await host.EnablePluginAsync(consumer, Token)).Succeeded);
        int worker = await ExecuteAsync(host, scope);
        Assert.NotEqual(Environment.ProcessId, worker);
        int dependent = await ExecuteAsync(host, scope, consumer);
        Assert.NotEqual(Environment.ProcessId, dependent);
        Assert.NotEqual(worker, dependent);
        using var providerProcess = System.Diagnostics.Process.GetProcessById(worker);
        using var dependentProcess = System.Diagnostics.Process.GetProcessById(dependent);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PluginsChanged += (_, _) =>
        {
            if (host.Manager.Plugins.Any(p => p.Id == Id && p.State == PluginState.Failed))
                failed.TrySetResult();
        };

        var fault = await Assert.ThrowsAsync<IsolatedPluginFaultException>(() =>
            host.RunCommandAsync(Id, "probe", new PluginCommandContext("en", WorkspaceSelectionSummary.Empty,
                null, new Dictionary<string, string> { ["exitWorker"] = worker.ToString() }), Token));
        Assert.Equal(worker, fault.WorkerProcessId);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await providerProcess.WaitForExitAsync(Token);
        await dependentProcess.WaitForExitAsync(Token);
        Assert.Equal(PluginState.Disabled, Assert.Single(host.Manager.Plugins, p => p.Id == consumer).State);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == consumer);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id);
        Assert.True((await host.EnablePluginAsync(Id, Token)).Succeeded);
        int replacement = await ExecuteAsync(host, scope);
        Assert.NotEqual(Environment.ProcessId, replacement);
        Assert.NotEqual(worker, replacement);
        Assert.True((await host.DisablePluginAsync(Id, Token)).Succeeded);
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id);
    }

    [Fact(Timeout = 60_000)]
    public async Task DependencyExitDuringActivationRollsBackConsumerWithoutSavingApproval()
    {
        using var scope = new E2ETempScope();
        await StageAsync(scope, PluginCapabilities.EditorCommands);
        string consumer = StageConsumer(scope, $"example.wait.{Guid.NewGuid():N}");
        string peer = StageConsumer(scope, "example.peer", dependency: null);
        await using var host = Open(scope);
        await host.InitializeAsync(Token);
        Assert.True((await host.EnablePluginAsync(peer, Token)).Succeeded);
        int peerPid = await ExecuteAsync(host, scope, peer);
        Assert.True((await host.EnablePluginAsync(Id, Token)).Succeeded);
        string preferences = scope.FilePath("grants.json");
        byte[] before = File.ReadAllBytes(preferences);
        int pid = await ExecuteAsync(host, scope);
        Assert.NotEqual(Environment.ProcessId, pid);
        using var provider = System.Diagnostics.Process.GetProcessById(pid);
        var command = Assert.Single(host.Commands, c => c.PluginId == Id).Value;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PluginsChanged += (_, _) =>
        {
            if (host.Manager.Plugins.Any(p => p.Id == Id && p.State == PluginState.Failed))
                failed.TrySetResult();
        };

        // Hold the consumer in StartAsync until the provider has actually exited.
        using var gate = new NamedPipeServerStream(consumer, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var activation = host.EnablePluginAsync(consumer, Token);
        await gate.WaitForConnectionAsync(Token);
        byte[] bytes = new byte[sizeof(int)];
        await gate.ReadExactlyAsync(bytes, Token);
        using var pending = System.Diagnostics.Process.GetProcessById(BitConverter.ToInt32(bytes));
        await Assert.ThrowsAsync<IsolatedPluginFaultException>(() =>
            command.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null,
                new Dictionary<string, string> { ["exitWorker"] = pid.ToString() }), Token).AsTask());
        await provider.WaitForExitAsync(Token);
        Assert.False(activation.IsCompleted);
        Assert.False(pending.HasExited);
        gate.WriteByte(1);
        var result = await activation;
        Assert.False(result.Succeeded);
        Assert.Contains(Id, result.Diagnostic);
        await failed.Task.WaitAsync(Token);
        await pending.WaitForExitAsync(Token);
        Assert.Equal(before, File.ReadAllBytes(preferences));
        Assert.DoesNotContain(host.Commands, c => c.PluginId == Id || c.PluginId == consumer);
        Assert.Equal(peerPid, await ExecuteAsync(host, scope, peer));

        gate.Disconnect();
        var retry = host.EnablePluginAsync(consumer, Token);
        await gate.WaitForConnectionAsync(Token);
        await gate.ReadExactlyAsync(bytes, Token);
        gate.WriteByte(1);
        Assert.True((await retry).Succeeded);
        Assert.Equal(BitConverter.ToInt32(bytes), await ExecuteAsync(host, scope, consumer));
        Assert.NotEqual(pid, await ExecuteAsync(host, scope));
    }
}
