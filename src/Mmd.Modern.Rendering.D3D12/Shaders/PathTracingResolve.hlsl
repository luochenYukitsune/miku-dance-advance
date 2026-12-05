cbuffer ResolveConstants : register(b0) {
    uint4 Dimensions; // x=width, y=height, z=shadingMode(0=ToonHybrid,1=Physical,2=mixed), w=straightAlpha
};
StructuredBuffer<float4> FinalRadiance : register(t0);
StructuredBuffer<float4> GuidePosDepth : register(t1);

float4 VSResolve(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float3 AcesFilm(float3 x) {
    float a = 2.51, b = 0.03, c = 2.43, d = 0.59, e = 0.14;
    return saturate((x * (a * x + b)) / (x * (c * x + d) + e));
}

struct ResolveOutput {
    float4 Color : SV_Target;
    float Depth : SV_Depth;
};

ResolveOutput PSResolve(float4 pos : SV_Position) {
    uint2 p = min((uint2)pos.xy, Dimensions.xy - 1u);
    uint idx = p.y * Dimensions.x + p.x;
    float4 col = FinalRadiance[idx];
    if (!all(isfinite(col))) col = float4(0, 0, 0, 1);
    float alpha = saturate(col.a);
    float3 rgb = max(col.rgb, 0.0);
    if (Dimensions.w != 0u) {
        // Unpremultiply before tone mapping / clamping, then re-premultiply for FP16 straight-alpha resolve.
        float3 unpremul = alpha > 1e-4 ? (rgb / alpha) : float3(0, 0, 0);
        unpremul = Dimensions.z != 0u ? AcesFilm(unpremul) : saturate(unpremul);
        rgb = unpremul * alpha;
    } else {
        rgb = Dimensions.z != 0u ? AcesFilm(rgb) : saturate(rgb);
    }
    ResolveOutput o;
    o.Color = float4(rgb, alpha);
    o.Depth = saturate(GuidePosDepth[idx].w);
    return o;
}