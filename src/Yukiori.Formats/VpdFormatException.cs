// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats;

/// <summary>Malformed VPD text; line numbers are one-based, or zero for encoding/input limits.</summary>
public sealed class VpdFormatException : FormatException
{
    public VpdFormatException(string field, int lineNumber, string detail, Exception? innerException = null)
        : base($"VPD format error (line {lineNumber}, field '{field}'): {detail}", innerException)
    {
        Field = field;
        LineNumber = lineNumber;
    }
    public string Field { get; }
    public int LineNumber { get; }
}
