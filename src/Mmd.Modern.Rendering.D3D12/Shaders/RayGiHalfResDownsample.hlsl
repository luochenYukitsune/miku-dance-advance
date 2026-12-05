cbuffer HalfResConstants : register(b0) { uint4 Dimensions; };
Texture2D<float4> FullPosition : register(t0);
Texture2D<float4> FullNormal : register(t1);
RWTexture2D<float4> HalfPosition : register(u0);
RWTexture2D<float4> HalfNormal : register(u1);

[numthreads(8, 8, 1)]
void DownsampleCS(uint3 thread : SV_DispatchThreadID) {
    if (thread.x >= Dimensions.z || thread.y >= Dimensions.w) return;
    int2 basePixel = int2(thread.xy) * 2;
    int2 maxPixel = int2(Dimensions.xy) - 1;
    float4 bestPos = 0;
    float4 bestNorm = 0;
    float bestDepth = 2.0;
    bool found = false;
    [unroll] for (int dy = 0; dy < 2; dy++) {
        [unroll] for (int dx = 0; dx < 2; dx++) {
            int2 p = min(basePixel + int2(dx, dy), maxPixel);
            float4 pos = FullPosition.Load(int3(p, 0));
            float4 norm = FullNormal.Load(int3(p, 0));
            if (all(isfinite(pos)) && all(isfinite(norm)) && norm.w >= 1.0 && pos.w >= 0.0 && pos.w <= 1.0) {
                if (!found || pos.w < bestDepth) {
                    bestPos = pos;
                    bestNorm = norm;
                    bestDepth = pos.w;
                    found = true;
                }
            }
        }
    }
    HalfPosition[thread.xy] = bestPos;
    HalfNormal[thread.xy] = bestNorm;
}