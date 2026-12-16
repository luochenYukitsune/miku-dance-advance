// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;

namespace Mda.App;

/// <summary>Stable choice identity while its visible label follows the application language.</summary>
public sealed class EditorSurfaceOrderChoice(string key) : INotifyPropertyChanged
{
    public string Label => EditorLocalization.Text(key);
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLocalization() => PropertyChanged?.Invoke(this, new(nameof(Label)));
    internal static IReadOnlyList<EditorSurfaceOrderChoice> Create() =>
        [new("Mda.Text.SurfaceOrder.OpaqueFirst"), new("Mda.Text.SurfaceOrder.Original")];
}
