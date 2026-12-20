// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Explicit behavioral flags controlling Modern V2 frame context preparation.</summary>
internal readonly record struct ModernV2FramePrepareOptions(
    bool BeginBindlessFrame = false,
    bool UseVelocityHistory = true,
    bool ResetVelocityHistory = false,
    bool RecordPendingVelocity = false,
    bool ExcludePhysicalStage = false,
    bool RequireFaceReceiverForHairDepth = false,
    bool EnableShadows = true);

/// <summary>Camera view/projection matrices derived from a <see cref="SceneCamera"/>.</summary>
internal readonly record struct ModernV2CameraMatrices(
    Matrix4x4 ViewProj,
    Matrix4x4 InvViewProj,
    Matrix4x4 View,
    Matrix4x4 Proj);

/// <summary>Immutable per-frame derived inputs, active feature flags, and base constant buffer.</summary>
internal readonly record struct ModernV2PreparedFrameContext(
    ModernV2Options Options,
    SceneSnapshot Scene,
    SceneCamera Camera,
    ModernV2PreparedScene Prepared,
    int RenderWidth,
    int RenderHeight,
    int MsaaSamples,
    bool EmptyScene,
    bool StraightAlpha,
    Vector4 BgSrgb,
    Color4 BgClearColor,
    Matrix4x4 PrevWorld,
    ulong TopologyHash,
    ID3D12Resource? PrevVertexBuffer,
    bool PcsmActive,
    int CsmCascadeCount,
    bool EyeOverHairActive,
    bool HairDepthActive,
    bool NativeShadowActive,
    bool OutlineActive,
    bool TranslucentActive,
    bool GroundShadowActive,
    bool SsaoActive,
    bool ContactShadowActive,
    bool DepthRimActive,
    bool SkyBgActive,
    float TotalExposureEv,
    ModernV2FrameConstants BaseFrameCb);

/// <summary>
/// Prepares per-frame Modern V2 contexts, camera matrices, and <see cref="ModernV2FrameConstants"/> payloads
/// with explicit dependencies on bindless allocation, scene analysis, and velocity history.
/// </summary>
internal sealed class ModernV2FrameConstantsBuilder
{
    private readonly ModernV2Bindless bindless;
    private readonly ModernV2SceneAnalyzer analyzer;
    private readonly ModernV2VelocityHistory velocityHistory;

    internal ModernV2FrameConstantsBuilder(
        ModernV2Bindless bindless,
        ModernV2SceneAnalyzer analyzer,
        ModernV2VelocityHistory velocityHistory)
    {
        ArgumentNullException.ThrowIfNull(bindless);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(velocityHistory);
        this.bindless = bindless;
        this.analyzer = analyzer;
        this.velocityHistory = velocityHistory;
    }

    internal ModernV2PreparedFrameContext PrepareFrameContext(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        int renderWidth,
        int renderHeight,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        int msaaSamples,
        D3D12SurfaceStyleMap? surfaceStyles,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions,
        IModernV2PluginStyleProvider? pluginStyles,
        in ModernV2FramePrepareOptions prepareOptions,
        ID3D12Resource? rayGiBuffer = null,
        float rayGiStrength = 0f,
        float? rayGiOcclusionStrength = null,
        RayGiComposition? rayGiComposition = null,
        RayGiToonResponse? rayGiToonResponse = null)
    {
        msaaSamples = msaaSamples is 2 or 4 or 8 ? msaaSamples : 1;

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        options.Validate();

        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;
        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        bool emptyScene = scene.IsEmpty || vertexBuffer is null || indexBuffer is null;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;

        if (prepareOptions.BeginBindlessFrame)
        {
            int estimatedSrvs = Math.Max(4096, checked(scene.Textures.Count * 4 + scene.Materials.Count * 15 + 1024));
            bindless.BeginFrame(estimatedSrvs);
        }

        var cameraMatrices = ComputeCameraMatrices(camera, renderWidth, renderHeight);

        var prepared = analyzer.Prepare(
            context, frame, options, bindless, renderWidth, renderHeight, surfaceStyles, preparedSky, pluginStyles,
            cameraViewProjection: cameraMatrices.ViewProj,
            excludePhysicalStage: prepareOptions.ExcludePhysicalStage,
            transparentSamples: msaaSamples);

        var motion = prepareOptions.UseVelocityHistory
            ? velocityHistory.ResolveForFrame(
                scene, camera, cameraMatrices.ViewProj, vertexBuffer, emptyScene,
                prepareOptions.ResetVelocityHistory, prepareOptions.RecordPendingVelocity)
            : ModernV2VelocityHistory.CreateStaticMotion(scene, cameraMatrices.ViewProj, vertexBuffer, emptyScene);

        var bgSrgb = frame.Options?.BackgroundColor ?? new Vector4(20f / 255f, 24f / 255f, 32f / 255f, 1f);
        var bgLinearVec = D3D12ColorSpace.SrgbToLinear(bgSrgb);
        if (straightAlpha)
            bgLinearVec = new Vector4(bgLinearVec.X * bgLinearVec.W, bgLinearVec.Y * bgLinearVec.W, bgLinearVec.Z * bgLinearVec.W, bgLinearVec.W);
        var bgClearColor = new Color4(bgLinearVec.X, bgLinearVec.Y, bgLinearVec.Z, bgLinearVec.W);

        bool enableShadows = prepareOptions.EnableShadows;
        bool pcsmActive = enableShadows && !emptyScene && shadowOpts.EnablePerCharacterShadow
            && prepared.Pcsm is not null && prepared.PcsmCasters.Count > 0;
        int csmCascadeCount = (enableShadows && !emptyScene && shadowOpts.EnableSceneCsm
            && prepared.Csm is { Cascades.Count: > 0 } && prepared.CsmCasters.Count > 0)
            ? prepared.Csm.Cascades.Count : 0;
        bool eyeOverHairActive = !emptyScene && featureOpts.EnableEyeOverHairStencil
            && prepared.EyeOverHairDraws.Count > 0 && prepared.HairDepthDraws.Count > 0;
        bool hairShadowNeeded = shadowOpts.EnableHairOnFaceShadow
            && (!prepareOptions.RequireFaceReceiverForHairDepth
                || prepared.Materials.Any(m => MaterialSemanticClassifier.ReceivesHairOnFaceShadow(m.CoreRole)));
        bool hairDepthActive = enableShadows && !emptyScene && (hairShadowNeeded || eyeOverHairActive)
            && prepared.HairDepthDraws.Count > 0;
        bool nativeShadowActive = enableShadows && !emptyScene && prepared.NativeShadowAtlasLayout.FaceCount > 0
            && prepared.NativeShadowFaces.Count > 0 && prepared.NativeShadowCasters.Count > 0
            && prepared.NativeShadowMatricesBufferSrv != uint.MaxValue;
        bool outlineActive = !emptyScene && prepared.OutlineDraws.Count > 0;
        bool translucentActive = !emptyScene && prepared.TranslucentDraws.Count > 0;
        bool groundShadowActive = !emptyScene && frame.Options?.GroundShadow is { } gs
            && gs.ProjectionDirection.Y < 0f && prepared.GroundShadowDraws.Count > 0;
        bool ssaoActive = !emptyScene && frame.Options?.ScreenSpaceAo is { IsActive: true };
        bool contactShadowActive = !emptyScene && IsContactShadowEnabled(shadowOpts);
        bool depthRimActive = !emptyScene && ((depthRimOptions is { IsActive: true })
            || (featureOpts.EnableSemanticMaskedDepthRim && lightOpts.RimStrength > 0f && depthRimOptions is null));
        bool skyBgActive = preparedSky is { Descriptor.RenderBackground: true } && !(straightAlpha && bgSrgb.W < 0.999f);

        float totalExposureEv = options.ExposureEv + (frame.Lighting?.Settings.ExposureEv ?? 0f);
        float effectiveGiOcclusion = Math.Clamp(
            rayGiOcclusionStrength ?? (frame.Options?.RayGi is { Enabled: true } rgiOpt ? rgiOpt.OcclusionStrength : 0f),
            0f, 1f);
        var effectiveGiComposition = rayGiComposition ?? frame.Options?.RayGi?.Composition ?? RayGiComposition.Additive;
        var effectiveGiToonResponse = rayGiToonResponse ?? frame.Options?.RayGi?.ToonResponse ?? RayGiToonResponse.Continuous;
        ulong giBytes = checked((ulong)renderWidth * (ulong)renderHeight * 16UL);
        uint rayGiBufSrv = rayGiBuffer is not null && (rayGiStrength > 1e-4f || effectiveGiOcclusion > 1e-4f)
            ? bindless.AllocateRawBufferSrv(rayGiBuffer, giBytes)
            : uint.MaxValue;

        var baseFrameCb = BuildFrameConstants(
            frame, options, prepared, camera, renderWidth, renderHeight,
            cameraMatrices.ViewProj, cameraMatrices.InvViewProj, motion.PrevViewProj,
            cameraMatrices.View, cameraMatrices.Proj, motion.PrevJitter,
            totalExposureEv, rayGiBufSrv, rayGiStrength,
            pcsmActive, csmCascadeCount, hairDepthActive,
            effectiveGiOcclusion, effectiveGiComposition, effectiveGiToonResponse);

        return new ModernV2PreparedFrameContext(
            options, scene, camera, prepared, renderWidth, renderHeight, msaaSamples,
            emptyScene, straightAlpha, bgSrgb, bgClearColor, motion.PrevWorld, motion.TopologyHash, motion.PrevVertexBuffer,
            pcsmActive, csmCascadeCount, eyeOverHairActive, hairDepthActive, nativeShadowActive,
            outlineActive, translucentActive, groundShadowActive, ssaoActive, contactShadowActive,
            depthRimActive, skyBgActive, totalExposureEv, baseFrameCb);
    }

    internal static ModernV2CameraMatrices ComputeCameraMatrices(
        SceneCamera camera,
        int width,
        int height,
        bool reverseZ = true)
    {
        camera.Validate();
        var viewMat = camera.LeftHanded
            ? Matrix4x4.CreateLookAtLeftHanded(camera.Eye, camera.Target, camera.Up)
            : Matrix4x4.CreateLookAt(camera.Eye, camera.Target, camera.Up);
        float aspect = (float)width / height;
        var projMat = camera.LeftHanded
            ? (camera.VerticalFovDegrees is { } lhFov
                ? Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(lhFov * MathF.PI / 180f, aspect, camera.Near, camera.Far)
                : Matrix4x4.CreateOrthographicLeftHanded(camera.OrthographicHeight * aspect, camera.OrthographicHeight, camera.Near, camera.Far))
            : (camera.VerticalFovDegrees is { } rhFov
                ? Matrix4x4.CreatePerspectiveFieldOfView(rhFov * MathF.PI / 180f, aspect, camera.Near, camera.Far)
                : Matrix4x4.CreateOrthographic(camera.OrthographicHeight * aspect, camera.OrthographicHeight, camera.Near, camera.Far));
        if (reverseZ)
        {
            // Reverse-Z depth mapping: Near -> 1.0, Far -> 0.0 (z' = w - z)
            projMat.M13 = projMat.M14 - projMat.M13;
            projMat.M23 = projMat.M24 - projMat.M23;
            projMat.M33 = projMat.M34 - projMat.M33;
            projMat.M43 = projMat.M44 - projMat.M43;
        }
        var viewProj = viewMat * projMat;
        if (camera.ProjectionJitterPixels != Vector2.Zero)
            viewProj *= Matrix4x4.CreateTranslation(2f * camera.ProjectionJitterPixels.X / width, -2f * camera.ProjectionJitterPixels.Y / height, 0f);
        Matrix4x4.Invert(viewProj, out var invViewProj);
        return new ModernV2CameraMatrices(viewProj, invViewProj, viewMat, projMat);
    }

    internal static void PatchShadowFrameConstants(
        ref ModernV2FrameConstants frameCb,
        ModernV2PreparedScene prepared,
        in ModernV2ShadowSrvBindings srvs)
    {
        PatchShadowFrameConstants(
            ref frameCb,
            prepared.NativeShadowMatricesBufferSrv,
            prepared.NativeShadowAtlasLayout.Columns,
            prepared.NativeShadowAtlasLayout.Rows,
            in srvs);
    }

    internal static void PatchShadowFrameConstants(
        ref ModernV2FrameConstants frameCb,
        uint nativeShadowMatricesBufferSrv,
        int nativeShadowAtlasColumns,
        int nativeShadowAtlasRows,
        in ModernV2ShadowSrvBindings srvs)
    {
        frameCb.ShadowTexIndices = new UInt4(srvs.Pcsm, srvs.Csm0, srvs.Csm1, srvs.Csm2);
        frameCb.AuxResourceIndices = new UInt4(
            srvs.HairDepth, frameCb.AuxResourceIndices.Y, frameCb.AuxResourceIndices.Z, frameCb.AuxResourceIndices.W);
        frameCb.NativeShadowMeta = new UInt4(
            srvs.NativeShadow, nativeShadowMatricesBufferSrv,
            (uint)nativeShadowAtlasColumns, (uint)nativeShadowAtlasRows);
    }

    internal static bool IsContactShadowEnabled(ModernV2ShadowOptions shadows) =>
        shadows.EnableContactShadow && shadows.ContactShadowStrength > 0f;

    internal static ModernV2FrameConstants BuildDisplayOnlyFrameConstants(
        int displayWidth,
        int displayHeight,
        float totalExposureEv,
        ModernV2ToneMappingMode toneMappingMode) => new()
    {
        ViewportMetrics = new Vector4(displayWidth, displayHeight, 1f / displayWidth, 1f / displayHeight),
        ToneMapParams = new Vector4(MathF.Pow(2f, Math.Clamp(totalExposureEv, -10f, 10f)), (float)(uint)toneMappingMode, 1f, 1f),
        ToneMapTints = Vector4.One,
        NativeShadowMeta = new UInt4(uint.MaxValue, uint.MaxValue, 0u, 0u),
    };

    internal static ModernV2FrameConstants BuildMinimalViewportFrameConstants(int width, int height) => new()
    {
        ViewportMetrics = new Vector4(width, height, 1f / width, 1f / height),
        NativeShadowMeta = new UInt4(uint.MaxValue, uint.MaxValue, 0u, 0u),
    };

    internal static D3D12NativeLightStatistics? BuildNativeLightStatistics(
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        int nativeShadowDraws,
        bool hasRayGi)
    {
        var prepared = frameCtx.Prepared;
        return !frameCtx.EmptyScene && (prepared.NativeLightCount > 0 || OriginalStyleHelpers.HasNativeLights(frame))
            ? new D3D12NativeLightStatistics(
                (int)prepared.NativeLightCount, prepared.NativeShadowFaces.Count,
                nativeShadowDraws, NativeLightShadowAtlasLayout.TileSize, hasRayGi)
            {
                ShadowCasterDraws = prepared.NativeShadowFaces.Count * prepared.NativeShadowCasters.Count,
            }
            : null;
    }

    internal static ModernV2FrameConstants BuildFrameConstants(
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        SceneCamera camera,
        int width,
        int height,
        Matrix4x4 viewProj,
        Matrix4x4 invViewProj,
        Matrix4x4 prevViewProj,
        Matrix4x4 viewMat,
        Matrix4x4 projMat,
        Vector2 prevJitter,
        float totalExposureEv,
        uint rayGiSrv,
        float rayGiStrength,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        float rayGiOcclusionStrength = 0f,
        RayGiComposition rayGiComposition = RayGiComposition.Additive,
        RayGiToonResponse rayGiToonResponse = RayGiToonResponse.Continuous)
    {
        var scene = frame.Surface.Snapshot;
        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;

        Vector3 camForward = Vector3.Normalize(camera.Target - camera.Eye);
        Vector3 lightDir = Vector3.Normalize(scene.LightDirection);
        if (!float.IsFinite(lightDir.X) || lightDir.LengthSquared() < 1e-6f)
            lightDir = Vector3.Normalize(new Vector3(-0.3f, 0.7f, -1f));

        // Unclamped Linear HDR primary light derived from MMD profile:
        // MMD LightAmbient channels are linear RGB ratios (standard 0.602 -> 1.0 linear; >0.602 scales >1.0 without gamma-expanding tint).
        Vector3 profileLight = Vector3.Max(frame.Surface.Profile.LightAmbient, Vector3.Zero);
        float profilePeak = MathF.Max(profileLight.X, MathF.Max(profileLight.Y, profileLight.Z));
        Vector3 lightColorLinear = profilePeak <= 1e-5f ? Vector3.Zero : (profileLight / profilePeak) * (profilePeak / 0.602f);
        float primaryStrength = profilePeak <= 1e-5f ? 0f : 1.0f;

        var csm0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].LightViewProjection : Matrix4x4.Identity;
        var csm1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].LightViewProjection : Matrix4x4.Identity;
        var csm2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].LightViewProjection : Matrix4x4.Identity;
        float split0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].SplitFar : 120f;
        float split1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].SplitFar : 120f;
        float split2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].SplitFar : split1;
        float invCsmRes = csmCascadeCount > 0 ? 1f / prepared.Csm!.Resolution : 0f;

        var pcsmWorldMetrics = pcsmActive
            ? new Vector4(prepared.Pcsm!.TexelWorldSize.X, prepared.Pcsm.TexelWorldSize.Y, prepared.Pcsm.DepthRange, 1f)
            : Vector4.Zero;
        float csmWorldTex0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].TexelWorldSize : 0f;
        float csmWorldTex1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].TexelWorldSize : 0f;
        float csmWorldTex2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].TexelWorldSize : 0f;
        float csmRange0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].DepthRange : 0f;
        float csmRange1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].DepthRange : 0f;
        float csmRange2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].DepthRange : 0f;

        float outlineBaseWidth = frame.OutlineOptions?.ModelWidth ?? 1.0f;
        float multiLightBands = lightOpts.EnableToonMultiLightBanding ? lightOpts.MultiLightBands : 0f;
        float rayGiOcclusion = rayGiSrv != uint.MaxValue ? Math.Clamp(rayGiOcclusionStrength, 0f, 1f) : 0f;

        return new ModernV2FrameConstants
        {
            ViewProjection = viewProj,
            InvViewProjection = invViewProj,
            PrevViewProjection = prevViewProj,
            View = viewMat,
            Projection = projMat,
            SphereRotation = frame.Options?.SphereRotationOverride
                ?? (frame.Surface.Profile.SphereRotation != Matrix4x4.Identity ? frame.Surface.Profile.SphereRotation : viewMat),

            CameraEyeAndOrtho = new Vector4(camera.Eye, camera.VerticalFovDegrees is null ? 1f : 0f),
            CameraForwardAndNear = new Vector4(camForward, camera.Near),
            CameraUpAndFar = new Vector4(Vector3.Normalize(camera.Up), camera.Far),
            ViewportMetrics = new Vector4(width, height, 1f / width, 1f / height),
            JitterParams = new Vector4(camera.ProjectionJitterPixels.X, camera.ProjectionJitterPixels.Y, prevJitter.X, prevJitter.Y),

            PrimaryLightDirAndStrength = new Vector4(lightDir, primaryStrength),
            PrimaryLightColorAndFloor = new Vector4(lightColorLinear, lightOpts.DarkSceneAmbientFloor),
            AmbientTintAndStrength = new Vector4(prepared.AmbientSkyTintLinear, lightOpts.ChromaticAmbientTintStrength),
            SkyGroundAndIntensity = new Vector4(prepared.AmbientGroundTintLinear, prepared.SkyIntensity),

            PcsmLightViewProj = pcsmActive ? prepared.Pcsm!.LightViewProjection : Matrix4x4.Identity,
            PcsmMetrics = pcsmActive
                ? new Vector4(1f / prepared.Pcsm!.Resolution, 1f / prepared.Pcsm.Resolution, prepared.Pcsm.DepthRange, 1f)
                : Vector4.Zero,

            CsmLightViewProj0 = csm0,
            CsmLightViewProj1 = csm1,
            CsmLightViewProj2 = csm2,
            CsmSplitDepths = new Vector4(split0, split1, split2, csmCascadeCount),
            CsmTexelSizes = new Vector4(invCsmRes, csmCascadeCount > 1 ? invCsmRes : 0f, csmCascadeCount > 2 ? invCsmRes : 0f, csmCascadeCount > 0 ? 1f : 0f),
            PcsmWorldMetrics = pcsmWorldMetrics,
            CsmWorldTexelSizes = new Vector4(csmWorldTex0, csmWorldTex1, csmWorldTex2, csmCascadeCount > 0 ? 1f : 0f),
            CsmDepthRanges = new Vector4(csmRange0, csmRange1, csmRange2, 0f),

            ShadowTuning = new Vector4(shadowOpts.ShadowSoftness, shadowOpts.ShadowSoftness, shadowOpts.NormalOffsetBias, shadowOpts.HairOnFaceDepthThickness),
            ShadowTuning2 = new Vector4(shadowOpts.HairOnFaceShadowOffset, shadowOpts.HairOnFaceShadowStrength, shadowOpts.ContactShadowStrength, shadowOpts.ContactShadowLength),
            LightingFeedback = new Vector4(lightOpts.AmbientFloorConvergence, lightOpts.TerminatorWarmBandStrength, lightOpts.ShadowHueShift, lightOpts.HairAnisotropicSpecularStrength),
            LightingFeedback2 = new Vector4(lightOpts.RimStrength, multiLightBands, lightOpts.MultiLightMaxContribution, featureOpts.EyeOverHairOpacity),
            AmbientClampParams = new Vector4(lightOpts.AmbientClampMaxBrightness, lightOpts.AmbientMaxSaturation, lightOpts.RimEdge, rayGiSrv != uint.MaxValue ? rayGiStrength : 0f),
            ToneMapParams = new Vector4(MathF.Pow(2f, Math.Clamp(totalExposureEv, -10f, 10f)), (float)(uint)options.ToneMapping, 1f, 1f),
            ToneMapTints = new Vector4(1f, 1f, 1f, rayGiOcclusion),
            OutlineGlobal = new Vector4(outlineBaseWidth, featureOpts.OutlineClipWClampMin, featureOpts.OutlineClipWClampMax, 1f),

            GlobalTexIndices = new UInt4(prepared.WhiteTexSrv, prepared.FlatNormalTexSrv, prepared.SkyIrradianceCubeSrv, prepared.SkyRadianceCubeSrv),
            ShadowTexIndices = new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue),
            AuxResourceIndices = new UInt4(uint.MaxValue, rayGiSrv, prepared.NativeLightsBufferSrv, prepared.NativeLightGpuCount),
            FrameFeatureFlags = new UInt4(
                (prepared.SkyIrradianceCubeSrv != uint.MaxValue ? ModernV2FrameFeatureFlags.HasSkyEnv : 0u)
                | (prepared.AllowCharacterSkyDiffuseAmbient ? ModernV2FrameFeatureFlags.AllowCharacterSky : 0u)
                | (prepared.HasExplicitSkyOrEnvFill ? ModernV2FrameFeatureFlags.HasEnvFill : 0u)
                | (prepared.HasPhysicalStage ? ModernV2FrameFeatureFlags.HasPhysicalStage : 0u),
                (rayGiSrv != uint.MaxValue ? ModernV2FrameFeatureFlags.GiEnabled : 0u)
                | (rayGiComposition == RayGiComposition.Additive ? ModernV2FrameFeatureFlags.GiAdditive : 0u)
                | (rayGiComposition == RayGiComposition.ToonPalette && rayGiToonResponse == RayGiToonResponse.PreservePaletteBands
                    ? ModernV2FrameFeatureFlags.GiPreserveBands : 0u),
                hairDepthActive ? 1u : 0u,
                (prepared.VertexExtrasBuffer is not null ? 1u : 0u) | (featureOpts.UseWorldSpaceSphereMap ? 2u : 0u)),
            NativeShadowMeta = new UInt4(
                uint.MaxValue, prepared.NativeShadowMatricesBufferSrv,
                (uint)prepared.NativeShadowAtlasLayout.Columns, (uint)prepared.NativeShadowAtlasLayout.Rows),
            PbrIblParams = new Vector4(
                prepared.SkyPrefilterMaxMip, lightOpts.CharacterSpecularIblStrength,
                prepared.SkyPrefilterCubeSrv != uint.MaxValue ? 1f : 0f, lightOpts.SurfaceResponse),
            PbrResourceIndices = new UInt4(prepared.SkyPrefilterCubeSrv, 0u, 0u, 0u),
            CharacterAmbient = prepared.CharacterAmbient,
            SkyTintAndRotation = new Vector4(prepared.SkyTint, prepared.SkyRotationRadians),
        };
    }
}
