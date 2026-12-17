// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float2 SmaaLumaAlpha(float2 uv) {
    float4 color=SMAASamplePoint(SmaaColor,uv);
    return float2(dot(color.rgb,float3(.2126,.7152,.0722)),color.a);
}
float SmaaCoverageDelta(float2 a,float2 b) { float2 d=abs(a-b); return max(d.x,d.y); }
float2 SmaaCoverageEdges(float2 uv,float4 offset[3]) {
    float2 current=SmaaLumaAlpha(uv);
    float2 left=SmaaLumaAlpha(offset[0].xy),top=SmaaLumaAlpha(offset[0].zw);
    float4 delta;
    delta.xy=float2(SmaaCoverageDelta(current,left),SmaaCoverageDelta(current,top));
    float2 edges=step(float2(SMAA_THRESHOLD,SMAA_THRESHOLD),delta.xy);
    if(dot(edges,float2(1,1))==0)discard;
    delta.zw=float2(SmaaCoverageDelta(current,SmaaLumaAlpha(offset[1].xy)),
        SmaaCoverageDelta(current,SmaaLumaAlpha(offset[1].zw)));
    float2 maxDelta=max(delta.xy,delta.zw);
    delta.zw=float2(SmaaCoverageDelta(left,SmaaLumaAlpha(offset[2].xy)),
        SmaaCoverageDelta(top,SmaaLumaAlpha(offset[2].zw)));
    maxDelta=max(maxDelta,delta.zw);
    float finalDelta=max(maxDelta.x,maxDelta.y);
    return edges*step(finalDelta,SMAA_LOCAL_CONTRAST_ADAPTATION_FACTOR*delta.xy);
}