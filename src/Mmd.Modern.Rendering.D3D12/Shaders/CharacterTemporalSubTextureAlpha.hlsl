float ActualAlpha(Vertex v) {
    if (Extent.z != 0 && Extent.z != 3) return Coverage.x;
    SurfaceOutput surface;
    surface.Position = v.Position; surface.Normal = v.CoverageNormal;
    surface.Uv = v.Uv; surface.WorldPosition = v.CoverageWorldPosition;
    surface.SphereProjection = v.SphereProjection; surface.LightClip = v.LightClip;
    surface.AdditionalUv = v.AdditionalUv;
    float alpha = PSSurface(surface).a;
    return Extent.z == 3 ? alpha * Controls.w : alpha;
}