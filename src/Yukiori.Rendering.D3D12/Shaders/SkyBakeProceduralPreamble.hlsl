// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer MdaSkyHostConstants : register(b0, space0) {
    float4 MdaSkyBakeFaceAndSize;
    float4 MdaPrimaryLightDirection;
    float4 MdaPrimaryLightColor;
};
SamplerState MdaLinearWrapSampler : register(s0, space2);
SamplerState MdaLinearClampSampler : register(s1, space2);
SamplerState MdaPointWrapSampler : register(s2, space2);
SamplerState MdaPointClampSampler : register(s3, space2);