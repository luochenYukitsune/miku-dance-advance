float3 MdaComputeBaseColor(SurfaceOutput v, bool allowStandardSphereMaps) {
    float4 texel = DiffuseMap.Sample(SelectedSampler, v.Uv);
    float4 sphere = Options.y > 0 ? SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)) : float4(1, 1, 1, 1);
    precise float3 baseColor = PmxMaterialSaturation(EgColor.rgb * MorphDiffuse(texel.rgb));
#ifdef MDA_STYLE_HOOK_ALBEDO_TRANSFORM
    baseColor = MdaStyleAlbedoTransform(v, baseColor);
#endif
    if (allowStandardSphereMaps) {
        if (Options.y == 1) baseColor = baseColor * MorphSphere(sphere.rgb, false);
        if (Options.y == 2) baseColor = baseColor + MorphSphere(sphere.rgb, true);
    }
#ifdef MDA_HAS_SUB_TEXTURE
    if (Options.y >= 3) {
        if (Options.y == 4 && Options.z > 0) baseColor += MorphSphere(sphere.rgb, true);
        else baseColor *= MorphSphere(sphere.rgb, false);
    }
#endif
    return baseColor;
}
float3 MdaComputeAlbedo(SurfaceOutput v) {
    return MdaComputeBaseColor(v, true);
}
float3 MdaComputeDiffuseLit(SurfaceOutput v) {
    precise float3 diffuseLit = PmxMaterialSaturation(EgColor.rgb * MorphDiffuse(DiffuseMap.Sample(SelectedSampler, v.Uv).rgb));
#ifdef MDA_STYLE_HOOK_ALBEDO_TRANSFORM
    diffuseLit = MdaStyleAlbedoTransform(v, diffuseLit);
#endif
    bool multiplySphere = Options.y == 1;
#ifdef MDA_HAS_SUB_TEXTURE
    multiplySphere = multiplySphere || (Options.y >= 3 && (Options.y != 4 || Options.z == 0));
#endif
    if (multiplySphere)
        diffuseLit = diffuseLit * MorphSphere(SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)).rgb, false);
    return diffuseLit;
}
float4 MdaPSSurfaceCore(SurfaceOutput v, out float hairBand) {
    float4 texel = DiffuseMap.Sample(SelectedSampler, v.Uv);
    float4 sphere = Options.y > 0 ? SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)) : float4(1, 1, 1, 1);
    float alpha = EgColor.a * texel.a * sphere.a;
    precise float3 baseColor = PmxMaterialSaturation(EgColor.rgb * MorphDiffuse(texel.rgb));
#ifdef MDA_STYLE_HOOK_ALBEDO_TRANSFORM
    baseColor = MdaStyleAlbedoTransform(v, baseColor);
#endif
    if (Options.y == 1) baseColor = baseColor * MorphSphere(sphere.rgb, false);
    if (Options.y == 2) baseColor = baseColor + MorphSphere(sphere.rgb, true);
#ifdef MDA_HAS_SUB_TEXTURE
    if (Options.y >= 3) {
        if (Options.y == 4 && Options.z > 0) baseColor += MorphSphere(sphere.rgb, true);
        else baseColor *= MorphSphere(sphere.rgb, false);
    }
#endif
    float3 n = normalize(v.Normal);
    float3 l = IncomingLight.xyz;
    float3 h = normalize(l + normalize(EyePosition.xyz - v.WorldPosition));
#ifdef MDA_STYLE_HOOK_SPECULAR
    float3 highlight = MdaStyleSpecular(v, n, h, l, baseColor);
#else
    float3 highlight = saturate(pow(max(0, dot(n, h)), SpecularPower.w) * SpecularPower.rgb);
#endif
    hairBand = 0;
    if (PmxMaterialTreatmentParams.z > 0) highlight += PmxGenericHair(v, n, h, l, baseColor, hairBand);
    float3 q = v.LightClip.xyz / v.LightClip.w;
    float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
    bool inShadowMap = uv.x >= 0 && uv.x <= 1 && uv.y >= 0 && uv.y <= 1;
    precise float visibility = 1;
    if (inShadowMap) {
        visibility = MdaSamplePrimaryShadowVisibility(uv, q.z, v.Position.xy);
    }
    float nDotL = dot(n, l);
    float originalC = inShadowMap ? min(saturate(nDotL * 3), visibility) : 1;
    float c = MdaStyleLightResponse(v, n, l, visibility);
    precise float3 color;
#ifdef MDA_STYLE_HOOK_PALETTE_FACTOR
    color = baseColor * MdaStylePaletteFactor(v, c, nDotL, visibility) + (inShadowMap ? highlight * originalC : highlight);
#else
    if (inShadowMap) {
        if (Options.z > 0) color = baseColor * (c + ToonShadowColor.rgb * (1 - c)) + highlight * originalC;
        else color = baseColor * c + baseColor * ToonShadowColor.rgb * (1 - c) + highlight * originalC;
    } else {
        color = baseColor * c + baseColor * ToonShadowColor.rgb * (1 - c) + highlight;
    }
#endif
#ifdef MDA_HAS_SUB_TEXTURE
    if (inShadowMap && Options.y >= 3 && Options.z > 0 && originalC < 1) alpha *= originalC + ToonShadowColor.w * (1 - originalC);
#endif
    if (inShadowMap && Options.w > 0) alpha = .5;
    clip(alpha - Options.x);
    if (inShadowMap) hairBand *= originalC;
#ifdef MDA_HAS_SKY_ENVIRONMENT
    color += MdaApplySceneSkyDiffuse(baseColor, n);
#endif
    return float4(color, alpha);
}
float4 MdaPSSurfaceCore(SurfaceOutput v) {
    float hairBand;
    return MdaPSSurfaceCore(v, hairBand);
}
