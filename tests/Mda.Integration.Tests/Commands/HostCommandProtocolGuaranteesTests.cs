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
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;

namespace Mda.Integration.Tests.Commands;

public sealed class HostCommandProtocolGuaranteesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "mda-p5c-proto-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HostCommandProtocolGuaranteesTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Idempotency_CanonicalEquivalentRetry_ReplaysFrozenReceiptWithoutDoubleMutation()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("idem.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        var firstEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-idem-rename",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            expectedRevision: 1,
            payloadJson: $"{{\"name\":\"Alpha\",\"objectId\":\"{modelId:D}\"}}");

        var equivalentRetry = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-idem-rename",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            expectedRevision: 1,
            payloadJson: $"{{ \"objectId\" : \"{modelId:D}\" , \"name\" : \"Alpha\" }}");

        CommandResultEnvelope first = await coordinator.SubmitAsync(firstEnvelope, Ct);
        CommandResultEnvelope retry = await coordinator.SubmitAsync(equivalentRetry, Ct);

        Assert.True(first.Succeeded, first.Error?.ToString());
        Assert.False(first.ReplayedFromLedger);
        Assert.True(retry.Succeeded);
        Assert.True(retry.ReplayedFromLedger);
        Assert.True(first.HasSameReceiptPayload(retry));
        Assert.Equal(2, coordinator.RevisionState.Revision);
        Assert.Equal(2, coordinator.EventStream.LatestSequence);

        // Exactly one undo step was pushed for the rename (restoring original name in 1 step).
        Assert.True(workspace.Undo());
        WorkspaceSnapshot snap = await ReadSnapshotAsync(host);
        Assert.Equal("idem", Assert.Single(snap.Scene.Models).Name);
    }

    [Fact]
    public async Task Idempotency_ExportRunRetry_ReplaysReceiptWithoutReExecutingRunner()
    {
        var runner = new CountingExportRunner();
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: runner);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        _ = await AddModelAsync(coordinator, WriteTestPmx("idem-exp.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        string destination = Path.Combine(_tempDir, "still.png");

        var env = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-exp-idem",
            ExportCommandHandler.RunCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { mediaKind = "PngImage", destination, startFrame = 0u }));

        CommandResultEnvelope first = await coordinator.SubmitAsync(env, Ct);
        CommandResultEnvelope second = await coordinator.SubmitAsync(env, Ct);

        Assert.True(first.Succeeded, first.Error?.ToString());
        Assert.True(second.Succeeded);
        Assert.True(second.ReplayedFromLedger);
        Assert.True(first.HasSameReceiptPayload(second));
        Assert.Equal(1, runner.InvocationCount);
    }

    [Fact]
    public async Task IdempotencyConflict_SameCommandIdWithDifferentPayload_RejectsWithoutMutation()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("conflict.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        CommandResultEnvelope first = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-dup-id",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "Alpha" })), Ct);
        Assert.True(first.Succeeded);

        CommandResultEnvelope conflicting = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-dup-id",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "Beta" })), Ct);

        Assert.False(conflicting.Succeeded);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflicting.Error!.Code);
        Assert.Equal(2, coordinator.RevisionState.Revision);
        Assert.Equal("Alpha", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task RevisionConflict_StaleRevisionOrWrongDocumentId_RejectsWithoutMutation()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rev-conflict.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        CommandResultEnvelope staleRev = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-stale-rev",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            expectedRevision: 0,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "ShouldNotApply" })), Ct);
        Assert.False(staleRev.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, staleRev.Error!.Code);

        CommandResultEnvelope wrongDoc = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-wrong-doc",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: Guid.NewGuid().ToString("D"),
            expectedRevision: 1,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "ShouldNotApply" })), Ct);
        Assert.False(wrongDoc.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, wrongDoc.Error!.Code);

        Assert.Equal(1, coordinator.RevisionState.Revision);
        Assert.Equal("rev-conflict", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task Authorization_InsufficientScopes_ReturnsUnauthorizedWithoutRevisionAdvanceOrEvent()
    {
        var runner = new CountingExportRunner();
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: runner);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("auth.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        // Read-only caller cannot mutate character.
        CommandResultEnvelope unauthRename = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-unauth-1",
            CharacterCommandHandler.RenameCommand,
            "reader-only",
            CommandScopeSet.Of(CommandDomainScopes.CharacterRead),
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "Denied" })), Ct);
        Assert.False(unauthRename.Succeeded);
        Assert.Equal(CommandErrorCode.Unauthorized, unauthRename.Error!.Code);

        // Character-write caller cannot mutate lighting.
        CommandResultEnvelope unauthLight = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-unauth-2",
            LightingCommandHandler.SettingsSetCommand,
            "char-writer",
            CommandScopeSet.Of(CommandDomainScopes.CharacterWrite),
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { environmentStrength = 1f, exposureEv = 0f })), Ct);
        Assert.False(unauthLight.Succeeded);
        Assert.Equal(CommandErrorCode.Unauthorized, unauthLight.Error!.Code);

        // Scene-read caller cannot invoke export.run.
        CommandResultEnvelope unauthExport = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-unauth-3",
            ExportCommandHandler.RunCommand,
            "scene-reader",
            CommandScopeSet.Of(CommandDomainScopes.SceneRead),
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "no.png") })), Ct);
        Assert.False(unauthExport.Succeeded);
        Assert.Equal(CommandErrorCode.Unauthorized, unauthExport.Error!.Code);

        Assert.Equal(0, runner.InvocationCount);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);
        Assert.Equal("auth", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task Authorization_LeastPrivilegeWorkspaceCapabilities_RequestedPerDomainCommand()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: new CountingExportRunner());
        var spyHost = new CapabilitySpyHostAdapter(innerHost);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(spyHost);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("caps.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        spyHost.ClearRecorded();

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-1", CharacterCommandHandler.ListCommand, "{}");
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-2", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "Scoped" }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceScene],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-3", MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new { objectId = modelId, keyframes = new[] { new { boneName = "root", frame = 0u, translation = new[] { 0f, 0f, 0f } } } }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-4", CameraCommandHandler.SetCommand,
            JsonSerializer.Serialize(new { lookAt = new[] { 0f, 10f, 0f }, angleRadians = new[] { 0f, 0f, 0f }, distance = -40f, fovDegrees = 30f }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-5", LightingCommandHandler.MainSetCommand,
            JsonSerializer.Serialize(new { color = new[] { 0.6f, 0.6f, 0.6f }, direction = new[] { -0.5f, -1f, 0.5f } }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-6", LightingCommandHandler.SettingsSetCommand,
            JsonSerializer.Serialize(new { environmentStrength = 0.5f, exposureEv = 0f }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceLighting, PluginCapabilities.WorkspaceRead],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-7", SceneCommandHandler.SettingsUpdateCommand,
            JsonSerializer.Serialize(new { outlineEnabled = false }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceSettings],
            spyHost.PopLastCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-8", ExportCommandHandler.RunCommand,
            JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "cap.png"), startFrame = 0u }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead],
            spyHost.PopLastCapabilities());
    }

    [Fact]
    public async Task UnknownCommand_ReturnsCommandNotFoundWithoutRevisionAdvanceOrEvent()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        CommandResultEnvelope res = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-unknown",
            "unknown.domain.op",
            "caller-a",
            CommandDomainScopes.All,
            documentId: coordinator.RevisionState.DocumentId,
            payloadJson: "{}"), Ct);

        Assert.False(res.Succeeded);
        Assert.Equal(CommandErrorCode.CommandNotFound, res.Error!.Code);
        Assert.Equal(0, coordinator.RevisionState.Revision);
        Assert.Equal(0, coordinator.EventStream.LatestSequence);
        Assert.Equal(0, coordinator.Ledger.InFlightCount);
        Assert.Equal(0, coordinator.Ledger.CompletedCount);
    }

    [Fact]
    public async Task StrictPayloadValidation_RejectsUnmappedFieldsAndNonFiniteFloatsWithInvalidPayload()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("strict.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        // 1) Unmapped field on empty-payload command
        CommandResultEnvelope extraOnEmpty = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-val-1", CharacterCommandHandler.ListCommand,
            "caller-a", CommandDomainScopes.All, docId, payloadJson: "{\"unexpected\":1}"), Ct);
        Assert.Equal(CommandErrorCode.InvalidPayload, extraOnEmpty.Error!.Code);

        // 2) Unmapped field on typed payload command (JsonUnmappedMemberHandling.Disallow)
        CommandResultEnvelope extraOnTyped = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-val-2", CharacterCommandHandler.RenameCommand,
            "caller-a", CommandDomainScopes.All, docId,
            payloadJson: $"{{\"objectId\":\"{modelId:D}\",\"name\":\"Ok\",\"bogusField\":true}}"), Ct);
        Assert.Equal(CommandErrorCode.InvalidPayload, extraOnTyped.Error!.Code);

        // 3) Valid JSON double 1e39 overflows float32 to +Infinity -> caught by float.IsFinite
        CommandResultEnvelope floatOverflow = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-val-3", CharacterCommandHandler.TransformCommand,
            "caller-a", CommandDomainScopes.All, docId,
            payloadJson: $"{{\"objectId\":\"{modelId:D}\",\"position\":[1e39,0,0]}}"), Ct);
        Assert.Equal(CommandErrorCode.InvalidPayload, floatOverflow.Error!.Code);

        // 4) Zero-length quaternion rejected
        CommandResultEnvelope zeroQuat = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-val-4", CharacterCommandHandler.TransformCommand,
            "caller-a", CommandDomainScopes.All, docId,
            payloadJson: $"{{\"objectId\":\"{modelId:D}\",\"position\":[0,0,0],\"rotation\":[0,0,0,0]}}"), Ct);
        Assert.Equal(CommandErrorCode.InvalidPayload, zeroQuat.Error!.Code);

        // 5) Non-positive scale rejected
        CommandResultEnvelope negScale = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-val-5", CharacterCommandHandler.TransformCommand,
            "caller-a", CommandDomainScopes.All, docId,
            payloadJson: $"{{\"objectId\":\"{modelId:D}\",\"position\":[0,0,0],\"scale\":-1}}"), Ct);
        Assert.Equal(CommandErrorCode.InvalidPayload, negScale.Error!.Code);

        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task CancellationRollback_CancelledAfterSingleUndoCommit_RollsBackExactlyOneUndoStep()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rb-exact.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        await SubmitAndAssertOkAsync(coordinator, docId, "cmd-keep", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "CommittedBefore" }));
        Assert.Equal(2, coordinator.RevisionState.Revision);

        using var cts = new CancellationTokenSource();
        bool armed = true;
        void OnChanged(object? sender, EventArgs e)
        {
            if (armed)
            {
                armed = false;
                cts.Cancel();
            }
        }

        workspace.Changed += OnChanged;
        CommandResultEnvelope cancelled;
        try
        {
            cancelled = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-cancel-after-commit",
                CharacterCommandHandler.RenameCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                expectedRevision: 2,
                payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledTarget" })), cts.Token);
        }
        finally
        {
            workspace.Changed -= OnChanged;
        }

        Assert.False(cancelled.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelled.Error!.Code);
        Assert.Equal(2, coordinator.RevisionState.Revision);
        Assert.Equal(2, coordinator.EventStream.LatestSequence);

        // Exactly 1 step rolled back: name returns to "CommittedBefore", NOT original "rb-exact".
        WorkspaceSnapshot snap = await ReadSnapshotAsync(host);
        Assert.Equal("CommittedBefore", Assert.Single(snap.Scene.Models).Name);
    }

    [Fact]
    public async Task CancellationRollback_CancelledWithoutUndoCommit_PreservesPriorUserEdit()
    {
        using var cancelCts = new CancellationTokenSource();
        var cancelingRunner = new CancelingExportRunner(cancelCts);
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: cancelingRunner);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rb-noop.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docId, "cmd-prior", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "KeepMe" }));

        CommandResultEnvelope cancelledExport = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-cancel-export",
            ExportCommandHandler.RunCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "c.png"), startFrame = 0u })),
            cancelCts.Token);

        Assert.False(cancelledExport.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledExport.Error!.Code);
        Assert.Equal(2, coordinator.RevisionState.Revision);
        Assert.Equal(2, coordinator.EventStream.LatestSequence);

        // Rollback must NOT undo the earlier "KeepMe" edit because export.run committed 0 undo steps.
        Assert.Equal("KeepMe", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task CancellationRollback_DocumentIdChanged_RefusesCrossDocumentUndo()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var mutatingDocHost = new DocumentSwitchSpyHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(mutatingDocHost);

        var revisions = new ProjectRevisionState(mutatingDocHost.DocumentId.ToString("D"), 0);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, revisions);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rb-doc.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        using var cts = new CancellationTokenSource();
        mutatingDocHost.OnAfterWorkspaceEdit = () =>
        {
            // Simulate DocumentId rotating before RollbackAsync executes.
            mutatingDocHost.OverrideDocumentId = Guid.NewGuid();
            cts.Cancel();
        };

        CommandResultEnvelope res = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-doc-changed",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "AfterCommit" })), cts.Token);

        Assert.False(res.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, res.Error!.Code);
        Assert.Equal(0, mutatingDocHost.UndoCalls);
    }

    [Fact]
    public async Task EventStreamResync_RingBufferEvictionAndLateResponseGuard_EnforceSnapshotResync()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        var smallStream = new CommandEventStream(ringBufferCapacity: 3);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host, eventStream: smallStream);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("resync.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        for (int i = 2; i <= 5; i++)
        {
            await SubmitAndAssertOkAsync(coordinator, docId, $"cmd-step-{i}", CharacterCommandHandler.RenameCommand,
                JsonSerializer.Serialize(new { objectId = modelId, name = $"Name-{i}" }));
        }

        // 5 events emitted into ring buffer of capacity 3 -> retained sequences are [3, 4, 5].
        CommandEventReplayResult gap = smallStream.ReadSince(1);
        Assert.True(gap.RequiresSnapshotResync);
        Assert.NotNull(gap.Error);
        Assert.Equal(CommandErrorCode.SnapshotResyncRequired, gap.Error.Code);
        Assert.Equal(3, gap.OldestRetainedSequence);
        Assert.Equal(5, gap.LatestSequence);

        // Caller resyncs via read-only scene.snapshot without mutating revision, then replays retained tail.
        CommandResultEnvelope snap = await SubmitAndAssertOkAsync(coordinator, docId, "cmd-resync-snap", SceneCommandHandler.SnapshotCommand, "{}");
        Assert.Equal(5, snap.Revision!.Value.Revision);
        Assert.Equal(5, smallStream.LatestSequence);

        CommandEventReplayResult tail = smallStream.ReadSince(3);
        Assert.False(tail.RequiresSnapshotResync);
        Assert.Equal([4L, 5L], tail.Events.Select(static e => e.Sequence).ToArray());

        // LateResponseGuard enforces monotonic revision and rejects stale/duplicate/cross-document updates.
        var guard = new LateResponseGuard();
        Assert.Equal(LateResponseDecision.Accepted, guard.TryAccept(snap.Revision!.Value));
        Assert.Equal(LateResponseDecision.RejectedStaleRevision, guard.TryAccept(new ProjectRevision(docId, 3)));
        Assert.Equal(LateResponseDecision.RejectedDuplicateRevision, guard.TryAccept(new ProjectRevision(docId, 5)));

        CommandResultEnvelope switched = await SubmitAndAssertOkAsync(coordinator, docId, "cmd-resync-new", SceneCommandHandler.NewCommand, "{}");
        Assert.Equal(LateResponseDecision.RejectedDocumentMismatch, guard.TryAccept(switched.Revision!.Value));
        guard.ResetForDocument(switched.Revision!.Value.DocumentId, switched.Revision!.Value.Revision);
        Assert.Equal(switched.Revision!.Value, guard.LastApplied);
    }

    // ==================== Helpers ====================

    private EditorProjectWorkspace CreateWorkspace()
        => new(EditorModernRenderEngine.Instance)
        {
            PackageCacheDirectory = Path.Combine(_tempDir, "cache-" + Guid.NewGuid().ToString("N")),
            PhysicsProviderFactory = () => new NoPhysicsProvider()
        };

    private async Task<Guid> AddModelAsync(UnifiedCommandCoordinator coordinator, string pmxPath)
    {
        CommandResultEnvelope res = await SubmitAndAssertOkAsync(
            coordinator,
            coordinator.RevisionState.DocumentId,
            "add-" + Guid.NewGuid().ToString("N"),
            CharacterCommandHandler.AddCommand,
            JsonSerializer.Serialize(new { sourcePath = pmxPath }));
        using JsonDocument doc = JsonDocument.Parse(res.ResultJson!);
        return doc.RootElement.GetProperty("objectId").GetGuid();
    }

    private static async Task<CommandResultEnvelope> SubmitAndAssertOkAsync(
        UnifiedCommandCoordinator coordinator,
        string docId,
        string commandId,
        string commandName,
        string payloadJson)
    {
        CommandResultEnvelope res = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            commandId,
            commandName,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: payloadJson), Ct);
        Assert.True(res.Succeeded, $"{commandName} failed: {res.Error}");
        return res;
    }

    private static Task<WorkspaceSnapshot> ReadSnapshotAsync(ICommandHostAdapter host)
    {
        IWorkspaceService ws = host.CreateScopedWorkspaceService("reader", new HashSet<string>(StringComparer.Ordinal)
        {
            PluginCapabilities.WorkspaceRead
        });
        return ws.GetSnapshotAsync(Ct);
    }

    private string WriteTestPmx(string fileName)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = Path.GetFileNameWithoutExtension(fileName), EnglishName = "", Comment = "", EnglishComment = "",
            Textures = [], Faces = [new(0, 1, 2)],
            Materials =
            [
                new()
                {
                    Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 1,
                    TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
                }
            ],
            Bones =
            [
                new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible }
            ],
            Morphs =
            [
                new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position, PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))] }
            ],
            DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private sealed class CountingExportRunner : IExportCommandRunner
    {
        public int InvocationCount { get; private set; }

        public Task<ExportResult> ExportAsync(
            OutputSettingsDraft draft,
            string? ffmpegPath,
            string? ffprobePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return Task.FromResult(new ExportResult(draft.Request.Plan.FrameCount, 1, "cpu-stub"));
        }
    }

    private sealed class CancelingExportRunner(CancellationTokenSource cts) : IExportCommandRunner
    {
        public Task<ExportResult> ExportAsync(
            OutputSettingsDraft draft,
            string? ffmpegPath,
            string? ffprobePath,
            CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class CapabilitySpyHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        private readonly List<string[]> _recorded = [];

        public Guid DocumentId => inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;

        public void ClearRecorded() => _recorded.Clear();

        public string[] PopLastCapabilities()
        {
            Assert.NotEmpty(_recorded);
            string[] last = _recorded[^1];
            _recorded.Clear();
            return last;
        }

        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
        {
            string[] sorted = capabilities.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            _recorded.Add(sorted);
            return inner.CreateScopedWorkspaceService(callerId, capabilities);
        }

        public Task<bool> UndoAsync(CancellationToken cancellationToken) => inner.UndoAsync(cancellationToken);
        public Task<bool> RedoAsync(CancellationToken cancellationToken) => inner.RedoAsync(cancellationToken);
        public Task<Guid> NewProjectAsync(CancellationToken cancellationToken) => inner.NewProjectAsync(cancellationToken);
        public Task<ExportResult> RunExportAsync(OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);
    }

    private sealed class DocumentSwitchSpyHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        public Guid? OverrideDocumentId { get; set; }
        public Action? OnAfterWorkspaceEdit { get; set; }
        public int UndoCalls { get; private set; }

        public Guid DocumentId => OverrideDocumentId ?? inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;

        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
            => new InterceptingWorkspaceService(inner.CreateScopedWorkspaceService(callerId, capabilities), this);

        public Task<bool> UndoAsync(CancellationToken cancellationToken)
        {
            UndoCalls++;
            return inner.UndoAsync(cancellationToken);
        }

        public Task<bool> RedoAsync(CancellationToken cancellationToken) => inner.RedoAsync(cancellationToken);
        public Task<Guid> NewProjectAsync(CancellationToken cancellationToken) => inner.NewProjectAsync(cancellationToken);
        public Task<ExportResult> RunExportAsync(OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);

        private sealed class InterceptingWorkspaceService(IWorkspaceService innerSvc, DocumentSwitchSpyHostAdapter owner) : IWorkspaceService
        {
            public Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
                => innerSvc.GetSnapshotAsync(cancellationToken);
            public Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
                => innerSvc.GetActorMotionAsync(objectId, cancellationToken);
            public Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken cancellationToken = default)
                => innerSvc.GetSceneTracksAsync(cancellationToken);
            public Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken cancellationToken = default)
                => innerSvc.SeekAsync(frame, runPhysicsPreRoll, cancellationToken);

            public async Task<WorkspaceEditResult> EditAsync(string undoDescription, Func<IWorkspaceTransaction, ValueTask> action, CancellationToken cancellationToken = default)
            {
                WorkspaceEditResult res = await innerSvc.EditAsync(undoDescription, action, cancellationToken).ConfigureAwait(false);
                owner.OnAfterWorkspaceEdit?.Invoke();
                return res;
            }
        }
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }
}
