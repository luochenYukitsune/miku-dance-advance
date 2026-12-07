#include "EndfieldV2Common.hlsli"

// Arknights: Endfield V2 FaceSDF Surface (EndfieldRgbCmM dual-map + Screen-Space Hair-on-Face Shadow — ZERO 90% suppression!)
// Plugin constants (48 bytes):
//   [0]  FaceSdfForward.xyz
//   [16] FaceSdfRight.xyz
//   [32] FaceSdfParameters: transition, offset, faceNormalWeight, 0
// Plugin Textures:
//   slot 0: FaceSdfMap (Linear)
//   slot 1: FaceCombinedMap (Linear)

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);

    float4 fwdVec = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 rightVec = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 sdfParams = MdaV2LoadPluginFloat4(drawData, 32u);

    float transition = max(sdfParams.x, 1e-4);
    float offset = sdfParams.y;
    float faceNormalWeight = sdfParams.z > 0.0 ? sdfParams.z : 1.0;

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float subTexAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((sIn.MaterialFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
    float alpha = EndfieldV2ClipAndResolveAlpha(drawData, albedoSample.a * subTexAlpha, sIn.MaterialFlags);

    float3 geoN = EndfieldV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5)
        geoN = -geoN;

    float3 lightDir = EndfieldV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float3 lightColor = MdaV2ResolveCharacterPrimaryLight(
        max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0), true);

    float f = dot(fwdVec.xyz, lightDir);
    float r = dot(rightVec.xyz, lightDir);
    float planeLenSq = f * f + r * r;
    float sdfBand;
    if (planeLenSq <= 1e-8)
    {
        sdfBand = EndfieldV2LightResponse(dot(geoN, lightDir), 1.0, 0.5, 0.1, faceNormalWeight, 1.0);
    }
    else
    {
        float invLen = rsqrt(planeLenSq);
        f *= invLen;
        r *= invLen;
        float2 faceUv = sIn.Uv;
        if (r <= 0.0) faceUv.x = 1.0 - faceUv.x;
        float3 sdf = EndfieldV2SampleRoutedTex(drawData, 0.0, MDA_SAMPLER_LINEAR_WRAP, faceUv, float4(1.0, 1.0, 0.0, 1.0)).rgb;
        float2 combined = EndfieldV2SampleRoutedTex(drawData, 1.0, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(1.0, 0.0, 0.0, 1.0)).rg;
        float value = saturate(saturate(sdf.r + sdf.b) * sdf.g - combined.g);
        float scale = combined.r > 0.0 ? combined.r : 1.0;
        float center = offset - (f * 0.5 + 0.5);
        float lower = saturate(scale * (center - transition));
        float upper = center + transition;
        sdfBand = abs(upper - lower) <= 1e-5 ? 0.0 : saturate((value - lower) / (upper - lower));
        sdfBand = lerp(1.0, sdfBand, saturate(faceNormalWeight));
    }

    // Cleanly compose FaceSDF with head-centered stage CSM shadow and Screen-Space Hair-on-Face Shadow (never suppressed!)
    float hairOnFaceVis = MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, drawData.FaceCenterWorld.w);
    bool receiveSelfShadow = (sIn.MaterialFlags & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;
    float2 screenPixel = sIn.ScreenUv * g_ViewportMetrics.xy;
    float stageShadowVis = receiveSelfShadow
        ? MdaV2SampleFaceStageShadow(drawData, sIn.WorldPosition, lightDir, screenPixel, false)
        : 1.0;
    float faceLitBeforeHair = sdfBand * stageShadowVis;
    float effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, faceLitBeforeHair));
    float litFactor = min(faceLitBeforeHair, effectiveHairVis);

    float3 lowFreqAmbient = MdaV2ComputeLowFrequencyAmbient(geoN, sIn.ScreenUv, true);
    float3 ambientBase = MdaV2ResolveAmbientBase(drawData, lowFreqAmbient, false);

    float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
    float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
        max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
        g_AmbientTintAndStrength.w * 0.22);
    float3 celShadow = toonShadow * shadowEnvTint;
    float3 directColor = albedo * EndfieldV2ComposeTwoZoneCel(lightColor, celShadow, ambientBase, litFactor);
    if (effectiveHairVis < 0.999)
    {
        directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
    }
    directColor = MdaV2ApplyTerminatorAndShadowHue(
        directColor, albedo, litFactor, g_LightingFeedback.y * 0.45 * smoothstep(0.22, 0.65, stageShadowVis), 0.0, true);

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(drawData, sIn.WorldPosition, geoN, albedo, true, false);
    float3 finalHdr = SanitizeHdr(directColor + multiLight + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45;
    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = geoN;
    sOut.Roughness = 0.82;
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    sOut.AoWeight = 0.0;
    return sOut;
}
