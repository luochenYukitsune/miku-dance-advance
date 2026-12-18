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
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken);
}

/// <summary>
/// Read-only workspace edit baseline sampled on the UI owner thread immediately before
/// <see cref="IWorkspaceService.EditAsync"/> to determine whether the transaction committed
/// a new undo step on the same document.
/// </summary>
public readonly record struct CommandHostEditBaseline(Guid DocumentId, int PluginEditRevision);

/// <summary>
/// Read-only document identity and history stack availability captured on the UI owner thread.
/// </summary>
public readonly record struct CommandHostHistoryState(Guid DocumentId, bool CanUndo, bool CanRedo);

/// <summary>
/// Result of an atomic UI-thread history replay step (<see cref="ICommandHostAdapter.UndoAsync"/>
/// or <see cref="ICommandHostAdapter.RedoAsync"/>) together with the resulting history state.
/// </summary>
public readonly record struct CommandHostHistoryStepResult(bool Applied, Guid DocumentId, bool CanUndo, bool CanRedo);

/// <summary>
/// Result of an atomic single-step rollback conditioned on an unchanged document identity.
/// </summary>
public enum CommandHostRollbackStatus
{
    Applied = 0,
    SkippedDocumentChanged = 1,
    Failed = 2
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

    Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken);
    Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken);

    Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken);
    Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken);
    Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken);

    Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken);
    Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken);

    Task<ExportResult> RunExportAsync(
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken);
}
