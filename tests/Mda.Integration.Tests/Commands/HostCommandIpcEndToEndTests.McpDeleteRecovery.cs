// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Mda.App.Mcp;
using Xunit;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    [Theory]
    [InlineData("motion.bone", "boneKeyframes")]
    [InlineData("motion.morph", "morphKeyframes")]
    [InlineData("lighting.group", "lightGroups")]
    [InlineData("lighting.native", "nativeLights")]
    public async Task Mcp_Authorization_DeleteRequiresFreshApprovalForCurrentArgumentsAndRevision(string prefix, string field)
    {
        using var ws = CreateWorkspace();
        var objectId = SeedActor(ws);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        var clock = new ManualTimeProvider();
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.AssistedAuthoring, clock);
        await peer.InitializeAsync();
        var session = peer.Bridge.Session;
        var auth = peer.Bridge.Confirmations;
        var doc = ws.DocumentId.ToString("D");
        var tool = prefix + ".remove";
        bool motion = prefix.StartsWith("motion.", StringComparison.Ordinal);
        async Task<JsonElement> Rows() => Content(await peer.CallAsync(motion ? "motion.get" : "lighting.get",
            motion ? new { objectId } : null)).GetProperty(field);
        int prior = motion ? 0 : (await Rows()).GetArrayLength();
        object setup = prefix switch
        {
            "motion.bone" => new { objectId, keyframes = new[] { new { boneName = "root", frame = 12, translation = new[] { 1, 2, 3 } } } },
            "motion.morph" => Morph(objectId, 12, 0.625f),
            "lighting.group" => new { name = "Orange" },
            _ => new { name = "Blue", kind = "Point", position = new[] { 0, 5, 1 }, color = new[] { 1, 1, 1 } }
        };
        var created = Content(await peer.CallAsync(prefix + (motion ? ".set" : ".add"), setup, Target("setup", new(doc, 0))));
        object Payload(bool same) => prefix switch
        {
            "motion.bone" => new { objectId, boneName = "root", frames = new[] { same ? 12 : 13 } },
            "motion.morph" => new { objectId, morphName = "smile", frames = new[] { same ? 12 : 13 } },
            "lighting.group" => new { groupId = same ? created.GetProperty("groupId").GetGuid() : Guid.NewGuid() },
            _ => new { lightId = same ? created.GetProperty("lightId").GetGuid() : Guid.NewGuid() }
        };
        var args = Payload(true);
        var snapshot = await Rows();
        Assert.Equal(prior + 1, snapshot.GetArrayLength());
        var undo = ws.TopUndoEntryId;
        var rev = new ProjectRevision(doc, 1);

        Task<string> Prompt() => Ask(peer, tool, args, "drop", rev);
        async Task<object> Approved()
        {
            string key = await Prompt();
            return Target("drop", rev, Permit(peer, key));
        }

        var denied = await Prompt();
        Assert.True(auth.Deny(denied, "editor").Succeeded);
        await peer.CallAsync(tool, args, Target("drop", rev, new { challengeId = denied, token = "none" }), McpErrorCode.ConfirmationDenied);
        var cancelled = await Prompt();
        var revoked = Target("drop", rev, Permit(peer, cancelled));
        Assert.True(auth.Cancel(cancelled).Succeeded);
        await peer.CallAsync(tool, args, revoked, McpErrorCode.ConfirmationCancelled);
        var expired = await Approved();
        clock.Advance(TimeSpan.FromMinutes(3));
        await peer.CallAsync(tool, args, expired, McpErrorCode.ConfirmationExpired);
        var wrong = await Approved();
        await peer.CallAsync(tool, Payload(false), wrong, McpErrorCode.ConfirmationInvalid);

        session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var narrowed = await Approved();
        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowAllScopes: true, deniedTools: ["mda." + tool]));
        await peer.CallAsync(tool, args, narrowed, McpErrorCode.Unauthorized);
        session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        await peer.CallAsync(tool, args, narrowed, McpErrorCode.ConfirmationCancelled);
        Assert.Equal(undo, ws.TopUndoEntryId);
        Assert.True(JsonElement.DeepEquals(snapshot, await Rows()));

        var stale = await Approved();
        var resize = await peer.CallAsync("scene.settings.update", new { width = 1302 }, Target("intervene", rev));
        await peer.CallAsync(tool, args, stale, McpErrorCode.RevisionConflict);
        Assert.True(JsonElement.DeepEquals(snapshot, await Rows()));
        Assert.Equal(new ProjectRevision(doc, 2), Received(resize));
        rev = Received(resize);
        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowAllScopes: true));
        await peer.CallAsync(tool, args, await Approved(), McpErrorCode.IdempotencyConflict);
        Assert.True(JsonElement.DeepEquals(snapshot, await Rows()));

        var fresh = await Ask(peer, tool, args, "fresh", rev);
        var now = Target("fresh", rev, Permit(peer, fresh));
        var done = await peer.CallAsync(tool, args, now);
        Assert.Equal(new ProjectRevision(doc, 3), Received(done));
        Assert.Equal(prior, (await Rows()).GetArrayLength());
        await peer.CallAsync(tool, args, now, McpErrorCode.ConfirmationAlreadyConsumed);
        var deletion = ws.TopUndoEntryId;
        string restoreTool = "mda." + prefix + (motion ? ".set" : ".add");
        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowAllScopes: true, deniedTools: [restoreTool]));
        await peer.CallAsync("scene.undo", meta: Target("back", new(doc, 3)), error: McpErrorCode.Unauthorized);
        Assert.Equal(deletion, ws.TopUndoEntryId);
        Assert.Equal(3, host.Coordinator.EventStream.LatestSequence);
        Assert.Equal(prior, (await Rows()).GetArrayLength());
        session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var back = await ConfirmUndoAsync(peer, ws, "back", new(doc, 3));
        Assert.True(JsonElement.DeepEquals(snapshot, await Rows()));
        Assert.Equal(new ProjectRevision(doc, 4), Received(back));
    }

    private sealed class LossyReply : MemoryStream
    {
        public bool LoseNext { get; set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (LoseNext) throw new IOException("Lost group response");
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mcp_Authorization_GroupDeleteRecoversAfterCancellationOrLostReply(bool loseReply)
    {
        using var ws = CreateWorkspace();
        SeedActor(ws);
        var doc = ws.DocumentId.ToString("D");
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var add = await peer.CallAsync("lighting.group.add", new { name = "Guarded" }, Target("start", new(doc, 0)));
        var groupId = Content(add).GetProperty("groupId").GetGuid();
        var revision = new ProjectRevision(doc, 1);
        Assert.Equal(revision, Received(add));
        var history = ws.TopUndoEntryId;
        var redo = ws.TopRedoEntryId;
        bool Exists() => ws.Session!.Lighting.Groups.Any(g => g.Id == groupId);
        Assert.True(Exists());

        using var input = new MemoryStream();
        using var output = new LossyReply();
        await using var bridge = new MdaMcpHostBridge(host, input, output, "writer", McpAuthorizationPolicy.FullControl, leaveOpen: true);
        async Task Pump(object message, CancellationToken token)
        {
            input.SetLength(0);
            output.SetLength(0);
            JsonSerializer.Serialize(input, message);
            input.WriteByte((byte)'\n');
            input.Position = 0;
            Assert.True(await bridge.PumpNextMessageAsync(token));
        }
        await Pump(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new
            {
                protocolVersion = "2025-03-26", capabilities = new { },
                clientInfo = new { name = "review", version = "1" }
            }
        }, Ct);
        await Pump(new { jsonrpc = "2.0", method = "notifications/initialized" }, Ct);
        const string tool = "lighting.group.remove";
        object Request(int id, object? grant = null) => new
        {
            jsonrpc = "2.0", id, method = "tools/call",
            @params = new { name = "mda." + tool, arguments = new { groupId }, _meta = Target("drop", revision, grant) }
        };
        await Pump(Request(2), Ct);
        using var challenge = JsonDocument.Parse(output.ToArray());
        var error = challenge.RootElement.GetProperty("error");
        Assert.Equal((int)McpErrorCode.ConfirmationRequired, error.GetProperty("code").GetInt32());
        var key = error.GetProperty("data").GetProperty("challengeId").GetString()!;
        var approval = bridge.Confirmations.Approve(key, "editor");
        Assert.True(approval.Succeeded);
        var request = Request(3, new { challengeId = key, token = approval.PlaintextToken });

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        bool changed = false;
        void Interrupt(object? sender, EventArgs _)
        {
            if (Exists() || ws.TopUndoEntryId == history) return;
            changed = true;
            if (!loseReply) cancel.Cancel();
        }
        ws.Changed += Interrupt;
        try
        {
            output.LoseNext = loseReply;
            if (loseReply)
            {
                var fault = await Assert.ThrowsAsync<IOException>(() => Pump(request, Ct));
                Assert.Equal("Lost group response", fault.Message);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pump(request, cancel.Token));
            }
        }
        finally
        {
            ws.Changed -= Interrupt;
        }
        Assert.True(changed);
        Assert.Equal(0, output.Length);
        Assert.True(bridge.Confirmations.TryGetChallenge(key, out var consumed));
        Assert.Equal(McpConfirmationState.Consumed, consumed!.State);
        bridge.Session.Close();

        var snapshot = await peer.CallAsync("scene.snapshot");
        Assert.Equal(new ProjectRevision(doc, loseReply ? 2 : 1), Received(snapshot));
        Assert.Equal(!loseReply, Exists());
        Assert.Equal(!loseReply, history == ws.TopUndoEntryId);
        if (!loseReply) Assert.Equal(redo, ws.TopRedoEntryId);

        var args = new { groupId };
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.ReadOnly);
        await peer.CallAsync(tool, args, Target("drop", revision), McpErrorCode.Unauthorized);
        peer.Bridge.Session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring);
        var next = await Ask(peer, tool, args, "drop", revision);
        var receipt = await peer.CallAsync(tool, args, Target("drop", revision, Permit(peer, next)));
        Assert.Equal(loseReply, receipt.GetProperty("_meta").GetProperty("replayedFromLedger").GetBoolean());
        Assert.Equal(new ProjectRevision(doc, 2), Received(receipt));
        Assert.False(Exists());
        var back = await ConfirmUndoAsync(peer, ws, "restore", new(doc, 2));
        Assert.True(Exists());
        Assert.Equal(history, ws.TopUndoEntryId);
        Assert.Equal(new ProjectRevision(doc, 3), Received(back));
    }
}
