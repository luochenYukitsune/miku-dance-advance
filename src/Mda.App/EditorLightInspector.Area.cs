// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;

namespace Mda.App;

public partial class EditorLightInspector
{
    private bool selectingLightKind;
    private void CommitLightKind(object? sender, SelectionChangedEventArgs args)
    {
        if (refreshing || committing || selectingLightKind || recoveryRestoreDepth != 0 || !modernParameters
            || sender is not ComboBox { DataContext: EditorNativeLightItem item, SelectedIndex: >= 0 } choice
            || !ReferenceEquals(item, ViewModel?.SelectedLight)
            || source.Lights.FirstOrDefault(light => light.Id == item.Id) is not { } committed
            || (int)committed.Kind == choice.SelectedIndex) return;
        selectingLightKind = true;
        try
        {
            if (EditStartingRequested?.Invoke() == false) { choice.SelectedIndex = item.KindIndex; return; }
            item.KindIndex = choice.SelectedIndex;
            TryCommit();
        }
        finally { selectingLightKind = false; }
    }
}
