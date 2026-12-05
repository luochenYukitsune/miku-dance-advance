SurfaceOutput VSSurface(Input v) {
#ifdef MDA_STYLE_TARGET_VS
#ifdef MDA_STYLE_HOOK_VERTEX_DEFORM
    MdaStyleVertexDeform(v);
#endif
#endif
    SurfaceOutput o = (SurfaceOutput)0;
    float4 p = mul(float4(v.Position, 1), World);
    o.Position = mul(p, ViewProjection);
    o.WorldPosition = p.xyz;
    o.Normal = mul(float4(v.Normal, 0), NormalWorld).xyz;
    o.Uv = v.Uv;
    o.SphereProjection = mul(float4(v.Normal, 0), SphereRotation).xy;
    o.LightClip = ShadowOptions.z > 0 ? mul(float4(v.Position, 1), LightViewProjection) : float4(0, 0, 0, 1);
#ifdef MDA_STYLE_GEOM_SUB_TEXTURE_UV
    o.AdditionalUv = v.AdditionalUv.xy;
#endif
#ifdef MDA_STYLE_GEOM_RAW_RADIAL_SEEDS
    o.RawSeed = mul(float4(v.RawSeed, 0), World).xyz;
#endif
#ifdef MDA_STYLE_GEOM_MODEL_POSITION
    o.ModelPosition = v.Position;
#endif
#ifdef MDA_STYLE_GEOM_MODEL_NORMAL
    o.ModelNormal = v.Normal;
#endif
#ifdef MDA_STYLE_HOOK_VERTEX_CUSTOM_DATA
    o.MdaCustom0 = float4(0, 0, 0, 0);
    o.MdaCustom1 = float4(0, 0, 0, 0);
#ifdef MDA_STYLE_TARGET_VS
    MdaStyleVertexCustomData(v, o);
#endif
#endif
    return o;
}