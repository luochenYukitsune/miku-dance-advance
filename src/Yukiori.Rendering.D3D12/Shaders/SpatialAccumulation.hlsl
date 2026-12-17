// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer SpatialConstants : register(b0) { uint Width; uint Height; uint SampleIndex; uint Samples; };
Texture2D<float4> SampleColor : register(t0);
RWStructuredBuffer<float4> Accumulation : register(u0);
[numthreads(8, 8, 1)]
void CSAccumulate(uint3 id : SV_DispatchThreadID) {
    if (id.x >= Width || id.y >= Height) return;
    uint index = id.y * Width + id.x;
    float4 contribution = SampleColor.Load(int3(id.xy, 0)) / float(Samples);
    // Every element is overwritten on sample zero; no clear or uninitialized UAV read is needed.
    if (SampleIndex == 0) Accumulation[index] = contribution;
    else Accumulation[index] = Accumulation[index] + contribution;
}