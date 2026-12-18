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
/// Minimal host seam bridging <see cref="HostCommandDispatcher"/> and the 6 domain handlers
/// to the editor workspace, scoped plugin workspace services, history actions, and export runner.
/// </summary>
public interface ICommandHostAdapter
{
    Guid DocumentId { get; }
    bool CanUndo { get; }
    bool CanRedo { get; }

    IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities);

    Task<bool> UndoAsync(CancellationToken cancellationToken);
    Task<bool> RedoAsync(CancellationToken cancellationToken);
    Task<Guid> NewProjectAsync(CancellationToken cancellationToken);

    Task<ExportResult> RunExportAsync(
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken);
}
