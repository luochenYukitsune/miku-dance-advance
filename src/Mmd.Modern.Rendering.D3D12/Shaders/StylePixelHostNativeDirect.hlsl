float3 NativeDirect(SurfaceOutput v) {
    float3 worldDx = ddx(v.WorldPosition), worldDy = ddy(v.WorldPosition);
    float3 n = normalize(v.Normal);
    float3 texel = DiffuseMap.Sample(SelectedSampler, v.Uv).rgb;
    float3 diffuse = PmxMaterialSaturation(NativeDiffuse.rgb * MorphDiffuse(texel));
#ifdef MDA_STYLE_HOOK_ALBEDO_TRANSFORM
    diffuse = MdaStyleAlbedoTransform(v, diffuse);
#endif
    bool multiplySphere = Options.y == 1;
#ifdef MDA_HAS_SUB_TEXTURE
    multiplySphere = multiplySphere || (Options.y >= 3 && (Options.y != 4 || Options.z == 0));
#endif
    if (multiplySphere) diffuse *= MorphSphere(SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)).rgb, false);
    float3 result = 0;
    float3 automaticIncident = 0;
    if (NativeAtlasLayout.z > 0) result = diffuse * NativeAtlasLayout.z;
#ifdef MDA_CLUSTERED_LIGHTS
    uint mdaClusterIndex = ComputeClusterIndex(v.Position.xy, v.WorldPosition);
    uint2 mdaClusterRange = ClusterLightGrid[mdaClusterIndex];
    [loop] for (uint mdaClusterSlot = 0; mdaClusterSlot < mdaClusterRange.y; mdaClusterSlot++) {
        uint i = ClusterLightIndices[mdaClusterRange.x + mdaClusterSlot];
#else
    [loop] for (uint i = 0; i < (uint)NativeInfo.x; i++) {
#endif
        uint bit = 1u << i;
        bool explicitReceiver = (NativeInfo.y & bit) != 0;
        if (!explicitReceiver && (AutomaticReceiverMask & bit) == 0) continue;
        NativeLight source = NativeLights[i];
        [loop] for (uint sample = 0; sample < (source.PositionKind.w == 3 ? 4u : 1u); sample++) {
            NativeLight light = NativeSample(source, sample);
            float3 delta = light.PositionKind.xyz - v.WorldPosition;
            float distanceSquared = max(dot(delta, delta), .0001);
            float3 l = light.PositionKind.w == 0 ? -light.DirectionRange.xyz : delta * rsqrt(distanceSquared);
            float attenuation = NativeLightAttenuation(light.PositionKind, light.DirectionRange, light.ConeShadow, distanceSquared, l);
            float toon = NATIVE_LIGHT_RESPONSE(v, n, l);
            if (toon <= 0 || attenuation <= 0) continue;
            float visibility = NativeVisibility(i, light, v.WorldPosition, n, l, worldDx, worldDy, sample);
            if (explicitReceiver) result += diffuse * light.ColorIntensity.rgb * (light.ColorIntensity.w * attenuation * toon * visibility);
            else automaticIncident += light.ColorIntensity.rgb * (light.ColorIntensity.w * attenuation * toon * visibility);
        }
    }
    if (AutomaticReceiverMask != 0) {
        float peak = max(automaticIncident.x, max(automaticIncident.y, automaticIncident.z));
        result += saturate(diffuse) * (automaticIncident / (1 + peak)) * AutomaticResponse;
    }
    return result;
}
float4 MdaPSSurfaceNative(SurfaceOutput v) {
    float4 color = MdaPSSurface(v);
    color.rgb = NativeAddSoft(color.rgb, NativeDirect(v));
    return color;
}
float4 MdaPSSurfaceGiNative(SurfaceOutput v, uint primitive) {
    float4 color = MdaPSSurfaceGi(v, primitive);
    color.rgb = NativeAddSoft(color.rgb, NativeDirect(v));
    return color;
}