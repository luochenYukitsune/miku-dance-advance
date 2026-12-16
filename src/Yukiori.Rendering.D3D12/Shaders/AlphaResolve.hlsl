// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

Texture2D<float4> InputColor:register(t0);
float4 VSMain(uint id:SV_VertexID):SV_Position {
    float2 uv=float2((id<<1)&2,id&2);
    return float4(uv*float2(2,-2)+float2(-1,1),0,1);
}
float4 PSMain(float4 position:SV_Position):SV_Target {
    float4 color=InputColor.Load(int3(int2(position.xy),0));
    // Quantize coverage explicitly before the zero-RGB decision. Relying on
    // the render-target conversion for A after comparing an unquantized
    // float can leave RGB behind on devices whose UNorm rounding reaches
    // zero near the first code boundary. HLSL round uses nearest-even.
    float coverage=round(saturate(color.a)*255)/255;
    return coverage>0&&color.a>0?float4(saturate(color.rgb/color.a),coverage):float4(0,0,0,0);
}