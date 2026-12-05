float3 CharacterRemainingLightBudget(SurfaceOutput v) {
    precise float3 diffuseLit = MdaComputeDiffuseLit(v);
    if (!all(isfinite(diffuseLit)) || any(diffuseLit < 0)
        || !all(isfinite(ToonShadowColor.rgb)) || any(ToonShadowColor.rgb < 0) || any(ToonShadowColor.rgb > 1)) return -1;
    float3 q = v.LightClip.xyz / v.LightClip.w;
    float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
    precise float visibility = 1;
    if (uv.x >= 0 && uv.x <= 1 && uv.y >= 0 && uv.y <= 1) {
        visibility = MdaSamplePrimaryShadowVisibility(uv, q.z, v.Position.xy);
    }
    float3 n = normalize(v.Normal);
    float3 l = IncomingLight.xyz;
    float c = MdaStyleLightResponse(v, n, l, visibility);
    precise float3 toonFactor = MdaStylePaletteFactor(v, c, dot(n, l), visibility);
    return diffuseLit * max(1 - toonFactor, 0);
}
float CharacterAddedLightScale(float3 budget, float3 directIncrement, float3 giIncrement) {
    precise float3 total = directIncrement + giIncrement;
    if (any(budget < 0) || !all(isfinite(budget)) || any(directIncrement < 0) || any(giIncrement < 0)
        || !all(isfinite(total))) return 1;
    if (all(total <= budget)) return 1;
    float scale = 1;
    if (total.x > 0) scale = min(scale, budget.x / total.x);
    if (total.y > 0) scale = min(scale, budget.y / total.y);
    if (total.z > 0) scale = min(scale, budget.z / total.z);
    return scale;
}
float4 CharacterGiSurfaceBase(SurfaceOutput v, uint primitive, out float3 giIncrement, out bool hasGiIncrement) {
    giIncrement = 0; hasGiIncrement = false;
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
            giIncrement = increment; hasGiIncrement = true; return color;
        }
        giIncrement = transport.rgb * GiSurfaceStrength; hasGiIncrement = true;
    }
    return color;
}
float4 MdaPSSurfaceNativeDirectPalette(SurfaceOutput v) {
    float4 color = MdaPSSurface(v);
    float3 directIncrement = NativeDirect(v);
    if (NativeDiffuse.a <= 0) { color.rgb = NativeAddSoft(color.rgb, directIncrement); return color; }
    float scale = CharacterAddedLightScale(CharacterRemainingLightBudget(v), directIncrement, 0);
    if (scale == 1) color.rgb += directIncrement;
    else color.rgb += scale * directIncrement;
    return color;
}
float4 MdaPSSurfaceGiNativeDirectPalette(SurfaceOutput v, uint primitive) {
    if (NativeDiffuse.a <= 0) {
        float4 color = MdaPSSurfaceGi(v, primitive);
        color.rgb = NativeAddSoft(color.rgb, NativeDirect(v));
        return color;
    }
    if (GiAmbientShare.w < 1) {
        float4 color = MdaPSSurfaceGi(v, primitive);
        float3 directIncrement = NativeDirect(v);
        float scale = CharacterAddedLightScale(CharacterRemainingLightBudget(v), directIncrement, 0);
        if (scale == 1) color.rgb += directIncrement;
        else color.rgb += scale * directIncrement;
        return color;
    }
    float3 giIncrement; bool hasGiIncrement;
    float4 color = CharacterGiSurfaceBase(v, primitive, giIncrement, hasGiIncrement);
    float3 directIncrement = NativeDirect(v);
    float scale = CharacterAddedLightScale(CharacterRemainingLightBudget(v), directIncrement, giIncrement);
    if (scale == 1) {
        if (hasGiIncrement) color.rgb += giIncrement;
        color.rgb += directIncrement;
    } else color.rgb += scale * (directIncrement + giIncrement);
    return color;
}