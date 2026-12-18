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
        Assert.Null(res.Error.Details);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        Assert.NotEqual(Guid.Empty, switchedDocId);
        Assert.NotEqual(originalDocId, switchedDocId);
        Assert.Equal(switchedDocId, workspace.DocumentId);
        Assert.Equal(1, mutatingDocHost.RollbackUndoCalls);
        Assert.Equal(0, mutatingDocHost.RollbackRedoCalls);
        Assert.Equal(originalDocId, mutatingDocHost.LastRollbackExpectedDocumentId);
        Assert.Equal(CommandHostRollbackStatus.SkippedDocumentChanged, mutatingDocHost.LastRollbackUndoStatus);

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

        CommandResultEnvelope res = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-doc-changed-redo",
            SceneCommandHandler.UndoCommand,
            "caller-a",
            CommandDomainScopes.All,
            documentId: docId,
            payloadJson: "{}"), cts.Token);

        Assert.False(res.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, res.Error!.Code);
        Assert.Null(res.Error.Details);
        Assert.Equal(revBefore, coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, coordinator.EventStream.LatestSequence);

        Assert.NotEqual(Guid.Empty, switchedDocId);
        Assert.NotEqual(originalDocId, switchedDocId);
        Assert.Equal(switchedDocId, workspace.DocumentId);
        Assert.Equal(0, mutatingDocHost.RollbackUndoCalls);
        Assert.Equal(1, mutatingDocHost.RollbackRedoCalls);
        Assert.Equal(originalDocId, mutatingDocHost.LastRollbackExpectedDocumentId);
        Assert.Equal(CommandHostRollbackStatus.SkippedDocumentChanged, mutatingDocHost.LastRollbackRedoStatus);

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
        var dispatcher = new HostCommandDispatcher(failingRollbackHost);
        using var coordinator = new UnifiedCommandCoordinator(dispatcher, new ProjectRevisionState(failingRollbackHost.DocumentId.ToString("D"), 0));

        Guid modelId = await AddModelAsync(coordinator, WriteTestPmx("rb-fail.pmx"));
        string docId = coordinator.RevisionState.DocumentId;

        CommandResultEnvelope res = await SubmitWithCancelOnWorkspaceChangeAsync(
            workspace, coordinator, docId, "cmd-rb-fail",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "WillFailRollback" }));

        Assert.False(res.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, res.Error!.Code);
        Assert.NotNull(res.Error.Details);
        Assert.Contains("Failed to roll back command 'cmd-rb-fail'", res.Error.Details, StringComparison.Ordinal);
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

        // Under the current production contract (MarkCommittedUndoStep enforces the invariant after step 2 commits),
        // single-step RollbackAsync cleanly undoes step 2 (GroundEnabled returns to true) while step 1 (OutlineEnabled)
        // remains on the workspace undo stack until ExecuteWorkspaceEditAsync pre-validates RollbackKind.
        WorkspaceSnapshot snapAfter = await ReadSnapshotAsync(host);
        Assert.True(snapAfter.Settings.GroundEnabled);
        Assert.False(snapAfter.Settings.OutlineEnabled);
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

        public Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken)
            => inner.CaptureEditBaselineAsync(cancellationToken);
        public Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken)
            => inner.CaptureHistoryStateAsync(cancellationToken);
        public Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken)
            => inner.UndoAsync(cancellationToken);
        public Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken)
            => inner.RedoAsync(cancellationToken);
        public Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken)
            => inner.NewProjectAsync(cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.TryRollbackUndoOneStepAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.TryRollbackRedoOneStepAsync(expectedDocumentId, cancellationToken);
        public Task<ExportResult> RunExportAsync(OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);
    }

    private sealed class DocumentSwitchSpyHostAdapter(ICommandHostAdapter inner) : ICommandHostAdapter
    {
        public Func<Task>? OnAfterWorkspaceEdit { get; set; }
        public Func<Task>? OnAfterUndo { get; set; }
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

        public Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken)
            => inner.CaptureEditBaselineAsync(cancellationToken);

        public Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken)
            => inner.CaptureHistoryStateAsync(cancellationToken);

        public async Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.UndoAsync(cancellationToken).ConfigureAwait(false);
            Func<Task>? callback = OnAfterUndo;
            if (callback is not null)
            {
                OnAfterUndo = null;
                await callback().ConfigureAwait(false);
            }

            return res;
        }

        public Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken)
            => inner.RedoAsync(cancellationToken);

        public Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken)
            => inner.NewProjectAsync(cancellationToken);

        public async Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            RollbackUndoCalls++;
            LastRollbackExpectedDocumentId = expectedDocumentId;
            CommandHostRollbackStatus status = await inner.TryRollbackUndoOneStepAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            LastRollbackUndoStatus = status;
            return status;
        }

        public async Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            RollbackRedoCalls++;
            LastRollbackExpectedDocumentId = expectedDocumentId;
            CommandHostRollbackStatus status = await inner.TryRollbackRedoOneStepAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            LastRollbackRedoStatus = status;
            return status;
        }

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

        public async Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken)
        {
            CommandHostEditBaseline baseline = await inner.CaptureEditBaselineAsync(cancellationToken).ConfigureAwait(false);
            _lastInnerRevision = baseline.PluginEditRevision;
            return new CommandHostEditBaseline(baseline.DocumentId, _syntheticRevision);
        }

        public Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken)
            => inner.CaptureHistoryStateAsync(cancellationToken);

        public async Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.UndoAsync(cancellationToken).ConfigureAwait(false);
            if (res.Applied && _syntheticRevision > 0)
                _syntheticRevision--;
            return res;
        }

        public async Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken)
        {
            CommandHostHistoryStepResult res = await inner.RedoAsync(cancellationToken).ConfigureAwait(false);
            if (res.Applied)
                _syntheticRevision++;
            return res;
        }

        public async Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken)
        {
            CommandHostHistoryState res = await inner.NewProjectAsync(cancellationToken).ConfigureAwait(false);
            _syntheticRevision = 0;
            return res;
        }

        public async Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostRollbackStatus status = await inner.TryRollbackUndoOneStepAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            if (status == CommandHostRollbackStatus.Applied && _syntheticRevision > 0)
                _syntheticRevision--;
            return status;
        }

        public async Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        {
            CommandHostRollbackStatus status = await inner.TryRollbackRedoOneStepAsync(expectedDocumentId, cancellationToken).ConfigureAwait(false);
            if (status == CommandHostRollbackStatus.Applied)
                _syntheticRevision++;
            return status;
        }

        public Task<ExportResult> RunExportAsync(OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);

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

        public Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken)
            => inner.CaptureEditBaselineAsync(cancellationToken);
        public Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken)
            => inner.CaptureHistoryStateAsync(cancellationToken);
        public Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken)
            => inner.UndoAsync(cancellationToken);
        public Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken)
            => inner.RedoAsync(cancellationToken);
        public Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken)
            => inner.NewProjectAsync(cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.TryRollbackUndoOneStepAsync(expectedDocumentId, cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => inner.TryRollbackRedoOneStepAsync(expectedDocumentId, cancellationToken);
        public Task<ExportResult> RunExportAsync(OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);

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
        public Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken)
            => inner.CaptureEditBaselineAsync(cancellationToken);
        public Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken)
            => inner.CaptureHistoryStateAsync(cancellationToken);
        public Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken)
            => inner.UndoAsync(cancellationToken);
        public Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken)
            => inner.RedoAsync(cancellationToken);
        public Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken)
            => inner.NewProjectAsync(cancellationToken);
        public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => Task.FromResult(CommandHostRollbackStatus.Failed);
        public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
            => Task.FromResult(CommandHostRollbackStatus.Failed);
        public Task<ExportResult> RunExportAsync(OutputSettingsDraft draft, string? ffmpegPath, string? ffprobePath, CancellationToken cancellationToken)
            => inner.RunExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);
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
