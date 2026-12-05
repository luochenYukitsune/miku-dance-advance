float3 CubeFaceDirection(int face, float2 texcoord) {
    float2 uv = texcoord * 2.0 - 1.0;
    if (face == 0) return normalize(float3( 1.0, -uv.y, -uv.x));
    if (face == 1) return normalize(float3(-1.0, -uv.y,  uv.x));
    if (face == 2) return normalize(float3( uv.x,  1.0,  uv.y));
    if (face == 3) return normalize(float3( uv.x, -1.0, -uv.y));
    if (face == 4) return normalize(float3( uv.x, -uv.y,  1.0));
    return normalize(float3(-uv.x, -uv.y, -1.0));
}