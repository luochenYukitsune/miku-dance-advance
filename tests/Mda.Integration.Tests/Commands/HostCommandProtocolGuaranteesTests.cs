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
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-2", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "Scoped" }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceScene],
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-3", MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new { objectId = modelId, keyframes = new[] { new { boneName = "root", frame = 0u, translation = new[] { 0f, 0f, 0f } } } }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead],
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-4", CameraCommandHandler.SetCommand,
            JsonSerializer.Serialize(new { lookAt = new[] { 0f, 10f, 0f }, angleRadians = new[] { 0f, 0f, 0f }, distance = -40f, fovDegrees = 30f }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead],
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-5", LightingCommandHandler.MainSetCommand,
            JsonSerializer.Serialize(new { color = new[] { 0.6f, 0.6f, 0.6f }, direction = new[] { -0.5f, -1f, 0.5f } }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead],
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-6", LightingCommandHandler.SettingsSetCommand,
            JsonSerializer.Serialize(new { environmentStrength = 0.5f, exposureEv = 0f }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceLighting, PluginCapabilities.WorkspaceRead],
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-7", SceneCommandHandler.SettingsUpdateCommand,
            JsonSerializer.Serialize(new { outlineEnabled = false }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceSettings],
            spyHost.PopSingleCapabilities());

        await SubmitAndAssertOkAsync(coordinator, docId, "cap-8", ExportCommandHandler.RunCommand,
            JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "cap.png"), startFrame = 0u }));
        Assert.Equal(
            [PluginCapabilities.WorkspaceRead],
            spyHost.PopSingleCapabilities());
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

        // Exactly 1 step rolled back: name returns to "CommittedBefore", NOT original "rb-exact",
        // and the cancelled edit did not pollute the redo stack.
        WorkspaceSnapshot snap = await ReadSnapshotAsync(host);
        Assert.Equal("CommittedBefore", Assert.Single(snap.Scene.Models).Name);
        Assert.False(workspace.CanRedo);

        // Because rollback genuinely succeeded and the lease was abandoned, retrying the same CommandId
        // executes cleanly once and applies "CancelledTarget".
        CommandResultEnvelope retry = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-cancel-after-commit",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            expectedRevision: 2,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledTarget" })), Ct);
        Assert.True(retry.Succeeded, retry.Error?.ToString());
        Assert.False(retry.ReplayedFromLedger);
        Assert.Equal(3, coordinator.RevisionState.Revision);
        Assert.Equal("CancelledTarget", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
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
        Guid originalDocId = workspace.DocumentId;
        string docId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        using var cts = new CancellationTokenSource();
        Guid switchedDocId = Guid.Empty;
        string newDocPmxPath = WriteTestPmx("new-doc.pmx");
        mutatingDocHost.OnAfterWorkspaceEdit = async () =>
        {
            // Switch the real EditorProjectWorkspace to a new document and commit a real edit on it
            // before RollbackAsync runs, exercising EditorWorkspaceCommandHostAdapter.TryRollbackUndoOneStepAsync.
            (switchedDocId, Guid newDocModelId) = await SwitchWorkspaceToNewDocumentWithModelAsync(
                workspace,
                innerHost,
                newDocPmxPath,
                "new-doc-editor");
            workspace.Edit(edit => edit.Composition.SetObjectMetadata(newDocModelId, "NewDocEdited", ModelRole.Character));
            cts.Cancel();
        };

        var docChangedEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-doc-changed",
            CharacterCommandHandler.RenameCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "AfterCommit" }));

        CommandResultEnvelope res = await coordinator.SubmitAsync(docChangedEnvelope, cts.Token);

        // The command already committed on the original document and rollback was refused to protect
        // the new document; coordinator must NOT falsely report rollback or abandon the idempotency lease.
        Assert.True(res.Succeeded, res.Error?.ToString());
        Assert.Equal(revBefore + 1, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore + 1, coordinator.EventStream.LatestSequence);

        Assert.NotEqual(Guid.Empty, switchedDocId);
        Assert.NotEqual(originalDocId, switchedDocId);
        Assert.Equal(switchedDocId, workspace.DocumentId);
        Assert.Equal(1, mutatingDocHost.RollbackUndoCalls);
        Assert.Equal(0, mutatingDocHost.RollbackRedoCalls);
        Assert.Equal(originalDocId, mutatingDocHost.LastRollbackExpectedDocumentId);
        Assert.Equal(CommandHostRollbackStatus.SkippedDocumentChanged, mutatingDocHost.LastRollbackUndoStatus);

        // Retrying the same CommandId replays the frozen receipt without touching the new document.
        CommandResultEnvelope replay = await coordinator.SubmitAsync(docChangedEnvelope, Ct);
        Assert.True(replay.Succeeded);
        Assert.True(replay.ReplayedFromLedger);
        Assert.True(res.HasSameReceiptPayload(replay));

        // The real edit committed on the new document must remain intact and still undoable.
        Assert.True(workspace.CanUndo);
        WorkspaceSnapshot newDocSnap = await ReadSnapshotAsync(innerHost);
        Assert.Equal("NewDocEdited", Assert.Single(newDocSnap.Scene.Models).Name);

        Assert.True(workspace.Undo());
        WorkspaceSnapshot afterNewDocUndo = await ReadSnapshotAsync(innerHost);
        Assert.Equal("new-doc", Assert.Single(afterNewDocUndo.Scene.Models).Name);
    }

    [Fact]
    public async Task CancellationRollback_DocumentIdChanged_RefusesCrossDocumentRedo()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var mutatingDocHost = new DocumentSwitchSpyHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(mutatingDocHost);

        var revisions = new ProjectRevisionState(mutatingDocHost.DocumentId.ToString("D"), 0);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, revisions);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rb-doc-redo.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docId, "rb-doc-redo-prep", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "Prepared" }));

        Guid originalDocId = workspace.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        using var cts = new CancellationTokenSource();
        Guid switchedDocId = Guid.Empty;
        string newDocPmxPath = WriteTestPmx("new-doc-redo.pmx");
        mutatingDocHost.OnAfterUndo = async () =>
        {
            // Switch the real EditorProjectWorkspace to a new document with live Undo and Redo entries
            // before RollbackAsync runs, exercising EditorWorkspaceCommandHostAdapter.TryRollbackRedoOneStepAsync.
            (switchedDocId, Guid newDocModelId) = await SwitchWorkspaceToNewDocumentWithModelAsync(
                workspace,
                innerHost,
                newDocPmxPath,
                "new-doc-redo-editor");
            workspace.Edit(edit => edit.Composition.SetObjectMetadata(newDocModelId, "NewDocStep2", ModelRole.Character));
            Assert.True(workspace.Undo());
            cts.Cancel();
        };

        var docChangedRedoEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-doc-changed-redo",
            SceneCommandHandler.UndoCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: "{}");

        CommandResultEnvelope res = await coordinator.SubmitAsync(docChangedRedoEnvelope, cts.Token);

        // Undo already committed on the original document and cross-document redo rollback was refused;
        // coordinator commits the applied outcome and freezes the receipt against duplicate retry.
        Assert.True(res.Succeeded, res.Error?.ToString());
        Assert.Equal(revBefore + 1, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore + 1, coordinator.EventStream.LatestSequence);

        Assert.NotEqual(Guid.Empty, switchedDocId);
        Assert.NotEqual(originalDocId, switchedDocId);
        Assert.Equal(switchedDocId, workspace.DocumentId);
        Assert.Equal(0, mutatingDocHost.RollbackUndoCalls);
        Assert.Equal(1, mutatingDocHost.RollbackRedoCalls);
        Assert.Equal(originalDocId, mutatingDocHost.LastRollbackExpectedDocumentId);
        Assert.Equal(CommandHostRollbackStatus.SkippedDocumentChanged, mutatingDocHost.LastRollbackRedoStatus);

        CommandResultEnvelope replay = await coordinator.SubmitAsync(docChangedRedoEnvelope, Ct);
        Assert.True(replay.Succeeded);
        Assert.True(replay.ReplayedFromLedger);
        Assert.True(res.HasSameReceiptPayload(replay));

        // Neither the new document's applied edit nor its pending redo step may be touched by cross-document rollback.
        Assert.True(workspace.CanUndo);
        Assert.True(workspace.CanRedo);
        WorkspaceSnapshot newDocSnap = await ReadSnapshotAsync(innerHost);
        Assert.Equal("new-doc-redo", Assert.Single(newDocSnap.Scene.Models).Name);

        Assert.True(workspace.Redo());
        WorkspaceSnapshot afterNewDocRedo = await ReadSnapshotAsync(innerHost);
        Assert.Equal("NewDocStep2", Assert.Single(afterNewDocRedo.Scene.Models).Name);
    }

    [Fact]
    public async Task CancellationRollback_ZeroStepNoOpEditAfterPreExistingAndUiEdits_NeverUndoesPriorEdit()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);

        // 1) Pre-existing plugin edit BEFORE HostCommandDispatcher is constructed (advances pluginEditRevision > 0).
        IWorkspaceService preService = host.CreateScopedWorkspaceService("pre-existing-plugin", CommandDomainScopes.CharacterWriteCapabilities);
        Guid modelId = Guid.Empty;
        WorkspaceEditResult preAdd = await preService.EditAsync(
            "Pre-existing plugin add",
            async tx =>
            {
                ModelSnapshot added = await tx.AddModelAsync(new WorkspaceAddModelRequest(WriteTestPmx("pre-edit.pmx")), Ct);
                modelId = added.ObjectId;
            },
            Ct);
        Assert.True(preAdd.Succeeded);
        Assert.True(preAdd.Revision > 0);

        // 2) External UI edit directly on EditorProjectWorkspace (pushes another Undo step outside command pipeline).
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(modelId, "UiEditedName", ModelRole.Character));
        Assert.Equal("UiEditedName", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        // 3) Create dispatcher AFTER pre-existing and UI edits, with a custom command that performs a 0-step no-op EditAsync then cancels.
        using var cts = new CancellationTokenSource();
        var noopHandler = new CustomCommandHandler([
            new HostCommandRegistration(
                "test.noop.edit",
                CommandDomainScopes.SceneWrite,
                async (ctx, exec, ct) =>
                {
                    await exec.ExecuteWorkspaceEditAsync(
                        ctx.Envelope.CallerId,
                        CommandDomainScopes.ReadOnlyCapabilities,
                        "No-op workspace edit",
                        _ => ValueTask.FromResult(true),
                        ct);
                    cts.Cancel();
                    return new CommandTargetOutcome("{\"noop\":true}");
                })
        ]);
        var handlers = HostCommandDispatcher.CreateDefaultHandlers().Append(noopHandler).ToArray();
        var dispatcher = new HostCommandDispatcher(host, handlers);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(host.DocumentId.ToString("D"), 0));

        CommandResultEnvelope cancelled = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-noop-cancel",
            "test.noop.edit",
            "caller-a",
            CommandDomainScopes.All,
            documentId: coordinator.RevisionState.DocumentId,
            payloadJson: "{}"), cts.Token);

        Assert.False(cancelled.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelled.Error!.Code);
        Assert.Equal(0, coordinator.RevisionState.Revision);
        Assert.Equal(0, coordinator.EventStream.LatestSequence);

        // The 0-step no-op EditAsync must NOT have undone the user's prior UI edit!
        Assert.Equal("UiEditedName", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        // And the Undo stack still has the user's UI edit at the top (1 Undo restores "pre-edit").
        Assert.True(workspace.Undo());
        Assert.Equal("pre-edit", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task CancellationRollback_AfterSceneUndoSceneNewAndPriorRollback_RollsBackExactlyOneStep()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        // Wrap in a resetting-revision adapter that resets Revision to 0 on NewProject and decrements on Undo/rollback,
        // proving HostCommandDispatcher never relies on a stale cross-command high-water mark.
        var host = new ResettingRevisionHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(host);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(host.DocumentId.ToString("D"), 0));

        // Build up revision > 2 on document A.
        Guid modelA = await AddModelAsync(coordinator, WriteTestPmx("doc-a.pmx"));
        string docA = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docA, "a-rename-1", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelA, name = "Step1" }));
        await SubmitAndAssertOkAsync(coordinator, docA, "a-rename-2", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelA, name = "Step2" }));

        // 1) scene.undo decrements revision -> next real edit cancelled must roll back 1 step.
        await SubmitAndAssertOkAsync(coordinator, docA, "a-undo-1", SceneCommandHandler.UndoCommand, "{}");
        Assert.Equal("Step1", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        CommandResultEnvelope cancelAfterUndo = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docA, "a-cancel-after-undo",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelA, name = "ShouldUndoAfterSceneUndo" }));
        Assert.Equal(CommandErrorCode.Cancelled, cancelAfterUndo.Error!.Code);
        Assert.Equal("Step1", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        // 2) Retry another edit right after cancellation rollback -> if cancelled again, still rolls back 1 step.
        CommandResultEnvelope cancelAfterRollbackRetry = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docA, "a-cancel-after-rollback",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelA, name = "ShouldUndoOnRetry" }));
        Assert.Equal(CommandErrorCode.Cancelled, cancelAfterRollbackRetry.Error!.Code);
        Assert.Equal("Step1", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        // 3) scene.new switches to document B and resets revision to 0 (below old high-water mark 3).
        CommandResultEnvelope newDocRes = await SubmitAndAssertOkAsync(coordinator, docA, "switch-doc-b", SceneCommandHandler.NewCommand, "{}");
        string docB = newDocRes.Revision!.Value.DocumentId;
        Assert.NotEqual(docA, docB);
        Assert.Equal(0, host.CurrentSyntheticRevision);

        Guid modelB = await AddModelAsync(coordinator, WriteTestPmx("doc-b.pmx"));
        // Revision on doc B is now 1 (still <= old doc A high-water mark 3); a cancelled rename MUST roll back 1 step.
        CommandResultEnvelope cancelOnDocB = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docB, "b-cancel-rename",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelB, name = "ShouldUndoOnDocB" }));
        Assert.Equal(CommandErrorCode.Cancelled, cancelOnDocB.Error!.Code);
        Assert.Equal("doc-b", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task CancellationRollback_SceneUndoAndRedoCancelledAfterApply_RestoresPriorHistoryState()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("undo-rb.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docId, "ur-rename", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "AfterRename" }));
        long revBeforeUndoCancel = coordinator.RevisionState.Revision;

        // Cancel scene.undo right after Undo applies -> RollbackAsync must execute RedoOneStep, restoring "AfterRename".
        CommandResultEnvelope cancelledUndo = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "ur-cancel-undo", SceneCommandHandler.UndoCommand, "{}");
        Assert.False(cancelledUndo.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledUndo.Error!.Code);
        Assert.Equal(revBeforeUndoCancel, coordinator.RevisionState.Revision);
        Assert.Equal("AfterRename", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        // Perform a real scene.undo so redo stack has 1 entry, then cancel scene.redo -> RollbackAsync executes UndoOneStep.
        await SubmitAndAssertOkAsync(coordinator, docId, "ur-real-undo", SceneCommandHandler.UndoCommand, "{}");
        Assert.Equal("undo-rb", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        long revBeforeRedoCancel = coordinator.RevisionState.Revision;

        CommandResultEnvelope cancelledRedo = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "ur-cancel-redo", SceneCommandHandler.RedoCommand, "{}");
        Assert.False(cancelledRedo.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledRedo.Error!.Code);
        Assert.Equal(revBeforeRedoCancel, coordinator.RevisionState.Revision);
        Assert.Equal("undo-rb", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task Authorization_SecondLayerUnauthorizedAccessInsideEditAsync_MapsToUnauthorized()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var swallowingHost = new SwallowingEditHostAdapter(innerHost);

        var handler = new CustomCommandHandler([
            new HostCommandRegistration(
                "test.underprivileged.edit",
                CommandDomainScopes.SceneWrite,
                async (ctx, exec, ct) =>
                {
                    await exec.ExecuteWorkspaceEditAsync(
                        ctx.Envelope.CallerId,
                        CommandDomainScopes.ReadOnlyCapabilities,
                        "Underprivileged write",
                        tx =>
                        {
                            // Requires WorkspaceLighting; ReadOnlyCapabilities throws UnauthorizedAccessException.
                            tx.SetLightingSettings(1f, 0f);
                            return ValueTask.FromResult(true);
                        },
                        ct);
                    return new CommandTargetOutcome("{}");
                })
        ]);

        // Test both real adapter (EditAsync rethrows UnauthorizedAccessException) and swallowing adapter (EditAsync converts to Succeeded=false).
        foreach (ICommandHostAdapter adapter in new ICommandHostAdapter[] { innerHost, swallowingHost })
        {
            var dispatcher = new HostCommandDispatcher(adapter, [handler]);
            using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(adapter.DocumentId.ToString("D"), 0));

            CommandResultEnvelope res = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-unauth-layer2",
                "test.underprivileged.edit",
                "caller-a",
                CommandDomainScopes.All,
                documentId: coordinator.RevisionState.DocumentId,
                payloadJson: "{}"), Ct);

            Assert.False(res.Succeeded);
            Assert.Equal(CommandErrorCode.Unauthorized, res.Error!.Code);
            Assert.Equal(0, coordinator.RevisionState.Revision);
            Assert.Equal(0, coordinator.EventStream.LatestSequence);
        }
    }

    [Fact]
    public async Task RollbackFailure_WhenHostRollbackReturnsFailed_ReportsRollbackErrorInDetails()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var failingRollbackHost = new FailingRollbackHostAdapter(innerHost);

        // Include a custom command that commits 1 edit then throws before returning an outcome,
        // exercising both post-commit rollback failure (no false rollback) and mid-command failure + rollback failure.
        var midFaultHandler = new CustomCommandHandler([
            new HostCommandRegistration(
                "test.commit.then.throw",
                CommandDomainScopes.SceneWrite,
                async (ctx, exec, ct) =>
                {
                    await exec.ExecuteWorkspaceEditAsync(
                        ctx.Envelope.CallerId,
                        CommandDomainScopes.SceneSettingsCapabilities,
                        "Partial edit before throw",
                        tx =>
                        {
                            tx.UpdateProjectSettings(new ProjectSettingsUpdate(OutlineEnabled: false));
                            return ValueTask.FromResult(true);
                        },
                        ct);
                    throw new InvalidOperationException("post-edit fault");
                })
        ]);
        var handlers = HostCommandDispatcher.CreateDefaultHandlers().Append(midFaultHandler).ToArray();
        var dispatcher = new HostCommandDispatcher(failingRollbackHost, handlers);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(failingRollbackHost.DocumentId.ToString("D"), 0));

        string secondPmx = WriteTestPmx("rb-fail-add.pmx");
        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rb-fail.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        // 1) Post-commit cancellation where rollback fails: mutation ("WillFailRollback") IS live in workspace,
        //    so coordinator commits the applied outcome honestly instead of false rollback.
        string renamePayload = JsonSerializer.Serialize(new { objectId = modelId, name = "WillFailRollback" });
        CommandResultEnvelope res = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "cmd-rb-fail",
            CharacterCommandHandler.RenameCommand,
            renamePayload);

        Assert.True(res.Succeeded, res.Error?.ToString());
        Assert.Equal(2, coordinator.RevisionState.Revision);
        Assert.Equal(2, coordinator.EventStream.LatestSequence);
        Assert.Equal("WillFailRollback", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);

        // Retrying the same CommandId after failed rollback replays the frozen receipt (zero duplicate execution).
        string addPayload = JsonSerializer.Serialize(new { sourcePath = secondPmx });
        CommandResultEnvelope addRes = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "cmd-rb-fail-add",
            CharacterCommandHandler.AddCommand,
            addPayload);
        Assert.True(addRes.Succeeded, addRes.Error?.ToString());
        Assert.Equal(2, (await ReadSnapshotAsync(innerHost)).Scene.Models.Count);

        CommandResultEnvelope addRetry = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-rb-fail-add",
            CharacterCommandHandler.AddCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: addPayload), Ct);
        Assert.True(addRetry.Succeeded);
        Assert.True(addRetry.ReplayedFromLedger);
        Assert.True(addRes.HasSameReceiptPayload(addRetry));
        Assert.Equal(2, (await ReadSnapshotAsync(innerHost)).Scene.Models.Count);

        // 2) Mid-command throw where rollback also fails: must honestly report rollback failed in message & details
        //    and freeze receipt so retry does not re-execute on top of un-rolled-back state.
        var midFaultEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-rb-fail-mid",
            "test.commit.then.throw",
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: "{}");
        CommandResultEnvelope midFault = await coordinator.SubmitAsync(midFaultEnvelope, Ct);
        Assert.False(midFault.Succeeded);
        Assert.Equal(CommandErrorCode.ExecutionFailed, midFault.Error!.Code);
        Assert.Contains("rollback failed", midFault.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("and was rolled back", midFault.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(midFault.Error.Details);
        Assert.Contains("Failed to roll back command 'cmd-rb-fail-mid'", midFault.Error.Details, StringComparison.Ordinal);
        Assert.False((await ReadSnapshotAsync(innerHost)).Settings.OutlineEnabled);

        CommandResultEnvelope midFaultRetry = await coordinator.SubmitAsync(midFaultEnvelope, Ct);
        Assert.False(midFaultRetry.Succeeded);
        Assert.True(midFaultRetry.ReplayedFromLedger);
        Assert.True(midFault.HasSameReceiptPayload(midFaultRetry));
    }

    [Fact]
    public async Task HostCommandExecution_MultipleRollbackStepsInSingleCommand_EnforcesSingleStepInvariant()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        var multiStepHandler = new CustomCommandHandler([
            new HostCommandRegistration(
                "test.multi.step",
                CommandDomainScopes.SceneWrite,
                async (ctx, exec, ct) =>
                {
                    await exec.ExecuteWorkspaceEditAsync(
                        ctx.Envelope.CallerId,
                        CommandDomainScopes.SceneSettingsCapabilities,
                        "Step 1",
                        tx =>
                        {
                            tx.UpdateProjectSettings(new ProjectSettingsUpdate(OutlineEnabled: false));
                            return ValueTask.FromResult(true);
                        },
                        ct);
                    await exec.ExecuteWorkspaceEditAsync(
                        ctx.Envelope.CallerId,
                        CommandDomainScopes.SceneSettingsCapabilities,
                        "Step 2",
                        tx =>
                        {
                            tx.UpdateProjectSettings(new ProjectSettingsUpdate(GroundEnabled: false));
                            return ValueTask.FromResult(true);
                        },
                        ct);
                    return new CommandTargetOutcome("{}");
                })
        ]);

        var handlers = HostCommandDispatcher.CreateDefaultHandlers().Append(multiStepHandler).ToArray();
        var dispatcher = new HostCommandDispatcher(host, handlers);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(host.DocumentId.ToString("D"), 0));

        _ = await AddModelAsync(coordinator, WriteTestPmx("multi-step.pmx"));
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;
        WorkspaceSnapshot snapBefore = await ReadSnapshotAsync(host);
        Assert.True(snapBefore.Settings.OutlineEnabled);
        Assert.True(snapBefore.Settings.GroundEnabled);

        CommandResultEnvelope res = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-multi-step",
            "test.multi.step",
            "caller-a",
            CommandDomainScopes.All,
            documentId: coordinator.RevisionState.DocumentId,
            payloadJson: "{}"), Ct);

        Assert.False(res.Succeeded);
        Assert.Equal(CommandErrorCode.ExecutionFailed, res.Error!.Code);
        Assert.NotNull(res.Error.Details);
        Assert.Contains("multiple workspace rollback steps", res.Error.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("rollback error:", res.Error.Details, StringComparison.Ordinal);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        // ExecuteWorkspaceEditAsync pre-validates RollbackKind before step 2 executes, so step 2 never
        // mutates GroundEnabled and single-step RollbackAsync cleanly rolls back step 1 (OutlineEnabled).
        WorkspaceSnapshot snapAfter = await ReadSnapshotAsync(host);
        Assert.True(snapAfter.Settings.GroundEnabled);
        Assert.True(snapAfter.Settings.OutlineEnabled);
        Assert.True(workspace.CanUndo);
    }

    [Fact]
    public void HostCommandDispatcher_Constructor_RejectsNullRegistrationsAndDelegates()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);

        Assert.Throws<ArgumentException>(() => new HostCommandDispatcher(host, [new CustomCommandHandler(null!)]));
        Assert.Throws<ArgumentException>(() => new HostCommandDispatcher(host, [new CustomCommandHandler([null!])]));
        Assert.Throws<ArgumentException>(() => new HostCommandDispatcher(host, [
            new CustomCommandHandler([new HostCommandRegistration("test.null.exec", CommandDomainScopes.SceneRead, null!)])
        ]));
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

    [Fact]
    public async Task SceneNew_IrreversibleCommitBoundary_CommitsSwitchDocumentOnPostApplyCancelAndRejectsPreCancel()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("scene-new-boundary.pmx"));
        Guid originalDocGuid = workspace.DocumentId;
        string originalDocId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        // 1) Pre-apply cancellation (arriving while marshaled to the UI thread before _workspace.New() executes)
        //    must abort cleanly without resetting the workspace document or history.
        using (var preCancelCts = new CancellationTokenSource())
        {
            bool cancelledBeforeNew = false;
            workspace.UiThreadMarshaler = async work =>
            {
                if (!cancelledBeforeNew)
                {
                    cancelledBeforeNew = true;
                    preCancelCts.Cancel();
                }

                await work().ConfigureAwait(false);
            };

            try
            {
                CommandResultEnvelope preCancelled = await coordinator.SubmitAsync(new CommandEnvelope(
                    CommandProtocolVersion.V1,
                    "cmd-scene-new-precancel",
                    SceneCommandHandler.NewCommand,
                    "caller-a",
                    CommandDomainScopes.All,
                    documentId: originalDocId,
                    payloadJson: "{}"), preCancelCts.Token);

                Assert.False(preCancelled.Succeeded);
                Assert.Equal(CommandErrorCode.Cancelled, preCancelled.Error!.Code);
                Assert.Equal(originalDocGuid, workspace.DocumentId);
                Assert.Equal(originalDocId, coordinator.RevisionState.DocumentId);
                Assert.Equal(revBefore, coordinator.RevisionState.Revision);
                Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);
                Assert.True(workspace.CanUndo);
            }
            finally
            {
                workspace.UiThreadMarshaler = null;
            }
        }

        Assert.Equal(modelId, Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).ObjectId);

        // 2) Post-apply cancellation (firing during _workspace.New()'s Changed notification after the workspace
        //    has irreversibly switched documents and cleared history) MUST commit SwitchDocument atomically
        //    so workspace, coordinator RevisionState, ledger receipt, and event stream never desync.
        var observedEvents = new List<CommandEvent>();
        using IDisposable sub = coordinator.EventStream.Subscribe(observedEvents.Add);

        CommandResultEnvelope postApplyResult = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace,
            coordinator,
            originalDocId,
            "cmd-scene-new-postapply-cancel",
            SceneCommandHandler.NewCommand,
            "{}");

        Guid switchedDocGuid = workspace.DocumentId;
        string switchedDocId = switchedDocGuid.ToString("D");

        Assert.NotEqual(originalDocGuid, switchedDocGuid);
        Assert.True(postApplyResult.Succeeded, postApplyResult.Error?.ToString());
        Assert.Equal(new ProjectRevision(switchedDocId, 0), postApplyResult.Revision);
        Assert.Equal(new ProjectRevision(switchedDocId, 0), coordinator.RevisionState.Current);
        Assert.False(workspace.CanUndo);
        Assert.False(workspace.CanRedo);

        CommandEvent switchEvt = Assert.Single(observedEvents);
        Assert.Equal(RevisionMutationKind.SwitchDocument, switchEvt.MutationKind);
        Assert.Equal(new ProjectRevision(switchedDocId, 0), switchEvt.Revision);

        // Stale commands targeting the old document are rejected while commands targeting the new document succeed.
        CommandResultEnvelope staleDocRes = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-stale-after-new",
            SceneCommandHandler.SnapshotCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: originalDocId,
            payloadJson: "{}"), Ct);
        Assert.False(staleDocRes.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, staleDocRes.Error!.Code);

        CommandResultEnvelope freshDocSnap = await SubmitAndAssertOkAsync(
            coordinator, switchedDocId, "cmd-fresh-after-new", SceneCommandHandler.SnapshotCommand, "{}");
        Assert.Equal(new ProjectRevision(switchedDocId, 0), freshDocSnap.Revision);
    }

    [Fact]
    public async Task CancellationRollback_InterveningSameDocumentEditBeforeRollback_PreservesSubsequentEditInBothDirections()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var spyHost = new DocumentSwitchSpyHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(spyHost);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(spyHost.DocumentId.ToString("D"), 0));

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("same-doc-interleave.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        await SubmitAndAssertOkAsync(coordinator, docId, "sd-base", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "BaseName" }));

        // Direction 1A: Command EditAsync commits -> intervening UI edit commits on the SAME document -> cancel.
        // Rollback MUST detect the changed top-of-undo entry and skip _workspace.Undo(), preserving the UI edit.
        // Because the command's edit stayed committed in history (not rolled back), coordinator commits the applied
        // outcome honestly so retrying the same CommandId never double-mutates the workspace.
        using (var cts = new CancellationTokenSource())
        {
            spyHost.OnAfterWorkspaceEdit = () =>
            {
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(modelId, "SubsequentUiEdit", ModelRole.Character));
                cts.Cancel();
                return Task.CompletedTask;
            };

            var dir1AEnvelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-interleave-ui-edit",
                CharacterCommandHandler.RenameCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledCmdEdit" }));

            CommandResultEnvelope result = await coordinator.SubmitAsync(dir1AEnvelope, cts.Token);

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.Equal(CommandHostRollbackStatus.SkippedHistoryChanged, spyHost.LastRollbackUndoStatus);
            Assert.Equal("SubsequentUiEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);

            CommandResultEnvelope retry = await coordinator.SubmitAsync(dir1AEnvelope, Ct);
            Assert.True(retry.Succeeded);
            Assert.True(retry.ReplayedFromLedger);
            Assert.Equal("SubsequentUiEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        }

        // Direction 1B: Command EditAsync commits -> intervening plugin EditAsync commits on the SAME document -> cancel.
        using (var cts = new CancellationTokenSource())
        {
            spyHost.OnAfterWorkspaceEdit = async () =>
            {
                IWorkspaceService otherPlugin = innerHost.CreateScopedWorkspaceService(
                    "other-plugin", CommandDomainScopes.CharacterWriteCapabilities);
                WorkspaceEditResult otherRes = await otherPlugin.EditAsync(
                    "Other plugin rename",
                    tx =>
                    {
                        tx.RenameModel(modelId, "SubsequentPluginEdit");
                        return ValueTask.CompletedTask;
                    },
                    Ct);
                Assert.True(otherRes.Succeeded);
                cts.Cancel();
            };

            var dir1BEnvelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-interleave-plugin-edit",
                CharacterCommandHandler.RenameCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledCmdEdit2" }));

            CommandResultEnvelope result = await coordinator.SubmitAsync(dir1BEnvelope, cts.Token);

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.Equal(CommandHostRollbackStatus.SkippedHistoryChanged, spyHost.LastRollbackUndoStatus);
            Assert.Equal("SubsequentPluginEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);

            CommandResultEnvelope retry = await coordinator.SubmitAsync(dir1BEnvelope, Ct);
            Assert.True(retry.Succeeded);
            Assert.True(retry.ReplayedFromLedger);
            Assert.Equal("SubsequentPluginEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        }

        // Direction 2: scene.undo commits -> intervening edit + undo on the SAME document replaces the redo stack top -> cancel.
        // Rollback (RedoOneStep) MUST verify the top-of-redo entry and refuse to replay the unrelated branch edit.
        using (var cts = new CancellationTokenSource())
        {
            spyHost.OnAfterUndo = () =>
            {
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(modelId, "UnrelatedRedoBranch", ModelRole.Character));
                Assert.True(workspace.Undo());
                cts.Cancel();
                return Task.CompletedTask;
            };

            var dir2Envelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-interleave-undo-redo-rb",
                SceneCommandHandler.UndoCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: "{}");

            CommandResultEnvelope result = await coordinator.SubmitAsync(dir2Envelope, cts.Token);

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.Equal(CommandHostRollbackStatus.SkippedHistoryChanged, spyHost.LastRollbackRedoStatus);
            Assert.Equal("CancelledCmdEdit2", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
            Assert.True(workspace.CanRedo);

            CommandResultEnvelope retry = await coordinator.SubmitAsync(dir2Envelope, Ct);
            Assert.True(retry.Succeeded);
            Assert.True(retry.ReplayedFromLedger);
            Assert.Equal("CancelledCmdEdit2", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        }

        // Direction 3: scene.redo commits ("UnrelatedRedoBranch") -> intervening UI edit commits on the SAME document -> cancel.
        // Rollback (UndoOneStep) MUST verify the top-of-undo entry and preserve "PostRedoUiEdit".
        using (var cts = new CancellationTokenSource())
        {
            spyHost.OnAfterRedo = () =>
            {
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(modelId, "PostRedoUiEdit", ModelRole.Character));
                cts.Cancel();
                return Task.CompletedTask;
            };

            var dir3Envelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-interleave-redo-undo-rb",
                SceneCommandHandler.RedoCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: "{}");

            CommandResultEnvelope result = await coordinator.SubmitAsync(dir3Envelope, cts.Token);

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.Equal(CommandHostRollbackStatus.SkippedHistoryChanged, spyHost.LastRollbackUndoStatus);
            Assert.Equal("PostRedoUiEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);

            CommandResultEnvelope retry = await coordinator.SubmitAsync(dir3Envelope, Ct);
            Assert.True(retry.Succeeded);
            Assert.True(retry.ReplayedFromLedger);
            Assert.Equal("PostRedoUiEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        }

        // Direction 4 (observable non-idempotent add): character.add commits -> intervening UI edit -> cancel.
        // Retrying the same CommandId MUST NOT add a duplicate model to the workspace.
        using (var cts = new CancellationTokenSource())
        {
            string extraPmx = WriteTestPmx("interleave-add-once.pmx");
            spyHost.OnAfterWorkspaceEdit = () =>
            {
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(modelId, "PreservedAfterAdd", ModelRole.Character));
                cts.Cancel();
                return Task.CompletedTask;
            };

            var addEnvelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-interleave-add-once",
                CharacterCommandHandler.AddCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: JsonSerializer.Serialize(new { sourcePath = extraPmx }));

            CommandResultEnvelope addRes = await coordinator.SubmitAsync(addEnvelope, cts.Token);
            Assert.True(addRes.Succeeded, addRes.Error?.ToString());
            Assert.Equal(CommandHostRollbackStatus.SkippedHistoryChanged, spyHost.LastRollbackUndoStatus);
            Assert.Equal(2, (await ReadSnapshotAsync(innerHost)).Scene.Models.Count);

            CommandResultEnvelope addRetry = await coordinator.SubmitAsync(addEnvelope, Ct);
            Assert.True(addRetry.Succeeded);
            Assert.True(addRetry.ReplayedFromLedger);
            Assert.Equal(2, (await ReadSnapshotAsync(innerHost)).Scene.Models.Count);
            Assert.Contains((await ReadSnapshotAsync(innerHost)).Scene.Models, m => m.ObjectId == modelId && m.Name == "PreservedAfterAdd");
        }
    }

    [Fact]
    public async Task AtomicEditBaseline_DocumentSwitchedBeforeEditRunsOnUiThread_RejectsBeforeMutationWithoutTouchingNewDocument()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        _ = await AddModelAsync(coordinator, WriteTestPmx("atomic-doc-a.pmx"));
        Guid docAGuid = workspace.DocumentId;
        string docAId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        string docBPmxPath = WriteTestPmx("atomic-doc-b.pmx");
        Guid docBGuid = Guid.Empty;
        int uiDispatches = 0;

        // Intercept the SINGLE UI-owner dispatch of scene.settings.update: switch the workspace to document B
        // right before EditAsync's transaction callback runs on the UI owner thread.
        workspace.UiThreadMarshaler = async work =>
        {
            int dispatchIndex = Interlocked.Increment(ref uiDispatches);
            if (dispatchIndex == 1)
            {
                workspace.New();
                docBGuid = workspace.DocumentId;
                SceneAnimationModelAsset asset = EditorProjectWorkspace.LoadModelAsset(docBPmxPath, Ct);
                Guid docBModelId = workspace.AddModel(docBPmxPath, asset, ModelRole.Character);
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(docBModelId, "DocBIntact", ModelRole.Character));
            }

            await work().ConfigureAwait(false);
        };

        CommandResultEnvelope rejected;
        try
        {
            // scene.settings.update is document-agnostic (does not require an objectId from doc A),
            // so without an atomic DocumentId check inside EditAsync it would corrupt doc B's settings.
            rejected = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-atomic-doc-switch",
                SceneCommandHandler.SettingsUpdateCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docAId,
                payloadJson: JsonSerializer.Serialize(new { outlineEnabled = false })), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        // Exactly 1 UI dispatch occurred (no separate pre-edit probe dispatch).
        Assert.Equal(1, uiDispatches);
        Assert.NotEqual(Guid.Empty, docBGuid);
        Assert.NotEqual(docAGuid, docBGuid);
        Assert.Equal(docBGuid, workspace.DocumentId);

        Assert.False(rejected.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, rejected.Error!.Code);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        // Document B's settings and undo history must remain completely untouched.
        WorkspaceSnapshot docBSnap = await ReadSnapshotAsync(host);
        Assert.Equal(docBGuid, docBSnap.DocumentId);
        Assert.True(docBSnap.Settings.OutlineEnabled);
        Assert.Equal("DocBIntact", Assert.Single(docBSnap.Scene.Models).Name);

        // One Undo on document B undoes only "DocBIntact" (no stray settings transaction was pushed).
        Assert.True(workspace.Undo());
        Assert.Equal("atomic-doc-b", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
    }

    [Fact]
    public async Task SceneNew_DocumentSwitchedBeforeNewRunsOnUiThread_RejectsRevisionConflictWithoutResettingNewDocument()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        _ = await AddModelAsync(coordinator, WriteTestPmx("scene-new-doc-a.pmx"));
        Guid docAGuid = workspace.DocumentId;
        string docAId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        string docBPmxPath = WriteTestPmx("scene-new-doc-b.pmx");
        Guid docBGuid = Guid.Empty;
        Guid docBModelId = Guid.Empty;
        long docBHistoryVersionBefore = 0;
        long docBTopUndoEntryIdBefore = 0;
        int uiDispatches = 0;

        // Intercept the SINGLE UI-owner dispatch of scene.new after coordinator revision check passes:
        // switch the workspace to document B right before _workspace.New() executes on the UI thread.
        workspace.UiThreadMarshaler = async work =>
        {
            int dispatchIndex = Interlocked.Increment(ref uiDispatches);
            if (dispatchIndex == 1)
            {
                workspace.New();
                docBGuid = workspace.DocumentId;
                SceneAnimationModelAsset asset = EditorProjectWorkspace.LoadModelAsset(docBPmxPath, Ct);
                docBModelId = workspace.AddModel(docBPmxPath, asset, ModelRole.Character);
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(docBModelId, "DocBPreserved", ModelRole.Character));
                docBHistoryVersionBefore = workspace.HistoryVersion;
                docBTopUndoEntryIdBefore = workspace.TopUndoEntryId;
            }

            await work().ConfigureAwait(false);
        };

        CommandResultEnvelope rejected;
        try
        {
            rejected = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-scene-new-doc-switch",
                SceneCommandHandler.NewCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docAId,
                payloadJson: "{}"), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.Equal(1, uiDispatches);
        Assert.NotEqual(Guid.Empty, docBGuid);
        Assert.NotEqual(docAGuid, docBGuid);
        Assert.Equal(docBGuid, workspace.DocumentId);

        Assert.False(rejected.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, rejected.Error!.Code);
        Assert.Equal(docAId, coordinator.RevisionState.DocumentId);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        // Empty expectedDocumentId must also be rejected immediately without touching document B.
        CommandRejectedException emptyIdRejection = await Assert.ThrowsAsync<CommandRejectedException>(
            () => host.NewProjectAsync(Guid.Empty, Ct));
        Assert.Equal(CommandErrorCode.RevisionConflict, emptyIdRejection.Error.Code);
        Assert.Equal(docBGuid, workspace.DocumentId);

        // Document B's identity, model name/content, and undo history must remain 100% intact.
        WorkspaceSnapshot docBSnap = await ReadSnapshotAsync(host);
        Assert.Equal(docBGuid, docBSnap.DocumentId);
        ModelSnapshot docBModel = Assert.Single(docBSnap.Scene.Models);
        Assert.Equal(docBModelId, docBModel.ObjectId);
        Assert.Equal("DocBPreserved", docBModel.Name);
        Assert.Equal(docBHistoryVersionBefore, workspace.HistoryVersion);
        Assert.Equal(docBTopUndoEntryIdBefore, workspace.TopUndoEntryId);
        Assert.True(workspace.CanUndo);
        Assert.False(workspace.CanRedo);

        Assert.True(workspace.Undo());
        Assert.Equal("scene-new-doc-b", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.Undo());
        Assert.Empty((await ReadSnapshotAsync(host)).Scene.Models);
    }

    [Fact]
    public async Task MotionSeek_DocumentSwitchedBeforeSeekRunsOnUiThread_RejectsRevisionConflictWithoutSeekingNewDocument()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid docAModelId = await AddModelAsync(coordinator, WriteTestPmx("seek-doc-a.pmx"));
        await SubmitAndAssertOkAsync(coordinator, coordinator.RevisionState.DocumentId, "seek-doc-a-kf",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = docAModelId,
                keyframes = new[] { new { boneName = "root", frame = 20u, translation = new[] { 1f, 0f, 0f } } }
            }));

        Guid docAGuid = workspace.DocumentId;
        string docAId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        string docBPmxPath = WriteTestPmx("seek-doc-b.pmx");
        Guid docBGuid = Guid.Empty;
        int uiDispatches = 0;

        // Intercept the SINGLE UI-owner dispatch of motion.seek after coordinator revision check passes:
        // switch the workspace to document B at frame 12 right before SeekAsync executes on the UI thread.
        workspace.UiThreadMarshaler = async work =>
        {
            int dispatchIndex = Interlocked.Increment(ref uiDispatches);
            if (dispatchIndex == 1)
            {
                workspace.New();
                docBGuid = workspace.DocumentId;
                SceneAnimationModelAsset asset = EditorProjectWorkspace.LoadModelAsset(docBPmxPath, Ct);
                Guid docBModelId = workspace.AddModel(docBPmxPath, asset, ModelRole.Character);
                workspace.Edit(edit =>
                {
                    int idx = edit.Motions.FindIndex(m => m.ObjectId == docBModelId);
                    Assert.True(idx >= 0);
                    var docBMotion = new VmdMotion
                    {
                        BoneKeyframes =
                        [
                            new VmdBoneKeyframe
                            {
                                BoneName = "root",
                                Frame = 30,
                                Translation = new Vector3(2f, 0f, 0f),
                                Rotation = Quaternion.Identity
                            }
                        ]
                    };
                    SceneMotionAsset docBAsset = SceneMotionAsset.FromMotion(docBMotion, "doc-b.vmd");
                    edit.Motions[idx] = edit.Motions[idx] with
                    {
                        Motion = docBAsset.Motion,
                        Asset = docBAsset
                    };
                });
                workspace.Session!.Seek(12, Ct);
            }

            await work().ConfigureAwait(false);
        };

        CommandResultEnvelope rejected;
        try
        {
            rejected = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-motion-seek-doc-switch",
                MotionCommandHandler.SeekCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docAId,
                payloadJson: JsonSerializer.Serialize(new { frame = 5d, runPhysicsPreRoll = false })), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.Equal(1, uiDispatches);
        Assert.NotEqual(Guid.Empty, docBGuid);
        Assert.NotEqual(docAGuid, docBGuid);
        Assert.Equal(docBGuid, workspace.DocumentId);

        Assert.False(rejected.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, rejected.Error!.Code);
        Assert.Equal(docAId, coordinator.RevisionState.DocumentId);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        // Document B's playhead must remain untouched at frame 12.
        Assert.Equal(12d, workspace.Session!.CurrentFrame);
        WorkspaceSnapshot docBSnap = await ReadSnapshotAsync(host);
        Assert.Equal(docBGuid, docBSnap.DocumentId);
        Assert.Equal(12d, docBSnap.Playback.CurrentFrame);

        // Empty expectedDocumentId must also be rejected immediately without touching document B.
        CommandRejectedException emptyIdRejection = await Assert.ThrowsAsync<CommandRejectedException>(
            () => host.SeekAsync(Guid.Empty, 3d, runPhysicsPreRoll: false, Ct));
        Assert.Equal(CommandErrorCode.RevisionConflict, emptyIdRejection.Error.Code);
        Assert.Equal(12d, workspace.Session!.CurrentFrame);
    }

    [Fact]
    public async Task MotionSeek_CancellationCommitBoundary_PreApplyCancelsCleanlyAndPostApplyCommitsAtomically()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var spyHost = new DocumentSwitchSpyHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(spyHost);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(spyHost.DocumentId.ToString("D"), 0));

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("seek-cancel-boundary.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docId, "seek-cb-kf",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new[] { new { boneName = "root", frame = 20u, translation = new[] { 1f, 0f, 0f } } }
            }));

        long revBeforePreCancel = coordinator.RevisionState.Revision;
        long seqBeforePreCancel = coordinator.EventStream.LatestSequence;

        // 1) Pre-apply cancellation (arriving while queued for UI dispatch, before playback mutates)
        //    MUST cancel cleanly with unchanged playhead, revision, and zero emitted events.
        using (var preCancelCts = new CancellationTokenSource())
        {
            bool cancelledBeforeSeek = false;
            workspace.UiThreadMarshaler = async work =>
            {
                if (!cancelledBeforeSeek)
                {
                    cancelledBeforeSeek = true;
                    preCancelCts.Cancel();
                }

                await work().ConfigureAwait(false);
            };

            try
            {
                CommandResultEnvelope preCancelled = await coordinator.SubmitAsync(new CommandEnvelope(
                    CommandProtocolVersion.V1,
                    "cmd-seek-precancel",
                    MotionCommandHandler.SeekCommand,
                    "caller-a",
                    CommandDomainScopes.All,
                    documentId: docId,
                    payloadJson: JsonSerializer.Serialize(new { frame = 9d, runPhysicsPreRoll = false })), preCancelCts.Token);

                Assert.False(preCancelled.Succeeded);
                Assert.Equal(CommandErrorCode.Cancelled, preCancelled.Error!.Code);
                Assert.Equal(0d, workspace.Session!.CurrentFrame);
                Assert.Equal(revBeforePreCancel, coordinator.RevisionState.Revision);
                Assert.Equal(seqBeforePreCancel, coordinator.EventStream.LatestSequence);
            }
            finally
            {
                workspace.UiThreadMarshaler = null;
            }
        }

        // 2) Post-apply cancellation (arriving AFTER SeekAsync already mutated the live playhead
        //    but BEFORE the coordinator commits the outcome) MUST commit atomically so receipt,
        //    revision, event stream, and live playhead never diverge.
        var observedEvents = new List<CommandEvent>();
        using IDisposable sub = coordinator.EventStream.Subscribe(observedEvents.Add);

        using var postCancelCts = new CancellationTokenSource();
        spyHost.OnAfterSeek = () =>
        {
            postCancelCts.Cancel();
            return Task.CompletedTask;
        };

        var postApplyEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-seek-postapply-cancel",
            MotionCommandHandler.SeekCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new { frame = 7d, runPhysicsPreRoll = false }));

        CommandResultEnvelope postApplyResult = await coordinator.SubmitAsync(postApplyEnvelope, postCancelCts.Token);

        Assert.True(postApplyResult.Succeeded, postApplyResult.Error?.ToString());
        Assert.Equal(new ProjectRevision(docId, revBeforePreCancel + 1), postApplyResult.Revision);
        Assert.Equal(new ProjectRevision(docId, revBeforePreCancel + 1), coordinator.RevisionState.Current);
        Assert.Equal(7d, workspace.Session!.CurrentFrame);
        Assert.Equal(7d, (await ReadSnapshotAsync(innerHost)).Playback.CurrentFrame);

        using (JsonDocument resultDoc = JsonDocument.Parse(postApplyResult.ResultJson!))
        {
            Assert.Equal(7d, resultDoc.RootElement.GetProperty("currentFrame").GetDouble());
        }

        CommandEvent seekEvent = Assert.Single(observedEvents);
        Assert.Equal(MotionCommandHandler.SeekCommand, seekEvent.CommandName);
        Assert.Equal(postApplyResult.Revision, seekEvent.Revision);

        // Idempotent replay must return the exact same frozen success receipt.
        CommandResultEnvelope replay = await coordinator.SubmitAsync(postApplyEnvelope, Ct);
        Assert.True(replay.Succeeded);
        Assert.Equal(postApplyResult.Revision, replay.Revision);
        Assert.Equal(postApplyResult.ResultJson, replay.ResultJson);
    }

    [Fact]
    public async Task ExportRun_DocumentSwitchedBeforeExportInputCapture_RejectsRevisionConflictWithoutExportingNewDocument()
    {
        using var workspace = CreateWorkspace();
        // Production default runner (EditorExportServiceCommandRunner -> EditorExportService.ExportCoreAsync).
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        _ = await AddModelAsync(coordinator, WriteTestPmx("export-doc-a.pmx"));
        Guid docAGuid = workspace.DocumentId;
        string docAId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        string docBPmxPath = WriteTestPmx("export-doc-b.pmx");
        string dest1 = Path.Combine(_tempDir, "doc-a-export-ui-switch.png");
        Guid docBGuid = Guid.Empty;
        int uiDispatches = 0;

        // Window 1: BuildValidatedDraftAsync (dispatch 1) reads document A's snapshot and succeeds;
        // right before RunExportAsync executes on the UI owner (dispatch 2), user opens document B.
        workspace.UiThreadMarshaler = async work =>
        {
            int dispatchIndex = Interlocked.Increment(ref uiDispatches);
            if (dispatchIndex == 2)
            {
                workspace.New();
                docBGuid = workspace.DocumentId;
                SceneAnimationModelAsset asset = EditorProjectWorkspace.LoadModelAsset(docBPmxPath, Ct);
                Guid docBModelId = workspace.AddModel(docBPmxPath, asset, ModelRole.Character);
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(docBModelId, "DocBExportIsolated", ModelRole.Character));
            }

            await work().ConfigureAwait(false);
        };

        CommandResultEnvelope rejectedUiWindow;
        try
        {
            rejectedUiWindow = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-export-doc-switch-ui",
                ExportCommandHandler.RunCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docAId,
                payloadJson: JsonSerializer.Serialize(new
                {
                    mediaKind = "PngImage",
                    destination = dest1,
                    startFrame = 0u
                })), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.Equal(2, uiDispatches);
        Assert.NotEqual(Guid.Empty, docBGuid);
        Assert.NotEqual(docAGuid, docBGuid);
        Assert.Equal(docBGuid, workspace.DocumentId);
        Assert.False(rejectedUiWindow.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, rejectedUiWindow.Error!.Code);
        Assert.Equal(docAId, coordinator.RevisionState.DocumentId);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);
        Assert.False(File.Exists(dest1));
        Assert.Equal("DocBExportIsolated", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);

        // Window 2: Document switch occurs AFTER ExportCoreAsync enters RenderCleanup.EnterExportAsync
        // and BEFORE CaptureExportInputsAsync freezes workspace.Session.
        string docBId = docBGuid.ToString("D");
        var docBCoordinator = new UnifiedCommandCoordinator(
            new HostCommandDispatcher(host),
            new ProjectRevisionState(docBId, 0));
        using (docBCoordinator)
        {
            string dest2 = Path.Combine(_tempDir, "doc-b-export-capture-switch.png");
            string docCPmxPath = WriteTestPmx("export-doc-c.pmx");
            var blockingCleanup = new BlockingRenderCleanup();
            workspace.RenderCleanup.Retain(blockingCleanup);

            Task<CommandResultEnvelope> inFlightExport = docBCoordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-export-doc-switch-capture",
                ExportCommandHandler.RunCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docBId,
                payloadJson: JsonSerializer.Serialize(new
                {
                    mediaKind = "PngImage",
                    destination = dest2,
                    startFrame = 0u
                })), Ct);

            await blockingCleanup.DrainStarted.WaitAsync(Ct);

            // Switch to document C while ExportCoreAsync is paused inside EnterExportAsync, right before CaptureExportInputsAsync.
            workspace.New();
            Guid docCGuid = workspace.DocumentId;
            SceneAnimationModelAsset docCAsset = EditorProjectWorkspace.LoadModelAsset(docCPmxPath, Ct);
            _ = workspace.AddModel(docCPmxPath, docCAsset, ModelRole.Character);

            blockingCleanup.ReleaseDrain();

            CommandResultEnvelope rejectedCaptureWindow = await inFlightExport.WaitAsync(Ct);

            Assert.NotEqual(docBGuid, docCGuid);
            Assert.Equal(docCGuid, workspace.DocumentId);
            Assert.False(rejectedCaptureWindow.Succeeded);
            Assert.Equal(CommandErrorCode.RevisionConflict, rejectedCaptureWindow.Error!.Code);
            Assert.Equal(0, docBCoordinator.RevisionState.Revision);
            Assert.Equal(0, docBCoordinator.EventStream.LatestSequence);
            Assert.False(File.Exists(dest2));
            Assert.Equal("export-doc-c", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        }

        // Empty expectedDocumentId must also be rejected immediately without invoking export.
        var dummyPlan = new OfflineFramePlan(64, 64, new OfflineFrameRate(30, 1), 0, 0, 0, true);
        var dummyDraft = new OutputSettingsDraft(
            new ViewOutputPresetDefinition("test", "Test", new ViewRenderRequest(64, 64), new ViewExportPreset(64, 64, dummyPlan.FrameRate)),
            new ExportRequest(dummyPlan),
            OutputMediaKind.PngImage,
            Path.Combine(_tempDir, "empty-doc-export.png"),
            false,
            new Vector4(0f, 0f, 0f, 1f),
            null);
        CommandRejectedException emptyIdRejection = await Assert.ThrowsAsync<CommandRejectedException>(
            () => host.RunExportAsync(Guid.Empty, dummyDraft, null, null, Ct));
        Assert.Equal(CommandErrorCode.RevisionConflict, emptyIdRejection.Error.Code);
        Assert.False(File.Exists(dummyDraft.Destination));
    }

    [Fact]
    public async Task CancellationRollback_CancelledTransactionalEdit_RestoresPreCommandRedoStackWithoutPollutingRedo()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        string pmxPath = WriteTestPmx("origin.pmx");
        Guid modelId = await AddModelAsync(coordinator, pmxPath);
        string docId = coordinator.RevisionState.DocumentId;

        // 1) Multi-level session redo stack: RenameA -> RenameB, then undo both so [RenameA, RenameB] sit on redo stack.
        await SubmitAndAssertOkAsync(coordinator, docId, "r4-rename-a", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "RenameA" }));
        await SubmitAndAssertOkAsync(coordinator, docId, "r4-rename-b", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "RenameB" }));
        await SubmitAndAssertOkAsync(coordinator, docId, "r4-undo-b", SceneCommandHandler.UndoCommand, "{}");
        await SubmitAndAssertOkAsync(coordinator, docId, "r4-undo-a", SceneCommandHandler.UndoCommand, "{}");

        Assert.Equal("origin", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.CanUndo);
        Assert.True(workspace.CanRedo);
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        // Codex R4 exact scenario: submit another rename and cancel it from workspace.Changed after commit.
        CommandResultEnvelope cancelledRename = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace,
            coordinator,
            docId,
            "r4-cancel-rename",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledRename" }));

        Assert.False(cancelledRename.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledRename.Error!.Code);
        Assert.Null(cancelledRename.Error.Details);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);
        Assert.Equal("origin", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.CanUndo);
        Assert.True(workspace.CanRedo);

        // 2) Cancel a non-session transactional edit (scene.selection.set) while [RenameA, RenameB] are still on redo stack.
        CommandResultEnvelope cancelledSelection = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace,
            coordinator,
            docId,
            "r4-cancel-selection",
            SceneCommandHandler.SelectionSetCommand,
            JsonSerializer.Serialize(new { selectedObjectId = modelId, activeInspectorPage = "Lighting" }));

        Assert.False(cancelledSelection.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledSelection.Error!.Code);
        Assert.Null(cancelledSelection.Error.Details);
        WorkspaceSnapshot snapAfterSelCancel = await ReadSnapshotAsync(host);
        Assert.Null(snapAfterSelCancel.Selection.SelectedObjectId);
        Assert.Equal("Style", snapAfterSelCancel.Selection.ActiveInspectorPage);
        Assert.True(workspace.CanRedo);

        // 3) Cancel an empty-scene transition (character.remove last model) while [RenameA, RenameB] are still on redo stack.
        CommandResultEnvelope cancelledRemove = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace,
            coordinator,
            docId,
            "r4-cancel-remove",
            CharacterCommandHandler.RemoveCommand,
            JsonSerializer.Serialize(new { objectId = modelId }));

        Assert.False(cancelledRemove.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledRemove.Error!.Code);
        Assert.Null(cancelledRemove.Error.Details);
        Assert.Equal("origin", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.CanRedo);

        // 4) Verify Redo replays RenameA then RenameB in exact order and NEVER applies CancelledRename/Selection/Remove.
        await SubmitAndAssertOkAsync(coordinator, docId, "r4-redo-a", SceneCommandHandler.RedoCommand, "{}");
        Assert.Equal("RenameA", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.CanRedo);

        await SubmitAndAssertOkAsync(coordinator, docId, "r4-redo-b", SceneCommandHandler.RedoCommand, "{}");
        Assert.Equal("RenameB", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.False(workspace.CanRedo);
        Assert.False(workspace.Redo());

        // Session and ledger remain aligned for subsequent Undo back to "origin" and back to empty workspace.
        Assert.True(workspace.Undo());
        Assert.Equal("RenameA", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.Undo());
        Assert.Equal("origin", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.Undo());
        Assert.Empty((await ReadSnapshotAsync(host)).Scene.Models);
        Assert.False(workspace.CanUndo);
        Assert.True(workspace.CanRedo);

        // 5) Cancel character.add on an empty workspace when an undone add sits on the redo stack:
        //    workspace returns to empty, cancelled add is not redoable, and Redo restores the original model.
        string cancelledPmxPath = WriteTestPmx("cancelled-add.pmx");
        CommandResultEnvelope cancelledAdd = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace,
            coordinator,
            docId,
            "r4-cancel-add-empty",
            CharacterCommandHandler.AddCommand,
            JsonSerializer.Serialize(new { sourcePath = cancelledPmxPath }));

        Assert.False(cancelledAdd.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledAdd.Error!.Code);
        Assert.Null(cancelledAdd.Error.Details);
        Assert.Empty((await ReadSnapshotAsync(host)).Scene.Models);
        Assert.False(workspace.CanUndo);
        Assert.True(workspace.CanRedo);

        Assert.True(workspace.Redo());
        ModelSnapshot restoredModel = Assert.Single((await ReadSnapshotAsync(host)).Scene.Models);
        Assert.Equal(modelId, restoredModel.ObjectId);
        Assert.Equal("origin", restoredModel.Name);
    }

    [Fact]
    public async Task CancellationRollback_CancelledTransactionalEdit_GuardsAgainstDocumentSwitchAndInterveningEdits()
    {
        using var workspace = CreateWorkspace();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace);
        var spyHost = new DocumentSwitchSpyHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(spyHost);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(spyHost.DocumentId.ToString("D"), 0));

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("guard-orig.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        // Populate redo stack with "RedoOriginal".
        await SubmitAndAssertOkAsync(coordinator, docId, "guard-rename-1", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "RedoOriginal" }));
        await SubmitAndAssertOkAsync(coordinator, docId, "guard-undo-1", SceneCommandHandler.UndoCommand, "{}");
        Assert.Equal("guard-orig", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        Assert.True(workspace.CanRedo);

        // A) Intervening edit on the SAME document after commit -> rollback must refuse destructive checkpoint restore.
        using (var cts = new CancellationTokenSource())
        {
            spyHost.OnAfterWorkspaceEdit = () =>
            {
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(modelId, "InterveningUiEdit", ModelRole.Character));
                cts.Cancel();
                return Task.CompletedTask;
            };

            var guardInterleavedEnvelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "guard-cancel-interleaved",
                CharacterCommandHandler.RenameCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledWithInterleave" }));

            CommandResultEnvelope result = await coordinator.SubmitAsync(guardInterleavedEnvelope, cts.Token);

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.Equal(CommandHostRollbackStatus.SkippedHistoryChanged, spyHost.LastRollbackUndoStatus);
            Assert.Equal("InterveningUiEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
            Assert.False(workspace.CanRedo);

            CommandResultEnvelope retry = await coordinator.SubmitAsync(guardInterleavedEnvelope, Ct);
            Assert.True(retry.Succeeded);
            Assert.True(retry.ReplayedFromLedger);
            Assert.Equal("InterveningUiEdit", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        }

        // Re-populate redo stack before testing cross-document switch guard.
        Assert.True(workspace.Undo());
        Assert.True(workspace.CanRedo);
        Guid originalDocGuid = workspace.DocumentId;

        // B) Document switch before rollback -> rollback must refuse cross-document checkpoint restore.
        using (var cts = new CancellationTokenSource())
        {
            Guid switchedDocId = Guid.Empty;
            string docBPmx = WriteTestPmx("guard-doc-b.pmx");
            spyHost.OnAfterWorkspaceEdit = async () =>
            {
                (switchedDocId, Guid docBModelId) = await SwitchWorkspaceToNewDocumentWithModelAsync(
                    workspace,
                    innerHost,
                    docBPmx,
                    "doc-b-editor");
                workspace.Edit(edit => edit.Composition.SetObjectMetadata(docBModelId, "DocBEdited", ModelRole.Character));
                cts.Cancel();
            };

            var guardDocSwitchEnvelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                "guard-cancel-doc-switch",
                CharacterCommandHandler.RenameCommand,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: JsonSerializer.Serialize(new { objectId = modelId, name = "CancelledOnOldDoc" }));

            CommandResultEnvelope result = await coordinator.SubmitAsync(guardDocSwitchEnvelope, cts.Token);

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.NotEqual(Guid.Empty, switchedDocId);
            Assert.NotEqual(originalDocGuid, switchedDocId);
            Assert.Equal(switchedDocId, workspace.DocumentId);
            Assert.Equal(CommandHostRollbackStatus.SkippedDocumentChanged, spyHost.LastRollbackUndoStatus);
            Assert.Equal("DocBEdited", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);

            CommandResultEnvelope retry = await coordinator.SubmitAsync(guardDocSwitchEnvelope, Ct);
            Assert.True(retry.Succeeded);
            Assert.True(retry.ReplayedFromLedger);
            Assert.Equal("DocBEdited", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);

            Assert.True(workspace.Undo());
            Assert.Equal("guard-doc-b", Assert.Single((await ReadSnapshotAsync(innerHost)).Scene.Models).Name);
        }
    }

    [Fact]
    public async Task CancellationRollback_SceneUndoAndRedoCancelledWithPopulatedStacks_PreservesInverseReplaySemantics()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("inv-replay.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        await SubmitAndAssertOkAsync(coordinator, docId, "inv-step-1", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "Step1" }));
        await SubmitAndAssertOkAsync(coordinator, docId, "inv-step-2", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "Step2" }));
        await SubmitAndAssertOkAsync(coordinator, docId, "inv-step-3", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "Step3" }));

        // Move to Step2 so undo stack has [Add, Step1, Step2] and redo stack has [Step3].
        await SubmitAndAssertOkAsync(coordinator, docId, "inv-undo-3", SceneCommandHandler.UndoCommand, "{}");
        Assert.Equal("Step2", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        long revAtStep2 = coordinator.RevisionState.Revision;

        // Cancel scene.undo -> inverse replay (Redo) restores Step2 and keeps Step3 on redo stack.
        CommandResultEnvelope cancelledUndo = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "inv-cancel-undo", SceneCommandHandler.UndoCommand, "{}");
        Assert.False(cancelledUndo.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledUndo.Error!.Code);
        Assert.Null(cancelledUndo.Error.Details);
        Assert.Equal(revAtStep2, coordinator.RevisionState.Revision);
        Assert.Equal("Step2", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.CanUndo);
        Assert.True(workspace.CanRedo);

        // Real Undo to Step1 so redo stack has [Step2, Step3].
        await SubmitAndAssertOkAsync(coordinator, docId, "inv-undo-2", SceneCommandHandler.UndoCommand, "{}");
        Assert.Equal("Step1", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        long revAtStep1 = coordinator.RevisionState.Revision;

        // Cancel scene.redo -> inverse replay (Undo) restores Step1 and preserves both Step2 and Step3 on redo stack.
        CommandResultEnvelope cancelledRedo = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "inv-cancel-redo", SceneCommandHandler.RedoCommand, "{}");
        Assert.False(cancelledRedo.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelledRedo.Error!.Code);
        Assert.Null(cancelledRedo.Error.Details);
        Assert.Equal(revAtStep1, coordinator.RevisionState.Revision);
        Assert.Equal("Step1", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.True(workspace.CanUndo);
        Assert.True(workspace.CanRedo);

        // Both Step2 and Step3 remain redoable in order.
        await SubmitAndAssertOkAsync(coordinator, docId, "inv-redo-2", SceneCommandHandler.RedoCommand, "{}");
        Assert.Equal("Step2", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        await SubmitAndAssertOkAsync(coordinator, docId, "inv-redo-3", SceneCommandHandler.RedoCommand, "{}");
        Assert.Equal("Step3", Assert.Single((await ReadSnapshotAsync(host)).Scene.Models).Name);
        Assert.False(workspace.CanRedo);
    }

    [Fact]
    public async Task ExportRun_CancellationCommitBoundary_PreExportCancelsCleanlyAndPostExportCommitsAtomically()
    {
        using var workspace = CreateWorkspace();
        var runner = new CountingExportRunner();
        var innerHost = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: runner);
        var spyHost = new DocumentSwitchSpyHostAdapter(innerHost);
        var dispatcher = new HostCommandDispatcher(spyHost);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(spyHost.DocumentId.ToString("D"), 0));

        _ = await AddModelAsync(coordinator, WriteTestPmx("export-cancel-boundary.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        // 1) Pre-export cancellation (cancelled after draft validation before RunExportAsync starts)
        //    MUST cancel cleanly with zero runner invocations, zero emitted events, and no frozen receipt.
        using (var preCancelCts = new CancellationTokenSource())
        {
            bool cancelledBeforeExport = false;
            workspace.UiThreadMarshaler = async work =>
            {
                await work().ConfigureAwait(false);
                if (!cancelledBeforeExport)
                {
                    cancelledBeforeExport = true;
                    preCancelCts.Cancel();
                }
            };

            try
            {
                CommandResultEnvelope preCancelled = await coordinator.SubmitAsync(new CommandEnvelope(
                    CommandProtocolVersion.V1,
                    "cmd-export-precancel",
                    ExportCommandHandler.RunCommand,
                    "caller-a",
                    CommandDomainScopes.All,
                    documentId: docId,
                    payloadJson: JsonSerializer.Serialize(new
                    {
                        mediaKind = "PngImage",
                        destination = Path.Combine(_tempDir, "precancel.png"),
                        startFrame = 0u
                    })), preCancelCts.Token);

                Assert.False(preCancelled.Succeeded);
                Assert.Equal(CommandErrorCode.Cancelled, preCancelled.Error!.Code);
                Assert.Equal(0, runner.InvocationCount);
                Assert.Equal(revBefore, coordinator.RevisionState.Revision);
                Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);
            }
            finally
            {
                workspace.UiThreadMarshaler = null;
            }
        }

        // 2) Post-export cancellation (arriving AFTER RunExportAsync already completed output
        //    but BEFORE coordinator commit) MUST commit atomically via IrreversibleCommit so
        //    frozen receipt, idempotency ledger, and export.run event remain consistent.
        var observedEvents = new List<CommandEvent>();
        using IDisposable sub = coordinator.EventStream.Subscribe(observedEvents.Add);

        using var postCancelCts = new CancellationTokenSource();
        spyHost.OnAfterExport = () =>
        {
            postCancelCts.Cancel();
            return Task.CompletedTask;
        };

        string outPath = Path.Combine(_tempDir, "post-export-cancel.png");
        var postExportEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-export-postcancel",
            ExportCommandHandler.RunCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new
            {
                mediaKind = "PngImage",
                destination = outPath,
                startFrame = 0u
            }));

        CommandResultEnvelope committed = await coordinator.SubmitAsync(postExportEnvelope, postCancelCts.Token);

        Assert.True(committed.Succeeded, committed.Error?.ToString());
        Assert.Equal(1, runner.InvocationCount);
        Assert.Equal(new ProjectRevision(docId, revBefore), committed.Revision);
        Assert.Equal(new ProjectRevision(docId, revBefore), coordinator.RevisionState.Current);

        using (JsonDocument doc = JsonDocument.Parse(committed.ResultJson!))
        {
            Assert.Equal(1L, doc.RootElement.GetProperty("completedFrames").GetInt64());
            Assert.Equal("cpu-stub", doc.RootElement.GetProperty("backendId").GetString());
            Assert.Equal(outPath, doc.RootElement.GetProperty("destination").GetString());
        }

        CommandEvent exportEvent = Assert.Single(observedEvents);
        Assert.Equal(ExportCommandHandler.RunCommand, exportEvent.CommandName);
        Assert.Equal(committed.Revision, exportEvent.Revision);

        // Idempotent replay MUST return the exact frozen success receipt without re-running export.
        CommandResultEnvelope replay = await coordinator.SubmitAsync(postExportEnvelope, Ct);
        Assert.True(replay.Succeeded);
        Assert.Equal(1, runner.InvocationCount);
        Assert.Equal(committed.ResultJson, replay.ResultJson);
        Assert.Equal(committed.Revision, replay.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportRun_PostPublicationCleanupFailure_ReportsOutputPublishedWithCleanupDiagnosticsAndPreventsDuplicateRetry(bool wrapped)
    {
        byte[] expectedPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        var runner = new CleanupFailureExportRunner(expectedPngBytes, wrapped);
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: runner);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        _ = await AddModelAsync(coordinator, WriteTestPmx("export-cleanup-warn.pmx"));
        string docId = coordinator.RevisionState.DocumentId;
        long revBefore = coordinator.RevisionState.Revision;

        var observedEvents = new List<CommandEvent>();
        using IDisposable sub = coordinator.EventStream.Subscribe(observedEvents.Add);

        string publishedOutPath = Path.Combine(_tempDir, "published-cleanup-warn.png");
        var postPubEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-export-cleanup-after-publish",
            ExportCommandHandler.RunCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new
            {
                mediaKind = "PngImage",
                destination = publishedOutPath,
                startFrame = 0u
            }));

        runner.Mode = CleanupFailureMode.ThrowAfterPublish;
        CommandResultEnvelope result = await coordinator.SubmitAsync(postPubEnvelope, Ct);

        // 1) Actual observable disk artifact exists with exact PNG bytes.
        Assert.True(File.Exists(publishedOutPath));
        Assert.Equal(expectedPngBytes, File.ReadAllBytes(publishedOutPath));

        // 2) Command receipt MUST honestly report Succeeded + outputPublished=true + cleanup diagnostics
        //    instead of falsely claiming the export failed and was rolled back.
        Assert.True(result.Succeeded, result.Error?.ToString());
        Assert.Equal(new ProjectRevision(docId, revBefore), result.Revision);
        using (JsonDocument doc = JsonDocument.Parse(result.ResultJson!))
        {
            Assert.True(doc.RootElement.GetProperty("outputPublished").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("cleanupFailed").GetBoolean());
            Assert.Equal(publishedOutPath, doc.RootElement.GetProperty("destination").GetString());
            Assert.Equal(1L, doc.RootElement.GetProperty("completedFrames").GetInt64());
            Assert.Equal(1L, doc.RootElement.GetProperty("frameCount").GetInt64());
            Assert.Contains("temporary staging directory locked", doc.RootElement.GetProperty("cleanupError").GetString(), StringComparison.Ordinal);
            string[] diags = doc.RootElement.GetProperty("cleanupDiagnostics").EnumerateArray().Select(static e => e.GetString() ?? string.Empty).ToArray();
            Assert.NotEmpty(diags);
            Assert.Contains(diags, d => d.Contains("sink.dispose", StringComparison.Ordinal));
            Assert.Contains("sink close failed", diags);
        }

        CommandEvent evt = Assert.Single(observedEvents);
        Assert.Equal(ExportCommandHandler.RunCommand, evt.CommandName);

        // 3) Retrying the same CommandId replays the frozen receipt with zero re-execution and zero file overwrite.
        CommandResultEnvelope retry = await coordinator.SubmitAsync(postPubEnvelope, Ct);
        Assert.True(retry.Succeeded);
        Assert.True(retry.ReplayedFromLedger);
        Assert.True(result.HasSameReceiptPayload(retry));
        Assert.Equal(1, runner.InvocationCount);
        Assert.Equal(1, runner.WriteCount);

        // 4) By contrast, a pre-publication failure (OutputPublishedDataKey == false, no file on disk)
        //    MUST fail and remain retryable.
        string failedOutPath = Path.Combine(_tempDir, "pre-publish-fail.png");
        var prePubEnvelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-export-fail-before-publish",
            ExportCommandHandler.RunCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: JsonSerializer.Serialize(new
            {
                mediaKind = "PngImage",
                destination = failedOutPath,
                startFrame = 0u
            }));

        runner.Mode = CleanupFailureMode.ThrowBeforePublish;
        CommandResultEnvelope failed = await coordinator.SubmitAsync(prePubEnvelope, Ct);
        Assert.False(failed.Succeeded);
        Assert.Equal(CommandErrorCode.ExecutionFailed, failed.Error!.Code);
        Assert.False(File.Exists(failedOutPath));

        runner.Mode = CleanupFailureMode.Succeed;
        CommandResultEnvelope recovered = await coordinator.SubmitAsync(prePubEnvelope, Ct);
        Assert.True(recovered.Succeeded, recovered.Error?.ToString());
        Assert.False(recovered.ReplayedFromLedger);
        Assert.True(File.Exists(failedOutPath));
        Assert.Equal(expectedPngBytes, File.ReadAllBytes(failedOutPath));
    }

    [Fact]
    public async Task CameraGet_SingleUiDispatchAtomicCapture_RejectsDocumentSwitchAndEmptyExpectedDocumentId()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        _ = await AddModelAsync(coordinator, WriteTestPmx("cam-atomic-a.pmx"));
        string docAId = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docAId, "cam-atomic-set",
            CameraCommandHandler.SetCommand,
            JsonSerializer.Serialize(new
            {
                lookAt = new[] { 1f, 11f, 2f },
                angleRadians = new[] { 0.1f, -0.2f, 0f },
                distance = -42f,
                fovDegrees = 38f,
                registerKeyframe = true,
                frame = 5u
            }));

        // 1) Normal camera.get MUST execute in exactly 1 UI-owner dispatch (atomic pose + tracks).
        int normalDispatches = 0;
        workspace.UiThreadMarshaler = async work =>
        {
            Interlocked.Increment(ref normalDispatches);
            await work().ConfigureAwait(false);
        };

        CommandResultEnvelope okResult;
        try
        {
            okResult = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-cam-atomic-ok",
                CameraCommandHandler.GetCommand,
                "caller-a",
                CommandScopeSet.Of(CommandDomainScopes.CameraRead),
                documentId: docAId,
                payloadJson: "{}"), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.True(okResult.Succeeded, okResult.Error?.ToString());
        Assert.Equal(1, normalDispatches);
        using (JsonDocument okDoc = JsonDocument.Parse(okResult.ResultJson!))
        {
            Assert.Equal(2, okDoc.RootElement.GetProperty("keyframeCount").GetInt32());
        }

        // 2) Document switch arriving before camera.get runs on UI owner MUST reject with RevisionConflict
        //    in 1 UI dispatch without returning Document B camera pose or keyframe count.
        string docBPmxPath = WriteTestPmx("cam-atomic-b.pmx");
        int switchDispatches = 0;
        long revBefore = coordinator.RevisionState.Revision;
        long seqBefore = coordinator.EventStream.LatestSequence;

        workspace.UiThreadMarshaler = async work =>
        {
            if (Interlocked.Increment(ref switchDispatches) == 1)
            {
                workspace.New();
                SceneAnimationModelAsset asset = EditorProjectWorkspace.LoadModelAsset(docBPmxPath, Ct);
                _ = workspace.AddModel(docBPmxPath, asset, ModelRole.Character);
            }

            await work().ConfigureAwait(false);
        };

        CommandResultEnvelope rejected;
        try
        {
            rejected = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-cam-atomic-switch",
                CameraCommandHandler.GetCommand,
                "caller-a",
                CommandScopeSet.Of(CommandDomainScopes.CameraRead),
                documentId: docAId,
                payloadJson: "{}"), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.Equal(1, switchDispatches);
        Assert.False(rejected.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, rejected.Error!.Code);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        // 3) Empty expectedDocumentId MUST be rejected with RevisionConflict before any UI dispatch.
        int emptyDispatches = 0;
        workspace.UiThreadMarshaler = async work =>
        {
            Interlocked.Increment(ref emptyDispatches);
            await work().ConfigureAwait(false);
        };

        try
        {
            CommandRejectedException directEmpty = await Assert.ThrowsAsync<CommandRejectedException>(
                () => host.CaptureCameraStateAsync(Guid.Empty, Ct));
            Assert.Equal(CommandErrorCode.RevisionConflict, directEmpty.Error.Code);

            using var emptyDocCoordinator = new UnifiedCommandCoordinator(
                new HostCommandDispatcher(host),
                new ProjectRevisionState(Guid.Empty.ToString("D"), 0));
            CommandResultEnvelope coordEmpty = await emptyDocCoordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-cam-empty-doc",
                CameraCommandHandler.GetCommand,
                "caller-a",
                CommandScopeSet.Of(CommandDomainScopes.CameraRead),
                documentId: Guid.Empty.ToString("D"),
                payloadJson: "{}"), Ct);
            Assert.False(coordEmpty.Succeeded);
            Assert.Equal(CommandErrorCode.RevisionConflict, coordEmpty.Error!.Code);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.Equal(0, emptyDispatches);
    }

    [Fact]
    public async Task AllSixDomainReadQueries_DocumentSwitchedOrEmptyExpectedId_RejectRevisionConflictAtomically()
    {
        using var workspace = CreateWorkspace();
        var host = new EditorWorkspaceCommandHostAdapter(workspace);
        using UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);

        Guid docAModelId = await AddModelAsync(coordinator, WriteTestPmx("read-audit-a.pmx"));
        string docAId = coordinator.RevisionState.DocumentId;
        await SubmitAndAssertOkAsync(coordinator, docAId, "read-audit-rename",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = docAModelId, name = "DocAModel" }));

        // 1) scene.snapshot MUST capture snapshot + history (canUndo/canRedo) in exactly 1 UI-owner dispatch.
        int snapDispatches = 0;
        workspace.UiThreadMarshaler = async work =>
        {
            Interlocked.Increment(ref snapDispatches);
            await work().ConfigureAwait(false);
        };
        CommandResultEnvelope snapOk;
        try
        {
            snapOk = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                "cmd-scene-snap-atomic-ok",
                SceneCommandHandler.SnapshotCommand,
                "caller-a",
                CommandScopeSet.Of(CommandDomainScopes.SceneRead),
                documentId: docAId,
                payloadJson: "{}"), Ct);
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.True(snapOk.Succeeded, snapOk.Error?.ToString());
        Assert.Equal(1, snapDispatches);
        using (JsonDocument snapDoc = JsonDocument.Parse(snapOk.ResultJson!))
        {
            Assert.Equal(docAId, snapDoc.RootElement.GetProperty("documentId").GetGuid().ToString("D"));
            Assert.True(snapDoc.RootElement.GetProperty("canUndo").GetBoolean());
            Assert.False(snapDoc.RootElement.GetProperty("canRedo").GetBoolean());
        }

        // 2) Switch workspace to Document B behind the coordinator's back; EVERY read query across all 6 domains
        //    MUST reject with RevisionConflict in 1 UI dispatch (never leak Doc B or return ExecutionFailed).
        workspace.New();
        string docBPmxPath = WriteTestPmx("read-audit-b.pmx");
        SceneAnimationModelAsset docBAsset = EditorProjectWorkspace.LoadModelAsset(docBPmxPath, Ct);
        Guid docBModelId = workspace.AddModel(docBPmxPath, docBAsset, ModelRole.Character);
        workspace.Edit(edit => edit.Composition.SetObjectMetadata(docBModelId, "DocBSecret", ModelRole.Character));

        (string CommandId, string CommandName, string Scope, string PayloadJson)[] readQueries =
        [
            ("rq-scene", SceneCommandHandler.SnapshotCommand, CommandDomainScopes.SceneRead, "{}"),
            ("rq-char", CharacterCommandHandler.ListCommand, CommandDomainScopes.CharacterRead, "{}"),
            ("rq-motion", MotionCommandHandler.GetCommand, CommandDomainScopes.MotionRead, JsonSerializer.Serialize(new { objectId = docAModelId })),
            ("rq-camera", CameraCommandHandler.GetCommand, CommandDomainScopes.CameraRead, "{}"),
            ("rq-lighting", LightingCommandHandler.GetCommand, CommandDomainScopes.LightingRead, "{}"),
            ("rq-export", ExportCommandHandler.ValidateCommand, CommandDomainScopes.ExportRun, JsonSerializer.Serialize(new
            {
                mediaKind = "PngImage",
                destination = Path.Combine(_tempDir, "validate-doc-switch.png"),
                startFrame = 0u
            }))
        ];

        foreach (var q in readQueries)
        {
            int dispatches = 0;
            workspace.UiThreadMarshaler = async work =>
            {
                Interlocked.Increment(ref dispatches);
                await work().ConfigureAwait(false);
            };

            CommandResultEnvelope res;
            try
            {
                res = await coordinator.SubmitAsync(new CommandEnvelope(
                    CommandProtocolVersion.V1,
                    q.CommandId,
                    q.CommandName,
                    "caller-a",
                    CommandScopeSet.Of(q.Scope),
                    documentId: docAId,
                    payloadJson: q.PayloadJson), Ct);
            }
            finally
            {
                workspace.UiThreadMarshaler = null;
            }

            Assert.Equal(1, dispatches);
            Assert.False(res.Succeeded, $"{q.CommandName} unexpectedly succeeded after document switch.");
            Assert.Equal(CommandErrorCode.RevisionConflict, res.Error!.Code);
        }

        // 3) Empty expectedDocumentId MUST be rejected with RevisionConflict on all read queries and Undo/Redo
        //    with zero UI dispatches.
        int emptyDispatches = 0;
        workspace.UiThreadMarshaler = async work =>
        {
            Interlocked.Increment(ref emptyDispatches);
            await work().ConfigureAwait(false);
        };

        try
        {
            Assert.Equal(CommandErrorCode.RevisionConflict,
                (await Assert.ThrowsAsync<CommandRejectedException>(() => host.CaptureSceneSnapshotAsync(Guid.Empty, Ct))).Error.Code);
            Assert.Equal(CommandErrorCode.RevisionConflict,
                (await Assert.ThrowsAsync<CommandRejectedException>(() => host.CaptureCameraStateAsync(Guid.Empty, Ct))).Error.Code);
            Assert.Equal(CommandErrorCode.RevisionConflict,
                (await Assert.ThrowsAsync<CommandRejectedException>(() => host.CaptureActorMotionAsync(Guid.Empty, docBModelId, Ct))).Error.Code);
            Assert.Equal(CommandErrorCode.RevisionConflict,
                (await Assert.ThrowsAsync<CommandRejectedException>(() => host.UndoAsync(Guid.Empty, Ct))).Error.Code);
            Assert.Equal(CommandErrorCode.RevisionConflict,
                (await Assert.ThrowsAsync<CommandRejectedException>(() => host.RedoAsync(Guid.Empty, Ct))).Error.Code);

            using var emptyCoordinator = new UnifiedCommandCoordinator(
                new HostCommandDispatcher(host),
                new ProjectRevisionState(Guid.Empty.ToString("D"), 0));

            foreach (var q in readQueries)
            {
                CommandResultEnvelope res = await emptyCoordinator.SubmitAsync(new CommandEnvelope(
                    CommandProtocolVersion.V1,
                    "empty-" + q.CommandId,
                    q.CommandName,
                    "caller-a",
                    CommandScopeSet.Of(q.Scope),
                    documentId: Guid.Empty.ToString("D"),
                    payloadJson: q.PayloadJson), Ct);
                Assert.False(res.Succeeded, $"{q.CommandName} unexpectedly succeeded with Guid.Empty.");
                Assert.Equal(CommandErrorCode.RevisionConflict, res.Error!.Code);
            }
        }
        finally
        {
            workspace.UiThreadMarshaler = null;
        }

        Assert.Equal(0, emptyDispatches);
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

    private static async Task<CommandResultEnvelope> SubmitWithCancelOnWorkspaceChangeAsync(
        EditorProjectWorkspace workspace,
        UnifiedCommandCoordinator coordinator,
        string docId,
        string commandId,
        string commandName,
        string payloadJson)
    {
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
        try
        {
            return await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1,
                commandId,
                commandName,
                "caller-a",
                CommandDomainScopes.All,
                documentId: docId,
                payloadJson: payloadJson), cts.Token);
        }
        finally
        {
            workspace.Changed -= OnChanged;
        }
    }

    private static Task<WorkspaceSnapshot> ReadSnapshotAsync(ICommandHostAdapter host)
    {
        IWorkspaceService ws = host.CreateScopedWorkspaceService("reader", new HashSet<string>(StringComparer.Ordinal)
        {
            PluginCapabilities.WorkspaceRead
        });
        return ws.GetSnapshotAsync(Ct);
    }

    private static async Task<(Guid SwitchedDocId, Guid NewDocModelId)> SwitchWorkspaceToNewDocumentWithModelAsync(
        EditorProjectWorkspace workspace,
        ICommandHostAdapter innerHost,
        string pmxPath,
        string callerId)
    {
        workspace.New();
        Guid switchedDocId = workspace.DocumentId;
        IWorkspaceService newDocService = innerHost.CreateScopedWorkspaceService(
            callerId,
            CommandDomainScopes.CharacterWriteCapabilities);
        Guid newDocModelId = Guid.Empty;
        WorkspaceEditResult newDocAdd = await newDocService.EditAsync(
            "Add model on new document",
            async tx =>
            {
                ModelSnapshot added = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath), Ct);
                newDocModelId = added.ObjectId;
            },
            Ct);
        Assert.True(newDocAdd.Succeeded);
        return (switchedDocId, newDocModelId);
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

    private sealed class BlockingRenderCleanup : IEditorRenderInitializationCleanup
    {
        private readonly TaskCompletionSource _drainStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DrainStarted => _drainStarted.Task;
        public void ReleaseDrain() => _allowFinish.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            _drainStarted.TrySetResult();
            await _allowFinish.Task.ConfigureAwait(false);
        }
    }

    private sealed class CountingExportRunner : IExportCommandRunner
    {
        public int InvocationCount { get; private set; }

        public Task<ExportResult> ExportAsync(
            Guid expectedDocumentId,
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
            Guid expectedDocumentId,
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

    private enum CleanupFailureMode
    {
        Succeed,
        ThrowBeforePublish,
        ThrowAfterPublish
    }

    private sealed class CleanupFailureExportRunner(byte[] pngBytes, bool wrapped) : IExportCommandRunner
    {
        public CleanupFailureMode Mode { get; set; } = CleanupFailureMode.Succeed;
        public int InvocationCount { get; private set; }
        public int WriteCount { get; private set; }

        public Task<ExportResult> ExportAsync(
            Guid expectedDocumentId,
            OutputSettingsDraft draft,
            string? ffmpegPath,
            string? ffprobePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;

            if (Mode == CleanupFailureMode.ThrowBeforePublish)
            {
                var preErr = new IOException("disk write failed before sink completion");
                preErr.Data[ExportCoordinator.OutputPublishedDataKey] = false;
                throw preErr;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(draft.Destination)!);
            File.WriteAllBytes(draft.Destination, pngBytes);
            WriteCount++;

            if (Mode == CleanupFailureMode.ThrowAfterPublish)
            {
                var cleanupErr = new IOException("temporary staging directory locked");
                cleanupErr.Data[ExportCoordinator.OutputPublishedDataKey] = true;
                cleanupErr.Data["MDA.ViewOutput.Phase"] = "sink.dispose";
                cleanupErr.Data["ViewOutputCleanupErrors"] = Array.AsReadOnly<Exception>([cleanupErr, new IOException("sink close failed")]);
                if (wrapped) throw new InvalidOperationException("export wrapper", cleanupErr);
                throw cleanupErr;
            }

            return Task.FromResult(new ExportResult(draft.Request.Plan.FrameCount, 1, "disk-stub"));
        }
    }

    private sealed class CapabilitySpyHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        private readonly List<string[]> _recorded = [];

        public Guid DocumentId => inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;

        public void ClearRecorded() => _recorded.Clear();

        public string[] PopSingleCapabilities()
        {
            string[] single = Assert.Single(_recorded);
            _recorded.Clear();
            return single;
        }

        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
        {
            string[] sorted = capabilities.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            _recorded.Add(sorted);
            return inner.CreateScopedWorkspaceService(callerId, capabilities);
        }

        public CommandHostEditBaseline CaptureActiveEditBaseline(
            IWorkspaceTransaction transaction,
            Action<CommandHostHistoryToken>? onCommitted = null)
            => inner.CaptureActiveEditBaseline(transaction, onCommitted);
        public Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureSceneSnapshotAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostCameraState> CaptureCameraStateAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureCameraStateAsync(expectedDocumentId, cancellationToken);
        public Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid expectedDocumentId, Guid objectId, CancellationToken cancellationToken)
            => inner.CaptureActorMotionAsync(expectedDocumentId, objectId, cancellationToken);
        public Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.UndoAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.RedoAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.NewProjectAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostPlaybackState> SeekAsync(Guid expectedDocumentId, double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken)
            => inner.SeekAsync(expectedDocumentId, frame, runPhysicsPreRoll, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
            => inner.TryRollbackUndoOneStepAsync(expectedToken, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
            => inner.TryRollbackRedoOneStepAsync(expectedToken, cancellationToken);
        public Task<ExportResult> RunExportAsync(Guid expectedDocumentId, OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(expectedDocumentId, draft, ffmpegPath, ffprobePath, cancellationToken);
    }

    private sealed class DocumentSwitchSpyHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        public Func<Task>? OnAfterWorkspaceEdit { get; set; }
        public Func<Task>? OnAfterUndo { get; set; }
        public Func<Task>? OnAfterRedo { get; set; }
        public Func<Task>? OnAfterSeek { get; set; }
        public Func<Task>? OnAfterExport { get; set; }
        public int RollbackUndoCalls { get; private set; }
        public int RollbackRedoCalls { get; private set; }
        public Guid? LastRollbackExpectedDocumentId { get; private set; }
        public CommandHostRollbackStatus? LastRollbackUndoStatus { get; private set; }
        public CommandHostRollbackStatus? LastRollbackRedoStatus { get; private set; }

        public Guid DocumentId => inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;

        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
            => new InterceptingWorkspaceService(inner.CreateScopedWorkspaceService(callerId, capabilities), this);

        public CommandHostEditBaseline CaptureActiveEditBaseline(
            IWorkspaceTransaction transaction,
            Action<CommandHostHistoryToken>? onCommitted = null)
            => inner.CaptureActiveEditBaseline(transaction, onCommitted);

        public Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureSceneSnapshotAsync(expectedDocumentId, cancellationToken);

        public Task<CommandHostCameraState> CaptureCameraStateAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureCameraStateAsync(expectedDocumentId, cancellationToken);

        public Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid expectedDocumentId, Guid objectId, CancellationToken cancellationToken)
            => inner.CaptureActorMotionAsync(expectedDocumentId, objectId, cancellationToken);

        public async Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.UndoAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            Func<Task>? callback = OnAfterUndo;
            if (callback is not null)
            {
                OnAfterUndo = null;
                await callback().ConfigureAwait(false);
            }

            return res;
        }

        public async Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.RedoAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            Func<Task>? callback = OnAfterRedo;
            if (callback is not null)
            {
                OnAfterRedo = null;
                await callback().ConfigureAwait(false);
            }

            return res;
        }

        public Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.NewProjectAsync(expectedDocumentId, cancellationToken);

        public async Task<CommandHostPlaybackState> SeekAsync(
            Guid expectedDocumentId,
            double frame,
            bool runPhysicsPreRoll,
            CancellationToken cancellationToken)
        {
            CommandHostPlaybackState res = await inner.SeekAsync(expectedDocumentId, frame, runPhysicsPreRoll, cancellationToken).ConfigureAwait(false);
            Func<Task>? callback = OnAfterSeek;
            if (callback is not null)
            {
                OnAfterSeek = null;
                await callback().ConfigureAwait(false);
            }

            return res;
        }

        public async Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
        {
            RollbackUndoCalls++;
            LastRollbackExpectedDocumentId = expectedToken.DocumentId;
            CommandHostRollbackStatus status = await inner.TryRollbackUndoOneStepAsync(expectedToken, cancellationToken).ConfigureAwait(false);
            LastRollbackUndoStatus = status;
            return status;
        }

        public async Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
        {
            RollbackRedoCalls++;
            LastRollbackExpectedDocumentId = expectedToken.DocumentId;
            CommandHostRollbackStatus status = await inner.TryRollbackRedoOneStepAsync(expectedToken, cancellationToken).ConfigureAwait(false);
            LastRollbackRedoStatus = status;
            return status;
        }

        public async Task<ExportResult> RunExportAsync(Guid expectedDocumentId, OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
        {
            ExportResult res = await inner.RunExportAsync(expectedDocumentId, draft, ffmpegPath, ffprobePath, cancellationToken).ConfigureAwait(false);
            Func<Task>? callback = OnAfterExport;
            if (callback is not null)
            {
                OnAfterExport = null;
                await callback().ConfigureAwait(false);
            }

            return res;
        }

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
                Func<Task>? callback = owner.OnAfterWorkspaceEdit;
                if (callback is not null)
                {
                    owner.OnAfterWorkspaceEdit = null;
                    await callback().ConfigureAwait(false);
                }

                return res;
            }
        }
    }

    private sealed class CustomCommandHandler(IReadOnlyList<HostCommandRegistration> registrations) : IHostCommandDomainHandler
    {
        public IReadOnlyList<HostCommandRegistration> GetRegistrations() => registrations;
    }

    private sealed class ResettingRevisionHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        private int _syntheticRevision;
        private int _lastInnerRevision;

        public int CurrentSyntheticRevision => _syntheticRevision;
        public Guid DocumentId => inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;

        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
            => new ResettingWorkspaceService(inner.CreateScopedWorkspaceService(callerId, capabilities), this);

        public CommandHostEditBaseline CaptureActiveEditBaseline(
            IWorkspaceTransaction transaction,
            Action<CommandHostHistoryToken>? onCommitted = null)
        {
            CommandHostEditBaseline baseline = inner.CaptureActiveEditBaseline(transaction, onCommitted);
            _lastInnerRevision = baseline.PluginEditRevision;
            return new CommandHostEditBaseline(baseline.DocumentId, _syntheticRevision, baseline.HistoryToken);
        }

        public Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureSceneSnapshotAsync(expectedDocumentId, cancellationToken);

        public Task<CommandHostCameraState> CaptureCameraStateAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureCameraStateAsync(expectedDocumentId, cancellationToken);

        public Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid expectedDocumentId, Guid objectId, CancellationToken cancellationToken)
            => inner.CaptureActorMotionAsync(expectedDocumentId, objectId, cancellationToken);

        public async Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.UndoAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            if (res.Applied && _syntheticRevision > 0)
                _syntheticRevision--;
            return res;
        }

        public async Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.RedoAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            if (res.Applied)
                _syntheticRevision++;
            return res;
        }

        public async Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostHistoryState res = await inner.NewProjectAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            _syntheticRevision = 0;
            return res;
        }

        public Task<CommandHostPlaybackState> SeekAsync(Guid expectedDocumentId, double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken)
            => inner.SeekAsync(expectedDocumentId, frame, runPhysicsPreRoll, cancellationToken);

        public async Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
        {
            CommandHostRollbackStatus status = await inner.TryRollbackUndoOneStepAsync(expectedToken, cancellationToken).ConfigureAwait(false);
            if (status == CommandHostRollbackStatus.Applied && _syntheticRevision > 0)
                _syntheticRevision--;
            return status;
        }

        public async Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
        {
            CommandHostRollbackStatus status = await inner.TryRollbackRedoOneStepAsync(expectedToken, cancellationToken).ConfigureAwait(false);
            if (status == CommandHostRollbackStatus.Applied)
                _syntheticRevision++;
            return status;
        }

        public Task<ExportResult> RunExportAsync(Guid expectedDocumentId, OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(expectedDocumentId, draft, ffmpegPath, ffprobePath, cancellationToken);

        private sealed class ResettingWorkspaceService(IWorkspaceService innerSvc, ResettingRevisionHostAdapter owner) : IWorkspaceService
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
                if (res.Succeeded && res.Revision > owner._lastInnerRevision)
                {
                    owner._lastInnerRevision = res.Revision;
                    owner._syntheticRevision++;
                }

                return new WorkspaceEditResult(res.Succeeded, res.ErrorMessage, owner._syntheticRevision);
            }
        }
    }

    private sealed class SwallowingEditHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        public Guid DocumentId => inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;

        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
            => new SwallowingWorkspaceService(inner.CreateScopedWorkspaceService(callerId, capabilities));

        public CommandHostEditBaseline CaptureActiveEditBaseline(
            IWorkspaceTransaction transaction,
            Action<CommandHostHistoryToken>? onCommitted = null)
            => inner.CaptureActiveEditBaseline(transaction, onCommitted);
        public Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureSceneSnapshotAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostCameraState> CaptureCameraStateAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureCameraStateAsync(expectedDocumentId, cancellationToken);
        public Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid expectedDocumentId, Guid objectId, CancellationToken cancellationToken)
            => inner.CaptureActorMotionAsync(expectedDocumentId, objectId, cancellationToken);
        public Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.UndoAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.RedoAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.NewProjectAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostPlaybackState> SeekAsync(Guid expectedDocumentId, double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken)
            => inner.SeekAsync(expectedDocumentId, frame, runPhysicsPreRoll, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
            => inner.TryRollbackUndoOneStepAsync(expectedToken, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
            => inner.TryRollbackRedoOneStepAsync(expectedToken, cancellationToken);
        public Task<ExportResult> RunExportAsync(Guid expectedDocumentId, OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(expectedDocumentId, draft, ffmpegPath, ffprobePath, cancellationToken);

        private sealed class SwallowingWorkspaceService(IWorkspaceService innerSvc) : IWorkspaceService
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
                try
                {
                    return await innerSvc.EditAsync(undoDescription, action, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return new WorkspaceEditResult(false, ex.Message, 0);
                }
            }
        }
    }

    private sealed class FailingRollbackHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        public Guid DocumentId => inner.DocumentId;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;
        public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
            => inner.CreateScopedWorkspaceService(callerId, capabilities);
        public CommandHostEditBaseline CaptureActiveEditBaseline(
            IWorkspaceTransaction transaction,
            Action<CommandHostHistoryToken>? onCommitted = null)
            => inner.CaptureActiveEditBaseline(transaction, onCommitted);
        public Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureSceneSnapshotAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostCameraState> CaptureCameraStateAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.CaptureCameraStateAsync(expectedDocumentId, cancellationToken);
        public Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid expectedDocumentId, Guid objectId, CancellationToken cancellationToken)
            => inner.CaptureActorMotionAsync(expectedDocumentId, objectId, cancellationToken);
        public Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.UndoAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.RedoAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.NewProjectAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostPlaybackState> SeekAsync(Guid expectedDocumentId, double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken)
            => inner.SeekAsync(expectedDocumentId, frame, runPhysicsPreRoll, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
            => Task.FromResult(CommandHostRollbackStatus.Failed);
        public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken)
            => Task.FromResult(CommandHostRollbackStatus.Failed);
        public Task<ExportResult> RunExportAsync(Guid expectedDocumentId, OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(expectedDocumentId, draft, ffmpegPath, ffprobePath, cancellationToken);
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
