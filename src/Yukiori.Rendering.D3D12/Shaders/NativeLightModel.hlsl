// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// Smooth range window (1-(d/R)^2)^2: one at the light, zero at the authored range.
float NativeLightFalloff(float distanceSquared,float range) {
    float t=saturate(1-distanceSquared/(range*range));
    return t*t;
}
// Kind in positionKind.w: 0 directional, 1 point, 2 spot, 3 area sample. towardLight is unit length.
float NativeLightAttenuation(float4 positionKind,float4 directionRange,float4 coneShadow,float distanceSquared,float3 towardLight) {
    if(positionKind.w==0) return 1;
    float attenuation=NativeLightFalloff(distanceSquared,directionRange.w);
    if(positionKind.w==2) {
        float angular=saturate((dot(-towardLight,directionRange.xyz)-coneShadow.y)/max(coneShadow.x-coneShadow.y,.00001));
        attenuation*=angular*angular;
    }
    if(positionKind.w==3) attenuation*=saturate(dot(-towardLight,directionRange.xyz));
    return attenuation;
}