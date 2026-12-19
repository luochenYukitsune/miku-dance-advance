// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;

namespace Mda.App.Commands;

/// <summary>
/// Injectable offline export executor used by <see cref="ExportCommandHandler"/>.
/// Defaults to <see cref="EditorExportService"/> in production and can be replaced with a pure-CPU stub in tests.
/// </summary>
public interface IExportCommandRunner
{
    Task<ExportResult> ExportAsync(
        Guid expectedDocumentId,
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken);
}

/// <summary>
/// Opaque pre-command workspace and history checkpoint captured for a committed transactional edit,
/// enabling atomic restoration of both live state and pre-command undo/redo stacks upon cancellation.
/// </summary>
public sealed class CommandHostEditRollbackCheckpoint
{
    internal CommandHostEditRollbackCheckpoint(PluginEditRollbackCheckpoint checkpoint)
    {
        Checkpoint = checkpoint ?? throw new ArgumentNullException(nameof(checkpoint));
    }

    internal PluginEditRollbackCheckpoint Checkpoint { get; }
}

/// <summary>
/// Exact document and history-stack token captured atomically on the UI owner thread
/// immediately upon commit (edit, undo, or redo) so cancellation rollback can verify
/// that no intervening document switch or history mutation occurred before replaying.
/// </summary>
public readonly record struct CommandHostHistoryToken(
    Guid DocumentId,
    long HistoryVersion,
    long TopUndoEntryId,
    long TopRedoEntryId,
    bool HasExactHistoryIdentity = true,
    CommandHostEditRollbackCheckpoint? EditRollbackCheckpoint = null);

/// <summary>
/// Live workspace edit baseline captured atomically inside an active <see cref="IWorkspaceService.EditAsync"/>
/// transaction on the UI owner thread before the command's mutation delegate executes.
/// </summary>
public readonly record struct CommandHostEditBaseline(
    Guid DocumentId,
    int PluginEditRevision,
    CommandHostHistoryToken HistoryToken);

/// <summary>
/// Read-only document identity and history stack availability captured on the UI owner thread.
/// </summary>
public readonly record struct CommandHostHistoryState(Guid DocumentId, bool CanUndo, bool CanRedo);

/// <summary>
/// Read-only workspace snapshot paired atomically with its matching history availability
/// captured in a single UI-owner read on the verified target document.
/// </summary>
public sealed record CommandHostSceneSnapshot(WorkspaceSnapshot Snapshot, CommandHostHistoryState History);

/// <summary>
/// Read-only camera pose paired atomically with its camera keyframe count
/// captured in a single UI-owner read on the verified target document.
/// </summary>
public sealed record CommandHostCameraState(CameraSnapshot Camera, int KeyframeCount);

/// <summary>
/// Live timeline playback state captured atomically on the UI owner thread after a seek completes.
/// </summary>
public readonly record struct CommandHostPlaybackState(double CurrentFrame, uint DurationFrames, bool IsPlaying);

/// <summary>
/// Result of an atomic UI-thread history replay step (<see cref="ICommandHostAdapter.UndoAsync"/>
/// or <see cref="ICommandHostAdapter.RedoAsync"/>) together with the resulting history state and rollback token.
/// </summary>
public readonly record struct CommandHostHistoryStepResult(
    bool Applied,
    Guid DocumentId,
    bool CanUndo,
    bool CanRedo,
    CommandHostHistoryToken HistoryToken = default);

/// <summary>
/// Result of an atomic single-step rollback conditioned on an unchanged document identity
/// and exact top-of-stack history entry identity.
/// </summary>
public enum CommandHostRollbackStatus
{
    Applied = 0,
    SkippedDocumentChanged = 1,
    Failed = 2,
    SkippedHistoryChanged = 3
}

/// <summary>
/// Minimal host seam bridging <see cref="HostCommandDispatcher"/> and the 6 domain handlers
/// to the editor workspace, scoped plugin workspace services, history actions, and export runner.
/// </summary>
public interface ICommandHostAdapter
{
    Guid DocumentId { get; }
    bool CanUndo { get; }
    bool CanRedo { get; }

    IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities);

    CommandHostEditBaseline CaptureActiveEditBaseline(
        IWorkspaceTransaction transaction,
        Action<CommandHostHistoryToken>? onCommitted = null);
    Task<CommandHostSceneSnapshot> CaptureSceneSnapshotAsync(Guid expectedDocumentId, CancellationToken cancellationToken);
    Task<CommandHostCameraState> CaptureCameraStateAsync(Guid expectedDocumentId, CancellationToken cancellationToken);
    Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid expectedDocumentId, Guid objectId, CancellationToken cancellationToken);

    Task<CommandHostHistoryStepResult> UndoAsync(Guid expectedDocumentId, CancellationToken cancellationToken);
    Task<CommandHostHistoryStepResult> RedoAsync(Guid expectedDocumentId, CancellationToken cancellationToken);
    Task<CommandHostHistoryState> NewProjectAsync(Guid expectedDocumentId, CancellationToken cancellationToken);
    Task<CommandHostPlaybackState> SeekAsync(
        Guid expectedDocumentId,
        double frame,
        bool runPhysicsPreRoll,
        CancellationToken cancellationToken);

    Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken);
    Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(CommandHostHistoryToken expectedToken, CancellationToken cancellationToken);

    Task<ExportResult> RunExportAsync(
        Guid expectedDocumentId,
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken);
}
