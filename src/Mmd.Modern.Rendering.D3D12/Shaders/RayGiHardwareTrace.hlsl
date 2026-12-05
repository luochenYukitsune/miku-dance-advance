bool TraceClosest(GiRay ray, out GiHit hit) {
    RayDesc desc;
    desc.Origin=ray.Origin; desc.Direction=ray.Direction; desc.TMin=ray.TMin; desc.TMax=ray.TMax;
    RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> query;
    query.TraceRayInline(GiHardwareScene,RAY_FLAG_NONE,0xff,desc);
    bool found=false; float closest=ray.TMax;
    while(query.Proceed()) {
        if(query.CandidateType()!=CANDIDATE_NON_OPAQUE_TRIANGLE) continue;
        uint triangleIndex=query.CandidatePrimitiveIndex();
        float2 barycentrics=query.CandidateTriangleBarycentrics();
        float distance=query.CandidateTriangleRayT();
        if(distance<ray.TMin||distance>closest) continue;
    #ifdef PT_SKIP_STYLED_HIT
        if (PT_SKIP_STYLED_HIT(ray, triangleIndex)) continue;
    #endif
        if(!AcceptCandidate(triangleIndex,barycentrics,ray.Direction)) continue;
        found=true; closest=distance;
        GiTriangle tri=GiTriangles[triangleIndex];
        uint front=dot(cross(tri.P1.xyz-tri.P0.xyz,tri.P2.xyz-tri.P0.xyz),ray.Direction)<0?1:0;
        hit.TriangleIndex=triangleIndex; hit.T=distance; hit.Barycentrics=barycentrics; hit.FrontFace=front;
    }
    return found;
}
bool TraceAny(GiRay ray) {
    RayDesc desc;
    desc.Origin=ray.Origin; desc.Direction=ray.Direction; desc.TMin=ray.TMin; desc.TMax=ray.TMax;
    RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> query;
    query.TraceRayInline(GiHardwareScene,RAY_FLAG_NONE,0xff,desc);
    while(query.Proceed()) {
        if(query.CandidateType()!=CANDIDATE_NON_OPAQUE_TRIANGLE) continue;
        if(AcceptCandidate(query.CandidatePrimitiveIndex(),query.CandidateTriangleBarycentrics(),ray.Direction))
            return true;
    }
    return false;
}