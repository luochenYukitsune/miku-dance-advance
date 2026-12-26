// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application.Commands;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;

namespace Mda.App.Commands;

/// <summary>
/// Production <see cref="ICommandHostAdapter"/> backed directly by <see cref="EditorProjectWorkspace"/>
/// and <see cref="EditorExportService"/> (with optional <see cref="IExportCommandRunner"/> override for tests).
/// </summary>
public sealed class EditorWorkspaceCommandHostAdapter : ICommandHostAdapter
{
    private readonly EditorProjectWorkspace _workspace;
    private readonly PluginHostInfo _hostInfo;
    private readonly IExportCommandRunner? _exportRunner;
    private (ProjectRevisionState State, long? Expected)? RevisionGuard { get; init; }
    internal ProjectRevision? ObservedRevision { get; private set; }
    private CommandEnvelope? Envelope { get; init; }
    internal object EditOrigin { get; private init; } = new();

    // Keep the target on this execution, including when UI dispatch is delayed or loses ExecutionContext.
    internal EditorWorkspaceCommandHostAdapter ForRevision(ProjectRevisionState state, CommandEnvelope envelope) =>
        new(_workspace, _hostInfo, _exportRunner) { EditOrigin = EditOrigin, RevisionGuard = (state, envelope.ExpectedRevision), Envelope = envelope };

    public EditorWorkspaceCommandHostAdapter(
        EditorProjectWorkspace workspace,
        PluginHostInfo? hostInfo = null,
        IExportCommandRunner? exportRunner = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _hostInfo = hostInfo ?? new PluginHostInfo(
            typeof(EditorWorkspaceCommandHostAdapter).Assembly.GetName().Version ?? new Version(0, 1, 0),
            PluginHostInfo.CurrentApiVersion,
            "en");
        _exportRunner = exportRunner;
    }

    public Guid DocumentId => _workspace.DocumentId;
    public bool CanUndo => _workspace.CanUndo;
    public bool CanRedo => _workspace.CanRedo;

    public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callerId);
        ArgumentNullException.ThrowIfNull(capabilities);
        return _workspace.CreateScopedWorkspaceService(
            new PluginServiceScope(callerId, _hostInfo, capabilities), VerifyRevision);
    }

    public CommandHostEditBaseline CaptureActiveEditBaseline(
        IWorkspaceTransaction transaction,
        Action<CommandHostHistoryToken>? onCommitted = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        VerifyRevision();
        CommandHostHistoryToken currentToken = CaptureCurrentHistoryToken();
        var staged = transaction as WorkspacePluginStagedTransaction;
        if (staged is not null && Envelope is { } request)
            staged.CheckOverwrite = bound => request.AuthorizeEffect(new(request.CommandName, Sensitive: true, TargetBound: bound));

        if (onCommitted is not null)
        {
            _workspace.AttachActivePluginEditCommitObserver(EditOrigin, snapshot =>
            {
                if (_workspace.PeekHistory(true) is { } entry && entry.EntryId == snapshot.TopUndoEntryId &&
                    entry.EntryId != currentToken.TopUndoEntryId)
                {
                    entry.CommandName = Envelope?.CommandName;
                    entry.InsertedKey = staged?.InsertedKey == true;
                    entry.ReplacedKey = staged?.ReplacedKey == true;
                }
                onCommitted(new CommandHostHistoryToken(
                    snapshot.DocumentId,
                    snapshot.HistoryVersion,
                    snapshot.TopUndoEntryId,
                    snapshot.TopRedoEntryId,
                    HasExactHistoryIdentity: true,
                    EditRollbackCheckpoint: snapshot.RollbackCheckpoint is { } checkpoint
                        ? new CommandHostEditRollbackCheckpoint(checkpoint)
                        : null));
            });
        }

        return new CommandHostEditBaseline(
            currentToken.DocumentId,
            _workspace.PluginEditRevision,
            currentToken);
    }

    public Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(
        Guid expectedDocumentId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);

        return _workspace.CaptureReadOnlyOnUiOwnerAsync(() =>
        {
            Guid activeDocId = _workspace.DocumentId;
            ThrowIfDocumentMismatch(activeDocId, expectedDocumentId);
            WorkspaceSnapshot snapshot = _workspace.GetOrBuildWorkspaceSnapshot();
            var history = new CommandHostHistoryState(activeDocId, _workspace.CanUndo, _workspace.CanRedo);
            return new CommandHostSceneSnapshot(snapshot, history);
        }, cancellationToken);
    }

    public Task<CommandHostCameraState> CaptureCameraStateAsync(
        Guid expectedDocumentId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);

        return _workspace.CaptureReadOnlyOnUiOwnerAsync(() =>
        {
            ThrowIfDocumentMismatch(_workspace.DocumentId, expectedDocumentId);
            WorkspaceSnapshot snapshot = _workspace.GetOrBuildWorkspaceSnapshot();
            int keyframeCount = 0;
            if (snapshot.HasProject && _workspace.Session is { } session)
            {
                var authored = session.CaptureAuthoredContent();
                SceneTracksSnapshot tracks = WorkspaceSnapshotBuilder.BuildSceneTracksSnapshot(
                    authored.SceneMotion?.Motion,
                    session.PmmControls);
                keyframeCount = tracks.CameraKeyframes.Count;
            }

            return new CommandHostCameraState(snapshot.Scene.Camera, keyframeCount);
        }, cancellationToken);
    }

    public Task<ActorMotionSnapshot> CaptureActorMotionAsync(
        Guid expectedDocumentId,
        Guid objectId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);

        return _workspace.CaptureReadOnlyOnUiOwnerAsync(() =>
        {
            ThrowIfDocumentMismatch(_workspace.DocumentId, expectedDocumentId);
            var session = _workspace.Session ?? throw new InvalidOperationException("No project is currently open.");
            var authored = session.CaptureAuthoredContent();
            var actor = authored.Motions.FirstOrDefault(m => m.ObjectId == objectId)
                ?? throw new KeyNotFoundException($"Model '{objectId:D}' was not found in the active project.");
            return WorkspaceSnapshotBuilder.BuildActorMotionSnapshot(actor);
        }, cancellationToken);
    }

    private void AuthorizeHistory(bool undoing)
    {
        if (Envelope is null || _workspace.PeekHistory(undoing) is not { } entry)
            return;

        // Resolve on the UI owner immediately before replay. Untagged local edits cannot
        // be attributed to an authorized tool and are left for the local editor.
        Envelope.AuthorizeEffect(undoing ? UndoEffect(entry) : new(entry.CommandName, Sensitive: entry.ReplacedKey));
    }

    private static CommandEditEffect UndoEffect(WorkspaceHistoryEntry entry) => entry.CommandName switch
    {
        CharacterCommandHandler.AddCommand => new(CharacterCommandHandler.RemoveCommand),
        LightingCommandHandler.NativeAddCommand => new(LightingCommandHandler.NativeRemoveCommand),
        LightingCommandHandler.GroupAddCommand => new(LightingCommandHandler.GroupRemoveCommand),
        CharacterCommandHandler.RemoveCommand => new(CharacterCommandHandler.AddCommand, Sensitive: true),
        LightingCommandHandler.NativeRemoveCommand => new(LightingCommandHandler.NativeAddCommand, Sensitive: true),
        LightingCommandHandler.GroupRemoveCommand => new(LightingCommandHandler.GroupAddCommand, Sensitive: true),
        MotionCommandHandler.BoneRemoveCommand => new(MotionCommandHandler.BoneSetCommand, Sensitive: true),
        MotionCommandHandler.MorphRemoveCommand => new(MotionCommandHandler.MorphSetCommand, Sensitive: true),
        MotionCommandHandler.BoneSetCommand when entry.InsertedKey =>
            new(MotionCommandHandler.BoneRemoveCommand, entry.ReplacedKey ? entry.CommandName : null),
        MotionCommandHandler.MorphSetCommand when entry.InsertedKey =>
            new(MotionCommandHandler.MorphRemoveCommand, entry.ReplacedKey ? entry.CommandName : null),
        _ => new(entry.CommandName, Sensitive: entry.ReplacedKey || entry.InsertedKey)
    };

    public Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);
        return _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid documentIdBefore = _workspace.DocumentId;
            ThrowIfDocumentMismatch(documentIdBefore, expectedDocumentId);

            AuthorizeHistory(undoing: true);
            bool applied = _workspace.ReplayHistory(undoing: true, origin: EditOrigin);
            CommandHostHistoryToken token = CaptureCurrentHistoryToken();
            return Task.FromResult(new CommandHostHistoryStepResult(
                applied,
                documentIdBefore,
                _workspace.CanUndo,
                _workspace.CanRedo,
                token));
        }, cancellationToken);
    }

    public Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);
        return _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid documentIdBefore = _workspace.DocumentId;
            ThrowIfDocumentMismatch(documentIdBefore, expectedDocumentId);

            AuthorizeHistory(undoing: false);
            bool applied = _workspace.ReplayHistory(undoing: false, origin: EditOrigin);
            CommandHostHistoryToken token = CaptureCurrentHistoryToken();
            return Task.FromResult(new CommandHostHistoryStepResult(
                applied,
                documentIdBefore,
                _workspace.CanUndo,
                _workspace.CanRedo,
                token));
        }, cancellationToken);
    }

    public Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);

        return _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            // Last cancellation and target-document checks before crossing the irreversible _workspace.New() boundary.
            cancellationToken.ThrowIfCancellationRequested();
            Guid documentIdBefore = _workspace.DocumentId;
            ThrowIfDocumentMismatch(documentIdBefore, expectedDocumentId);

            try
            {
                _workspace.New();
            }
            catch (OperationCanceledException) when (_workspace.DocumentId != documentIdBefore)
            {
                // _workspace.New() already replaced the document and cleared history; complete
                // the commit boundary so the coordinator switches to the new DocumentId atomically.
            }

            return Task.FromResult(new CommandHostHistoryState(_workspace.DocumentId, _workspace.CanUndo, _workspace.CanRedo));
        }, cancellationToken);
    }

    public async Task<CommandHostPlaybackState> SeekAsync(
        Guid expectedDocumentId,
        double frame,
        bool runPhysicsPreRoll,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);

        WorkspaceSeekResult result = await _workspace.SeekPlaybackAsync(
            frame,
            runPhysicsPreRoll,
            activeDocumentId => ThrowIfDocumentMismatch(activeDocumentId, expectedDocumentId),
            cancellationToken).ConfigureAwait(false);

        return new CommandHostPlaybackState(result.CurrentFrame, result.DurationFrames, result.IsPlaying);
    }

    public async Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(
        CommandHostHistoryToken expectedToken,
        CancellationToken cancellationToken)
    {
        if (expectedToken.EditRollbackCheckpoint is { } editCheckpoint)
        {
            PluginEditRollbackStatus status = await _workspace.TryRollbackCommittedPluginEditAsync(
                editCheckpoint.Checkpoint,
                EditOrigin,
                expectedToken.DocumentId,
                expectedToken.HistoryVersion,
                expectedToken.TopUndoEntryId,
                expectedToken.TopRedoEntryId,
                cancellationToken).ConfigureAwait(false);
            return status switch
            {
                PluginEditRollbackStatus.Applied => CommandHostRollbackStatus.Applied,
                PluginEditRollbackStatus.SkippedDocumentChanged => CommandHostRollbackStatus.SkippedDocumentChanged,
                PluginEditRollbackStatus.SkippedHistoryChanged => CommandHostRollbackStatus.SkippedHistoryChanged,
                _ => CommandHostRollbackStatus.Failed
            };
        }

        return await _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            if (_workspace.DocumentId != expectedToken.DocumentId)
                return Task.FromResult(CommandHostRollbackStatus.SkippedDocumentChanged);

            if (expectedToken.HasExactHistoryIdentity)
            {
                CommandHostHistoryToken current = CaptureCurrentHistoryToken();
                if (current.HistoryVersion != expectedToken.HistoryVersion
                    || expectedToken.TopUndoEntryId == 0
                    || current.TopUndoEntryId != expectedToken.TopUndoEntryId
                    || current.TopRedoEntryId != expectedToken.TopRedoEntryId)
                {
                    return Task.FromResult(CommandHostRollbackStatus.SkippedHistoryChanged);
                }
            }

            return Task.FromResult(_workspace.ReplayHistory(undoing: true, origin: EditOrigin)
                ? CommandHostRollbackStatus.Applied
                : CommandHostRollbackStatus.Failed);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(
        CommandHostHistoryToken expectedToken,
        CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            if (_workspace.DocumentId != expectedToken.DocumentId)
                return Task.FromResult(CommandHostRollbackStatus.SkippedDocumentChanged);

            if (expectedToken.HasExactHistoryIdentity)
            {
                CommandHostHistoryToken current = CaptureCurrentHistoryToken();
                if (current.HistoryVersion != expectedToken.HistoryVersion
                    || expectedToken.TopRedoEntryId == 0
                    || current.TopRedoEntryId != expectedToken.TopRedoEntryId
                    || current.TopUndoEntryId != expectedToken.TopUndoEntryId)
                {
                    return Task.FromResult(CommandHostRollbackStatus.SkippedHistoryChanged);
                }
            }

            return Task.FromResult(_workspace.ReplayHistory(undoing: false, origin: EditOrigin)
                ? CommandHostRollbackStatus.Applied
                : CommandHostRollbackStatus.Failed);
        }, cancellationToken);

    private CommandHostHistoryToken CaptureCurrentHistoryToken()
        => new(
            _workspace.DocumentId,
            _workspace.HistoryVersion,
            _workspace.TopUndoEntryId,
            _workspace.TopRedoEntryId,
            HasExactHistoryIdentity: true);

    public Task<ExportResult> RunExportAsync(
        Guid expectedDocumentId,
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfEmptyExpectedDocumentId(expectedDocumentId);
        VerifyRevision();
        if (_exportRunner is not null)
            return _exportRunner.ExportAsync(expectedDocumentId, draft, ffmpegPath, ffprobePath, cancellationToken);

        return _workspace.ExecuteOnUiOwnerAsync(
            () => EditorExportService.ExportWithDocumentGuardAsync(
                _workspace,
                draft,
                ffmpegPath,
                ffprobePath,
                activeDocumentId => ThrowIfDocumentMismatch(activeDocumentId, expectedDocumentId),
                progress: null,
                token: cancellationToken),
            cancellationToken);
    }

    private static void ThrowIfEmptyExpectedDocumentId(Guid expectedDocumentId)
    {
        if (expectedDocumentId == Guid.Empty)
        {
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.RevisionConflict,
                $"Command target document '{expectedDocumentId:D}' is not a valid host document identifier."));
        }
    }

    private void ThrowIfDocumentMismatch(Guid activeDocumentId, Guid expectedDocumentId)
    {
        VerifyRevision();
        if (activeDocumentId != expectedDocumentId)
        {
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.RevisionConflict,
                $"Active workspace document '{activeDocumentId:D}' no longer matches command target document '{expectedDocumentId:D}'."));
        }
    }

    private void VerifyRevision()
    {
        if (RevisionGuard is not { } guard)
            return;
        var observed = guard.State.Current;
        if (guard.Expected is long expected && observed.Revision != expected)
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.RevisionConflict, "The workspace changed before the command reached its owner."));
        ObservedRevision = observed;
    }
}
