// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float3 CubeFaceDirection(int face, float2 texcoord) {
    float2 uv = texcoord * 2.0 - 1.0;
    if (face == 0) return normalize(float3( 1.0, -uv.y, -uv.x));
    if (face == 1) return normalize(float3(-1.0, -uv.y,  uv.x));
    if (face == 2) return normalize(float3( uv.x,  1.0,  uv.y));
    if (face == 3) return normalize(float3( uv.x, -1.0, -uv.y));
    if (face == 4) return normalize(float3( uv.x, -uv.y,  1.0));
    return normalize(float3(-uv.x, -uv.y, -1.0));
}