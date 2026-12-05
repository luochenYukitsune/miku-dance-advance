struct NativeLight {
    float4 PositionKind; float4 DirectionRange; float4 ColorIntensity; float4 ConeShadow; float4 AreaRightTile;
};
cbuffer NativeLightConstants:register(b2) {
    uint4 NativeInfo; float4 NativeDiffuse;
    uint AutomaticReceiverMask; float AutomaticResponse; float2 AutomaticPadding;
};
cbuffer NativeSharedLightConstants:register(b0,space1) {
    float4 NativeAtlasLayout;
    NativeLight NativeLights[32];
    row_major float4x4 NativeShadowMatrices[768];
};
Texture2D<float> NativeShadowAtlas:register(t6);
NATIVE_LIGHT_MODEL
#ifndef NATIVE_LIGHT_RESPONSE
#define NATIVE_LIGHT_RESPONSE(v,n,l) saturate(dot(n,l)*3)
#endif
// Additional lights are summed into an 8-bit target. A hard clip makes a light's
// shadow vanish once the other lights already saturate the receiver: lit and shadowed
// pixels both become the ceiling. Below the knee the accepted additive arithmetic is
// unchanged; above it a C1-continuous rational shoulder approaches the room
// asymptotically, so a pixel receiving less light always stays strictly darker.
static const float NativeHighlightKnee=.6;
float NativeHighlightShoulder(float t) {
    if(t<=NativeHighlightKnee) return t;
    float u=(t-NativeHighlightKnee)/(1-NativeHighlightKnee);
    return NativeHighlightKnee+(1-NativeHighlightKnee)*u/(1+u);
}
// One scale for all channels keeps the added light's hue. Channels already at or
// above their ceiling clip regardless and do not drive the scale.
float NativeSoftAddScale(float3 room,float3 addition) {
    if(!all(isfinite(room)) || !all(isfinite(addition)) || any(addition<0)) return 1;
    float t=0;
    if(room.x>0) t=max(t,addition.x/room.x);
    if(room.y>0) t=max(t,addition.y/room.y);
    if(room.z>0) t=max(t,addition.z/room.z);
    if(t<=NativeHighlightKnee || !isfinite(t)) return 1;
    return NativeHighlightShoulder(t)/t;
}
float3 NativeAddSoft(float3 color,float3 addition) {
    float scale=NativeSoftAddScale(max(1-color,0),addition);
    return scale==1?color+addition:color+scale*addition;
}
SurfaceOutput VSNativeDepth(Input v) {
    SurfaceOutput o=VSSurface(v);
    o.Position=mul(mul(float4(v.Position,1),World),LightViewProjection);
    return o;
}
float PSNativeDepth(SurfaceOutput v):SV_Target {
    float alpha=EgColor.a*DiffuseMap.Sample(SelectedSampler,v.Uv).a;
    if(Options.y>0) alpha*=SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)).a;
    // Native shadows cover opaque/cutout geometry. Coloured/translucent transmission
    // is not implemented; material alpha and animated texture alpha both participate.
    clip(alpha-max(Options.x,.5));
    return v.Position.z;
}
uint NativePointFace(float3 fromLight) {
    float3 a=abs(fromLight);
    if(a.x>=a.y && a.x>=a.z) return fromLight.x>=0?0:1;
    if(a.y>=a.z) return fromLight.y>=0?2:3;
    return fromLight.z>=0?4:5;
}
NativeLight NativeSample(NativeLight light,uint sample) {
    if(light.PositionKind.w==3) {
        float2 sign=float2((sample&1)?1:-1,(sample&2)?1:-1);
        float3 up=cross(light.AreaRightTile.xyz,light.DirectionRange.xyz);
        light.PositionKind.xyz+=(light.AreaRightTile.xyz*(sign.x*light.ConeShadow.x)+up*(sign.y*light.ConeShadow.y))*.5773502691896258;
        light.ColorIntensity.w*=.25;
        if(light.ConeShadow.z>=0) light.ConeShadow.z+=sample*6;
    }
    return light;
}
float NativeVisibility(uint index,NativeLight light,float3 position,float3 normal,float3 towardLight,float3 worldDx,float3 worldDy,uint sample) {
    if(light.ConeShadow.z<0 || NativeInfo.w==0) return 1;
    uint face=(light.PositionKind.w==1||light.PositionKind.w==3)?NativePointFace(position-light.PositionKind.xyz):0;
    uint tile=(uint)light.ConeShadow.z+face;
    // Bias the receiver in world units before projection, then compare real geometry
    // depth. This is independent of the original PMM projective shadow convention.
    float offset=light.PositionKind.w==0?light.ConeShadow.w:max(light.DirectionRange.w*.00015,.0001);
    float4 clipPosition=mul(float4(position+normal*offset,1),NativeShadowMatrices[tile]);
    if(clipPosition.w<=0) return 1;
    float3 q=clipPosition.xyz/clipPosition.w;
    float2 uv=float2(.5+.5*q.x,.5-.5*q.y);
    if(any(uv<0)||any(uv>1)||q.z<0||q.z>1) return 1;
    bool area=light.PositionKind.w==3;
    int tileSize=area?256:512;
    uint atlasTile=(uint)light.AreaRightTile.w+face;
    uint columns=(uint)NativeAtlasLayout.x;
    int2 origin=int2(atlasTile%columns,atlasTile/columns)*512;
    if(area) origin+=int2(sample&1,sample>>1)*tileSize;
    int2 pixel=(int2)(uv*tileSize);
    float2 receiverDepthGradient=0;
    if(NativeInfo.z>0) {
        // Each PCF tap lies on a different point of a sloping receiver. Transform the
        // pre-loop world derivatives through THIS selected cube face, rather than ddx(q),
        // whose neighbouring pixel may have selected another face. The common /clip.w
        // cancels when solving this 2x2 projected derivative Jacobian.
        float4 tx=mul(float4(worldDx,0),NativeShadowMatrices[tile]);
        float4 ty=mul(float4(worldDy,0),NativeShadowMatrices[tile]);
        float3 dx=tx.xyz-q*tx.w,dy=ty.xyz-q*ty.w;
        float determinant=dx.x*dy.y-dx.y*dy.x;
        float scale=max(abs(dx.x*dy.y)+abs(dx.y*dy.x),1e-20);
        if(abs(determinant)>scale*1e-5) {
            float2 gradient=float2(dx.z*dy.y-dx.y*dy.z,dx.x*dy.z-dx.z*dy.x)/determinant;
            gradient*=float2(2,-2); // NDC to texture UV, including the flipped Y.
            if(all(isfinite(gradient))) receiverDepthGradient=gradient;
        }
    }
    if(area) {
        // Contact-hardening filtering integrates each quadrature stratum instead of
        // leaving four disconnected hard silhouettes. The blocker/receiver distance
        // ratio is reconstructed in range-normalized cube-view Z to avoid far^2 overflow.
        float receiverZ=.001/max(1-q.z*.999,1e-6);
        float span=min(max(light.ConeShadow.x,light.ConeShadow.y)/light.DirectionRange.w,4);
        float searchRadius=clamp(span*tileSize*.25/max(receiverZ,1e-4),1,24);
        float blockers=0,blockerZ=0;
        [unroll] for(int by=-1;by<=1;by++) [unroll] for(int bx=-1;bx<=1;bx++) {
            int2 local=clamp((int2)(uv*tileSize+float2(bx,by)*searchRadius),int2(0,0),int2(tileSize-1,tileSize-1));
            float expected=q.z+dot(receiverDepthGradient,((float2)local+.5)/tileSize-uv);
            float depth=NativeShadowAtlas.Load(int3(origin+local,0));
            if(depth<expected-.00002) { blockers++;blockerZ+=.001/max(1-depth*.999,1e-6); }
        }
        if(blockers==0) return 1;
        blockerZ/=blockers;
        float radius=clamp(span*tileSize*.25*max(receiverZ-blockerZ,0)/max(receiverZ*blockerZ,1e-6),1,32);
        float soft=0;
        [unroll] for(int tap=0;tap<16;tap++) {
            float angle=tap*2.399963229728653;
            float2 offset=float2(cos(angle),sin(angle))*sqrt((tap+.5)/16)*radius;
            int2 local=clamp((int2)(uv*tileSize+offset),int2(0,0),int2(tileSize-1,tileSize-1));
            float expected=q.z+dot(receiverDepthGradient,((float2)local+.5)/tileSize-uv);
            soft+=(expected-.00002<=NativeShadowAtlas.Load(int3(origin+local,0)))?1.0:0.0;
        }
        return soft/16;
    }
    // A 3x3 depth comparison filter softens only the geometric shadow boundary.
    // Clamp within each face so adjacent lights cannot leak across atlas tiles.
    float visibility=0;
    [unroll] for(int y=-1;y<=1;y++) [unroll] for(int x=-1;x<=1;x++) {
        int2 local=clamp(pixel+int2(x,y),int2(0,0),int2(tileSize-1,tileSize-1));
        int2 p=origin+local;
        // Include the receiver's fractional texel position and the clamped tap centre.
        // Merely adding x/y over tileSize leaves a changing half-texel self-shadow error.
        float expected=q.z+dot(receiverDepthGradient,((float2)local+.5)/tileSize-uv);
        visibility+=(expected-.00002<=NativeShadowAtlas.Load(int3(p,0)))?1.0:0.0;
    }
    return visibility/9;
}
// Existing specialised character sources retain their original comparison, as do all
// materials outside the explicit scene response (NativeInfo.z=0).
float NativeVisibility(uint index,NativeLight light,float3 position,float3 normal,float3 towardLight) {
    return NativeVisibility(index,light,position,normal,towardLight,0,0,0);
}
float3 NativeDirect(SurfaceOutput v) {
    // Derivatives must be evaluated before per-light face selection or divergent continue.
    float3 worldDx=ddx(v.WorldPosition),worldDy=ddy(v.WorldPosition);
    float3 n=normalize(v.Normal);
    float3 texel=DiffuseMap.Sample(SelectedSampler,v.Uv).rgb;
    float3 diffuse=NativeDiffuse.rgb*texel;
    if(Options.y==1) diffuse*=SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)).rgb;
    float3 result=0;
    float3 automaticIncident=0;
    if(NativeAtlasLayout.z>0) result=diffuse*NativeAtlasLayout.z;
    [loop] for(uint i=0;i<(uint)NativeInfo.x;i++) {
        uint bit=1u<<i;
        bool explicitReceiver=(NativeInfo.y & bit)!=0;
        if(!explicitReceiver && (AutomaticReceiverMask & bit)==0) continue;
        NativeLight source=NativeLights[i];
        [loop] for(uint sample=0;sample<(source.PositionKind.w==3?4u:1u);sample++) {
        NativeLight light=NativeSample(source,sample);
        float3 delta=light.PositionKind.xyz-v.WorldPosition;
        float distanceSquared=max(dot(delta,delta),.0001);
        float3 l=light.PositionKind.w==0?-light.DirectionRange.xyz:delta*rsqrt(distanceSquared);
        float attenuation=NativeLightAttenuation(light.PositionKind,light.DirectionRange,light.ConeShadow,distanceSquared,l);
        // Each light passes through the same light/shadow response as the main light: the
        // original three-times-clamped toon, or the selected style's band (see NATIVE_LIGHT_RESPONSE).
        float toon=NATIVE_LIGHT_RESPONSE(v,n,l);
        if(toon<=0 || attenuation<=0) continue;
        float visibility=NativeVisibility(i,light,v.WorldPosition,n,l,worldDx,worldDy,sample);
        if(explicitReceiver) result+=diffuse*light.ColorIntensity.rgb*(light.ColorIntensity.w*attenuation*toon*visibility);
        else automaticIncident+=light.ColorIntensity.rgb*(light.ColorIntensity.w*attenuation*toon*visibility);
        }
    }
    if(AutomaticReceiverMask!=0) {
        // Compress the combined irradiance before applying albedo so strong lights retain the material's color.
        float peak=max(automaticIncident.x,max(automaticIncident.y,automaticIncident.z));
        result+=saturate(diffuse)*(automaticIncident/(1+peak))*AutomaticResponse;
    }
    return result;
}
float4 PSSurfaceNative(SurfaceOutput v):SV_Target {
    float4 color=PSSurface(v); color.rgb=NativeAddSoft(color.rgb,NativeDirect(v)); return color;
}
float4 PSSurfaceGiNative(SurfaceOutput v,uint primitive:SV_PrimitiveID):SV_Target {
    float4 color=PSSurfaceGi(v,primitive); color.rgb=NativeAddSoft(color.rgb,NativeDirect(v)); return color;
}