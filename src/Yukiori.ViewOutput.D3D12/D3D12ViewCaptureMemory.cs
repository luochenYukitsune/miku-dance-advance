// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

internal static class D3D12ViewCaptureMemory
{
    internal static D3D12CaptureMemoryOptions Map(ViewCaptureMemoryMode mode) => mode switch
    {
        ViewCaptureMemoryMode.Auto => D3D12CaptureMemoryOptions.Auto,
        ViewCaptureMemoryMode.PreferSpeed => D3D12CaptureMemoryOptions.Default,
        ViewCaptureMemoryMode.LowMemory => D3D12CaptureMemoryOptions.LowMemory,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };
}
