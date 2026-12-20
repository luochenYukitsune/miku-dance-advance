// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

internal static class EditorModelName
{
    // Preserve an existing imported name verbatim when another property is edited.
    internal static bool TryNormalize(string? requested, string current, out string normalized)
    {
        normalized = requested == current ? current : requested?.Trim() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(normalized) && (normalized == current || !normalized.Any(char.IsControl));
    }
}
