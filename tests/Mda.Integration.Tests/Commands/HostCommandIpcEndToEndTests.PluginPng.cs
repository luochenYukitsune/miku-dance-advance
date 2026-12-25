// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.Integration.Tests.Commands;

// Loaded through the API 3 manifest in a separate load context. No MDA type crosses this boundary.
public sealed class SingleFramePlugin : IMdaPlugin, IPluginCommand
{
    private readonly Guid request = Guid.NewGuid();
    private IPluginPngExportService? service;
    public LocalizedText Title => LocalizedText.From("PNG");
    public LocalizedText? Description => null;

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.Services.TryGetService(out service);
        context.RegisterExtension(PluginCapabilities.EditorCommands, "frame", this);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken token) =>
        new(service is null ? "Unavailable" : (await service.RequestAsync(request, 0, token)).ToString());

    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed partial class HostCommandIpcEndToEndTests
{
    private const string PngPluginId = "test.png.frame";

    private async Task<string> EnableFramePlugin(EditorPluginService plugins, EditorProjectWorkspace workspace,
        bool declare = true)
    {
        workspace.AttachPluginService(plugins);
        string directory = Directory.CreateDirectory(Path.Combine(plugins.InstallationDirectory, PngPluginId)).FullName;
        string assembly = typeof(SingleFramePlugin).Assembly.Location;
        File.Copy(assembly, Path.Combine(directory, Path.GetFileName(assembly)));
        File.WriteAllText(Path.Combine(directory, "mda-plugin.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, apiVersion = 3, id = PngPluginId, name = "Single frame", version = "1.0.0",
            minimumHostVersion = "0.1.0", dependencies = Array.Empty<object>(),
            entryAssembly = Path.GetFileName(assembly), entryType = typeof(SingleFramePlugin).FullName,
            capabilities = declare ? new[] { "editor.commands", "export.request_png" }
                : new[] { "editor.commands", "workspace.read", "io.exporters", "export.frame_processors", "export.sinks" }
        }));
        await plugins.InitializeAsync(Ct);
        var item = Assert.Single(plugins.Manager.Plugins, p => p.Id == PngPluginId);
        int prompts = 0;
        var enabled = await plugins.EnableFromWindowAsync(item, _ => Task.FromResult(++prompts == 1), Ct);
        Assert.True(enabled.Succeeded, enabled.Diagnostic);
        Assert.Equal(1, prompts);
        return item.Package!.Digest;
    }

    [Fact]
    public async Task PluginPng_CommandSharesExportReceiptAndOnlyWritesWithExplicitApproval()
    {
        var engine = new CpuFrames();
        using var workspace = CreateExportWorkspace(engine);
        await using var plugins = EditorPluginService.CreateForDataDirectory(_tempDir, new Version(1, 0), "en");
        string digest = await EnableFramePlugin(plugins, workspace);
        async Task<string?> Send() => (await plugins.RunCommandAsync(PngPluginId, "frame", Ct)).Message;
        Assert.Equal("Denied", await Send());
        string path = Path.Combine(_tempDir, "image.png");
        byte[] original = [1, 2, 3];
        File.WriteAllBytes(path, original);
        var prompts = new List<PluginPngRequest>();
        PluginPngApproval? approval = null;
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(workspace, listener, new()
        {
            ApprovePluginPngAsync = (request, _) =>
            {
                prompts.Add(request);
                return ValueTask.FromResult(approval);
            }
        });
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(host.PrimarySessionToken, Ct);
        var before = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        Assert.Equal("Denied", await Send());
        approval = new(path, 4, 3);
        Assert.Equal("Failed", await Send());
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(0, engine.Captures);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.partial"));
        Assert.Equal(0, host.Coordinator.EventStream.LatestSequence);
        approval = approval with { AllowOverwrite = true };
        Assert.Equal("Published", await Send());
        int count = engine.Captures;
        Assert.Equal(1, count);
        var png = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal("Replayed", await Send());
        Assert.Equal(count, engine.Captures);
        Assert.Equal(png, File.ReadAllBytes(path));
        Assert.Equal(4, prompts.Count);
        Assert.All(prompts, request =>
        {
            Assert.Equal(PngPluginId, request.PluginId);
            Assert.Equal(digest, request.PackageDigest);
            Assert.NotEqual(Guid.Empty, request.RequestId);
            Assert.Equal(prompts[0], request);
            Assert.Equal(new ProjectRevision(hello.DocumentId, 0), request.Project);
        });
        var ev = Assert.Single((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);
        Assert.Equal(("export.run", prompts[0].Project), (ev.CommandName, ev.Revision));
        Assert.Equal(before, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
    }

    [Theory]
    [InlineData("undeclared")]
    [InlineData("switch")]
    [InlineData("edit")]
    [InlineData("disable")]
    [InlineData("cancel")]
    [InlineData("race")]
    public async Task PluginPng_LateOrMissingAuthorityCannotReplaceFiles(string reason)
    {
        var frames = new CpuFrames();
        using var workspace = CreateExportWorkspace(frames);
        await using var plugins = EditorPluginService.CreateForDataDirectory(_tempDir, new Version(1, 0), "en");
        await EnableFramePlugin(plugins, workspace, reason != "undeclared");
        string path = Path.Combine(_tempDir, "late.png");
        var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(workspace, listener, new()
        {
            ApprovePluginPngAsync = async (_, _) =>
            {
                prompt.TrySetResult();
                await release.Task.WaitAsync(Ct);
                return new(path, 4, 3);
            }
        });
        await host.StartAsync(Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = plugins.RunCommandAsync(PngPluginId, "frame", cancellation.Token);
        if (reason == "undeclared")
        {
            Assert.Equal("Unavailable", (await pending.WaitAsync(TimeSpan.FromSeconds(15), Ct)).Message);
            Assert.False(prompt.Task.IsCompleted);
        }
        else
        {
            try
            {
                await prompt.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
                switch (reason)
                {
                    case "switch": workspace.New(); break;
                    case "edit": Assert.True(workspace.Undo()); break;
                    case "disable": await plugins.DisablePluginAsync(PngPluginId, Ct); break;
                    case "cancel": cancellation.Cancel(); break;
                    case "race": frames.BeforeCapture = _ => File.WriteAllBytes(path, [9]); break;
                }
            }
            finally { release.TrySetResult(); }
            if (reason is "disable" or "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            else
                Assert.Equal(reason is "switch" or "edit" ? "Denied" : "Failed", (await pending).Message);
        }
        if (reason == "race") Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(path));
        else Assert.False(File.Exists(path));
        Assert.Equal(reason == "race" ? 1 : 0, frames.Captures);
        var changes = host.Coordinator.EventStream.ReadSince(0).Events;
        if (reason is "switch" or "edit")
            Assert.Equal(reason == "switch" ? "scene.documentChanged" : "scene.undo", Assert.Single(changes).CommandName);
        else
            Assert.Empty(changes);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.partial"));
    }
}
