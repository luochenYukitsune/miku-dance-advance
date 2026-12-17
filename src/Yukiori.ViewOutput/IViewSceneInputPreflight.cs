// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.ViewOutput;

/// <summary>Optional same-sample input validation before the owner advances or an export sink begins.
/// Implementations must not evaluate another pose, submit GPU work or mutate the supplied snapshot.</summary>
public interface IViewSceneInputPreflight
{
    void ValidateSceneInputs(PreviewFrame frame);
}
