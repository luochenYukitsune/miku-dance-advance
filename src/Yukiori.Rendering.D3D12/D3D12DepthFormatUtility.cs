// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12;

/// <summary>Shared DXGI typeless resource and SRV format mapping for DSV depth/stencil targets.</summary>
internal static class D3D12DepthFormatUtility
{
    internal static Format DepthResourceFormat(Format dsvFormat) => dsvFormat switch
    {
        Format.D32_Float or Format.R32_Typeless => Format.R32_Typeless,
        Format.D24_UNorm_S8_UInt or Format.R24G8_Typeless => Format.R24G8_Typeless,
        Format.D32_Float_S8X24_UInt or Format.R32G8X24_Typeless => Format.R32G8X24_Typeless,
        _ => throw new NotSupportedException($"Unsupported depth format: {dsvFormat}."),
    };

    internal static Format DepthSrvFormat(Format dsvFormat) => dsvFormat switch
    {
        Format.D32_Float or Format.R32_Typeless => Format.R32_Float,
        Format.D24_UNorm_S8_UInt or Format.R24G8_Typeless => Format.R24_UNorm_X8_Typeless,
        Format.D32_Float_S8X24_UInt or Format.R32G8X24_Typeless => Format.R32_Float_X8X24_Typeless,
        _ => throw new NotSupportedException($"Unsupported depth SRV format: {dsvFormat}."),
    };
}
