// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

/// <summary>The one native-light distance/cone model shared by direct light (every surface family) and
/// secondary GI. It mirrors <see cref="Yukiori.Core.SceneLightFalloff"/>: intensity arrives already
/// aim-normalized from the CPU, so the shader only applies the unnormalized range window.</summary>
internal static class NativeLightModel
{
    internal static readonly string Hlsl = D3D12EmbeddedShaders.ReadRaw("NativeLightModel.hlsl");
}
