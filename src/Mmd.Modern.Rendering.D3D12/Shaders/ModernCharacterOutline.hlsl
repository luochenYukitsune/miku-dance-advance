cbuffer CharacterOutlineConstants:register(b4) {
    row_major float4x4 OutlineWorldViewProjection;
    float4 CharacterOutlineColor;
    float4 CharacterOutlineOptions; // automatic material/texture palette RGB
};
struct CharacterOutlineInput {
    float3 Expanded:POSITION0; float3 Position:POSITION1; float3 Normal:NORMAL;
    float2 Uv:TEXCOORD0; float2 AdditionalUv:TEXCOORD1; float4 WidthSource:TEXCOORD2;
};
SurfaceOutput VSCharacterOutline(CharacterOutlineInput v) {
    SurfaceOutput o;
    float4 p=mul(float4(v.Position,1),World);
    o.WorldPosition=p.xyz;
    o.Normal=mul(float4(v.Normal,0),NormalWorld).xyz;
    o.Uv=v.Uv;
    o.SphereProjection=mul(float4(v.Normal,0),SphereRotation).xy;
    o.LightClip=ShadowOptions.z>0?mul(float4(v.Position,1),LightViewProjection):float4(0,0,0,1);
#ifdef MDA_SUB_TEXTURE
    o.AdditionalUv=v.AdditionalUv;
#endif
    // Coverage attributes belong to the original surface; only raster geometry expands.
    float3 expanded=v.Expanded;
    if(CharacterOutlineOptions.y!=1 && v.WidthSource.w>0) {
        precise float3 scaled=v.WidthSource.xyz+(expanded-v.WidthSource.xyz)*CharacterOutlineOptions.y;
        expanded=scaled;
    }
    precise float4 projected=mul(float4(expanded,1),OutlineWorldViewProjection);
    o.Position=projected;
    return o;
}
float4 PSCharacterOutline(SurfaceOutput v):SV_Target {
    float4 texel=DiffuseMap.Sample(SelectedSampler,v.Uv);
    float2 sphereUv=float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5);
#ifdef MDA_SUB_TEXTURE
    if(Options.y>=3) sphereUv=v.AdditionalUv;
#endif
    float alpha=EgColor.a*texel.a*(Options.y>0?SphereMap.Sample(SelectedSampler,sphereUv).a:1);
#ifdef MDA_SUB_TEXTURE
    if(Options.y>=3 && Options.z>0) {
        float3 q=v.LightClip.xyz/v.LightClip.w;
        float2 uv=float2(.5+.5*q.x,.5-.5*q.y);
        if(uv.x>=0 && uv.x<=1 && uv.y>=0 && uv.y<=1) {
            precise float delta=max(q.z-ShadowMap.Sample(ShadowSampler,uv),0);
            precise float weighted=delta*(ShadowOptions.y>0?8000:1500);
            if(ShadowOptions.y>0) weighted=weighted*uv.y;
            precise float visibility=1-saturate(weighted-.3);
            float c=min(saturate(dot(normalize(v.Normal),IncomingLight.xyz)*3),visibility);
            if(c<1) alpha*=c+ToonShadowColor.w*(1-c);
        }
    }
#endif
    if(Options.w>0) {
        float3 q=v.LightClip.xyz/v.LightClip.w;
        float2 uv=float2(.5+.5*q.x,.5-.5*q.y);
        if(uv.x>=0 && uv.x<=1 && uv.y>=0 && uv.y<=1) alpha=.5;
    }
    clip(alpha-Options.x);
    float3 color=CharacterOutlineColor.rgb;
    if(CharacterOutlineOptions.x>0) {
        color=saturate(EgColor.rgb*MorphDiffuse(texel.rgb));
        if(CharacterOutlineOptions.z>0) {
            float luma=dot(color,float3(.2126,.7152,.0722));
            color=saturate(luma+(color-luma)*CharacterOutlineOptions.w)*CharacterOutlineOptions.z;
        }
        else color=color*.55+.025;
    }
    return float4(color,alpha*CharacterOutlineColor.a);
}