cbuffer CharacterConstants : register(b0) {
    row_major float4x4 CurrentWorld;
    row_major float4x4 PreviousWorld;
    row_major float4x4 RasterViewProjection;
    row_major float4x4 CurrentViewProjection;
    row_major float4x4 PreviousViewProjection;
    row_major float4x4 SphereRotation;
    row_major float4x4 LightViewProjection;
    float4 Extent; // width, height, geometry mode (surface/original-outline/ground/modern-outline), reserved
    float4 Coverage; // resolved material alpha, alpha cutoff, sphere mode, Transp
    float4 Controls; // opaque blend state, additive, self shadow projection enabled, modern outline alpha
    float4 GroundDirection;
    float4 PreviousGroundDirection;
    float4 OutlineScales; // independent current/previous per-draw factors
};
Texture2D<float4> DiffuseMap : register(t0);
Texture2D<float4> SphereMap : register(t1);
SamplerState SelectedSampler : register(s0);
struct Input { float3 Current : POSITION0; float3 Previous : POSITION1; float3 Normal : NORMAL; float2 Uv : TEXCOORD0; float3 SourcePosition : POSITION2;
    float4 WidthSource : TEXCOORD2; float4 PreviousWidthSource : TEXCOORD3; };
struct Vertex {
    float4 Position : SV_POSITION; float4 Current : TEXCOORD0; float4 Previous : TEXCOORD1;
    float2 Uv : TEXCOORD2; float2 SphereProjection : TEXCOORD3; float4 LightClip : TEXCOORD4;
};
Vertex VSCharacter(Input v) {
    Vertex o;
    float3 current = v.Current, previous = v.Previous;
    if (Extent.z == 2) {
        current = float3(current.x-current.y*GroundDirection.x/GroundDirection.y,.1,current.z-current.y*GroundDirection.z/GroundDirection.y);
        previous = float3(previous.x-previous.y*PreviousGroundDirection.x/PreviousGroundDirection.y,.1,previous.z-previous.y*PreviousGroundDirection.z/PreviousGroundDirection.y);
    }
    if (Extent.z == 1 || Extent.z == 3) {
        if (OutlineScales.x != 1 && v.WidthSource.w > 0) {
            precise float3 scaled = v.WidthSource.xyz + (current-v.WidthSource.xyz)*OutlineScales.x;
            current = scaled;
        }
        if (OutlineScales.y != 1 && v.PreviousWidthSource.w > 0) {
            precise float3 scaled = v.PreviousWidthSource.xyz + (previous-v.PreviousWidthSource.xyz)*OutlineScales.y;
            previous = scaled;
        }
        // The colour outline uses the precombined World*ViewProjection, unlike the surface.
        precise float4 position = mul(float4(current,1),RasterViewProjection);
        o.Position = position;
        o.Current = mul(float4(current,1),CurrentViewProjection);
        o.Previous = mul(float4(previous,1),PreviousViewProjection);
    } else {
        float4 world = mul(float4(current,1),CurrentWorld);
        o.Position = mul(world,RasterViewProjection);
        o.Current = mul(world,CurrentViewProjection);
        o.Previous = mul(mul(float4(previous,1),PreviousWorld),PreviousViewProjection);
    }
    o.Uv = v.Uv;
    o.SphereProjection = mul(float4(v.Normal,0),SphereRotation).xy;
    o.LightClip = Controls.z > 0 ? mul(float4(Extent.z == 3 ? v.SourcePosition : v.Current,1),LightViewProjection) : float4(0,0,0,1);
    return o;
}
float ActualAlpha(Vertex v) {
    if (Extent.z != 0 && Extent.z != 3) return Coverage.x; // Original outline and ground remain solid.
    float alpha = Coverage.x * DiffuseMap.Sample(SelectedSampler,v.Uv).a;
    if (Coverage.z > 0)
        alpha *= SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)).a;
    float3 q = v.LightClip.xyz/v.LightClip.w;
    float2 uv = float2(.5+.5*q.x,.5-.5*q.y);
    // Match the original early outside-shadow return: Transp is only applied inside projection.
    if (Coverage.w > 0 && !(uv.x<0 || uv.x>1 || uv.y<0 || uv.y>1)) alpha = .5;
    clip(alpha-Coverage.y);
    return Extent.z == 3 ? alpha * Controls.w : alpha;
}
struct Targets { float4 Depth : SV_Target0; float4 Motion : SV_Target1; };
Targets PSOpaque(Vertex v) {
    float alpha = ActualAlpha(v);
    // Every alpha-tested colour fragment updates the DSV, even fully transparent fragments at cutoff=0.
    // A blended composite has multiple motions; MRT source alpha=0 preserves its existing opaque layer.
    float opaque = Controls.x>0 || (Controls.y==0 && alpha>=1) ? 1 : 0;
    Targets o; o.Depth = float4(v.Position.zzz,opaque);
    float previousW = abs(v.Previous.w)<1e-6 ? (v.Previous.w<0 ? -1e-6 : 1e-6) : v.Previous.w;
    o.Motion = float4((v.Previous.xy/previousW-v.Current.xy/v.Current.w)*float2(.5,-.5)*Extent.xy,0,opaque);
    return o;
}
float PSReactive(Vertex v) : SV_Target {
    float alpha = ActualAlpha(v);
    return Controls.x>0 || (Controls.y==0 && alpha>=1) ? 0 : min(saturate(alpha),.9);
}
float PSGuideVisibility(Vertex v) : SV_Target {
    // A zero-alpha texel can still write the legacy colour DSV at cutoff=0.
    // It has no visible surface, so it must leave the editor guide visible.
    float alpha = ActualAlpha(v);
    clip(alpha - 0.000001);
    return 0;
}