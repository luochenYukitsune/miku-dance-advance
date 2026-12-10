#include "EndfieldV2Common.hlsli"

// Arknights: Endfield V2 Composable Surface
// Supports all 15 feature combinations via DXC #define flags:
//   ENDFIELD_HAIR, ENDFIELD_RIM, ENDFIELD_MATCAP, ENDFIELD_PALETTE, ENDFIELD_BASE_IMAGE
// Eliminates MikkTangentCorners PS barycentric interpolation (uses cotangent-frame TBN),
// RawRadialSeeds stream (uses clean procedural strand tangent/binormal),
// and BaseImageShadowLut structured buffer (uses exact analytical EndfieldV2ShadowLut).
//
// Fixed 400-byte plugin constant buffer layout (25 float4s):
//   [0]   SlotMap0: hairGreen, matcapNormal, matcapP, matcapColor
//   [16]  SlotMap1: paletteEmission, paletteReceivedLight, baseImageColor, baseImageDetail
//   [32]  SlotMap2: baseImageShadow, transitionWidth, threshold, 0
//   [48]  EndfieldPaletteBrightness: paletteColorLinear.rgb, brightness
//   [64]  RimBaseRange: baseColorLinear.rgb, rangeStrength
//   [80]  RimColorRadial: rimColorLinear.rgb, radialStrength
//   [96]  RimParameters: edgeSize, edgeStrength, directionRadians, 0
//   [112] MatcapBaseBaseline: baseColorLinear.rgb, baselineStrength
//   [128] MatcapHighlightNormal: highlightColorLinear.rgb, normalStrength
//   [144] MatcapRotationGate: rotationRadians, highlightCoeff, shadowHardness, coupleEndfieldPalette
//   [160] MatcapLightControl: lightCtrl.xyz, 0
//   [176] MatcapReserved: hasHighlightRange, overallBrightness, highlightBrightness, dirShadowNormalStrength
//   [192] MatcapRangeDirectionWidth: dirShadowWorldDir.xyz, dirShadowWidth
//   [208] MatcapColorOptions: matcapIsBgr, uvChannel, 0, 0
//   [224] PaletteEmission: emissionStrength, uniformEmissionBlue, density, emissionMode
//   [240] PaletteLight: receivedLightLinearRgb.rgb, lightInfluence
//   [256] PaletteModes: receivedMode, primaryRadiance.rgb
//   [272] BaseImageBaseContrast: baseImageLinearRgb.rgb, contrast
//   [288] BaseImageModelShadow: modelColorLinear.rgb, shadowFactor
//   [304] BaseImageShadowTint: shadowColorLinear.rgb, warmTint
//   [320] BaseImageMultiplierSaturation: colorMultiplier.rgb, saturation
//   [336] BaseImageOptions: detailBlue, shadowStrength, baseInputMode, detailInputMode
//   [352] BaseImageModes: shadowInputMode, baseIsBgr, 0, 0
//   [368] BaseImageSourceDirectionWidth: dirShadowWorldDir.xyz, dirShadowWidth
//   [384] BaseImageSourceOptions: hasFacingBase, facingBaseBlend, hasDirShadow, dirShadowNormalStrength

#ifdef ENDFIELD_HAIR
float EndfieldV2RadialScalar(MdaV2SurfaceInput sIn, DrawConstantsData drawData, float hairSlot, float brightness, float3 camBackward, bool isOrtho)
{
    float3 n = EndfieldV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(n, sIn.ViewDir) < 0.0)
        n = -n;
    // Smooth crown-meridian strand tangent + C1 smoothstep highlight avoids hard polygonal cutoffs
    float3 upAxis = abs(n.y) < 0.95 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 sideT = EndfieldV2SafeNormalize(cross(upAxis, n), float3(1.0, 0.0, 0.0));
    float3 binormal = EndfieldV2SafeNormalize(cross(n, sideT), float3(0.0, 1.0, 0.0));

    float3 incoming = isOrtho ? camBackward : sIn.ViewDir;
    float3 u = EndfieldV2SafeNormalize(incoming + float3(0.0, 0.0, 0.5001), incoming);
    float q = smoothstep(0.0, 0.14, max(0.14 - abs(dot(u, binormal)), 0.0));
    float green = EndfieldV2SampleRoutedTex(drawData, hairSlot, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(0.0, 1.0, 0.0, 1.0)).g;
    float softQ = (0.78 * q) / (q + 0.25);
    return softQ * green * max(brightness + 1.5001, 0.0);
}
#endif

#ifdef ENDFIELD_RIM
float EndfieldV2RimMask(float3 geoN, float3 viewDir, bool front, float4 rimParams, float3 camRight, float3 camUp, float3 camForward)
{
    float3 n = geoN * (front ? 1.0 : -1.0);
    float3 nc = float3(dot(n, camRight), dot(n, camUp), -dot(n, camForward));
    float sine, cosine;
    sincos(rimParams.z, sine, cosine);
    float3 mapped = float3(
        cosine * 0.5 * nc.x - sine * 0.5 * nc.y - 0.5,
        sine * 0.5 * nc.x + cosine * 0.5 * nc.y - 0.5,
        nc.z);
    float radial = max(0.999999 - length(mapped), 0.0);
    float gradient = saturate(saturate(radial * radial) * 5.0);
    float fresnel = EndfieldV2ExactFresnel(saturate(abs(dot(viewDir, n))), front);
    float u = saturate((gradient + (rimParams.x - 1.0)) * fresnel * 10.0 - 1.0);
    return u * u * (3.0 - 2.0 * u) * rimParams.y;
}
#endif

#ifdef ENDFIELD_MATCAP
float3 EndfieldV2SharedNormal(float3 geometric, float3 perturbed, float strength)
{
    return EndfieldV2SafeNormalize(geometric + (perturbed - geometric) * max(strength, 0.0), geometric);
}

float EndfieldV2DirectionalQ(float3 normal, float4 directionWidth)
{
    float u = dot(normal, directionWidth.xyz) * 0.5 + 0.5;
    float a = directionWidth.w - 0.5;
    float maximum = 1.0 - a;
    float minimum = maximum * directionWidth.w;
    float q = abs(maximum - minimum) <= 1e-5 ? 0.0 : ((u - minimum) / (maximum - minimum)) * 1.5;
    return clamp(q, 0.0, 1.5);
}

float EndfieldV2RangeStrength(float4 matcapBase, float4 matcapReserved, float k, float q)
{
    if (matcapReserved.x <= 0.5)
        return matcapBase.w;
    return matcapReserved.y + (matcapReserved.z * k) * saturate(q * k);
}
#endif

#ifdef ENDFIELD_BASE_IMAGE
float3 EndfieldV2BaseImageShadow(float4 modelShadow, float4 shadowTint, float q)
{
    float k = saturate(shadowTint.w);
    float3 gray = EndfieldV2ShadowLut(0u, q);
    float3 warm = EndfieldV2ShadowLut(1u, q);
    float3 a = lerp(gray, warm, k);
    float3 b = EndfieldV2Overlay(a, shadowTint.rgb, 1.0);
    float3 c = lerp(modelShadow.rgb, float3(1.0, 1.0, 1.0), saturate(q));
    float3 d = lerp(c, c * EndfieldV2ShadowLut(2u, q), k);
    float luminance = LuminanceRec709(shadowTint.rgb);
    return luminance < 0.999 ? b : d;
}
#endif

float2 EndfieldV2SelectMatcapUv(MdaV2SurfaceInput sIn, uint uvChannel)
{
    if (uvChannel == 1u) return sIn.Uv1.xy;
    if (uvChannel == 2u) return sIn.Uv2.xy;
    if (uvChannel == 3u) return sIn.Uv3.xy;
    if (uvChannel == 4u) return sIn.Uv4.xy;
    return sIn.Uv;
}

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    uint role = sIn.SemanticRole;
    uint semFlags = sIn.SemanticFlags;
    uint matFlags = sIn.MaterialFlags;

    bool isStage = (role == MDA_ROLE_STAGE) || ((semFlags & MDA_SEM_IS_CHARACTER) == 0u);
    bool isFace = (role == MDA_ROLE_FACE);
    bool isEye = (role == MDA_ROLE_EYE) || (role == MDA_ROLE_EYEBROW) || (role == MDA_ROLE_EYELASH);

#ifdef ENDFIELD_MATCAP
    float4 matcapColorOpts = MdaV2LoadPluginFloat4(drawData, 208u);
    uint matcapUvChan = (uint)round(clamp(matcapColorOpts.y, 0.0, 4.0));
    float2 matcapUv = EndfieldV2SelectMatcapUv(sIn, matcapUvChan);
#else
    float2 matcapUv = sIn.Uv;
#endif
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(matcapUv);
    float2 uvDy = ddy(matcapUv);
    float3 lightDir = EndfieldV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float animeFaceCelLit = EndfieldV2EvaluateFaceDimensionalLit(drawData, sIn.WorldPosition, lightDir);

    float4 slotMap0 = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 slotMap1 = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 slotMap2 = MdaV2LoadPluginFloat4(drawData, 32u);

    float transitionWidth = max(slotMap2.y, 0.05);
    float threshold = slotMap2.z > 0.0 ? slotMap2.z : 0.5;

    float3 rawGeoN = EndfieldV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    float3 geoN = rawGeoN;
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float sphereAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((matFlags & MDA_MAT_SPHERE_MULTIPLY) != 0u)
        albedo = MdaV2ApplySphereMap(drawData, albedo, geoN, sphereAlpha);
    float subTexAlpha = 1.0;
    if ((matFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
    float alpha = saturate(albedoSample.a * sphereAlpha * subTexAlpha);

    float3 shadingN = geoN;
    float3 fullPerturbed = geoN;

#ifdef ENDFIELD_MATCAP
    float4 matcapHighlightNormal = MdaV2LoadPluginFloat4(drawData, 128u);
    float2 normalRg = EndfieldV2SampleRoutedTex(drawData, slotMap0.y, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(0.5, 0.5, 1.0, 1.0)).rg;
    shadingN = EndfieldV2PerturbNormal(geoN, normalRg, matcapHighlightNormal.w, worldDx, worldDy, uvDx, uvDy, fullPerturbed);
#else
    if (isFace && drawData.FaceBasisForward.w > 1e-4)
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, drawData.FaceCenterWorld.xyz, drawData.FaceBasisForward.w);
#endif

    float3 lightColor = max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0);
    if (!isStage)
        lightColor = MdaV2ResolveCharacterPrimaryLight(lightColor, isFace || isEye);

    float hairVisDummy = 1.0;
    float shadowVis = EndfieldV2EvalPrimaryShadow(
        sIn, drawData, geoN, shadingN, lightDir, isFace, isEye, isStage, worldDx, worldDy, hairVisDummy);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, matFlags, dot(geoN, lightDir), shadowVis);
    float rawNdotL = dot(shadingN, lightDir);
    float litFactor = isEye
        ? smoothstep(0.10, 0.35, saturate(rawNdotL * 0.45 + 0.65)) * shadowVis
        : (isFace
            ? animeFaceCelLit * shadowVis
            : EndfieldV2LightResponse(rawNdotL, shadowVis, threshold, transitionWidth, 1.0, 1.0));

    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, shadingN, sIn.ScreenUv, !isStage, isStage, matFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;

    float3 baseColor;
    float3 liveBudgetFull = float3(64.0, 64.0, 64.0);
    float3 nativePaletteBudget = float3(-1.0, -1.0, -1.0);
    if (isStage)
    {
        bool isPhysicalStage = (matFlags & MDA_MAT_PHYSICAL_STAGE) != 0u;
        bool usePmxToon = (matFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
        float stageNdotL = saturate(dot(shadingN, lightDir));
        float3 directRamp = (usePmxToon && !isPhysicalStage)
            ? (MdaV2SampleToonRamp(drawData, stageNdotL) * smoothstep(0.0, 0.15, stageNdotL))
            : float3(stageNdotL, stageNdotL, stageNdotL);
        float hemi = saturate(shadingN.y * 0.5 + 0.5);
        float3 giDirect = MdaV2ComputeStageRayGiBounce(gi, albedo, directRamp);
        baseColor = albedo * (lightColor * 1.55 * directRamp * shadowVis + ambientBase * lerp(0.65, 1.0, hemi)) + giDirect;
    }
    else
    {
        float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
        float envTintWeight = isFace ? 0.22 : 0.60;
        float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
            max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
            g_AmbientTintAndStrength.w * envTintWeight);
        float3 litLight = max(lightColor * 1.05, ambientBase);
        baseColor = albedo * EndfieldV2ComposeTwoZoneCel(lightColor, toonShadow * shadowEnvTint, ambientBase, litFactor);
        baseColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, baseColor, litLight, toonShadow);
        float effectiveHairVis = lerp(1.0, hairVisDummy, smoothstep(0.18, 0.50, litFactor));
        if (isFace && effectiveHairVis < 0.999)
        {
            baseColor = MdaV2ApplyWarmHairShadowTint(baseColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
        }
        float termStrength = isEye ? 0.0 : (isFace ? g_LightingFeedback.y * 0.30 * smoothstep(0.22, 0.65, shadowVis) : g_LightingFeedback.y * 0.50 * smoothstep(0.18, 0.65, shadowVis));
        float hueShift = (isEye || isFace) ? 0.0 : g_LightingFeedback.z;
        baseColor = MdaV2ApplyTerminatorAndShadowHue(
            baseColor, albedo, litFactor, termStrength, hueShift, isFace || role == MDA_ROLE_SKIN);
        liveBudgetFull = max(albedo * litLight - baseColor, 0.0);
        nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
            drawData, matFlags, albedo, litLight, baseColor, toonShadow);
    }

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, albedo, isFace || isEye, isStage, nativePaletteBudget);
    float3 color = baseColor + multiLight;
    float3 lightScaleRef = max(lightColor, ambientBase);

    float3 camRight, camUp, camForward, camBackward;
    bool isOrtho;
    EndfieldV2CameraBasis(camRight, camUp, camForward, camBackward, isOrtho);
    float3 viewDir = isOrtho ? camBackward : sIn.ViewDir;

    float hairScalar = 0.0;
    float3 addedHairHdr = float3(0.0, 0.0, 0.0);
#ifdef ENDFIELD_HAIR
    float4 hairPalette = MdaV2LoadPluginFloat4(drawData, 48u);
    hairScalar = EndfieldV2RadialScalar(sIn, drawData, slotMap0.x, hairPalette.w, camBackward, isOrtho);
    float3 rawHairAdd = max(hairPalette.rgb, 0.0) * hairScalar * lightScaleRef;
    addedHairHdr = MdaV2ApplyBoundedHairSpecular(color, rawHairAdd, shadowVis);
    color += addedHairHdr;
#endif

    float rimMask = 0.0;
    float3 rimTint = float3(0.0, 0.0, 0.0);
    float3 addedRimHdr = float3(0.0, 0.0, 0.0);
#ifdef ENDFIELD_RIM
    float4 rimBaseRange = MdaV2LoadPluginFloat4(drawData, 64u);
    float4 rimColorRadial = MdaV2LoadPluginFloat4(drawData, 80u);
    float4 rimParams = MdaV2LoadPluginFloat4(drawData, 96u);
    rimTint = max(rimColorRadial.rgb, 0.0);
    rimMask = EndfieldV2RimMask(rawGeoN, viewDir, sIn.IsFrontFace, rimParams, camRight, camUp, camForward);
    if (abs(rimMask) > 1e-5)
    {
        float3 overlay = EndfieldV2Overlay(saturate(rimBaseRange.rgb), saturate(rimTint), saturate(rimMask));
        float baselineStrength = rimBaseRange.w + rimColorRadial.w;
        float3 rimDelta = overlay * (baselineStrength + rimMask) - rimBaseRange.rgb * baselineStrength;
        addedRimHdr = rimDelta * lightScaleRef;
        color += addedRimHdr;
    }
#endif

#ifdef ENDFIELD_MATCAP
    float4 matcapBase = MdaV2LoadPluginFloat4(drawData, 112u);
    float4 matcapRotGate = MdaV2LoadPluginFloat4(drawData, 144u);
    float4 matcapLightCtrl = MdaV2LoadPluginFloat4(drawData, 160u);
    float4 matcapReserved = MdaV2LoadPluginFloat4(drawData, 176u);
    float4 matcapRangeDir = MdaV2LoadPluginFloat4(drawData, 192u);

    float3 nc = float3(dot(shadingN, camRight), dot(shadingN, camUp), -dot(shadingN, camForward));
    float sn, cs;
    sincos(matcapRotGate.x, sn, cs);
    float2 colorUv = float2(0.5 + 0.5 * (cs * nc.x + sn * nc.z), 0.5 - 0.5 * nc.y);
    float4 sampledCap = EndfieldV2SampleRoutedTex(drawData, slotMap0.w, MDA_SAMPLER_LINEAR_WRAP, colorUv, float4(0.5, 0.5, 0.5, 1.0));
    float3 capRgb = matcapColorOpts.x > 0.5 ? sampledCap.bgr : sampledCap.rgb;
    float3 imageColor = capRgb * sampledCap.a;

    float aHard = matcapRotGate.z;
    float fromMin = aHard * matcapRotGate.z;
    float fromMax = aHard;
    float dirVal = 0.5 * dot(shadingN, matcapLightCtrl.xyz) + 0.5;
    float sGate = abs(fromMax - fromMin) <= 1e-5 ? 0.0 : 1.5 * saturate((dirVal - fromMin) / (fromMax - fromMin));
    float4 pSample = EndfieldV2SampleRoutedTex(drawData, slotMap0.z, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(0.5, 0.5, 0.0, 0.0));
    float kMat = saturate(matcapRotGate.y + saturate(pSample.r + pSample.a));
    float rangeQ = matcapReserved.x > 0.5
        ? EndfieldV2DirectionalQ(EndfieldV2SharedNormal(geoN, fullPerturbed, matcapReserved.w), matcapRangeDir)
        : 0.0;
    float gate = saturate(sGate * kMat);
    float3 screenCol = 1.0 - (1.0 - saturate(imageColor)) * (1.0 - saturate(matcapHighlightNormal.rgb));

    float3 effectiveInitial = matcapBase.rgb;
#ifdef ENDFIELD_BASE_IMAGE
    {
        float4 biBaseContrast = MdaV2LoadPluginFloat4(drawData, 272u);
        float4 biModelShadow = MdaV2LoadPluginFloat4(drawData, 288u);
        float4 biShadowTint = MdaV2LoadPluginFloat4(drawData, 304u);
        float4 biMulSat = MdaV2LoadPluginFloat4(drawData, 320u);
        float4 biOpts = MdaV2LoadPluginFloat4(drawData, 336u);
        float4 biModes = MdaV2LoadPluginFloat4(drawData, 352u);
        float4 biDirWidth = MdaV2LoadPluginFloat4(drawData, 368u);
        float4 biSrcOpts = MdaV2LoadPluginFloat4(drawData, 384u);

        float3 texColor = biBaseContrast.rgb;
        if (biOpts.z > 0.5)
        {
            float4 rawBi = EndfieldV2SampleRoutedTex(drawData, slotMap1.z, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(albedo, 1.0));
            texColor = biModes.y > 0.5 ? rawBi.bgr : rawBi.rgb;
        }
        float3 x = texColor;
        if (biSrcOpts.x > 0.5)
        {
            float3 srcN = EndfieldV2SharedNormal(geoN, fullPerturbed, 1.0);
            float facing = saturate(abs(dot(srcN, viewDir)));
            float blend = clamp(biSrcOpts.y, 0.0, 0.99999);
            if (abs(blend - 0.5) > 1e-5)
            {
                float exponent = blend < 0.5 ? 2.0 * blend : 0.5 / (1.0 - blend);
                facing = exponent <= 1e-5 ? 1.0 : pow(max(facing, 1e-5), exponent);
            }
            float fBase = 1.0 - facing;
            x = lerp(x, x * x, fBase);
        }
        if (!sIn.IsFrontFace)
            x = x * x;
        x = lerp(x, x * x, saturate(biBaseContrast.w));
        x = EndfieldV2AdjustHsv(x, biMulSat.w, 1.0) * biMulSat.rgb;
        float detail = biOpts.w > 0.5
            ? EndfieldV2SampleRoutedTex(drawData, slotMap1.w, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(1.0, 1.0, 1.0, 1.0)).b
            : biOpts.x;
        x = 0.5 * x + 0.5 * x * detail;
        float h = saturate(biOpts.y);
        if (h > 1e-5)
        {
            float qBi = biModes.x > 0.5
                ? EndfieldV2SampleRoutedTex(drawData, slotMap2.x, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(1.0, 1.0, 1.0, 1.0)).r
                : biModelShadow.w;
            if (biSrcOpts.z > 0.5)
            {
                qBi = EndfieldV2DirectionalQ(EndfieldV2SharedNormal(geoN, fullPerturbed, biSrcOpts.w), biDirWidth);
            }
            float3 biShadow = EndfieldV2BaseImageShadow(biModelShadow, biShadowTint, qBi);
            x = lerp(x, x * biShadow, h);
        }
        effectiveInitial = x;
    }
#endif

    float3 changed = effectiveInitial * ((1.0 - gate) + gate * screenCol);
    float rangeStrength = EndfieldV2RangeStrength(matcapBase, matcapReserved, kMat, rangeQ);

#ifdef ENDFIELD_PALETTE
    {
        float4 palEmission = MdaV2LoadPluginFloat4(drawData, 224u);
        float4 palLight = MdaV2LoadPluginFloat4(drawData, 240u);
        float4 palModes = MdaV2LoadPluginFloat4(drawData, 256u);

        float3 partial = changed;
        if (abs(palEmission.x) > 1e-5)
        {
            float blue = palEmission.w > 0.5
                ? EndfieldV2SampleRoutedTex(drawData, slotMap1.x, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(0.0, 0.0, palEmission.y, 1.0)).b
                : palEmission.y;
            partial += (effectiveInitial * (2.0 * blue)) * palEmission.x;
        }
        float influence = saturate(palLight.w);
        if (influence > 1e-5 && palModes.x <= 1.5)
        {
            float3 received = palModes.x > 0.5
                ? EndfieldV2SampleRoutedTex(drawData, slotMap1.y, MDA_SAMPLER_LINEAR_WRAP, matcapUv, float4(palLight.rgb, 1.0)).rgb
                : palLight.rgb;
            partial += influence * received;
        }
#ifdef ENDFIELD_RIM
        float3 litRim = rimMask > 1e-5
            ? EndfieldV2Overlay(saturate(partial), saturate(rimTint), saturate(rimMask))
            : partial;
#else
        float3 litRim = partial;
#endif
        float waveScale = 100.0 * palEmission.z;
        float waveFwidth = length(float2(uvDx.x, uvDy.x));
        float cyclesPerPx = waveFwidth * (waveScale * 0.999999 * 20.0 / (2.0 * MDA_PI));
        float waveAa = 1.0 - smoothstep(0.25, 0.75, cyclesPerPx);
        float rawWave = 0.5 + 0.5 * sin(20.0 * ((matcapUv.x * waveScale + 1e-6) * 0.999999) - 1.57079633);
        float wave = lerp(0.5, rawWave, waveAa);
        float3 paletteOut = lerp(litRim, EndfieldV2AdjustHsv(litRim, 1.0, 0.8), saturate(wave)) * (rangeStrength + rimMask + hairScalar);
        float3 composeDelta = (paletteOut - effectiveInitial * matcapBase.w) * lightScaleRef - addedHairHdr - addedRimHdr;
        if (palModes.x > 1.5 && influence > 1e-5)
        {
            float3 liveIncident = max(palModes.yzw, 0.0) * saturate(dot(fullPerturbed, lightDir)) * shadowVis;
            float3 directBudgetUsed = float3(0.0, 0.0, 0.0);
            uint nativeCount = g_AuxResourceIndices.w;
            uint nativeBuf = g_AuxResourceIndices.z;
            float stageResponse = max(drawData.ReactiveAndPolicy.z, 0.0);
            if (nativeCount > 0u && nativeBuf != MDA_INVALID_RESOURCE
                && (drawData.LightReceiverMeta.x != 0u || (!isStage && drawData.LightReceiverMeta.y != 0u && stageResponse > 1e-4)))
            {
                uint clampedLights = min(nativeCount, 128u);
                for (uint li = 0u; li < clampedLights; li++)
                {
                    NativeLightGpu nl = LoadNativeLight(nativeBuf, li);
                    uint nlKind = (uint)round(nl.PositionAndKind.w);
                    float nlIntensity = nl.ColorAndIntensity.w;
                    if (isnan(nlIntensity) || isinf(nlIntensity) || nlIntensity <= 1e-5)
                        continue;

                    uint nlBit = 1u << min((uint)round(max(nl.ConeAndFlags.z, 0.0)), 31u);
                    bool explicitMatch = (drawData.LightReceiverMeta.x & nlBit) != 0u;
                    bool autoCharMatch = !isStage && ((drawData.LightReceiverMeta.y & nlBit) != 0u);
                    if (!explicitMatch && !autoCharMatch)
                        continue;

                    float3 nlDir = EndfieldV2SafeNormalize(nl.DirectionAndRange.xyz, float3(0.0, -1.0, 0.0));
                    float3 nlVec;
                    float nlAtten = 1.0;
                    if (nlKind == 0u)
                    {
                        nlVec = -nlDir;
                    }
                    else
                    {
                        float3 toLight = nl.PositionAndKind.xyz - sIn.WorldPosition;
                        float distSq = dot(toLight, toLight);
                        nlVec = distSq > 1e-8 ? (toLight * rsqrt(distSq)) : -nlDir;
                        float nlRange = max(nl.DirectionAndRange.w, 0.01);
                        float t = saturate(1.0 - distSq / max(nlRange * nlRange, 1e-6));
                        nlAtten = t * t;
                        if (nlKind == 2u)
                        {
                            float outerCos = nl.ConeAndFlags.y;
                            float angular = saturate((dot(-nlVec, nlDir) - outerCos) / max(nl.ConeAndFlags.x - outerCos, 1e-5));
                            nlAtten *= angular * angular;
                        }
                        else if (nlKind == 3u)
                        {
                            nlAtten *= saturate(dot(-nlVec, nlDir));
                        }
                    }

                    if (nlAtten <= 1e-5)
                        continue;

                    float nlVis = MdaV2EvaluateNativeLightShadow(nl, nlKind, sIn.WorldPosition, rawGeoN, true);
                    float3 nlColor = max(nl.ColorAndIntensity.rgb, 0.0);
                    float nlWeight = explicitMatch ? 1.0 : stageResponse;
                    float3 nlContrib = nlColor * (nlIntensity * nlAtten * saturate(dot(fullPerturbed, nlVec)) * nlWeight * nlVis);
                    if (all(isfinite(nlContrib)))
                        liveIncident += nlContrib;
                    if (!isStage)
                    {
                        float nlResp = EndfieldV2LightResponse(dot(shadingN, nlVec), 1.0, threshold, transitionWidth, 1.0, 1.0);
                        float3 nlUsed = albedo * nlColor * (nlIntensity * nlAtten * nlResp * nlWeight * nlVis);
                        if (all(isfinite(nlUsed)))
                            directBudgetUsed += nlUsed;
                    }
                }
            }

            float3 livePartial = partial + influence * max(partial, 0.0) * liveIncident;
#ifdef ENDFIELD_RIM
            float3 liveRim = rimMask > 1e-5
                ? EndfieldV2Overlay(max(livePartial, 0.0), saturate(rimTint), saturate(rimMask))
                : livePartial;
#else
            float3 liveRim = livePartial;
#endif
            float3 candidate = lerp(liveRim, EndfieldV2AdjustHsv(liveRim, 1.0, 0.8), saturate(wave)) * (rangeStrength + rimMask + hairScalar);
            float3 liveAddition = candidate - paletteOut;
            float liveScale = 1.0;
            if (!isStage)
            {
                float3 availableBudget = max(liveBudgetFull - directBudgetUsed, 0.0);
                float3 posAdd = max(liveAddition, 0.0);
                if (any(posAdd > availableBudget))
                {
                    if (posAdd.x > 0.0) liveScale = min(liveScale, availableBudget.x / posAdd.x);
                    if (posAdd.y > 0.0) liveScale = min(liveScale, availableBudget.y / posAdd.y);
                    if (posAdd.z > 0.0) liveScale = min(liveScale, availableBudget.z / posAdd.z);
                    liveScale = saturate(liveScale);
                }
            }
            composeDelta += liveAddition * liveScale;
        }
        color = max(color + composeDelta, 0.0);
    }
#else
    {
        float3 composeDelta;
        if (matcapRotGate.w <= 0.5)
        {
            composeDelta = matcapReserved.x <= 0.5
                ? (changed - effectiveInitial) * matcapBase.w
                : changed * rangeStrength - effectiveInitial * matcapBase.w;
        }
        else
        {
            float strength = matcapBase.w + rimMask + hairScalar;
#ifdef ENDFIELD_RIM
            composeDelta = (EndfieldV2Overlay(saturate(changed), saturate(rimTint), saturate(rimMask))
                - EndfieldV2Overlay(saturate(effectiveInitial), saturate(rimTint), saturate(rimMask))) * strength;
            if (matcapReserved.x > 0.5)
                composeDelta += EndfieldV2Overlay(saturate(changed), saturate(rimTint), saturate(rimMask)) * (rangeStrength - matcapBase.w);
#else
            composeDelta = (changed - effectiveInitial) * strength;
            if (matcapReserved.x > 0.5)
                composeDelta += changed * (rangeStrength - matcapBase.w);
#endif
        }
        color += composeDelta * lightScaleRef;
    }
#endif
#endif

    float3 finalHdr = SanitizeHdr(color + max(drawData.EmissionAndCutoff.rgb, 0.0));
    float terminatorReact = !isStage ? saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.42 : 0.0;
    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = (role == MDA_ROLE_METAL) ? 0.25 : 0.68;
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
