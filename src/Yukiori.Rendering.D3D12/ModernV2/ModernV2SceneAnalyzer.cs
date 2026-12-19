// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Yukiori.Core;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>CPU-only per-material semantic analysis result shared by <see cref="ModernV2SceneAnalyzer.Analyze"/> and <see cref="ModernV2SceneAnalyzer.Prepare"/>.</summary>
internal readonly record struct ModernV2MaterialAnalysis(
    int Index,
    MaterialSemanticRole CoreRole,
    ModernV2SemanticFlags SemanticFlags,
    bool IsCharacter,
    bool IsStage,
    bool IsHair,
    bool IsFace,
    bool IsEyeOverHair,
    bool IsTranslucent,
    bool IsAlphaTest,
    bool EligibleForOutline,
    float AoWeight,
    float StageLightResponse,
    ResolvedMaterialSurfaceProperties SurfacePbr,
    ModernV2PluginMaterialDrawData? PluginDraw);

/// <summary>Per-material resolved Modern V2 rendering metadata.</summary>
internal sealed record ModernV2ResolvedMaterial(
    int Index,
    SceneMaterial Material,
    OriginalStyleMaterialBinding Binding,
    OriginalFrameMaterialFlags Flags,
    MaterialSemanticRole CoreRole,
    ModernV2SemanticRole GpuRole,
    ModernV2SemanticFlags SemanticFlags,
    ModernV2MaterialFlags MaterialFlags,
    bool IsCharacter,
    bool IsTranslucent,
    bool IsDoubleSided,
    bool IsShadowDoubleSided,
    bool EligibleForOutline,
    Vector4 ToonUvTransform,
    Vector3 FaceCenterWorld,
    Vector3 FaceForwardWorld,
    Vector3 FaceRightWorld,
    uint DiffuseTexIdx,
    uint ToonTexIdx,
    uint SphereTexIdx,
    uint FaceSdfTexIdx,
    uint DiffuseSamplerIdx,
    uint ToonSamplerIdx,
    float StageLightResponse,
    float ReactiveWeight,
    float AoWeight,
    float? HairReceiveOverride = null,
    float? SphereNormalOverride = null,
    float? RimWeightOverride = null,
    ModernV2PluginSurfaceShaderSpec? PluginSurfaceShader = null,
    ModernV2PluginSurfaceShaderSpec? PluginOutlineShader = null,
    UInt4 PluginTex0 = default,
    UInt4 PluginTex1 = default,
    uint PluginBufferSrv = uint.MaxValue,
    uint PluginBufferBytes = 0u,
    uint PluginTexCount = 0u,
    uint PluginFeatureFlags = 0u,
    float AmbientFeedbackScale = 1f,
    uint LightReceiverMask = uint.MaxValue,
    uint AutoCharacterLightMask = 0u,
    byte CharacterStencilId = 0,
    UInt4 PluginBufferIndices = default,
    uint RawRadialSeedsSrv = uint.MaxValue,
    ModernV2GeometryInputs PluginGeometryInputs = ModernV2GeometryInputs.None,
    Vector3 EffectiveEmission = default,
    CharacterToonResponse? ToonResponse = null,
    float CastShadowStrength = 1f,
    float FaceLightStrength = 0f,
    Vector3? StylizedFaceLightDirection = null,
    bool HasStylizedLightControl = false,
    ResolvedMaterialSurfaceProperties SurfacePbr = default)
{
    public ModernV2MaterialFlags MaterialFlags { get; internal set; } = MaterialFlags;
}

/// <summary>Viewport and matrix slot for one rendered face of a Modern V2 native scene light shadow atlas.</summary>
internal readonly record struct ModernV2NativeShadowFace(
    int MatrixIndex,
    int X,
    int Y,
    int Size,
    Matrix4x4 Projection);

/// <summary>Contiguous same-material run inside the Modern V2 translucent pass.</summary>
internal readonly record struct ModernV2TranslucentDraw(
    int MaterialIndex,
    int StartIndex,
    int IndexCount);

/// <summary>Analyzed Modern V2 frame buckets, shadow projections, vertex extras, and light buffers.</summary>
internal sealed class ModernV2PreparedScene
{
    internal required IReadOnlyList<ModernV2ResolvedMaterial> Materials { get; init; }
    internal required IReadOnlyList<int> PcsmCasters { get; init; }
    internal required IReadOnlyList<int> CsmCasters { get; init; }
    internal required IReadOnlyList<int> HairDepthDraws { get; init; }
    internal required IReadOnlyList<int> OpaqueDraws { get; init; }
    internal required IReadOnlyList<int> EyeOverHairDraws { get; init; }
    internal required IReadOnlyList<int> OutlineDraws { get; init; }
    internal required IReadOnlyList<int> TranslucentDraws { get; init; }
    internal IReadOnlyList<ModernV2TranslucentDraw> TranslucentDrawRuns { get; init; } = [];
    internal uint[]? TranslucentSortedIndices { get; init; }
    internal uint[]? TranslucentSortedPrimitiveIds { get; init; }
    internal bool TranslucentNeedsCustomIndexBuffer { get; init; }
    internal ModernV2TransparencyPlan? TransparencyPlan { get; init; }
    internal IReadOnlyList<int> GroundShadowDraws { get; init; } = [];
    internal PerCharacterShadowResult? Pcsm { get; init; }
    internal SceneCsmResult? Csm { get; init; }
    internal ID3D12Resource? VertexExtrasBuffer { get; init; }
    internal bool HasSmoothNormals { get; init; }
    internal uint AdditionalUvBufferSrv { get; init; } = uint.MaxValue;
    internal uint RawRadialSeedsBufferSrv { get; init; } = uint.MaxValue;
    internal uint NativeLightsBufferSrv { get; init; } = uint.MaxValue;
    internal uint NativeLightCount { get; init; }
    internal uint NativeLightGpuCount { get; init; }
    internal NativeLightShadowAtlasLayout NativeShadowAtlasLayout { get; init; }
    internal IReadOnlyList<ModernV2NativeShadowFace> NativeShadowFaces { get; init; } = [];
    internal IReadOnlyList<int> NativeShadowCasters { get; init; } = [];
    internal uint NativeShadowMatricesBufferSrv { get; init; } = uint.MaxValue;
    internal bool HasPhysicalStage { get; init; }
    internal Vector4 CharacterAmbient { get; init; }
    internal Vector3 AmbientSkyTintLinear { get; init; }
    internal Vector3 AmbientGroundTintLinear { get; init; }
    internal float SkyIntensity { get; init; }
    internal Vector3 SkyTint { get; init; } = Vector3.One;
    internal float SkyRotationRadians { get; init; }
    internal uint WhiteTexSrv { get; init; }
    internal uint FlatNormalTexSrv { get; init; }
    internal uint SkyIrradianceCubeSrv { get; init; } = uint.MaxValue;
    internal uint SkyRadianceCubeSrv { get; init; } = uint.MaxValue;
    internal uint SkyPrefilterCubeSrv { get; init; } = uint.MaxValue;
    internal float SkyPrefilterMaxMip { get; init; }
    internal bool AllowCharacterSkyDiffuseAmbient { get; init; } = true;
    internal bool HasExplicitSkyOrEnvFill { get; init; }
}

/// <summary>
/// Analyzes an <see cref="OriginalFrameScene"/> for Modern V2:
/// resolves semantic material roles, fits PCSM and Scene CSM projections, uploads sRGB+mipmapped textures
/// and smooth-normal/vertex-color streams, and packs additional scene lights.
/// </summary>
internal sealed class ModernV2SceneAnalyzer(D3D12GpuCache cache, ModernV2TextureManager textures)
{
    private sealed class IntArraySequenceComparer : IEqualityComparer<int[]>
    {
        internal static readonly IntArraySequenceComparer Instance = new();

        public bool Equals(int[]? x, int[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            return x.AsSpan().SequenceEqual(y.AsSpan());
        }

        public int GetHashCode(int[] obj)
        {
            var hc = new HashCode();
            for (int i = 0; i < obj.Length; i++)
                hc.Add(obj[i]);
            return hc.ToHashCode();
        }
    }

    private sealed class CachedSceneBounds(SceneSnapshot scene)
    {
        public readonly SceneVertexRevision VertexRevision = scene.VertexRevision;
        public readonly Matrix4x4 World = scene.World;
        public readonly object IndexStorage = scene.IndexStorageIdentity;
        public readonly IReadOnlyList<SceneMaterial> Materials = scene.Materials;

        public bool HasFullBounds;
        public Vector3 FullMin;
        public Vector3 FullMax;

        public int[]? LastMaterialBoundsKey;
        public (Vector3 Min, Vector3 Max) LastMaterialBoundsValue;
        public Dictionary<int[], (Vector3 Min, Vector3 Max)>? MaterialWorldBounds;

        public bool HasFaceBasis;
        public int[]? FaceMaterialIndices;
        public Vector3 FaceCenter;
        public Vector3 FaceForward;
        public Vector3 FaceRight;

        public bool HasSurfaceBounds;
        public OriginalVisibilityBounds[]? SurfaceBounds;
    }

    private readonly record struct TranslucentTriSortEntry(
        int MaterialIndex,
        int MaterialDrawOrder,
        int TriangleOrdinal,
        uint I0,
        uint I1,
        uint I2,
        float ViewDepth);

    private readonly ConditionalWeakTable<SceneVertexRevision, ConditionalWeakTable<object, SceneSmoothNormals>> bakedSmoothNormalsCache = new();
    private readonly ConditionalWeakTable<SceneSnapshot, CachedSceneBounds> sceneBoundsCache = new();
    private CachedSceneBounds? lastSceneBounds;

    // Reusable scratch arrays for coalescing V2 plugin constants, translucent sorting, and native lights;
    // GPU uploads use D3D12GpuCache.DynamicBuffer so animated streams never leak committed resources.
    private byte[] pluginConstScratch = [];
    private readonly List<ModernV2NativeLightGpu> nativeLightsScratch = new(32);
    private readonly List<Matrix4x4> nativeShadowMatricesScratch = new(64);
    private readonly List<ModernV2NativeShadowFace> nativeShadowFacesScratch = new(64);
    private readonly List<TranslucentTriSortEntry> translucentTriScratch = new(64);
    private readonly List<ModernV2TranslucentDraw> translucentRunScratch = new(32);
    private readonly Dictionary<int, Vector3> translucentPosedScratch = [];
    private readonly HashSet<int> translucentSeenScratch = [];
    private readonly List<int> translucentOrderScratch = [];
    private ModernV2TranslucentDraw[] lastTranslucentRuns = [];
    private uint[] lastTranslucentIndices = [];
    private uint[] lastTranslucentPrimitiveIds = [];
    private readonly List<ModernV2TransparencyPlan.Bounds> translucentBoundsScratch = [];
    private readonly List<ModernV2TransparencyPlan.PrimitiveCoverage> translucentCoverageScratch = [];
    private readonly List<ModernV2TransparencyPlan.Tile> translucentTileScratch = [];

    internal ModernV2PreparedScene Prepare(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2Bindless bindless,
        int renderWidth,
        int renderHeight,
        D3D12SurfaceStyleMap? surfaceStyles,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        IModernV2PluginStyleProvider? pluginStyles = null,
        Matrix4x4? cameraViewProjection = null,
        bool excludePhysicalStage = false,
        int transparentSamples = 0)
    {
        var scene = frame.Surface.Snapshot;
        var shadowOpts = options.EffectiveShadow;
        var featureOpts = options.EffectiveFeatures;
        var lightOpts = options.EffectiveLightingFeedback;
        int anisoLevel = Math.Clamp(frame.Options?.AnisotropicFiltering ?? 8, 1, 16);
        bool charMips = featureOpts.EnableCharacterMipmaps;

        uint whiteSrv = bindless.AllocateTex2DSrv(textures.GetWhiteLinear(), Format.R8G8B8A8_UNorm);
        uint flatNormalSrv = bindless.AllocateTex2DSrv(textures.GetFlatNormal(), Format.R8G8B8A8_UNorm);
        uint skyIrrSrv = uint.MaxValue;
        uint skyRadSrv = uint.MaxValue;
        uint skyPrefilterSrv = uint.MaxValue;
        float skyPrefilterMaxMip = 0f;
        if (preparedSky is not null)
        {
            skyIrrSrv = bindless.AllocateTexCubeSrv(preparedSky.IrradianceCube, Format.R16G16B16A16_Float);
            skyRadSrv = bindless.AllocateTexCubeSrv(preparedSky.RadianceCube, preparedSky.RadianceFormat);
            if (preparedSky.PrefilteredSpecularCube is { } specular)
            {
                skyPrefilterSrv = bindless.AllocateTexCubeSrv(
                    specular, Format.R16G16B16A16_Float, preparedSky.PrefilteredMipLevels);
                skyPrefilterMaxMip = preparedSky.PrefilteredMipLevels - 1;
            }
        }

        // Pre-allocate bindless SRVs for referenced scene textures (sRGB with linear-space mipmaps for color textures).
        int texCount = scene.Textures.Count;
        var srgbMipSrvs = new uint[texCount];
        var srgbNoMipSrvs = new uint[texCount];
        var linearMipSrvs = new uint[texCount];
        var linearNoMipSrvs = new uint[texCount];
        Array.Fill(srgbMipSrvs, uint.MaxValue);
        Array.Fill(srgbNoMipSrvs, uint.MaxValue);
        Array.Fill(linearMipSrvs, uint.MaxValue);
        Array.Fill(linearNoMipSrvs, uint.MaxValue);

        uint GetColorSrv(int texIdx, bool wantMip)
        {
            if (texIdx < 0 || texIdx >= texCount) return whiteSrv;
            var cacheArr = wantMip ? srgbMipSrvs : srgbNoMipSrvs;
            if (cacheArr[texIdx] != uint.MaxValue) return cacheArr[texIdx];
            var st = scene.Textures[texIdx];
            bool effectiveMip = wantMip && st.Kind == SceneTextureKind.Image && (st.Width > 1 || st.Height > 1);
            var gpuTex = textures.GetColorSrgbTexture(st, generateMipmaps: effectiveMip);
            uint srv = bindless.AllocateTex2DSrv(gpuTex, Format.R8G8B8A8_UNorm_SRgb);
            cacheArr[texIdx] = srv;
            return srv;
        }

        uint GetLinearDataSrv(int texIdx, bool wantMip)
        {
            if (texIdx < 0 || texIdx >= texCount) return whiteSrv;
            var cacheArr = wantMip ? linearMipSrvs : linearNoMipSrvs;
            if (cacheArr[texIdx] != uint.MaxValue) return cacheArr[texIdx];
            var st = scene.Textures[texIdx];
            bool effectiveMip = wantMip && st.Kind == SceneTextureKind.Image && (st.Width > 1 || st.Height > 1);
            var gpuTex = textures.GetLinearDataTexture(st, generateMipmaps: effectiveMip);
            uint srv = bindless.AllocateTex2DSrv(gpuTex, Format.R8G8B8A8_UNorm);
            cacheArr[texIdx] = srv;
            return srv;
        }

        Dictionary<SceneTexture, uint>? embeddedToonSrvs = null;
        Dictionary<ID3D12Resource, (Format Format, uint Srv)>? inlineTexSrvs = null;

        uint GetToonRampSrv(SceneMaterial mat, out bool hasRampTex, out SceneTexture? resolvedToonTex)
        {
            if (mat.ToonRamp is { } ramp && ramp.ResolveTexture() is { } rampTex)
            {
                embeddedToonSrvs ??= new Dictionary<SceneTexture, uint>(ReferenceEqualityComparer.Instance);
                if (!embeddedToonSrvs.TryGetValue(rampTex, out uint rampSrv))
                {
                    var gpuTex = textures.GetColorSrgbTexture(rampTex, generateMipmaps: false);
                    rampSrv = bindless.AllocateTex2DSrv(gpuTex, Format.R8G8B8A8_UNorm_SRgb);
                    embeddedToonSrvs[rampTex] = rampSrv;
                }
                hasRampTex = true;
                resolvedToonTex = rampTex;
                return rampSrv;
            }
            if (mat.ToonTexture >= 0 && mat.ToonTexture < texCount)
            {
                hasRampTex = true;
                resolvedToonTex = scene.Textures[mat.ToonTexture];
                return GetColorSrv(mat.ToonTexture, wantMip: false);
            }
            hasRampTex = false;
            resolvedToonTex = null;
            return whiteSrv;
        }

        // Pack contributing Native Scene Lights (including per-light shadow atlas projections) before resolving per-material receiver masks.
        uint nativeLightsSrv = uint.MaxValue;
        uint nativeLightCount = 0;
        uint nativeLightGpuCount = 0;
        uint nativeShadowMatricesSrv = uint.MaxValue;
        var nativeShadowLayout = !scene.IsEmpty ? NativeLightShadowAtlasLayout.Create(frame.Lighting) : default;
        uint automaticCharacterLights = PackContributingNativeLights(
            frame.Lighting,
            scene.IsEmpty ? null : scene,
            nativeLightsScratch,
            out nativeLightCount,
            nativeShadowMatricesScratch,
            nativeShadowFacesScratch);
        if (nativeLightsScratch.Count > 0)
        {
            var span = CollectionsMarshal.AsSpan(nativeLightsScratch);
            var bytes = MemoryMarshal.AsBytes(span);
            var gpuBuf = GetOrUploadDynamicRawBuffer("modern-v2:native-lights", bytes);
            nativeLightsSrv = bindless.AllocateRawBufferSrv(gpuBuf, (ulong)bytes.Length);
            nativeLightGpuCount = (uint)nativeLightsScratch.Count;
        }
        if (nativeShadowMatricesScratch.Count > 0)
        {
            var matSpan = CollectionsMarshal.AsSpan(nativeShadowMatricesScratch);
            var matBytes = MemoryMarshal.AsBytes(matSpan);
            var matBuf = GetOrUploadDynamicRawBuffer("modern-v2:native-shadow-matrices", matBytes);
            nativeShadowMatricesSrv = bindless.AllocateRawBufferSrv(matBuf, (ulong)matBytes.Length);
        }

        int matCount = scene.Materials.Count;
        var resolvedMaterials = new List<ModernV2ResolvedMaterial>(matCount);
        var pcsmCasters = new List<int>(matCount);
        var csmCasters = new List<int>(matCount);
        var nativeShadowCasters = new List<int>(matCount);
        var hairDepthDraws = new List<int>(16);
        var opaqueDraws = new List<int>(matCount);
        var eyeOverHairDraws = new List<int>(8);
        var outlineDraws = new List<int>(matCount);
        var translucentDraws = new List<int>(16);
        var groundShadowDraws = new List<int>(16);
        var faceMatsByGroup = new Dictionary<(int RangeIdx, Guid ObjectId), List<int>>();
        var groupKeyByMaterial = new (int RangeIdx, Guid ObjectId)[matCount];

        bool hasPhysicalStage = false;
        var coreRoles = new MaterialSemanticRole[matCount];
        var pluginDraws = pluginStyles is not null ? new ModernV2PluginMaterialDrawData?[matCount] : null;
        bool pluginNeedsExtras = false;
        bool pluginNeedsSmoothNormals = false;
        for (int i = 0; i < matCount; i++)
        {
            var mat = scene.Materials[i];
            var flags = frame.Materials[i];
            var baseRole = ResolveEffectiveSemanticRole(mat, flags, surfaceStyles, i, pluginStyles, out var pd);
            if (pluginDraws is not null)
            {
                pluginDraws[i] = pd;
                if (pd is not null)
                {
                    var surfGeom = pd.SurfaceShader?.GeometryInputs ?? ModernV2GeometryInputs.None;
                    var outGeom = pd.OutlineShader?.GeometryInputs ?? ModernV2GeometryInputs.None;
                    var combinedGeom = surfGeom | outGeom;
                    if ((combinedGeom & (ModernV2GeometryInputs.SmoothNormal | ModernV2GeometryInputs.VertexColor)) != 0)
                        pluginNeedsExtras = true;
                    if ((combinedGeom & ModernV2GeometryInputs.SmoothNormal) != 0)
                        pluginNeedsSmoothNormals = true;
                }
            }
            coreRoles[i] = baseRole;
            // PtStyled excludes stage draws, but its characters still share the room's lighting.
            hasPhysicalStage |= flags.PhysicalStage && flags.SurfaceEnabled && mat.IndexCount > 0;
            var groupKey = flags.LightReceiverObjectId is { } receiverId && receiverId != Guid.Empty
                ? (-1, receiverId)
                : (FindMaterialDeformationRange(scene, mat), Guid.Empty);
            groupKeyByMaterial[i] = groupKey;
            if (coreRoles[i] == MaterialSemanticRole.Face && !(excludePhysicalStage && flags.PhysicalStage))
            {
                if (!faceMatsByGroup.TryGetValue(groupKey, out var list))
                {
                    list = new List<int>(2);
                    faceMatsByGroup[groupKey] = list;
                }
                list.Add(i);
            }
        }

        // Assign per-character Stencil Group IDs (1..31) ONLY to groups having BOTH Hair and Eye/Eyebrow/Eyelash.
        // Prioritize explicit groups (LightReceiverObjectId != Guid.Empty or DeformationRange >= 0) first,
        // then fallback group (-1, Guid.Empty) if slots remain; overflow (>31) gets 0 with no % 31 wrapping.
        var groupParticipation = new Dictionary<(int RangeIdx, Guid ObjectId), (bool HasHair, bool HasEyeOverHair)>();
        var groupOrder = new List<(int RangeIdx, Guid ObjectId)>();
        for (int i = 0; i < matCount; i++)
        {
            var flags = frame.Materials[i];
            if (!flags.SurfaceEnabled || scene.Materials[i].IndexCount <= 0 || (excludePhysicalStage && flags.PhysicalStage))
                continue;
            var role = coreRoles[i];
            bool isHairMat = MaterialSemanticClassifier.CastsHairOnFaceShadow(role);
            bool isEyeOverHairMat = pluginDraws?[i]?.Overrides?.EnableEyeOverHairStencil
                ?? MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(role);
            if (!isHairMat && !isEyeOverHairMat)
                continue;
            var gk = groupKeyByMaterial[i];
            if (!groupParticipation.TryGetValue(gk, out var part))
                groupOrder.Add(gk);
            groupParticipation[gk] = (part.HasHair || isHairMat, part.HasEyeOverHair || isEyeOverHairMat);
        }

        var charStencilIdByGroup = new Dictionary<(int RangeIdx, Guid ObjectId), byte>();
        int nextCharStencilId = 1;
        bool hasFallbackGroup = false;
        for (int g = 0; g < groupOrder.Count && nextCharStencilId <= ModernV2StencilBits.MaxActiveCharacterStencilIds; g++)
        {
            var gk = groupOrder[g];
            var part = groupParticipation[gk];
            if (!part.HasHair || !part.HasEyeOverHair)
                continue;
            if (gk.RangeIdx < 0 && gk.ObjectId == Guid.Empty)
            {
                hasFallbackGroup = true;
                continue;
            }
            charStencilIdByGroup[gk] = (byte)nextCharStencilId++;
        }
        if (hasFallbackGroup && nextCharStencilId <= ModernV2StencilBits.MaxActiveCharacterStencilIds)
        {
            charStencilIdByGroup[(-1, Guid.Empty)] = (byte)nextCharStencilId++;
        }

        // Coalesce all active V2 plugin constant payloads into ONE single 16-byte-aligned GPU ByteAddressBuffer
        // (reused with 0 allocations / 0 GPU uploads on steady-state frames).
        ID3D12Resource? coalescedPluginConstGpu = null;
        int[]? pluginSliceOffsets = null;
        int[]? pluginSliceLengths = null;
        if (pluginDraws is not null)
        {
            int totalPluginBytes = 0;
            for (int i = 0; i < matCount; i++)
            {
                if (pluginDraws[i] is { ConstantBytes.Length: > 0 } pd)
                    totalPluginBytes += (pd.ConstantBytes.Length + 15) & ~15;
            }
            if (totalPluginBytes > 0)
            {
                if (pluginConstScratch.Length < totalPluginBytes)
                    pluginConstScratch = new byte[Math.Max(totalPluginBytes, pluginConstScratch.Length * 2)];
                pluginSliceOffsets = new int[matCount];
                pluginSliceLengths = new int[matCount];
                int cursor = 0;
                for (int i = 0; i < matCount; i++)
                {
                    if (pluginDraws[i] is { ConstantBytes.Length: > 0 } pd)
                    {
                        int rawLen = pd.ConstantBytes.Length;
                        int paddedLen = (rawLen + 15) & ~15;
                        pd.ConstantBytes.Span.CopyTo(pluginConstScratch.AsSpan(cursor, rawLen));
                        if (paddedLen > rawLen)
                            pluginConstScratch.AsSpan(cursor + rawLen, paddedLen - rawLen).Clear();
                        pluginSliceOffsets[i] = cursor;
                        pluginSliceLengths[i] = paddedLen;
                        cursor += paddedLen;
                    }
                }
                coalescedPluginConstGpu = GetOrUploadDynamicRawBuffer(
                    "modern-v2:plugin-constants",
                    pluginConstScratch.AsSpan(0, totalPluginBytes));
            }
        }

        // A group without a face must not borrow another character's head for its hair or SDF.
        var faceBasisByGroup = new Dictionary<(int RangeIdx, Guid ObjectId),
            (Vector3 Center, Vector3 Forward, Vector3 Right)>(faceMatsByGroup.Count);
        foreach (var (groupKey, groupMats) in faceMatsByGroup)
        {
            faceBasisByGroup[groupKey] = faceMatsByGroup.Count == 1
                ? GetCachedFaceBasisWorld(scene, groupMats)
                : ComputeFaceBasisWorld(scene, groupMats);
        }
        var fallbackFaceBasis = ComputeFallbackFaceBasis(scene.World);

        // Upload optional PMX additional UV1..UV4 stream (4x float4 per vertex = 64B stride).
        uint additionalUvBufSrv = uint.MaxValue;
        if (!scene.IsEmpty && scene.AdditionalUvs is { } addUvs && addUvs.Vertices.Length == scene.VertexCount)
        {
            var addUvGpu = cache.BufferByIdentity(
                "modern-v2:additional-uv",
                MemoryMarshal.AsBytes(addUvs.Vertices),
                ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource,
                addUvs);
            additionalUvBufSrv = bindless.AllocateRawBufferSrv(addUvGpu, checked((ulong)addUvs.Vertices.Length * 64UL));
        }

        // Upload optional RawRadialSeeds stream when requested by V2 plugin GeometryInputs or BufferBindings.
        uint rawRadialSeedsBufSrv = uint.MaxValue;
        uint EnsureRawRadialSeedsSrv()
        {
            if (rawRadialSeedsBufSrv != uint.MaxValue || scene.IsEmpty)
                return rawRadialSeedsBufSrv;
            var seeds = D3D12TangentCornerGeometry.GetOrComputeRawRadialSeeds(scene, out var seedIdentity);
            var seedBytes = MemoryMarshal.AsBytes(seeds);
            var seedGpu = cache.BufferByIdentity(
                "modern-v2:raw-radial-seeds",
                seedBytes,
                ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource,
                seedIdentity);
            rawRadialSeedsBufSrv = bindless.AllocateRawBufferSrv(seedGpu, (ulong)seedBytes.Length);
            return rawRadialSeedsBufSrv;
        }
        bool enableFrustumCulling = !scene.IsEmpty && (frame.Options?.EnableFrustumCulling ?? true);
        var activeCamera = frame.Options?.CameraOverride ?? scene.Camera;
        Vector3 activeCameraForward = SafeNormalizeOrZero(activeCamera.Target - activeCamera.Eye);
        if (activeCameraForward.LengthSquared() < 1e-6f)
            activeCameraForward = Vector3.UnitZ;
        Matrix4x4 cullingViewProj = enableFrustumCulling
            ? (cameraViewProjection ?? activeCamera.ViewProjection(renderWidth, renderHeight))
            : Matrix4x4.Identity;
        OriginalVisibilityBounds[]? cachedSurfaceBounds = enableFrustumCulling
            ? GetCachedSurfaceBounds(scene)
            : null;

        bool outlineEnabled = frame.Outline is not null && frame.OutlineOptions is { Eligible: true, ModelWidth: > 0f };
        bool isWrapSampling = frame.Surface.Profile.TextureSampling is OriginalTextureSampling.LinearWrap or OriginalTextureSampling.PointWrap;
        bool isPointSampling = frame.Surface.Profile.TextureSampling is OriginalTextureSampling.PointClamp or OriginalTextureSampling.PointWrap;
        bool[] allowedMips = (!scene.IsEmpty && !isPointSampling)
            ? D3D12FrameRenderer.ComputeMipmapTextures(frame, surfaceStyles)
            : [];
        var autoEmissive = frame.Options?.AutoEmissive ?? frame.Options?.ModernV2?.AutoEmissive;

        for (int i = 0; i < matCount; i++)
        {
            var mat = scene.Materials[i];
            var binding = frame.Surface.Materials[i];
            var flags = frame.Materials[i];
            var coreRole = coreRoles[i];
            bool isCharacter = MaterialSemanticClassifier.IsCharacterRole(coreRole);
            bool isStage = coreRole == MaterialSemanticRole.Stage || !isCharacter;
            bool isHair = MaterialSemanticClassifier.CastsHairOnFaceShadow(coreRole);
            bool isFace = coreRole == MaterialSemanticRole.Face;
            bool isEyeOverHair = pluginDraws?[i]?.Overrides?.EnableEyeOverHairStencil
                ?? MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(coreRole);

            // Classify opaque depth-write vs translucent consistently via OriginalStyleHelpers.ClassifyMaterialSurface.
            bool hasDiffuseTex = mat.DiffuseTexture >= 0 && mat.DiffuseTexture < texCount;
            var surfaceClass = OriginalStyleHelpers.ClassifyMaterialSurface(frame, i, coreRole);
            bool isTranslucent = surfaceClass.IsTranslucent;
            bool isAlphaTest = !isTranslucent && surfaceClass.IsAlphaTest;

            var gpuRole = (ModernV2SemanticRole)((byte)coreRole + 1);
            var semFlags = BuildSemanticFlags(coreRole, isTranslucent);

            bool hasSphereTex = binding.SphereTexture >= 0 && binding.SphereTexture < texCount;
            var matFlags = ModernV2MaterialFlags.None;
            // Sky reception follows the host's material assignment, independently of shading style.
            if (preparedSky?.Descriptor.IsCharacterMaterial(i, flags) ?? isCharacter)
                matFlags |= ModernV2MaterialFlags.SkyCharacter;
            if (hasDiffuseTex) matFlags |= ModernV2MaterialFlags.HasDiffuseTex;
            if (binding.SphereMode == OriginalSphereMode.Multiply && hasSphereTex) matFlags |= ModernV2MaterialFlags.SphereMultiply;
            if (binding.SphereMode == OriginalSphereMode.Add && hasSphereTex) matFlags |= ModernV2MaterialFlags.SphereAdd;
            if (binding.SphereMode == OriginalSphereMode.SubTexture && hasSphereTex && additionalUvBufSrv != uint.MaxValue)
            {
                // Forward parity (OriginalSubTextureShaders.cs): additive mode applies only with a diffuse texture; no-diffuse SubTexture always multiplies.
                if (binding.SubTextureAdditive && hasDiffuseTex)
                    matFlags |= ModernV2MaterialFlags.SubTextureAdd;
                else
                    matFlags |= ModernV2MaterialFlags.SubTextureMultiply;
            }
            if (flags.ReceiveSelfShadow) matFlags |= ModernV2MaterialFlags.ReceiveSelfShadow;
            if (flags.CastSelfShadow) matFlags |= ModernV2MaterialFlags.CastSelfShadow;
            if (flags.UseSceneLighting) matFlags |= ModernV2MaterialFlags.UseSceneLighting;
            if (flags.PhysicalStage) matFlags |= ModernV2MaterialFlags.PhysicalStage;
            if (mat.UseVertexColor && scene.VertexColors is not null) matFlags |= ModernV2MaterialFlags.HasVertexColor;
            if (isAlphaTest) matFlags |= ModernV2MaterialFlags.IsAlphaTest;
            if (isTranslucent) matFlags |= ModernV2MaterialFlags.IsTranslucent;
            if (!binding.TextureFactors.IsIdentity) matFlags |= ModernV2MaterialFlags.HasTextureMorph;
            if (flags.GiToonResponseOverride == RayGiToonResponse.PreservePaletteBands)
                matFlags |= ModernV2MaterialFlags.PreserveGiPaletteBands;
            else if (flags.GiToonResponseOverride == RayGiToonResponse.Continuous)
                matFlags |= ModernV2MaterialFlags.ForceContinuousGi;
            bool preserveDirectLightPalette = surfaceStyles?.EffectivePreserveDirectLightPalette(i, flags.PreserveDirectLightPalette)
                ?? flags.PreserveDirectLightPalette;
            if (preserveDirectLightPalette)
                matFlags |= ModernV2MaterialFlags.PreserveDirectLightPalette;
            var texFactors = binding.TextureFactors;
            Vector3 rawToonShadowBase = mat.ToonRamp?.ShadowColorOverride is { } shadowOverride
                ? (texFactors.Toon.IsIdentity
                    ? shadowOverride
                    : new Vector3(
                        shadowOverride.X * texFactors.Toon.Multiply.X + texFactors.Toon.Add.X,
                        shadowOverride.Y * texFactors.Toon.Multiply.Y + texFactors.Toon.Add.Y,
                        shadowOverride.Z * texFactors.Toon.Multiply.Z + texFactors.Toon.Add.Z))
                : OriginalStyleHelpers.ResolveTextureMorphToon(binding);
            if (HasOutOfDomainRgb(mat.Diffuse)
                || HasOutOfDomainRgb(rawToonShadowBase)
                || HasOutOfDomainRgb(texFactors.Diffuse.Multiply)
                || HasOutOfDomainRgb(texFactors.Diffuse.Add)
                || HasOutOfDomainRgb(texFactors.Toon.Multiply)
                || HasOutOfDomainRgb(texFactors.Toon.Add))
            {
                matFlags |= ModernV2MaterialFlags.OutOfDomainPalette;
            }

            var pdDraw = pluginDraws?[i];
            var pdOverride = pdDraw?.Overrides;

            bool matCharMips = charMips && (pdOverride?.EnableCharacterMipmaps ?? true);
            bool wantMips = !isPointSampling
                && hasDiffuseTex
                && (uint)mat.DiffuseTexture < (uint)allowedMips.Length
                && allowedMips[mat.DiffuseTexture]
                && (isStage || matCharMips);
            bool matNegMipBias = (pdOverride?.MipBias ?? featureOpts.CharacterMipBias) < -0.05f;
            uint diffSrv = hasDiffuseTex ? GetColorSrv(mat.DiffuseTexture, wantMips) : whiteSrv;
            uint toonSrv = GetToonRampSrv(mat, out bool hasToonRamp, out var resolvedToonTex);
            if (hasToonRamp) matFlags |= ModernV2MaterialFlags.HasToonTex | ModernV2MaterialFlags.UsePmxToonRampTex;
            // A shared slot may carry a real bitmap. Only the synthesized fallback
            // has no authored bands, UV transform or texture animation to preserve.
            if (mat.ToonRamp is { SourceKind: SceneToonSourceKind.CommonPreset,
                    UvTransform: null, ShadowColorOverride: null }
                && resolvedToonTex?.Kind == SceneTextureKind.IndexedProceduralToon && texFactors.Toon.IsIdentity)
                matFlags |= ModernV2MaterialFlags.GeneratedCommonToon;
            Vector4 toonUvTransform = ResolveToonUvTransform(mat, resolvedToonTex);
            uint sphereSrv = hasSphereTex
                ? GetColorSrv(
                    binding.SphereTexture,
                    wantMip: !isPointSampling
                        && binding.SphereMode == OriginalSphereMode.SubTexture
                        && (uint)binding.SphereTexture < (uint)allowedMips.Length
                        && allowedMips[binding.SphereTexture])
                : whiteSrv;

            // Optional FaceSDF texture from SurfaceStyleMap plugin bindings if present
            uint faceSdfSrv = uint.MaxValue;
            if (isFace && surfaceStyles?.GetPluginDraw(i) is { TextureBindings: { Count: > 0 } pBindings })
            {
                foreach (var tb in pBindings)
                {
                    if (tb.SceneTextureIndex >= 0 && tb.SceneTextureIndex < texCount
                        && scene.Textures[tb.SceneTextureIndex].Name.Contains("sdf", StringComparison.OrdinalIgnoreCase))
                    {
                        var sdfTex = textures.GetLinearDataTexture(scene.Textures[tb.SceneTextureIndex], generateMipmaps: false);
                        faceSdfSrv = bindless.AllocateTex2DSrv(sdfTex, Format.R8G8B8A8_UNorm);
                        matFlags |= ModernV2MaterialFlags.HasFaceSdfTex;
                        break;
                    }
                }
            }

            uint diffSampler = isPointSampling
                ? (uint)(isWrapSampling ? ModernV2SamplerSlot.PointWrap : ModernV2SamplerSlot.PointClamp)
                : (uint)ModernV2Bindless.SelectCharacterSampler(
                    anisoLevel, isWrapSampling, negativeMipBias: isCharacter && matNegMipBias);
            uint toonSampler = (uint)ModernV2SamplerSlot.LinearClamp;

            float stageLightResp = ComputeStageLightResponse(coreRole, isStage, surfaceStyles, i);

            float reactiveWeight = 0f;
            if (featureOpts.EnableExplicitReactiveMask)
            {
                if (isTranslucent) reactiveWeight = 0.80f;
                else if (isEyeOverHair) reactiveWeight = 0.65f;
                else if (isHair) reactiveWeight = 0.30f;
            }
            if (pdOverride?.ReactiveMaskWeight is { } rw)
                reactiveWeight = Math.Clamp(rw, 0f, 1f);

            float aoWeight = ApplyAoAndRimOverrides(coreRole, isCharacter, pdOverride, ref semFlags);
            bool isDoubleSided = binding.DrawsBothSides(flags, mat.Diffuse.W);
            bool isShadowDoubleSided = isDoubleSided || flags.ShadowDoubleSided;

            // Upload optional V2 plugin bindless textures [0..7] (SceneTextureIndex or InlineTexture) and ByteAddressBuffer constants/buffers.
            uint pTex0 = uint.MaxValue, pTex1 = uint.MaxValue, pTex2 = uint.MaxValue, pTex3 = uint.MaxValue;
            uint pTex4 = uint.MaxValue, pTex5 = uint.MaxValue, pTex6 = uint.MaxValue, pTex7 = uint.MaxValue;
            uint pluginTexCount = 0u;
            if (pdDraw?.Textures is { Count: > 0 } pTexSlots)
            {
                byte boundMask = 0;
                for (int t = 0; t < pTexSlots.Count; t++)
                {
                    var slot = pTexSlots[t];
                    if (slot.SlotIndex < 0 || slot.SlotIndex >= 8)
                        continue;
                    uint srv;
                    if (slot.InlineTexture is { } inlineTex)
                    {
                        var (gpuTex, texFmt) = textures.GetOrCreateInlineTexture(inlineTex, slot.IsLinearData, slot.GenerateMipmaps);
                        inlineTexSrvs ??= new Dictionary<ID3D12Resource, (Format Format, uint Srv)>(ReferenceEqualityComparer.Instance);
                        if (inlineTexSrvs.TryGetValue(gpuTex, out var cachedSrv) && cachedSrv.Format == texFmt)
                        {
                            srv = cachedSrv.Srv;
                        }
                        else
                        {
                            srv = bindless.AllocateTex2DSrv(gpuTex, texFmt);
                            inlineTexSrvs[gpuTex] = (texFmt, srv);
                        }
                    }
                    else if (slot.SceneTextureIndex >= 0 && slot.SceneTextureIndex < texCount)
                    {
                        srv = slot.IsLinearData
                            ? GetLinearDataSrv(slot.SceneTextureIndex, slot.GenerateMipmaps)
                            : GetColorSrv(slot.SceneTextureIndex, slot.GenerateMipmaps);
                    }
                    else
                    {
                        continue;
                    }
                    boundMask |= (byte)(1 << slot.SlotIndex);
                    switch (slot.SlotIndex)
                    {
                        case 0: pTex0 = srv; break;
                        case 1: pTex1 = srv; break;
                        case 2: pTex2 = srv; break;
                        case 3: pTex3 = srv; break;
                        case 4: pTex4 = srv; break;
                        case 5: pTex5 = srv; break;
                        case 6: pTex6 = srv; break;
                        case 7: pTex7 = srv; break;
                    }
                }
                pluginTexCount = (uint)System.Numerics.BitOperations.PopCount(boundMask);
            }

            uint pBuf0 = uint.MaxValue, pBuf1 = uint.MaxValue, pBuf2 = uint.MaxValue, pBuf3 = uint.MaxValue;
            ModernV2GeometryInputs matGeomInputs =
                (pdDraw?.SurfaceShader?.GeometryInputs ?? ModernV2GeometryInputs.None)
                | (pdDraw?.OutlineShader?.GeometryInputs ?? ModernV2GeometryInputs.None);
            uint matRawRadialSeedsSrv = uint.MaxValue;
            if (pdDraw?.Buffers is { Count: > 0 } pBufSlots)
            {
                for (int b = 0; b < pBufSlots.Count; b++)
                {
                    var bSlot = pBufSlots[b];
                    if (bSlot.SlotIndex < 0 || bSlot.SlotIndex >= 4)
                        continue;
                    uint bSrv = ResolvePluginBufferSrv(scene, i, bSlot, bindless, EnsureRawRadialSeedsSrv);
                    if (bSlot.Kind == ModernV2PluginBufferKind.RawRadialSeeds && matRawRadialSeedsSrv == uint.MaxValue)
                        matRawRadialSeedsSrv = bSrv;
                    switch (bSlot.SlotIndex)
                    {
                        case 0: pBuf0 = bSrv; break;
                        case 1: pBuf1 = bSrv; break;
                        case 2: pBuf2 = bSrv; break;
                        case 3: pBuf3 = bSrv; break;
                    }
                }
            }
            if (matRawRadialSeedsSrv == uint.MaxValue && (matGeomInputs & ModernV2GeometryInputs.RawRadialSeeds) != 0)
                matRawRadialSeedsSrv = EnsureRawRadialSeedsSrv();
            uint pluginBufSrv = uint.MaxValue;
            uint pluginBufBytes = 0u;
            if (coalescedPluginConstGpu is not null && pluginSliceLengths is not null && pluginSliceLengths[i] > 0)
            {
                int sliceLen = pluginSliceLengths[i];
                int sliceOffset = pluginSliceOffsets![i];
                pluginBufSrv = bindless.AllocateRawBufferSrv(coalescedPluginConstGpu, (ulong)sliceLen, (ulong)sliceOffset);
                pluginBufBytes = (uint)sliceLen;
            }

            if (flags.CharacterOutlineStyle?.Color is not null || (!flags.SurfaceEnabled && !hasDiffuseTex && flags.CharacterOutlineStyle is null))
                matFlags |= ModernV2MaterialFlags.ExplicitOutlineColor;

            bool matOutlineEligible = ComputeOutlineEligibility(
                frame, mat, flags, coreRole, i, outlineEnabled, excludePhysicalStage, isTranslucent, isEyeOverHair);

            uint matReceiverMask = frame.Lighting is not null
                ? frame.Lighting.ReceiverMask(flags.LightReceiverObjectId)
                : uint.MaxValue;
            uint matAutoCharMask = isCharacter && !flags.UseSceneLighting && !flags.PhysicalStage
                ? automaticCharacterLights
                : 0u;

            var (matFaceCenter, matFaceForward, matFaceRight) =
                faceBasisByGroup.GetValueOrDefault(groupKeyByMaterial[i], fallbackFaceBasis);

            byte charStencilId = charStencilIdByGroup.TryGetValue(groupKeyByMaterial[i], out var cid) ? cid : (byte)0;
            CharacterToonResponse? resolvedToonResponse = surfaceStyles?.EffectiveToonResponse(i, flags.CharacterToonResponse)
                ?? flags.CharacterToonResponse;
            var effStylizedShading = surfaceStyles?.EffectiveStylizedShading(i);
            bool hasStylizedLightControl = effStylizedShading is not null;
            float castShadowStrength = effStylizedShading is not null && float.IsFinite(effStylizedShading.CastShadowStrength)
                ? Math.Clamp(effStylizedShading.CastShadowStrength, 0f, 1f)
                : 1f;
            float faceLightStrength = effStylizedShading is not null && float.IsFinite(effStylizedShading.FaceLightStrength)
                ? Math.Clamp(effStylizedShading.FaceLightStrength, 0f, 1f)
                : 0f;
            Vector3? stylizedFaceLightDir = null;
            if (effStylizedShading is not null)
            {
                if (effStylizedShading.FaceLightDirection is { } explicitFaceDir && explicitFaceDir.LengthSquared() > 1e-8f)
                    stylizedFaceLightDir = Vector3.Normalize(explicitFaceDir);
                else
                    stylizedFaceLightDir = Vector3.Dot(matFaceForward, activeCameraForward) < 0f
                        ? matFaceForward
                        : -activeCameraForward;
            }

            resolvedMaterials.Add(new ModernV2ResolvedMaterial(
                Index: i,
                Material: mat,
                Binding: binding,
                Flags: flags,
                CoreRole: coreRole,
                GpuRole: gpuRole,
                SemanticFlags: semFlags,
                MaterialFlags: matFlags,
                IsCharacter: isCharacter,
                IsTranslucent: isTranslucent,
                IsDoubleSided: isDoubleSided,
                IsShadowDoubleSided: isShadowDoubleSided,
                EligibleForOutline: matOutlineEligible,
                ToonUvTransform: toonUvTransform,
                FaceCenterWorld: matFaceCenter,
                FaceForwardWorld: matFaceForward,
                FaceRightWorld: matFaceRight,
                DiffuseTexIdx: diffSrv,
                ToonTexIdx: toonSrv,
                SphereTexIdx: sphereSrv,
                FaceSdfTexIdx: faceSdfSrv,
                DiffuseSamplerIdx: diffSampler,
                ToonSamplerIdx: toonSampler,
                StageLightResponse: stageLightResp,
                ReactiveWeight: reactiveWeight,
                AoWeight: aoWeight,
                HairReceiveOverride: pdOverride?.HairOnFaceShadowReceiveStrength,
                SphereNormalOverride: pdOverride?.SphereNormalBlendStrength,
                RimWeightOverride: pdOverride?.RimMaskWeight,
                PluginSurfaceShader: pdDraw?.SurfaceShader,
                PluginOutlineShader: pdDraw?.OutlineShader,
                PluginTex0: new UInt4(pTex0, pTex1, pTex2, pTex3),
                PluginTex1: new UInt4(pTex4, pTex5, pTex6, pTex7),
                PluginBufferSrv: pluginBufSrv,
                PluginBufferBytes: pluginBufBytes,
                PluginTexCount: pluginTexCount,
                PluginFeatureFlags: pdDraw?.FeatureFlags ?? 0u,
                AmbientFeedbackScale: pdOverride?.AmbientFeedbackStrength ?? 1f,
                LightReceiverMask: matReceiverMask,
                AutoCharacterLightMask: matAutoCharMask,
                CharacterStencilId: charStencilId,
                PluginBufferIndices: new UInt4(pBuf0, pBuf1, pBuf2, pBuf3),
                RawRadialSeedsSrv: matRawRadialSeedsSrv,
                PluginGeometryInputs: matGeomInputs,
                EffectiveEmission: AutoEmissiveMath.ResolveEffectiveEmission(mat, autoEmissive),
                ToonResponse: resolvedToonResponse,
                CastShadowStrength: castShadowStrength,
                FaceLightStrength: faceLightStrength,
                StylizedFaceLightDirection: stylizedFaceLightDir,
                HasStylizedLightControl: hasStylizedLightControl,
                SurfacePbr: MaterialSemanticClassifier.InferSurfaceProperties(
                    mat,
                    coreRole,
                    hasAddSphereMap: (matFlags & ModernV2MaterialFlags.SphereAdd) != 0,
                    hasMultiplySphereMap: (matFlags & ModernV2MaterialFlags.SphereMultiply) != 0,
                    hasExplicitRole: HasExplicitUserRole(flags, surfaceStyles, i)
                        || (!IsStageFlagged(flags) && pdOverride?.SemanticRole is not null))));

            if (flags.CastGroundShadow && mat.IndexCount > 0 && !(excludePhysicalStage && flags.PhysicalStage))
                groundShadowDraws.Add(i);

            bool skipPoint98Shadow = mat.Diffuse.W == 0.98f;
            if (flags.CastSelfShadow && mat.IndexCount > 0 && !skipPoint98Shadow)
            {
                csmCasters.Add(i);
                if (isCharacter && !(excludePhysicalStage && flags.PhysicalStage))
                    pcsmCasters.Add(i);
            }
            if (flags.CastSelfShadow && mat.IndexCount > 0 && !skipPoint98Shadow
                && coreRole != MaterialSemanticRole.Translucent && mat.Diffuse.W >= 0.5f)
                nativeShadowCasters.Add(i);

            if (mat.IndexCount <= 0 || (excludePhysicalStage && flags.PhysicalStage))
                continue;

            if (enableFrustumCulling && cachedSurfaceBounds is not null
                && !OriginalFrustumVisibility.IsPotentiallyVisible(cachedSurfaceBounds[i], scene.World, cullingViewProj))
            {
                continue;
            }

            if (matOutlineEligible)
                outlineDraws.Add(i);

            if (!flags.SurfaceEnabled)
                continue;

            if (isHair)
                hairDepthDraws.Add(i);

            if (isTranslucent)
            {
                translucentDraws.Add(i);
            }
            else
            {
                opaqueDraws.Add(i);
            }
            if (isEyeOverHair && charStencilId != 0)
                eyeOverHairDraws.Add(i);
        }

        // The hull is the only built-in consumer of outline weights and smoothed normals.
        // Defer packing until after culling; vertex colors and explicitly requested plugin streams
        // remain available independently of outline visibility.
        ID3D12Resource? vertexExtrasBuffer = null;
        bool hasSmoothNormals = false;
        bool needsSmoothOutline = outlineDraws.Count > 0 && featureOpts.EnableSmoothNormalOutline;
        bool needsOutlineWeights = outlineDraws.Count > 0 && frame.Outline?.StaticView.Vertices is { Count: > 0 };
        if (!scene.IsEmpty && (needsSmoothOutline || needsOutlineWeights || scene.VertexColors is not null || pluginNeedsExtras))
        {
            vertexExtrasBuffer = GetOrUploadVertexExtras(scene, frame,
                needsSmoothOutline || pluginNeedsSmoothNormals, out hasSmoothNormals);
        }
        if (hasSmoothNormals)
        {
            for (int i = 0; i < resolvedMaterials.Count; i++)
            {
                var material = resolvedMaterials[i];
                var flags = material.MaterialFlags | ModernV2MaterialFlags.HasSmoothNormalStream;
                if (needsSmoothOutline && pluginDraws?[i]?.Overrides?.UseSmoothNormalOutline != false)
                    flags |= ModernV2MaterialFlags.UseSmoothNormalOutline;
                material.MaterialFlags = flags;
            }
        }

        // R1.1: Sort translucent triangles back-to-front by centroid view depth whenever translucentDraws.Count >= 1,
        // compacting adjacent same-MaterialIndex triangles into contiguous runs and only building a custom IB on split/reorder.
        IReadOnlyList<ModernV2TranslucentDraw> translucentDrawRuns = [];
        uint[]? translucentSortedIndices = null;
        uint[]? translucentSortedPrimitiveIds = null;
        bool translucentNeedsCustomIb = false;
        ModernV2TransparencyPlan? transparencyPlan = null;
        if (transparentSamples > 0 && translucentDraws.Count > 1 && !scene.IsEmpty
            && (frame.Options?.BlendMode ?? OriginalAlphaBlendMode.Normal) == OriginalAlphaBlendMode.Normal)
            transparencyPlan = PlanTransparency(scene, translucentDraws,
                cameraViewProjection ?? activeCamera.ViewProjection(renderWidth, renderHeight), renderWidth, renderHeight, transparentSamples);
        if (transparencyPlan is null && translucentDraws.Count >= 1 && !scene.IsEmpty)
        {
            BuildSortedTranslucentDraws(
                scene,
                activeCamera,
                translucentDraws,
                out translucentDrawRuns,
                out translucentSortedIndices,
                out translucentSortedPrimitiveIds,
                out translucentNeedsCustomIb);
        }

        // Fit M3 Per-Character Shadow Map (PCSM) around character materials ONLY (cached bounds on steady-state frames)
        PerCharacterShadowResult? pcsm = null;
        if (shadowOpts.EnablePerCharacterShadow && pcsmCasters.Count > 0 && !scene.IsEmpty)
        {
            try
            {
                if (TryGetCachedMaterialBounds(scene, pcsmCasters, out var pcsmMin, out var pcsmMax))
                {
                    float backExt = MathF.Max((pcsmMax.Y - pcsmMin.Y) * 2.2f, 25f);
                    pcsm = PerCharacterShadowProjection.FitFromWorldBounds(
                        pcsmMin, pcsmMax, scene.LightDirection, shadowOpts.PerCharacterShadowResolution, 0.05f, scene.World,
                        receiverBackExtension: backExt);
                }
            }
            catch
            {
                pcsm = null;
            }
        }

        // Fit M3 Decoupled 2-3 Cascade Scene CSM (cached full-scene bounds avoid rescanning large stages every frame)
        SceneCsmResult? csm = null;
        if (shadowOpts.EnableSceneCsm && csmCasters.Count > 0 && !scene.IsEmpty)
        {
            try
            {
                var camera = frame.Options?.CameraOverride ?? scene.Camera;
                Vector3? casterMin = null, casterMax = null;
                if (TryGetCachedFullSceneBounds(scene, out var fullMin, out var fullMax))
                {
                    casterMin = fullMin;
                    casterMax = fullMax;
                }
                csm = SceneCsmProjection.Fit(
                    camera, renderWidth, renderHeight, scene.LightDirection,
                    cascadeCount: shadowOpts.SceneCsmCascadeCount,
                    shadowResolution: shadowOpts.SceneCsmResolution,
                    maxDistance: shadowOpts.SceneCsmMaxDistance,
                    splitLambda: shadowOpts.SceneCsmSplitLambda,
                    sceneCasterBoundsMin: casterMin,
                    sceneCasterBoundsMax: casterMax,
                    sceneWorld: scene.World);
            }
            catch
            {
                csm = null;
            }
        }

        // Compute low-frequency chromatic ambient tint from Sky + Scene Lighting.
        // Preserves chromatic sky mood while ensuring readable outdoor/dusk shadow fill (~0.24..0.34 linear)
        // and allowing dark indoor scenes to converge smoothly down to DarkSceneAmbientFloor.
        Vector3 profileLight = SanitizeFiniteNonNegative(frame.Surface.Profile.LightAmbient);
        float profilePeak = MathF.Max(profileLight.X, MathF.Max(profileLight.Y, profileLight.Z));
        float dayScale = Math.Clamp(profilePeak / 0.602f, 0f, 1.5f);
        float rawEnvStrength = frame.Lighting is { Settings: { } ls } && float.IsFinite(ls.EnvironmentStrength)
            ? ls.EnvironmentStrength
            : 1.0f;
        float envStrength = Math.Clamp(rawEnvStrength, 0f, SceneLightingSettings.MaxEnvironmentStrength);
        float darkFloor = Math.Clamp(lightOpts.DarkSceneAmbientFloor, 0f, 0.5f);

        // Resolve the no-sky palette once. A stage-only sky must not change
        // any character pass, including silhouette and screen-space shading.
        Vector3 outdoorFloor = new Vector3(0.24f, 0.27f, 0.34f) * MathF.Min(dayScale, 1.25f);
        float sceneFill = frame.Lighting is { Settings: { } } ? envStrength : 0f;
        var baselineTint = Vector3.Max(Vector3.Max(D3D12ColorSpace.SrgbToLinear(profileLight), outdoorFloor), new Vector3(darkFloor))
            + new Vector3(sceneFill);
        Vector3 skyTint = baselineTint;
        Vector3 groundTint = skyTint * 0.65f;
        float skyIntensity = sceneFill;
        Vector3 linearSkyTint = Vector3.One;
        if (preparedSky is not null)
        {
            float rawSkyIntensity = float.IsFinite(preparedSky.Descriptor.Intensity)
                ? MathF.Max(preparedSky.Descriptor.Intensity, 0f)
                : 1.0f;
            float skyActivity = Math.Clamp(rawSkyIntensity, 0f, 2f);
            float targetMinLuma = 0.26f * MathF.Max(dayScale, skyActivity * 0.75f) * MathF.Min(skyActivity, 1.25f) * envStrength;
            targetMinLuma = Math.Clamp(targetMinLuma, darkFloor, MathF.Max(0.34f, darkFloor));

            linearSkyTint = preparedSky.Descriptor.LinearAmbientTint;
            if (preparedSky.Descriptor.AmbientTint is null)
            {
                // Keep default neutral sky fill at the readable ambient floor (~0.26..0.34 linear) while respecting envStrength == 0.
                skyTint = new Vector3(targetMinLuma);
            }
            else
            {
                Vector3 rawSky = linearSkyTint * rawSkyIntensity * envStrength;
                float rawLuma = Vector3.Dot(rawSky, new Vector3(0.2126f, 0.7152f, 0.0722f));
                if (rawLuma < targetMinLuma && rawLuma > 1e-4f)
                {
                    Vector3 normalizedChroma = rawSky / rawLuma;
                    Vector3 safeChroma = Vector3.Lerp(Vector3.One, Vector3.Clamp(normalizedChroma, new Vector3(0.45f), new Vector3(1.65f)), 0.70f);
                    skyTint = safeChroma * targetMinLuma;
                }
                else
                {
                    skyTint = Vector3.Max(rawSky, new Vector3(darkFloor));
                }
            }
            groundTint = skyTint * 0.58f;
            skyIntensity = rawSkyIntensity;
        }

        bool allowCharacterSky = preparedSky?.Descriptor.AllowCharacterDiffuseAmbient ?? true;
        bool hasExplicitSkyOrEnvFill = preparedSky is not null || (frame.Lighting is { Settings.EnvironmentStrength: > 1e-6f });

        return new ModernV2PreparedScene
        {
            Materials = resolvedMaterials,
            PcsmCasters = pcsmCasters,
            CsmCasters = csmCasters,
            HairDepthDraws = hairDepthDraws,
            OpaqueDraws = opaqueDraws,
            EyeOverHairDraws = eyeOverHairDraws,
            OutlineDraws = outlineDraws,
            TranslucentDraws = translucentDraws,
            TranslucentDrawRuns = translucentDrawRuns,
            TranslucentSortedIndices = translucentSortedIndices,
            TranslucentSortedPrimitiveIds = translucentSortedPrimitiveIds,
            TranslucentNeedsCustomIndexBuffer = translucentNeedsCustomIb,
            TransparencyPlan = transparencyPlan,
            GroundShadowDraws = groundShadowDraws,
            Pcsm = pcsm,
            Csm = csm,
            VertexExtrasBuffer = vertexExtrasBuffer,
            HasSmoothNormals = hasSmoothNormals,
            AdditionalUvBufferSrv = additionalUvBufSrv,
            RawRadialSeedsBufferSrv = rawRadialSeedsBufSrv,
            NativeLightsBufferSrv = nativeLightsSrv,
            NativeLightCount = nativeLightCount,
            NativeLightGpuCount = nativeLightGpuCount,
            NativeShadowAtlasLayout = nativeShadowLayout,
            NativeShadowFaces = nativeShadowFacesScratch.Count > 0 ? nativeShadowFacesScratch.ToArray() : [],
            NativeShadowCasters = nativeShadowCasters,
            NativeShadowMatricesBufferSrv = nativeShadowMatricesSrv,
            HasPhysicalStage = hasPhysicalStage,
            CharacterAmbient = allowCharacterSky ? new(skyTint, skyIntensity) : new(baselineTint, sceneFill),
            AmbientSkyTintLinear = skyTint,
            AmbientGroundTintLinear = groundTint,
            SkyIntensity = skyIntensity,
            SkyTint = linearSkyTint,
            SkyRotationRadians = preparedSky?.Descriptor.RotationRadians ?? 0f,
            WhiteTexSrv = whiteSrv,
            FlatNormalTexSrv = flatNormalSrv,
            SkyIrradianceCubeSrv = skyIrrSrv,
            SkyRadianceCubeSrv = skyRadSrv,
            SkyPrefilterCubeSrv = skyPrefilterSrv,
            SkyPrefilterMaxMip = skyPrefilterMaxMip,
            AllowCharacterSkyDiffuseAmbient = allowCharacterSky,
            HasExplicitSkyOrEnvFill = hasExplicitSkyOrEnvFill,
        };
    }

    internal static uint PackContributingNativeLights(
        SceneLightingSnapshot? lighting,
        List<ModernV2NativeLightGpu> scratch)
        => PackContributingNativeLights(lighting, scene: null, scratch, out _, shadowMatrices: null, shadowFaces: null);

    internal static uint PackContributingNativeLights(
        SceneLightingSnapshot? lighting,
        SceneSnapshot? scene,
        List<ModernV2NativeLightGpu> scratch,
        List<Matrix4x4>? shadowMatrices,
        List<ModernV2NativeShadowFace>? shadowFaces)
        => PackContributingNativeLights(lighting, scene, scratch, out _, shadowMatrices, shadowFaces);

    internal static uint PackContributingNativeLights(
        SceneLightingSnapshot? lighting,
        SceneSnapshot? scene,
        List<ModernV2NativeLightGpu> scratch,
        out uint logicalLightCount,
        List<Matrix4x4>? shadowMatrices,
        List<ModernV2NativeShadowFace>? shadowFaces)
    {
        scratch.Clear();
        shadowMatrices?.Clear();
        shadowFaces?.Clear();
        logicalLightCount = 0u;
        if (lighting is not { EffectiveLights.Count: > 0 })
            return 0u;

        var layout = (scene is not null && !scene.IsEmpty && shadowMatrices is not null && shadowFaces is not null)
            ? NativeLightShadowAtlasLayout.Create(lighting)
            : default;
        int atlasTile = 0;
        uint automaticCharacterLights = 0u;
        int logicalIndex = 0;
        foreach (var l in lighting.EffectiveLights)
        {
            if (!NativeLightShadowAtlasLayout.Contributes(l)) continue;
            if (logicalIndex >= SceneLightingSnapshot.MaxActiveLights) break;

            NativeAreaLight.Validate(l);
            bool isAutoChar = l.Receivers?.Mode == SceneLightReceiverMode.StageAndCharacters;
            if (isAutoChar)
                automaticCharacterLights |= 1u << logicalIndex;

            var dir = NativeLightShadowProjection.Direction(l);
            if (!float.IsFinite(dir.X) || !float.IsFinite(dir.Y) || !float.IsFinite(dir.Z) || dir.LengthSquared() < 1e-6f)
                dir = -Vector3.UnitZ;
            float renderIntensity = SceneLightFalloff.RenderIntensity(l);
            if (!float.IsFinite(renderIntensity) || renderIntensity < 0f)
                renderIntensity = 0f;
            float range = float.IsFinite(l.Range) ? MathF.Max(l.Range, 0.01f) : 10f;
            Vector3 linearColor = SanitizeFiniteNonNegative(l.Color);

            int baseMatrixIndex = -1;
            int baseAtlasTile = 0;
            float worldBias = 0f;
            if (l.CastShadows && layout.FaceCount > 0 && scene is not null && !scene.IsEmpty && shadowMatrices is not null && shadowFaces is not null)
            {
                var projections = NativeLightShadowProjection.Create(scene, l);
                if (projections.Length > 0)
                {
                    baseMatrixIndex = shadowMatrices.Count;
                    baseAtlasTile = atlasTile;
                    if (l.Kind == SceneLightKind.Directional)
                    {
                        var p0 = projections[0];
                        worldBias = 0.00015f / MathF.Sqrt(p0.M11 * p0.M11 + p0.M21 * p0.M21 + p0.M31 * p0.M31);
                    }
                    else
                    {
                        worldBias = MathF.Max(range * 0.00015f, 0.0001f);
                    }

                    bool area = l.Kind == SceneLightKind.Area;
                    int tileSize = area ? NativeLightShadowAtlasLayout.TileSize / 2 : NativeLightShadowAtlasLayout.TileSize;
                    for (int face = 0; face < projections.Length; face++)
                    {
                        shadowMatrices.Add(projections[face]);
                        int cell = area ? baseAtlasTile + (face % 6) : baseAtlasTile + face;
                        var (x, y) = layout.TileOrigin(cell);
                        if (area)
                        {
                            int sample = face / 6;
                            x += (sample & 1) * tileSize;
                            y += (sample >> 1) * tileSize;
                        }
                        shadowFaces.Add(new ModernV2NativeShadowFace(baseMatrixIndex + face, x, y, tileSize, projections[face]));
                    }
                    atlasTile += area ? projections.Length / NativeAreaLight.Samples : projections.Length;
                }
            }

            if (l.Kind == SceneLightKind.Area)
            {
                float sampleIntensity = renderIntensity / NativeAreaLight.Samples;
                for (int s = 0; s < NativeAreaLight.Samples; s++)
                {
                    int sampleMatrixBase = baseMatrixIndex >= 0 ? baseMatrixIndex + s * 6 : -1;
                    scratch.Add(new ModernV2NativeLightGpu
                    {
                        PositionAndKind = new Vector4(NativeAreaLight.SamplePosition(l, s), 3f),
                        DirectionAndRange = new Vector4(dir, range),
                        ColorAndIntensity = new Vector4(linearColor, sampleIntensity),
                        ConeAndFlags = new Vector4(0f, 0f, logicalIndex, isAutoChar ? 1f : 0f),
                        ShadowMeta = sampleMatrixBase >= 0 ? new Vector4(sampleMatrixBase, baseAtlasTile, worldBias, s) : new Vector4(-1f, 0f, 0f, 0f),
                    });
                }
            }
            else
            {
                Vector3 pos = float.IsFinite(l.Position.X) && float.IsFinite(l.Position.Y) && float.IsFinite(l.Position.Z)
                    ? l.Position
                    : Vector3.Zero;
                float innerCos = 0f;
                float outerCos = 0f;
                if (l.Kind == SceneLightKind.Spot)
                {
                    float outerRad = float.IsFinite(l.OuterConeRadians)
                        ? Math.Clamp(l.OuterConeRadians, 1e-4f, MathF.PI * 0.5f)
                        : 0.7f;
                    float innerRad = float.IsFinite(l.InnerConeRadians)
                        ? Math.Clamp(l.InnerConeRadians, 0f, outerRad)
                        : MathF.Min(0.35f, outerRad);
                    innerCos = MathF.Cos(innerRad);
                    outerCos = MathF.Cos(outerRad);
                }
                float kind = l.Kind switch
                {
                    SceneLightKind.Directional => 0f,
                    SceneLightKind.Point => 1f,
                    SceneLightKind.Spot => 2f,
                    _ => 1f,
                };
                scratch.Add(new ModernV2NativeLightGpu
                {
                    PositionAndKind = new Vector4(pos, kind),
                    DirectionAndRange = new Vector4(dir, range),
                    ColorAndIntensity = new Vector4(linearColor, renderIntensity),
                    ConeAndFlags = new Vector4(innerCos, outerCos, logicalIndex, isAutoChar ? 1f : 0f),
                    ShadowMeta = baseMatrixIndex >= 0 ? new Vector4(baseMatrixIndex, baseAtlasTile, worldBias, 0f) : new Vector4(-1f, 0f, 0f, 0f),
                });
            }

            logicalIndex++;
        }

        logicalLightCount = (uint)logicalIndex;
        return automaticCharacterLights;
    }

    internal static ModernV2SemanticFlags BuildSemanticFlags(MaterialSemanticRole coreRole, bool isTranslucent)
    {
        bool isCharacter = MaterialSemanticClassifier.IsCharacterRole(coreRole);
        bool isHair = MaterialSemanticClassifier.CastsHairOnFaceShadow(coreRole);
        bool isFace = coreRole == MaterialSemanticRole.Face;
        bool isFacialDetail = MaterialSemanticClassifier.IsFacialDetailRole(coreRole);

        var semFlags = ModernV2SemanticFlags.None;
        if (isCharacter) semFlags |= ModernV2SemanticFlags.IsCharacter;
        if (MaterialSemanticClassifier.SuppressesSsao(coreRole)) semFlags |= ModernV2SemanticFlags.ShieldSsao;
        if (MaterialSemanticClassifier.ReceivesDepthRim(coreRole)) semFlags |= ModernV2SemanticFlags.AllowRimLight;
        if (!isFace && !isFacialDetail) semFlags |= ModernV2SemanticFlags.AllowContactShadow;
        if (isTranslucent) semFlags |= ModernV2SemanticFlags.IsTranslucent;
        if (isHair) semFlags |= ModernV2SemanticFlags.IsHair;
        if (isFace || isFacialDetail) semFlags |= ModernV2SemanticFlags.IsFaceOrEye;
        return semFlags;
    }

    internal static bool IsStageFlagged(OriginalFrameMaterialFlags flags)
        => flags is { UseSceneLighting: true } or { PhysicalStage: true } or { GiToonResponseOverride: RayGiToonResponse.Continuous };

    internal static bool HasExplicitUserRole(
        OriginalFrameMaterialFlags flags, D3D12SurfaceStyleMap? surfaceStyles, int index)
        => flags.SemanticRole.HasValue
            || (surfaceStyles?.CharacterMaterials is { } cmList
                && (uint)index < (uint)cmList.Count
                && cmList[index].HasExplicitRole);

    internal static MaterialSemanticRole ResolveEffectiveSemanticRole(
        SceneMaterial mat,
        OriginalFrameMaterialFlags flags,
        D3D12SurfaceStyleMap? surfaceStyles,
        int index,
        IModernV2PluginStyleProvider? pluginStyles,
        out ModernV2PluginMaterialDrawData? pluginDraw)
    {
        var baseRole = ResolveSemanticRole(mat, flags, surfaceStyles, index);
        pluginDraw = pluginStyles?.ResolveMaterial(index, baseRole);
        if (!HasExplicitUserRole(flags, surfaceStyles, index)
            && !IsStageFlagged(flags)
            && pluginDraw?.Overrides?.SemanticRole is { } overrideRole)
        {
            return overrideRole;
        }
        return baseRole;
    }

    /// <summary>Runs the CPU-only Modern V2 semantic analysis across all frame materials without requiring a GPU device.</summary>
    internal static IReadOnlyList<ModernV2MaterialAnalysis> Analyze(
        OriginalFrameScene frame,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        IModernV2PluginStyleProvider? pluginStyles = null,
        bool excludePhysicalStage = false)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var scene = frame.Surface.Snapshot;
        int matCount = scene.Materials.Count;
        int texCount = scene.Textures.Count;
        bool outlineEnabled = frame.Outline is not null && frame.OutlineOptions is { Eligible: true, ModelWidth: > 0f };
        var effectivePlugins = pluginStyles ?? surfaceStyles?.V2PluginStylesOverride;
        var results = new ModernV2MaterialAnalysis[matCount];

        for (int i = 0; i < matCount; i++)
        {
            var mat = scene.Materials[i];
            var binding = frame.Surface.Materials[i];
            var flags = frame.Materials[i];
            var coreRole = ResolveEffectiveSemanticRole(mat, flags, surfaceStyles, i, effectivePlugins, out var pdDraw);
            var pdOverride = pdDraw?.Overrides;

            bool isCharacter = MaterialSemanticClassifier.IsCharacterRole(coreRole);
            bool isStage = coreRole == MaterialSemanticRole.Stage || !isCharacter;
            bool isHair = MaterialSemanticClassifier.CastsHairOnFaceShadow(coreRole);
            bool isFace = coreRole == MaterialSemanticRole.Face;
            bool isEyeOverHair = pdOverride?.EnableEyeOverHairStencil
                ?? MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(coreRole);

            var surfaceClass = OriginalStyleHelpers.ClassifyMaterialSurface(frame, i, coreRole);
            bool isTranslucent = surfaceClass.IsTranslucent;
            bool isAlphaTest = !isTranslucent && surfaceClass.IsAlphaTest;

            var semFlags = BuildSemanticFlags(coreRole, isTranslucent);
            float aoWeight = ApplyAoAndRimOverrides(coreRole, isCharacter, pdOverride, ref semFlags);
            float stageLightResp = ComputeStageLightResponse(coreRole, isStage, surfaceStyles, i);
            bool outlineEligible = ComputeOutlineEligibility(
                frame, mat, flags, coreRole, i, outlineEnabled, excludePhysicalStage, isTranslucent, isEyeOverHair);

            bool hasSphereTex = binding.SphereTexture >= 0 && binding.SphereTexture < texCount;
            bool hasAddSphere = binding.SphereMode == OriginalSphereMode.Add && hasSphereTex;
            bool hasMultiplySphere = binding.SphereMode == OriginalSphereMode.Multiply && hasSphereTex;
            var surfacePbr = MaterialSemanticClassifier.InferSurfaceProperties(
                mat,
                coreRole,
                hasAddSphereMap: hasAddSphere,
                hasMultiplySphereMap: hasMultiplySphere,
                hasExplicitRole: HasExplicitUserRole(flags, surfaceStyles, i)
                    || (!IsStageFlagged(flags) && pdOverride?.SemanticRole is not null));

            results[i] = new ModernV2MaterialAnalysis(
                Index: i,
                CoreRole: coreRole,
                SemanticFlags: semFlags,
                IsCharacter: isCharacter,
                IsStage: isStage,
                IsHair: isHair,
                IsFace: isFace,
                IsEyeOverHair: isEyeOverHair,
                IsTranslucent: isTranslucent,
                IsAlphaTest: isAlphaTest,
                EligibleForOutline: outlineEligible,
                AoWeight: aoWeight,
                StageLightResponse: stageLightResp,
                SurfacePbr: surfacePbr,
                PluginDraw: pdDraw);
        }

        return results;
    }

    private static float ComputeStageLightResponse(
        MaterialSemanticRole coreRole,
        bool isStage,
        D3D12SurfaceStyleMap? surfaceStyles,
        int index)
    {
        float stageLightResp = coreRole switch
        {
            MaterialSemanticRole.Eye => 0f,
            MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash => 0.25f,
            MaterialSemanticRole.Face => 0.45f,
            MaterialSemanticRole.Stage => 1.0f,
            _ => 0.85f,
        };
        if (!isStage && surfaceStyles is not null && (uint)index < (uint)surfaceStyles.CharacterMaterials.Count)
        {
            var cm = surfaceStyles.CharacterMaterials[index];
            if (!cm.InferStageLightRole && cm.Role != D3D12CharacterMaterialRole.Body)
            {
                float explicitRoleResp = cm.Role switch
                {
                    D3D12CharacterMaterialRole.Eye => 0f,
                    D3D12CharacterMaterialRole.Face => 0.12f,
                    _ => stageLightResp,
                };
                stageLightResp = MathF.Min(stageLightResp, explicitRoleResp);
            }
        }
        return stageLightResp;
    }

    private static float ApplyAoAndRimOverrides(
        MaterialSemanticRole coreRole,
        bool isCharacter,
        ModernV2PluginMaterialOverride? pdOverride,
        ref ModernV2SemanticFlags semFlags)
    {
        float aoWeight = pdOverride?.SsaoMaskWeight is { } aw
            ? Math.Clamp(aw, 0f, 1f)
            : (MaterialSemanticClassifier.SuppressesSsao(coreRole) ? 0f : (isCharacter ? 0.75f : 1.0f));
        if (aoWeight <= 0.001f)
            semFlags |= ModernV2SemanticFlags.ShieldSsao;
        if (pdOverride?.RimMaskWeight is { } rimW)
        {
            if (rimW > 0.001f) semFlags |= ModernV2SemanticFlags.AllowRimLight;
            else semFlags &= ~ModernV2SemanticFlags.AllowRimLight;
        }
        return aoWeight;
    }

    private static bool ComputeOutlineEligibility(
        OriginalFrameScene frame,
        SceneMaterial mat,
        OriginalFrameMaterialFlags flags,
        MaterialSemanticRole coreRole,
        int index,
        bool outlineEnabled,
        bool excludePhysicalStage,
        bool isTranslucent,
        bool isEyeOverHair)
    {
        bool eligible = outlineEnabled
            && !(excludePhysicalStage && flags.PhysicalStage)
            && !isTranslucent
            && !isEyeOverHair
            && !MaterialSemanticClassifier.IsFacialDetailRole(coreRole)
            && mat.Diffuse.W > 0.004f
            && flags.OutlineWidthScale > 0f
            && frame.Outline is not null
            && index < frame.Outline.Materials.Count
            && (flags.SurfaceEnabled || flags.CharacterOutlineStyle is not null || frame.Outline.Materials[index].DrawEnabled);
        if (eligible)
        {
            var resolvedEdge = CharacterOutlineMath.ResolveMaterial(frame.Outline!.Materials[index], flags.CharacterOutlineStyle);
            eligible = resolvedEdge.DrawEnabled && resolvedEdge.Width > 0f && resolvedEdge.Color.W > 0.001f;
        }
        return eligible;
    }

    internal static MaterialSemanticRole ResolveSemanticRole(
        SceneMaterial mat, OriginalFrameMaterialFlags flags, D3D12SurfaceStyleMap? surfaceStyles, int index)
    {
        if (flags.SemanticRole is { } explicitRole)
            return explicitRole;
        var charMat = surfaceStyles?.CharacterMaterials is { } charMats && (uint)index < (uint)charMats.Count
            ? charMats[index]
            : null;
        if (charMat is { HasExplicitRole: true })
        {
            return charMat.Role switch
            {
                D3D12CharacterMaterialRole.Face => MaterialSemanticRole.Face,
                D3D12CharacterMaterialRole.Eye => MaterialSemanticRole.Eye,
                D3D12CharacterMaterialRole.Hair => MaterialSemanticRole.Hair,
                D3D12CharacterMaterialRole.Body => MaterialSemanticRole.Body,
                _ => MaterialSemanticClassifier.Resolve(mat, flags),
            };
        }
        if (IsStageFlagged(flags))
            return MaterialSemanticRole.Stage;

        var classified = MaterialSemanticClassifier.Resolve(mat, flags);
        if (surfaceStyles is null ||
            ((uint)index < (uint)surfaceStyles.StyleIds.Count && surfaceStyles.IsDefaultStyle(index)))
        {
            return classified;
        }
        D3D12CharacterMaterialRole? styleRole = null;
        if (surfaceStyles.StylizedRoles is { } roles && (uint)index < (uint)roles.Count)
            styleRole = roles[index];
        else if (charMat is { InferStageLightRole: false })
            styleRole = charMat.Role;

        if (styleRole is { } resolvedStyleRole)
        {
            // Preserve finer Eyebrow/Eyelash semantics even when coarse V1 StylizedRoles groups brows under Face or lashes under Eye.
            if (classified is MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash
                && resolvedStyleRole is D3D12CharacterMaterialRole.Face or D3D12CharacterMaterialRole.Eye)
            {
                return classified;
            }
            if (resolvedStyleRole != D3D12CharacterMaterialRole.Body)
            {
                return resolvedStyleRole switch
                {
                    D3D12CharacterMaterialRole.Face => MaterialSemanticRole.Face,
                    D3D12CharacterMaterialRole.Eye => MaterialSemanticRole.Eye,
                    D3D12CharacterMaterialRole.Hair => MaterialSemanticRole.Hair,
                    _ => classified,
                };
            }
            // When style resolution explicitly downgraded a Face/Eye/Hair-named material to Body
            // (e.g. guessMaterialRoles=false or StarRail ModeBody/ModeLightmapRamp conservative fallback),
            // propagate Body instead of promoting it back via name guessing, while keeping Body sub-roles (Skin/Cloth/Metal/Translucent/Stage).
            if (classified is MaterialSemanticRole.Face or MaterialSemanticRole.Eye
                or MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash or MaterialSemanticRole.Hair)
            {
                return MaterialSemanticRole.Body;
            }
        }
        return classified;
    }

    private ID3D12Resource GetOrUploadDynamicRawBuffer(string stream, ReadOnlySpan<byte> payload)
        => cache.DynamicBuffer(stream, payload, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);

    private static bool SameMaterialRanges(IReadOnlyList<SceneMaterial> first, IReadOnlyList<SceneMaterial> second)
    {
        if (ReferenceEquals(first, second)) return true;
        if (first.Count != second.Count) return false;
        for (int i = 0; i < first.Count; i++)
            if (first[i].StartIndex != second[i].StartIndex || first[i].IndexCount != second[i].IndexCount)
                return false;
        return true;
    }

    private CachedSceneBounds GetOrCreateBoundsEntry(SceneSnapshot scene)
    {
        if (!sceneBoundsCache.TryGetValue(scene, out var entry))
        {
            entry = lastSceneBounds is { } mru
                && ReferenceEquals(mru.VertexRevision, scene.VertexRevision)
                && mru.World == scene.World
                && ReferenceEquals(mru.IndexStorage, scene.IndexStorageIdentity)
                && SameMaterialRanges(mru.Materials, scene.Materials)
                ? mru : new CachedSceneBounds(scene);
            sceneBoundsCache.Add(scene, entry);
        }
        lastSceneBounds = entry;
        return entry;
    }

    private static int ResolveMikkUvChannel(string? dataKey)
    {
        if (string.IsNullOrWhiteSpace(dataKey)) return 0;
        string key = dataKey.Trim();
        if (key.Equals("default", StringComparison.OrdinalIgnoreCase)) return 0;
        if (key.Length == 1 && key[0] is >= '0' and <= '4') return key[0] - '0';
        int uvIndex = key.LastIndexOf("uv", StringComparison.OrdinalIgnoreCase);
        if (uvIndex >= 0 && uvIndex + 3 == key.Length && key[uvIndex + 2] is >= '0' and <= '4')
            return key[uvIndex + 2] - '0';
        throw new ArgumentException($"Unsupported MikkTangentCorners DataKey '{dataKey}'. Expected empty or uv0..uv4.", nameof(dataKey));
    }

    private uint ResolvePluginBufferSrv(
        SceneSnapshot scene,
        int materialIndex,
        ModernV2PluginBufferSlot slot,
        ModernV2Bindless bindless,
        Func<uint> ensureRawRadialSeedsSrv)
    {
        const ResourceStates shaderRead = ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource;
        if (slot.Kind == ModernV2PluginBufferKind.MikkTangentCorners)
        {
            if (!slot.Data.IsEmpty)
                return UploadExplicit(
                    $"v2-plugin-mikk-raw-{materialIndex}-s{slot.SlotIndex}",
                    checked(scene.Materials[materialIndex].IndexCount * Unsafe.SizeOf<D3D12TangentCorner>()));
            int uvChannel = ResolveMikkUvChannel(slot.DataKey);
            var data = D3D12TangentCornerGeometry.Build(scene, materialIndex, uvChannel);
            if (data.Corners.IsEmpty)
                return uint.MaxValue;
            var cornerBytes = MemoryMarshal.AsBytes(data.Corners);
            var cornerGpu = cache.BufferByIdentity(
                $"v2-plugin-mikk-corners-{materialIndex}-s{slot.SlotIndex}-uv{uvChannel}",
                cornerBytes, shaderRead, data.Fingerprint);
            return bindless.AllocateRawBufferSrv(cornerGpu, (ulong)cornerBytes.Length);
        }

        if (slot.Kind == ModernV2PluginBufferKind.RawRadialSeeds)
        {
            if (!slot.Data.IsEmpty)
                return UploadExplicit(
                    $"v2-plugin-radial-raw-{materialIndex}-s{slot.SlotIndex}",
                    checked(scene.VertexCount * Unsafe.SizeOf<Vector3>()));
            return ensureRawRadialSeedsSrv();
        }

        if (!slot.Data.IsEmpty)
        {
            string identity = $"{slot.DataKey}:{slot.ElementStrideBytes}:{slot.ElementCount}:{Convert.ToHexString(SHA256.HashData(slot.Data.Span))}";
            var gpuBuf = cache.BufferByIdentity($"v2-plugin-struct:{slot.DataKey}", slot.Data.Span, shaderRead, identity);
            return bindless.AllocateRawBufferSrv(gpuBuf, (ulong)slot.Data.Length);
        }

        int byteCount = Math.Max(checked(slot.ElementStrideBytes * slot.ElementCount), 16);
        var zeroBuf = cache.BufferByIdentity(
            $"v2-plugin-struct:{slot.DataKey}",
            new byte[byteCount], shaderRead, $"{slot.DataKey}:zero:{byteCount}");
        return bindless.AllocateRawBufferSrv(zeroBuf, (ulong)byteCount);

        uint UploadExplicit(string stream, int expectedBytes)
        {
            var data = slot.Data.Span;
            if (data.Length != expectedBytes)
                throw new ArgumentException($"Material {materialIndex} buffer {slot.Kind} in slot {slot.SlotIndex} has {data.Length} bytes, expected {expectedBytes}.", nameof(slot));
            var identity = (slot.DataKey, data.Length, Convert.ToHexString(SHA256.HashData(data)));
            var resource = cache.BufferByIdentity(stream, data, shaderRead, identity);
            return bindless.AllocateRawBufferSrv(resource, (ulong)expectedBytes);
        }
    }

    private OriginalVisibilityBounds[] GetCachedSurfaceBounds(SceneSnapshot scene)
    {
        var entry = GetOrCreateBoundsEntry(scene);
        if (entry.HasSurfaceBounds && entry.SurfaceBounds is not null)
            return entry.SurfaceBounds;

        int matCount = scene.Materials.Count;
        var bounds = new OriginalVisibilityBounds[matCount];
        var unknown = new OriginalVisibilityBounds(new Vector3(float.NaN), new Vector3(float.NaN));

        if (!scene.HasDeferredDeformation)
        {
            var localBounds = OriginalFrustumVisibility.SurfaceMaterialBounds(scene);
            for (int m = 0; m < matCount; m++)
            {
                bounds[m] = localBounds[m];
            }
        }
        else
        {
            var staticView = scene.StaticVertexView;
            var ranges = scene.DeformationRanges;
            var indices = scene.Indices;
            for (int m = 0; m < matCount; m++)
            {
                var mat = scene.Materials[m];
                if (mat.IndexCount <= 0)
                {
                    bounds[m] = unknown;
                    continue;
                }
                bool hasDeferred = false;
                var min = new Vector3(float.PositiveInfinity);
                var max = new Vector3(float.NegativeInfinity);
                int end = Math.Min(mat.StartIndex + mat.IndexCount, indices.Length);
                for (int j = mat.StartIndex; j < end; j++)
                {
                    int vi = (int)indices[j];
                    if (FindDeformationRange(ranges, vi) >= 0)
                    {
                        hasDeferred = true;
                        break;
                    }
                    var p = staticView.GetVertex(vi).Position;
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
                bounds[m] = hasDeferred ? unknown : new OriginalVisibilityBounds(min, max);
            }
        }

        entry.SurfaceBounds = bounds;
        entry.HasSurfaceBounds = true;
        return bounds;
    }

    private ModernV2TransparencyPlan? PlanTransparency(SceneSnapshot scene, List<int> draws,
        Matrix4x4 viewProjection, int width, int height, int samples)
    {
        var localBounds = GetCachedSurfaceBounds(scene);
        var projection = scene.World * viewProjection;
        var indices = scene.Indices;
        var ranges = scene.DeformationRanges;
        var staticView = scene.StaticVertexView;
        var normalWorld = scene.HasDeferredDeformation && Matrix4x4.Invert(scene.World, out var inv)
            ? Matrix4x4.Transpose(inv) : scene.World;
        translucentPosedScratch.Clear();
        translucentBoundsScratch.Clear();
        bool crosses = false;
        foreach (int i in draws)
        {
            var local = localBounds[i];
            ModernV2TransparencyPlan.Bounds bounds;
            if (scene.HasDeferredDeformation && !PerCharacterShadowProjection.Finite(local.Minimum))
            {
                var min = new Vector3(float.PositiveInfinity);
                var max = new Vector3(float.NegativeInfinity);
                var mat = scene.Materials[i];
                for (int j = mat.StartIndex; j < mat.StartIndex + mat.IndexCount; j++)
                {
                    var p = PosedWorldPosition((int)indices[j]);
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
                bounds = ModernV2TransparencyPlan.Project(new OriginalVisibilityBounds(min, max), viewProjection, width, height);
            }
            else
                bounds = ModernV2TransparencyPlan.Project(local, projection, width, height);
            if (!crosses)
                foreach (var other in translucentBoundsScratch)
                    if (bounds.Overlaps(other)) { crosses = true; break; }
            translucentBoundsScratch.Add(bounds);
        }
        if (!crosses)
            return null;

        translucentCoverageScratch.Clear();
        Span<Vector3> corners = stackalloc Vector3[3];
        for (int d = 0; d < draws.Count; d++)
        {
            var mat = scene.Materials[draws[d]];
            bool posed = scene.HasDeferredDeformation && !PerCharacterShadowProjection.Finite(localBounds[draws[d]].Minimum);
            int end = mat.StartIndex + mat.IndexCount - 2;
            for (int j = mat.StartIndex; j < end; j += 3)
            {
                for (int k = 0; k < corners.Length; k++)
                    corners[k] = posed ? PosedWorldPosition((int)indices[j + k]) : staticView.GetVertex((int)indices[j + k]).Position;
                var projected = ModernV2TransparencyPlan.Project(corners, posed ? viewProjection : projection, width, height);
                if (!projected.Rect.IsEmpty)
                    translucentCoverageScratch.Add(new(projected.Rect, 1));
            }
        }

        return ModernV2TransparencyPlan.Create(width, height, samples, translucentCoverageScratch, translucentTileScratch);

        Vector3 PosedWorldPosition(int vertex)
        {
            if (!translucentPosedScratch.TryGetValue(vertex, out var p))
            {
                p = SkinDeferredVertexWorld(vertex, ranges, staticView, scene.World, normalWorld).Pos;
                translucentPosedScratch.Add(vertex, p);
            }
            return p;
        }
    }

    private void BuildSortedTranslucentDraws(
        SceneSnapshot scene,
        SceneCamera camera,
        List<int> translucentDraws,
        out IReadOnlyList<ModernV2TranslucentDraw> drawRuns,
        out uint[]? sortedIndices,
        out uint[]? sortedPrimitiveIds,
        out bool needsCustomIndexBuffer)
    {
        Vector3 camForward = SafeNormalizeOrZero(camera.Target - camera.Eye);
        if (camForward.LengthSquared() < 1e-6f)
            camForward = Vector3.UnitZ;

        var indices = scene.Indices;
        bool deferred = scene.HasDeferredDeformation;
        var ranges = deferred ? scene.DeformationRanges : [];
        var staticView = deferred ? scene.StaticVertexView : scene;
        Matrix4x4 normalWorld = deferred
            ? (Matrix4x4.Invert(scene.World, out var invW) ? Matrix4x4.Transpose(invW) : scene.World)
            : Matrix4x4.Identity;
        var posedPosCache = deferred ? translucentPosedScratch : null;
        posedPosCache?.Clear();

        Vector3 GetWorldPos(int vi)
        {
            if (posedPosCache is not null)
            {
                if (!posedPosCache.TryGetValue(vi, out var wp))
                {
                    wp = SkinDeferredVertexWorld(vi, ranges, staticView, scene.World, normalWorld).Pos;
                    posedPosCache[vi] = wp;
                }
                return wp;
            }
            return Vector3.Transform(scene.GetVertex(vi).Position, scene.World);
        }

        translucentTriScratch.Clear();
        for (int drawOrder = 0; drawOrder < translucentDraws.Count; drawOrder++)
        {
            int matIdx = translucentDraws[drawOrder];
            var mat = scene.Materials[matIdx];
            int end = Math.Min(mat.StartIndex + mat.IndexCount, indices.Length);
            int triOrdinal = 0;
            for (int i = mat.StartIndex; i + 2 < end; i += 3)
            {
                uint i0 = indices[i];
                uint i1 = indices[i + 1];
                uint i2 = indices[i + 2];
                Vector3 p0 = GetWorldPos((int)i0);
                Vector3 p1 = GetWorldPos((int)i1);
                Vector3 p2 = GetWorldPos((int)i2);
                Vector3 centroidWorld = (p0 + p1 + p2) * (1f / 3f);
                float depth = Vector3.Dot(centroidWorld - camera.Eye, camForward);
                if (!float.IsFinite(depth))
                    depth = 0f;
                translucentTriScratch.Add(new TranslucentTriSortEntry(matIdx, drawOrder, triOrdinal++, i0, i1, i2, depth));
            }
        }

        if (translucentTriScratch.Count == 0)
        {
            drawRuns = [];
            sortedIndices = null;
            sortedPrimitiveIds = null;
            needsCustomIndexBuffer = false;
            return;
        }

        translucentTriScratch.Sort(static (a, b) =>
        {
            int cmp = b.ViewDepth.CompareTo(a.ViewDepth); // Descending (farther first)
            if (cmp != 0) return cmp;
            cmp = a.MaterialDrawOrder.CompareTo(b.MaterialDrawOrder);
            if (cmp != 0) return cmp;
            return a.TriangleOrdinal.CompareTo(b.TriangleOrdinal);
        });

        translucentRunScratch.Clear();
        var seenMats = translucentSeenScratch;
        var uniqueOrderedMats = translucentOrderScratch;
        seenMats.Clear();
        uniqueOrderedMats.Clear();
        bool splitOrReordered = false;

        int runStartTri = 0;
        while (runStartTri < translucentTriScratch.Count)
        {
            int runMat = translucentTriScratch[runStartTri].MaterialIndex;
            if (!seenMats.Add(runMat))
                splitOrReordered = true;
            else
                uniqueOrderedMats.Add(runMat);

            int runEndTri = runStartTri + 1;
            while (runEndTri < translucentTriScratch.Count && translucentTriScratch[runEndTri].MaterialIndex == runMat)
                runEndTri++;

            int runTriCount = runEndTri - runStartTri;
            if (!splitOrReordered)
            {
                var mat = scene.Materials[runMat];
                int expectedTriCount = Math.Max(0, (Math.Min(mat.StartIndex + mat.IndexCount, indices.Length) - mat.StartIndex) / 3);
                if (runTriCount != expectedTriCount)
                {
                    splitOrReordered = true;
                }
                else
                {
                    for (int t = 0; t < runTriCount; t++)
                    {
                        if (translucentTriScratch[runStartTri + t].TriangleOrdinal != t)
                        {
                            splitOrReordered = true;
                            break;
                        }
                    }
                }
            }

            translucentRunScratch.Add(new ModernV2TranslucentDraw(runMat, runStartTri * 3, runTriCount * 3));
            runStartTri = runEndTri;
        }

        translucentDraws.Clear();
        translucentDraws.AddRange(uniqueOrderedMats);

        if (!splitOrReordered)
        {
            for (int r = 0; r < translucentRunScratch.Count; r++)
            {
                var run = translucentRunScratch[r];
                var mat = scene.Materials[run.MaterialIndex];
                translucentRunScratch[r] = new ModernV2TranslucentDraw(run.MaterialIndex, mat.StartIndex, mat.IndexCount);
            }
            drawRuns = CaptureTranslucentRuns();
            sortedIndices = null;
            sortedPrimitiveIds = null;
            needsCustomIndexBuffer = false;
            return;
        }

        int indexCount = checked(translucentTriScratch.Count * 3);
        bool sameOrdering = lastTranslucentIndices.Length == indexCount;
        for (int t = 0; sameOrdering && t < translucentTriScratch.Count; t++)
        {
            var tri = translucentTriScratch[t];
            int dst = t * 3;
            sameOrdering = lastTranslucentIndices[dst] == tri.I0
                && lastTranslucentIndices[dst + 1] == tri.I1 && lastTranslucentIndices[dst + 2] == tri.I2
                && lastTranslucentPrimitiveIds[t] == (uint)tri.TriangleOrdinal;
        }
        if (!sameOrdering)
        {
            lastTranslucentIndices = new uint[indexCount];
            lastTranslucentPrimitiveIds = new uint[translucentTriScratch.Count];
            for (int t = 0; t < translucentTriScratch.Count; t++)
            {
                var tri = translucentTriScratch[t];
                int dst = t * 3;
                lastTranslucentIndices[dst] = tri.I0;
                lastTranslucentIndices[dst + 1] = tri.I1;
                lastTranslucentIndices[dst + 2] = tri.I2;
                lastTranslucentPrimitiveIds[t] = (uint)tri.TriangleOrdinal;
            }
        }
        sortedIndices = lastTranslucentIndices;
        sortedPrimitiveIds = lastTranslucentPrimitiveIds;
        drawRuns = CaptureTranslucentRuns();
        needsCustomIndexBuffer = true;
    }

    private ModernV2TranslucentDraw[] CaptureTranslucentRuns()
    {
        var runs = CollectionsMarshal.AsSpan(translucentRunScratch);
        if (!runs.SequenceEqual(lastTranslucentRuns))
            lastTranslucentRuns = runs.ToArray();
        return lastTranslucentRuns;
    }

    private bool TryGetCachedFullSceneBounds(SceneSnapshot scene, out Vector3 worldMin, out Vector3 worldMax)
    {
        var entry = GetOrCreateBoundsEntry(scene);
        if (entry.HasFullBounds)
        {
            worldMin = entry.FullMin;
            worldMax = entry.FullMax;
            return true;
        }

        var (min, max) = ModernDirectionalShadowProjection.ComputeFullSceneWorldBounds(scene);
        if (PerCharacterShadowProjection.Finite(min) && PerCharacterShadowProjection.Finite(max)
            && min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z)
        {
            entry.FullMin = min;
            entry.FullMax = max;
            entry.HasFullBounds = true;
            worldMin = min;
            worldMax = max;
            return true;
        }
        worldMin = default;
        worldMax = default;
        return false;
    }

    private bool TryGetCachedMaterialBounds(SceneSnapshot scene, List<int> materialIndices, out Vector3 worldMin, out Vector3 worldMax)
    {
        var entry = GetOrCreateBoundsEntry(scene);
        var span = CollectionsMarshal.AsSpan(materialIndices);
        if (entry.LastMaterialBoundsKey is { } lastKey && span.SequenceEqual(lastKey))
        {
            worldMin = entry.LastMaterialBoundsValue.Min;
            worldMax = entry.LastMaterialBoundsValue.Max;
            return true;
        }

        var sortedKey = span.ToArray();
        Array.Sort(sortedKey);
        entry.MaterialWorldBounds ??= new Dictionary<int[], (Vector3 Min, Vector3 Max)>(IntArraySequenceComparer.Instance);
        if (entry.MaterialWorldBounds.TryGetValue(sortedKey, out var cached))
        {
            if (span.SequenceEqual(sortedKey))
            {
                entry.LastMaterialBoundsKey = sortedKey;
                entry.LastMaterialBoundsValue = cached;
            }
            worldMin = cached.Min;
            worldMax = cached.Max;
            return true;
        }

        if (PerCharacterShadowProjection.TryComputeMaterialWorldBounds(scene, materialIndices, out var min, out var max))
        {
            entry.MaterialWorldBounds[sortedKey] = (min, max);
            if (span.SequenceEqual(sortedKey))
            {
                entry.LastMaterialBoundsKey = sortedKey;
                entry.LastMaterialBoundsValue = (min, max);
            }
            worldMin = min;
            worldMax = max;
            return true;
        }
        worldMin = default;
        worldMax = default;
        return false;
    }

    private (Vector3 Center, Vector3 Forward, Vector3 Right) GetCachedFaceBasisWorld(SceneSnapshot scene, List<int> faceMatIndices)
    {
        if (faceMatIndices.Count == 0 || scene.IsEmpty)
            return ComputeFallbackFaceBasis(scene.World);

        if (scene.HasDeferredDeformation)
            return ComputeFaceBasisWorld(scene, faceMatIndices);

        var entry = GetOrCreateBoundsEntry(scene);
        var span = CollectionsMarshal.AsSpan(faceMatIndices);
        if (entry.HasFaceBasis && entry.FaceMaterialIndices is { } cachedIndices && span.SequenceEqual(cachedIndices))
            return (entry.FaceCenter, entry.FaceForward, entry.FaceRight);

        var basis = ComputeFaceBasisWorld(scene, faceMatIndices);
        entry.FaceCenter = basis.Center;
        entry.FaceForward = basis.Forward;
        entry.FaceRight = basis.Right;
        entry.FaceMaterialIndices = span.ToArray();
        entry.HasFaceBasis = true;
        return basis;
    }

    private static int FindMaterialDeformationRange(SceneSnapshot scene, SceneMaterial mat)
    {
        if (!scene.HasDeferredDeformation || scene.DeformationRanges.Count == 0 || mat.IndexCount <= 0 || mat.StartIndex >= scene.Indices.Length)
            return -1;
        return FindDeformationRange(scene.DeformationRanges, (int)scene.Indices[mat.StartIndex]);
    }

    private static int FindDeformationRange(IReadOnlyList<SceneDeformationRange> ranges, int vertex)
    {
        int lo = 0, hi = ranges.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            var r = ranges[mid];
            if (vertex < r.Start) hi = mid;
            else if (vertex >= r.Start + r.Count) lo = mid + 1;
            else return mid;
        }
        return -1;
    }

    private static (Vector3 Pos, Vector3 Normal) SkinDeferredVertexWorld(
        int vertex,
        IReadOnlyList<SceneDeformationRange> ranges,
        SceneSnapshot staticView,
        Matrix4x4 sceneWorld,
        Matrix4x4 sceneNormalWorld)
    {
        int rangeIdx = FindDeformationRange(ranges, vertex);
        if (rangeIdx < 0)
        {
            var sv = staticView.GetVertex(vertex);
            return (
                Vector3.Transform(sv.Position, sceneWorld),
                SafeNormalizeOrZero(Vector3.TransformNormal(sv.Normal, sceneNormalWorld)));
        }

        var range = ranges[rangeIdx];
        int localIdx = vertex - range.Start;
        var model = range.Deformation.Model;
        var restV = model.RestVertices[localIdx];
        Vector3 localPos = restV.Position;
        if (range.Deformation.Morphs is { } morphs)
        {
            var mIndices = morphs.Indices;
            int lo = 0, hi = mIndices.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int idx = mIndices[mid];
                if (idx == localIdx)
                {
                    localPos += morphs.Positions[mid];
                    break;
                }
                if (idx < localIdx) lo = mid + 1;
                else hi = mid - 1;
            }
        }

        var bind = model.Bindings[localIdx];
        var skin = range.Deformation.SkinMatrices;
        Vector3 skinnedPos = Vector3.Zero;
        Vector3 skinnedNormal = Vector3.Zero;
        if (bind.Kind == SceneSkinKind.Qdef)
        {
            var qdefReal = range.Deformation.QdefReal;
            var qdefDual = range.Deformation.QdefDual;
            Quaternion refQ = default, bReal = default, bDual = default;
            bool hasRef = false;
            for (int s = 0; s < 4; s++)
            {
                float w = s switch { 0 => bind.Weights.X, 1 => bind.Weights.Y, 2 => bind.Weights.Z, _ => bind.Weights.W };
                int bone = s switch { 0 => bind.Bone0, 1 => bind.Bone1, 2 => bind.Bone2, _ => bind.Bone3 };
                if (w == 0f || (uint)bone >= (uint)qdefReal.Length || (uint)bone >= (uint)qdefDual.Length)
                    continue;
                var qr = qdefReal[bone];
                var qd = qdefDual[bone];
                if (!hasRef)
                {
                    refQ = qr;
                    hasRef = true;
                }
                if (Quaternion.Dot(refQ, qr) < 0f)
                    w = -w;
                bReal += qr * w;
                bDual += qd * w;
            }
            float normSq = bReal.LengthSquared();
            if (normSq > 1e-12f)
            {
                float inv = 1f / MathF.Sqrt(normSq);
                bReal *= inv;
                bDual *= inv;
                bDual -= bReal * Quaternion.Dot(bReal, bDual);
                var tq = (bDual * Quaternion.Conjugate(bReal)) * 2f;
                skinnedPos = Vector3.Transform(localPos, bReal) + new Vector3(tq.X, tq.Y, tq.Z);
                skinnedNormal = Vector3.Transform(restV.Normal, bReal);
            }
            else
            {
                skinnedPos = localPos;
                skinnedNormal = restV.Normal;
            }
        }
        else if (bind.Kind == SceneSkinKind.Sdef)
        {
            var sdefRots = range.Deformation.SdefRotations;
            var sdefList = model.Sdef;
            int b0 = bind.Weights.X > 0f ? bind.Bone0 : bind.Bone1;
            int b1 = bind.Weights.Y > 0f ? bind.Bone1 : bind.Bone0;
            if ((uint)localIdx < (uint)sdefList.Length
                && (uint)b0 < (uint)sdefRots.Length && (uint)b1 < (uint)sdefRots.Length
                && (uint)b0 < (uint)skin.Length && (uint)b1 < (uint)skin.Length)
            {
                var rot = Quaternion.Normalize(Quaternion.Slerp(sdefRots[b0], sdefRots[b1], bind.Weights.Y));
                var sdef = sdefList[localIdx];
                var offset = Vector3.Transform(sdef.Anchor0, skin[b0]) * bind.Weights.X
                    + Vector3.Transform(sdef.Anchor1, skin[b1]) * bind.Weights.Y;
                skinnedPos = Vector3.Transform(localPos - sdef.C, rot) + offset;
                skinnedNormal = Vector3.Transform(restV.Normal, rot);
            }
            else
            {
                skinnedPos = localPos;
                skinnedNormal = restV.Normal;
            }
        }
        else
        {
            static void Accum(
                ReadOnlySpan<Matrix4x4> skinMatrices,
                int bone,
                float w,
                Vector3 p,
                Vector3 n,
                ref Vector3 posSum,
                ref Vector3 normSum)
            {
                if (w == 0f || (uint)bone >= (uint)skinMatrices.Length) return;
                var m = skinMatrices[bone];
                posSum += Vector3.Transform(p, m) * w;
                normSum += Vector3.TransformNormal(n, m) * w;
            }

            Accum(skin, bind.Bone0, bind.Weights.X, localPos, restV.Normal, ref skinnedPos, ref skinnedNormal);
            if (bind.Kind != SceneSkinKind.Bdef1) Accum(skin, bind.Bone1, bind.Weights.Y, localPos, restV.Normal, ref skinnedPos, ref skinnedNormal);
            if (bind.Kind == SceneSkinKind.Bdef4)
            {
                Accum(skin, bind.Bone2, bind.Weights.Z, localPos, restV.Normal, ref skinnedPos, ref skinnedNormal);
                Accum(skin, bind.Bone3, bind.Weights.W, localPos, restV.Normal, ref skinnedPos, ref skinnedNormal);
            }
        }
        if (skinnedNormal.LengthSquared() <= 1e-12f)
            skinnedNormal = restV.Normal;

        var combinedWorld = range.World * sceneWorld;
        Matrix4x4 combinedNormalWorld = Matrix4x4.Invert(combinedWorld, out var invCombined)
            ? Matrix4x4.Transpose(invCombined)
            : sceneNormalWorld;
        return (
            Vector3.Transform(skinnedPos, combinedWorld),
            SafeNormalizeOrZero(Vector3.TransformNormal(skinnedNormal, combinedNormalWorld)));
    }

    internal static (Vector3 Center, Vector3 Forward, Vector3 Right) ComputeFaceBasisWorld(
        SceneSnapshot scene,
        IReadOnlyList<int> faceMatIndices)
    {
        if (faceMatIndices.Count == 0 || scene.IsEmpty)
            return ComputeFallbackFaceBasis(scene.World);

        Matrix4x4 normalWorld = Matrix4x4.Invert(scene.World, out var invWorld)
            ? Matrix4x4.Transpose(invWorld)
            : scene.World;

        Vector3 normalSum = Vector3.Zero;
        Vector3 faceMin = new(float.MaxValue);
        Vector3 faceMax = new(float.MinValue);
        bool hasDirectBounds = false;

        if (!scene.HasDeferredDeformation)
        {
            var verts = scene.Vertices;
            var indices = scene.Indices;
            for (int m = 0; m < faceMatIndices.Count; m++)
            {
                int matIdx = faceMatIndices[m];
                if (matIdx < 0 || matIdx >= scene.Materials.Count)
                    continue;
                var mat = scene.Materials[matIdx];
                int end = Math.Min(mat.StartIndex + mat.IndexCount, indices.Length);
                for (int i = mat.StartIndex; i + 2 < end; i += 3)
                {
                    var v0 = verts[(int)indices[i]];
                    var v1 = verts[(int)indices[i + 1]];
                    var v2 = verts[(int)indices[i + 2]];

                    Vector3 p0 = Vector3.Transform(v0.Position, scene.World);
                    Vector3 p1 = Vector3.Transform(v1.Position, scene.World);
                    Vector3 p2 = Vector3.Transform(v2.Position, scene.World);

                    faceMin = Vector3.Min(faceMin, Vector3.Min(p0, Vector3.Min(p1, p2)));
                    faceMax = Vector3.Max(faceMax, Vector3.Max(p0, Vector3.Max(p1, p2)));
                    hasDirectBounds = true;

                    float area = Vector3.Cross(p1 - p0, p2 - p0).Length() * 0.5f;
                    if (!float.IsFinite(area) || area < 1e-7f)
                        area = 1e-4f;

                    Vector3 triN = SafeNormalizeOrZero(Vector3.TransformNormal(v0.Normal, normalWorld))
                        + SafeNormalizeOrZero(Vector3.TransformNormal(v1.Normal, normalWorld))
                        + SafeNormalizeOrZero(Vector3.TransformNormal(v2.Normal, normalWorld));
                    if (triN.LengthSquared() > 1e-6f)
                        normalSum += Vector3.Normalize(triN) * area;
                }
            }
        }
        else
        {
            // Skin ONLY the face triangles from RestVertices + SkinMatrices without triggering SceneDeformation.Materialize().
            var ranges = scene.DeformationRanges;
            var staticView = scene.StaticVertexView;
            var indices = scene.Indices;
            var skinnedCache = new Dictionary<int, (Vector3 Pos, Vector3 Normal)>();
            (Vector3 Pos, Vector3 Normal) GetPosed(int vi)
            {
                if (!skinnedCache.TryGetValue(vi, out var posed))
                {
                    posed = SkinDeferredVertexWorld(vi, ranges, staticView, scene.World, normalWorld);
                    skinnedCache[vi] = posed;
                }
                return posed;
            }

            for (int m = 0; m < faceMatIndices.Count; m++)
            {
                int matIdx = faceMatIndices[m];
                if (matIdx < 0 || matIdx >= scene.Materials.Count)
                    continue;
                var mat = scene.Materials[matIdx];
                int end = Math.Min(mat.StartIndex + mat.IndexCount, indices.Length);
                for (int i = mat.StartIndex; i + 2 < end; i += 3)
                {
                    var (p0, n0) = GetPosed((int)indices[i]);
                    var (p1, n1) = GetPosed((int)indices[i + 1]);
                    var (p2, n2) = GetPosed((int)indices[i + 2]);

                    if (PerCharacterShadowProjection.Finite(p0) && PerCharacterShadowProjection.Finite(p1) && PerCharacterShadowProjection.Finite(p2))
                    {
                        faceMin = Vector3.Min(faceMin, Vector3.Min(p0, Vector3.Min(p1, p2)));
                        faceMax = Vector3.Max(faceMax, Vector3.Max(p0, Vector3.Max(p1, p2)));
                        hasDirectBounds = true;
                    }

                    float area = Vector3.Cross(p1 - p0, p2 - p0).Length() * 0.5f;
                    if (!float.IsFinite(area) || area < 1e-7f)
                        area = 1e-4f;

                    Vector3 triN = n0 + n1 + n2;
                    if (triN.LengthSquared() > 1e-6f)
                        normalSum += Vector3.Normalize(triN) * area;
                }
            }
        }

        Vector3 headForward = SafeNormalizeOrZero(normalSum);
        if (headForward.LengthSquared() < 1e-6f)
            headForward = SafeNormalizeOrZero(Vector3.TransformNormal(-Vector3.UnitZ, normalWorld));
        if (headForward.LengthSquared() < 1e-6f)
            headForward = -Vector3.UnitZ;

        Vector3 headRight = ComputeHeadRight(headForward, scene.World);

        Vector3 faceCenter;
        if (hasDirectBounds && PerCharacterShadowProjection.Finite(faceMin) && PerCharacterShadowProjection.Finite(faceMax))
        {
            Vector3 boundsCenter = (faceMin + faceMax) * 0.5f;
            Vector3 extent = faceMax - faceMin;
            float faceRadius = MathF.Max(MathF.Max(extent.X, extent.Y), extent.Z) * 0.5f;
            // Place head sphere center behind the face along -headForward so radial sphere normals fan cleanly across cheeks/nose.
            faceCenter = boundsCenter - headForward * MathF.Max(faceRadius * 0.55f, 0.35f);
        }
        else
        {
            faceCenter = Vector3.Transform(new Vector3(0f, 15f, 0f), scene.World);
        }

        return (faceCenter, headForward, headRight);
    }

    private static (Vector3 Center, Vector3 Forward, Vector3 Right) ComputeFallbackFaceBasis(Matrix4x4 world)
    {
        Matrix4x4 normalWorld = Matrix4x4.Invert(world, out var invWorld) ? Matrix4x4.Transpose(invWorld) : world;
        Vector3 forward = SafeNormalizeOrZero(Vector3.TransformNormal(-Vector3.UnitZ, normalWorld));
        if (forward.LengthSquared() < 1e-6f)
            forward = -Vector3.UnitZ;
        return (Vector3.Transform(new Vector3(0f, 15f, 0f), world), forward, ComputeHeadRight(forward, world));
    }

    private static Vector3 ComputeHeadRight(Vector3 forward, Matrix4x4 world)
    {
        // Keep the head frame attached to the model through pitch and roll. A fixed
        // world-space reference axis would flip the crown when the model looks down.
        Vector3 up = Vector3.TransformNormal(Vector3.UnitY, world);
        Vector3 right = SafeNormalizeOrZero(Vector3.Cross(up, forward));
        if (right != Vector3.Zero)
            return right;

        // A deformed face can point along model up. Project the model's right axis instead.
        Vector3 modelRight = Vector3.TransformNormal(-Vector3.UnitX, world);
        right = SafeNormalizeOrZero(modelRight - forward * Vector3.Dot(modelRight, forward));
        if (right != Vector3.Zero)
            return right;
        return Vector3.Normalize(Vector3.Cross(MathF.Abs(forward.Y) < MathF.Abs(forward.Z) ? Vector3.UnitY : Vector3.UnitZ, forward));
    }

    private static Vector3 SafeNormalizeOrZero(Vector3 v)
    {
        float lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f)
            return Vector3.Zero;
        return v * (1f / MathF.Sqrt(lenSq));
    }

    private ID3D12Resource GetOrUploadVertexExtras(
        SceneSnapshot scene,
        OriginalFrameScene frame,
        bool enableSmoothNormals,
        out bool hasSmoothNormals)
    {
        int count = scene.VertexCount;
        var deferredRanges = scene.HasDeferredDeformation ? scene.DeformationRanges : [];
        int deferredVertexCount = 0;
        ulong deferredRangesHash = 14695981039346656037UL;
        for (int r = 0; r < deferredRanges.Count; r++)
        {
            var range = deferredRanges[r];
            int clampedStart = Math.Max(range.Start, 0);
            int clampedEnd = Math.Min(range.Start + range.Count, count);
            if (clampedEnd > clampedStart)
                deferredVertexCount += clampedEnd - clampedStart;
            deferredRangesHash = (deferredRangesHash ^ (uint)range.Start) * 1099511628211UL;
            deferredRangesHash = (deferredRangesHash ^ (uint)range.Count) * 1099511628211UL;
        }
        bool cpuDeformed = scene.HasDynamicVertices && !scene.HasDeferredDeformation;
        bool allDeferred = count > 0 && deferredVertexCount >= count;
        bool suppressSmoothNormals = !enableSmoothNormals || cpuDeformed || allDeferred;

        SceneSmoothNormals? smooth = suppressSmoothNormals ? null : scene.SmoothNormals;
        if (smooth is null && !suppressSmoothNormals)
        {
            var baseSnapshot = scene.HasDeferredDeformation ? scene.StaticVertexView : scene;
            smooth = GetOrBakeSmoothNormals(baseSnapshot);
        }
        hasSmoothNormals = !suppressSmoothNormals && smooth is not null && smooth.Normals.Length == count;

        var vertexColors = scene.VertexColors;
        bool hasVertexColors = vertexColors is not null && vertexColors.Vertices.Length == count;
        var outlineVerts = frame.Outline?.StaticView.Vertices;
        bool hasOutlineWeights = outlineVerts is not null && outlineVerts.Count == count;

        bool localHasSmooth = hasSmoothNormals;
        var identity = (count, suppressSmoothNormals, localHasSmooth ? (object?)smooth : null, hasVertexColors ? (object?)vertexColors : null, hasOutlineWeights ? (object?)outlineVerts : null, deferredRanges.Count, deferredRangesHash);
        return cache.BufferByIdentity("modern-v2:vertex-extras", ResourceStates.VertexAndConstantBuffer, identity, () =>
        {
            var extras = new ModernV2VertexExtra[count];
            var smoothSpan = localHasSmooth ? smooth!.Normals : ReadOnlySpan<Vector3>.Empty;
            var colorSpan = hasVertexColors ? vertexColors!.Vertices : ReadOnlySpan<Vector4>.Empty;
            bool[]? isDeferredVertex = null;
            if (deferredRanges.Count > 0)
            {
                isDeferredVertex = new bool[count];
                for (int r = 0; r < deferredRanges.Count; r++)
                {
                    var range = deferredRanges[r];
                    int end = Math.Min(range.Start + range.Count, count);
                    for (int v = Math.Max(range.Start, 0); v < end; v++)
                        isDeferredVertex[v] = true;
                }
            }
            var staticSnapshot = scene.HasDeferredDeformation ? scene.StaticVertexView : scene;
            for (int v = 0; v < count; v++)
            {
                // Dynamic/skinned vertices have posed normals computed in-place; clear stale bind-pose SmoothNormal so VSOutline and BasePass use posed input.Normal.
                Vector3 sn = suppressSmoothNormals || (isDeferredVertex is not null && isDeferredVertex[v])
                    ? Vector3.Zero
                    : (localHasSmooth ? smoothSpan[v] : Vector3.Zero);
                float weight = 1f;
                if (hasOutlineWeights)
                {
                    var ov = outlineVerts![v];
                    weight = ov.Mode == OriginalOutlineVertexMode.Inward ? 0f : MathF.Max(ov.VertexScale, 0f);
                    if (localHasSmooth
                        && !(isDeferredVertex is not null && isDeferredVertex[v])
                        && ov.Mode == OriginalOutlineVertexMode.Expand
                        && ov.Normal.LengthSquared() > 1e-8f
                        && (ov.Normal - staticSnapshot.GetVertex(v).Normal).LengthSquared() > 1e-4f)
                    {
                        sn = Vector3.Normalize(ov.Normal);
                    }
                }
                Vector4 vc = hasVertexColors ? colorSpan[v] : Vector4.One;
                extras[v] = new ModernV2VertexExtra
                {
                    SmoothNormal = sn,
                    OutlineWeight = weight,
                    VertexColor = vc,
                };
            }
            return extras;
        });
    }

    private SceneSmoothNormals GetOrBakeSmoothNormals(SceneSnapshot baseSnapshot)
    {
        var byIndexStorage = bakedSmoothNormalsCache.GetOrCreateValue(baseSnapshot.VertexRevision);
        object identity = baseSnapshot.IndexStorageIdentity;
        return byIndexStorage.TryGetValue(identity, out var cached)
            ? cached
            : byIndexStorage.GetValue(identity, _ => SmoothNormalBaker.Bake(baseSnapshot.Vertices, baseSnapshot.Indices));
    }

    internal static Vector4 ResolveToonUvTransform(SceneMaterial mat, SceneTexture? resolvedToonTex)
    {
        if (mat.ToonRamp?.UvTransform is { } rampUv)
            return rampUv;
        // 1D horizontal CommonPreset ramps (e.g. 256x1): u = t (0=shadow left, 1=lit right), v = 0.5.
        if (resolvedToonTex is not null && resolvedToonTex.Width > resolvedToonTex.Height && resolvedToonTex.Height == 1)
            return new Vector4(1f, 0f, 0f, 0.5f);
        if (mat.ToonUvTransform is { } matUv)
            return matUv;
        // Authored vertical MMD toon bitmaps: u = 0.5, v = 1 - t (top v=0 is lit, bottom v=1 is shadow).
        return new Vector4(0f, -1f, 0.5f, 1f);
    }

    internal static Vector3 SanitizeFiniteNonNegative(Vector3 v) => new(
        float.IsFinite(v.X) && v.X > 0f ? v.X : 0f,
        float.IsFinite(v.Y) && v.Y > 0f ? v.Y : 0f,
        float.IsFinite(v.Z) && v.Z > 0f ? v.Z : 0f);

    private static bool HasOutOfDomainRgb(Vector4 v) =>
        IsOutOfDomainChannel(v.X) || IsOutOfDomainChannel(v.Y) || IsOutOfDomainChannel(v.Z);

    private static bool HasOutOfDomainRgb(Vector3 v) =>
        IsOutOfDomainChannel(v.X) || IsOutOfDomainChannel(v.Y) || IsOutOfDomainChannel(v.Z);

    private static bool IsOutOfDomainChannel(float c) =>
        !float.IsFinite(c) || c < -1e-4f || c > 1.0001f;
}
