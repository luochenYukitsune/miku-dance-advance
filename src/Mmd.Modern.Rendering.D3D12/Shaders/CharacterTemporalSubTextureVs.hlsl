    CoverageInput original;
    original.Position = Extent.z == 3 ? v.SourcePosition : v.Current;
    original.Normal = v.Normal; original.Uv = v.Uv; original.AdditionalUv = v.AdditionalUv;
    SurfaceOutput surface = VSSurface(original);
    o.CoverageNormal = surface.Normal; o.CoverageWorldPosition = surface.WorldPosition;
    o.AdditionalUv = surface.AdditionalUv; o.LightClip = surface.LightClip;