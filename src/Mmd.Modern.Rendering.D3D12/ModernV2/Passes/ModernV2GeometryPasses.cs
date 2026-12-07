using System.Numerics;
using System.Runtime.InteropServices;
using Mmd.Modern.Core;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Mmd.Modern.Rendering.D3D12.ModernV2.Passes;

/// <summary>
/// Records Modern V2 geometry & shadow passes using the single global Root Signature 1.1
/// and DXC SM6.0+ shaders (zero StaticSamplers -> full ID3D12PipelineLibrary disk caching).
/// </summary>
internal sealed class ModernV2GeometryPasses(ModernV2ShaderLibrary shaders, ModernV2Bindless bindless)
{
    private static readonly Format[] BaseMrtFormats =
    [
        Format.R16G16B16A16_Float, // ColorHdr
        Format.R16G16B16A16_Float, // WorldNormal
        Format.R32G32_Float,       // Velocity
        Format.R8G8B8A8_UNorm,     // SemanticMask
    ];

    private byte[]? shadowVs, shadowPs;
    private byte[]? baseVsStd, basePsStd;
    private byte[]? baseVsExt, basePsExt;
    private byte[]? eyeOverHairPsStd, eyeOverHairPsExt;
    private byte[]? outlineVsStd, outlineVsExt, outlinePs;

    internal int RecordShadowDepthPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        IReadOnlyList<int> drawMaterialIndices,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        uint projectionMode,
        bool frontCounterClockwise,
        bool applyDepthBias,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld)
    {
        if (drawMaterialIndices.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, projectionMode, 0);
        commands.OMSetRenderTargets(Array.Empty<CpuDescriptorHandle>(), dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, checked(scene.VertexCount * 32), 32));
        commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));

        var psoSingle = GetShadowPso(doubleSided: false, frontCounterClockwise, applyDepthBias);
        var psoDouble = GetShadowPso(doubleSided: true, frontCounterClockwise, applyDepthBias);
        ID3D12PipelineState? activePso = null;
        int draws = 0;

        for (int idx = 0; idx < drawMaterialIndices.Count; idx++)
        {
            var rm = prepared.Materials[drawMaterialIndices[idx]];
            var pso = rm.IsShadowDoubleSided ? psoDouble : psoSingle;
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordNativeLightShadowAtlasPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle dsvHandle,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld)
    {
        if (prepared.NativeShadowFaces.Count == 0 || prepared.NativeShadowCasters.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, 5u, 0);
        commands.OMSetRenderTargets(Array.Empty<CpuDescriptorHandle>(), dsvHandle);
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, checked(scene.VertexCount * 32), 32));
        commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));

        bool fcc = scene.World.GetDeterminant() >= 0f;
        var psoSingle = GetShadowPso(doubleSided: false, fcc, applyBias: false);
        var psoDouble = GetShadowPso(doubleSided: true, fcc, applyBias: false);
        ID3D12PipelineState? activePso = null;

        var casterCbvs = new ulong[prepared.NativeShadowCasters.Count];
        for (int k = 0; k < prepared.NativeShadowCasters.Count; k++)
        {
            var rm = prepared.Materials[prepared.NativeShadowCasters[k]];
            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            casterCbvs[k] = context.UploadConstants(drawCb);
        }

        int draws = 0;
        for (int f = 0; f < prepared.NativeShadowFaces.Count; f++)
        {
            var face = prepared.NativeShadowFaces[f];
            commands.RSSetViewport(face.X, face.Y, face.Size, face.Size, 0, 1);
            commands.RSSetScissorRect(new RawRect(face.X, face.Y, face.X + face.Size, face.Y + face.Size));
            commands.SetGraphicsRoot32BitConstant(ModernV2Bindless.RootParamConstants, (uint)face.MatrixIndex, 1);

            for (int k = 0; k < prepared.NativeShadowCasters.Count; k++)
            {
                var rm = prepared.Materials[prepared.NativeShadowCasters[k]];
                var pso = rm.IsShadowDoubleSided ? psoDouble : psoSingle;
                if (!ReferenceEquals(activePso, pso))
                {
                    commands.SetPipelineState(pso);
                    activePso = pso;
                }
                commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, casterCbvs[k]);
                commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
                draws++;
            }
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordOpaqueBasePass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.OpaqueDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingle = GetOpaqueBasePso(doubleSided: false, fcc, hasExtras, sampleCount);
        var psoDouble = GetOpaqueBasePso(doubleSided: true, fcc, hasExtras, sampleCount);
        ID3D12PipelineState? activePso = null;
        uint activeStencil = uint.MaxValue;
        int draws = 0;

        for (int idx = 0; idx < prepared.OpaqueDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.OpaqueDraws[idx]];
            var pso = rm.PluginSurfaceShader is { } plugSpec
                ? GetOpaqueBasePso(rm.IsDoubleSided, fcc, hasExtras, sampleCount, plugSpec)
                : (rm.IsDoubleSided ? psoDouble : psoSingle);
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            uint stencilRef = rm.CoreRole switch
            {
                MaterialSemanticRole.Hair => ModernV2StencilBits.HairMaskBit,
                MaterialSemanticRole.Face => ModernV2StencilBits.FaceMaskBit,
                _ => 0u,
            };
            if (activeStencil != stencilRef)
            {
                commands.OMSetStencilRef((int)stencilRef);
                activeStencil = stencilRef;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordEyeOverHairPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.EyeOverHairDraws.Count == 0 || prepared.HairDepthDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.OMSetStencilRef(ModernV2StencilBits.HairMaskBit);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingle = GetEyeOverHairPso(doubleSided: false, fcc, hasExtras, sampleCount);
        var psoDouble = GetEyeOverHairPso(doubleSided: true, fcc, hasExtras, sampleCount);
        ID3D12PipelineState? activePso = null;
        int draws = 0;

        for (int idx = 0; idx < prepared.EyeOverHairDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.EyeOverHairDraws[idx]];
            var pso = rm.PluginSurfaceShader is { } plugSpec
                ? GetEyeOverHairPso(rm.IsDoubleSided, fcc, hasExtras, sampleCount, plugSpec)
                : (rm.IsDoubleSided ? psoDouble : psoSingle);
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordPreOutlinePass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.OutlineDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var defaultPso = GetOutlinePso(fcc, hasExtras, sampleCount);
        ID3D12PipelineState? activePso = null;
        int draws = 0;

        for (int idx = 0; idx < prepared.OutlineDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.OutlineDraws[idx]];
            var pso = rm.PluginOutlineShader is { } plugSpec
                ? GetOutlinePso(fcc, hasExtras, sampleCount, plugSpec)
                : defaultPso;
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }
            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    internal int RecordTranslucentPass(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2PreparedScene prepared,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        CpuDescriptorHandle[] rtvHandles,
        CpuDescriptorHandle dsvHandle,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        int sampleCount = 1)
    {
        if (prepared.TranslucentDraws.Count == 0)
            return 0;

        var commands = context.Commands;
        var scene = frame.Surface.Snapshot;
        bool hasExtras = prepared.VertexExtrasBuffer is not null;
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);

        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(rtvHandles, dsvHandle);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.OMSetStencilRef(ModernV2StencilBits.HairMaskBit);
        BindVertexAndIndexBuffers(commands, scene, vertexBuffer, prevVertexBuffer, indexBuffer, prepared.VertexExtrasBuffer);

        var psoSingle = GetTranslucentPso(doubleSided: false, fcc, hasExtras, writeHairStencil: false, sampleCount);
        var psoDouble = GetTranslucentPso(doubleSided: true, fcc, hasExtras, writeHairStencil: false, sampleCount);
        ID3D12PipelineState? activePso = null;
        int draws = 0;

        for (int idx = 0; idx < prepared.TranslucentDraws.Count; idx++)
        {
            var rm = prepared.Materials[prepared.TranslucentDraws[idx]];
            bool writeHairStencil = MaterialSemanticClassifier.CastsHairOnFaceShadow(rm.CoreRole);
            var pso = rm.PluginSurfaceShader is { } plugSpec
                ? GetTranslucentPso(rm.IsDoubleSided, fcc, hasExtras, writeHairStencil, sampleCount, plugSpec)
                : (writeHairStencil
                    ? GetTranslucentPso(rm.IsDoubleSided, fcc, hasExtras, writeHairStencil: true, sampleCount)
                    : (rm.IsDoubleSided ? psoDouble : psoSingle));
            if (!ReferenceEquals(activePso, pso))
            {
                commands.SetPipelineState(pso);
                activePso = pso;
            }

            var drawCb = BuildDrawConstants(frame, rm, options, prevWorld, prepared.AdditionalUvBufferSrv);
            commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(drawCb));
            commands.DrawIndexedInstanced(rm.Material.IndexCount, 1, rm.Material.StartIndex, 0, 0);
            draws++;
        }

        commands.UnsetRenderTargets();
        return draws;
    }

    private static void BindVertexAndIndexBuffers(
        ID3D12GraphicsCommandList commands,
        SceneSnapshot scene,
        ID3D12Resource vertexBuffer,
        ID3D12Resource prevVertexBuffer,
        ID3D12Resource indexBuffer,
        ID3D12Resource? extrasBuffer)
    {
        int vertexBytes = checked(scene.VertexCount * 32);
        if (extrasBuffer is not null)
        {
            int extraStride = Marshal.SizeOf<ModernV2VertexExtra>();
            commands.IASetVertexBuffers(0, [
                new VertexBufferView(vertexBuffer.GPUVirtualAddress, vertexBytes, 32),
                new VertexBufferView(extrasBuffer.GPUVirtualAddress, checked(scene.VertexCount * extraStride), extraStride),
            ]);
        }
        else
        {
            commands.IASetVertexBuffers(0, new VertexBufferView(vertexBuffer.GPUVirtualAddress, vertexBytes, 32));
        }
        commands.IASetVertexBuffers(2, new VertexBufferView(prevVertexBuffer.GPUVirtualAddress, vertexBytes, 32));
        commands.IASetIndexBuffer(new IndexBufferView(indexBuffer.GPUVirtualAddress, checked(scene.Indices.Length * 4), Format.R32_UInt));
    }

    private static ModernV2DrawConstants BuildDrawConstants(
        OriginalFrameScene frame,
        ModernV2ResolvedMaterial rm,
        ModernV2Options options,
        Matrix4x4 prevWorld,
        uint additionalUvBufferSrv)
    {
        var scene = frame.Surface.Snapshot;
        var world = scene.World;
        Matrix4x4 normalWorld = Matrix4x4.Invert(world, out var invW) ? Matrix4x4.Transpose(invW) : Matrix4x4.Identity;

        var mat = rm.Material;
        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;

        Vector4 baseColorLinear = ModernV2SceneAnalyzer.SrgbToLinear(mat.Diffuse);
        Vector3 ambientLinear = ModernV2SceneAnalyzer.SrgbToLinear(mat.Ambient);
        Vector3 specLinear = ModernV2SceneAnalyzer.SrgbToLinear(mat.Specular);
        var toonFactor = rm.Binding.TextureFactors.Toon;
        Vector3 toonShadowBase = mat.ToonRamp?.ShadowColorOverride is { } shadowOverride
            ? (toonFactor.IsIdentity
                ? shadowOverride
                : new Vector3(
                    shadowOverride.X * toonFactor.Multiply.X + toonFactor.Add.X,
                    shadowOverride.Y * toonFactor.Multiply.Y + toonFactor.Add.Y,
                    shadowOverride.Z * toonFactor.Multiply.Z + toonFactor.Add.Z))
            : D3D12OriginalStyleRenderer.ResolveTextureMorphToon(rm.Binding);
        Vector3 toonShadowLinear = ModernV2SceneAnalyzer.SrgbToLinear(toonShadowBase);

        Vector3 outlineColorLinear = new(0.04f, 0.03f, 0.035f);
        float outlineAlpha = 1.0f;
        float rawWidth = 1.0f;
        bool hasOutlineWidth = false;
        if (frame.Outline is { Materials: { } outlineMats } && rm.Index < outlineMats.Count)
        {
            var om = outlineMats[rm.Index];
            outlineColorLinear = ModernV2SceneAnalyzer.SrgbToLinear(new Vector3(om.Color.X, om.Color.Y, om.Color.Z));
            outlineAlpha = float.IsFinite(om.Color.W) ? Math.Clamp(om.Color.W, 0f, 1f) : 1f;
            rawWidth = float.IsFinite(om.Width) && om.Width > 0f ? om.Width * 1.45f : 0f;
            hasOutlineWidth = true;
        }
        if (rm.Flags.CharacterOutlineStyle is { } style)
        {
            if (style.Color is { } styleCol)
            {
                outlineColorLinear = ModernV2SceneAnalyzer.SrgbToLinear(new Vector3(styleCol.X, styleCol.Y, styleCol.Z));
                outlineAlpha = float.IsFinite(styleCol.W) ? Math.Clamp(styleCol.W, 0f, 1f) : 1f;
            }
            rawWidth = float.IsFinite(style.Width) && style.Width > 0f ? (style.Width / 0.18f) * 1.35f : 0f;
            hasOutlineWidth = true;
        }
        float roleWidthScale = rm.CoreRole switch
        {
            MaterialSemanticRole.Face => 0.55f,
            MaterialSemanticRole.Hair => 0.80f,
            _ => 1.00f,
        };
        float widthScale = float.IsFinite(rm.Flags.OutlineWidthScale) ? MathF.Max(rm.Flags.OutlineWidthScale, 0f) : 0f;
        float outlineWidth = hasOutlineWidth
            ? Math.Clamp(MathF.Min(rawWidth, 4.5f) * widthScale * roleWidthScale, 0f, 6.0f)
            : Math.Clamp(rawWidth * widthScale * roleWidthScale, 0f, 6.0f);

        float sphereNormalBlend = rm.SphereNormalOverride
            ?? (rm.CoreRole == MaterialSemanticRole.Face && shadowOpts.EnableSphereNormalFace
                ? shadowOpts.SphereNormalFaceStrength
                : 0f);
        float hairReceiveWeight = rm.HairReceiveOverride
            ?? (MaterialSemanticClassifier.ReceivesHairOnFaceShadow(rm.CoreRole) && shadowOpts.EnableHairOnFaceShadow
                ? 1.0f
                : 0f);
        float rimWeight = rm.RimWeightOverride
            ?? (MaterialSemanticClassifier.ReceivesDepthRim(rm.CoreRole) ? 1f : 0f);

        Vector4 toonUv = rm.ToonUvTransform;
        Vector4 mulFactor = rm.Binding.TextureFactors.Diffuse.Multiply;
        Vector4 addFactor = rm.Binding.TextureFactors.Diffuse.Add;
        Vector4 sphereMulFactor = rm.Binding.TextureFactors.Sphere.Multiply;
        Vector4 sphereAddFactor = rm.Binding.TextureFactors.Sphere.Add;
        Vector4 toonMulFactor = toonFactor.Multiply;
        Vector4 toonAddFactor = toonFactor.Add;

        return new ModernV2DrawConstants
        {
            World = world,
            PrevWorld = prevWorld,
            NormalWorld = normalWorld,
            BaseColor = baseColorLinear,
            AmbientAndConvergence = new Vector4(ambientLinear, lightOpts.AmbientFloorConvergence),
            SpecularAndPower = new Vector4(specLinear, float.IsFinite(mat.Shininess) ? MathF.Max(mat.Shininess, 1f) : 1f),
            EmissionAndCutoff = new Vector4(
                ModernV2SceneAnalyzer.SanitizeFiniteNonNegative(mat.Emission),
                float.IsFinite(mat.AlphaCutoff) ? Math.Clamp(mat.AlphaCutoff, 0f, 1f) : 0f),
            ToonShadowColorAndSharp = new Vector4(toonShadowLinear, rm.IsCharacter ? 10.0f : 3.0f),
            RimColorAndWeight = new Vector4(1f, 0.96f, 0.92f, rimWeight),
            OutlineColorAndWidth = new Vector4(outlineColorLinear, outlineWidth),
            OutlineParams = new Vector4(outlineAlpha, 0f, 0f, 0f),
            FaceBasisForward = new Vector4(rm.FaceForwardWorld, sphereNormalBlend),
            FaceBasisRight = new Vector4(rm.FaceRightWorld, (rm.MaterialFlags & ModernV2MaterialFlags.HasFaceSdfTex) != 0 ? 1f : 0f),
            FaceCenterWorld = new Vector4(rm.FaceCenterWorld, hairReceiveWeight),
            ToonUvTransform = toonUv,
            DiffuseMulFactor = mulFactor,
            DiffuseAddFactor = addFactor,
            SphereMulFactor = sphereMulFactor,
            SphereAddFactor = sphereAddFactor,
            ToonMulFactor = toonMulFactor,
            ToonAddFactor = toonAddFactor,
            TexIndices0 = new UInt4(rm.DiffuseTexIdx, rm.ToonTexIdx, rm.SphereTexIdx, rm.FaceSdfTexIdx),
            TexIndices1 = new UInt4(uint.MaxValue, uint.MaxValue, rm.DiffuseSamplerIdx, rm.ToonSamplerIdx),
            MaterialMeta = new UInt4((uint)rm.GpuRole, (uint)rm.SemanticFlags, (uint)rm.MaterialFlags, (uint)rm.Index),
            ReactiveAndPolicy = new Vector4(rm.ReactiveWeight, rm.AoWeight, rm.StageLightResponse, rm.IsDoubleSided ? 1f : 0f),
            PluginTexIndices0 = rm.PluginTex0.X == 0u && rm.PluginTex0.Y == 0u && rm.PluginTex0.Z == 0u && rm.PluginTex0.W == 0u && rm.PluginSurfaceShader is null
                ? new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue)
                : rm.PluginTex0,
            PluginTexIndices1 = rm.PluginTex1.X == 0u && rm.PluginTex1.Y == 0u && rm.PluginTex1.Z == 0u && rm.PluginTex1.W == 0u && rm.PluginSurfaceShader is null
                ? new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue)
                : rm.PluginTex1,
            PluginBufferMeta = new UInt4(rm.PluginBufferSrv, rm.PluginBufferBytes, rm.PluginTexCount, rm.PluginFeatureFlags),
            LightReceiverMeta = new UInt4(rm.LightReceiverMask, rm.AutoCharacterLightMask, unchecked((uint)BitConverter.SingleToInt32Bits(rm.AmbientFeedbackScale)), additionalUvBufferSrv),
        };
    }

    private ID3D12PipelineState GetShadowPso(bool doubleSided, bool fcc, bool applyBias)
    {
        string key = $"v2:shadow:ds={doubleSided}:fcc={fcc}:bias={applyBias}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            shadowVs ??= shaders.CompileVertex("ShadowDepth.hlsl", "VSDepth");
            shadowPs ??= shaders.CompilePixel("ShadowDepth.hlsl", "PSDepthCutout");
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;
            raster.DepthBias = applyBias ? 8 : 0;
            raster.SlopeScaledDepthBias = applyBias ? 0.38f : 0f;
            return new GraphicsPipelineStateDescription
            {
                InputLayout = ModernV2ShaderLibrary.ShadowVertexInputLayout,
                VertexShader = shadowVs,
                PixelShader = shadowPs,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = DepthStencilDescription.Default,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [],
                DepthStencilFormat = Format.D32_Float,
                SampleDescription = new(1, 0),
            };
        });
    }

    private ID3D12PipelineState GetOpaqueBasePso(bool doubleSided, bool fcc, bool hasExtras, int sampleCount = 1, ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:base:opaque:ds={doubleSided}:fcc={fcc}:ext={hasExtras}{msaaTag}"
            : $"v2:base:opaque:plug={pluginSpec.ModuleId}:ds={doubleSided}:fcc={fcc}:ext={hasExtras}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, defaultPs) = GetBaseShaders(hasExtras);
            byte[] ps = pluginSpec is not null
                ? shaders.CompilePluginPixel(pluginSpec, hasExtras, ModernV2ShaderAbi.DefaultPixelEntry)
                : defaultPs;
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;

            var ds = DepthStencilDescription.Default;
            ds.DepthFunc = ComparisonFunction.LessEqual;
            ds.StencilEnable = true;
            ds.StencilReadMask = 0xFF;
            ds.StencilWriteMask = 0xFF;
            var stencilOp = new DepthStencilOperationDescription(
                StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Replace, ComparisonFunction.Always);
            ds.FrontFace = stencilOp;
            ds.BackFace = stencilOp;

            // Blend RT0 so soft-edge PMX eyelashes/blush decals blend cleanly while solid alpha==1 pixels overwrite identically;
            // keep G-Buffer MRTs (Normal, Velocity, SemanticMask) opaque non-blended.
            var blend = new BlendDescription { IndependentBlendEnable = true };
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.SourceAlpha,
                DestBlend = Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };
            blend.RenderTarget[3] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D24_UNorm_S8_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetEyeOverHairPso(bool doubleSided, bool fcc, bool hasExtras, int sampleCount = 1, ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:eye-over-hair:ds={doubleSided}:fcc={fcc}:ext={hasExtras}{msaaTag}"
            : $"v2:eye-over-hair:plug={pluginSpec.ModuleId}:ds={doubleSided}:fcc={fcc}:ext={hasExtras}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, _) = GetBaseShaders(hasExtras);
            var ps = pluginSpec is not null
                ? shaders.CompilePluginPixel(pluginSpec, hasExtras, ModernV2ShaderAbi.DefaultEyeOverHairEntry)
                : GetEyeOverHairPs(hasExtras);
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;

            // Render behind Hair (DepthWriteMask = Zero) where Stencil == HairMaskBit; PSEyeOverHair also validates against rgHairDepth
            // so alpha-textured hair (which writes HairMaskBit without writing SceneDepth) properly reveals occluded eyes/brows.
            var ds = new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.Always,
                StencilEnable = true,
                StencilReadMask = ModernV2StencilBits.HairMaskBit,
                StencilWriteMask = 0,
                FrontFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep, ComparisonFunction.Equal),
                BackFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep, ComparisonFunction.Equal),
            };

            var blend = new BlendDescription { IndependentBlendEnable = true };
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.SourceAlpha,
                DestBlend = Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[3] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D24_UNorm_S8_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetOutlinePso(bool fcc, bool hasExtras, int sampleCount = 1, ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:outline:fcc={fcc}:ext={hasExtras}{msaaTag}"
            : $"v2:outline:plug={pluginSpec.ModuleId}:fcc={fcc}:ext={hasExtras}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var vs = hasExtras
                ? (outlineVsExt ??= shaders.CompileVertex("OutlinePass.hlsl", "VSOutline",
                    new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }))
                : (outlineVsStd ??= shaders.CompileVertex("OutlinePass.hlsl", "VSOutline"));
            byte[] ps = pluginSpec is not null
                ? shaders.CompilePluginOutlinePixel(pluginSpec)
                : (outlinePs ??= shaders.CompilePixel("OutlinePass.hlsl", "PSOutline"));

            // Inverted hull: cull front faces, render back faces extruded outward along SmoothNormal.
            var raster = RasterizerDescription.CullClockwise;
            raster.CullMode = CullMode.Front;
            raster.FrontCounterClockwise = fcc;
            raster.DepthBias = CharacterOutlineRasterization.DepthBias;
            raster.SlopeScaledDepthBias = 0.5f;

            var ds = DepthStencilDescription.Default;
            ds.DepthFunc = ComparisonFunction.LessEqual;

            var blend = new BlendDescription { IndependentBlendEnable = true };
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.One,
                DestBlend = Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };
            blend.RenderTarget[3] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.All };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D24_UNorm_S8_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private ID3D12PipelineState GetTranslucentPso(bool doubleSided, bool fcc, bool hasExtras, bool writeHairStencil = false, int sampleCount = 1, ModernV2PluginSurfaceShaderSpec? pluginSpec = null)
    {
        string msaaTag = sampleCount > 1 ? $":ms={sampleCount}" : string.Empty;
        string key = pluginSpec is null
            ? $"v2:base:trans:ds={doubleSided}:fcc={fcc}:ext={hasExtras}:hs={writeHairStencil}{msaaTag}"
            : $"v2:base:trans:plug={pluginSpec.ModuleId}:ds={doubleSided}:fcc={fcc}:ext={hasExtras}:hs={writeHairStencil}{msaaTag}";
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            var (vs, defaultPs) = GetBaseShaders(hasExtras);
            byte[] ps = pluginSpec is not null
                ? shaders.CompilePluginPixel(pluginSpec, hasExtras, ModernV2ShaderAbi.DefaultPixelEntry)
                : defaultPs;
            var raster = RasterizerDescription.CullCounterClockwise;
            raster.CullMode = doubleSided ? CullMode.None : CullMode.Back;
            raster.FrontCounterClockwise = fcc;

            // Translucent NEVER writes depth (DepthWriteMask.Zero!), but Hair still writes HairMaskBit stencil for Eye-over-Hair.
            var ds = new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.Zero,
                DepthFunc = ComparisonFunction.LessEqual,
                StencilEnable = writeHairStencil,
            };
            if (writeHairStencil)
            {
                ds.StencilReadMask = 0xFF;
                ds.StencilWriteMask = ModernV2StencilBits.HairMaskBit;
                ds.FrontFace = new DepthStencilOperationDescription(
                    StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Replace, ComparisonFunction.Always);
                ds.BackFace = ds.FrontFace;
            }

            var blend = new BlendDescription { IndependentBlendEnable = true };
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.SourceAlpha,
                DestBlend = Blend.InverseSourceAlpha,
                BlendOp = BlendOperation.Add,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.InverseSourceAlpha,
                BlendOpAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            blend.RenderTarget[1] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            blend.RenderTarget[2] = new RenderTargetBlendDescription { RenderTargetWriteMask = ColorWriteEnable.None };
            // Raise ReactiveMask (Blue channel of SemanticMask) via Max blend without clobbering opaque Role/Flags underneath!
            blend.RenderTarget[3] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SrcBlend = Blend.One,
                DestBlend = Blend.One,
                BlendOp = BlendOperation.Max,
                SrcBlendAlpha = Blend.One,
                DestBlendAlpha = Blend.One,
                BlendOpAlpha = BlendOperation.Max,
                RenderTargetWriteMask = ColorWriteEnable.Blue,
            };

            return new GraphicsPipelineStateDescription
            {
                InputLayout = hasExtras ? ModernV2ShaderLibrary.ExtendedVertexInputLayout : ModernV2ShaderLibrary.StandardVertexInputLayout,
                VertexShader = vs,
                PixelShader = ps,
                BlendState = blend,
                SampleMask = uint.MaxValue,
                RasterizerState = raster,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = BaseMrtFormats,
                DepthStencilFormat = Format.D24_UNorm_S8_UInt,
                SampleDescription = new(sampleCount, 0),
            };
        });
    }

    private (byte[] Vs, byte[] Ps) GetBaseShaders(bool hasExtras)
    {
        if (hasExtras)
        {
            var defines = new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" };
            baseVsExt ??= shaders.CompileVertex("BasePass.hlsl", "VSMainV2", defines);
            basePsExt ??= shaders.CompilePixel("BasePass.hlsl", "PSMainV2", defines);
            return (baseVsExt, basePsExt);
        }
        baseVsStd ??= shaders.CompileVertex("BasePass.hlsl", "VSMainV2");
        basePsStd ??= shaders.CompilePixel("BasePass.hlsl", "PSMainV2");
        return (baseVsStd, basePsStd);
    }

    private byte[] GetEyeOverHairPs(bool hasExtras)
    {
        if (hasExtras)
        {
            var defines = new Dictionary<string, string?> { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" };
            return eyeOverHairPsExt ??= shaders.CompilePixel("BasePass.hlsl", "PSEyeOverHair", defines);
        }
        return eyeOverHairPsStd ??= shaders.CompilePixel("BasePass.hlsl", "PSEyeOverHair");
    }
}
