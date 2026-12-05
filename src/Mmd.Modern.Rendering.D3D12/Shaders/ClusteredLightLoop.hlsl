uint mdaClusterIndex = ComputeClusterIndex(v.Position.xy, v.WorldPosition);
uint2 mdaClusterRange = ClusterLightGrid[mdaClusterIndex];
[loop] for (uint mdaClusterSlot = 0; mdaClusterSlot < mdaClusterRange.y; mdaClusterSlot++) {
    uint i = ClusterLightIndices[mdaClusterRange.x + mdaClusterSlot];