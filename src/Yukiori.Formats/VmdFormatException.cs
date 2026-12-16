// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats;

/// <summary>Malformed VMD data, with field and byte offset relative to the starting stream position.</summary>
public sealed class VmdFormatException : FormatException
{
    public VmdFormatException(string field, long offset, string detail, Exception? innerException = null)
        : base($"VMD format error (offset 0x{offset:X8}, field '{field}'): {detail}", innerException)
    {
        Field = field;
        Offset = offset;
    }

    public string Field { get; }
    public long Offset { get; }
}
