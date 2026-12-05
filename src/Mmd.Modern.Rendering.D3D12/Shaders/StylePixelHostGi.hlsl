float3 GiOccludableFill(SurfaceOutput v) {
    float3 texel = DiffuseMap.Sample(SelectedSampler, v.Uv).rgb;
#if defined(MDA_STYLE_HOOK_ALBEDO_TRANSFORM)
    precise float3 fill = MdaStyleAlbedoTransform(v, PmxMaterialSaturation(EgColor.rgb * MorphDiffuse(texel))) * GiAmbientShare.rgb;
#else
    precise float3 fill;
    if (PmxMaterialTreatmentParams.x != 1 || PmxMaterialTreatmentParams.y != 0)
        fill = PmxMaterialSaturation(EgColor.rgb * MorphDiffuse(texel)) * GiAmbientShare.rgb;
    else
        fill = EgColor.rgb * GiAmbientShare.rgb * MorphDiffuse(texel);
#endif
    bool multiplySphere = Options.y == 1;
#ifdef MDA_HAS_SUB_TEXTURE
    multiplySphere = multiplySphere || (Options.y >= 3 && (Options.y != 4 || Options.z == 0));
#endif
    if (multiplySphere)
        fill = fill * MorphSphere(SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)).rgb, false);
    float3 n = normalize(v.Normal);
    float3 l = IncomingLight.xyz;
    float nDotL = dot(n, l);
    float3 q = v.LightClip.xyz / v.LightClip.w;
    float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
    bool inShadowMap = uv.x >= 0 && uv.x <= 1 && uv.y >= 0 && uv.y <= 1;
    precise float visibility = 1;
    if (inShadowMap) {
        visibility = MdaSamplePrimaryShadowVisibility(uv, q.z, v.Position.xy);
    }
    float c = MdaStyleLightResponse(v, n, l, visibility);
#ifdef MDA_STYLE_HOOK_PALETTE_FACTOR
    return fill * MdaStylePaletteFactor(v, c, nDotL, visibility);
#else
    if (!inShadowMap) return fill * MdaStylePaletteFactor(v, c, nDotL, 1);
    if (Options.z > 0) return fill * (c + ToonShadowColor.rgb * (1 - c));
    return fill * c + fill * ToonShadowColor.rgb * (1 - c);
#endif
}
bool GiToonPaletteDelta(SurfaceOutput v, float3 incident, out float3 increment) {
    increment = 0;
    if (GiSurfaceStrength == 0 || all(incident == 0)) return false;
    float3 q = v.LightClip.xyz / v.LightClip.w;
    float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
    precise float visibility = 1;
    if (uv.x >= 0 && uv.x <= 1 && uv.y >= 0 && uv.y <= 1) {
        visibility = MdaSamplePrimaryShadowVisibility(uv, q.z, v.Position.xy);
    }
    float3 n = normalize(v.Normal);
    float3 l = IncomingLight.xyz;
    float nDotL = dot(n, l);
    float c = MdaStyleLightResponse(v, n, l, visibility);
#ifndef MDA_STYLE_HOOK_PALETTE_FACTOR
    if (c == 1) return false;
    precise float3 toonFactor = c + ToonShadowColor.rgb * (1 - c);
#else
    precise float3 toonFactor = MdaStylePaletteFactor(v, c, nDotL, visibility);
#endif
    precise float3 diffuseLit = MdaComputeDiffuseLit(v);
    if (GiAmbientShare.w == 2) {
        float luminance = dot(max(incident, 0), float3(.2126, .7152, .0722));
        float mapped = saturate(GiSurfaceStrength * luminance / 1.0);
        float fill = floor(mapped * 4 + .5) * .0625;
        increment = diffuseLit * max(1 - toonFactor, 0) * fill;
        return any(increment != 0);
    }
    increment = diffuseLit * max(1 - toonFactor, 0) * saturate(GiSurfaceStrength * max(incident, 0) / 1.0);
    return any(increment != 0);
}
float4 MdaPSSurfaceGi(SurfaceOutput v, uint primitive) {
    float4 color = MdaPSSurface(v);
    int3 pixel = int3((int2)v.Position.xy, 0);
    float4 receiver = SurfaceGiNormal.Load(pixel);
    float depth = SurfaceGiPosition.Load(pixel).w;
    if (color.a >= .999 && receiver.w == (float)(GiTriangleBase + primitive + 1) && depth == v.Position.z) {
        float4 transport = SurfaceIndirect[pixel.y * GiSurfaceWidth + pixel.x];
        if (GiOcclusionStrength > 0) color.rgb -= GiOccludableFill(v) * ((1 - transport.a) * GiOcclusionStrength);
        if (GiAmbientShare.w >= 1) {
            float3 increment;
            if (!GiToonPaletteDelta(v, transport.rgb, increment)) return color;
            color.rgb += increment;
            return color;
        }
        color.rgb += transport.rgb * GiSurfaceStrength;
    }
    return color;
}