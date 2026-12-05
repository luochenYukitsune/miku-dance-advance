cbuffer ClusteredLightConstants : register(b0, space3) {
    row_major float4x4 ClusterView;
    float4 ClusterParams;
    float4 ClusterViewport;
    uint4 ClusterGridDims;
};
StructuredBuffer<uint2> ClusterLightGrid : register(t0, space3);
StructuredBuffer<uint> ClusterLightIndices : register(t1, space3);
uint ComputeClusterIndex(float2 screenPos, float3 worldPos) {
    uint cx = min((uint)max(floor(screenPos.x * ClusterViewport.x * ClusterGridDims.x), 0.0), ClusterGridDims.x - 1u);
    uint cy = min((uint)max(floor(screenPos.y * ClusterViewport.y * ClusterGridDims.y), 0.0), ClusterGridDims.y - 1u);
    float viewZ = mul(float4(worldPos, 1.0), ClusterView).z;
    float depth = viewZ * ClusterViewport.z;
    float sliceF;
    if (ClusterParams.w > 0.5) {
        sliceF = saturate((depth - ClusterParams.x) / max(ClusterParams.y - ClusterParams.x, 1e-30)) * ClusterGridDims.z;
    } else {
        sliceF = log(max(depth, ClusterParams.x) / ClusterParams.x) / max(ClusterParams.z, 1e-30) * ClusterGridDims.z;
    }
    uint cz = min((uint)max(floor(sliceF), 0.0), ClusterGridDims.z - 1u);
    return (cz * ClusterGridDims.y + cy) * ClusterGridDims.x + cx;
}