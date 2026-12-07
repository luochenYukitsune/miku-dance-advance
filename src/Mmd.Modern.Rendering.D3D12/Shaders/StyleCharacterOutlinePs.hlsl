float4 PSCharacterOutline(SurfaceOutput v) : SV_Target {
    float4 texel = DiffuseMap.Sample(SelectedSampler, v.Uv);
    float alpha = EgColor.a * texel.a * (Options.y > 0 ? SphereMap.Sample(SelectedSampler, MdaGetSphereUv(v)).a : 1);
#ifdef MDA_HAS_SUB_TEXTURE
    if (Options.y >= 3 && Options.z > 0) {
        float3 q = v.LightClip.xyz / v.LightClip.w;
        float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
        if (uv.x >= 0 && uv.x <= 1 && uv.y >= 0 && uv.y <= 1) {
            precise float delta = max(q.z - ShadowMap.Sample(ShadowSampler, uv), 0);
            precise float weighted = delta * (ShadowOptions.y > 0 ? 8000 : 1500);
            if (ShadowOptions.y > 0) weighted = weighted * uv.y;
            precise float visibility = 1 - saturate(weighted - .3);
            float originalC = min(saturate(dot(normalize(v.Normal), IncomingLight.xyz) * 3), visibility);
            if (originalC < 1) alpha *= originalC + ToonShadowColor.w * (1 - originalC);
        }
    }
#endif
    if (Options.w > 0) {
        float3 q = v.LightClip.xyz / v.LightClip.w;
        float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
        if (uv.x >= 0 && uv.x <= 1 && uv.y >= 0 && uv.y <= 1) alpha = .5;
    }
    clip(alpha - Options.x);
    float3 color = CharacterOutlineColor.rgb;
    if (CharacterOutlineOptions.x > 0) {
        color = saturate(EgColor.rgb * MorphDiffuse(texel.rgb));
        if (CharacterOutlineOptions.z > 0) {
            float luma = dot(color, float3(.2126, .7152, .0722));
            color = saturate(luma + (color - luma) * CharacterOutlineOptions.w) * CharacterOutlineOptions.z;
        }
        else color = color * .55 + .025;
    }
    float4 outlineColor = float4(color, alpha * CharacterOutlineColor.a);
#ifdef MDA_STYLE_HOOK_OUTLINE_COLOR
    outlineColor = MdaStyleOutlineColor(v, outlineColor);
#endif
    return outlineColor;
}