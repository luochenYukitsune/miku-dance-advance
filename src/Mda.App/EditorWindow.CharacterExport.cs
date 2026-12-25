// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class EditorWindow
{
    internal async Task ExportCharacterAsync(EditorModelItem item)
    {
        if (_shell is not { CanEditWorkspace: true } shell || shell.Browser.SelectedModel != item) return;
        string? path = await PickSaveFileAsync(new()
        {
            Title = Text("Mda.Text.CharEdit.Export"),
            DefaultExtension = "pmx",
            ShowOverwritePrompt = false,
            FileTypeChoices = [new("PMX") { Patterns = ["*.pmx"] }]
        });
        if (path is null) return;
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException(Text("Mda.Text.CharEdit.Existing"));
        if (shell != _shell || shell.Browser.SelectedModel != item || !shell.CanEditWorkspace)
            throw new InvalidOperationException(Text("Mda.Text.CharEdit.Stale"));
        await ExecuteAsync(Text("Mda.Text.CharEdit.Exporting"), async token =>
        {
            await shell.Workspace.ExportCharacterAsync(item, path, token);
            shell.OperationStatus = Text("导出完成：") + path;
        });
    }
}
