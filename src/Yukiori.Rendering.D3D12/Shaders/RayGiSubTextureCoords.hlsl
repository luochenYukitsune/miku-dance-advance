// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

struct GiSubTextureUv { float4 Uv01; float4 Uv2; };
StructuredBuffer<GiSubTextureUv> GiSubTextureUvs:register(t10);
float2 GiSubTextureUvAt(uint triangleIndex,float2 bary) {
    GiSubTextureUv row=GiSubTextureUvs[triangleIndex]; float3 w=GiWeights(bary);
    return row.Uv01.xy*w.x+row.Uv01.zw*w.y+row.Uv2.xy*w.z;
}