#include "WutheringV2Common.hlsli"

// Wuthering Waves V2 FaceSDF Surface (cleanly composed with Screen-Space Hair-on-Face Shadow — ZERO 90% suppression!)
// Plugin constants (48 bytes):
//   [0]  FaceSdfForward.xyz
//   [16] FaceSdfRight.xyz
//   [32] FaceSdfParameters: transition, offset, useAlpha, faceNormalWeight
// Plugin Texture slot 0: FaceSdfMap (Linear)

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);

    float4 fwdVec = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 rightVec = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 sdfParams = MdaV2LoadPluginFloat4(drawData, 32u);

    float width = max(sdfParams.x, 0.001);
    float offset = sdfParams.y;
    bool useAlpha = sdfParams.z > 0.5;
    float faceNormalWeight = sdfParams.w > 0.0 ? sdfParams.w : 1.0;

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float subTexAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((sIn.MaterialFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
    float alpha = WutheringV2ClipAndResolveAlpha(drawData, albedoSample.a * subTexAlpha, sIn.MaterialFlags);

    float3 geoN = WutheringV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5)
        geoN = -geoN;

    float3 lightDir = WutheringV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float3 lightColor = MdaV2ResolveCharacterPrimaryLight(
        max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0), true);

    float f = dot(fwdVec.xyz, lightDir);
    float r = dot(rightVec.xyz, lightDir);
    float planeLenSq = f * f + r * r;
    float sdfBand;
    if (planeLenSq <= 1e-8)
    {
        sdfBand = WutheringV2RawLightResponse(dot(geoN, lightDir), 1.0, 0.5, 0.2, faceNormalWeight, 1.0);
    }
    else
    {
        float invLen = rsqrt(planeLenSq);
        f *= invLen;
        r *= invLen;
        float2 faceUv = sIn.Uv;
        if (r > 0.0) faceUv.x = 1.0 - faceUv.x;
        float4 sdfSample = WutheringV2SamplePluginLevel(drawData, 0u, MDA_SAMPLER_LINEAR_WRAP, faceUv, float4(1.0, 1.0, 1.0, 1.0));
        float sdf = useAlpha ? sdfSample.a : sdfSample.r;
        float center = offset - (f * 0.5 + 0.5);
        float q0 = saturate((sdf - center + width) / max(2.0 * width, 1e-5));
        sdfBand = saturate((q0 - 0.35) / 0.15);
        sdfBand = lerp(1.0, sdfBand, saturate(faceNormalWeight));
    }

    // Compose FaceSDF cleanly with head-centered stage CSM shadow and Screen-Space Hair-on-Face Shadow (never suppressed!)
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

    float3 directColor = albedo * WutheringV2ComposeTwoZoneCel(lightColor, celShadow, ambientBase, litFactor);
    if (effectiveHairVis < 0.999)
    {
        directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
    }
    directColor = MdaV2ApplyTerminatorAndShadowHue(
        directColor, albedo, litFactor, g_LightingFeedback.y * 0.45 * smoothstep(0.22, 0.65, stageShadowVis), 0.0, true);

    float3 halfVec = WutheringV2SafeNormalize(lightDir + sIn.ViewDir, geoN);
    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float specHeadroom = lerp(0.18, 1.0, saturate(1.04 - directPeak));
    float3 specContrib = WutheringV2BoundedSpecular(geoN, halfVec, drawData.SpecularAndPower.rgb, drawData.SpecularAndPower.w, litFactor) * lightColor * (0.35 * specHeadroom);
    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(drawData, sIn.WorldPosition, geoN, albedo, true, false);
    float3 finalHdr = SanitizeHdr(directColor + specContrib + multiLight + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45;
    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = geoN;
    sOut.Roughness = 0.82;
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    sOut.AoWeight = 0.0;
    return sOut;
}
