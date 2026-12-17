// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float4 PSBakeProceduralSky(float4 pos : SV_Position, float2 texcoord : TEXCOORD0) : SV_Target {
    float3 d = CubeFaceDirection((int)MdaSkyBakeFaceAndSize.x, texcoord);
    float3 col = max(MdaSampleProceduralSky(d), 0.0);
    return float4(col, 1.0);
}