SurfaceOutput VSCharacterOutline(CharacterOutlineInput v) {
    Input original = (Input)0;
    original.Position = v.Position;
    original.Normal = v.Normal;
    original.Uv = v.Uv;
#ifdef MDA_STYLE_GEOM_SUB_TEXTURE_UV
    original.AdditionalUv = float4(v.AdditionalUv, 0, 0);
#endif
    SurfaceOutput o = VSSurface(original);
    float3 expanded = v.Expanded;
    if (CharacterOutlineOptions.y != 1 && v.WidthSource.w > 0) {
        precise float3 scaled = v.WidthSource.xyz + (expanded - v.WidthSource.xyz) * CharacterOutlineOptions.y;
        expanded = scaled;
    }
#ifdef MDA_STYLE_HOOK_OUTLINE_VERTEX
    MdaOutlineVertexInput ov = (MdaOutlineVertexInput)0;
    ov.OriginalPosition = v.Position;
    ov.Normal = v.Normal;
    ov.Uv = v.Uv;
    ov.AdditionalUv = v.AdditionalUv;
    ov.WidthSource = v.WidthSource;
    MdaStyleOutlineVertex(ov, expanded);
#endif
    precise float4 projected = mul(float4(expanded, 1), OutlineWorldViewProjection);
    o.Position = projected;
    return o;
}