// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float2 PtSubTextureUvAt(uint triangleIndex, float2 bary) {
    PtSubTextureUv row = PtSubTextureUvs[triangleIndex];
    float3 w = PtWeights(bary);
    return row.Uv01.xy * w.x + row.Uv01.zw * w.y + row.Uv2.xy * w.z;
}