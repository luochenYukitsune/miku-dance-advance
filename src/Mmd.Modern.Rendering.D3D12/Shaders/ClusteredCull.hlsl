struct ClusterAabb {
    float4 Min;
    float4 Max;
};
struct NativeLight {
    float4 PositionKind; float4 DirectionRange; float4 ColorIntensity; float4 ConeShadow; float4 AreaRightTile;
};
cbuffer CullConstants : register(b0) {
    row_major float4x4 View;
    uint4 GridAndCount;
    uint4 Limits;
};
cbuffer NativeSharedLightConstants : register(b0, space1) {
    float4 NativeAtlasLayout;
    NativeLight NativeLights[32];
    row_major float4x4 NativeShadowMatrices[768];
};
StructuredBuffer<ClusterAabb> ClusterAabbs : register(t0);
RWStructuredBuffer<uint2> ClusterLightGrid : register(u0);
RWStructuredBuffer<uint> ClusterLightIndices : register(u1);

bool IntersectsSphereAabb(float3 center, float radius, float3 bMin, float3 bMax) {
    float3 closest = clamp(center, bMin, bMax);
    float3 delta = closest - center;
    return dot(delta, delta) <= radius * radius;
}

[numthreads(64, 1, 1)]
void CSCullLights(uint3 id : SV_DispatchThreadID) {
    uint clusterIndex = id.x;
    if (clusterIndex >= Limits.y) return;

    ClusterAabb box = ClusterAabbs[clusterIndex];
    uint maxLights = Limits.x;
    uint offset = clusterIndex * maxLights;
    uint count = 0u;
    uint lightCount = min(GridAndCount.w, 32u);

    [loop] for (uint i = 0u; i < lightCount; i++) {
        NativeLight light = NativeLights[i];
        float kind = light.PositionKind.w;
        bool visible = false;
        if (kind == 0.0) {
            visible = true;
        } else {
            float3 viewPos = mul(float4(light.PositionKind.xyz, 1.0), View).xyz;
            float range = light.DirectionRange.w;
            if (kind == 1.0) {
                visible = IntersectsSphereAabb(viewPos, range, box.Min.xyz, box.Max.xyz);
            } else if (kind == 2.0) {
                if (IntersectsSphereAabb(viewPos, range, box.Min.xyz, box.Max.xyz)) {
                    float3 viewDir = normalize(mul(float4(light.DirectionRange.xyz, 0.0), View).xyz);
                    float cosOuter = clamp(light.ConeShadow.y, 0.0, 1.0);
                    float sinOuter = sqrt(max(1.0 - cosOuter * cosOuter, 0.0));
                    float3 coneCenter;
                    float coneRadius;
                    if (cosOuter < 0.70710678) {
                        coneCenter = viewPos + viewDir * (range * cosOuter);
                        coneRadius = range * sinOuter;
                    } else {
                        coneRadius = range / max(2.0 * cosOuter, 1e-4);
                        coneCenter = viewPos + viewDir * coneRadius;
                    }
                    visible = IntersectsSphereAabb(coneCenter, coneRadius, box.Min.xyz, box.Max.xyz);
                }
            } else {
                float halfW = light.ConeShadow.x;
                float halfH = light.ConeShadow.y;
                float areaExtent = sqrt(halfW * halfW + halfH * halfH) * 0.5773502691896258;
                visible = IntersectsSphereAabb(viewPos, range + areaExtent, box.Min.xyz, box.Max.xyz);
            }
        }
        if (visible && count < maxLights) {
            ClusterLightIndices[offset + count] = i;
            count++;
        }
    }
    ClusterLightGrid[clusterIndex] = uint2(offset, count);
}