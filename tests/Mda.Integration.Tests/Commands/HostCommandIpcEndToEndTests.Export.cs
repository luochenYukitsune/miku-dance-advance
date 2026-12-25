// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    // Only frame generation is synthetic. Exercise the editor's real detached export and PNG sinks.
    private sealed class CpuFrames : IEditorRenderEngine, IEditorRenderBinding, IViewRenderer
    {
        public string Id => "test.cpu-png";
        public IEditorProjectPersistence Persistence => new EditorModernProjectPersistence(this);
        public IEditorRenderEngine Engine => this;
        public IEditorRenderBinding EmptyBinding => this;
        public IEditorRenderBinding Bind(EditorProjectWorkspace workspace) => this;
        public ExportRequest PrepareExport(ExportRequest request) => request;
        public IEditorViewportRenderer CreatePreview(nint window, ViewRenderRequest request) =>
            throw new InvalidOperationException("A preview is not part of detached export.");
        public IViewRenderer CreateCapture(ViewRenderRequest request, Vector4 background) => this;
        public ViewRendererCapabilities Capabilities => new(Id, 4096, 4096, true, false);
        public int Captures { get; private set; }
        public Action<int>? BeforeCapture { get; set; }

        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Captures++;
            BeforeCapture?.Invoke(Captures);
            byte[] pixels = new byte[checked(frame.Width * frame.Height * 4)];
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return ValueTask.FromResult(new FrameBufferLease(frame.Width, frame.Height, frame.Width * 4, pixels));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private EditorProjectWorkspace CreateExportWorkspace(CpuFrames engine)
    {
        var workspace = new EditorProjectWorkspace(engine)
        {
            PackageCacheDirectory = Path.Combine(_tempDir, "cache"),
            PhysicsProviderFactory = () => new NoPhysicsProvider()
        };
        var id = AddNamedActor(workspace, "Actor");
        workspace.CommitMotion(id, new VmdMotion
        {
            ModelName = "Actor",
            BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 2 }]
        });
        return workspace;
    }

    private static async Task<string> RequestExportAsync(McpPeer peer, object payload, string key, ProjectRevision target)
    {
        var challenge = await peer.CallAsync("export.run", payload, Target(key, target), McpErrorCode.ConfirmationRequired);
        return challenge.GetProperty("data").GetProperty("challengeId").GetString()!;
    }

    private static object ApproveExport(McpPeer peer, string challengeId, string key, ProjectRevision target)
    {
        var approval = peer.Bridge.Confirmations.Approve(challengeId, "editor");
        Assert.True(approval.Succeeded);
        return Target(key, target, new { challengeId, token = approval.PlaintextToken });
    }

    [Fact]
    public async Task ExportHost_OverwriteRequiresCurrentApprovalAndReplaysAcrossIpc()
    {
        var frames = new CpuFrames();
        using var workspace = CreateExportWorkspace(frames);
        var history = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions { DefaultCallerId = "writer" });
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var before = new ProjectRevision(hello.DocumentId, 0);
        var clock = new ManualTimeProvider();
        await using var peer = new McpPeer(service, clock: clock);
        await peer.InitializeAsync();

        string path = Path.Combine(_tempDir, "existing.png");
        var output = new { mediaKind = "PngImage", destination = path, width = 4, height = 3, startFrame = 0, endFrame = 0 };
        byte[] original = [7, 1, 3];
        File.WriteAllBytes(path, original);
        const string key = "overwrite";
        Task<string> Request() => RequestExportAsync(peer, output, key, before);
        object Approve(string id) => ApproveExport(peer, id, key, before);
        var authority = peer.Bridge.Confirmations;

        await peer.CallAsync("export.run", output, Target(key, before), McpErrorCode.Unauthorized);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring);
        await peer.CallAsync("export.run", output, Target(key, before), McpErrorCode.Unauthorized);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var denied = await Request();
        Assert.True(authority.Deny(denied, "editor").Succeeded);
        await peer.CallAsync("export.run", output, Target(key, before, new { challengeId = denied, token = "unused" }),
            McpErrorCode.ConfirmationDenied);
        var id = await Request();
        var revoked = Approve(id);
        Assert.True(authority.Cancel(id).Succeeded);
        await peer.CallAsync("export.run", output, revoked, McpErrorCode.ConfirmationCancelled);
        var expired = Approve(await Request());
        clock.Advance(TimeSpan.FromMinutes(3));
        await peer.CallAsync("export.run", output, expired, McpErrorCode.ConfirmationExpired);

        var prior = Approve(await Request());
        var scope = CommandScopeSet.Of(CommandScopes.ExportRun);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(scope, allowedTools: ["mda.export.validate"]));
        await peer.CallAsync("export.run", output, prior, McpErrorCode.Unauthorized);
        Assert.True(Content(await peer.CallAsync("export.validate", output)).GetProperty("valid").GetBoolean());
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(scope));
        await peer.CallAsync("export.run", output, prior, McpErrorCode.ConfirmationCancelled);
        var changed = output with { destination = Path.Combine(_tempDir, "other.png") };
        await peer.CallAsync("export.run", changed, Approve(await Request()), McpErrorCode.ConfirmationInvalid);
        Assert.False(File.Exists(changed.destination));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(0, frames.Captures);
        Assert.Empty((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);

        var bound = Approve(await Request());
        var published = Content(await peer.CallAsync("export.run", output, bound));
        Assert.True(published.GetProperty("outputPublished").GetBoolean());
        Assert.Equal(frames.Id, published.GetProperty("backendId").GetString());
        Assert.Equal(1, published.GetProperty("completedFrames").GetInt32());
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, File.ReadAllBytes(path)[..8]);
        await peer.CallAsync("export.run", output, bound, McpErrorCode.ConfirmationAlreadyConsumed);
        var receipt = await client.SubmitAsync("export.run", JsonSerializer.Serialize(output), key, hello.DocumentId, 0,
            [CommandScopes.ExportRun], Ct);
        Assert.True(receipt.Succeeded, receipt.Error?.ToString());
        Assert.True(receipt.ReplayedFromLedger);
        Assert.Equal(before, receipt.Revision);
        var ev = Assert.Single((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);
        Assert.Equal((1L, key, "export.run", before), (ev.Sequence, ev.CommandId, ev.CommandName, ev.Revision));
        Assert.Equal(1, frames.Captures);
        Assert.Equal(history, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
    }

    [Fact]
    public async Task ExportHost_PartialSequenceIsRemovedBeforeFreshApprovalAndSameIdRetry()
    {
        var frames = new CpuFrames();
        using var workspace = CreateExportWorkspace(frames);
        var history = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var peer = new McpPeer(service, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var before = new ProjectRevision(workspace.DocumentId.ToString("D"), 0);
        const string key = "sequence";
        string path = Path.Combine(_tempDir, "frames");
        var output = new { mediaKind = "PngSequence", destination = path, width = 4, height = 3, startFrame = 0, endFrame = 1 };
        async Task<object> ApproveAsync() => ApproveExport(peer,
            await RequestExportAsync(peer, output, key, before), key, before);
        byte[]? first = null;
        frames.BeforeCapture = index =>
        {
            if (index != 2) return;
            string temp = Directory.GetDirectories(_tempDir, ".frames.*.partial").Single();
            first = File.ReadAllBytes(Path.Combine(temp, "frame-00000000.png"));
            throw new IOException("Injected failure after one PNG");
        };
        var approval = await ApproveAsync();
        await peer.CallAsync("export.run", output, approval, McpErrorCode.ExecutionFailed);
        Assert.NotNull(first);
        Assert.False(Directory.Exists(path));
        Assert.Empty(Directory.GetFileSystemEntries(_tempDir, "*.partial"));
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);
        Assert.Equal(before, service.Coordinator.RevisionState.Current);
        await peer.CallAsync("export.run", output, approval, McpErrorCode.ConfirmationAlreadyConsumed);
        Assert.Equal(2, frames.Captures);

        var result = Content(await peer.CallAsync("export.run", output, await ApproveAsync()));
        Assert.True(result.GetProperty("outputPublished").GetBoolean());
        Assert.Equal(2, result.GetProperty("completedFrames").GetInt32());
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(path, "frame-00000000.png")));
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(path, "frame-00000001.png")));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "manifest.json")));
        Assert.Equal(2, manifest.RootElement.GetProperty("frames").GetArrayLength());
        Assert.Equal(4, frames.Captures);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.Equal(before, service.Coordinator.RevisionState.Current);
        Assert.Equal(history, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
    }

    [Fact]
    public async Task ExportHost_PngBytesMatchEditorServicePluginBatchAndLiveWithoutChangingHistory()
    {
        var frames = new CpuFrames();
        using var workspace = CreateExportWorkspace(frames);
        var history = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        await using var listener = new InMemoryCommandTransportListener();
        await using var plugins = EditorPluginService.CreateForDataDirectory(_tempDir, new Version(1, 0), "en");
        await EnableFramePlugin(plugins, workspace);
        string pluginPath = Path.Combine(_tempDir, "approved.png");
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener, new()
        {
            ApprovePluginPngAsync = (_, _) => ValueTask.FromResult<PluginPngApproval?>(new(pluginPath, 4, 3))
        });
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var before = new ProjectRevision(hello.DocumentId, 0);
        var preset = new ViewOutputPresetDefinition("test.png", "Test PNG", new(4, 3), new(4, 3, new(30)));
        var request = new ExportRequest(new OfflineFramePlan(4, 3, new(30), 0, 0));
        string reference = Path.Combine(_tempDir, "reference.png");
        var draft = new OutputSettingsDraft(preset, request, OutputMediaKind.PngImage, reference, false, Vector4.One, null);
        var result = await EditorExportService.ExportAsync(workspace, draft, null, null, token: Ct);
        Assert.Equal(1, result.CompletedFrames);
        Assert.Empty((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);

        foreach (string key in new[] { "batch", "live" })
        {
            string destination = Path.Combine(_tempDir, key + ".png");
            string payload = JsonSerializer.Serialize(new { mediaKind = "PngImage", destination, width = 4, height = 3 });
            var item = new CommandBatchItem(key, "export.run", before, CommandScopeSet.Of(CommandScopes.ExportRun), payload);
            async Task<CommandResultEnvelope> SendAsync() => key == "batch"
                ? Assert.Single(await client.SubmitBatchAsync([item], Ct)).Receipt!
                : await client.SubmitAsync("export.run", payload, key, hello.DocumentId, 0, [CommandScopes.ExportRun], Ct);
            var receipt = await SendAsync();
            Assert.True(receipt.Succeeded, receipt.Error?.ToString());
            Assert.False(receipt.ReplayedFromLedger);
            Assert.True((await SendAsync()).ReplayedFromLedger);
            Assert.Equal(before, receipt.Revision);
            Assert.Equal(File.ReadAllBytes(reference), File.ReadAllBytes(destination));
        }
        var events = await client.ReplayEventsSinceAsync(0, cancellationToken: Ct);
        Assert.Equal(["batch", "live"], events.Events.Select(e => e.CommandId).ToArray());
        Assert.All(events.Events, e => Assert.Equal(("export.run", before), (e.CommandName, e.Revision)));
        Assert.Equal(3, frames.Captures);

        Assert.Equal("Published", (await plugins.RunCommandAsync(PngPluginId, "frame", Ct)).Message);
        Assert.Equal("Replayed", (await plugins.RunCommandAsync(PngPluginId, "frame", Ct)).Message);
        Assert.Equal(File.ReadAllBytes(reference), File.ReadAllBytes(pluginPath));
        var publication = Assert.Single((await client.ReplayEventsSinceAsync(2, cancellationToken: Ct)).Events);
        Assert.Equal((3L, "export.run", before), (publication.Sequence, publication.CommandName, publication.Revision));
        Assert.Equal(4, frames.Captures);
        Assert.Equal(history, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
    }
}
