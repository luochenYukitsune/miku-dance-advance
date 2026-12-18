// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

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
    private readonly IExportCommandRunner _exportRunner;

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
        _exportRunner = exportRunner ?? new EditorExportServiceCommandRunner(_workspace);
    }

    public Guid DocumentId => _workspace.DocumentId;
    public bool CanUndo => _workspace.CanUndo;
    public bool CanRedo => _workspace.CanRedo;

    public IWorkspaceService CreateScopedWorkspaceService(string callerId, IReadOnlySet<string> capabilities)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callerId);
        ArgumentNullException.ThrowIfNull(capabilities);
        return _workspace.CreateScopedWorkspaceService(new PluginServiceScope(callerId, _hostInfo, capabilities));
    }

    public async Task<CommandHostEditBaseline> CaptureEditBaselineAsync(CancellationToken cancellationToken)
    {
        Guid documentId = default;
        IWorkspaceService probe = _workspace.CreateScopedWorkspaceService(
            new PluginServiceScope("mda.host.baseline-probe", _hostInfo, CommandDomainScopes.ReadOnlyCapabilities));
        WorkspaceEditResult probeResult = await probe.EditAsync(
            "Probe workspace edit revision",
            _ =>
            {
                documentId = _workspace.DocumentId;
                return ValueTask.CompletedTask;
            },
            cancellationToken).ConfigureAwait(false);
        if (!probeResult.Succeeded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(probeResult.ErrorMessage ?? "Failed to capture workspace edit baseline.");
        }

        return new CommandHostEditBaseline(documentId, probeResult.Revision);
    }

    public Task<CommandHostHistoryState> CaptureHistoryStateAsync(CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(
            () => Task.FromResult(new CommandHostHistoryState(_workspace.DocumentId, _workspace.CanUndo, _workspace.CanRedo)),
            cancellationToken);

    public Task<CommandHostHistoryStepResult> UndoAsync(CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            Guid documentIdBefore = _workspace.DocumentId;
            bool applied = _workspace.Undo();
            return Task.FromResult(new CommandHostHistoryStepResult(applied, documentIdBefore, _workspace.CanUndo, _workspace.CanRedo));
        }, cancellationToken);

    public Task<CommandHostHistoryStepResult> RedoAsync(CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            Guid documentIdBefore = _workspace.DocumentId;
            bool applied = _workspace.Redo();
            return Task.FromResult(new CommandHostHistoryStepResult(applied, documentIdBefore, _workspace.CanUndo, _workspace.CanRedo));
        }, cancellationToken);

    public Task<CommandHostHistoryState> NewProjectAsync(CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            _workspace.New();
            return Task.FromResult(new CommandHostHistoryState(_workspace.DocumentId, _workspace.CanUndo, _workspace.CanRedo));
        }, cancellationToken);

    public Task<CommandHostRollbackStatus> TryRollbackUndoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            if (_workspace.DocumentId != expectedDocumentId)
                return Task.FromResult(CommandHostRollbackStatus.SkippedDocumentChanged);
            return Task.FromResult(_workspace.Undo()
                ? CommandHostRollbackStatus.Applied
                : CommandHostRollbackStatus.Failed);
        }, cancellationToken);

    public Task<CommandHostRollbackStatus> TryRollbackRedoOneStepAsync(Guid expectedDocumentId, CancellationToken cancellationToken)
        => _workspace.ExecuteOnUiOwnerAsync(() =>
        {
            if (_workspace.DocumentId != expectedDocumentId)
                return Task.FromResult(CommandHostRollbackStatus.SkippedDocumentChanged);
            return Task.FromResult(_workspace.Redo()
                ? CommandHostRollbackStatus.Applied
                : CommandHostRollbackStatus.Failed);
        }, cancellationToken);

    public Task<ExportResult> RunExportAsync(
        OutputSettingsDraft draft,
        string? ffmpegPath,
        string? ffprobePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return _exportRunner.ExportAsync(draft, ffmpegPath, ffprobePath, cancellationToken);
    }

    private sealed class EditorExportServiceCommandRunner(EditorProjectWorkspace workspace) : IExportCommandRunner
    {
        public Task<ExportResult> ExportAsync(
            OutputSettingsDraft draft,
            string? ffmpegPath,
            string? ffprobePath,
            CancellationToken cancellationToken)
            => workspace.ExecuteOnUiOwnerAsync(
                () => EditorExportService.ExportAsync(workspace, draft, ffmpegPath, ffprobePath, progress: null, token: cancellationToken),
                cancellationToken);
    }
}
