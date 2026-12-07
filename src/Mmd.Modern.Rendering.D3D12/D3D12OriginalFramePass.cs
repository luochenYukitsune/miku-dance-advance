using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mmd.Modern.Core;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
namespace Mmd.Modern.Rendering.D3D12;

public sealed partial class D3D12OriginalStyleRenderer
{
    private readonly Dictionary<FramePipelineKey, FramePipelines> framePipelines = new();

    private readonly record struct FramePipelineKey(
        OriginalTextureSampling SurfaceSampling,
        OriginalTextureSampling ShadowSampling,
        Format Depth,
        OriginalAlphaBlendMode Blend,
        bool WriteDepth,
        bool GroundBlend,
        bool Stencil,
        OriginalDepthComparison ShadowComparison,
        bool Gi = false,
        bool NativeLights = false,
        bool TextureMorph = false,
        bool SubTexture = false,
        FrameAlphaOutput AlphaOutput = FrameAlphaOutput.LegacyMax,
        bool CharacterToon = false,
        bool HasPluginSpace2 = false,
        bool FrontCounterClockwise = true,
        bool CharacterDirectPalette = false,
        bool ClusteredLights = false,
        int SampleCount = 1,
        int AnisotropicFiltering = 1,
        bool PcfSoftShadow = false,
        bool HasSkyEnvironment = false,
        bool PrimaryShadowFrontCounterClockwise = false);

    private sealed record FramePipelines(
        ID3D12RootSignature Root,
        ID3D12PipelineState SurfaceBack,
        ID3D12PipelineState SurfaceBoth,
        ID3D12PipelineState SurfaceTranslucentBack,
        ID3D12PipelineState SurfaceTranslucentBoth,
        ID3D12PipelineState ShadowBack,
        ID3D12PipelineState ShadowBoth,
        ID3D12PipelineState Ground,
        OutlinePipeline Outline,
        ID3D12PipelineState? NativeShadowBack = null,
        ID3D12PipelineState? NativeShadowBoth = null,
        int TextureMorphRoot = -1,
        int PluginCbvRoot = -1,
        int PluginSrvTableRoot = -1,
        int PluginStructuredRoot = -1,
        FramePipelineKey Key = default,
        int ClusteredRoot = -1,
        int SkyCbvRoot = -1,
        int SkySrvTableRoot = -1);

    private readonly Dictionary<FramePipelineKey, (ID3D12PipelineState Back, ID3D12PipelineState Both)> primaryShadowCutoutPipelines = [];
    private (byte[] Vertex, byte[] Pixel)? primaryShadowCutoutShaders;
    private sealed record TextureAlphaInfo(bool HasAnyTransparency, bool HasPartialAlpha);
    private static readonly ConditionalWeakTable<SceneTexture, TextureAlphaInfo> textureAlphaCache = new();

    internal static bool PrimaryShadowFrontCounterClockwise(OriginalFrameScene frame)
    {
        if (frame.Options?.SelfShadow is not { } shadow)
            return false;
        var world = frame.Surface.Snapshot.World;
        var lightViewProjection = Matrix4x4.Invert(world, out var invWorld)
            ? invWorld * shadow.LightViewProjection
            : shadow.LightViewProjection;
        float det = lightViewProjection.GetDeterminant();
        // LH primary projections (OriginalShadowTransform, ModernDirectionalShadowProjection) have det > 0 -> CW front (false).
        // RH projections (e.g. Matrix4x4.CreateLookAt * CreateOrthographic) have det < 0 -> CCW front (true).
        return float.IsFinite(det) && det < 0f;
    }

    internal static bool UsesModernFrameFeatures(OriginalFrameScene frame, D3D12SurfaceStyleMap? surfaceStyles)
    {
        var options = frame.Options;
        if (options is null) return false;
        if (surfaceStyles is not null && !surfaceStyles.IsDefault) return true;
        if (options.SurfaceOrder == SurfaceDrawOrder.OpaqueFirst) return true;
        if (options.PipelineMode != RenderPipelineMode.Forward) return true;
        if (options.SelfShadow is { } shadow && options.ResolveShadowFilter(shadow) == ShadowFilterMode.PcfSoft) return true;
        return false;
    }

    private static TextureAlphaInfo ClassifyTextureAlpha(SceneTexture texture)
        => textureAlphaCache.GetValue(texture, static t =>
        {
            bool anyTransparent = false;
            bool partialAlpha = false;
            var rgba = t.Rgba;
            for (int i = 3; i < rgba.Length; i += 4)
            {
                byte a = rgba[i];
                if (a != 255)
                {
                    anyTransparent = true;
                    if (a != 0)
                    {
                        partialAlpha = true;
                        break;
                    }
                }
            }
            return new(anyTransparent, partialAlpha);
        });

    internal static bool IsTranslucentMaterial(OriginalFrameScene frame, int index)
    {
        var scene = frame.Surface.Snapshot;
        var material = scene.Materials[index];
        var binding = frame.Surface.Materials[index];
        if (material.Diffuse.W < 1f) return true;
        if (material.DiffuseTexture >= 0)
        {
            var info = ClassifyTextureAlpha(scene.Textures[material.DiffuseTexture]);
            if (info.HasPartialAlpha || (info.HasAnyTransparency && material.AlphaCutoff <= 0f))
                return true;
        }
        if (binding.SphereMode != OriginalSphereMode.None && binding.SphereTexture >= 0)
        {
            var info = ClassifyTextureAlpha(scene.Textures[binding.SphereTexture]);
            if (info.HasPartialAlpha || (info.HasAnyTransparency && material.AlphaCutoff <= 0f))
                return true;
        }
        if (binding.SphereMode == OriginalSphereMode.SubTexture && material.DiffuseTexture >= 0)
        {
            float toonAlpha = binding.TextureFactors.Toon.Multiply.W + binding.TextureFactors.Toon.Add.W;
            if (!float.IsFinite(toonAlpha) || toonAlpha < 1f) return true;
        }
        return false;
    }

    internal static IReadOnlyList<int> ResolveSurfaceDrawOrder(OriginalFrameScene frame, D3D12SurfaceStyleMap? surfaceStyles, out bool disableTranslucentDepthWrite)
    {
        var options = frame.Options;
        bool modernStyle = surfaceStyles is not null && !surfaceStyles.IsDefault;
        bool allowModernOrdering = options is not null && !options.Transp && options.BlendMode == OriginalAlphaBlendMode.Normal;
        bool effectiveOpaqueFirst = allowModernOrdering && (options!.SurfaceOrder == SurfaceDrawOrder.OpaqueFirst || modernStyle);
        disableTranslucentDepthWrite = effectiveOpaqueFirst && options!.WriteDepth;
        if (!effectiveOpaqueFirst || options!.SurfaceOrder == SurfaceDrawOrder.OpaqueFirst)
            return SurfaceDrawOrderPlanner.Plan(frame);

        var scene = frame.Surface.Snapshot;
        var materials = scene.Materials;
        var opaque = new List<int>(materials.Count);
        var translucent = new List<int>();
        for (int i = 0; i < materials.Count; i++)
        {
            if (materials[i].IndexCount == 0 || !frame.Materials[i].SurfaceEnabled) continue;
            bool hasAlpha = IsTranslucentMaterial(frame, i)
                || (materials[i].DiffuseTexture >= 0 && ClassifyTextureAlpha(scene.Textures[materials[i].DiffuseTexture]).HasAnyTransparency)
                || (frame.Surface.Materials[i].SphereMode != OriginalSphereMode.None && frame.Surface.Materials[i].SphereTexture >= 0
                    && ClassifyTextureAlpha(scene.Textures[frame.Surface.Materials[i].SphereTexture]).HasAnyTransparency);
            if (hasAlpha) translucent.Add(i);
            else opaque.Add(i);
        }
        opaque.AddRange(translucent);
        return opaque;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SkyFrameConstants(Vector4 TintAndIntensity, Vector4 Flags);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FrameConstants(
        Matrix4x4 World,
        Matrix4x4 NormalWorld,
        Matrix4x4 ViewProjection,
        Matrix4x4 SphereRotation,
        Matrix4x4 LightViewProjection,
        Vector4 EgColor,
        Vector4 SpecularPower,
        Vector4 IncomingLight,
        Vector4 EyePosition,
        Vector4 ToonShadowColor,
        Vector4 Options,
        Vector4 ShadowOptions,
        Vector4 GroundDirection,
        Vector4 PmxMaterialTreatmentParams = default,
        Vector4 StylizedShadeParams = default,
        Vector4 StylizedTintParams = default,
        Vector4 StylizedWarmParams = default,
        Vector4 StylizedGradeParams = default,
        Vector4 ExtraSurfaceParams = default,
        Vector4 StylizedExtraParams = default,
        Vector4 StylizedFaceLightDir = default);

    internal static int[]? ComputePluginTextureTableSlots(
        D3D12SurfaceStyleMap? surfaceStyles,
        int pluginBaseSlot,
        out int totalPluginDescriptors)
    {
        if (surfaceStyles is null || !surfaceStyles.HasAnyPluginSpace2)
        {
            totalPluginDescriptors = 0;
            return null;
        }
        int dummySlot = pluginBaseSlot;
        int nextSlot = checked(pluginBaseSlot + D3D12PluginResourceLimits.MaxTextureSlots);
        var slots = new int[surfaceStyles.Count];
        for (int i = 0; i < surfaceStyles.Count; i++)
        {
            if (surfaceStyles.GetPluginDraw(i)?.TextureBindings is { Count: > 0 })
            {
                slots[i] = nextSlot;
                nextSlot = checked(nextSlot + D3D12PluginResourceLimits.MaxTextureSlots);
            }
            else
            {
                slots[i] = dummySlot;
            }
        }
        totalPluginDescriptors = nextSlot - pluginBaseSlot;
        return slots;
    }

    internal sealed record PreparedFrame(ID3D12Resource White, ID3D12Resource Shadow, D3D12GpuCache Cache)
    {
        internal PreparedNativeLights? Native { get; set; }
    }

    // The caller retains every resource through the recording context's fence. This
    // preparation records the current primary map once, before mode3 GI receivers,
    // and the ordinary colour recorder reuses exactly the same pair (including SSAA).
    private int PreparePrimaryShadow(D3D12RecordingContext context, FramePipelines pipeline, OriginalFrameScene frame,
        ID3D12Resource vertexBuffer, ID3D12Resource indexBuffer, ID3D12DescriptorHeap? srvHeap, int srvStride, int slotBase,
        FrameConstants common, D3D12GpuCache cache, ref PreparedFrame? prepared, D3D12SurfaceStyleMap? surfaceStyles = null)
    {
        using var shadowCpu = MeasureSceneCpu(SceneCpuStage.PrimaryShadow);
        if (prepared is not null) return 0;
        BeginVisibility(frame);
        var commands = context.Commands; var scene = frame.Surface.Snapshot; var options = frame.Options!; int draws = 0;
        var white = D3D12ShadowTargets.White(context, cache);
        ID3D12Resource shadow = white;
        if (options.SelfShadow is { Generate: true } s)
        {
            var targets = D3D12ShadowTargets.Get(context, cache, "original-primary-shadow", s.Width, s.Height, Format.D24_UNorm_S8_UInt);
            shadow = targets.Color; targets.Begin(context);
            commands.RSSetViewport(0, 0, s.Width, s.Height, 0, 1); commands.RSSetScissorRect(new RawRect(0, 0, s.Width, s.Height));
            commands.SetGraphicsRootSignature(pipeline.Root); commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, checked(scene.VertexCount * 32), 32));
            commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));
            bool alphaCutout = srvHeap is not null && UsesModernFrameFeatures(frame, surfaceStyles);
            (ID3D12PipelineState Back, ID3D12PipelineState Both)? cutoutPipelines = alphaCutout
                ? GetPrimaryShadowCutoutPipelines(pipeline)
                : null;
            if (alphaCutout)
                commands.SetDescriptorHeaps(srvHeap!);
            else
                commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(common));
            for (int i = 0; i < scene.Materials.Count; i++)
            {
                var material = scene.Materials[i]; var flags = frame.Materials[i];
                if (!flags.CastSelfShadow || material.IndexCount == 0 || material.Diffuse.W == .98f) continue;
                bool shadowBoth = flags.ShadowDoubleSided || frame.Surface.Materials[i].DoubleSided;
                if (alphaCutout)
                {
                    var host = OriginalStyleMath.ResolveHostColors(material, frame.Surface.Profile, flags.UseSceneLighting);
                    commands.SetPipelineState(shadowBoth ? cutoutPipelines!.Value.Both : cutoutPipelines!.Value.Back);
                    commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(common with
                    {
                        EgColor = host.EgColor,
                        Options = new(material.AlphaCutoff, 0f, material.DiffuseTexture >= 0 ? 1f : 0f, 0f),
                    }));
                    commands.SetGraphicsRootDescriptorTable(1, srvHeap!.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (material.DiffuseTexture < 0 ? 0 : material.DiffuseTexture + 2), srvStride));
                }
                else
                {
                    commands.SetPipelineState(shadowBoth ? pipeline.ShadowBoth : pipeline.ShadowBack);
                }
                commands.DrawIndexedInstanced(material.IndexCount, 1, material.StartIndex, 0, 0); draws++; shadowDrawn++;
            }
            targets.End(context);
        }
        prepared = new(white, shadow, cache);
        return draws;
    }

    internal int PrepareGiFrame(D3D12RecordingContext context, OriginalFrameScene frame, Format depthFormat,
        ID3D12Resource vb, ID3D12Resource ib, D3D12GpuCache cache, ref PreparedFrame? prepared)
        => PrepareGiFrame(context, frame, depthFormat, vb, ib, srvHeap: null, srvStride: 0, slotBase: 0, cache, ref prepared, surfaceStyles: null);

    internal int PrepareGiFrame(D3D12RecordingContext context, OriginalFrameScene frame, Format depthFormat,
        ID3D12Resource vb, ID3D12Resource ib, ID3D12DescriptorHeap? srvHeap, int srvStride, int slotBase,
        D3D12GpuCache cache, ref PreparedFrame? prepared, D3D12SurfaceStyleMap? surfaceStyles = null)
    {
        if (prepared is not null) return 0;
        var scene = frame.Surface.Snapshot; var options = frame.Options!; var camera = options.CameraOverride ?? scene.Camera;
        Matrix4x4.Invert(scene.World, out var inverse);
        var common = new FrameConstants(scene.World, Matrix4x4.Transpose(inverse), Matrix4x4.Identity,
            options.SphereRotationOverride ?? frame.Surface.Profile.SphereRotation,
            options.SelfShadow?.LightViewProjection ?? Matrix4x4.Identity, Vector4.One, Vector4.Zero,
            new(Vector3.Normalize(scene.LightDirection), 0), new(camera.Eye, 1), Vector4.One, Vector4.Zero,
            new(0, options.SelfShadow?.PartialFar == true ? 1 : 0, options.SelfShadow is null ? 0 : 1, 0), Vector4.Zero);
        return PreparePrimaryShadow(context, GetFramePipelines(frame, depthFormat, true), frame, vb, ib, srvHeap, srvStride, slotBase, common, cache, ref prepared, surfaceStyles);
    }

    /// <summary>Borrowed recorder. Does not clear caller targets, reset/close lists, submit, wait, or read back.
    /// Caller owns shared heap, targets and all retained resources until its fence completes.</summary>
    private int RecordFrame(ID3D12Device device, ID3D12GraphicsCommandList commands, FramePipelines pipeline, OriginalFrameScene frame,
        int width, int height, ID3D12Resource vertexBuffer, ID3D12Resource indexBuffer, ID3D12DescriptorHeap srvHeap, int srvStride,
        CpuDescriptorHandle rtv, CpuDescriptorHandle dsv, Format depthFormat, FrameBufferUpload upload, Func<ID3D12Resource, ID3D12Resource> own, Action<IDisposable> retain, ref PreparedFrame? prepared, int slotBase, D3D12RecordingContext context, D3D12GpuCache cache, D3D12RayGiRenderer.Prepared? gi = null, D3D12SurfaceStyleMap? surfaceStyles = null, D3D12SkyEnvironmentPass.PreparedSky? sky = null, bool excludePhysicalStage = false)
    {
        var options = frame.Options!; var style = frame.Surface; var scene = style.Snapshot;
        if (options.GroundShadow is { UseStencil: true } && depthFormat != Format.D24_UNorm_S8_UInt) throw new ArgumentException("Stencil ground requires D24S8 target.");
        var camera = options.CameraOverride ?? scene.Camera;
        Matrix4x4.Invert(scene.World, out var inverse);
        float pcfSoftness = options.SelfShadow is { } selfShadow && options.ResolveShadowFilter(selfShadow) == ShadowFilterMode.PcfSoft
            ? options.ResolveShadowSoftness(selfShadow)
            : 0f;
        var common = new FrameConstants(scene.World, Matrix4x4.Transpose(inverse), camera.ViewProjection(width, height), options.SphereRotationOverride ?? style.Profile.SphereRotation,
            options.SelfShadow?.LightViewProjection ?? Matrix4x4.Identity, Vector4.One, Vector4.Zero, new(Vector3.Normalize(scene.LightDirection), 0), new(camera.Eye, 1),
            Vector4.One, Vector4.Zero, new(pcfSoftness, options.SelfShadow?.PartialFar == true ? 1 : 0, options.SelfShadow is null ? 0 : 1, 0), new(options.GroundShadow?.ProjectionDirection ?? Vector3.UnitY, 0));
        void Constants(FrameConstants value)
        {
            commands.SetGraphicsRootConstantBufferView(0, context.UploadConstants(value));
        }
        void Geometry(ID3D12Resource vb, int stride, int count)
        {
            commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            commands.IASetVertexBuffers(0, new VertexBufferView(vb.GPUVirtualAddress, checked(count * stride), stride));
            commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));
        }
        int draws = 0, whiteSlot = slotBase + scene.Textures.Count + 2, realSlot = whiteSlot + 1;
        draws += PreparePrimaryShadow(context, pipeline, frame, vertexBuffer, indexBuffer, srvHeap, srvStride, slotBase, common, cache, ref prepared, surfaceStyles);
        var ready = prepared!;
        device.CreateShaderResourceView(ready.White, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(whiteSlot, srvStride));
        device.CreateShaderResourceView(ready.Shadow, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(realSlot, srvStride));
        bool nativeLights = HasNativeLights(frame);
        bool clusteredRequested = options.PipelineMode == RenderPipelineMode.ClusteredForward;
        D3D12ClusteredLightPass.PreparedClusteredLights? clustered = null;
        int nativeRoot = gi is null ? 4 : 7;
        if (nativeLights)
        {
            using var nativeCpu = MeasureSceneCpu(SceneCpuStage.NativeLights);
            bool firstPreparation = ready.Native is null;
            ready.Native ??= RecordNativeLights(context, cache, pipeline, frame, vertexBuffer, indexBuffer, srvHeap, srvStride, slotBase, ready.White, common);
            SetNativeGiParticipation(gi is not null);
            if (firstPreparation) draws += LastNativeLightStatistics?.ShadowDrawCalls ?? 0;
            device.CreateShaderResourceView(ready.Native.Atlas, null, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(realSlot + 1, srvStride));
            device.CreateConstantBufferView(new ConstantBufferViewDescription
            {
                BufferLocation = ready.Native.FrameAddress,
                SizeInBytes = (Marshal.SizeOf<NativeFrameConstants>() + 255) & ~255
            }, srvHeap.GetCPUDescriptorHandleForHeapStart().Offset(realSlot + 2, srvStride));
            if (clusteredRequested)
            {
                clustered = (clusteredLightPass ??= new D3D12ClusteredLightPass(runtime, cache)).Record(
                    context, camera, width, height, ready.Native.FrameAddress, ready.Native.Count);
                var sampleStats = clustered.Statistics;
                LastClusteredLightStatistics = LastClusteredLightStatistics is { Active: true } prior
                    ? prior with
                    {
                        ActiveLightCount = Math.Max(prior.ActiveLightCount, sampleStats.ActiveLightCount),
                        MaxLightsPerCluster = Math.Max(prior.MaxLightsPerCluster, sampleStats.MaxLightsPerCluster),
                        DispatchCount = prior.DispatchCount + sampleStats.DispatchCount,
                    }
                    : sampleStats;
            }
            else
            {
                LastClusteredLightStatistics = null;
            }
        }
        else if (clusteredRequested)
        {
            if (LastClusteredLightStatistics is null)
            {
                var defaultGrid = ClusterGridDimensions.Default;
                LastClusteredLightStatistics = new(true, defaultGrid.X, defaultGrid.Y, defaultGrid.Z, defaultGrid.TotalClusters, 0, defaultGrid.MaxLightsPerCluster, 0);
            }
        }
        else
        {
            LastClusteredLightStatistics = null;
        }
        commands.OMSetRenderTargets(rtv, dsv); commands.RSSetViewport(0, 0, width, height, 0, 1); commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.SetGraphicsRootSignature(pipeline.Root); commands.SetDescriptorHeaps(srvHeap);
        if (!excludePhysicalStage && options.GroundShadow is { } ground && ground.ProjectionDirection.Y < 0)
        {
            using var groundCpu = MeasureSceneCpu(SceneCpuStage.Ground);
            if (frame.Outline is null || frame.OutlineOptions is null) throw new ArgumentException("Ground shadow requires the independent edge position stream and explicit outline geometry inputs.");
            ID3D12Resource groundVb;
            int groundCount;
            if (frame.Outline.DeferredSurface is not null || scene.HasDeferredDeformation)
            {
                groundVb = cache.GpuSkinning.GetOutlineStreams(frame, vertexBuffer, modern: false, needWidthSource: false).Stream;
                groundCount = frame.Outline.VertexCount;
            }
            else
            {
                var positions = GetEdgePositions(frame);
                groundVb = upload(positions);
                groundCount = positions.Length;
            }
            Geometry(groundVb, 16, groundCount); commands.SetPipelineState(pipeline.Ground); commands.OMSetStencilRef(2); Constants(common with { EgColor = ground.Color });
            for (int i = 0; i < scene.Materials.Count; i++)
            {
                var material = scene.Materials[i]; if (!frame.Materials[i].CastGroundShadow || material.IndexCount == 0) continue;
                commands.DrawIndexedInstanced(material.IndexCount, 1, material.StartIndex, 0, 0); draws++; groundDrawn++;
            }
        }
        void BindSurfaceCommonState()
        {
            commands.OMSetRenderTargets(rtv, dsv); commands.RSSetViewport(0, 0, width, height, 0, 1); commands.RSSetScissorRect(new RawRect(0, 0, width, height));
            commands.SetGraphicsRootSignature(pipeline.Root); commands.SetDescriptorHeaps(srvHeap);
            commands.OMSetStencilRef(1); Geometry(vertexBuffer, 32, scene.VertexCount);
            if (gi is not null)
            {
                commands.SetGraphicsRootShaderResourceView(5, gi.Indirect.GPUVirtualAddress);
                commands.SetGraphicsRootDescriptorTable(6, gi.Inputs);
            }
            if (nativeLights)
            {
                commands.SetGraphicsRootDescriptorTable(nativeRoot + 1, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(realSlot + 1, srvStride));
                if (clustered is not null && pipeline.ClusteredRoot >= 0)
                {
                    commands.SetGraphicsRootConstantBufferView(pipeline.ClusteredRoot, clustered.PixelConstantsAddress);
                    commands.SetGraphicsRootShaderResourceView(pipeline.ClusteredRoot + 1, clustered.LightGrid.GPUVirtualAddress);
                    commands.SetGraphicsRootShaderResourceView(pipeline.ClusteredRoot + 2, clustered.LightIndices.GPUVirtualAddress);
                }
            }
        }
        BindSurfaceCommonState();

        int pluginBaseSlot = slotBase + scene.Textures.Count + 4 + (nativeLights ? 2 : 0);
        int[]? pluginSlots = ComputePluginTextureTableSlots(surfaceStyles, pluginBaseSlot, out int pluginDescriptors);
        int skySlotBase = pluginBaseSlot + pluginDescriptors;
        ulong dummyPluginCbv = 0;
        ulong dummyStructuredBuffer = 0;
        bool needPluginDummies = pipeline.PluginCbvRoot >= 0
            || (surfaceStyles?.HasAnyPluginSpace2 == true
                && frame.Outline is not null
                && frame.OutlineOptions is { Eligible: true, ModelWidth: > 0 });
        Span<byte> pluginCbvStaging = needPluginDummies
            ? stackalloc byte[D3D12PluginResourceLimits.MaxConstantBufferBytes]
            : default;
        if (needPluginDummies)
        {
            pluginCbvStaging[..256].Clear();
            dummyPluginCbv = context.UploadConstants(pluginCbvStaging[..256]);
            dummyStructuredBuffer = cache.BufferByIdentity("plugin-dummy-structured-v1", new byte[256], ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource, "plugin-dummy-structured-v1").GPUVirtualAddress;
        }
        bool hasFrameSubTexture = HasSubTexture(frame);
        bool hasPrimaryLight = HasPrimaryLight(style.Profile);
        var drawOrder = ResolveSurfaceDrawOrder(frame, surfaceStyles, out bool disableTranslucentDepthWrite);
        FramePipelines? translucentPluginCommon = disableTranslucentDepthWrite
            ? pipeline with { Key = pipeline.Key with { WriteDepth = false } }
            : null;
        bool hasOutline = frame.Outline is not null && frame.OutlineOptions is { Eligible: true, ModelWidth: > 0 };

        void DrawSurfaceMaterial(int i, bool translucentNoDepth, Span<byte> staging)
        {
            var material = scene.Materials[i]; var binding = style.Materials[i]; var flags = frame.Materials[i];
            if (!flags.SurfaceEnabled || material.IndexCount == 0 || (excludePhysicalStage && flags.PhysicalStage)) return;
            if (!ShouldDrawSurface(frame, i, common.ViewProjection)) return;
            var host = OriginalStyleMath.ResolveHostColors(material, style.Profile, flags.UseSceneLighting);
            bool both = binding.DrawsBothSides(flags, host.EgColor.W);
            bool isPluginStyle = surfaceStyles is not null && !surfaceStyles.IsDefaultStyle(i);
            var drawData = isPluginStyle ? surfaceStyles!.GetPluginDraw(i) : null;
            var response = flags.CharacterToonResponse;
            if (isPluginStyle)
            {
                var module = surfaceStyles!.ResolveShaderModule(i)!;
                var effectiveHooks = surfaceStyles.EffectiveHookMask(i);
                var effectiveGeom = D3D12StyleShaderAssembler.ResolveEffectiveGeometry(module, hasFrameSubTexture);
                var pluginReg = surfaceStyles.ResolvePlugin(i);
                response ??= surfaceStyles.CharacterMaterials[i].ToonResponse
                    ?? pluginReg?.DefaultToonResponse
                    ?? (effectiveHooks.HasFlag(D3D12StyleShaderHookMask.AllowStylizedShadingWrapper)
                        || effectiveHooks.HasFlag(D3D12StyleShaderHookMask.LightResponse)
                        ? PluginStylizedDefaultResponse
                        : null);
                response = surfaceStyles.EffectiveToonResponse(i, response);
                bool characterToon = response is not null || pipeline.Key.CharacterToon;
                bool preserveDirect = hasPrimaryLight && surfaceStyles.EffectivePreserveDirectLightPalette(i, flags.PreserveDirectLightPalette);
                var selected = GetPluginSurfacePipelines(translucentNoDepth ? translucentPluginCommon! : pipeline, surfaceStyles.StyleIds[i], module, effectiveHooks, effectiveGeom, characterToon, preserveDirect);
                commands.SetPipelineState(both ? selected.Both : selected.Back);
            }
            else
            {
                commands.SetPipelineState(translucentNoDepth
                    ? (both ? pipeline.SurfaceTranslucentBoth : pipeline.SurfaceTranslucentBack)
                    : (both ? pipeline.SurfaceBoth : pipeline.SurfaceBack));
            }

            var materialTreatment = isPluginStyle ? surfaceStyles!.EffectivePmxMaterialTreatment(i) : null;
            var stylizedShading = isPluginStyle ? surfaceStyles!.EffectiveStylizedShading(i) : null;
            var materialToon = SurfaceToon(binding, flags.UseSceneLighting);
            if (materialTreatment is not null) materialToon = materialTreatment.TransformShade(materialToon);

            bool receiveSelfShadow = flags.ReceiveSelfShadow && options.SelfShadow is { Generate: true };
            var extraParams = stylizedShading?.ExtraParams ?? default;
            if (!receiveSelfShadow)
                extraParams = new(0f, extraParams.Y, extraParams.Z, extraParams.W);
            if (stylizedShading is not null && surfaceStyles!.IsHairRole(i))
                extraParams = new(extraParams.X, extraParams.Y, 1f, extraParams.W);

            Constants(common with
            {
                EgColor = host.EgColor,
                SpecularPower = host.SpecularPower,
                ToonShadowColor = materialToon,
                EyePosition = new(camera.Eye, isPluginStyle ? surfaceStyles!.EffectiveNormalShadeStrength(i) : 1),
                GroundDirection = isPluginStyle
                    ? new(common.GroundDirection.X, common.GroundDirection.Y, common.GroundDirection.Z, surfaceStyles!.EffectiveGeometricShadowStrength(i))
                    : common.GroundDirection,
                PmxMaterialTreatmentParams = new(materialTreatment?.Saturation ?? 1, materialTreatment?.ValueContrast ?? 0,
                    materialTreatment?.HairHighlightStrength ?? 0, materialTreatment?.HairHighlightWidth ?? .12f),
                StylizedShadeParams = stylizedShading?.Shade ?? default,
                StylizedTintParams = stylizedShading?.Tint ?? default,
                StylizedWarmParams = stylizedShading?.Warm ?? default,
                StylizedGradeParams = stylizedShading?.Grade ?? default,
                ExtraSurfaceParams = drawData?.ExtraSurfaceParams ?? default,
                StylizedExtraParams = extraParams,
                StylizedFaceLightDir = stylizedShading?.FaceLightDir ?? default,
                IncomingLight = new(common.IncomingLight.X, common.IncomingLight.Y, common.IncomingLight.Z, response?.TransitionWidth ?? 0),
                ShadowOptions = new(
                    receiveSelfShadow ? common.ShadowOptions.X : 0f,
                    common.ShadowOptions.Y,
                    common.ShadowOptions.Z,
                    response?.Threshold ?? 0),
                Options = new(material.AlphaCutoff, SurfaceMode(binding), material.DiffuseTexture >= 0 ? 1 : 0, options.Transp ? 1 : 0),
            });

            if (pipeline.TextureMorphRoot >= 0)
                commands.SetGraphicsRootConstantBufferView(pipeline.TextureMorphRoot, context.UploadConstants(new TextureMorphConstants(binding.TextureFactors)));

            if (pipeline.PluginCbvRoot >= 0)
            {
                BindPluginSpace2Resources(commands, scene, i, drawData, srvHeap, srvStride, pluginSlots, pluginBaseSlot,
                    pipeline.PluginCbvRoot, pipeline.PluginSrvTableRoot, pipeline.PluginStructuredRoot,
                    dummyPluginCbv, dummyStructuredBuffer, staging, context, cache);
            }

            if (pipeline.SkyCbvRoot >= 0 && sky is not null)
            {
                bool isEnvMat = sky.Descriptor.IsEnvironmentMaterial(i, flags);
                bool canSampleDiffuse = isEnvMat || sky.Descriptor.AllowCharacterDiffuseAmbient;
                commands.SetGraphicsRootConstantBufferView(pipeline.SkyCbvRoot, context.UploadConstants(new SkyFrameConstants(
                    new(sky.Descriptor.EffectiveAmbientTint, sky.Descriptor.Intensity),
                    new(sky.Descriptor.RotationRadians, isEnvMat ? 1f : 0f, canSampleDiffuse ? 1f : 0f, 0f))));
                commands.SetGraphicsRootDescriptorTable(pipeline.SkySrvTableRoot,
                    srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(skySlotBase, srvStride));
            }

            if (gi is not null)
            {
                var giResponse = flags.GiToonResponseOverride ?? gi.ToonResponse;
                float compositionTag = gi.Composition == RayGiComposition.ToonPalette && giResponse == RayGiToonResponse.PreservePaletteBands ? 2 : (float)gi.Composition;
                commands.SetGraphicsRootConstantBufferView(4, context.UploadConstants(new GiSurfaceConstants((uint)(material.StartIndex / 3), (uint)width, gi.Strength, gi.OcclusionStrength, new(OriginalStyleMath.ResolveAmbientShare(material, style.Profile, flags.UseSceneLighting), compositionTag))));
            }
            if (nativeLights)
            {
                var info = new NativeMaterialInfo((uint)ready.Native!.Count, ready.Native.ReceiverMasks[i],
                    flags.UseSceneLighting ? 1u : 0u, flags.ReceiveSelfShadow ? 1u : 0u);
                var diffuse = material.Diffuse;
                bool preserveDirect = hasPrimaryLight && (isPluginStyle
                    ? surfaceStyles!.EffectivePreserveDirectLightPalette(i, flags.PreserveDirectLightPalette)
                    : flags.PreserveDirectLightPalette);
                diffuse.W = preserveDirect ? 1 : 0;
                // Only character materials opt into the soft stage response. An explicit receiver
                // still gets the full authored light, even if it is also in the automatic set.
                uint automaticMask = flags.PreserveDirectLightPalette && !flags.PhysicalStage
                    ? ready.Native.AutomaticCharacterLights & ~info.ReceiverMask : 0;
                float responseScale = automaticMask == 0 ? 0
                    : (surfaceStyles?.CharacterMaterials[i] ?? D3D12CharacterMaterialStyle.Untagged).StageLightResponse(material.Name);
                var materialLights = new NativeMaterialConstants(info, diffuse, responseScale > 0 ? automaticMask : 0,
                    responseScale, Vector2.Zero);
                commands.SetGraphicsRootConstantBufferView(nativeRoot, context.UploadConstants(materialLights));
            }
            commands.SetGraphicsRootDescriptorTable(1, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (material.DiffuseTexture < 0 ? 0 : material.DiffuseTexture + 2), srvStride));
            commands.SetGraphicsRootDescriptorTable(2, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(slotBase + (binding.SphereTexture < 0 ? 0 : binding.SphereTexture + 2), srvStride));
            commands.SetGraphicsRootDescriptorTable(3, srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(flags.ReceiveSelfShadow ? realSlot : whiteSlot, srvStride));
            commands.DrawIndexedInstanced(material.IndexCount, 1, material.StartIndex, 0, 0); draws++;
        }

        if (!disableTranslucentDepthWrite)
        {
            using (var surfaceCpu = MeasureSceneCpu(SceneCpuStage.SurfaceLoop))
            {
                foreach (int i in drawOrder)
                    DrawSurfaceMaterial(i, translucentNoDepth: false, pluginCbvStaging);
            }
            if (hasOutline)
                draws += RecordCombinedOutline(device, commands, pipeline.Outline, frame, width, height, vertexBuffer, indexBuffer, upload, own, context,
                    srvHeap, srvStride, slotBase, depthFormat, cache, surfaceStyles, pipeline.Key.SampleCount,
                    pluginSlots, pluginBaseSlot, dummyPluginCbv, dummyStructuredBuffer, excludePhysicalStage);
        }
        else
        {
            // Modern depth-aware pass order:
            // 1) Depth-writing surfaces (DepthWriteMask.All)
            // 2) Inverted-hull outlines for depth-writing materials only (requires front-face depth)
            // 3) Translucent surfaces (DepthWriteMask.Zero) blended over opaque surfaces and outlines
            List<int>? deferredTranslucent = null;
            using (var surfaceCpu = MeasureSceneCpu(SceneCpuStage.SurfaceLoop))
            {
                foreach (int i in drawOrder)
                {
                    if (IsTranslucentMaterial(frame, i))
                    {
                        (deferredTranslucent ??= []).Add(i);
                        continue;
                    }
                    DrawSurfaceMaterial(i, translucentNoDepth: false, pluginCbvStaging);
                }
            }

            bool recordedOutline = false;
            if (hasOutline)
                draws += RecordOpaqueCombinedOutline(device, commands, pipeline.Outline, frame, width, height, vertexBuffer, indexBuffer, upload, own, context,
                    srvHeap, srvStride, slotBase, depthFormat, cache, surfaceStyles, pipeline.Key.SampleCount,
                    pluginSlots, pluginBaseSlot, dummyPluginCbv, dummyStructuredBuffer, excludePhysicalStage, out recordedOutline);

            if (deferredTranslucent is { Count: > 0 })
            {
                if (recordedOutline)
                    BindSurfaceCommonState();
                using (var surfaceCpu = MeasureSceneCpu(SceneCpuStage.SurfaceLoop))
                {
                    foreach (int i in deferredTranslucent)
                        DrawSurfaceMaterial(i, translucentNoDepth: true, pluginCbvStaging);
                }
            }
        }
        return draws;
    }

    private int RecordOpaqueCombinedOutline(ID3D12Device device, ID3D12GraphicsCommandList commands, OutlinePipeline pipeline,
        OriginalFrameScene frame, int width, int height, ID3D12Resource sharedSurfaceBuffer, ID3D12Resource sharedIndexBuffer, FrameBufferUpload upload,
        Func<ID3D12Resource, ID3D12Resource> own, D3D12RecordingContext context, ID3D12DescriptorHeap srvHeap, int srvStride,
        int slotBase, Format depthFormat, D3D12GpuCache cache, D3D12SurfaceStyleMap? surfaceStyles, int sampleCount,
        int[]? pluginSlots, int pluginBaseSlot, ulong dummyPluginCbv, ulong dummyStructuredBuffer, bool excludePhysicalStage,
        out bool recordedAnyPass)
    {
        using var combinedCpu = MeasureSceneCpu(SceneCpuStage.CombinedOutline);
        int draws = 0, first = 0;
        recordedAnyPass = false;
        while (first < frame.Materials.Count)
        {
            if ((excludePhysicalStage && frame.Materials[first].PhysicalStage) || IsTranslucentMaterial(frame, first))
            {
                first++;
                continue;
            }
            bool modern = frame.Materials[first].CharacterOutlineStyle is not null;
            int end = first + 1;
            while (end < frame.Materials.Count
                && (!excludePhysicalStage || !frame.Materials[end].PhysicalStage)
                && !IsTranslucentMaterial(frame, end)
                && (frame.Materials[end].CharacterOutlineStyle is not null) == modern)
            {
                end++;
            }
            recordedAnyPass = true;
            draws += modern
                ? RecordCharacterOutline(frame, width, height, sharedSurfaceBuffer, sharedIndexBuffer, srvHeap, srvStride, slotBase, depthFormat, context, cache, first, end - first, surfaceStyles, sampleCount, pluginSlots, pluginBaseSlot, dummyPluginCbv, dummyStructuredBuffer)
                : RecordOutline(device, commands, pipeline, frame, width, height, sharedSurfaceBuffer, sharedIndexBuffer, upload, own, context, cache, first, end - first, surfaceStyles, srvHeap, srvStride, sampleCount, pluginSlots, pluginBaseSlot, dummyPluginCbv, dummyStructuredBuffer, depthFormat);
            first = end;
        }
        return draws;
    }

    private static void BindPluginSpace2Resources(
        ID3D12GraphicsCommandList commands,
        SceneSnapshot scene,
        int materialIndex,
        D3D12PluginDrawData? drawData,
        ID3D12DescriptorHeap srvHeap,
        int srvStride,
        int[]? pluginSlots,
        int pluginBaseSlot,
        int pluginCbvRoot,
        int pluginSrvTableRoot,
        int pluginStructuredRoot,
        ulong dummyPluginCbv,
        ulong dummyStructuredBuffer,
        Span<byte> pluginCbvStaging,
        D3D12RecordingContext context,
        D3D12GpuCache cache)
    {
        if (drawData?.ConstantBufferData is { IsEmpty: false } cb)
        {
            int paddedLen = (cb.Length + 255) & ~255;
            var staged = pluginCbvStaging[..paddedLen];
            cb.Span.CopyTo(staged);
            staged[cb.Length..].Clear();
            commands.SetGraphicsRootConstantBufferView(pluginCbvRoot, context.UploadConstants(staged));
        }
        else
        {
            commands.SetGraphicsRootConstantBufferView(pluginCbvRoot, dummyPluginCbv);
        }

        int tableSlot = pluginSlots is not null ? pluginSlots[materialIndex] : pluginBaseSlot;
        commands.SetGraphicsRootDescriptorTable(pluginSrvTableRoot,
            srvHeap.GetGPUDescriptorHandleForHeapStart().Offset(tableSlot, srvStride));

        for (int slot = 0; slot < D3D12PluginResourceLimits.MaxStructuredBufferSlots; slot++)
        {
            ulong bufferAddr = dummyStructuredBuffer;
            if (drawData?.BufferBindings is { Count: > 0 } buffers)
            {
                D3D12PluginBufferBinding? foundBuffer = null;
                for (int b = 0; b < buffers.Count; b++)
                {
                    if (buffers[b].SlotIndex == slot) { foundBuffer = buffers[b]; break; }
                }
                if (foundBuffer is not null)
                    bufferAddr = ResolvePluginStructuredBufferAddress(foundBuffer, scene, materialIndex, cache, dummyStructuredBuffer);
            }
            commands.SetGraphicsRootShaderResourceView(pluginStructuredRoot + slot, bufferAddr);
        }
    }

    private static ulong ResolvePluginStructuredBufferAddress(
        D3D12PluginBufferBinding binding,
        SceneSnapshot scene,
        int materialIndex,
        D3D12GpuCache cache,
        ulong dummyAddress)
    {
        const ResourceStates shaderRead = ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource;
        if (binding.Kind == D3D12PluginBufferKind.MikkTangentCorners)
        {
            if (!binding.Data.IsEmpty)
            {
                string identity = binding.DataKey ?? Convert.ToHexString(SHA256.HashData(binding.Data.Span));
                return cache.BufferByIdentity($"plugin-mikk-raw-{materialIndex}-s{binding.SlotIndex}",
                    binding.Data.Span, shaderRead, identity).GPUVirtualAddress;
            }
            int uvChannel = D3D12TangentCornerGeometry.ResolveUvChannel(binding);
            var data = D3D12TangentCornerGeometry.Build(scene, materialIndex, uvChannel);
            if (data.Corners.IsEmpty) return dummyAddress;
            return cache.BufferByIdentity($"plugin-mikk-corners-{materialIndex}-s{binding.SlotIndex}-uv{uvChannel}",
                MemoryMarshal.AsBytes(data.Corners), shaderRead, data.Fingerprint).GPUVirtualAddress;
        }

        if (!binding.Data.IsEmpty)
        {
            string identity = $"{binding.DataKey}:{binding.ElementStrideBytes}:{binding.ElementCount}:{Convert.ToHexString(SHA256.HashData(binding.Data.Span))}";
            return cache.BufferByIdentity($"plugin-struct:{binding.DataKey}",
                binding.Data.Span, shaderRead, identity).GPUVirtualAddress;
        }

        int byteCount = checked(binding.ElementStrideBytes * binding.ElementCount);
        return cache.BufferByIdentity($"plugin-struct:{binding.DataKey}",
            new byte[byteCount], shaderRead, $"{binding.DataKey}:zero:{byteCount}").GPUVirtualAddress;
    }

    private FramePipelines GetFramePipelines(OriginalFrameScene frame, Format depthFormat, bool gi = false, bool hasPluginSpace2 = false, int sampleCount = 1, bool hasSkyEnvironment = false)
    {
        using var pipelineCpu = MeasureSceneCpu(SceneCpuStage.Pipelines);
        bool subTexture = HasSubTexture(frame);
        bool textureMorph = subTexture || frame.Surface.Materials.Any(binding => !binding.TextureFactors.IsIdentity);
        var o = frame.Options!;
        var shadowFilter = o.SelfShadow is { } selfShadow
            ? o.ResolveShadowFilter(selfShadow)
            : ShadowFilterMode.Linear;
        var shadowSampling = shadowFilter == ShadowFilterMode.Point
            ? OriginalTextureSampling.PointClamp
            : OriginalTextureSampling.LinearClamp;
        bool pcfSoftShadow = o.SelfShadow is not null && shadowFilter == ShadowFilterMode.PcfSoft;
        var key = new FramePipelineKey(
            frame.Surface.Profile.TextureSampling,
            shadowSampling,
            depthFormat,
            o.BlendMode,
            o.WriteDepth,
            o.GroundShadow?.AlphaBlend == true,
            o.GroundShadow?.UseStencil == true,
            o.SelfShadow?.DepthComparison ?? OriginalDepthComparison.LessEqual,
            gi,
            HasNativeLights(frame),
            textureMorph,
            subTexture,
            o.AlphaOutput,
            frame.Materials.Any(flags => flags.CharacterToonResponse is not null),
            hasPluginSpace2,
            D3D12RasterWinding.FrontCounterClockwise(frame),
            HasNativeLights(frame) && HasPrimaryLight(frame.Surface.Profile) && frame.Materials.Any(flags => flags.PreserveDirectLightPalette),
            HasNativeLights(frame) && o.PipelineMode == RenderPipelineMode.ClusteredForward,
            sampleCount,
            o.AnisotropicFiltering,
            pcfSoftShadow,
            hasSkyEnvironment,
            PrimaryShadowFrontCounterClockwise(frame));
        if (framePipelines.TryGetValue(key, out var existing)) return existing;

        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 1)), ShaderVisibility.Pixel),
            new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 2)), ShaderVisibility.Pixel),
        ];
        if (gi)
            parameters =
            [
                ..parameters,
                new(RootParameterType.ConstantBufferView, new RootDescriptor(1, 0), ShaderVisibility.Pixel),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(3, 0), ShaderVisibility.Pixel),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 4)), ShaderVisibility.Pixel),
            ];
        if (key.NativeLights)
            parameters =
            [
                ..parameters,
                new(RootParameterType.ConstantBufferView, new RootDescriptor(2, 0), ShaderVisibility.Pixel),
                new(new RootDescriptorTable(
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 6),
                    new DescriptorRange(DescriptorRangeType.ConstantBufferView, 1, 0, 1)), ShaderVisibility.Pixel),
            ];
        int textureMorphRoot = key.TextureMorph ? parameters.Length : -1;
        if (key.TextureMorph)
            parameters = [..parameters, new(RootParameterType.ConstantBufferView, new RootDescriptor(3, 0), ShaderVisibility.Pixel)];

        int pluginCbvRoot = -1, pluginSrvTableRoot = -1, pluginStructuredRoot = -1;
        if (key.HasPluginSpace2)
        {
            pluginCbvRoot = parameters.Length;
            pluginSrvTableRoot = parameters.Length + 1;
            pluginStructuredRoot = parameters.Length + 2;
            parameters =
            [
                ..parameters,
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 2), ShaderVisibility.All),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, D3D12PluginResourceLimits.MaxTextureSlots, 0, 2)), ShaderVisibility.All),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(12, 2), ShaderVisibility.All),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(13, 2), ShaderVisibility.All),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(14, 2), ShaderVisibility.All),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(15, 2), ShaderVisibility.All),
            ];
        }

        int clusteredRoot = -1;
        if (key.ClusteredLights)
        {
            clusteredRoot = parameters.Length;
            parameters =
            [
                ..parameters,
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 3), ShaderVisibility.Pixel),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 3), ShaderVisibility.Pixel),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 3), ShaderVisibility.Pixel),
            ];
        }

        int skyCbvRoot = -1, skySrvTableRoot = -1;
        if (key.HasSkyEnvironment)
        {
            skyCbvRoot = parameters.Length;
            skySrvTableRoot = parameters.Length + 1;
            parameters =
            [
                ..parameters,
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 4), ShaderVisibility.Pixel),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 2, 0, 4)), ShaderVisibility.Pixel),
            ];
        }

        StaticSamplerDescription Sampler(OriginalTextureSampling sampling, int register, int space = 0, int maxAnisotropy = 1, ShaderVisibility visibility = ShaderVisibility.Pixel)
        {
            bool linear = sampling is OriginalTextureSampling.LinearClamp or OriginalTextureSampling.LinearWrap;
            bool anisotropic = linear && maxAnisotropy > 1;
            return new(visibility, register, space)
            {
                Filter = anisotropic ? Filter.Anisotropic : (linear ? Filter.MinMagMipLinear : Filter.MinMagMipPoint),
                MaxAnisotropy = anisotropic ? maxAnisotropy : 0,
                AddressU = sampling is OriginalTextureSampling.PointWrap or OriginalTextureSampling.LinearWrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
                AddressV = sampling is OriginalTextureSampling.PointWrap or OriginalTextureSampling.LinearWrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
                AddressW = sampling is OriginalTextureSampling.PointWrap or OriginalTextureSampling.LinearWrap ? TextureAddressMode.Wrap : TextureAddressMode.Clamp,
                MinLOD = 0f,
                MaxLOD = float.MaxValue,
            };
        }
        StaticSamplerDescription[] samplers = [Sampler(key.SurfaceSampling, 0, 0, key.AnisotropicFiltering), Sampler(key.ShadowSampling, 1)];
        if (key.HasPluginSpace2)
        {
            samplers =
            [
                ..samplers,
                Sampler(OriginalTextureSampling.LinearWrap, 0, 2, key.AnisotropicFiltering, ShaderVisibility.All),
                Sampler(OriginalTextureSampling.LinearClamp, 1, 2, key.AnisotropicFiltering, ShaderVisibility.All),
                Sampler(OriginalTextureSampling.PointWrap, 2, 2, 1, ShaderVisibility.All),
                Sampler(OriginalTextureSampling.PointClamp, 3, 2, 1, ShaderVisibility.All),
            ];
        }
        if (key.HasSkyEnvironment)
        {
            samplers =
            [
                ..samplers,
                Sampler(OriginalTextureSampling.LinearClamp, 0, 4),
            ];
        }

        var root = runtime.CreateRootSignature(new RootSignatureDescription(RootSignatureFlags.AllowInputAssemblerInputLayout, parameters, samplers), RootSignatureVersion.Version10);
        var surfaceFormat = o.AlphaOutput == FrameAlphaOutput.Straight ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
        var created = new List<IDisposable> { root };
        try
        {
            var layout = new InputLayoutDescription(SurfaceLayout(key.SubTexture));
            var positionLayout = new InputLayoutDescription([new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0)]);
            var both = RasterizerDescription.CullNone; both.MultisampleEnable = key.SampleCount > 1;
            var back = both; back.CullMode = CullMode.Back; back.FrontCounterClockwise = key.FrontCounterClockwise;
            var front = back; front.CullMode = CullMode.Front;
            var shadowBothRaster = RasterizerDescription.CullNone;
            var primaryShadowBackRaster = shadowBothRaster; primaryShadowBackRaster.CullMode = CullMode.Back; primaryShadowBackRaster.FrontCounterClockwise = key.PrimaryShadowFrontCounterClockwise;
            var nativeShadowBackRaster = shadowBothRaster; nativeShadowBackRaster.CullMode = CullMode.Back; nativeShadowBackRaster.FrontCounterClockwise = true;
            var depth = DepthStencilDescription.Default; depth.DepthFunc = ComparisonFunction.LessEqual; depth.DepthWriteMask = o.WriteDepth ? DepthWriteMask.All : DepthWriteMask.Zero;
            if (key.Stencil)
            {
                depth.StencilEnable = true; depth.StencilReadMask = 255; depth.StencilWriteMask = 255;
                depth.FrontFace.StencilFunc = ComparisonFunction.Always; depth.FrontFace.StencilPassOp = StencilOperation.Replace; depth.BackFace = depth.FrontFace;
            }
            var translucentDepth = depth; translucentDepth.DepthWriteMask = DepthWriteMask.Zero;
            var shadowDepth = DepthStencilDescription.Default; shadowDepth.DepthFunc = key.ShadowComparison == OriginalDepthComparison.Less ? ComparisonFunction.Less : ComparisonFunction.LessEqual; shadowDepth.DepthWriteMask = depth.DepthWriteMask;
            var groundDepth = depth; groundDepth.DepthFunc = ComparisonFunction.Less;
            if (key.Stencil) { groundDepth.FrontFace.StencilFunc = ComparisonFunction.Greater; groundDepth.BackFace = groundDepth.FrontFace; }

            ID3D12PipelineState Pso(string vs, string ps, InputLayoutDescription input, RasterizerDescription raster, DepthStencilDescription ds, BlendDescription blend, Format colorFormat, Format dsFormat, int psoSamples = 1)
            {
                runtime.PipelineCreations++;
                bool nativeShader = ps.Contains("Native", StringComparison.Ordinal);
                bool surfaceClustered = key.ClusteredLights && ps.StartsWith("PSSurface", StringComparison.Ordinal);
                var state = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
                {
                    RootSignature = root,
                    VertexShader = key.SubTexture && (vs is "VSSurface" or "VSNativeDepth") ? GetSubTextureFrameShader(vs, true, key.NativeLights, gi) : vs == "VSNativeDepth" ? GetNativeFrameShader(vs, true) : GetFrameShader(vs, true),
                    PixelShader = key.HasSkyEnvironment && ps.StartsWith("PSSurface", StringComparison.Ordinal) ? GetSkyFrameShader(ps, key, surfaceClustered) : key.PcfSoftShadow && ps.StartsWith("PSSurface", StringComparison.Ordinal) ? GetPcfShadowFrameShader(ps, key.NativeLights, gi, key.TextureMorph, key.SubTexture, key.CharacterToon, key.CharacterDirectPalette, surfaceClustered) : key.CharacterDirectPalette && ps.StartsWith("PSSurface", StringComparison.Ordinal) ? GetCharacterDirectPaletteShader(ps, gi, key.TextureMorph, key.SubTexture, key.CharacterToon, surfaceClustered) : key.CharacterToon && ps.StartsWith("PSSurface", StringComparison.Ordinal) ? GetCharacterToonFrameShader(ps, key.NativeLights, gi, key.TextureMorph, key.SubTexture, surfaceClustered) : key.SubTexture && (ps.StartsWith("PSSurface", StringComparison.Ordinal) || ps == "PSNativeDepth") ? GetSubTextureFrameShader(ps, false, key.NativeLights, gi, surfaceClustered) : key.TextureMorph && ps.StartsWith("PSSurface", StringComparison.Ordinal) ? GetTextureMorphFrameShader(ps, key.NativeLights, gi, surfaceClustered) : nativeShader ? GetNativeFrameShader(ps, false, surfaceClustered) : gi && ps == "PSSurfaceGi" ? GetGiFrameShader(ps, false) : GetFrameShader(ps, false),
                    InputLayout = input,
                    BlendState = blend,
                    SampleMask = uint.MaxValue,
                    RasterizerState = raster,
                    DepthStencilState = ds,
                    PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                    RenderTargetFormats = [colorFormat],
                    DepthStencilFormat = dsFormat,
                    SampleDescription = new(psoSamples, 0),
                });
                created.Add(state); return state;
            }
            string surfacePixel = key.NativeLights ? (gi ? "PSSurfaceGiNative" : "PSSurfaceNative") : (gi ? "PSSurfaceGi" : "PSSurface");
            var surfaceBack = Pso("VSSurface", surfacePixel, layout, back, depth, FrameBlend(o.BlendMode, o.AlphaOutput), surfaceFormat, depthFormat, key.SampleCount);
            var surfaceBoth = Pso("VSSurface", surfacePixel, layout, both, depth, FrameBlend(o.BlendMode, o.AlphaOutput), surfaceFormat, depthFormat, key.SampleCount);
            var surfaceTranslucentBack = o.WriteDepth ? Pso("VSSurface", surfacePixel, layout, back, translucentDepth, FrameBlend(o.BlendMode, o.AlphaOutput), surfaceFormat, depthFormat, key.SampleCount) : surfaceBack;
            var surfaceTranslucentBoth = o.WriteDepth ? Pso("VSSurface", surfacePixel, layout, both, translucentDepth, FrameBlend(o.BlendMode, o.AlphaOutput), surfaceFormat, depthFormat, key.SampleCount) : surfaceBoth;
            var shadowBack = Pso("VSDepth", "PSDepth", positionLayout, primaryShadowBackRaster, shadowDepth, BlendDescription.Opaque, Format.R32_Float, Format.D24_UNorm_S8_UInt);
            var shadowBoth = Pso("VSDepth", "PSDepth", positionLayout, shadowBothRaster, shadowDepth, BlendDescription.Opaque, Format.R32_Float, Format.D24_UNorm_S8_UInt);
            var ground = Pso("VSGround", "PSColor", positionLayout, both, groundDepth, key.GroundBlend || o.AlphaOutput == FrameAlphaOutput.Straight ? FrameBlend(OriginalAlphaBlendMode.Normal, o.AlphaOutput) : BlendDescription.Opaque, surfaceFormat, depthFormat, key.SampleCount);
            ID3D12PipelineState? nativeShadowBack = null, nativeShadowBoth = null;
            if (key.NativeLights)
            {
                nativeShadowBack = Pso("VSNativeDepth", "PSNativeDepth", layout, nativeShadowBackRaster, DepthStencilDescription.Default, BlendDescription.Opaque, Format.R32_Float, Format.D32_Float);
                nativeShadowBoth = Pso("VSNativeDepth", "PSNativeDepth", layout, shadowBothRaster, DepthStencilDescription.Default, BlendDescription.Opaque, Format.R32_Float, Format.D32_Float);
            }
            var outlineRoot = runtime.CreateRootSignature(new RootSignatureDescription(RootSignatureFlags.AllowInputAssemblerInputLayout, [new RootParameter(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All)]), RootSignatureVersion.Version10); created.Add(outlineRoot);
            var outlineShader = GetOutlineShaders(); runtime.PipelineCreations++;
            var outlineLayout = new InputLayoutDescription([new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new("TEXCOORD", 2, Format.R32G32B32A32_Float, 0, 1)]);
            var outline = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription { RootSignature = outlineRoot, VertexShader = outlineShader.Vertex, PixelShader = outlineShader.Pixel, InputLayout = outlineLayout, BlendState = FrameBlend(o.BlendMode, o.AlphaOutput), SampleMask = uint.MaxValue, RasterizerState = front, DepthStencilState = depth, PrimitiveTopologyType = PrimitiveTopologyType.Triangle, RenderTargetFormats = [surfaceFormat], DepthStencilFormat = depthFormat, SampleDescription = new(key.SampleCount, 0) }); created.Add(outline);
            var result = new FramePipelines(root, surfaceBack, surfaceBoth, surfaceTranslucentBack, surfaceTranslucentBoth, shadowBack, shadowBoth, ground, new(outlineRoot, outline), nativeShadowBack, nativeShadowBoth, textureMorphRoot, pluginCbvRoot, pluginSrvTableRoot, pluginStructuredRoot, key, clusteredRoot, skyCbvRoot, skySrvTableRoot);
            framePipelines.Add(key, result);
            return result;
        }
        catch { for (int i = created.Count - 1; i >= 0; i--) created[i].Dispose(); throw; }
    }

    private readonly Dictionary<(string Entry, bool Native, bool Gi, bool Morph, bool SubTexture, bool CharacterToon, bool CharacterDirectPalette, bool Pcf, bool Clustered), byte[]> skyFrameShaders = [];

    private byte[] GetSkyFrameShader(string entry, FramePipelineKey key, bool clustered)
    {
        var shaderKey = (entry, key.NativeLights, key.Gi, key.TextureMorph, key.SubTexture, key.CharacterToon, key.CharacterDirectPalette, key.PcfSoftShadow, clustered);
        if (skyFrameShaders.TryGetValue(shaderKey, out var found)) return found;
        var compiled = OriginalFrameShaders.CompileWithSkyEnvironment(
            entry, key.NativeLights, key.Gi, key.TextureMorph, key.SubTexture,
            key.CharacterToon, key.CharacterDirectPalette, key.PcfSoftShadow, clustered);
        runtime.ShaderCompilations++;
        skyFrameShaders.Add(shaderKey, compiled);
        return compiled;
    }

    private static BlendDescription FrameBlend(OriginalAlphaBlendMode mode, FrameAlphaOutput alpha = FrameAlphaOutput.LegacyMax)
    {
        var blend = BlendDescription.Opaque; blend.RenderTarget = (RenderTargetBlendDescription[])blend.RenderTarget.Clone(); var target = blend.RenderTarget[0]; target.BlendEnable = true;
        target.SrcBlend = Blend.SourceAlpha; target.DestBlend = mode == OriginalAlphaBlendMode.Additive ? Blend.One : Blend.InverseSourceAlpha; target.BlendOp = BlendOperation.Add;
        target.SrcBlendAlpha = Blend.One; target.DestBlendAlpha = alpha == FrameAlphaOutput.Straight ? Blend.InverseSourceAlpha : Blend.One;
        target.BlendOpAlpha = alpha == FrameAlphaOutput.Straight ? BlendOperation.Add : BlendOperation.Max; blend.RenderTarget[0] = target; return blend;
    }

    internal static (byte[] Vertex, byte[] Pixel) CompilePrimaryShadowCutoutShaders()
    {
        const string cutoutHlsl = "\nstruct DepthCutoutOutput { float4 Position:SV_POSITION; float4 LightClip:TEXCOORD0; float2 Uv:TEXCOORD1; };\n"
            + "DepthCutoutOutput VSDepthCutout(float3 position:POSITION, float2 uv:TEXCOORD0) { DepthCutoutOutput o; o.Position=mul(float4(position,1),LightViewProjection); o.LightClip=o.Position; o.Uv=uv; return o; }\n"
            + "float4 PSDepthCutout(DepthCutoutOutput v):SV_Target { float alpha=EgColor.a*DiffuseMap.Sample(SelectedSampler,v.Uv).a; clip(alpha-Options.x); return float4(v.LightClip.z/v.LightClip.w,0,0,1); }\n";
        string source = OriginalFrameShaders.SourceWithLine + cutoutHlsl;
        return (
            D3D12FxcShaderCache.Compile(source, "VSDepthCutout", "OriginalFrameShadowCutout.hlsl", "vs_5_1",
                ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness),
            D3D12FxcShaderCache.Compile(source, "PSDepthCutout", "OriginalFrameShadowCutout.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness));
    }

    private (byte[] Vertex, byte[] Pixel) GetPrimaryShadowCutoutShaders()
    {
        if (primaryShadowCutoutShaders is { } found) return found;
        var compiled = CompilePrimaryShadowCutoutShaders();
        runtime.ShaderCompilations += 2;
        primaryShadowCutoutShaders = compiled;
        return compiled;
    }

    private (ID3D12PipelineState Back, ID3D12PipelineState Both) GetPrimaryShadowCutoutPipelines(FramePipelines pipeline)
    {
        var key = pipeline.Key;
        if (primaryShadowCutoutPipelines.TryGetValue(key, out var found)) return found;
        var shaders = GetPrimaryShadowCutoutShaders();
        var depthLayout = new InputLayoutDescription([
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
        ]);
        var bothRaster = RasterizerDescription.CullNone;
        var backRaster = bothRaster;
        backRaster.CullMode = CullMode.Back;
        backRaster.FrontCounterClockwise = key.PrimaryShadowFrontCounterClockwise;
        var shadowDepth = DepthStencilDescription.Default;
        shadowDepth.DepthFunc = key.ShadowComparison == OriginalDepthComparison.Less ? ComparisonFunction.Less : ComparisonFunction.LessEqual;
        shadowDepth.DepthWriteMask = key.WriteDepth ? DepthWriteMask.All : DepthWriteMask.Zero;
        ID3D12PipelineState Create(RasterizerDescription raster)
        {
            runtime.PipelineCreations++;
            return runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = pipeline.Root,
                VertexShader = shaders.Vertex,
                PixelShader = shaders.Pixel,
                InputLayout = depthLayout,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = shadowDepth,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R32_Float],
                DepthStencilFormat = Format.D24_UNorm_S8_UInt,
                SampleDescription = new(1, 0),
            });
        }
        var back = Create(backRaster);
        try
        {
            var pair = (back, Create(bothRaster));
            primaryShadowCutoutPipelines.Add(key, pair);
            return pair;
        }
        catch
        {
            back.Dispose();
            throw;
        }
    }

    private void DisposeFramePipelines()
    {
        DisposePluginSurfacePipelines();
        foreach (var pair in primaryShadowCutoutPipelines.Values)
        {
            pair.Both.Dispose();
            pair.Back.Dispose();
        }
        primaryShadowCutoutPipelines.Clear();
        primaryShadowCutoutShaders = null;
        foreach (var p in framePipelines.Values)
        {
            p.NativeShadowBoth?.Dispose(); p.NativeShadowBack?.Dispose(); p.Outline.State.Dispose(); p.Outline.Root.Dispose();
            p.Ground.Dispose(); p.ShadowBoth.Dispose(); p.ShadowBack.Dispose();
            if (!ReferenceEquals(p.SurfaceTranslucentBoth, p.SurfaceBoth)) p.SurfaceTranslucentBoth.Dispose();
            if (!ReferenceEquals(p.SurfaceTranslucentBack, p.SurfaceBack)) p.SurfaceTranslucentBack.Dispose();
            p.SurfaceBoth.Dispose(); p.SurfaceBack.Dispose(); p.Root.Dispose();
        }
        framePipelines.Clear();
    }
}
