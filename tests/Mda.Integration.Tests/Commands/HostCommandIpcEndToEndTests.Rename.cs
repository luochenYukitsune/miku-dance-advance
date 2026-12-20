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
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    private Guid AddNamedActor(EditorProjectWorkspace workspace, string name)
    {
        var path = WriteMinimalRiggedPmx("actor.pmx");
        var id = workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Ct), ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(id, name, ModelRole.Character));
        return id;
    }

    private static IWorkspaceService RenameService(EditorProjectWorkspace workspace) =>
        workspace.CreateScopedWorkspaceService(new PluginServiceScope("example.rename",
            new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
            new HashSet<string> { PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceScene }));

    [Fact]
    public async Task Rename_ResultUsesStoredNameButRetriesCompareOriginalPayload()
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        long previous = workspace.TopUndoEntryId;
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var target = new CommandCallOptions("rename", hello.DocumentId, 0);
        const string input = " \tArtist　";
        var result = await client.RenameCharacterAsync(id, input, target, Ct);
        Assert.True(result.Succeeded, result.Error?.ToString());
        using var receipt = JsonDocument.Parse(result.ResultJson!);
        Assert.Equal("Artist", receipt.RootElement.GetProperty("name").GetString());
        Assert.Equal(id, receipt.RootElement.GetProperty("objectId").GetGuid());
        Assert.Equal("Artist", Assert.Single(workspace.Session!.Objects).Name);

        var retry = await client.SubmitAsync("character.rename", JsonSerializer.Serialize(new { name = input, objectId = id }),
            "rename", hello.DocumentId, 0, cancellationToken: Ct);
        Assert.True(retry.ReplayedFromLedger);
        Assert.Equal(result.ResultJson, retry.ResultJson);
        var conflict = await client.RenameCharacterAsync(id, "Artist", target, Ct);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflict.Error!.Code);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.True(workspace.Undo());
        Assert.Equal("A", Assert.Single(workspace.Session.Objects).Name);
        Assert.Equal(previous, workspace.TopUndoEntryId);
        Assert.True(workspace.Redo());
        Assert.Equal("Artist", Assert.Single(workspace.Session.Objects).Name);
        var events = (await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events;
        Assert.Equal(["character.rename", "scene.undo", "scene.redo"], events.Select(e => e.CommandName).ToArray());
        Assert.Equal([1L, 2L, 3L], events.Select(e => e.Revision.Revision).ToArray());
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("A\nB")]
    [InlineData("A\u007fB")]
    public async Task Rename_InvalidInputLeavesBothHistoryStacksAndEventsIntact(string input)
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(id, "Future", ModelRole.Character));
        Assert.True(workspace.Undo());
        var before = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        var editor = new EditorModelPropertiesViewModel(workspace, id) { Name = input };
        Assert.False(editor.TryCreate(out _));
        var api = RenameService(workspace);
        var edit = await api.EditAsync("Rename", tx =>
        {
            tx.RenameModel(id, input);
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.False(edit.Succeeded);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var result = await client.RenameCharacterAsync(id, input, new CommandCallOptions("invalid", hello.DocumentId, 0), Ct);
        Assert.Equal(CommandErrorCode.InvalidPayload, result.Error!.Code);
        Assert.Equal("A", Assert.Single((await api.GetSnapshotAsync(Ct)).Scene.Models).Name);
        Assert.Equal(before, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
        Assert.Equal(new ProjectRevision(hello.DocumentId, 0), service.Coordinator.RevisionState.Current);
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);
        Assert.True(workspace.Redo());
        Assert.Equal("Future", Assert.Single(workspace.Session!.Objects).Name);
    }

    [Fact]
    public async Task Rename_ExistingLegacyNameSurvivesOtherEditsAndExplicitResubmission()
    {
        const string old = "  Old\nActor  ";
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, old);
        var editor = new EditorModelPropertiesViewModel(workspace, id) { PositionX = 3m };
        Assert.True(editor.TryCreate(out var draft));
        workspace.ApplyModelProperties(draft!);
        Assert.Equal(old, Assert.Single(workspace.Session!.Objects).Name);
        Assert.Equal(3f, Assert.Single(workspace.Session.Objects).Position.X);
        var api = RenameService(workspace);
        var edit = await api.EditAsync("Rename", tx =>
        {
            tx.RenameModel(id, old);
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        Assert.Equal(old, Assert.Single((await api.GetSnapshotAsync(Ct)).Scene.Models).Name);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var result = await client.RenameCharacterAsync(id, old, cancellationToken: Ct);
        Assert.True(result.Succeeded, result.Error?.ToString());
        using var receipt = JsonDocument.Parse(result.ResultJson!);
        Assert.Equal(old, receipt.RootElement.GetProperty("name").GetString());
        Assert.Equal(old, Assert.Single(workspace.Session.Objects).Name);
    }

    [Fact]
    public async Task Rename_PluginSnapshotAndCancellationUseTheSameNormalizedName()
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        var api = RenameService(workspace);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        long previous = workspace.TopUndoEntryId;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        string? staged = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.EditAsync("Cancel rename", tx =>
        {
            tx.RenameModel(id, "  Artist  ");
            staged = Assert.Single(tx.Snapshot.Scene.Models).Name;
            cancel.Cancel();
            return ValueTask.CompletedTask;
        }, cancel.Token));
        Assert.Equal("Artist", staged);
        Assert.Equal("A", Assert.Single(workspace.Session!.Objects).Name);
        Assert.Equal(previous, workspace.TopUndoEntryId);
        Assert.Equal(0, service.Coordinator.EventStream.LatestSequence);
        var retry = await api.EditAsync("Rename", tx =>
        {
            tx.RenameModel(id, "  Artist  ");
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.True(retry.Succeeded, retry.ErrorMessage);
        Assert.Equal("Artist", Assert.Single((await api.GetSnapshotAsync(Ct)).Scene.Models).Name);
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.True(workspace.Undo());
        Assert.Equal("A", Assert.Single(workspace.Session.Objects).Name);
        Assert.Equal(previous, workspace.TopUndoEntryId);
    }

    [Theory]
    [InlineData("A", " A ")]
    [InlineData("Old\nActor", "Old\nActor")]
    [InlineData("Old\nActor", " Old\nActor ")]
    public async Task Rename_UnchangedNameKeepsRedoAndReplaysOriginalReceipt(string name, string input)
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, name);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(id, "Future", ModelRole.Character));
        Assert.True(workspace.Undo());
        var before = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var initial = new ProjectRevision(hello.DocumentId, 0);
        var target = new CommandCallOptions("same", hello.DocumentId, 0);

        var receipt = await client.RenameCharacterAsync(id, input, target, Ct);
        Assert.True(receipt.Succeeded, receipt.Error?.ToString());
        Assert.False(receipt.ReplayedFromLedger);
        Assert.Equal(initial, receipt.Revision);
        using var payload = JsonDocument.Parse(receipt.ResultJson!);
        Assert.Equal(id, payload.RootElement.GetProperty("objectId").GetGuid());
        Assert.Equal(name, payload.RootElement.GetProperty("name").GetString());

        var conflict = await client.RenameCharacterAsync(id, input + " ", target, Ct);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflict.Error!.Code);
        var readOnly = new CommandCallOptions("denied", hello.DocumentId, 0, [CommandDomainScopes.CharacterRead]);
        var denied = await client.RenameCharacterAsync(id, input, readOnly, Ct);
        Assert.Equal(CommandErrorCode.Unauthorized, denied.Error!.Code);
        Assert.Equal(before, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
        Assert.Equal(initial, service.Coordinator.RevisionState.Current);
        Assert.Empty((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);

        Assert.True(workspace.Redo());
        var stale = await client.RenameCharacterAsync(id, "Future", new CommandCallOptions("stale", hello.DocumentId, 0), Ct);
        Assert.Equal(CommandErrorCode.RevisionConflict, stale.Error!.Code);
        var replay = await client.RenameCharacterAsync(id, input, target, Ct);
        Assert.True(replay.Succeeded && replay.ReplayedFromLedger);
        Assert.Equal(receipt.ResultJson, replay.ResultJson);
        Assert.Equal(initial, replay.Revision);
        Assert.Equal("Future", Assert.Single(workspace.Session!.Objects).Name);
        Assert.Equal(new ProjectRevision(hello.DocumentId, 1), client.RevisionGuard.LastApplied);
        var change = Assert.Single((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);
        Assert.Equal("scene.redo", change.CommandName);
        Assert.Equal(1, change.Sequence);
    }

    [Fact]
    public async Task Rename_SameNameInsidePluginTransactionPreservesOtherStagedChanges()
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        long previous = workspace.TopUndoEntryId;
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        var api = RenameService(workspace);
        var result = await api.EditAsync("Rename and move", tx =>
        {
            tx.RenameModel(id, " A ");
            tx.RenameModel(id, " B ");
            tx.SetModelTransform(id, new System.Numerics.Vector3(5, 0, 0), System.Numerics.Quaternion.Identity, 1);
            tx.RenameModel(id, "B");
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.True(result.Succeeded, result.ErrorMessage);
        var model = Assert.Single((await api.GetSnapshotAsync(Ct)).Scene.Models);
        Assert.Equal(("B", 5f), (model.Name, model.Position.X));
        Assert.Equal(1, service.Coordinator.EventStream.LatestSequence);
        Assert.True(workspace.Undo());
        Assert.Equal(previous, workspace.TopUndoEntryId);
        var restored = Assert.Single(workspace.Session!.Objects);
        Assert.Equal(("A", 0f), (restored.Name, restored.Position.X));
        Assert.True(workspace.Redo());
        var redone = Assert.Single(workspace.Session.Objects);
        Assert.Equal(("B", 5f), (redone.Name, redone.Position.X));
        Assert.Equal(3, service.Coordinator.EventStream.LatestSequence);
    }
}
