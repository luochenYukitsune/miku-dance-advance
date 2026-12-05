struct ClusterAabb {
    float4 Min;
    float4 Max;
};
cbuffer BuildConstants : register(b0) {
    row_major float4x4 InverseProjection;
    float4 NearFarLogOrtho;
    uint4 GridAndSign;
};
RWStructuredBuffer<ClusterAabb> ClusterAabbs : register(u0);

float3 UnprojectNear(float nx, float ny) {
    float4 clip = mul(float4(nx, ny, 0.0, 1.0), InverseProjection);
    return clip.xyz / clip.w;
}

float3 ProjectToDepth(float3 nearPoint, float targetViewZ, bool orthographic) {
    if (orthographic) return float3(nearPoint.x, nearPoint.y, targetViewZ);
    float scale = abs(nearPoint.z) > 1e-30 ? targetViewZ / nearPoint.z : 1.0;
    return nearPoint * scale;
}

[numthreads(4, 4, 4)]
void CSBuildClusters(uint3 id : SV_DispatchThreadID) {
    if (id.x >= GridAndSign.x || id.y >= GridAndSign.y || id.z >= GridAndSign.z) return;
    float ndcMinX = ((float)id.x / GridAndSign.x) * 2.0 - 1.0;
    float ndcMaxX = ((float)(id.x + 1u) / GridAndSign.x) * 2.0 - 1.0;
    float ndcMaxY = 1.0 - ((float)id.y / GridAndSign.y) * 2.0;
    float ndcMinY = 1.0 - ((float)(id.y + 1u) / GridAndSign.y) * 2.0;

    float nearD = NearFarLogOrtho.x;
    float farD = NearFarLogOrtho.y;
    bool ortho = NearFarLogOrtho.w > 0.5;
    float t0 = (float)id.z / GridAndSign.z;
    float t1 = (float)(id.z + 1u) / GridAndSign.z;
    float depthNear = ortho ? lerp(nearD, farD, t0) : nearD * pow(farD / nearD, t0);
    float depthFar = ortho ? lerp(nearD, farD, t1) : nearD * pow(farD / nearD, t1);

    float zSign = GridAndSign.w != 0u ? 1.0 : -1.0;
    float viewZNear = zSign * depthNear;
    float viewZFar = zSign * depthFar;

    float3 p00 = UnprojectNear(ndcMinX, ndcMinY);
    float3 p10 = UnprojectNear(ndcMaxX, ndcMinY);
    float3 p01 = UnprojectNear(ndcMinX, ndcMaxY);
    float3 p11 = UnprojectNear(ndcMaxX, ndcMaxY);

    float3 c0 = ProjectToDepth(p00, viewZNear, ortho);
    float3 c1 = ProjectToDepth(p10, viewZNear, ortho);
    float3 c2 = ProjectToDepth(p01, viewZNear, ortho);
    float3 c3 = ProjectToDepth(p11, viewZNear, ortho);
    float3 c4 = ProjectToDepth(p00, viewZFar, ortho);
    float3 c5 = ProjectToDepth(p10, viewZFar, ortho);
    float3 c6 = ProjectToDepth(p01, viewZFar, ortho);
    float3 c7 = ProjectToDepth(p11, viewZFar, ortho);

    float3 bMin = min(min(min(c0, c1), min(c2, c3)), min(min(c4, c5), min(c6, c7)));
    float3 bMax = max(max(max(c0, c1), max(c2, c3)), max(max(c4, c5), max(c6, c7)));

    uint index = (id.z * GridAndSign.y + id.y) * GridAndSign.x + id.x;
    ClusterAabb result;
    result.Min = float4(bMin, 0.0);
    result.Max = float4(bMax, 0.0);
    ClusterAabbs[index] = result;
}