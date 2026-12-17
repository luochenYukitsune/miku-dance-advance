// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef THREADS_PER_GROUP
#define THREADS_PER_GROUP 64
#endif
#ifndef TRIANGLE_STRIDE
#define TRIANGLE_STRIDE 160
#endif
cbuffer GatherConstants : register(b0) { uint TriangleCount; }
ByteAddressBuffer Triangles : register(t0);
RWByteAddressBuffer Positions : register(u0);
[numthreads(THREADS_PER_GROUP, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= TriangleCount) return;
    uint source = id.x * TRIANGLE_STRIDE;
    uint target = id.x * 36;
    Positions.Store3(target,      Triangles.Load3(source));
    Positions.Store3(target + 12, Triangles.Load3(source + 16));
    Positions.Store3(target + 24, Triangles.Load3(source + 32));
}