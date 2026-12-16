// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

/// <summary>The signed loader owns process-wide effect entry tables. Serialize their load/query/create
/// and release lifetimes across both capability probes and rendering; established contexts dispatch independently.</summary>
internal static class D3D12FsrNativeLifetime
{
    internal static readonly object Gate = new();
}
