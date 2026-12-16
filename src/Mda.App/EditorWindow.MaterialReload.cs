// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Interactivity;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class EditorWindow
{
    private async void ReloadSelectedModelMaterials(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || shell.Browser.SelectedModel is not { } selected)
            return;
        if (!CommitPendingInlineLighting())
            return;
        shell.StopPlayback();
        await ExecuteAsync(Text("Mda.Text.Materials.Reloading"), async token =>
        {
            var result = await shell.Workspace.ReloadModelMaterialsAsync(selected.ObjectId, token);
            shell.OperationStatus = Format("Mda.Text.Materials.ReloadCompleteSingle", result.SingleModelName ?? selected.Name);
        });
    }

    private async void ReloadAllMaterials(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || shell.Workspace.Session is null)
            return;
        if (!CommitPendingInlineLighting())
            return;
        shell.StopPlayback();
        await ExecuteAsync(Text("Mda.Text.Materials.Reloading"), async token =>
        {
            var result = await shell.Workspace.ReloadAllMaterialsAsync(token);
            shell.OperationStatus = result.ReloadedAccessoryCount > 0
                ? Format("Mda.Text.Materials.ReloadCompleteAllWithAccessories", result.ReloadedModelCount, result.ReloadedAccessoryCount)
                : Format("Mda.Text.Materials.ReloadCompleteAll", result.ReloadedModelCount);
        });
    }
}
