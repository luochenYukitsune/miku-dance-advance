// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

internal sealed partial class D3D12RayGiTemporalPass
{
    // Independently authored for the world-triangle GI ABI. Algorithm references: Falcor 759aad0
    // SVGFReproject (valid-tap renormalization, capped history) and Microsoft e5975f9 RTAO
    // temporal blend (local signal clamp). No upstream shader or framework code is copied.
    internal static readonly string Source = D3D12EmbeddedShaders.ReadWithLineDirective("RayGiTemporal.hlsl");
}
