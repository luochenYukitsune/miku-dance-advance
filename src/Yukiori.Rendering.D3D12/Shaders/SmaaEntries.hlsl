// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

Texture2D SmaaColor : register(t0);
Texture2D SmaaEdges : register(t1);
Texture2D SmaaArea : register(t2);
Texture2D SmaaSearch : register(t3);
Texture2D SmaaWeights : register(t4);
struct EdgeVertex { float4 position : SV_Position; float2 uv : TEXCOORD0; float4 offset[3] : TEXCOORD1; };
struct WeightVertex { float4 position : SV_Position; float2 uv : TEXCOORD0; float2 pixel : TEXCOORD1; float4 offset[3] : TEXCOORD2; };
struct NeighborhoodVertex { float4 position : SV_Position; float2 uv : TEXCOORD0; float4 offset : TEXCOORD1; };
float2 TriangleUv(uint id) { return float2((id << 1) & 2, id & 2); }
float4 TrianglePosition(float2 uv) { return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1); }
EdgeVertex VSEdges(uint id : SV_VertexID) {
    EdgeVertex o; o.uv = TriangleUv(id); o.position = TrianglePosition(o.uv);
    SMAAEdgeDetectionVS(o.uv, o.offset); return o;
}
float4 PSEdges(EdgeVertex i) : SV_Target {
    return float4(SMAALumaEdgeDetectionPS(i.uv, i.offset, SmaaColor), 0, 0);
}
WeightVertex VSWeights(uint id : SV_VertexID) {
    WeightVertex o; o.uv = TriangleUv(id); o.position = TrianglePosition(o.uv);
    SMAABlendingWeightCalculationVS(o.uv, o.pixel, o.offset); return o;
}
float4 PSWeights(WeightVertex i) : SV_Target {
    return SMAABlendingWeightCalculationPS(i.uv, i.pixel, i.offset, SmaaEdges, SmaaArea, SmaaSearch, float4(0, 0, 0, 0));
}
NeighborhoodVertex VSNeighborhood(uint id : SV_VertexID) {
    NeighborhoodVertex o; o.uv = TriangleUv(id); o.position = TrianglePosition(o.uv);
    SMAANeighborhoodBlendingVS(o.uv, o.offset); return o;
}
float4 PSNeighborhood(NeighborhoodVertex i) : SV_Target {
    return SMAANeighborhoodBlendingPS(i.uv, i.offset, SmaaColor, SmaaWeights);
}