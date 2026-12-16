// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;

namespace Mda.App;

/// <summary>Stable items keep the selected memory policy when their translated labels change.</summary>
public sealed class EditorCaptureMemoryChoice(string key) : INotifyPropertyChanged
{
    public string Label => EditorLocalization.Text(key);
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLocalization() => PropertyChanged?.Invoke(this, new(nameof(Label)));
    internal static IReadOnlyList<EditorCaptureMemoryChoice> Create() =>
        [new("自动"), new("Mda.Text.CaptureMemory.PreferSpeed"), new("Mda.Text.CaptureMemory.LowMemory")];
}
