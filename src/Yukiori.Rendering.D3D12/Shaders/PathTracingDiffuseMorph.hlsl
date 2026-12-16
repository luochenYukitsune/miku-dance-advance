// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float3 PtDiffuseTexel(uint matIndex, GiTriangle tri, float2 bary) {
    GiMaterial m = GiMaterials[matIndex];
    PtDiffuseTextureFactor factor = PtDiffuseFactors[matIndex];
    float3 raw = PtSampleTexture(m.DiffuseTexture, PtDiffuseUv(tri, bary), m.DiffuseTexture.w).rgb;
    precise float weight = factor.Multiply.w + factor.Add.w;
    precise float3 effective = (raw * factor.Multiply.rgb + factor.Add.rgb) * weight + (1.0 - weight);
    return effective;
}