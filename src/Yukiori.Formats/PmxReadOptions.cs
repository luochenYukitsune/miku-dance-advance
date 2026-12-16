// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats;

/// <summary>Input-byte budget applied from the caller stream's current position.
/// Hosts may explicitly raise it for unusually large trusted PMX models.</summary>
public sealed record PmxReadOptions
{
    public long MaxInputBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    internal void Validate()
    {
        if (MaxInputBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxInputBytes), "PMX input budget must be positive.");
    }
}
