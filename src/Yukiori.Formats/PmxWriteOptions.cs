// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats;

/// <summary>Streaming output-byte budget, measured from the start of this PMX write.
/// The legacy byte-array and two-argument write APIs retain their 512 MiB budget.</summary>
public sealed record PmxWriteOptions
{
    public long MaxOutputBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    internal void Validate()
    {
        if (MaxOutputBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxOutputBytes), "PMX output budget must be positive.");
    }
}
