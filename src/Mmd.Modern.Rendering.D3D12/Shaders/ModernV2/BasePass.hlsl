#include "Common.hlsli"
#include "SurfaceContract.hlsli"
#include "MaterialCommon.hlsli"
#include "ShadowSampling.hlsli"
#include "LightingFeedback.hlsli"

// Unified Modern V2 Geometry Base Pass (SM6.0+ Simulated Bindless):
// Single geometry pass outputs all 4 MRTs:
//   SV_Target0: R16G16B16A16_Float Linear HDR Color
//   SV_Target1: R16G16B16A16_Float World Normal (.xyz) + Roughness (.w)
//   SV_Target2: R16G16_Float       Screen-Space Velocity (pixels)
//   SV_Target3: R8G8B8A8_UNorm     Semantic Mask (Role, Flags, ReactiveMask, AoWeight)
//
// Also hosts:
// - Stencil Eye/Eyebrow-over-Hair secondary pass (PSEyeOverHair)
// - Translucent pass (PSTranslucent, DepthWriteMask.Zero)
// - Optional V2 Style Plugin Surface hook (#ifdef MDA_V2_HAS_PLUGIN_SURFACE)

cbuffer DrawCB : register(b2, space0)
{
    DrawConstantsData g_Draw;
};

struct VSIn
{
    float3 Position     : POSITION;
    float3 Normal       : NORMAL;
    float2 Uv           : TEXCOORD0;
    float3 PrevPosition : POSITION1;
#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 SmoothNormal  : NORMAL1;
    float  OutlineWeight : TEXCOORD1;
    float4 VertexColor   : COLOR0;
#endif
};

struct VSOut
{
    float4 Position     : SV_POSITION;
    float3 WorldPos     : TEXCOORD0;
    float3 WorldNormal  : TEXCOORD1;
    float3 SmoothNormal : TEXCOORD2;
    float2 Uv           : TEXCOORD3;
    float4 CurrClip     : TEXCOORD4;
    float4 PrevClip     : TEXCOORD5;
    float2 AdditionalUv : TEXCOORD6;
    float4 VertexColor  : COLOR0;
};

struct BasePassMRT
{
    float4 ColorHdr     : SV_Target0;
    float4 WorldNormal  : SV_Target1;
    float2 Velocity     : SV_Target2;
    float4 SemanticMask : SV_Target3;
};

VSOut VSMainV2(VSIn input, uint vertexId : SV_VertexID)
{
    VSOut o;
    float4 worldPos = mul(float4(input.Position, 1.0), g_Draw.World);
    float4 prevWorldPos = mul(float4(input.PrevPosition, 1.0), g_Draw.PrevWorld);

    o.Position = mul(worldPos, g_ViewProjection);
    o.CurrClip = o.Position;
    o.PrevClip = mul(prevWorldPos, g_PrevViewProjection);
    o.WorldPos = worldPos.xyz;

    float3 worldN = mul(float4(input.Normal, 0.0), g_Draw.NormalWorld).xyz;
    o.WorldNormal = dot(worldN, worldN) > 1e-12 ? normalize(worldN) : float3(0.0, 1.0, 0.0);

#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 smoothN = mul(float4(input.SmoothNormal, 0.0), g_Draw.NormalWorld).xyz;
    o.SmoothNormal = dot(smoothN, smoothN) > 1e-12 ? normalize(smoothN) : o.WorldNormal;
    o.VertexColor = input.VertexColor;
#else
    o.SmoothNormal = o.WorldNormal;
    o.VertexColor = float4(1.0, 1.0, 1.0, 1.0);
#endif
    o.Uv = input.Uv;
    o.AdditionalUv = input.Uv;
    if (g_Draw.LightReceiverMeta.w != MDA_INVALID_RESOURCE)
        o.AdditionalUv = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load2(vertexId * 64u));
    return o;
}

MdaV2SurfaceOutput EvaluateBuiltInModernV2Surface(MdaV2SurfaceInput sIn)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    uint role = sIn.SemanticRole;
    uint semFlags = sIn.SemanticFlags;
    uint matFlags = sIn.MaterialFlags;

    bool isStage = (role == MDA_ROLE_STAGE) || ((semFlags & MDA_SEM_IS_CHARACTER) == 0u);
    bool isCharacter = !isStage;
    bool isFace = (role == MDA_ROLE_FACE);
    bool isEye = (role == MDA_ROLE_EYE) || (role == MDA_ROLE_EYEBROW) || (role == MDA_ROLE_EYELASH);
    bool isHair = (role == MDA_ROLE_HAIR);
    bool isSkinOrFace = isFace || (role == MDA_ROLE_SKIN);

    // Evaluate screen-space derivatives and analytical 2D anime FaceSDF cel lighting in non-divergent flow BEFORE clip/discard and material branches.
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);
    float3 lightDir = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float animeFaceCelLit = MdaV2EvaluateAnimeFaceCel(g_Draw, sIn.WorldPosition, lightDir, 1.15);

    // 1. Sample linear albedo + flip double-sided geometry normal BEFORE sphere-map projection
    float3 geoN = SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && g_Draw.ReactiveAndPolicy.w > 0.5)
        geoN = -geoN;

    float4 albedoSample = MdaV2SampleLinearAlbedo(g_Draw, sIn.Uv, sIn.VertexColor);
    float sphereAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((matFlags & MDA_MAT_SPHERE_MULTIPLY) != 0u)
        albedo = MdaV2ApplySphereMap(g_Draw, albedo, geoN, sphereAlpha);
    float3 nativeAlbedo = albedo;
    float subTexAlpha = 1.0;
    if ((matFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
    {
        albedo = MdaV2ApplySubTexture(g_Draw, albedo, sIn.AdditionalUv, subTexAlpha);
        if ((matFlags & MDA_MAT_SUB_TEXTURE_MULTIPLY) != 0u)
            nativeAlbedo = albedo;
    }
    float alpha = saturate(albedoSample.a * sphereAlpha * subTexAlpha);

    float cutoff = g_Draw.EmissionAndCutoff.w;
    if ((matFlags & MDA_MAT_IS_TRANSLUCENT) == 0u)
    {
        float effectiveCutoff = ((matFlags & MDA_MAT_IS_ALPHA_TEST) != 0u || cutoff > 0.0) ? max(cutoff, 0.004) : 0.004;
        clip(alpha - effectiveCutoff);
    }
    else if (alpha <= 0.001)
    {
        discard;
    }

    float lightStrength = max(g_PrimaryLightDirAndStrength.w, 0.0);
    float3 lightColor = max(g_PrimaryLightColorAndFloor.rgb, 0.0) * lightStrength;
    float3 charLightColor = MdaV2ResolveCharacterPrimaryLight(lightColor, isFace || isEye);

    // 2. Shading normal (Sphere-Normal blend for ordinary PMX faces without FaceSDF)

    bool hasFaceSdf = isFace && ((matFlags & MDA_MAT_HAS_FACE_SDF_TEX) != 0u) && (g_Draw.TexIndices0.w != MDA_INVALID_RESOURCE);
    float3 shadingN = geoN;
    if (isFace && !hasFaceSdf && g_Draw.FaceBasisForward.w > 1e-4)
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, g_Draw.FaceCenterWorld.xyz, g_Draw.FaceBasisForward.w);

    // 3. Four-Layer Mature Anime Shadow Evaluation (M3)
    float shadowVis = 1.0;
    float hairOnFaceVis = 1.0;
    float faceStageVis = 1.0;
    bool receiveSelfShadow = (matFlags & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;
    float2 screenPixel = sIn.ScreenUv * g_ViewportMetrics.xy;

    if (isFace || isEye)
    {
        // Screen-space bangs shadow applies ONLY to Face skin; Eyes/Eyebrows/Eyelashes stay completely free of hair shadow.
        hairOnFaceVis = isFace ? MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, g_Draw.FaceCenterWorld.w) : 1.0;
        // Stage building/roof CSM probe for Face/Eye (100% exempt from 3D PCSM).
        if (receiveSelfShadow)
            faceStageVis = MdaV2SampleFaceStageShadow(g_Draw, sIn.WorldPosition, lightDir, screenPixel, isEye);
        if (hasFaceSdf)
        {
            shadowVis = MdaV2EvaluateFaceSdfLighting(g_Draw, sIn.Uv, lightDir, hairOnFaceVis);
        }
        else
        {
            // Anime face and eye surfaces omit 3D shadow-map self-shadowing (PCSM/CSM) to eliminate nose/eyelid
            // polygon artifacts; face shading derives from 2D stylized head-basis cel + hair-on-face + stage probe.
            shadowVis = 1.0;
        }
    }
    else if (receiveSelfShadow)
    {
        if (isCharacter)
            shadowVis = MdaV2SampleCharacterShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);
        else
            shadowVis = MdaV2SampleStageShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);
    }

    // 4. Primary Cel / Stage Direct Lighting
    float rawNdotL = dot(shadingN, lightDir);
    float litFactor;
    if (hasFaceSdf)
    {
        litFactor = shadowVis * faceStageVis;
    }
    else if (isEye)
    {
        // Keep eyes/brows/lashes luminous across front and side light while responding gently to stage building shade.
        litFactor = smoothstep(0.10, 0.35, saturate(rawNdotL * 0.45 + 0.65)) * faceStageVis;
    }
    else if (isFace)
    {
        // Analytical 2D anime FaceSDF cel lighting (evaluated in non-divergent flow above),
        // smoothly grounded by faceStageVis.
        litFactor = animeFaceCelLit * faceStageVis;
    }
    else if (isStage)
    {
        litFactor = saturate(rawNdotL) * shadowVis;
    }
    else
    {
        // C1 smooth cel ramp prevents polygonal faceting on curved sleeves and clothing folds.
        float celNdotL = smoothstep(-0.04, 0.58, rawNdotL);
        litFactor = celNdotL * shadowVis;
    }

    // 5. Low-Frequency Chromatic Scene Ambient & Controlled PMX Material.Ambient Convergence (M4)
    float3 lowFreqAmbient = MdaV2ComputeLowFrequencyAmbient(shadingN, sIn.ScreenUv, isCharacter);
    float3 ambientBase = MdaV2ResolveAmbientBase(g_Draw, lowFreqAmbient, isStage);

    float3 directColor;
    if (isStage)
    {
        // Stage/Environment: bright sunlit direct light + hemisphere sky fill (~3:1 perceptual sun/shadow contrast,
        // NO anti-shadow additive ambient washout).
        bool isPhysicalStage = (matFlags & MDA_MAT_PHYSICAL_STAGE) != 0u;
        bool usePmxToon = (matFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
        float stageNdotL = saturate(rawNdotL);
        float3 directRamp = (usePmxToon && !isPhysicalStage)
            ? (MdaV2SampleToonRamp(g_Draw, stageNdotL) * smoothstep(0.0, 0.15, stageNdotL))
            : float3(stageNdotL, stageNdotL, stageNdotL);
        float hemi = saturate(shadingN.y * 0.5 + 0.5);
        float3 sunDirect = lightColor * 1.55 * directRamp * shadowVis;
        float3 skyAmbient = ambientBase * lerp(0.65, 1.0, hemi);
        directColor = albedo * (sunDirect + skyAmbient);
    }
    else
    {
        // Two-Zone Anime Cel Compositor (NO anti-shadow additive ambient fill!):
        // Lit zone keeps vivid anime palette; Shadow zone applies ToonRamp * chromatic ambient tint with
        // subtle ambient diffuse readability floor (scales down cleanly in dark rooms so DarkSceneAmbientFloor holds).
        float3 toonFactor = MdaV2SampleToonRamp(g_Draw, litFactor);
        float envTintWeight = isFace ? 0.22 : 0.65;
        float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
            max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
            g_AmbientTintAndStrength.w * envTintWeight);

        float litMask = saturate(litFactor);
        float3 litLight = max(charLightColor * 1.05, ambientBase);
        float3 shadowBase = max(charLightColor * 0.92, ambientBase);
        float3 shadowLight = toonFactor * shadowEnvTint * shadowBase;
        // Preserve authored warm-pink PMX toon ramps (e.g. toon3.png) on faces instead of graying with cool sky ambient.
        float envReadabilityFloor = (isFace ? 0.05 : 0.18) * saturate(LuminanceRec709(ambientBase));
        shadowLight = lerp(shadowLight, ambientBase, envReadabilityFloor);
        directColor = albedo * lerp(shadowLight, litLight * toonFactor, litMask);

        // Warm peach-skin Hair-on-Face shadow tint on ordinary PMX faces (preserves clean skin warmth under bangs).
        if (isFace && !hasFaceSdf && hairOnFaceVis < 0.999)
        {
            float effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, litFactor));
            directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(charLightColor * 0.95, ambientBase), effectiveHairVis);
        }

        // Warm Terminator Band + Cool/Warm Shadow Hue Shift (M4; strictly 0 hue shift on Face/Eye, driven by smooth shading edge gated by shadowVis)
        bool hasPmxToon = (matFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
        float faceSunGate = smoothstep(0.22, 0.65, faceStageVis);
        float termGate = isStage ? 0.0 : (isFace ? faceSunGate : smoothstep(0.18, 0.65, shadowVis));
        float termStrength = isEye ? 0.0 : (isFace ? (g_LightingFeedback.y * 0.24 * termGate) : (g_LightingFeedback.y * 0.85 * termGate));
        float hueShiftScale = (isFace || isEye) ? 0.0 : (hasPmxToon ? 0.25 : 1.0);
        float hueShift = g_LightingFeedback.z * hueShiftScale;
        directColor = MdaV2ApplyTerminatorAndShadowHue(
            directColor, albedo, litFactor,
            termStrength, hueShift, isSkinOrFace);
    }

    // 6. Specular Highlights (Silky Continuous Kajiya-Kay Hair / Dual-Layer Cel Specular — NEVER realistic environment IBL reflection on characters!)
    float3 specContrib = float3(0.0, 0.0, 0.0);
    if (isHair)
    {
        float3 rawHairSpec = MdaV2EvaluateHairAnisotropicSpecular(
            sIn.WorldPosition, shadingN, lightDir, sIn.ViewDir,
            albedo, g_Draw.SpecularAndPower.rgb, g_LightingFeedback.w, litFactor, 0.24, g_Draw.FaceCenterWorld.xyz,
            worldDx, worldDy, uvDx, uvDy);
        rawHairSpec *= charLightColor;
        specContrib = MdaV2ApplyBoundedHairSpecular(directColor, rawHairSpec, shadowVis);
    }
    else if (!isFace && !isEye)
    {
        float shininess = max(g_Draw.SpecularAndPower.w, 1.0);
        float3 H = SafeNormalize(lightDir + sIn.ViewDir, shadingN);
        float ndoth = saturate(dot(shadingN, H));
        float specRaw = ndoth > 1e-5 ? pow(ndoth, shininess) : 0.0;
        if (isCharacter && role != MDA_ROLE_METAL)
        {
            // Soft satin sheen + gentle cel core avoids jagged binary specular cutouts on curved cloth/skin.
            float satin = smoothstep(0.18, 0.62, specRaw) * 0.16;
            float core = smoothstep(0.42, 0.78, specRaw) * 0.38;
            specRaw = (satin + core) * ((role == MDA_ROLE_SKIN) ? 0.25 : 1.0);
        }
        float directPeak = max(directColor.r, max(directColor.g, directColor.b));
        float3 activeSpecLight = isStage ? lightColor : charLightColor;
        specContrib = g_Draw.SpecularAndPower.rgb * activeSpecLight * (specRaw * litFactor);
        specContrib += MdaV2EvaluateStylizedSphereAddSpecular(g_Draw, shadingN, sIn.ViewDir, H, activeSpecLight, litFactor, directPeak);
    }

    // 7. Additional Scene Native Lights with Toon Multi-Light Banding & Clamp (M4, never corrupting FaceSDF!)
    float3 multiLightContrib = MdaV2EvaluateAdditionalNativeLights(
        g_Draw, sIn.WorldPosition, shadingN, nativeAlbedo, isFace || isEye || hasFaceSdf, isStage);

    // 8. Emission (linear HDR, drives HDR Bloom naturally!)
    float3 emission = max(g_Draw.EmissionAndCutoff.rgb, 0.0);

    float3 finalHdr = max(directColor + specContrib + multiLightContrib + emission, 0.0);

    // Explicit Reactive Mask for TAA / FSR / XeSS / DLSS:
    // Flag sharp toon terminators, eyes, and translucent surfaces so temporal filters never ghost them.
    float terminatorReactivity = (isCharacter && !isStage) ? saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45 : 0.0;
    float reactive = saturate(max(g_Draw.ReactiveAndPolicy.x, terminatorReactivity));
    if (isEye) reactive = max(reactive, 0.65);

    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = (role == MDA_ROLE_METAL) ? 0.25 : 0.75;
    sOut.ReactiveMask = reactive;
    sOut.AoWeight = g_Draw.ReactiveAndPolicy.y;
    return sOut;
}

#ifdef MDA_V2_HAS_PLUGIN_SURFACE
#include "PluginV2Surface.hlsli"
#endif

BasePassMRT PSMainV2(VSOut input, bool isFrontFace : SV_IsFrontFace)
{
    MdaV2SurfaceInput sIn;
    sIn.WorldPosition = input.WorldPos;
    sIn.WorldNormal = SafeNormalize(input.WorldNormal, float3(0.0, 1.0, 0.0));
    sIn.SmoothNormal = SafeNormalize(input.SmoothNormal, sIn.WorldNormal);
    sIn.ViewDir = ComputeViewDirection(input.WorldPos);
    sIn.Uv = input.Uv;
    sIn.AdditionalUv = input.AdditionalUv;
    sIn.ScreenUv = input.Position.xy * g_ViewportMetrics.zw;
    sIn.VertexColor = input.VertexColor;
    sIn.ClipW = input.CurrClip.w;
    sIn.IsFrontFace = isFrontFace;
    sIn.SemanticRole = g_Draw.MaterialMeta.x;
    sIn.SemanticFlags = g_Draw.MaterialMeta.y;
    sIn.MaterialFlags = g_Draw.MaterialMeta.z;

#ifdef MDA_V2_HAS_PLUGIN_SURFACE
    MdaV2SurfaceOutput sOut = MdaV2EvaluateSurface(sIn, g_Draw);
#else
    MdaV2SurfaceOutput sOut = EvaluateBuiltInModernV2Surface(sIn);
#endif

    BasePassMRT o;
    o.ColorHdr = float4(SanitizeHdr(sOut.ColorLinear), saturate(sOut.Alpha));
    o.WorldNormal = float4(SafeNormalize(sOut.ShadingNormal, sIn.WorldNormal), saturate(sOut.Roughness));
    o.Velocity = ComputeVelocityPixels(input.CurrClip, input.PrevClip);
    o.SemanticMask = EncodeSemanticMask(sOut.SemanticRole, sOut.SemanticFlags, sOut.ReactiveMask, sOut.AoWeight);
    return o;
}

// M4 Stencil Eye / Eyebrow-over-Hair secondary pass:
// Executed with DepthFunc = Greater + StencilFunc = Equal(HairMaskBit) + AlphaBlend.
// Only affects Eye/Eyebrow/Eyelash pixels occluded behind Hair bangs!
BasePassMRT PSEyeOverHair(VSOut input, bool isFrontFace : SV_IsFrontFace)
{
    BasePassMRT o = PSMainV2(input, isFrontFace);
    float opacity = saturate(g_LightingFeedback2.w);
    o.ColorHdr.a = saturate(o.ColorHdr.a * opacity);
    clip(o.ColorHdr.a - 0.01);
    if (g_FrameFeatureFlags.z != 0u && g_AuxResourceIndices.x != MDA_INVALID_RESOURCE)
    {
        float2 screenUv = input.Position.xy * g_ViewportMetrics.zw;
        float hairDeviceDepth = SampleBindlessDepthLevel(g_AuxResourceIndices.x, MDA_SAMPLER_POINT_CLAMP, screenUv, 0.0);
        if (hairDeviceDepth >= 0.99999 || input.Position.z <= hairDeviceDepth)
            clip(-1.0);
        float eyeViewZ = LinearizeDepthFromWorldPos(input.WorldPos);
        float hairViewZ = LinearizeDepthFromWorldPos(ReconstructWorldPosition(screenUv, hairDeviceDepth));
        if (abs(eyeViewZ - hairViewZ) > 2.5)
            clip(-1.0);
    }
    // Shield Eye/Eyebrow from SSAO and ContactShadow, and flag high reactivity over hair.
    o.SemanticMask = EncodeSemanticMask(
        g_Draw.MaterialMeta.x,
        (g_Draw.MaterialMeta.y & ~MDA_SEM_ALLOW_CONTACT_SHAD) | MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_FACE_OR_EYE,
        max(o.SemanticMask.b, 0.75),
        0.0);
    return o;
}
