// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats;

public sealed class PmmFormatException(string field, long offset, string detail)
    : FormatException($"PMM {field} at offset {offset} (0x{offset:X}): {detail}")
{
    public string Field { get; } = field;
    public long Offset { get; } = offset;
}
