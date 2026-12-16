// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;

namespace Mda.App;

/// <summary>A stable output option whose displayed label can change without replacing the selected item.</summary>
public sealed class OutputSettingsChoice(Func<string> label) : INotifyPropertyChanged
{
    public string Label => label();
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLabel() => PropertyChanged?.Invoke(this, new(nameof(Label)));
    public override string ToString() => Label;
}
