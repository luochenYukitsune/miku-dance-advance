SurfaceOutput VSOriginalOutline(float3 position : POSITION, float4 widthSource : TEXCOORD2) {
    if (WidthScale.x != 1 && widthSource.w > 0) {
        precise float3 scaled = widthSource.xyz + (position - widthSource.xyz) * WidthScale.x;
        position = scaled;
    }
    float3 origPos = widthSource.w > 0 ? widthSource.xyz : position;
    float3 delta = position - origPos;
    float deltaLenSq = dot(delta, delta);
    float3 nrm = deltaLenSq > 1e-12 ? delta * rsqrt(deltaLenSq) : float3(0, 0, 0);
#ifdef MDA_STYLE_HOOK_OUTLINE_VERTEX
    MdaOutlineVertexInput ov = (MdaOutlineVertexInput)0;
    ov.OriginalPosition = origPos;
    ov.Normal = nrm;
    ov.Uv = float2(0, 0);
    ov.AdditionalUv = float2(0, 0);
    ov.WidthSource = widthSource;
    MdaStyleOutlineVertex(ov, position);
#endif
    SurfaceOutput o = (SurfaceOutput)0;
    precise float4 projected = mul(float4(position, 1), WorldViewProjection);
    o.Position = projected;
    o.Normal = nrm;
    o.WorldPosition = position;
    return o;
}