// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    private Guid SeedActor(EditorProjectWorkspace workspace)
    {
        var path = WriteMinimalRiggedPmx("sample.pmx");
        var id = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(e => e.Composition.SetObjectMetadata(id, "Start", ModelRole.Character));
        return id;
    }

    private static ProjectRevision Received(JsonElement response)
    {
        var rev = response.GetProperty("_meta").GetProperty("revision");
        return new(rev.GetProperty("documentId").GetString()!, rev.GetProperty("revision").GetInt64());
    }

    private static async Task<string> Ask(McpPeer peer, string tool, object args, string id, ProjectRevision target)
    {
        var error = await peer.CallAsync(tool, args, Target(id, target), McpErrorCode.ConfirmationRequired);
        var data = error.GetProperty("data");
        var key = data.GetProperty("challengeId").GetString()!;
        Assert.True(peer.Bridge.Confirmations.TryGetChallenge(key, out var challenge));
        Assert.Equal("mda." + tool, challenge!.ToolName);
        Assert.Equal("writer", challenge.CallerId);
        Assert.Equal(peer.Bridge.Session.SessionId, challenge.SessionId);
        Assert.Equal(target.DocumentId, challenge.DocumentId);
        Assert.Equal(target.Revision, challenge.ExpectedRevision);
        Assert.Equal(data.GetProperty("argumentsHash").GetString(), challenge.CanonicalArgumentsHash);
        Assert.Equal(McpConfirmationState.Pending, challenge.State);
        return key;
    }

    private static object Permit(McpPeer peer, string key)
    {
        var result = peer.Bridge.Confirmations.Approve(key, "test-host");
        Assert.True(result.Succeeded);
        return new { challengeId = key, token = result.PlaintextToken };
    }

    private static object Morph(Guid objectId, int frame, float weight) =>
        new { objectId, keyframes = new[] { new { morphName = "smile", frame, weight } } };

    private static async Task<JsonElement> ConfirmUndoAsync(
        McpPeer peer, EditorProjectWorkspace workspace, string id, ProjectRevision target)
    {
        const string tool = "scene.undo";
        var undo = workspace.TopUndoEntryId;
        var redo = workspace.TopRedoEntryId;
        var key = await Ask(peer, tool, new { }, id, target);
        Assert.Equal(target, Received(await peer.CallAsync("scene.snapshot")));
        Assert.Equal(undo, workspace.TopUndoEntryId);
        Assert.Equal(redo, workspace.TopRedoEntryId);

        var result = await peer.CallAsync(tool, meta: Target(id, target, Permit(peer, key)));
        Assert.True(Content(result).GetProperty("applied").GetBoolean());
        Assert.Equal(new ProjectRevision(target.DocumentId, target.Revision + 1), Received(result));
        return result;
    }

    [Theory]
    [InlineData("character", "character.list", "character.rename")]
    [InlineData("camera", "camera.get", "camera.set")]
    [InlineData("lighting", "lighting.get", "lighting.settings.set")]
    [InlineData("motion", "motion.get", "motion.morph.set")]
    [InlineData("scene", "scene.snapshot", "scene.settings.update")]
    public async Task Mcp_Authorization_DomainWritesFollowCurrentScopesAndReauthorizeReplays(string domain, string read, string write)
    {
        using var ws = CreateWorkspace();
        var objectId = SeedActor(ws);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host);
        await peer.InitializeAsync();
        var session = peer.Bridge.Session;
        var history = ws.TopUndoEntryId;
        object? query = domain == "motion" ? new { objectId } : null;
        var initial = new ProjectRevision(ws.DocumentId.ToString("D"), 0);
        var first = await peer.CallAsync(read, query);
        Assert.Equal(initial, Received(first));

        object Args(int n) => domain switch
        {
            "character" => new { objectId, name = $"改名{n}" },
            "motion" => Morph(objectId, 20 + n, 0.125f * n),
            "lighting" => new { environmentStrength = 1.0f + 0.25f * n, exposureEv = 0.125f * n },
            "camera" => new { lookAt = new[] { 0, 2, 0 }, angleRadians = new[] { 0, 0, 0 }, distance = 20, fovDegrees = 40 + n },
            _ => new { width = 1100 + 2 * n }
        };

        async Task Check(int n)
        {
            var reply = await peer.CallAsync(read, query);
            Assert.Equal(new ProjectRevision(initial.DocumentId, n), Received(reply));
            var data = Content(reply);
            switch (domain)
            {
                case "character":
                    Assert.Equal($"改名{n}", Assert.Single(data.GetProperty("models").EnumerateArray()).GetProperty("name").GetString());
                    break;
                case "motion":
                    var keys = data.GetProperty("morphKeyframes").EnumerateArray().ToArray();
                    Assert.Equal(n, keys.Length);
                    for (int i = 1; i <= n; i++)
                    {
                        var row = keys.Single(k => k.GetProperty("frame").GetInt32() == 20 + i);
                        Assert.Equal(0.125f * i, row.GetProperty("weight").GetSingle());
                    }
                    break;
                case "lighting":
                    Assert.Equal(1f + 0.25f * n, data.GetProperty("settings").GetProperty("environmentStrength").GetSingle());
                    break;
                case "camera":
                    Assert.Equal(40f + n, data.GetProperty("fovDegrees").GetSingle());
                    break;
                default:
                    Assert.Equal(1100 + 2 * n, data.GetProperty("settings").GetProperty("width").GetInt32());
                    break;
            }
        }

        Assert.DoesNotContain("mda." + write, (await peer.ListAsync()).Keys);
        await peer.CallAsync(write, Args(1), Target("one", initial), McpErrorCode.Unauthorized);
        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowedScopes: CommandScopeSet.Of(domain + ".read")));
        Assert.Equal("mda." + read, Assert.Single((await peer.ListAsync()).Keys));
        await peer.CallAsync(write, Args(1), Target("one", initial), McpErrorCode.Unauthorized);
        Assert.Equal(history, ws.TopUndoEntryId);
        Assert.True(JsonElement.DeepEquals(Content(first), Content(await peer.CallAsync(read, query))));

        session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring);
        await peer.CallAsync(write, Args(1), Target("one", initial));
        await Check(1);
        session.UpdatePolicy(McpAuthorizationPolicy.FullControl);
        var second = new ProjectRevision(initial.DocumentId, 1);
        await peer.CallAsync(write, Args(2), Target("stale", initial), McpErrorCode.RevisionConflict);
        await Check(1);
        await peer.CallAsync(write, Args(2), Target("two", second));
        await Check(2);
        var current = new ProjectRevision(initial.DocumentId, 2);
        var scope = domain + ".write";
        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowAllScopes: true, deniedScopes: CommandScopeSet.Of(scope)));
        await peer.CallAsync(write, Args(3), Target("three", current), McpErrorCode.Unauthorized);
        await peer.CallAsync(write, Args(2), Target("two", second), McpErrorCode.Unauthorized);
        session.UpdatePolicy(McpAuthorizationPolicy.CreateCustom(allowedScopes: CommandScopeSet.Of(scope, domain + ".read"),
            allowedTools: ["mda." + read, "mda." + write], confirmationRequiredScopes: CommandScopeSet.Of(scope)));
        Assert.Equal(2, (await peer.ListAsync()).Count);
        var key = await Ask(peer, write, Args(3), "three", current);
        await Check(2);
        await peer.CallAsync(write, Args(3), Target("three", current, Permit(peer, key)));
        await Check(3);
        session.UpdatePolicy(McpAuthorizationPolicy.ReadOnly);
        await peer.CallAsync(write, Args(3), Target("three", current), McpErrorCode.Unauthorized);
        await Check(3);
    }

    [Fact]
    public async Task Mcp_Authorization_FullControlDoesNotExposeUnsupportedOperations()
    {
        using var ws = CreateWorkspace();
        SeedActor(ws);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(ws, listener);
        await host.StartAsync(Ct);
        await using var peer = new McpPeer(host, McpAuthorizationPolicy.FullControl);
        await peer.InitializeAsync();
        var prior = await peer.CallAsync("scene.snapshot");
        var list = await peer.ListAsync();
        foreach (var name in new[] { "script.run", "script.execute", "scene.overwrite", "scene.save", "file.write", "confirmation.approve" })
        {
            Assert.DoesNotContain("mda." + name, list.Keys);
            await peer.CallAsync(name, meta: Target("unsupported", Received(prior)), error: McpErrorCode.ToolNotFound);
        }
        var final = await peer.CallAsync("scene.snapshot");
        Assert.Equal(Received(prior), Received(final));
        Assert.True(JsonElement.DeepEquals(Content(prior), Content(final)));
    }
}
