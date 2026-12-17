// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer MdaPostProcessConstants : register(b0, space0) {
    float4 MdaViewport;          // x=width, y=height, z=1/width, w=1/height
    float4 MdaTiming;            // x=timeSeconds, y=frameIndex, z=near, w=far
    float4 MdaAlphaAndDepth;     // x=hookPoint(0..3), y=straightAlphaMode(0..2), z=hasSceneDepth(0|1), w=fovRadiansOrZero
    float4 MdaCameraPosition;    // xyz=eye, w=isOrthographic(0|1)
    row_major float4x4 MdaViewProjection;
    row_major float4x4 MdaInvViewProjection;
};
Texture2D<float4> MdaSceneColor : register(t0, space0);
Texture2D<float4> MdaPrevPassColor : register(t1, space0);
Texture2D<float> MdaSceneDepth : register(t2, space0);
SamplerState MdaPostProcessPointClamp : register(s0, space0);
SamplerState MdaPostProcessLinearClamp : register(s1, space0);

SamplerState MdaLinearWrapSampler : register(s0, space2);
SamplerState MdaLinearClampSampler : register(s1, space2);
SamplerState MdaPointWrapSampler : register(s2, space2);
SamplerState MdaPointClampSampler : register(s3, space2);

struct MdaPostProcessVSOut {
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

float4 MdaSampleSceneColor(float2 uv) {
    return MdaSceneColor.SampleLevel(MdaPostProcessLinearClamp, uv, 0);
}
float4 MdaSamplePrevPassColor(float2 uv) {
    return MdaPrevPassColor.SampleLevel(MdaPostProcessLinearClamp, uv, 0);
}
float MdaLoadSceneDepth(int2 pixel) {
    return MdaSceneDepth.Load(int3(pixel, 0));
}
float MdaSampleSceneDepth(float2 uv) {
    return MdaSceneDepth.SampleLevel(MdaPostProcessPointClamp, uv, 0);
}