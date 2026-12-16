// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer TemporalConstants : register(b0) {
    row_major float4x4 CurrentWorld;
    row_major float4x4 PreviousWorld;
    row_major float4x4 RasterViewProjection;
    row_major float4x4 CurrentViewProjection;
    row_major float4x4 PreviousViewProjection;
    float4 Extent;
};
struct Input { float3 Current : POSITION0; float3 Previous : POSITION1; };
struct Vertex { float4 Position : SV_POSITION; float4 Current : TEXCOORD0; float4 Previous : TEXCOORD1; };
Vertex VSMain(Input input) {
    Vertex output;
    float4 currentWorld = mul(float4(input.Current, 1), CurrentWorld);
    output.Position = mul(currentWorld, RasterViewProjection);
    output.Current = mul(currentWorld, CurrentViewProjection);
    output.Previous = mul(mul(float4(input.Previous, 1), PreviousWorld), PreviousViewProjection);
    return output;
}
struct Targets { float Depth : SV_Target0; float2 Motion : SV_Target1; };
Targets PSMain(Vertex input) {
    Targets output;
    // SV_POSITION.z is raster device z/w, with the same current visibility as the DSV.
    output.Depth = input.Position.z;
    float previousW = abs(input.Previous.w) < 1e-6 ? (input.Previous.w < 0 ? -1e-6 : 1e-6) : input.Previous.w;
    float2 currentNdc = input.Current.xy / input.Current.w;
    float2 previousNdc = input.Previous.xy / previousW;
    // NDC +Y is up; texture +Y is down. Jitter was removed in both motion matrices.
    output.Motion = (previousNdc - currentNdc) * float2(.5, -.5) * Extent.xy;
    return output;
}