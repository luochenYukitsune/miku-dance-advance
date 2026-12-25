// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net.Sockets;
using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;

namespace Mda.Integration.Tests.Commands;

public sealed partial class HostCommandIpcEndToEndTests
{
    private static readonly CommandScopeSet CharacterWrite = CommandScopeSet.Of(CommandScopes.CharacterWrite);
    private static readonly CommandScopeSet CharacterRead = CommandScopeSet.Of(CommandScopes.CharacterRead);

    private static HostCommandIpcService CharacterHost(EditorProjectWorkspace workspace,
        InMemoryCommandTransportListener listener, string? readToken = null) =>
        HostCommandIpcService.CreateForWorkspace(workspace, listener, new HostCommandIpcServiceOptions
        {
            DefaultCallerId = "batch",
            DefaultGrantedScopes = CommandScopeSet.Of(CommandScopes.CharacterRead, CommandScopes.CharacterWrite),
            AdditionalPrincipals = readToken is null ? [] : [(readToken, new CommandSessionPrincipal("batch", CharacterRead))]
        });

    private static CommandBatchItem RenameItem(Guid id, string name, string key, ProjectRevision target) =>
        new(key, "character.rename", target, CharacterWrite, JsonSerializer.Serialize(new { objectId = id, name }));

    public enum RenameRoute { Properties, Plugin, Live, Batch }

    public static IEnumerable<TheoryDataRow<RenameRoute, string, string, string, bool>> RenameCases()
    {
        foreach (var route in Enum.GetValues<RenameRoute>())
        {
            yield return new(route, "A", "Artist", "Artist", true);
            yield return new(route, "A", " Artist ", "Artist", true);
            yield return new(route, "A", " A ", "A", true);
            yield return new(route, "A", "  ", "A", false);
            yield return new(route, "A", "Art\nist", "A", false);
            yield return new(route, "Old\nActor", "Old\nActor", "Old\nActor", true);
        }
    }

    [Theory]
    [MemberData(nameof(RenameCases))]
    public async Task Batch_RenameMatchesEditorPluginAndLive(RenameRoute route, string initial, string input,
        string expected, bool accepted)
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, initial);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(id, "Future", ModelRole.Character));
        Assert.True(workspace.Undo());
        var before = (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty);
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = CharacterHost(workspace, listener);
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(host.PrimarySessionToken, Ct);
        var target = new ProjectRevision(hello.DocumentId, 0);
        await using var subscription = await client.SubscribeEventsAsync(0, cancellationToken: Ct);

        switch (route)
        {
            case RenameRoute.Properties:
                var editor = new EditorModelPropertiesViewModel(workspace, id) { Name = input };
                Assert.Equal(accepted, editor.TryCreate(out var draft));
                if (accepted)
                    workspace.ApplyModelProperties(draft!);
                break;
            case RenameRoute.Plugin:
                var api = RenameService(workspace);
                var edit = await api.EditAsync("Rename", tx =>
                {
                    tx.RenameModel(id, input);
                    return ValueTask.CompletedTask;
                }, Ct);
                Assert.Equal(accepted, edit.Succeeded);
                Assert.Equal(expected, Assert.Single((await api.GetSnapshotAsync(Ct)).Scene.Models).Name);
                break;
            case RenameRoute.Live:
                CheckRename(await client.RenameCharacterAsync(id, input,
                    new CommandCallOptions("edit", hello.DocumentId, 0, CharacterWrite.Scopes), Ct));
                break;
            case RenameRoute.Batch:
                var step = Assert.Single(await client.SubmitBatchAsync([RenameItem(id, input, "edit", target)], Ct));
                Assert.Equal(accepted ? CommandBatchStatus.Succeeded : CommandBatchStatus.Rejected, step.Status);
                CheckRename(step.Receipt!);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(route));
        }

        if (expected == initial)
        {
            await CheckState(0, initial);
            Assert.Equal(before, (workspace.TopUndoEntryId, workspace.TopRedoEntryId, workspace.IsDirty));
            Assert.Empty((await client.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events);
            Assert.True(workspace.Redo());
            await CheckState(1, "Future");
            await CheckEvents("scene.redo");
            return;
        }

        await CheckState(1, expected);
        Assert.NotEqual(before.TopUndoEntryId, workspace.TopUndoEntryId);
        Assert.False(workspace.CanRedo);
        Assert.True(workspace.Undo());
        Assert.Equal(before.TopUndoEntryId, workspace.TopUndoEntryId);
        await CheckState(2, initial);
        Assert.True(workspace.Redo());
        await CheckState(3, expected);
        await CheckEvents(route is RenameRoute.Properties or RenameRoute.Plugin ? "scene.edited" : "character.rename",
            "scene.undo", "scene.redo");

        void CheckRename(CommandResultEnvelope receipt)
        {
            Assert.Equal(accepted, receipt.Succeeded);
            if (!accepted)
            {
                Assert.Equal(CommandErrorCode.InvalidPayload, receipt.Error!.Code);
                return;
            }
            Assert.Equal(new ProjectRevision(hello.DocumentId, initial == expected ? 0 : 1), receipt.Revision);
            using var data = JsonDocument.Parse(receipt.ResultJson!);
            Assert.Equal(expected, data.RootElement.GetProperty("name").GetString());
        }

        async Task CheckState(long revision, string name)
        {
            Assert.Equal(name, Assert.Single(workspace.Session!.Objects).Name);
            var result = await client.ListCharactersAsync(cancellationToken: Ct);
            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.Equal(new ProjectRevision(hello.DocumentId, revision), result.Revision);
            using var data = JsonDocument.Parse(result.ResultJson!);
            var actor = Assert.Single(data.RootElement.GetProperty("models").EnumerateArray());
            Assert.Equal(id, actor.GetProperty("objectId").GetGuid());
            Assert.Equal(name, actor.GetProperty("name").GetString());
            Assert.Equal(revision, host.Coordinator.EventStream.LatestSequence);
        }

        async Task CheckEvents(params string[] names)
        {
            var replay = await client.ReplayEventsSinceAsync(0, cancellationToken: Ct);
            Assert.False(replay.SnapshotResyncRequired);
            Assert.Equal(names, replay.Events.Select(e => e.CommandName).ToArray());
            await using var live = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
            for (int i = 0; i < names.Length; i++)
            {
                var change = replay.Events[i];
                Assert.Equal(i + 1L, change.Sequence);
                Assert.Equal(new ProjectRevision(hello.DocumentId, i + 1L), change.Revision);
                Assert.True(await live.MoveNextAsync());
                Assert.False(live.Current.IsResyncRequired);
                Assert.Equal(change.CommandId, live.Current.Event!.CommandId);
                Assert.Equal(change.Sequence, live.Current.Event.Sequence);
            }
        }
    }

    [Fact]
    public async Task Batch_RejectsInvalidPlanBeforeDispatchAndHonorsPreCancellation()
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = CharacterHost(workspace, listener);
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var hello = await client.ConnectAsync(host.PrimarySessionToken, Ct);
        var first = RenameItem(id, "B", "first", new(hello.DocumentId, 0));
        var next = RenameItem(id, "C", "second", new(hello.DocumentId, 1));
        foreach (var invalid in new[] { next with { CommandId = " " }, next with { CommandId = "\ud800" },
                     next with { Target = default }, next with { RequestedScopes = CommandScopeSet.Empty } })
            await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitBatchAsync([first, invalid], Ct));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var results = await client.SubmitBatchAsync([first, next], cancelled.Token);
        Assert.Equal(2, results.Count);
        Assert.All(results, item => Assert.Equal(CommandBatchStatus.NotSubmitted, item.Status));
        Assert.False((await client.GetReceiptAsync("first", Ct)).Found);
        Assert.Equal(0, host.Coordinator.EventStream.LatestSequence);
        Assert.Equal("A", Assert.Single(workspace.Session!.Objects).Name);
    }

    [Fact]
    public async Task Batch_PreservesPrefixRejectsRawConflictAndKeepsNewDocumentCurrent()
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        await using var listener = new InMemoryCommandTransportListener();
        var readToken = CommandSessionToken.Generate();
        await using var host = CharacterHost(workspace, listener, readToken);
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var doc = (await client.ConnectAsync(host.PrimarySessionToken, Ct)).DocumentId;
        var first = RenameItem(id, " B ", "first", new(doc, 0));
        var invalid = RenameItem(id, "B\nC", "invalid", new(doc, 1));
        var tail = RenameItem(id, "C", "tail", new(doc, 1));
        var results = await client.SubmitBatchAsync([first, invalid, tail], Ct);
        Assert.Equal([CommandBatchStatus.Succeeded, CommandBatchStatus.Rejected, CommandBatchStatus.NotSubmitted],
            results.Select(r => r.Status).ToArray());
        Assert.Equal(new ProjectRevision(doc, 1), results[0].Receipt!.Revision);
        Assert.Equal(CommandErrorCode.InvalidPayload, results[1].Receipt!.Error!.Code);
        Assert.False((await client.GetReceiptAsync("tail", Ct)).Found);
        Assert.Equal("B", Assert.Single(workspace.Session!.Objects).Name);
        var live = await client.RenameCharacterAsync(id, " B ",
            new CommandCallOptions(first.CommandId, doc, 0, CharacterWrite.Scopes), Ct);
        Assert.Equal(results[0].Receipt!.WithReplayFlag(), live);
        var conflict = Assert.Single(await client.SubmitBatchAsync([RenameItem(id, "B", "first", first.Target)], Ct));
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflict.Receipt!.Error!.Code);

        await using var restricted = new YukioriCommandClient(listener.ConnectClient());
        await restricted.ConnectAsync(readToken, Ct);
        var denied = await restricted.SubmitBatchAsync([first, tail], Ct);
        Assert.Equal(CommandBatchStatus.Rejected, denied[0].Status);
        Assert.Null(denied[0].Receipt);
        Assert.Equal(CommandWireErrorCodes.Unauthorized,
            Assert.IsType<YukioriCommandClientException>(denied[0].Failure).ErrorCode);
        Assert.Equal(CommandBatchStatus.NotSubmitted, denied[1].Status);
        var narrowed = Assert.Single(await client.SubmitBatchAsync([tail with { RequestedScopes = CharacterRead }], Ct));
        Assert.Equal(CommandErrorCode.Unauthorized, narrowed.Receipt!.Error!.Code);
        Assert.Equal(1, host.Coordinator.EventStream.LatestSequence);
        Assert.True(workspace.Undo());
        Assert.Equal("A", Assert.Single(workspace.Session.Objects).Name);

        workspace.New();
        var current = new ProjectRevision(workspace.DocumentId.ToString("D"), 0);
        Assert.NotEqual(doc, current.DocumentId);
        Assert.Equal(current, (await client.PingAsync(Ct)).Revision);
        var late = await client.SubmitBatchAsync([first, tail with { CommandId = "stale" }], Ct);
        Assert.Equal(results[0].Receipt!.WithReplayFlag(), late[0].Receipt);
        Assert.Equal(first.Target, late[0].Target);
        Assert.Equal(CommandErrorCode.RevisionConflict, late[1].Receipt!.Error!.Code);
        Assert.Equal(current, client.RevisionGuard.LastApplied);
        Assert.Equal(current, host.Coordinator.RevisionState.Current);
        Assert.False(workspace.CanUndo);
        Assert.Equal(3, host.Coordinator.EventStream.LatestSequence);
    }

    public enum ReplyFault { Disconnect, CancelWait, Reconnect, ReconnectTimeout, ReconnectSocket }

    [Theory]
    [InlineData(ReplyFault.Disconnect)]
    [InlineData(ReplyFault.CancelWait)]
    [InlineData(ReplyFault.Reconnect)]
    [InlineData(ReplyFault.ReconnectTimeout)]
    [InlineData(ReplyFault.ReconnectSocket)]
    public async Task Batch_InterruptedSecondReceiptKeepsIdentityAndNeverDuplicatesEdits(ReplyFault fault)
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        long before = workspace.TopUndoEntryId;
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = CharacterHost(workspace, listener);
        await host.StartAsync(Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        InterruptReply? firstChannel = null;
        int connections = 0;
        Exception? reconnectFailure = fault switch
        {
            ReplyFault.ReconnectTimeout => new TimeoutException("Reconnect timed out."),
            ReplyFault.ReconnectSocket => new SocketException((int)SocketError.ConnectionRefused),
            _ => null
        };
        await using var client = new YukioriCommandClient(_ =>
        {
            if (++connections == 1)
            {
                firstChannel = new InterruptReply(listener.ConnectClient(), fault == ReplyFault.CancelWait ? cancel : null);
                return ValueTask.FromResult<ICommandTransportChannel>(firstChannel);
            }
            if (reconnectFailure is not null)
                throw reconnectFailure;
            return ValueTask.FromResult<ICommandTransportChannel>(listener.ConnectClient());
        }, new YukioriCommandClientOptions
        {
            MaxIdempotentRetryAttempts = fault is ReplyFault.Disconnect or ReplyFault.CancelWait ? 0 : 1
        });
        var doc = (await client.ConnectAsync(host.PrimarySessionToken, Ct)).DocumentId;
        var first = RenameItem(id, "B", "first", new(doc, 0));
        var second = RenameItem(id, "C", "second", new(doc, 1));
        var tail = new CommandBatchItem("query", "character.list", new(doc, 2), CharacterRead);
        IReadOnlyList<CommandBatchResult> results;
        try
        {
            results = await client.SubmitBatchAsync([first, second, tail], cancel.Token);
        }
        finally
        {
            firstChannel!.Release.TrySetResult();
        }

        Assert.True(firstChannel.Interrupted);
        Assert.Equal(["first", "second", "query"], results.Select(r => r.CommandId).ToArray());
        Assert.Equal([first.Target, second.Target, tail.Target], results.Select(r => r.Target).ToArray());
        Assert.Equal(CommandBatchStatus.Succeeded, results[0].Status);
        Assert.Equal(new ProjectRevision(doc, 1), results[0].Receipt!.Revision);
        Assert.False(results[0].Receipt!.ReplayedFromLedger);
        Assert.Equal("C", Assert.Single(workspace.Session!.Objects).Name);
        await using var observer = new YukioriCommandClient(listener.ConnectClient());
        await observer.ConnectAsync(host.PrimarySessionToken, Ct);
        var lookup = await observer.GetReceiptAsync(second.CommandId, Ct);
        Assert.True(lookup.Found);
        var committed = lookup.Receipt!;
        Assert.True(committed.Succeeded);
        Assert.Equal(new ProjectRevision(doc, 2), committed.Revision);
        Assert.Equal(2, host.Coordinator.EventStream.LatestSequence);
        if (fault == ReplyFault.Reconnect)
        {
            Assert.Equal(2, connections);
            Assert.All(results, item => Assert.Equal(CommandBatchStatus.Succeeded, item.Status));
            Assert.Equal(committed.WithReplayFlag(), results[1].Receipt);
            using var payload = JsonDocument.Parse(results[2].Receipt!.ResultJson!);
            Assert.Equal("C", Assert.Single(payload.RootElement.GetProperty("models").EnumerateArray())
                .GetProperty("name").GetString());
        }
        else
        {
            Assert.Equal(reconnectFailure is null ? 1 : 2, connections);
            Assert.Equal(CommandBatchStatus.Indeterminate, results[1].Status);
            Assert.Null(results[1].Receipt);
            if (reconnectFailure is not null)
                Assert.Same(reconnectFailure, results[1].Failure);
            else if (fault == ReplyFault.CancelWait)
                Assert.IsAssignableFrom<OperationCanceledException>(results[1].Failure);
            else
                Assert.Equal(CommandWireErrorCodes.TransportClosed,
                    Assert.IsType<YukioriCommandClientException>(results[1].Failure).ErrorCode);
            Assert.Equal(CommandBatchStatus.NotSubmitted, results[2].Status);
            Assert.False((await observer.GetReceiptAsync(tail.CommandId, Ct)).Found);
        }

        var replay = await observer.SubmitBatchAsync([first, second], Ct);
        Assert.Equal(2, host.Coordinator.EventStream.LatestSequence);
        Assert.Equal(results[0].Receipt!.WithReplayFlag(), replay[0].Receipt);
        Assert.Equal(committed.WithReplayFlag(), replay[1].Receipt);
        var changes = (await observer.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events;
        Assert.Equal(["first", "second"], changes.Select(e => e.CommandId).ToArray());
        Assert.True(workspace.Undo());
        Assert.Equal("B", Assert.Single(workspace.Session.Objects).Name);
        Assert.True(workspace.Undo());
        Assert.Equal("A", Assert.Single(workspace.Session.Objects).Name);
        Assert.Equal(before, workspace.TopUndoEntryId);
    }

    // Read the real hello and first receipt. Intervene only after the second receipt exists.
    private sealed class InterruptReply(ICommandTransportChannel channel, CancellationTokenSource? cancel)
        : ICommandTransportChannel
    {
        private int _frames;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Interrupted { get; private set; }
        public string TransportKind => channel.TransportKind;
        public string EndpointDescription => channel.EndpointDescription;

        public async ValueTask<CommandNdjsonReadResult> ReadFrameAsync(int maxFrameBytes, CancellationToken cancellationToken)
        {
            var result = await channel.ReadFrameAsync(maxFrameBytes, cancellationToken);
            if (result.Status != CommandNdjsonReadStatus.Frame || ++_frames != 3)
                return result;

            Interrupted = true;
            if (cancel is null)
                return CommandNdjsonReadResult.EndOfStream;
            cancel.Cancel();
            await Release.Task.WaitAsync(cancellationToken);
            return result;
        }

        public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> data, int maxFrameBytes, CancellationToken cancellationToken) =>
            channel.WriteFrameAsync(data, maxFrameBytes, cancellationToken);
        public ValueTask CloseAsync(CancellationToken cancellationToken) => channel.CloseAsync(cancellationToken);
        public ValueTask DisposeAsync() => channel.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_MalformedPayloadPreservesCompletedPrefix(bool unpairedSurrogate)
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = CharacterHost(workspace, listener);
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var doc = (await client.ConnectAsync(host.PrimarySessionToken, Ct)).DocumentId;
        var first = RenameItem(id, "B", "first", new(doc, 0));
        var tail = RenameItem(id, "C", "tail", new(doc, 1));
        var malformed = tail with { CommandId = "bad", PayloadJson = unpairedSurrogate ? "\"\ud800\"" : "{" };
        var results = await client.SubmitBatchAsync([first, malformed, tail], Ct);
        Assert.Equal([CommandBatchStatus.Succeeded, CommandBatchStatus.Rejected, CommandBatchStatus.NotSubmitted],
            results.Select(r => r.Status).ToArray());
        Assert.Equal(CommandWireErrorCodes.InvalidPayload,
            Assert.IsType<YukioriCommandClientException>(results[1].Failure).ErrorCode);
        Assert.Equal("B", Assert.Single(workspace.Session!.Objects).Name);
        Assert.Equal(1, host.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task Batch_OversizedReceiptLeavesAppliedRenameIndeterminate()
    {
        using var workspace = CreateWorkspace();
        var id = AddNamedActor(workspace, "A");
        await using var listener = new InMemoryCommandTransportListener();
        await using var host = HostCommandIpcService.CreateForWorkspace(workspace, listener,
            new HostCommandIpcServiceOptions
            {
                DefaultGrantedScopes = CharacterWrite,
                ServerOptions = new CommandIpcServerOptions { MaxFrameBytes = 1024 }
            });
        await host.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var doc = (await client.ConnectAsync(host.PrimarySessionToken, Ct)).DocumentId;
        var name = new string('X', 640);
        var results = await client.SubmitBatchAsync(
            [RenameItem(id, name, "large", new(doc, 0)), RenameItem(id, "C", "tail", new(doc, 1))], Ct);
        Assert.Equal(CommandBatchStatus.Indeterminate, results[0].Status);
        Assert.Equal(CommandWireErrorCodes.FrameTooLarge,
            Assert.IsType<YukioriCommandClientException>(results[0].Failure).ErrorCode);
        Assert.Equal(CommandBatchStatus.NotSubmitted, results[1].Status);
        Assert.Equal(name, Assert.Single(workspace.Session!.Objects).Name);
        Assert.Equal(new ProjectRevision(doc, 1), (await client.PingAsync(Ct)).Revision);
        Assert.Equal(1, host.Coordinator.EventStream.LatestSequence);
    }
}
