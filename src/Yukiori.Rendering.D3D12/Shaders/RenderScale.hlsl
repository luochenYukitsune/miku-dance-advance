// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

Texture2D<float4> InputTexture : register(t0);
SamplerState LinearClamp : register(s0);

struct VSOut {
    float4 Pos : SV_Position;
    float2 Uv  : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.Pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    o.Uv = uv;
    return o;
}

float4 PSMain(VSOut i) : SV_Target {
    return InputTexture.SampleLevel(LinearClamp, i.Uv, 0);
}