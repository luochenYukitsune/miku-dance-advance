// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

public partial class EditorWindow
{
    /// <summary>OS file-open uses the same guarded project/import operations as the menu.</summary>
    internal async Task<bool> OpenAssociatedFileAsync(EditorFileOpenRequest request)
    {
        try
        {
            if (_shell is not { IsBusy: false } shell) return false;
            switch (request.Kind)
            {
                case EditorFileOpenKind.Project:
                    if (request.ProjectFormat != shell.Workspace.ProjectFormat)
                        throw EditorLocalization.NotSupported("Mda.Text.FileOpen.EngineMismatch");
                    var document = shell.Workspace.DocumentId;
                    return await CheckUnsavedAsync() && ReferenceEquals(shell, _shell) && shell.Workspace.DocumentId == document
                        && await OpenProjectPathAsync(request.FullPath);
                case EditorFileOpenKind.Pmm:
                {
                    bool openedPmm = await OpenPmmAsync(request.FullPath, checkUnsavedBeforeAdopt: true);
                    if (openedPmm) RememberOpenedOrSavedProject(request.FullPath);
                    else if (ReferenceEquals(shell, _shell) && shell.ActivityState != EditorActivityState.Failed)
                        shell.MarkOperationCancelled();
                    return openedPmm;
                }
                case EditorFileOpenKind.Model:
                    return await ImportModelAsync(request.FullPath);
                case EditorFileOpenKind.Motion when shell.HasProject:
                    return await ImportMotionAsync(request.FullPath);
                case EditorFileOpenKind.Motion:
                case EditorFileOpenKind.Pose:
                    if (shell.Browser.SelectedModel is null)
                    {
                        if (!await EditorDialogs.ConfirmAsync(this, EditorLocalization.Text("载入模型"),
                            EditorLocalization.Format("Mda.Text.FileOpen.NeedsModel", Path.GetFileName(request.FullPath)),
                            EditorLocalization.Text("载入模型"))) return false;
                        if (!await ImportModelAsync(null) || shell.Browser.SelectedModel is null) return false;
                    }
                    return request.Kind == EditorFileOpenKind.Motion
                        ? await ImportMotionAsync(request.FullPath)
                        : await ImportPoseAsync(request.FullPath);
                default: throw new ArgumentOutOfRangeException(nameof(request));
            }
        }
        catch (Exception error) { await ShowErrorAsync(error); }
        return false;
    }
}
