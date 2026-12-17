// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

/// <summary>
/// Non-GPU acceptance and regression tests for Stage A fixes:
/// - 32-bit TGA (descriptor &amp; 15) == 0 alpha decoding in EditorTextureLoader
/// - D3D12TextureMipmaps.PadTransparentRgb edge-color dilation
/// - OriginalStyleRenderer.IsTranslucentMaterial opacity/sphere/cutout classification
/// - D3D12ViewShaderPrewarm + D3D12ShaderPrewarmer V2 core &amp; plugin DXC warmup with #include resolution
/// - D3D12V2StylePluginAdapter forwarding of InlineTexture, BufferBindings, and GeometryInputs
/// </summary>
public sealed class ModernV2StageAFixesTests
{
    [Fact]
    public void EditorTextureLoaderDecodes32BitTgaZeroDescriptorPreservingMixedAlphaAndPromotingRgbx()
    {
        static byte[] Build32BitTga(int width, int height, byte descriptor, (byte B, byte G, byte R, byte A)[] bgraPixels)
        {
            var bytes = new byte[18 + width * height * 4];
            bytes[2] = 2; // Uncompressed TrueColor
            bytes[12] = (byte)(width & 0xFF);
            bytes[13] = (byte)((width >> 8) & 0xFF);
            bytes[14] = (byte)(height & 0xFF);
            bytes[15] = (byte)((height >> 8) & 0xFF);
            bytes[16] = 32;
            bytes[17] = descriptor;
            for (int i = 0; i < bgraPixels.Length; i++)
            {
                int off = 18 + i * 4;
                bytes[off + 0] = bgraPixels[i].B;
                bytes[off + 1] = bgraPixels[i].G;
                bytes[off + 2] = bgraPixels[i].R;
                bytes[off + 3] = bgraPixels[i].A;
            }
            return bytes;
        }

        // 1. Mixed (0,0,0,0) + (R,G,B,255) with descriptor = 0x20 ((descriptor & 15) == 0): must preserve (0,0,0,0).
        byte[] mixedTga = Build32BitTga(2, 1, 0x20, [(0, 0, 0, 0), (40, 120, 200, 255)]);
        var mixed = EditorTextureLoader.Decode(mixedTga, "mixed.tga", TestContext.Current.CancellationToken);
        Assert.Equal([0, 0, 0, 0, 200, 120, 40, 255], mixed.Rgba.ToArray());

        // 2. All-zero-alpha RGBX with descriptor = 0x20 ((descriptor & 15) == 0): must promote alpha to 255.
        byte[] rgbxTga = Build32BitTga(2, 1, 0x20, [(10, 20, 30, 0), (40, 120, 200, 0)]);
        var rgbx = EditorTextureLoader.Decode(rgbxTga, "rgbx.tga", TestContext.Current.CancellationToken);
        Assert.Equal([30, 20, 10, 255, 200, 120, 40, 255], rgbx.Rgba.ToArray());

        // 3. Completely empty (0,0,0,0) texture with descriptor = 0x00 ((descriptor & 15) == 0): must stay (0,0,0,0).
        byte[] emptyTga = Build32BitTga(2, 1, 0x00, [(0, 0, 0, 0), (0, 0, 0, 0)]);
        var empty = EditorTextureLoader.Decode(emptyTga, "empty.tga", TestContext.Current.CancellationToken);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0], empty.Rgba.ToArray());
    }

    [Fact]
    public void PadTransparentRgbDilatesNeighborColorsIntoZeroAlphaWithoutTouchingOpaqueOrAllZero()
    {
        // Mixed: top-left opaque coral (220, 140, 80, 255), remaining 3 texels (0, 0, 0, 0).
        byte[] mixed =
        [
            220, 140, 80, 255,   0, 0, 0, 0,
              0,   0,  0,   0,   0, 0, 0, 0,
        ];
        D3D12TextureMipmaps.PadTransparentRgb(2, 2, mixed);
        Assert.Equal(255, mixed[3]);
        for (int i = 1; i < 4; i++)
        {
            Assert.Equal(220, mixed[i * 4 + 0]);
            Assert.Equal(140, mixed[i * 4 + 1]);
            Assert.Equal(80, mixed[i * 4 + 2]);
            Assert.Equal(0, mixed[i * 4 + 3]);
        }

        // Opaque texture: completely unchanged.
        byte[] opaque = [10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 255];
        byte[] opaqueCopy = opaque.ToArray();
        D3D12TextureMipmaps.PadTransparentRgb(2, 2, opaqueCopy);
        Assert.Equal(opaque, opaqueCopy);

        // All-zero alpha: completely unchanged.
        byte[] allZero = [10, 20, 30, 0, 40, 50, 60, 0, 70, 80, 90, 0, 100, 110, 120, 0];
        byte[] allZeroCopy = allZero.ToArray();
        D3D12TextureMipmaps.PadTransparentRgb(2, 2, allZeroCopy);
        Assert.Equal(allZero, allZeroCopy);
    }

    [Fact]
    public void SphereMultiplyAndAddDoNotClassifyOpaqueCharacterMaterialsAsTranslucent()
    {
        var texOpaque = new SceneTexture("opaque", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var texZeroAlphaSphere = new SceneTexture("sphere-zero-alpha", 2, 2,
        [
            255, 128, 64, 0,  255, 128, 64, 0,
            255, 128, 64, 0,  255, 128, 64, 0,
        ]);
        var texBinaryCutout = new SceneTexture("binary-cutout", 2, 2,
        [
            255, 255, 255, 255,  0, 0, 0, 0,
            255, 255, 255, 255,  0, 0, 0, 0,
        ]);
        var cam = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 40f, LeftHanded: true);
        var verts = new SceneVertex[]
        {
            new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new( 1, -1, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 1,  1, 0), -Vector3.UnitZ, Vector2.One),
        };
        uint[] indices = [0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2];
        var mats = new[]
        {
            new SceneMaterial("SphereMul", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("SphereAdd", 3, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("BinaryCutout", 6, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 2, AlphaCutoff: 0f),
            new SceneMaterial("AlphaTestOverride", 9, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 1, AlphaCutoff: 0.5f),
        };
        var snap = new SceneSnapshot(verts, indices, mats, [texOpaque, texZeroAlphaSphere, texBinaryCutout], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 1, SphereMode: OriginalSphereMode.Multiply),
            new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 1, SphereMode: OriginalSphereMode.Add),
            new OriginalStyleMaterialBinding(Vector3.One),
            new OriginalStyleMaterialBinding(Vector3.One),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent },
        };
        var linearFrame = new OriginalFrameScene(
            new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearWrap)),
            null,
            null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, true, PipelineMode: RenderPipelineMode.ModernV2),
            flags);

        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(linearFrame, 0));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(linearFrame, 1));
        // R1.2: BinaryCutout (0/255 alpha) with AlphaCutoff: 0 under LinearWrap produces bilinear edge alpha in (0, 1) -> translucent!
        Assert.True(OriginalStyleHelpers.IsTranslucentMaterial(linearFrame, 2));
        Assert.Equal(new MaterialSurfaceClassification(IsTranslucent: true, IsAlphaTest: false),
            OriginalStyleHelpers.ClassifyMaterialSurface(linearFrame, 2));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(linearFrame, 3));

        // Under PointClamp, BinaryCutout with AlphaCutoff: 0 has no fractional bilinear edge -> opaque!
        var pointFrame = new OriginalFrameScene(
            new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            null, null, linearFrame.Options, flags);
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(pointFrame, 2));

        // With AlphaCutoff: 0.5f under LinearWrap, BinaryCutout becomes alpha-test opaque (IsTranslucent=false, IsAlphaTest=true).
        var cutoffSnap = snap.WithMaterials([mats[0], mats[1], mats[2] with { AlphaCutoff = 0.5f }, mats[3]]);
        var cutoffFrame = new OriginalFrameScene(
            new OriginalStyleScene(cutoffSnap, bindings, linearFrame.Surface.Profile),
            null, null, linearFrame.Options, flags);
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(cutoffFrame, 2));
        Assert.Equal(new MaterialSurfaceClassification(IsTranslucent: false, IsAlphaTest: true),
            OriginalStyleHelpers.ClassifyMaterialSurface(cutoffFrame, 2));
    }

    [Fact]
    public void VertexColorAlphaAndSubTextureMultiplyClassifyAsTranslucentWithoutBreakingOpaqueCutout()
    {
        var texOpaque = new SceneTexture("opaque", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var texPartialSub = new SceneTexture("partial-sub", 2, 2,
        [
            255, 255, 255, 128,  255, 255, 255, 128,
            255, 255, 255, 128,  255, 255, 255, 128,
        ]);
        var cam = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var verts = new SceneVertex[]
        {
            new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new( 1, -1, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 1,  1, 0), -Vector3.UnitZ, Vector2.One),
            new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new( 1, -1, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 1,  1, 0), -Vector3.UnitZ, Vector2.One),
        };
        uint[] indices = [0, 1, 2, 3, 4, 5, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2];
        var vColors = new SceneVertexColors([
            new(1f, 1f, 1f, 0.5f), new(1f, 1f, 1f, 0.5f), new(1f, 1f, 1f, 0.5f),
            Vector4.One, Vector4.One, Vector4.One,
        ]);
        var mats = new[]
        {
            new SceneMaterial("VtxAlphaHalf", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0) { UseVertexColor = true },
            new SceneMaterial("VtxAlphaOne", 3, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0) { UseVertexColor = true },
            new SceneMaterial("SubTexMulPartial", 6, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("SubTexAddPartial", 9, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("SubTexToonAlpha", 12, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("SubTexNoDiffuseToon", 15, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: -1),
        };
        var addUvs = new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(0.5f), default, default, default), 6).ToArray());
        var snap = new SceneSnapshot(verts, indices, mats, [texOpaque, texPartialSub], Matrix4x4.Identity, cam, -Vector3.UnitZ,
            additionalUvs: addUvs, vertexColors: vColors);
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(Vector3.One),
            new OriginalStyleMaterialBinding(Vector3.One),
            new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 1, SphereMode: OriginalSphereMode.SubTexture) { SubTextureAdditive = false },
            new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 1, SphereMode: OriginalSphereMode.SubTexture) { SubTextureAdditive = true },
            new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 0, SphereMode: OriginalSphereMode.SubTexture)
            {
                SubTextureAdditive = false,
                TextureFactors = OriginalMaterialTextureFactors.Identity with { Toon = new(new(1f, 1f, 1f, 0.5f), Vector4.Zero) },
            },
            new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 0, SphereMode: OriginalSphereMode.SubTexture)
            {
                SubTextureAdditive = false,
                TextureFactors = OriginalMaterialTextureFactors.Identity with { Toon = new(new(1f, 1f, 1f, 0.5f), Vector4.Zero) },
            },
        };
        var flags = Enumerable.Repeat(new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth }, 6).ToArray();
        var frame = new OriginalFrameScene(
            new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            null, null, new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2), flags);

        Assert.True(OriginalStyleHelpers.IsTranslucentMaterial(frame, 0));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(frame, 1));
        Assert.True(OriginalStyleHelpers.IsTranslucentMaterial(frame, 2));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(frame, 3));
        Assert.True(OriginalStyleHelpers.IsTranslucentMaterial(frame, 4));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(frame, 5));
    }

    [Fact]
    public void StyleMipRuleBindingPrecedenceOverridesInlineSourceAndAllowsFromSourceFallback()
    {
        var style = new StageAProbeV2Style();
        var compiled = D3D12V2StylePluginAdapter.CompileStyleEntry(style);
        var pixels = new byte[4 * 4 * 4];

        StyleV2DrawData MakeData(StyleTextureMipRule bindingRule, StyleTextureMipRule inlineRule) => new(
            ShaderModuleId: "surface",
            SurfaceContract: new StyleV2MaterialSurfaceContract(SemanticRole: StyleV2SemanticRole.Body),
            TextureBindings:
            [
                new StyleTextureBinding(
                    SlotIndex: 0,
                    InlineTexture: new StyleInlineTexture("mip-precedence", 4, 4, StyleTexturePixelFormat.Rgba8UnormSrgb, pixels, inlineRule),
                    Encoding: StyleTextureEncoding.SrgbColor,
                    MipRule: bindingRule),
            ]);

        var pointOverridesGen = D3D12V2StylePluginAdapter.ToMaterialDrawData(
            style.StyleId, MakeData(StyleTextureMipRule.PointNoMip, StyleTextureMipRule.GenerateMips),
            compiled.SurfaceSpecsById, compiled.OutlineSpecsById, compiled.DefaultOutlineSpec, compiled.ModulesById);
        Assert.False(Assert.Single(pointOverridesGen.Textures!).GenerateMipmaps);
        Assert.False(Assert.Single(pointOverridesGen.Textures!).InlineTexture!.GenerateMipmaps);

        var genOverridesPoint = D3D12V2StylePluginAdapter.ToMaterialDrawData(
            style.StyleId, MakeData(StyleTextureMipRule.GenerateMips, StyleTextureMipRule.PointNoMip),
            compiled.SurfaceSpecsById, compiled.OutlineSpecsById, compiled.DefaultOutlineSpec, compiled.ModulesById);
        Assert.True(Assert.Single(genOverridesPoint.Textures!).GenerateMipmaps);
        Assert.True(Assert.Single(genOverridesPoint.Textures!).InlineTexture!.GenerateMipmaps);

        var fromSourceGen = D3D12V2StylePluginAdapter.ToMaterialDrawData(
            style.StyleId, MakeData(StyleTextureMipRule.FromSource, StyleTextureMipRule.GenerateMips),
            compiled.SurfaceSpecsById, compiled.OutlineSpecsById, compiled.DefaultOutlineSpec, compiled.ModulesById);
        Assert.True(Assert.Single(fromSourceGen.Textures!).GenerateMipmaps);

        var fromSourcePoint = D3D12V2StylePluginAdapter.ToMaterialDrawData(
            style.StyleId, MakeData(StyleTextureMipRule.FromSource, StyleTextureMipRule.PointNoMip),
            compiled.SurfaceSpecsById, compiled.OutlineSpecsById, compiled.DefaultOutlineSpec, compiled.ModulesById);
        Assert.False(Assert.Single(fromSourcePoint.Textures!).GenerateMipmaps);
    }

    [Fact]
    public void NativeTaaHdrPrewarmIncludesPsTaaHdrAndPrewarmerSurfacesDxcInitializationError()
    {
        var taaRequests = D3D12NativeTaaPass.GetPrewarmRequests().ToArray();
        Assert.Contains(taaRequests, r => r.SourceName == "native-taa-hdr.hlsl" && r.EntryPoint == "VSMain");
        Assert.Contains(taaRequests, r => r.SourceName == "native-taa-hdr.hlsl" && r.EntryPoint == "PSTaaHdr");

        foreach (var req in taaRequests)
        {
            byte[] bytecode = D3D12FxcShaderCache.Compile(
                req.Source, req.EntryPoint, req.SourceName, req.Profile, req.Flags,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotEmpty(bytecode);
        }

        var errorProp = typeof(D3D12ShaderPrewarmer).GetProperty(nameof(D3D12ShaderPrewarmer.LastDxcInitializationError));
        Assert.NotNull(errorProp);
        Assert.Equal(typeof(Exception), errorProp!.PropertyType);
        Assert.Equal(4f, SceneLightingSettings.MaxEnvironmentStrength);
        SceneLightingSettings.Validate(new SceneLightingSettings(EnvironmentStrength: SceneLightingSettings.MaxEnvironmentStrength));
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneLightingSettings.Validate(new SceneLightingSettings(EnvironmentStrength: 4.1f)));
    }

    [Fact]
    public async Task ModernV2CoreAndPluginShadersPrewarmThroughDxcWithIncludes()
    {
        var style = new StageAProbeV2Style();
        var catalog = new D3D12ViewStyleCatalog([style]);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            PipelineMode: RenderPipelineMode.ModernV2);

        var spec = D3D12ViewShaderPrewarm.BuildFromViewRequest(quality, styleCatalog: catalog);
        Assert.Equal(RenderPipelineMode.ModernV2, spec.PipelineMode);
        Assert.True(spec.IncludeModernV2Core);
        Assert.NotEmpty(spec.ModernV2PluginVariants);
        Assert.Contains(spec.ModernV2PluginVariants, v => v.ModuleId.Contains("stagea-probe-v2", StringComparison.Ordinal));

        var coreReqs = ModernV2ShaderLibrary.GetCorePrewarmRequests();
        Assert.Contains(coreReqs, r => r.SourceName == "ModernV2/GroundShadow.hlsl" && r.EntryPoint == "VSGroundShadow");
        Assert.Contains(coreReqs, r => r.SourceName == "ModernV2/GroundShadow.hlsl" && r.EntryPoint == "PSGroundShadow");
        Assert.All(coreReqs, r => Assert.NotNull(r.IncludeSource));

        string tempRoot = Path.Combine(Path.GetTempPath(), "mda-v2-prewarm-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var compiler = new DxcShaderCompiler(DxcShaderCompiler.ResolveCompilerPath(), tempRoot);
            await D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism: 2, explicitDxcCompiler: compiler, cancellationToken: TestContext.Current.CancellationToken);
            int coldCompiles = compiler.CompileInvocationCount;
            Assert.True(coldCompiles >= coreReqs.Count, $"Expected at least {coreReqs.Count} DXC compiles, got {coldCompiles}.");

            // Repeating prewarm on same compiler instance must hit in-memory/disk cache with zero extra compilations.
            await D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism: 2, explicitDxcCompiler: compiler, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(coldCompiles, compiler.CompileInvocationCount);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void V2StylePluginAdapterForwardsInlineTextureBufferBindingsAndGeometryInputs()
    {
        var style = new StageAProbeV2Style();
        var compiled = D3D12V2StylePluginAdapter.CompileStyleEntry(style);
        var spec = Assert.Contains("surface", compiled.SurfaceSpecsById);
        Assert.True(spec.GeometryInputs.HasFlag(ModernV2GeometryInputs.ModelSpacePosition));
        Assert.True(spec.GeometryInputs.HasFlag(ModernV2GeometryInputs.Uv1));

        var ctx = new StyleDrawContext(
            ObjectId: Guid.NewGuid(),
            MaterialIndex: 0,
            MaterialName: "ProbeMat",
            ResolvedRole: StyleMaterialRole.Body,
            Bindings: [],
            BaseDiffuseColor: Vector4.One,
            BaseSpecularColor: Vector3.Zero,
            BaseSpecularPower: 8f,
            BaseAmbientColor: Vector3.Zero,
            BaseTextureIndex: -1,
            SphereTextureIndex: -1,
            SphereMode: 0,
            ToonTextureIndex: -1,
            SubTextureIndex: -1,
            IsTransparent: false,
            PrimaryLightDirection: -Vector3.UnitZ,
            PrimaryLightColor: Vector3.One,
            CameraPosition: new(0, 0, -5),
            StylizedShading: null,
            Treatment: null,
            FaceEyeDefaults: null);

        var drawData = style.BuildV2MaterialDrawData(ctx, StyleV2SemanticRole.Body)!;
        var converted = D3D12V2StylePluginAdapter.ToMaterialDrawData(
            style.StyleId, drawData, compiled.SurfaceSpecsById, compiled.OutlineSpecsById, compiled.DefaultOutlineSpec, compiled.ModulesById);

        Assert.NotNull(converted.SurfaceShader);
        Assert.True(converted.SurfaceShader!.GeometryInputs.HasFlag(ModernV2GeometryInputs.ModelSpacePosition));
        Assert.True(converted.SurfaceShader.GeometryInputs.HasFlag(ModernV2GeometryInputs.Uv1));

        var texSlot = Assert.Single(converted.Textures!);
        Assert.Equal(0, texSlot.SlotIndex);
        Assert.NotNull(texSlot.InlineTexture);
        Assert.Equal("probe-inline-tex", texSlot.InlineTexture!.AssetKey);
        Assert.Equal(ModernV2InlineTextureFormat.Rgba8UnormSrgb, texSlot.InlineTexture.Format);

        Assert.Equal(2, converted.Buffers!.Count);
        Assert.Contains(converted.Buffers, b => b.SlotIndex == 0 && b.Kind == ModernV2PluginBufferKind.MikkTangentCorners);
        Assert.Contains(converted.Buffers, b => b.SlotIndex == 1 && b.Kind == ModernV2PluginBufferKind.CustomStructured && b.ElementStrideBytes == 16 && b.ElementCount == 1);
    }

    internal sealed class StageAProbeV2Style : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "stagea-probe-v2";
        public override LocalizedText DisplayName { get; } = new("StageA Probe V2");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context) => null;

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                ModuleId: "surface",
                HlslSource: """
                    #include "ModernV2/SurfaceContract.hlsli"
                    MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                    {
                        MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                        float4 inlineSample = MdaV2SamplePluginTex2D(drawData, 0u, drawData.TexIndices1.z, input.Uv, float4(0, 0, 0, 1));
                        float4 customTint = MdaV2LoadPluginBufferFloat4(drawData, 1u, 0u);
                        float4 mikk = MdaV2EvaluateMikkTangent(input, drawData, 0u);
                        o.ColorLinear = float3(
                            saturate(abs(input.ModelPosition.x)) * inlineSample.r * customTint.r,
                            inlineSample.g * customTint.g * saturate(mikk.w * 0.5 + 0.5),
                            saturate(input.Uv1.x) * inlineSample.b * customTint.b);
                        o.Alpha = 1.0;
                        return o;
                    }
                    """,
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval,
                GeometryInputs: StyleV2GeometryInputs.ModelSpacePosition | StyleV2GeometryInputs.Uv1)
        ];

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
        {
            byte[] inlinePixels =
            [
                255, 220, 255, 255, 255, 220, 255, 255,
                255, 220, 255, 255, 255, 220, 255, 255,
            ];
            float[] bufFloats = [0.25f, 1.0f, 0.50f, 1.0f]; // R: model position, G: signed Mikk handedness, B: UV1.
            byte[] bufBytes = MemoryMarshal.AsBytes(bufFloats.AsSpan()).ToArray();
            return new StyleV2DrawData(
                ShaderModuleId: "surface",
                SurfaceContract: new StyleV2MaterialSurfaceContract(SemanticRole: semanticRole),
                TextureBindings:
                [
                    new StyleTextureBinding(
                        SlotIndex: 0,
                        InlineTexture: new StyleInlineTexture("probe-inline-tex", 2, 2, StyleTexturePixelFormat.Rgba8UnormSrgb, inlinePixels),
                        Encoding: StyleTextureEncoding.SrgbColor),
                ],
                BufferBindings:
                [
                    new StyleBufferBinding(0, StyleBufferKind.MikkTangentCorners, "uv0"),
                    new StyleBufferBinding(1, StyleBufferKind.CustomStructured, "probe-buf", 16, 1, bufBytes),
                ]);
        }
    }
}

/// <summary>
/// Serial D3D12 GPU acceptance tests for Stage A fixes.
/// Tagged [Trait("Category", "Gpu")] so headless CI skips cleanly and local GPU runs execute serially.
/// </summary>
[Trait("Category", "Gpu")]
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class ModernV2StageAFixesGpuTests
{
    private static SceneTexture SolidTex(string name, byte r, byte g, byte b, byte a) => new(
        name, 4, 4,
        [
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
        ]);

    private static void AddQuad(List<SceneVertex> verts, List<uint> indices, float halfW, float halfH, float z, Vector2 uvMin, Vector2 uvMax)
    {
        uint b = (uint)verts.Count;
        verts.Add(new(new(-halfW, -halfH, z), -Vector3.UnitZ, new(uvMin.X, uvMax.Y)));
        verts.Add(new(new( halfW, -halfH, z), -Vector3.UnitZ, new(uvMax.X, uvMax.Y)));
        verts.Add(new(new( halfW,  halfH, z), -Vector3.UnitZ, new(uvMax.X, uvMin.Y)));
        verts.Add(new(new(-halfW,  halfH, z), -Vector3.UnitZ, new(uvMin.X, uvMin.Y)));
        indices.AddRange([b, b + 2, b + 1, b, b + 3, b + 2]);
    }

    private static (byte R, byte G, byte B, byte A) SamplePixel(RenderedFrame frame, int x, int y)
    {
        int i = (y * frame.Width + x) * 4;
        return (frame.Rgba[i], frame.Rgba[i + 1], frame.Rgba[i + 2], frame.Rgba[i + 3]);
    }

    [Fact]
    public void BackToFrontTranslucentSortingIsIndependentOfMaterialAndObjectOrder()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);

        RenderedFrame RenderPair(bool frontIsMaterialZero)
        {
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            float z0 = frontIsMaterialZero ? -0.5f : 0.5f;
            float z1 = frontIsMaterialZero ? 0.5f : -0.5f;
            AddQuad(verts, indices, 1.4f, 1.4f, z0, Vector2.Zero, Vector2.One);
            AddQuad(verts, indices, 1.4f, 1.4f, z1, Vector2.Zero, Vector2.One);

            var colFront = new Vector4(0.05f, 0.95f, 0.10f, 0.65f);
            var colBack = new Vector4(0.95f, 0.05f, 0.10f, 0.65f);
            var mats = new[]
            {
                new SceneMaterial("Mat0", 0, 6, frontIsMaterialZero ? colFront : colBack, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("Mat1", 6, 6, frontIsMaterialZero ? colBack : colFront, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            };
            var bindings = new[]
            {
                new OriginalStyleMaterialBinding(frontIsMaterialZero ? new(0.05f, 0.95f, 0.10f) : new(0.95f, 0.05f, 0.10f)),
                new OriginalStyleMaterialBinding(frontIsMaterialZero ? new(0.95f, 0.05f, 0.10f) : new(0.05f, 0.95f, 0.10f)),
            };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent, LightReceiverObjectId = Guid.NewGuid() },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent, LightReceiverObjectId = Guid.NewGuid() },
            };
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new(0, 0, 0, 1), PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None,
                    Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)),
            };
            using var renderer = new D3D12FrameRenderer();
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            return img;
        }

        var frontFirst = RenderPair(frontIsMaterialZero: true);
        var backFirst = RenderPair(frontIsMaterialZero: false);
        var c0 = SamplePixel(frontFirst, W / 2, H / 2);
        var c1 = SamplePixel(backFirst, W / 2, H / 2);

        // Front green quad must dominate over back red quad in BOTH material index orders, and match cleanly.
        Assert.True(c0.G > c0.R + 20, $"Expected front green translucent quad to blend on top when mat0 is front, got RGBA=({c0.R},{c0.G},{c0.B},{c0.A}).");
        Assert.True(c1.G > c1.R + 20, $"Expected front green translucent quad to blend on top when mat1 is front, got RGBA=({c1.R},{c1.G},{c1.B},{c1.A}).");
        Assert.InRange(Math.Abs(c0.R - c1.R), 0, 2);
        Assert.InRange(Math.Abs(c0.G - c1.G), 0, 2);
    }

    [Fact]
    public void EyeOverHairStencilIsolatesCharactersWithinTwoPointFiveViewUnits()
    {
        const int W = 128, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);

        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        // Character A (left/center, distinct LightReceiverObjectId): blue Hair bangs covering x <= 0.6 at z = -0.30.
        uint b0 = (uint)verts.Count;
        verts.Add(new(new(-1.8f, -1.5f, -0.30f), -Vector3.UnitZ, new(0, 1)));
        verts.Add(new(new( 0.6f, -1.5f, -0.30f), -Vector3.UnitZ, new(1, 1)));
        verts.Add(new(new( 0.6f,  1.5f, -0.30f), -Vector3.UnitZ, new(1, 0)));
        verts.Add(new(new(-1.8f,  1.5f, -0.30f), -Vector3.UnitZ, new(0, 0)));
        indices.AddRange([b0, b0 + 2, b0 + 1, b0, b0 + 3, b0 + 2]);

        // Character B (rear, 0.5 view units behind Char A hair -> well within <= 2.5!):
        // Mat 1: Char B bright yellow Eyebrow spanning x = [-0.6 .. 1.6] at z = 0.20 (overlaps BOTH Char A's hair on left AND Char B's own hair on right).
        uint b1 = (uint)verts.Count;
        verts.Add(new(new(-0.6f, -0.8f, 0.20f), -Vector3.UnitZ, new(0, 1)));
        verts.Add(new(new( 1.6f, -0.8f, 0.20f), -Vector3.UnitZ, new(1, 1)));
        verts.Add(new(new( 1.6f,  0.8f, 0.20f), -Vector3.UnitZ, new(1, 0)));
        verts.Add(new(new(-0.6f,  0.8f, 0.20f), -Vector3.UnitZ, new(0, 0)));
        indices.AddRange([b1, b1 + 2, b1 + 1, b1, b1 + 3, b1 + 2]);

        // Mat 2: Char B own blue Hair covering x = [0.7 .. 1.8] at z = -0.10 (in front of Char B eyebrow).
        uint b2 = (uint)verts.Count;
        verts.Add(new(new(0.7f, -1.5f, -0.10f), -Vector3.UnitZ, new(0, 1)));
        verts.Add(new(new(1.8f, -1.5f, -0.10f), -Vector3.UnitZ, new(1, 1)));
        verts.Add(new(new(1.8f,  1.5f, -0.10f), -Vector3.UnitZ, new(1, 0)));
        verts.Add(new(new(0.7f,  1.5f, -0.10f), -Vector3.UnitZ, new(0, 0)));
        indices.AddRange([b2, b2 + 2, b2 + 1, b2, b2 + 3, b2 + 2]);

        var mats = new[]
        {
            new SceneMaterial("CharAHair", 0, 6, new(0.10f, 0.18f, 0.92f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("CharBEyebrow", 6, 6, new(1.0f, 0.95f, 0.10f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("CharBHair", 12, 6, new(0.10f, 0.18f, 0.92f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.10f, 0.16f, 0.85f)),
            new OriginalStyleMaterialBinding(new(0.95f, 0.90f, 0.10f)),
            new OriginalStyleMaterialBinding(new(0.10f, 0.16f, 0.85f)),
        };
        var charA = Guid.NewGuid();
        var charB = Guid.NewGuid();
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair, LightReceiverObjectId = charA },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow, LightReceiverObjectId = charB },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair, LightReceiverObjectId = charB },
        };
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(
                ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: true, EyeOverHairOpacity: 0.75f),
                LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0f)),
        };

        using var renderer = new D3D12FrameRenderer();
        var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H);
        Assert.Empty(renderer.LastDebugMessages);

        // Under Char A hair (x ~ -0.1, pixel ~ 61, 48): Char B's eyebrow MUST NOT bleed through Char A's hair!
        var behindCharAHair = SamplePixel(img, 60, H / 2);
        Assert.True(behindCharAHair.B > behindCharAHair.R + 60 && behindCharAHair.R < 50,
            $"Rear character B eyebrow bled through front character A hair within 2.5 units: RGBA=({behindCharAHair.R},{behindCharAHair.G},{behindCharAHair.B},{behindCharAHair.A}).");

        // Under Char B's OWN hair (x ~ +1.15, pixel ~ 90, 48): Char B's eyebrow MUST composite through Char B's own hair!
        var behindCharBHair = SamplePixel(img, 90, H / 2);
        Assert.True(behindCharBHair.R >= 80 && behindCharBHair.G >= 80,
            $"Character B eyebrow failed to composite through its own hair: RGBA=({behindCharBHair.R},{behindCharBHair.G},{behindCharBHair.B},{behindCharBHair.A}).");
    }

    [Fact]
    public void EyeOverHairStencilSupports35CharactersWithoutModuloCollisionAndGroupsByReceiverIdOverDeformationRanges()
    {
        // Part A: LightReceiverObjectId takes precedence over DeformationRanges when one character mixes deformed + static ranges.
        {
            const int W = 128, H = 96;
            var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
            var white = SolidTex("white", 255, 255, 255, 255);
            var hairVerts = new List<SceneVertex>();
            var hairIdx = new List<uint>();
            AddQuad(hairVerts, hairIdx, 1.2f, 1.2f, -0.2f, Vector2.Zero, Vector2.One); // Mat 0: Char1 deformed hair
            var hairVertsArr = hairVerts.ToArray();
            var skinModel = new SceneSkinningModel(hairVertsArr, hairVertsArr.Select(_ => new SceneSkinBinding(SceneSkinKind.Bdef1, 0, -1, -1, -1, Vector4.UnitX)).ToArray(), [], boneCount: 1);
            var hairDef = new SceneDeformation(skinModel, [Matrix4x4.Identity], [], [], [], null, () => hairVertsArr);
            var hairSnap = new SceneSnapshot(hairVertsArr, hairIdx.ToArray(),
                [new SceneMaterial("Char1DeformedHair", 0, 6, new(0.10f, 0.18f, 0.92f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
                [white], Matrix4x4.Identity, cam, -Vector3.UnitZ).WithDeferredDeformation(hairDef);

            var browVerts = new List<SceneVertex>();
            var browIdx = new List<uint>();
            AddQuad(browVerts, browIdx, 0.8f, 0.6f, 0.2f, Vector2.Zero, Vector2.One); // Mat 1: Char1 static eyebrow
            var browSnap = new SceneSnapshot(browVerts.ToArray(), browIdx.ToArray(),
                [new SceneMaterial("Char1StaticEyebrow", 0, 6, new(1.0f, 0.95f, 0.10f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
                [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);

            var char1Id = Guid.NewGuid();
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.GtUchimura,
                    Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: true, EyeOverHairOpacity: 0.75f),
                    LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0f)),
            };
            var hairOutline = new OriginalOutlineData(
                hairVertsArr.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 0f, 0)),
                [new(0f, Vector4.One, false)]);
            var browOutline = new OriginalOutlineData(
                browVerts.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 0f, 0)),
                [new(0f, Vector4.One, false)]);
            var combined = ProjectSceneAssembler.Combine(
            [
                new OriginalFrameScene(new OriginalStyleScene(hairSnap, [new(new(0.10f, 0.16f, 0.85f))]), hairOutline,
                    new(Vector4.Zero, Matrix4x4.Identity, cam.Eye, 45f, 0f, false), opts,
                    [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair, LightReceiverObjectId = char1Id }]),
                new OriginalFrameScene(new OriginalStyleScene(browSnap, [new(new(0.95f, 0.90f, 0.10f))]), browOutline,
                    new(Vector4.Zero, Matrix4x4.Identity, cam.Eye, 45f, 0f, false), opts,
                    [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow, LightReceiverObjectId = char1Id }]),
            ], cam.Target, -Vector3.UnitZ);
            Assert.Single(combined.Surface.Snapshot.DeformationRanges);
            using var renderer = new D3D12FrameRenderer();
            var img = renderer.Render(new OriginalFrameScene(combined.Surface, combined.Outline, combined.OutlineOptions, opts with { CameraOverride = cam }, combined.Materials), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            var center = SamplePixel(img, W / 2, H / 2);
            var hairOnly = SamplePixel(img, 40, 24);
            Assert.True(hairOnly.B > hairOnly.R + 20,
                $"Expected hair-only region to remain blue: RGBA=({hairOnly.R},{hairOnly.G},{hairOnly.B},{hairOnly.A}).");
            Assert.True(center.R > center.B + 15 && center.G > center.B + 15,
                $"Expected LightReceiverObjectId to keep deformed hair + static eyebrow in one stencil group: RGBA=({center.R},{center.G},{center.B},{center.A}).");
        }

        // Part B: 35 distinct characters (> 31 max stencil IDs): chars 0..30 get unique IDs 1..31; char 34 (overflow) gets 0 and NEVER collides with char 0!
        {
            const int W = 224, H = 160, Cols = 7, Rows = 5, TotalChars = 35;
            var cam = new SceneCamera(new(0, 0, -10f), Vector3.Zero, Vector3.UnitY, 10f, 0.1f, 50f, LeftHanded: true);
            var white = SolidTex("white", 255, 255, 255, 255);
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            var mats = new List<SceneMaterial>();
            var bindings = new List<OriginalStyleMaterialBinding>();
            var flags = new List<OriginalFrameMaterialFlags>();

            static void AddRect(List<SceneVertex> v, List<uint> idx, float cx, float cy, float hw, float hh, float z)
            {
                uint b = (uint)v.Count;
                v.Add(new(new(cx - hw, cy - hh, z), -Vector3.UnitZ, new(0, 1)));
                v.Add(new(new(cx + hw, cy - hh, z), -Vector3.UnitZ, new(1, 1)));
                v.Add(new(new(cx + hw, cy + hh, z), -Vector3.UnitZ, new(1, 0)));
                v.Add(new(new(cx - hw, cy + hh, z), -Vector3.UnitZ, new(0, 0)));
                idx.AddRange([b, b + 2, b + 1, b, b + 3, b + 2]);
            }

            static (int Px, int Py) CellCenter(int idx)
            {
                int col = idx % Cols;
                int row = idx / Cols;
                float cx = (col - (Cols - 1) * 0.5f) * 1.9f;
                float cy = ((Rows - 1) * 0.5f - row) * 1.9f;
                float aspect = (float)W / H;
                float orthoW = 10f * aspect;
                int px = (int)MathF.Round((cx / orthoW + 0.5f) * W);
                int py = (int)MathF.Round((0.5f - cy / 10f) * H);
                return (px, py);
            }

            var charIds = Enumerable.Range(0, TotalChars).Select(_ => Guid.NewGuid()).ToArray();
            for (int c = 0; c < TotalChars; c++)
            {
                int col = c % Cols;
                int row = c / Cols;
                float cx = (col - (Cols - 1) * 0.5f) * 1.9f;
                float cy = ((Rows - 1) * 0.5f - row) * 1.9f;

                int startH = indices.Count;
                AddRect(verts, indices, cx, cy, 0.70f, 0.70f, -0.20f);
                mats.Add(new SceneMaterial($"Char{c}Hair", startH, 6, new(0.10f, 0.18f, 0.92f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0));
                bindings.Add(new OriginalStyleMaterialBinding(new(0.10f, 0.16f, 0.85f)));
                flags.Add(new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair, LightReceiverObjectId = charIds[c] });

                int startE = indices.Count;
                // Place Char 0's eyebrow only in the left half of Cell 0 so right half tests overflow Char 31's cross-bleed!
                if (c == 0)
                    AddRect(verts, indices, cx - 0.30f, cy, 0.30f, 0.50f, 0.20f);
                else
                    AddRect(verts, indices, cx, cy, 0.50f, 0.50f, 0.20f);
                mats.Add(new SceneMaterial($"Char{c}Eyebrow", startE, 6, new(1.0f, 0.95f, 0.10f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0));
                bindings.Add(new OriginalStyleMaterialBinding(new(0.95f, 0.90f, 0.10f)));
                flags.Add(new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow, LightReceiverObjectId = charIds[c] });
            }

            // Extra Eyebrow belonging to overflow Char 31 (would collide with cid=1 under % 31!) placed behind right half of Char 0's Hair.
            var cell0Center = (Col: 0, Row: 0);
            float c0x = (cell0Center.Col - (Cols - 1) * 0.5f) * 1.9f;
            float c0y = ((Rows - 1) * 0.5f - cell0Center.Row) * 1.9f;
            int startOverflowOverlap = indices.Count;
            AddRect(verts, indices, c0x + 0.30f, c0y, 0.30f, 0.50f, 0.20f);
            mats.Add(new SceneMaterial("Char31OverlapOnChar0", startOverflowOverlap, 6, new(1.0f, 0.95f, 0.10f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0));
            bindings.Add(new OriginalStyleMaterialBinding(new(0.95f, 0.90f, 0.10f)));
            flags.Add(new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow, LightReceiverObjectId = charIds[31] });

            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats.ToArray(), [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.GtUchimura,
                    Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: true, EyeOverHairOpacity: 0.75f),
                    LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0f)),
            };
            using var renderer = new D3D12FrameRenderer();
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings.ToArray()), null, null, opts, flags.ToArray()), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            D3D12OriginalFrameTests.Save("v2-eye-over-hair-35chars", img);

            // Char 0 (cid=1) left side shows Char 0's eyebrow; right side stays pure blue hair (Char 31 overflow must NOT collide with cid=1!).
            var p0 = CellCenter(0);
            var char0Own = SamplePixel(img, p0.Px - 5, p0.Py);
            Assert.True(char0Own.R >= 80 && char0Own.G >= 80, $"Expected Char 0 eyebrow over own hair: RGBA=({char0Own.R},{char0Own.G},{char0Own.B},{char0Own.A}).");
            var char31OnChar0 = SamplePixel(img, p0.Px + 5, p0.Py);
            Assert.True(char31OnChar0.B > char31OnChar0.R + 60 && char31OnChar0.R < 50,
                $"Overflow Char 31 eyebrow bled through Char 0 hair (% 31 collision!): RGBA=({char31OnChar0.R},{char31OnChar0.G},{char31OnChar0.B},{char31OnChar0.A}).");

            // Char 30 (cid=31, last active slot) still composites its own eyebrow over its own hair!
            var p30 = CellCenter(30);
            var char30Own = SamplePixel(img, p30.Px, p30.Py);
            Assert.True(char30Own.R >= 80 && char30Own.G >= 80, $"Expected Char 30 (cid=31) eyebrow over own hair: RGBA=({char30Own.R},{char30Own.G},{char30Own.B},{char30Own.A}).");

            // Overflow Char 34 (cid=0) does not composite over hair (excluded from EyeOverHairDraws).
            var p34 = CellCenter(34);
            var char34Overflow = SamplePixel(img, p34.Px, p34.Py);
            Assert.True(char34Overflow.B > char34Overflow.R + 60 && char34Overflow.R < 50,
                $"Overflow Char 34 should stay occluded behind hair (cid=0): RGBA=({char34Overflow.R},{char34Overflow.G},{char34Overflow.B},{char34Overflow.A}).");
        }
    }

    [Fact]
    public void ReverseZSeparatesClosePlanesAtFarDepthAndOutlineDoesNotOccludeTranslucent()
    {
        const int W = 96, H = 96;
        var white = SolidTex("white", 255, 255, 255, 255);

        // 1. Reverse-Z precision at z=700.0 vs z=700.2 with Near=0.1, Far=10000:
        {
            var cam = new SceneCamera(new(0, 0, 0f), new(0, 0, 700f), Vector3.UnitY, 4f, 0.1f, 10000f, VerticalFovDegrees: 45f, LeftHanded: true);
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            AddQuad(verts, indices, 350f, 350f, 700.0f, Vector2.Zero, Vector2.One); // Mat 0: front red drawn FIRST
            AddQuad(verts, indices, 350f, 350f, 700.2f, Vector2.Zero, Vector2.One); // Mat 1: back blue drawn SECOND (0.2 behind at z=700!)

            var mats = new[]
            {
                new SceneMaterial("FrontRed", 0, 6, new(0.95f, 0.08f, 0.08f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("BackBlue", 6, 6, new(0.08f, 0.08f, 0.95f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            };
            var bindings = new[]
            {
                new OriginalStyleMaterialBinding(new(0.95f, 0.08f, 0.08f)),
                new OriginalStyleMaterialBinding(new(0.08f, 0.08f, 0.95f)),
            };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
            };
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
            };
            using var renderer = new D3D12FrameRenderer();
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            var center = SamplePixel(img, W / 2, H / 2);
            Assert.True(center.R > center.B + 100, $"Expected front z=700.0 red plane to cleanly beat z=700.2 blue plane under Reverse-Z D32S8, got RGBA=({center.R},{center.G},{center.B},{center.A}).");
        }

        // 2. OutlinePass DepthWriteMask.Zero: extruded outline must NOT depth-occlude a translucent quad behind the outline hull!
        {
            var cam = new SceneCamera(new(0, 0, -6f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 35f, LeftHanded: true);
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            // Mat 0: Thin opaque white slab: front quad at z=0 (v0..3), back quad at z=0.02 (v4..7) behind front so inverted hull extrudes cleanly without z-fighting front face.
            uint b0 = 0;
            verts.Add(new(new(-0.5f, -0.5f, 0f), -Vector3.UnitZ, new(0, 1)));
            verts.Add(new(new( 0.5f, -0.5f, 0f), -Vector3.UnitZ, new(1, 1)));
            verts.Add(new(new( 0.5f,  0.5f, 0f), -Vector3.UnitZ, new(1, 0)));
            verts.Add(new(new(-0.5f,  0.5f, 0f), -Vector3.UnitZ, new(0, 0)));
            indices.AddRange([b0, b0 + 2, b0 + 1, b0, b0 + 3, b0 + 2]);
            uint bBack = (uint)verts.Count;
            verts.Add(new(new(-0.5f, -0.5f, 0.02f), Vector3.UnitZ, new(0, 1)));
            verts.Add(new(new( 0.5f, -0.5f, 0.02f), Vector3.UnitZ, new(1, 1)));
            verts.Add(new(new( 0.5f,  0.5f, 0.02f), Vector3.UnitZ, new(1, 0)));
            verts.Add(new(new(-0.5f,  0.5f, 0.02f), Vector3.UnitZ, new(0, 0)));
            indices.AddRange([bBack, bBack + 1, bBack + 2, bBack, bBack + 2, bBack + 3]);
            // Mat 1: Translucent green quad at z=0.06 spanning the outline border area.
            AddQuad(verts, indices, 1.5f, 1.5f, 0.06f, Vector2.Zero, Vector2.One);

            var smooth = new Vector3[]
            {
                Vector3.Normalize(new(-1, -1, 0)),
                Vector3.Normalize(new( 1, -1, 0)),
                Vector3.Normalize(new( 1,  1, 0)),
                Vector3.Normalize(new(-1,  1, 0)),
                Vector3.Normalize(new(-1, -1, 0)),
                Vector3.Normalize(new( 1, -1, 0)),
                Vector3.Normalize(new( 1,  1, 0)),
                Vector3.Normalize(new(-1,  1, 0)),
                -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ,
            };
            var vertsArr = verts.ToArray();
            var mats = new[]
            {
                new SceneMaterial("Body", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("TranslucentBehindOutline", 12, 6, new(0.10f, 0.95f, 0.15f, 0.50f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            };
            var snap = new SceneSnapshot(vertsArr, indices.ToArray(), mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ)
                .WithSmoothNormals(new SceneSmoothNormals(smooth));
            var oVerts = vertsArr.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
            var oMats = new[]
            {
                new OriginalOutlineMaterial(5.0f, new(0f, 0f, 0f, 1f), DrawEnabled: true),
                new OriginalOutlineMaterial(0f, Vector4.Zero, DrawEnabled: false),
            };
            var outline = new OriginalOutlineData(oVerts, oMats);
            var outlineOpts = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, cam.Eye, 35f, 1.0f, Eligible: true);
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent, OutlineWidthScale = 0f },
            };
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new(0.95f, 0.95f, 0.95f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None,
                    Features: new ModernV2FeatureOptions(EnableSmoothNormalOutline: true, EnableEyeOverHairStencil: false)),
            };
            using var renderer = new D3D12FrameRenderer();
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, [new(Vector3.One), new(new(0.1f, 0.95f, 0.15f))]), outline, outlineOpts, opts, flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);

            // Around the extruded outline border (just outside the white square), translucent green must blend cleanly without outline depth occlusion.
            var centerPx = SamplePixel(img, W / 2, H / 2);
            Assert.True(centerPx.R >= 210 && centerPx.G >= 210 && centerPx.B >= 210,
                $"Expected opaque white square center, got RGBA=({centerPx.R},{centerPx.G},{centerPx.B},{centerPx.A}).");
            int greenBorderPixels = 0;
            int blackSolidOutlinePixels = 0;
            for (int y = H / 4; y < (3 * H) / 4; y++)
            {
                for (int x = W / 4; x < (3 * W) / 4; x++)
                {
                    var px = SamplePixel(img, x, y);
                    if (px.G >= px.R + 20 && px.G >= px.B + 20)
                        greenBorderPixels++;
                    else if (px.R < 50 && px.G < 50 && px.B < 50)
                        blackSolidOutlinePixels++;
                }
            }
            Assert.True(greenBorderPixels >= 40, $"Expected >=40 translucent green pixels around outline zone, got {greenBorderPixels} (solid black={blackSolidOutlinePixels}).");
            Assert.Equal(0, blackSolidOutlinePixels);

            // Control without TranslucentBehindOutline proves the extruded outline ring itself actually draws around the white quad.
            var opaqueOnlySnap = new SceneSnapshot(vertsArr.Take(8).ToArray(), indices.Take(12).ToArray(), [mats[0]], [white], Matrix4x4.Identity, cam, -Vector3.UnitZ)
                .WithSmoothNormals(new SceneSmoothNormals(smooth.Take(8).ToArray()));
            var opaqueOutline = new OriginalOutlineData(oVerts.Take(8).ToArray(), [oMats[0]]);
            var opaqueImg = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(opaqueOnlySnap, [new(Vector3.One)]), opaqueOutline, outlineOpts, opts, [flags[0]]), W, H);
            int opaqueOutlineRingPixels = 0;
            for (int y = H / 4; y < (3 * H) / 4; y++)
            {
                for (int x = W / 4; x < (3 * W) / 4; x++)
                {
                    var opqPx = SamplePixel(opaqueImg, x, y);
                    var trnPx = SamplePixel(img, x, y);
                    if (opqPx.R < 50 && opqPx.G < 50 && opqPx.B < 50)
                    {
                        opaqueOutlineRingPixels++;
                        // Where the extruded black outline sits, adding TranslucentBehindOutline must show green blend (not occluded black!).
                        Assert.True(trnPx.G > trnPx.R + 20 && trnPx.G > trnPx.B + 20,
                            $"Extruded outline at ({x},{y}) must not occlude translucent green behind it, got RGBA=({trnPx.R},{trnPx.G},{trnPx.B}).");
                    }
                }
            }
            Assert.True(opaqueOutlineRingPixels >= 16, $"Expected >=16 extruded outline pixels in control render, got {opaqueOutlineRingPixels}.");
        }
    }

    [Fact]
    public void StandardZOutlineVisibilityDepthAppliesBiasFarClampAndCutoutAlpha()
    {
        const int W = 128, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 2f, 1f, 11f, LeftHanded: true);
        // Left half of texture opaque white (a=255), right half transparent (a=0) for cutout clipping in PSOutlineDepth.
        byte[] splitTex = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                byte a = x < 2 ? (byte)255 : (byte)0;
                splitTex[i + 0] = 255; splitTex[i + 1] = 255; splitTex[i + 2] = 255; splitTex[i + 3] = a;
            }
        }
        var tex = new SceneTexture("left-opaque-right-cutout", 4, 4, splitTex);
        var verts = new SceneVertex[]
        {
            new(new(-0.5f, -0.7f, 0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 0.5f, -0.7f, 0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 0.5f,  0.7f, 0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-0.5f,  0.7f, 0f), -Vector3.UnitZ, new(0f, 0f)),
        };
        var smooth = new Vector3[]
        {
            Vector3.Normalize(new(-1f, -1f, 0f)),
            Vector3.Normalize(new( 1f, -1f, 0f)),
            Vector3.Normalize(new( 1f,  1f, 0f)),
            Vector3.Normalize(new(-1f,  1f, 0f)),
        };
        var snap = new SceneSnapshot(verts, [0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3],
            [new("CutoutOutlineQuad", 0, 12, Vector4.One, Vector3.Zero, Vector3.One, 1f, DiffuseTexture: 0, AlphaCutoff: 0.5f)],
            [tex], Matrix4x4.Identity, cam, -Vector3.UnitZ).WithSmoothNormals(new SceneSmoothNormals(smooth));
        var oVerts = verts.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
        var outline = new OriginalOutlineData(oVerts, [new(6.0f, new(0f, 0f, 0f, 1f), DrawEnabled: true)]);
        var outlineOpts = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, cam.Eye, 35f, 1.0f, Eligible: true);
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f } };

        // Standard-Z depth of z=0 with ortho Near=1, Far=11 is (0 - (-5) - 1)/(11 - 1) = 0.4.
        // Guide at 0.50 sits behind the quad+outline; guide at 0.30 sits in front.
        var overlay = new ViewportOverlaySnapshot([
            new(new(0.1f, 0.5f), new(0.9f, 0.5f), new(1f, 0f, 1f, 1f), 2f, DeviceDepth: new(0.50f)),
            new(new(0.1f, 0.3f), new(0.9f, 0.3f), new(0f, 1f, 1f, 1f), 2f, DeviceDepth: new(0.30f)),
        ]);
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: Vector4.One, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None,
                Features: new ModernV2FeatureOptions(EnableSmoothNormalOutline: true, EnableEyeOverHairStencil: false)),
        };
        var frame = new OriginalFrameScene(new OriginalStyleScene(snap, [new(Vector3.One)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            outline, outlineOpts, opts, flags, editorOverlay: overlay);

        using var session = new D3D12FrameSession();
        ID3D12Resource? readback = null;
        var layout = new PlacedSubresourceFootPrint[1];
        int bytes = 0;
        using var shown = session.RenderForPresent(frame, W, H, null, (context, output) =>
        {
            context.Device.GetCopyableFootprints(output.Resource.Description, 0, 1, 0, layout, new int[1], new ulong[1], out ulong size);
            bytes = checked((int)size);
            readback = context.Own(context.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(size), ResourceStates.CopyDest));
            context.Commands.CopyTextureRegion(new TextureCopyLocation(readback, layout[0]), 0, 0, 0, new TextureCopyLocation(output.Resource, 0));
        });
        session.Runtime.Wait(shown.Statistics.SubmittedFence);
        Assert.Empty(session.LastDebugMessages);
        var rgba = new byte[W * H * 4];
        var mapped = readback!.Map<byte>(0, bytes);
        try { for (int row = 0; row < H; row++) mapped.Slice(row * layout[0].Footprint.RowPitch, W * 4).CopyTo(rgba.AsSpan(row * W * 4)); }
        finally { readback.Unmap(0); }
        var rendered = new RenderedFrame(W, H, rgba, "Direct3D12ModernFrame", session.AdapterName, 1);
        D3D12OriginalFrameTests.Save("v2-outline-stdz-guide-depth", rendered);

        // Opaque left half (x=54, y=48) occludes the 0.50 magenta guide; cutout-clipped right half (x=76, y=48) lets 0.50 magenta guide show!
        var leftOcc = SamplePixel(rendered, 54, H / 2);
        Assert.False(leftOcc.R > 220 && leftOcc.G < 30 && leftOcc.B > 220, $"Opaque left half failed to occlude behind-guide: RGBA=({leftOcc.R},{leftOcc.G},{leftOcc.B}).");
        var rightCutout = SamplePixel(rendered, 76, H / 2);
        Assert.True(rightCutout.R > 220 && rightCutout.G < 30 && rightCutout.B > 220, $"Cutout right half should reveal 0.50 magenta guide: RGBA=({rightCutout.R},{rightCutout.G},{rightCutout.B}).");
        var frontGuide = SamplePixel(rendered, 54, (int)(0.3f * H));
        Assert.True(frontGuide.G > 220 && frontGuide.B > 220 && frontGuide.R < 30, $"Front cyan guide should be visible: RGBA=({frontGuide.R},{frontGuide.G},{frontGuide.B}).");

        // Extruded outline ring just outside quad edges (quad x in [40..88] at OrthoW=2.667):
        // Left extruded border x in [35..39] writes outline color+depth and occludes 0.50 magenta guide; right cutout border x in [89..93] stays clipped so magenta guide shows!
        int occludedLeftOutline = 0;
        for (int x = 35; x <= 39; x++)
        {
            var p = SamplePixel(rendered, x, H / 2);
            if (p.R < 80 && p.G < 80 && p.B < 80)
                occludedLeftOutline++;
        }
        Assert.True(occludedLeftOutline >= 1, $"Expected left extruded outline outside quad (x=35..39) to draw and occlude 0.50 magenta guide (count={occludedLeftOutline}).");
        for (int x = 89; x <= 93; x++)
        {
            var p = SamplePixel(rendered, x, H / 2);
            Assert.True(p.R > 220 && p.G < 30 && p.B > 220,
                $"Expected right cutout edge outside quad (x={x}) to skip extruded outline depth and preserve 0.50 magenta guide, got RGBA=({p.R},{p.G},{p.B}).");
        }
    }

    [Fact]
    public void StandardZOutlineAtTheActualFarPlaneStillProducesSamples()
    {
        const int W = 64, H = 64;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 2f, 1f, 11f, LeftHanded: true);
        const float farZ = 6f;
        var clip = Vector4.Transform(new Vector4(0, 0, farZ, 1), cam.ViewProjection(W, H));
        Assert.Equal(1f, clip.Z / clip.W, precision: 6);

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var renderer = new ModernV2Renderer(runtime, cache);
        ulong Samples(float leftZ, float rightZ)
        {
            var vertices = new SceneVertex[]
            {
                new(new(-.5f, -.5f, leftZ), -Vector3.UnitZ, Vector2.Zero),
                new(new( .5f, -.5f, rightZ), -Vector3.UnitZ, Vector2.UnitX),
                new(new( .5f,  .5f, rightZ), -Vector3.UnitZ, Vector2.One),
                new(new(-.5f,  .5f, leftZ), -Vector3.UnitZ, Vector2.UnitY),
            };
            uint[] indices = [0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3];
            var mesh = new SceneSnapshot(vertices, indices,
                [new("Outline-only far probe", 0, indices.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 8f)],
                [], Matrix4x4.Identity, cam, -Vector3.UnitZ).WithSmoothNormals(new SceneSmoothNormals(
                    vertices.Select(v => Vector3.Normalize(new Vector3(v.Position.X, v.Position.Y, 0f))).ToArray()));
            var outline = new OriginalOutlineData(vertices.Select(v => new OriginalOutlineVertex(v.Position, v.Normal,
                OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray(), [new(4f, new(0, 0, 0, 1), DrawEnabled: true)]);
            var frame = new OriginalFrameScene(new(mesh, [new(Vector3.One)]), outline,
                new(new(0, 0, 0, 1), Matrix4x4.Identity, cam.Eye, 45f, 1f, Eligible: true),
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
                {
                    ModernV2 = new(Features: new(EnableSmoothNormalOutline: true)),
                },
                [new(false, false, false, SurfaceEnabled: false) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f }]);

            var context = runtime.Begin();
            try
            {
                var vb = cache.Buffer(MemoryMarshal.AsBytes(mesh.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = cache.Buffer(MemoryMarshal.AsBytes(mesh.Indices), ResourceStates.IndexBuffer);
                var query = context.Own(context.Device.CreateQueryHeap<ID3D12QueryHeap>(new(QueryHeapType.Occlusion, 1)));
                var readback = context.Own(context.Device.CreateCommittedResource(HeapType.Readback,
                    ResourceDescription.Buffer(sizeof(ulong)), ResourceStates.CopyDest));
                context.Commands.BeginQuery(query, QueryType.Occlusion, 0);
                _ = renderer.RecordEditorVisibilityDepth(context, frame, W, H, vb, ib);
                context.Commands.EndQuery(query, QueryType.Occlusion, 0);
                context.Commands.ResolveQueryData(query, QueryType.Occlusion, 0, 1, readback, 0);
                runtime.Wait(runtime.Submit());
                var result = readback.Map<ulong>(0, 1);
                try { return result[0]; }
                finally { readback.Unmap(0); }
            }
            finally { runtime.Abort(); }
        }

        // A depth readback cannot distinguish a fragment at 1.0 from the clear value.
        // The near edge of the far probe leaves room for raster bias; its other edge is at the far clip plane.
        ulong interior = Samples(0f, 0f);
        ulong atFar = Samples(farZ - .00025f, farZ);
        Assert.True(interior > 256 && atFar > interior / 2,
            $"Expected most of the hull to survive the Standard-Z far-plane bias: interior={interior}, far={atFar}.");
        Assert.Equal(0UL, Samples(farZ + .001f, farZ + .001f));
    }

    [Fact]
    public void StageTransparentTextureRendersNonBlackUnderDefaultEnvAndMipmaps()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);

        // 8x8 texture: center 4x4 opaque warm gold (240, 200, 120, 255), outer border (0, 0, 0, 0) transparent!
        byte[] texBytes = new byte[8 * 8 * 4];
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                int i = (y * 8 + x) * 4;
                if (x >= 2 && x <= 5 && y >= 2 && y <= 5)
                {
                    texBytes[i + 0] = 240; texBytes[i + 1] = 200; texBytes[i + 2] = 120; texBytes[i + 3] = 255;
                }
            }
        }
        var stageTex = new SceneTexture("stage-cutout-border", 8, 8, texBytes);

        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 1.5f, 1.5f, 0f, Vector2.Zero, Vector2.One);

        // Classic PMX stage material with UseSceneLighting=false, PhysicalStage=false, UseMipmaps=true, dark light but non-zero Ambient.
        var mat = new SceneMaterial("StageCard", 0, 6, Vector4.One, Vector3.Zero, new(0.65f, 0.60f, 0.55f), 8f, DiffuseTexture: 0, AlphaCutoff: 0.5f);
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), [mat], [stageTex], Matrix4x4.Identity, cam, Vector3.UnitZ); // Back-lit!
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false)
            {
                SemanticRole = MaterialSemanticRole.Stage,
                UseMipmaps = true,
                UseSceneLighting = false,
                PhysicalStage = false,
            },
        };
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.1f, 0.1f, 0.3f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
        };
        using var renderer = new D3D12FrameRenderer();
        var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, [new(new(0.4f, 0.38f, 0.35f))]), null, null, opts, flags), W, H);
        Assert.Empty(renderer.LastDebugMessages);

        // Center opaque region must render bright warm gold (not black!)
        var center = SamplePixel(img, W / 2, H / 2);
        Assert.True(center.R >= 100 && center.G >= 80, $"Expected non-black stage center color, got RGBA=({center.R},{center.G},{center.B},{center.A}).");

        // Transparent border pixel (e.g. near quad edge) must reveal blue background (B > R), not black!
        var border = SamplePixel(img, W / 2 - 22, H / 2);
        Assert.True(border.B >= 50 && border.B > border.R, $"Expected transparent stage border to reveal blue background without black artifact, got RGBA=({border.R},{border.G},{border.B},{border.A}).");

        // Minified mipmap check (distant quad spanning ~16x16 pixels on screen with 64x64 texture -> samples mip >= 2, LOD ~ 2.0).
        byte[] tex64 = new byte[64 * 64 * 4];
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                int i = (y * 64 + x) * 4;
                if (x >= 16 && x <= 47 && y >= 16 && y <= 47)
                {
                    tex64[i + 0] = 240; tex64[i + 1] = 200; tex64[i + 2] = 120; tex64[i + 3] = 255;
                }
            }
        }
        var minVerts = new List<SceneVertex>();
        var minIdx = new List<uint>();
        AddQuad(minVerts, minIdx, 0.35f, 0.35f, 0f, Vector2.Zero, Vector2.One);
        var minSnap = new SceneSnapshot(minVerts.ToArray(), minIdx.ToArray(), [mat], [new SceneTexture("stage-min-mip-64", 64, 64, tex64)], Matrix4x4.Identity, cam, Vector3.UnitZ);
        var minImg = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(minSnap, [new(new(0.4f, 0.38f, 0.35f))]), null, null, opts, flags), W, H);
        Assert.Empty(renderer.LastDebugMessages);
        D3D12OriginalFrameTests.Save("v2-stage-minified-mips", minImg);
        var minCenter = SamplePixel(minImg, W / 2, H / 2);
        var minBorder = SamplePixel(minImg, W / 2 - 7, H / 2);
        Assert.True(minCenter.R >= 100 && minCenter.G >= 80, $"Expected minified mip center gold, got RGBA=({minCenter.R},{minCenter.G},{minCenter.B},{minCenter.A}).");
        Assert.True(minBorder.B >= 50 && minBorder.B > minBorder.R, $"Expected minified mip border blue background, got RGBA=({minBorder.R},{minBorder.G},{minBorder.B},{minBorder.A}).");
    }

    [Fact]
    public void StageMipToggleFiltersOffGridHighFrequencyColorInLinearSpace()
    {
        const int W = 97, H = 73, size = 512;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, .1f, 50f, LeftHanded: true);
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(vertices, indices, .69f, .61f, 0f, new(.017f, .063f), new(1.094f, 1.247f));
        var rgba = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int offset = (y * size + x) * 4;
            // Every lower mip is spatially constant; trilinear blending between them
            // cannot change the reference, even when a device picks a fractional LOD.
            byte value = ((x + y) & 1) == 0 ? (byte)0 : (byte)255;
            rgba[offset] = rgba[offset + 1] = rgba[offset + 2] = value;
            rgba[offset + 3] = 255;
        }
        var checker = new SceneTexture("off-grid checker", size, size, rgba);
        // An equal-area mixture of linear-light black and white encodes to sRGB 188, not 128.
        for (int i = 0; i < rgba.Length; i += 4)
            rgba[i] = rgba[i + 1] = rgba[i + 2] = 188;
        var averaged = new SceneTexture("reference half-linear", size, size, rgba);
        var material = new SceneMaterial("Mip stage", 0, 6, new(.65f, .65f, .65f, 1f),
            Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        using var session = new D3D12FrameSession();
        RenderedFrame Capture(SceneTexture texture, bool mips)
        {
            var mesh = new SceneSnapshot(vertices.ToArray(), indices.ToArray(), [material], [texture],
                Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var frame = new OriginalFrameScene(new(mesh, [new(new(.2f), DoubleSided: true)],
                new(new(.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearWrap)),
                options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                    BackgroundColor: Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2)
                {
                    AnisotropicFiltering = 1,
                    ModernV2 = new(ModernV2ToneMappingMode.None, Shadow: new(EnableContactShadow: false)),
                },
                materials: [new(false, false, false) { SemanticRole = MaterialSemanticRole.Stage, UseSceneLighting = false, UseMipmaps = mips }]);
            var result = session.Capture(frame, W, H);
            Assert.Empty(session.LastDebugMessages);
            return result;
        }

        var single = Capture(checker, mips: false);
        var filtered = Capture(checker, mips: true);
        var reference = Capture(averaged, mips: true);
        int aliased = 0;
        for (int y = H / 2 - 5; y <= H / 2 + 5; y++)
        for (int x = W / 2 - 7; x <= W / 2 + 7; x++)
        {
            var expected = SamplePixel(reference, x, y);
            var actual = SamplePixel(filtered, x, y);
            var noMip = SamplePixel(single, x, y);
            Assert.True(expected.R > 30 && expected.A == 255 && actual.A == 255 && noMip.A == 255);
            Assert.True(Math.Abs(actual.R - expected.R) <= 2,
                $"Probe ({x},{y}): mip={actual}, half-linear={expected}, disabled={noMip}.");
            if (Math.Abs(noMip.R - expected.R) > 15) aliased++;
        }
        Assert.True(aliased > 20, $"Disabling mips must expose off-grid aliasing; only {aliased} pixels differed.");
    }

    [Fact]
    public void InlineTextureSha256CacheDetectsContentUpdateAndEightInlineSlotsWorkAcrossMaterials()
    {
        const int W = 64, H = 64;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 1.5f, 1.5f, 0f, Vector2.Zero, Vector2.One);
        var mat = new SceneMaterial("InlineMat", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), [mat], [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body } };
        var frame = new OriginalFrameScene(new OriginalStyleScene(snap, [new(Vector3.One)]), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
            }, flags);

        var style = new MutableAndEightSlotV2Style();
        var drawCtx = new StyleDrawContext(
            Guid.Empty, 0, "InlineMat", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 8f, Vector3.Zero, 0, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, cam.Eye, null, null, null);

        using var renderer = new D3D12FrameRenderer();

        // 1. Same AssetKey "mutable-inline-tex" updated from Red to Green across frames on the SAME renderer -> SHA256 key forces refresh!
        style.Mode = 0; // Red pixels
        renderer.ModernV2PluginStyles = D3D12V2StylePluginAdapter.CreateProvider(style, 1, new Dictionary<int, StyleDrawContext> { [0] = drawCtx });
        var redImg = renderer.Render(frame, W, H);
        Assert.Empty(renderer.LastDebugMessages);
        var redPx = SamplePixel(redImg, W / 2, H / 2);
        Assert.True(redPx.R >= 200 && redPx.G <= 30, $"Expected red inline texture on frame 1, got RGBA=({redPx.R},{redPx.G},{redPx.B},{redPx.A}).");

        style.Mode = 1; // Green pixels, SAME AssetKey!
        renderer.ModernV2PluginStyles = D3D12V2StylePluginAdapter.CreateProvider(style, 1, new Dictionary<int, StyleDrawContext> { [0] = drawCtx });
        var greenImg = renderer.Render(frame, W, H);
        Assert.Empty(renderer.LastDebugMessages);
        var greenPx = SamplePixel(greenImg, W / 2, H / 2);
        Assert.True(greenPx.G >= 200 && greenPx.R <= 30, $"Expected updated green inline texture on frame 2 (SHA256 cache key), got RGBA=({greenPx.R},{greenPx.G},{greenPx.B},{greenPx.A}).");

        // 2. Full 8 inline texture slots (0..7) bound across 2 materials simultaneously -> zero descriptor capacity overflow!
        var v2List = new List<SceneVertex>();
        var i2List = new List<uint>();
        AddQuad(v2List, i2List, 1.5f, 1.5f, 0f, Vector2.Zero, Vector2.One);
        AddQuad(v2List, i2List, 1.5f, 1.5f, 0.5f, Vector2.Zero, Vector2.One);
        var snap2 = new SceneSnapshot(v2List.ToArray(), i2List.ToArray(),
            [new SceneMaterial("Mat0", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
             new SceneMaterial("Mat1", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
            [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var frame2 = new OriginalFrameScene(new OriginalStyleScene(snap2, [new(Vector3.One), new(Vector3.One)]), null, null, frame.Options,
            [flags[0], flags[0]]);
        style.Mode = 2; // 8-slot sum!
        renderer.ModernV2PluginStyles = D3D12V2StylePluginAdapter.CreateProvider(style, 2, new Dictionary<int, StyleDrawContext> { [0] = drawCtx, [1] = drawCtx });
        var eightSlotImg = renderer.Render(frame2, W, H);
        Assert.Empty(renderer.LastDebugMessages);
        var eightPx = SamplePixel(eightSlotImg, W / 2, H / 2);
        Assert.True(eightPx.R >= 180 && eightPx.G >= 180 && eightPx.B >= 180,
            $"Expected all 8 inline texture slots (0..7) to sum to white/bright color, got RGBA=({eightPx.R},{eightPx.G},{eightPx.B},{eightPx.A}).");
    }

    private sealed class MutableAndEightSlotV2Style : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public int Mode { get; set; }
        public override string StyleId => "mutable-eight-slot-v2";
        public override LocalizedText DisplayName { get; } = new("Mutable Eight Slot V2");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context) => null;

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                ModuleId: "single",
                HlslSource: """
                    #include "ModernV2/SurfaceContract.hlsli"
                    MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                    {
                        MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                        o.ColorLinear = MdaV2SamplePluginTex2D(drawData, 0u, drawData.TexIndices1.z, input.Uv, float4(0, 0, 0, 1)).rgb;
                        o.Alpha = 1.0;
                        return o;
                    }
                    """,
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval),
            new StyleV2ShaderModule(
                ModuleId: "eight",
                HlslSource: """
                    #include "ModernV2/SurfaceContract.hlsli"
                    MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                    {
                        MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                        float3 sum = 0.0;
                        [unroll]
                        for (uint s = 0u; s < 8u; s++)
                            sum += MdaV2SamplePluginTex2D(drawData, s, drawData.TexIndices1.z, input.Uv, float4(0, 0, 0, 1)).rgb;
                        o.ColorLinear = sum;
                        o.Alpha = 1.0;
                        return o;
                    }
                    """,
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval),
        ];

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
        {
            if (Mode < 2)
            {
                byte r = Mode == 0 ? (byte)255 : (byte)0;
                byte g = Mode == 1 ? (byte)255 : (byte)0;
                byte[] px = [r, g, 0, 255, r, g, 0, 255, r, g, 0, 255, r, g, 0, 255];
                return new StyleV2DrawData(
                    ShaderModuleId: "single",
                    SurfaceContract: new StyleV2MaterialSurfaceContract(SemanticRole: semanticRole),
                    TextureBindings:
                    [
                        new StyleTextureBinding(
                            SlotIndex: 0,
                            InlineTexture: new StyleInlineTexture("mutable-inline-tex", 2, 2, StyleTexturePixelFormat.Rgba8UnormSrgb, px),
                            Encoding: StyleTextureEncoding.SrgbColor),
                    ]);
            }

            var bindings = new List<StyleTextureBinding>(8);
            for (int s = 0; s < 8; s++)
            {
                byte r = (s & 1) != 0 ? (byte)128 : (byte)0;
                byte g = (s & 2) != 0 ? (byte)128 : (byte)0;
                byte b = (s & 4) != 0 ? (byte)128 : (byte)0;
                if (s == 0) { r = 128; g = 128; b = 128; }
                byte[] px = [r, g, b, 255, r, g, b, 255, r, g, b, 255, r, g, b, 255];
                bindings.Add(new StyleTextureBinding(
                    SlotIndex: s,
                    InlineTexture: new StyleInlineTexture($"eight-slot-{s}", 2, 2, StyleTexturePixelFormat.Rgba8UnormSrgb, px),
                    Encoding: StyleTextureEncoding.SrgbColor));
            }
            return new StyleV2DrawData(
                ShaderModuleId: "eight",
                SurfaceContract: new StyleV2MaterialSurfaceContract(SemanticRole: semanticRole),
                TextureBindings: bindings);
        }
    }

    [Fact]
    public void MovingAndRotatingCameraAnchorsSphereMapAndLightingInWorldSpace()
    {
        const int W = 96, H = 96;
        // Split sphere map: left/negative-X bright red, right/positive-X bright green.
        byte[] splitSphere = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                bool right = x >= 2;
                splitSphere[i + 0] = right ? (byte)20 : (byte)240;
                splitSphere[i + 1] = right ? (byte)240 : (byte)20;
                splitSphere[i + 2] = 20;
                splitSphere[i + 3] = 255;
            }
        }
        var white = SolidTex("white", 255, 255, 255, 255);
        var sphereTex = new SceneTexture("world-sphere", 4, 4, splitSphere);

        // Tilted plane facing (+0.6, 0, -0.8) so its world normal has positive X -> samples right (green) half in world space.
        var n = Vector3.Normalize(new(0.6f, 0f, -0.8f));
        var rightVec = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, n));
        var upVec = Vector3.Cross(n, rightVec);
        var verts = new SceneVertex[]
        {
            new(-rightVec * 1.5f - upVec * 1.5f, n, new(0, 1)),
            new( rightVec * 1.5f - upVec * 1.5f, n, new(1, 1)),
            new( rightVec * 1.5f + upVec * 1.5f, n, new(1, 0)),
            new(-rightVec * 1.5f + upVec * 1.5f, n, new(0, 0)),
        };
        var mat = new SceneMaterial("SphereQuad", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var bindings = new[] { new OriginalStyleMaterialBinding(Vector3.One, SphereTexture: 1, SphereMode: OriginalSphereMode.Multiply, DoubleSided: true) };
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth } };

        var cam1 = new SceneCamera(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 40f, LeftHanded: true);
        // Rotated camera on +X side looking at origin: in view space, normal (+0.6,0,-0.8) points left (-X_view), whereas in world space it stays +0.6!
        var cam2 = new SceneCamera(new(4.2f, 0.1f, -2.5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 40f, LeftHanded: true);

        (byte R, byte G, byte B, byte A) RenderCenter(SceneCamera cam, bool worldAnchored)
        {
            var snap = new SceneSnapshot(verts, [0, 1, 2, 0, 2, 3], [mat], [white, sphereTex], Matrix4x4.Identity, cam, Vector3.Normalize(new(0, 0.2f, -1)));
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.None,
                    Features: new ModernV2FeatureOptions(UseWorldSpaceSphereMap: worldAnchored, EnableEyeOverHairStencil: false),
                    LightingFeedback: new ModernV2LightingFeedbackOptions(RimStrength: 0f)),
            };
            using var renderer = new D3D12FrameRenderer();
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            return SamplePixel(img, W / 2, H / 2);
        }

        var anchored1 = RenderCenter(cam1, worldAnchored: true);
        var anchored2 = RenderCenter(cam2, worldAnchored: true);
        var viewSpace2 = RenderCenter(cam2, worldAnchored: false);
        Assert.True(anchored1.G > anchored1.R + 40, $"Expected world-anchored sphere map to sample green half on cam1, got RGBA=({anchored1.R},{anchored1.G},{anchored1.B},{anchored1.A}).");
        Assert.True(anchored2.G > anchored2.R + 40, $"Expected world-anchored sphere map to remain green across rotated cam2, got RGBA=({anchored2.R},{anchored2.G},{anchored2.B},{anchored2.A}).");
        Assert.True(viewSpace2.R > viewSpace2.G + 40, $"Expected view-space control on rotated cam2 to drift to red half, got RGBA=({viewSpace2.R},{viewSpace2.G},{viewSpace2.B},{viewSpace2.A}).");
    }

    [Fact]
    public void CharacterMaterialsWithSphereMapsSubTextureToonAndTranspRemainOpaque()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var zeroAlphaSphere = SolidTex("zero-alpha-sphere", 240, 240, 240, 0);
        var toonTex = SolidTex("toon", 180, 180, 180, 255);

        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 1.5f, 1.5f, 0.5f, Vector2.Zero, Vector2.One); // Mat 0: bright green backplane
        AddQuad(verts, indices, 1.0f, 1.0f, 0.0f, Vector2.Zero, Vector2.One); // Mat 1: front character cloth with .sph(alpha=0) + toon + Transp=true

        var mats = new[]
        {
            new SceneMaterial("GreenBack", 0, 6, new(0.05f, 0.95f, 0.05f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("CharCloth", 6, 6, new(0.95f, 0.15f, 0.15f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0, ToonTexture: 2),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.05f, 0.95f, 0.05f)),
            new OriginalStyleMaterialBinding(new(0.75f, 0.15f, 0.15f), SphereTexture: 1, SphereMode: OriginalSphereMode.Multiply),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
        };
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white, zeroAlphaSphere, toonTex], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, Transp: true, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
        };

        using var renderer = new D3D12FrameRenderer();
        var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H);
        Assert.Empty(renderer.LastDebugMessages);

        var center = SamplePixel(img, W / 2, H / 2);
        Assert.True(center.R > center.G + 60, $"Expected opaque red character material with zero-alpha .sph and Transp=true not to bleed green background, got RGBA=({center.R},{center.G},{center.B},{center.A}).");
    }

    [Fact]
    public void StraightAlphaWithFsr1AndGiProxyAndSsaaWithBeforePostProcessAndTaaWorkInV2()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 0.9f, 0.9f, 0f, Vector2.Zero, Vector2.One);
        var mat = new SceneMaterial("CenterCloth", 0, 6, new(0.90f, 0.25f, 0.25f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), [mat], [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.8f, 0.2f, 0.2f)) };
        var flags = new[] { new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Cloth } };

        using var renderer = new D3D12FrameRenderer();

        // 1. StraightAlpha + FSR1 must run cleanly without throwing.
        {
            var opts = new OriginalFrameOptions(
                OriginalAlphaBlendMode.Normal, true, false,
                AlphaOutput: FrameAlphaOutput.Straight,
                BackgroundColor: Vector4.Zero,
                PipelineMode: RenderPipelineMode.ModernV2);
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H,
                new D3D12FrameRenderOptions
                {
                    SpatialUpscaling = new D3D12SpatialUpscalingOptions { Mode = D3D12SpatialUpscalingMode.Fsr1, QualityPreset = D3D12Fsr1QualityPreset.Quality },
                });
            Assert.Empty(renderer.LastDebugMessages);
            var corner = SamplePixel(img, 2, 2);
            Assert.Equal(0, corner.A);
            var center = SamplePixel(img, W / 2, H / 2);
            Assert.Equal(255, center.A);
            Assert.True(center.R > center.G + 40);
        }

        // 2. giTargetProxy when RenderScale < 1 and StraightAlpha (target size/format differs from state.Width/Height RGBA8).
        {
            var opts = new OriginalFrameOptions(
                OriginalAlphaBlendMode.Normal, true, false,
                AlphaOutput: FrameAlphaOutput.Straight,
                BackgroundColor: Vector4.Zero,
                RenderScale: 0.75f,
                PipelineMode: RenderPipelineMode.ModernV2);
            var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags), W, H,
                new D3D12FrameRenderOptions
                {
                    RayGiOptions = new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 4, Strength: 1.0f, Denoiser: RayGiDenoiser.Off),
                });
            Assert.Empty(renderer.LastDebugMessages);
            Assert.NotNull(renderer.RayGiStatistics);
            Assert.Equal(255, SamplePixel(img, W / 2, H / 2).A);
        }

        // 3. SSAA (SpatialSamples = 2) with BeforePostProcess (requires sampleDepthR32) + Bloom (requires sampleSemantic) AND TAA.
        {
            const string depthProbeHook = """
                float4 MdaEvaluatePostProcess(MdaPostProcessVSOut input) : SV_Target
                {
                    float4 c = MdaSampleSceneColor(input.Uv);
                    float d = MdaSampleSceneDepth(input.Uv);
                    if (d < 0.999)
                        return float4(c.r, max(c.g, 0.75), c.b, c.a);
                    return c;
                }
                """;
            var stack = new D3D12PostProcessStackDescriptor([
                new D3D12PostProcessEffectDescriptor("v2.ssaa-depth-probe", D3D12PostProcessHookPoint.BeforePostProcess, true, true,
                    [new D3D12PostProcessSubPassDescriptor("main", depthProbeHook, "MdaEvaluatePostProcess")]),
            ]);
            var ssaaOpts = new OriginalFrameOptions(
                OriginalAlphaBlendMode.Normal, true, false,
                SpatialSamples: 2,
                BackgroundColor: new(0, 0, 0, 1),
                PipelineMode: RenderPipelineMode.ModernV2);
            var ssaaImg = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, ssaaOpts, flags), W, H,
                new D3D12FrameRenderOptions
                {
                    PostProcess = stack,
                    Bloom = new D3D12BloomOptions(Enabled: true, Threshold: 0.9f, Intensity: 0.25f),
                });
            Assert.Empty(renderer.LastDebugMessages);
            Assert.Equal(2, renderer.Statistics!.SpatialSamples);
            var ssaaCenter = SamplePixel(ssaaImg, W / 2, H / 2);
            Assert.True(ssaaCenter.G >= 120, $"Expected SSAA BeforePostProcess depth hook to boost green on foreground, got RGBA=({ssaaCenter.R},{ssaaCenter.G},{ssaaCenter.B},{ssaaCenter.A}).");

            var taaOpts = new OriginalFrameOptions(
                OriginalAlphaBlendMode.Normal, true, false,
                Antialiasing: FrameAntialiasing.Taa,
                BackgroundColor: new(0, 0, 0, 1),
                PipelineMode: RenderPipelineMode.ModernV2);
            var taaImg = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, taaOpts, flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            Assert.True(SamplePixel(taaImg, W / 2, H / 2).R > 80);
        }
    }

    [Fact]
    public void GroundShadowAdditiveWriteDepthFalseAndFrustumCullingWorkInV2()
    {
        const int W = 96, H = 96;
        var white = SolidTex("white", 255, 255, 255, 255);
        using var renderer = new D3D12FrameRenderer();

        // 1. GroundShadow: caster above y=0 projects dark shadow onto y=0 floor.
        {
            var cam = new SceneCamera(new(0, 2.5f, -5.5f), new(0, 0.2f, 0), Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
            var verts = new List<SceneVertex>
            {
                // Floor at y = 0 spanning [-3..3] x [-3..3]
                new(new(-3f, 0f, -3f), Vector3.UnitY, new(0, 1)),
                new(new( 3f, 0f, -3f), Vector3.UnitY, new(1, 1)),
                new(new( 3f, 0f,  3f), Vector3.UnitY, new(1, 0)),
                new(new(-3f, 0f,  3f), Vector3.UnitY, new(0, 0)),
                // Horizontal caster quad at y = 1.5
                new(new(-1.0f, 1.5f, -1.0f), Vector3.UnitY, new(0, 1)),
                new(new( 1.0f, 1.5f, -1.0f), Vector3.UnitY, new(1, 1)),
                new(new( 1.0f, 1.5f,  1.0f), Vector3.UnitY, new(1, 0)),
                new(new(-1.0f, 1.5f,  1.0f), Vector3.UnitY, new(0, 0)),
            };
            uint[] indices = [0, 3, 2, 0, 2, 1, 4, 7, 6, 4, 6, 5];
            var mats = new[]
            {
                new SceneMaterial("Floor", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("Caster", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            };
            var snap = new SceneSnapshot(verts.ToArray(), indices, mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var bindings = new[] { new OriginalStyleMaterialBinding(Vector3.One), new OriginalStyleMaterialBinding(Vector3.One) };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
                new OriginalFrameMaterialFlags(false, false, true) { SemanticRole = MaterialSemanticRole.Cloth },
            };
            var baseOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2);
            var gsOpts = baseOpts with
            {
                GroundShadow = new OriginalGroundShadowOptions(new(0f, -1f, 0f), new(0.02f, 0.02f, 0.02f, 0.85f), AlphaBlend: true, UseStencil: true),
            };
            var oVerts = verts.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 0f, 0)).ToArray();
            var oMats = new[]
            {
                new OriginalOutlineMaterial(0f, Vector4.Zero, DrawEnabled: false),
                new OriginalOutlineMaterial(0f, Vector4.Zero, DrawEnabled: false),
            };
            var outlineData = new OriginalOutlineData(oVerts, oMats);
            var outlineOpts = new OriginalOutlineOptions(Vector4.Zero, Matrix4x4.Identity, cam.Eye, 45f, 0f, Eligible: false);

            var noGs = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), outlineData, outlineOpts, baseOpts, flags), W, H);
            var withGs = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), outlineData, outlineOpts, gsOpts, flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);

            // Pixel on floor directly beneath caster (around y=52, x=48 -> world (0,0,0)): GroundShadow must darken it substantially!
            var pOff = SamplePixel(noGs, W / 2, 52);
            var pOn = SamplePixel(withGs, W / 2, 52);
            Assert.True(pOn.R < pOff.R - 40, $"Expected GroundShadow to darken floor pixel, noGs=({pOff.R},{pOff.G},{pOff.B}), withGs=({pOn.R},{pOn.G},{pOn.B}).");
        }

        // 2. Additive blend + WriteDepth: false + EnableFrustumCulling:
        {
            var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            AddQuad(verts, indices, 1.5f, 1.5f, 0.0f, Vector2.Zero, Vector2.One); // Mat 0: front red drawn FIRST at z=0
            AddQuad(verts, indices, 1.5f, 1.5f, 0.5f, Vector2.Zero, Vector2.One); // Mat 1: back green drawn SECOND at z=0.5
            // Mat 2: far off-screen right quad outside frustum
            uint b2 = (uint)verts.Count;
            verts.Add(new(new(200f, -1f, 0f), -Vector3.UnitZ, new(0, 1)));
            verts.Add(new(new(202f, -1f, 0f), -Vector3.UnitZ, new(1, 1)));
            verts.Add(new(new(202f,  1f, 0f), -Vector3.UnitZ, new(1, 0)));
            verts.Add(new(new(200f,  1f, 0f), -Vector3.UnitZ, new(0, 0)));
            indices.AddRange([b2, b2 + 2, b2 + 1, b2, b2 + 3, b2 + 2]);

            var mats = new[]
            {
                new SceneMaterial("FrontRed", 0, 6, new(0.8f, 0.0f, 0.0f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("BackGreen", 6, 6, new(0.0f, 0.8f, 0.0f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("Offscreen", 12, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            };
            var bindings = new[]
            {
                new OriginalStyleMaterialBinding(new(0.8f, 0.0f, 0.0f)),
                new OriginalStyleMaterialBinding(new(0.0f, 0.8f, 0.0f)),
                new OriginalStyleMaterialBinding(Vector3.One),
            };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
            };
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);

            // WriteDepth = true vs WriteDepth = false:
            var writeTrue = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, WriteDepth: true, false, EnableFrustumCulling: true, PipelineMode: RenderPipelineMode.ModernV2), flags), W, H);
            int culledDraws = renderer.LastSceneDrawCalls;
            Assert.True(SamplePixel(writeTrue, W / 2, H / 2).R > SamplePixel(writeTrue, W / 2, H / 2).G + 80);

            var writeFalse = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, WriteDepth: false, false, EnableFrustumCulling: false, PipelineMode: RenderPipelineMode.ModernV2), flags), W, H);
            int unculledDraws = renderer.LastSceneDrawCalls;
            Assert.True(SamplePixel(writeFalse, W / 2, H / 2).G > SamplePixel(writeFalse, W / 2, H / 2).R + 80,
                "Expected WriteDepth=false to allow back quad drawn later to pass depth test.");
            Assert.True(unculledDraws > culledDraws, $"Expected EnableFrustumCulling=true to cull offscreen material (culled={culledDraws}, unculled={unculledDraws}).");

            // Additive blend with WriteDepth=false: front red + back green = yellow (high R and high G)!
            var additive = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Additive, WriteDepth: false, false, PipelineMode: RenderPipelineMode.ModernV2), flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            var addCenter = SamplePixel(additive, W / 2, H / 2);
            Assert.True(addCenter.R >= 120 && addCenter.G >= 120, $"Expected Additive blend to accumulate red + green into yellow, got RGBA=({addCenter.R},{addCenter.G},{addCenter.B},{addCenter.A}).");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void V2StylePluginRendersIndependentUv1AndSignedMikkHandednessOnGpu(bool leftHanded)
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: leftHanded);
        var white = SolidTex("white", 255, 255, 255, 255);
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 1.5f, 1.5f, 0f, Vector2.Zero, Vector2.One);
        var mat = new SceneMaterial("PluginSurface", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body } };
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
        };
        OriginalFrameScene Frame(float uv1, bool mirrorUv0)
        {
            var geometry = verts.Select(v => mirrorUv0 ? v with { Uv = new(1f - v.Uv.X, v.Uv.Y) } : v).ToArray();
            var additional = new SceneAdditionalUvs(1, Enumerable.Repeat(
                new SceneAdditionalUvVertex(new(uv1, 0.25f, 0f, 0f), default, default, default), 4).ToArray());
            var snapshot = new SceneSnapshot(geometry, indices.ToArray(), [mat], [white], Matrix4x4.Identity, cam, -Vector3.UnitZ, additionalUvs: additional);
            return new(new(snapshot, [new(Vector3.One, DoubleSided: true)]), options: options, materials: flags);
        }

        var style = new ModernV2StageAFixesTests.StageAProbeV2Style();
        var drawCtx = new StyleDrawContext(
            Guid.Empty, 0, "PluginSurface", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 8f, Vector3.Zero, 0, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, cam.Eye, null, null, null);
        var provider = D3D12V2StylePluginAdapter.CreateProvider(style, 1, new Dictionary<int, StyleDrawContext> { [0] = drawCtx });
        Assert.NotNull(provider);

        using var renderer = new D3D12FrameRenderer { ModernV2PluginStyles = provider };
        RenderedFrame Capture(float uv1, bool mirrorUv0)
        {
            var image = renderer.Render(Frame(uv1, mirrorUv0), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            return image;
        }
        var img = Capture(.875f, mirrorUv0: false);
        var center = SamplePixel(img, W / 2, H / 2);
        var mirrored = SamplePixel(Capture(.875f, mirrorUv0: true), W / 2, H / 2);
        var lowUv1 = SamplePixel(Capture(.125f, mirrorUv0: false), W / 2, H / 2);
        Assert.All(new[] { center, mirrored, lowUv1 }, p => Assert.Equal(255, p.A));
        Assert.True(center.R <= 20 && center.G >= 160 && center.B >= 120, $"Positive Mikk sign and authored UV1: {center}.");
        Assert.True(mirrored.G < 10, $"Mirroring UV0 must reverse the Mikk sign: {mirrored}.");
        Assert.Equal(center.B, mirrored.B);
        Assert.Equal(center.G, lowUv1.G);
        Assert.True(center.B > lowUv1.B + 55, $"Changing only UV1 must change blue, independently of UV0: {center} vs {lowUv1}.");
        var offCenter = SamplePixel(img, leftHanded ? W * 3 / 4 : W / 4, H / 2);
        Assert.True(offCenter.R >= center.R + 40 && offCenter.R < offCenter.G,
            $"Expected off-center model position to increase red for LeftHanded={leftHanded}: {offCenter}.");
    }

    [Fact]
    public void CrossPassVisibilityConsistencyMatchesAcrossBaseShadowOutlineAndRayGi()
    {
        const int W = 96, H = 96;
        int centerIdx = (H / 2) * W + (W / 2);
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var zeroAlphaTex = SolidTex("zero-alpha", 240, 240, 240, 0);

        RenderedFrame RenderCase(
            OriginalSphereMode sphereMode, bool subAdd, int diffuseTex, int sphereTex,
            float toonAlphaWeight, Vector3 casterNormal, float alphaCutoff,
            out Vector4[] rayGiNormals, out RenderedFrame outlineFrame, out RenderedFrame shadowFrame,
            float worldZScale = 1f)
        {
            var world = Matrix4x4.CreateScale(1f, 1f, worldZScale);
            // 1. BasePass + RayGi GBuffer: green backplane at z=0.5, front subject quad at z=0.0.
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            AddQuad(verts, indices, 1.6f, 1.6f, 0.5f / worldZScale, Vector2.Zero, Vector2.One); // Mat 0: green backplane
            uint b1 = (uint)verts.Count;
            verts.Add(new(new(-0.9f, -0.9f, 0f), casterNormal, new(0f, 1f)));
            verts.Add(new(new( 0.9f, -0.9f, 0f), casterNormal, new(1f, 1f)));
            verts.Add(new(new( 0.9f,  0.9f, 0f), casterNormal, new(1f, 0f)));
            verts.Add(new(new(-0.9f,  0.9f, 0f), casterNormal, new(0f, 0f)));
            indices.AddRange([b1, b1 + 2, b1 + 1, b1, b1 + 3, b1 + 2]);

            var addUvs = new SceneAdditionalUvs(1, Enumerable.Repeat(
                new SceneAdditionalUvVertex(new(0.5f, 0.5f, 0f, 0f), default, default, default), verts.Count).ToArray());
            var mats = new[]
            {
                new SceneMaterial("GreenBack", 0, 6, new(0.05f, 0.95f, 0.05f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("Subject", 6, 6, new(0.95f, 0.15f, 0.15f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: diffuseTex, AlphaCutoff: alphaCutoff),
            };
            var toonFactor = new OriginalTextureFactor(new(1f, 1f, 1f, toonAlphaWeight), Vector4.Zero);
            var bindings = new[]
            {
                new OriginalStyleMaterialBinding(new(0.05f, 0.95f, 0.05f), DoubleSided: true),
                new OriginalStyleMaterialBinding(new(0.95f, 0.15f, 0.15f), SphereTexture: sphereTex, SphereMode: sphereMode, DoubleSided: true)
                {
                    SubTextureAdditive = subAdd,
                    TextureFactors = OriginalMaterialTextureFactors.Identity with { Toon = toonFactor },
                },
            };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
            };
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white, zeroAlphaTex], world, cam, -Vector3.UnitZ, additionalUvs: addUvs);
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new(0.05f, 0.95f, 0.05f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None,
                    Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)),
            };
            var baseScene = new OriginalFrameScene(new OriginalStyleScene(snap, bindings,
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)), null, null, opts, flags);

            using var session = new D3D12FrameSession();
            var baseImg = session.Capture(baseScene, W, H);
            Assert.Empty(session.LastDebugMessages);

            // RayGi GBuffer check on single subject quad (no backplane) so normalId.W == 0 iff clipped!
            var giVerts = verts.Skip(4).ToArray();
            var giSnap = new SceneSnapshot(giVerts, [0, 2, 1, 0, 3, 2], [mats[1] with { StartIndex = 0 }], [white, zeroAlphaTex],
                world, cam, -Vector3.UnitZ,
                additionalUvs: new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(0.5f, 0.5f, 0f, 0f), default, default, default), 4).ToArray()));
            var giScene = new OriginalFrameScene(new OriginalStyleScene(giSnap, [bindings[1]], baseScene.Surface.Profile), null, null, opts, [flags[1]]);
            string diagDir = Path.Combine(Path.GetTempPath(), "mda-raygi-crosspass-" + Guid.NewGuid().ToString("N")[..8]);
            string? prevDiag = Environment.GetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS");
            try
            {
                Environment.SetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS", diagDir);
                _ = session.Capture(giScene, W, H, rayGiOptions: new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 1, Strength: 0f));
                var binFile = Directory.GetFiles(diagDir, "normal-id-*.bin", SearchOption.AllDirectories).Single();
                rayGiNormals = MemoryMarshal.Cast<byte, Vector4>(File.ReadAllBytes(binFile)).ToArray();
            }
            finally
            {
                Environment.SetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS", prevDiag);
                try { if (Directory.Exists(diagDir)) Directory.Delete(diagDir, recursive: true); } catch { }
            }

            // 2. ShadowDepth (PCSM/CSM): subject at z=-1 casts onto white receiver at z=0.
            var shVerts = new List<SceneVertex>();
            var shIdx = new List<uint>();
            AddQuad(shVerts, shIdx, 1.8f, 1.8f, 0f, Vector2.Zero, Vector2.One); // Receiver at z=0
            uint sb = (uint)shVerts.Count;
            float casterZ = -1f / worldZScale;
            shVerts.Add(new(new(-1.0f, -1.0f, casterZ), casterNormal, new(0f, 1f)));
            shVerts.Add(new(new( 1.0f, -1.0f, casterZ), casterNormal, new(1f, 1f)));
            shVerts.Add(new(new( 1.0f,  1.0f, casterZ), casterNormal, new(1f, 0f)));
            shVerts.Add(new(new(-1.0f,  1.0f, casterZ), casterNormal, new(0f, 0f)));
            shIdx.AddRange([sb, sb + 2, sb + 1, sb, sb + 3, sb + 2]);
            var shMats = new[]
            {
                new SceneMaterial("Receiver", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("Caster", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: diffuseTex, AlphaCutoff: alphaCutoff),
            };
            var shFlags = new[]
            {
                new OriginalFrameMaterialFlags(false, true, false) { SemanticRole = MaterialSemanticRole.Cloth },
                new OriginalFrameMaterialFlags(true, false, false, SurfaceEnabled: false, ShadowDoubleSided: true) { SemanticRole = MaterialSemanticRole.Cloth },
            };
            var shSnap = new SceneSnapshot(shVerts.ToArray(), shIdx.ToArray(), shMats, [white, zeroAlphaTex], world, cam, -Vector3.UnitZ,
                additionalUvs: new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(0.5f, 0.5f, 0f, 0f), default, default, default), shVerts.Count).ToArray()));
            var shProfile = new OriginalStyleProfile(new(0.5f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
            var shScene = new OriginalFrameScene(new OriginalStyleScene(shSnap, [new OriginalStyleMaterialBinding(new(0.2f), DoubleSided: true), bindings[1]], shProfile),
                null, null, opts, shFlags);
            shadowFrame = session.Capture(shScene, W, H);
            Assert.Empty(session.LastDebugMessages);

            // 3. OutlinePass: extruded black outline on subject with SurfaceEnabled=false over green background.
            var smooth = new Vector3[]
            {
                Vector3.Normalize(new(-1f, -1f, 0f)), Vector3.Normalize(new(1f, -1f, 0f)),
                Vector3.Normalize(new(1f, 1f, 0f)), Vector3.Normalize(new(-1f, 1f, 0f)),
            };
            var outSnap = new SceneSnapshot(
                giVerts, [0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3],
                [mats[1] with { StartIndex = 0, IndexCount = 12 }], [white, zeroAlphaTex],
                world, cam, -Vector3.UnitZ,
                additionalUvs: giSnap.AdditionalUvs).WithSmoothNormals(new SceneSmoothNormals(smooth));
            var oVerts = giVerts.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
            var outlineData = new OriginalOutlineData(oVerts, [new(3.5f, new(0f, 0f, 0f, 1f), DrawEnabled: true)]);
            var outlineOpts = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, cam.Eye, 45f, 1.0f, Eligible: true);
            var outFlags = new[] { new OriginalFrameMaterialFlags(false, false, false, SurfaceEnabled: false) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f } };
            var outScene = new OriginalFrameScene(new OriginalStyleScene(outSnap, [bindings[1]], baseScene.Surface.Profile),
                outlineData, outlineOpts, opts with
                {
                    ModernV2 = opts.ModernV2! with { Features = new ModernV2FeatureOptions(EnableSmoothNormalOutline: true, EnableEyeOverHairStencil: false) }
                }, outFlags);
            outlineFrame = session.Capture(outScene, W, H);
            Assert.Empty(session.LastDebugMessages);
            return baseImg;
        }

        // Case 1: Regular .sph (alpha=0) -> OPAQUE across all 4 passes (Base=red, RayGI=hit, Shadow=darkens receiver, Outline=draws black edge).
        var sphBase = RenderCase(OriginalSphereMode.Multiply, false, 0, 1, 1f, -Vector3.UnitZ, 0.5f, out var sphGi, out var sphOut, out var sphShadow);
        Assert.True(SamplePixel(sphBase, W / 2, H / 2).R > 120);
        Assert.True(sphGi[centerIdx].W > 0.5f);
        Assert.True(SamplePixel(sphShadow, W / 2, H / 2).R < 200, $"Expected .sph(a=0) caster to cast shadow, got R={SamplePixel(sphShadow, W / 2, H / 2).R}");
        Assert.Contains(Enumerable.Range(0, W * H), idx => sphOut.Rgba[idx * 4 + 1] < 60); // Black outline pixels over green bg

        // Case 2: SubTextureMultiply (sub.a=0) -> CLIPPED across all 4 passes (Base=green bg, RayGI=0, Shadow=no shadow, Outline=no black edge).
        var subMulBase = RenderCase(OriginalSphereMode.SubTexture, false, 0, 1, 1f, -Vector3.UnitZ, 0.5f, out var subMulGi, out var subMulOut, out var subMulShadow);
        Assert.True(SamplePixel(subMulBase, W / 2, H / 2).G > SamplePixel(subMulBase, W / 2, H / 2).R + 80);
        Assert.Equal(0f, subMulGi[centerIdx].W);
        Assert.True(SamplePixel(subMulShadow, W / 2, H / 2).R >= 230, $"Expected clipped SubTextureMultiply not to cast shadow, got R={SamplePixel(subMulShadow, W / 2, H / 2).R}");
        Assert.DoesNotContain(Enumerable.Range(0, W * H), idx => subMulOut.Rgba[idx * 4 + 1] < 120);

        // Case 3: SubTextureAdd (sub.a=0, DiffuseTexture=0) -> OPAQUE across all 4 passes!
        var subAddBase = RenderCase(OriginalSphereMode.SubTexture, true, 0, 1, 1f, -Vector3.UnitZ, 0.5f, out var subAddGi, out var subAddOut, out var subAddShadow);
        Assert.True(SamplePixel(subAddBase, W / 2, H / 2).R > 120);
        Assert.True(subAddGi[centerIdx].W > 0.5f);
        Assert.True(SamplePixel(subAddShadow, W / 2, H / 2).R < 200);
        Assert.Contains(Enumerable.Range(0, W * H), idx => subAddOut.Rgba[idx * 4 + 1] < 60);

        // Case 4: ToonAlpha (toonWeight=0.1, normal perpendicular -> NdotL=0, AlphaCutoff=0.5) -> CLIPPED across all 4 passes!
        var toonClipBase = RenderCase(OriginalSphereMode.SubTexture, false, 0, 0, 0.1f, Vector3.UnitX, 0.5f, out var toonClipGi, out var toonClipOut, out var toonClipShadow);
        D3D12OriginalFrameTests.Save("v2-cross-pass-sph-subtex", sphBase);
        Assert.True(SamplePixel(toonClipBase, W / 2, H / 2).G > SamplePixel(toonClipBase, W / 2, H / 2).R + 80);
        Assert.Equal(0f, toonClipGi[centerIdx].W);
        Assert.True(SamplePixel(toonClipShadow, W / 2, H / 2).R >= 230, $"Expected ToonAlpha-clipped caster not to cast shadow, got R={SamplePixel(toonClipShadow, W / 2, H / 2).R}");
        Assert.DoesNotContain(Enumerable.Range(0, W * H), idx => toonClipOut.Rgba[idx * 4 + 1] < 120);

        // The inverse-transpose makes this tiny local normal valid in world space.
        // Normalizing it before the transform incorrectly uses the perpendicular fallback.
        var scaledBase = RenderCase(OriginalSphereMode.SubTexture, false, 0, 0, 0.1f, -1e-8f * Vector3.UnitZ,
            0.5f, out _, out var scaledOutline, out var scaledShadow, worldZScale: .0001f);
        Assert.True(SamplePixel(scaledBase, W / 2, H / 2).R > 120);
        Assert.True(SamplePixel(scaledShadow, W / 2, H / 2).R < 200);
        Assert.Contains(Enumerable.Range(0, W * H), idx => scaledOutline.Rgba[idx * 4 + 1] < 60);
    }

    [Fact]
    public void VertexColorAlphaAndSubTextureMultiplyRouteToTranslucentWithoutDepthWrite()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var halfAlphaSub = SolidTex("sub-half", 255, 255, 255, 128);

        // Front translucent quad (z=0) + mid translucent quad (z=0.3) + opaque blue backplane (z=0.6):
        // Because front & mid route to TranslucentNoDepthWrite (sorted back-to-front after opaque backplane),
        // front does NOT occlude mid via depth write even though front is mat 0!
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 1.5f, 1.5f, 0.0f, Vector2.Zero, Vector2.One); // Mat 0: front red via VertexColor.a=0.5 (verts 0..3)
        AddQuad(verts, indices, 1.5f, 1.5f, 0.3f, Vector2.Zero, Vector2.One); // Mat 1: mid green via SubTextureMultiply a=0.5 (verts 4..7)
        AddQuad(verts, indices, 1.5f, 1.5f, 0.6f, Vector2.Zero, Vector2.One); // Mat 2: opaque blue backplane (verts 8..11)

        var vColors = new SceneVertexColors([
            new(1f, 0.1f, 0.1f, 0.5f), new(1f, 0.1f, 0.1f, 0.5f), new(1f, 0.1f, 0.1f, 0.5f), new(1f, 0.1f, 0.1f, 0.5f),
            Vector4.One, Vector4.One, Vector4.One, Vector4.One,
            Vector4.One, Vector4.One, Vector4.One, Vector4.One,
        ]);
        var addUvs = new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(0.5f), default, default, default), 12).ToArray());
        var mats = new[]
        {
            new SceneMaterial("VtxTranslucentFront", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0) { UseVertexColor = true },
            new SceneMaterial("SubMulTranslucentMid", 6, 6, new(0.1f, 1f, 0.1f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("OpaqueBlueBack", 12, 6, new(0.1f, 0.1f, 1f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(Vector3.One),
            new OriginalStyleMaterialBinding(new(0.1f, 1f, 0.1f), SphereTexture: 1, SphereMode: OriginalSphereMode.SubTexture) { SubTextureAdditive = false },
            new OriginalStyleMaterialBinding(new(0.1f, 0.1f, 1f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
        };
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white, halfAlphaSub], Matrix4x4.Identity, cam, -Vector3.UnitZ,
            additionalUvs: addUvs, vertexColors: vColors);
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None, Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)),
        };

        using var renderer = new D3D12FrameRenderer();
        var img = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, bindings,
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)), null, null, opts, flags), W, H);
        Assert.Empty(renderer.LastDebugMessages);

        // Both front red (0.5), mid green (0.5 * 0.5), and opaque blue back (0.25) contribute cleanly!
        var px = SamplePixel(img, W / 2, H / 2);
        Assert.True(px.R > 80 && px.G > 60 && px.B > 50,
            $"Expected VertexColor.a + SubTextureMultiply translucent blend over opaque blue back, got RGBA=({px.R},{px.G},{px.B},{px.A}).");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReverseZScreenSpaceEffectsDistinguishGeometryFromSkyAndRespectEachToggle(bool far)
    {
        const int W = 96, H = 96;
        float distance = far ? 9500f : 8f;
        // Keep a world-unit footprint at either distance so the contact ray can cross multiple pixels.
        float fov = 2f * MathF.Atan(2f / distance) * 180f / MathF.PI;
        var cam = new SceneCamera(Vector3.Zero, new(0, 0, distance), Vector3.UnitY, 4f, 1f, 10000f, VerticalFovDegrees: fov, LeftHanded: true);
        var p = Vector4.Transform(new Vector4(0, 0, distance, 1), cam.ViewProjection(W, H));
        float reverseZ = 1f - p.Z / p.W;
        Assert.True(reverseZ > 0f && (far ? reverseZ <= 1e-5f : reverseZ > 1e-5f));
        var white = SolidTex("white", 255, 255, 255, 255);
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        AddQuad(verts, indices, 1.7f, 1.7f, distance, Vector2.Zero, Vector2.One);
        AddQuad(verts, indices, .57f, .57f, distance + .5f, Vector2.Zero, Vector2.One); // Eyebrow behind hair.
        AddQuad(verts, indices, .27f, 1.15f, distance - (far ? .55f : .38f), Vector2.Zero, Vector2.One); // Depth discontinuity for SSAO/contact.
        for (int i = 8; i < verts.Count; i++)
            verts[i] = verts[i] with { Position = verts[i].Position + Vector3.UnitX * 1.04f };

        var mats = new[]
        {
            new SceneMaterial("FarHair", 0, 6, new(0.15f, 0.25f, 0.90f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("FarEyebrow", 6, 6, new(1.0f, 0.95f, 0.15f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("Contact occluder", 12, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.15f, 0.25f, 0.90f)),
            new OriginalStyleMaterialBinding(new(0.95f, 0.90f, 0.15f)),
            new OriginalStyleMaterialBinding(new(.2f), DoubleSided: true),
        };
        var charId = Guid.NewGuid();
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair, LightReceiverObjectId = charId },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow, LightReceiverObjectId = charId },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
        };
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white], Matrix4x4.Identity, cam,
            Vector3.Normalize(new(.7f, 0f, -1f)));
        using var session = new D3D12FrameSession();
        RenderedFrame Capture(bool ao = false, bool contact = false, bool eye = false)
        {
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ScreenSpaceAo = new(Enabled: ao, Strength: 1f, Radius: .85f, SampleCount: 16),
                ModernV2 = new(ModernV2ToneMappingMode.None,
                    Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableHairOnFaceShadow: false,
                        EnableContactShadow: contact, ContactShadowStrength: 1f, ContactShadowLength: 2f),
                    Features: new(EnableEyeOverHairStencil: eye, EyeOverHairOpacity: 0.8f),
                    LightingFeedback: new(HairAnisotropicSpecularStrength: 0f)),
            };
            var result = session.Capture(new(new(snap, bindings), options: opts, materials: flags), W, H);
            Assert.Empty(session.LastDebugMessages);
            Assert.Equal(ao, session.ModernV2Statistics!.SemanticSsaoActive);
            Assert.Equal(contact, session.ModernV2Statistics!.ContactShadowActive);
            Assert.Equal(eye, session.ModernV2Statistics!.EyeOverHairStencilActive);
            Assert.Equal(default((byte, byte, byte, byte)), SamplePixel(result, 0, 0));
            return result;
        }

        var baseline = Capture();
        var hair = SamplePixel(baseline, W / 2, H / 2);
        Assert.True(hair.A == 255 && hair.B > hair.R + 40, $"Overlay disabled should show blue hair, got {hair}.");
        var eyeOnly = SamplePixel(Capture(eye: true), W / 2, H / 2);
        Assert.True(eyeOnly.R > hair.R + 35 && eyeOnly.G > hair.G + 35, $"Overlay enabled should composite the eyebrow: {eyeOnly} vs {hair}.");
        var aoOnly = Capture(ao: true);
        if (far)
            Assert.Equal(baseline.Rgba, aoOnly.Rgba); // SSAO intentionally fades out well before 9500 world units.
        else
            Assert.True(DarkenedHairPixels(aoOnly) > 4, "Nearby depth discontinuity must produce SSAO.");
        Assert.True(DarkenedHairPixels(Capture(contact: true)) > 4, $"Contact rays must darken hair next to the occluder (far={far}).");
        var all = Capture(ao: true, contact: true, eye: true);
        var center = SamplePixel(all, W / 2, H / 2);
        Assert.True(center.A == 255 && center.R > hair.R + 35 && center.G > hair.G + 35,
            $"Eye overlay should remain visible with both screen-space passes active: {center}.");
        if (far)
            D3D12OriginalFrameTests.Save("v2-reverse-z-far-plane", all);

        int DarkenedHairPixels(RenderedFrame changed)
        {
            int count = 0;
            for (int y = H / 2 - 15; y <= H / 2 + 15; y++)
            for (int x = W / 2 + 2; x < W / 2 + 18; x++)
            {
                var before = SamplePixel(baseline, x, y);
                var after = SamplePixel(changed, x, y);
                if (before.B > before.R + 40 && after.A == before.A && after.B + 2 < before.B) count++;
            }
            return count;
        }
    }

    [Fact]
    public void PathTracingBeforePostDepthStyledEyeGuardAndMultiFrameSessionReuseClean()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);

        // 1. PT BeforePostProcess depth probe (triggers ExtractLinearDepthForPostProcess) + zero debug/barrier messages!
        {
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            AddQuad(verts, indices, 0.9f, 0.9f, 0f, Vector2.Zero, Vector2.One);
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(),
                [new SceneMaterial("PtQuad", 0, 6, new(0.8f, 0.2f, 0.2f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
                [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth } };
            const string depthProbeHook = """
                float4 MdaEvaluatePostProcess(MdaPostProcessVSOut input) : SV_Target
                {
                    float4 c = MdaSampleSceneColor(input.Uv);
                    float d = MdaSampleSceneDepth(input.Uv);
                    if (d < 0.999)
                        return float4(c.r, max(c.g, 0.75), c.b, c.a);
                    return c;
                }
                """;
            var stack = new D3D12PostProcessStackDescriptor([
                new D3D12PostProcessEffectDescriptor("pt.depth-probe", D3D12PostProcessHookPoint.BeforePostProcess, true, true,
                    [new D3D12PostProcessSubPassDescriptor("main", depthProbeHook, "MdaEvaluatePostProcess")]),
            ]);
            var ptOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new(0, 0, 0, 1), PipelineMode: RenderPipelineMode.PathTracing)
            {
                PathTracing = new PathTracingOptions(PathTracingShadingMode.ToonHybrid, SamplesPerFrame: 1, MaxBounces: 1,
                    ProgressiveAccumulation: false, Denoiser: RayGiDenoiser.Off, UseHardwareRayTracing: false),
            };
            using var session = new D3D12FrameSession();
            var ptImg = session.Capture(new OriginalFrameScene(new OriginalStyleScene(snap, [new(new(0.8f, 0.2f, 0.2f))]), null, null, ptOpts, flags),
                W, H, postProcess: stack);
            Assert.Empty(session.LastDebugMessages);
            var center = SamplePixel(ptImg, W / 2, H / 2);
            Assert.True(center.G >= 120, $"Expected PT BeforePostProcess depth extract to boost green without barrier error, got RGBA=({center.R},{center.G},{center.B},{center.A}).");

            // 2. Long pure PT multi-frame reuse (20 frames without BeforePostProcess depth hook) -> zero descriptor leaks/errors!
            var purePtOpts = ptOpts with
            {
                PathTracing = ptOpts.PathTracing! with { ProgressiveAccumulation = true },
            };
            var pureScene = new OriginalFrameScene(new OriginalStyleScene(snap, [new(new(0.8f, 0.2f, 0.2f))]), null, null, purePtOpts, flags);
            RenderedFrame? lastPure = null;
            for (int f = 0; f < 20; f++)
            {
                lastPure = session.Capture(pureScene, W, H);
                Assert.Empty(session.LastDebugMessages);
            }
            Assert.NotNull(lastPure);
            D3D12OriginalFrameTests.Save("v2-pt-long-reuse", lastPure!);
        }

        // 3. PT PhysicalWithStyledCharacters respects EnableEyeOverHairStencil guard!
        {
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            AddQuad(verts, indices, 1.3f, 1.3f, -0.2f, Vector2.Zero, Vector2.One); // Mat 0: Hair
            AddQuad(verts, indices, 0.8f, 0.6f,  0.2f, Vector2.Zero, Vector2.One); // Mat 1: Eyebrow behind hair
            var mats = new[]
            {
                new SceneMaterial("PtHair", 0, 6, new(0.10f, 0.18f, 0.92f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("PtEyebrow", 6, 6, new(1.0f, 0.95f, 0.10f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            };
            var bindings = new[]
            {
                new OriginalStyleMaterialBinding(new(0.10f, 0.16f, 0.85f)),
                new OriginalStyleMaterialBinding(new(0.95f, 0.90f, 0.10f)),
            };
            var charId = Guid.NewGuid();
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair, LightReceiverObjectId = charId },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow, LightReceiverObjectId = charId },
            };
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);

            OriginalFrameScene MakePtStyled(bool eyeOverHair) => new(new OriginalStyleScene(snap, bindings), null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.PathTracing)
                {
                    PathTracing = new PathTracingOptions(PathTracingShadingMode.PhysicalWithStyledCharacters, SamplesPerFrame: 1, MaxBounces: 1,
                        ProgressiveAccumulation: false, Denoiser: RayGiDenoiser.Off, UseHardwareRayTracing: false),
                    ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                        Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: eyeOverHair, EyeOverHairOpacity: 0.8f),
                        LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0f)),
                }, flags);

            using var session = new D3D12FrameSession();
            var eyeOff = session.Capture(MakePtStyled(false), W, H);
            Assert.Empty(session.LastDebugMessages);
            var eyeOn = session.Capture(MakePtStyled(true), W, H);
            Assert.Empty(session.LastDebugMessages);

            var offPx = SamplePixel(eyeOff, W / 2, H / 2);
            var onPx = SamplePixel(eyeOn, W / 2, H / 2);
            Assert.True(offPx.B > offPx.R + 50, $"Expected PT styled overlay with EnableEyeOverHairStencil=false to stay blue hair, got RGBA=({offPx.R},{offPx.G},{offPx.B}).");
            Assert.True(onPx.R >= 80 && onPx.G >= 80, $"Expected PT styled overlay with EnableEyeOverHairStencil=true to composite yellow eyebrow, got RGBA=({onPx.R},{onPx.G},{onPx.B}).");
        }

        // 4. Session & Renderer reuse after scene reset (Scene A -> completely different Scene B topology/materials/camera)!
        {
            var vertsA = new List<SceneVertex>();
            var idxA = new List<uint>();
            AddQuad(vertsA, idxA, 1.5f, 1.5f, 0f, Vector2.Zero, Vector2.One);
            AddQuad(vertsA, idxA, 0.8f, 0.8f, -0.3f, Vector2.Zero, Vector2.One);
            var snapA = new SceneSnapshot(vertsA.ToArray(), idxA.ToArray(),
                [new SceneMaterial("A0", 0, 6, new(0.1f, 0.1f, 0.9f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                 new SceneMaterial("A1", 6, 6, new(0.9f, 0.9f, 0.1f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
                [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
            var sceneA = new OriginalFrameScene(new OriginalStyleScene(snapA, [new(new(0.1f, 0.1f, 0.9f)), new(new(0.9f, 0.9f, 0.1f))]), null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.PathTracing)
                {
                    PathTracing = new PathTracingOptions(PathTracingShadingMode.ToonHybrid, SamplesPerFrame: 1, MaxBounces: 1,
                        ProgressiveAccumulation: false, Denoiser: RayGiDenoiser.Off, UseHardwareRayTracing: false),
                },
                [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair },
                 new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow }]);

            var camB = new SceneCamera(new(0, 0, -3f), Vector3.Zero, Vector3.UnitY, 2f, 0.1f, 30f, VerticalFovDegrees: 40f, LeftHanded: true);
            var vertsB = new List<SceneVertex>();
            var idxB = new List<uint>();
            AddQuad(vertsB, idxB, 1.2f, 1.2f, 0f, Vector2.Zero, Vector2.One);
            var snapB = new SceneSnapshot(vertsB.ToArray(), idxB.ToArray(),
                [new SceneMaterial("B0", 0, 6, new(0.95f, 0.15f, 0.25f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
                [white], Matrix4x4.Identity, camB, -Vector3.UnitZ);
            var sceneB = new OriginalFrameScene(new OriginalStyleScene(snapB, [new(new(0.95f, 0.15f, 0.25f))]), null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
                {
                    ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
                },
                [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth }]);

            byte[] expectedB;
            using (var fresh = new D3D12FrameSession())
            {
                expectedB = fresh.Capture(sceneB, W, H).Rgba;
            }

            using var reusedSession = new D3D12FrameSession();
            _ = reusedSession.Capture(sceneA, W, H);
            var actualB = reusedSession.Capture(sceneB, W, H);
            Assert.Empty(reusedSession.LastDebugMessages);
            Assert.Equal(expectedB, actualB.Rgba);

            using var reusedRenderer = new D3D12FrameRenderer();
            _ = reusedRenderer.Render(sceneA, W, H);
            var rendererB = reusedRenderer.Render(sceneB, W, H);
            Assert.Empty(reusedRenderer.LastDebugMessages);
            Assert.Equal(expectedB, rendererB.Rgba);
            D3D12OriginalFrameTests.Save("v2-session-reset-reuse", rendererB);
        }
    }

    [Fact]
    public void DarkSceneAmbientFloorWithActiveSkyAndMaxEnvironmentStrengthClampsWithoutThrowing()
    {
        const int W = 64, H = 64;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        // Back-lit quad (Normal = +Z while LightDirection = -Z) to observe ambient floor directly.
        var verts = new SceneVertex[]
        {
            new(new(-1.5f, -1.5f, 0f), Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.5f, -1.5f, 0f), Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.5f,  1.5f, 0f), Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.5f,  1.5f, 0f), Vector3.UnitZ, new(0f, 0f)),
        };
        var snap = new SceneSnapshot(verts, [0, 2, 1, 0, 3, 2],
            [new SceneMaterial("ShadowedBody", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
            [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dark-floor-probe",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new D3D12PluginInlineTexture("sky-2x1", 2, 1, D3D12PluginTexturePixelFormat.Rgba8Unorm, new byte[] { 12, 12, 12, 255, 12, 12, 12, 255 }),
            Intensity: 1.0f,
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: false);
        var lighting = new SceneLightingSnapshot([], settings: new SceneLightingSettings(EnvironmentStrength: SceneLightingSettings.MaxEnvironmentStrength));
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth } };

        using var session = new D3D12FrameSession();
        byte RenderFloor(float floor)
        {
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.None,
                    LightingFeedback: new ModernV2LightingFeedbackOptions(DarkSceneAmbientFloor: floor, ChromaticAmbientTintStrength: 0.5f)),
            };
            var scene = new OriginalFrameScene(
                new OriginalStyleScene(snap, [new(new(0.2f))], new(new(0.1f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                null, null, opts, flags, lighting: lighting);
            var img = session.Capture(scene, W, H, skyEnvironment: sky);
            Assert.Empty(session.LastDebugMessages);
            return SamplePixel(img, W / 2, H / 2).R;
        }

        byte r34 = RenderFloor(0.34f);
        byte r40 = RenderFloor(0.40f);
        byte r50 = RenderFloor(0.50f);
        Assert.True(r40 >= r34 && r50 >= r40 && r50 > 0, $"Expected monotonic ambient floor clamping: r34={r34}, r40={r40}, r50={r50}");
    }

    [Fact]
    public void MaterialBoundsCacheInvalidatesOnWithMaterialsTopologyChange()
    {
        const int W = 64, H = 64;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        // Quad 0: far offscreen (x = 200..202)
        uint b0 = (uint)verts.Count;
        verts.Add(new(new(200f, -1f, 0f), -Vector3.UnitZ, new(0f, 1f)));
        verts.Add(new(new(202f, -1f, 0f), -Vector3.UnitZ, new(1f, 1f)));
        verts.Add(new(new(202f,  1f, 0f), -Vector3.UnitZ, new(1f, 0f)));
        verts.Add(new(new(200f,  1f, 0f), -Vector3.UnitZ, new(0f, 0f)));
        indices.AddRange([b0, b0 + 2, b0 + 1, b0, b0 + 3, b0 + 2]);
        // Quad 1: centered in view (x = -1.5..1.5)
        AddQuad(verts, indices, 1.5f, 1.5f, 0f, Vector2.Zero, Vector2.One);

        var matRed = new SceneMaterial("TopoRed", 0, 6, new(0.95f, 0.1f, 0.1f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var matHidden = new SceneMaterial("TopoHidden", 6, 6, new(0.1f, 0.95f, 0.1f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var snap1 = new SceneSnapshot(verts.ToArray(), indices.ToArray(), [matRed, matHidden], [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var snap2 = snap1.WithMaterials([matRed with { StartIndex = 0, IndexCount = 12 }, matHidden with { StartIndex = 12, IndexCount = 0 }]);

        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage, SurfaceEnabled = true },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage, SurfaceEnabled = false },
        };
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            EnableFrustumCulling: true, BackgroundColor: new(0f, 0f, 0f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
        };

        using var renderer = new D3D12FrameRenderer();
        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.95f, 0.1f, 0.1f)), new OriginalStyleMaterialBinding(new(0.1f, 0.95f, 0.1f)) };
        var img1 = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap1, bindings), null, null, opts, flags), W, H);
        Assert.Equal(0, renderer.LastSceneDrawCalls);
        Assert.Equal(0, SamplePixel(img1, W / 2, H / 2).R);

        // Same VertexRevision and World, only StartIndex changed via WithMaterials -> bounds cache must invalidate and render red!
        var img2 = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap2, bindings), null, null, opts, flags), W, H);
        Assert.Empty(renderer.LastDebugMessages);
        Assert.True(renderer.LastSceneDrawCalls >= 1, $"Expected material bounds cache to invalidate after WithMaterials, drawCalls={renderer.LastSceneDrawCalls}");
        Assert.True(SamplePixel(img2, W / 2, H / 2).R >= 180, $"Expected centered quad to render red after WithMaterials, got RGBA=({SamplePixel(img2, W / 2, H / 2)}).");
    }

    [Fact]
    public void RayGiSsaaReusesEachSamplesPrimaryShadowAcrossRecordingSlots()
    {
        const int W = 65, H = 49, samples = 2;
        int slots = D3D12SsaaGiMemoryBudget.MaximumInFlightFrames;
        var source = D3D12SubTextureGiReceiverTests.Fixture(noDiffuse: false, additive: false, receive: true);
        Assert.Equal(1f, source.Surface.Snapshot.Materials[0].Diffuse.W); // Only shadow can remove this opaque GI receiver.
        var options = source.Options! with { PipelineMode = RenderPipelineMode.ModernV2, SpatialSamples = samples };
        var shadowed = new OriginalFrameScene(source.Surface, options: options, materials: source.Materials);
        var litFlags = source.Materials.ToArray();
        litFlags[0] = litFlags[0] with { ReceiveSelfShadow = false };
        var lit = new OriginalFrameScene(source.Surface, options: options, materials: litFlags);
        var gi = D3D12GiTextureFactorTests.Options(LightingMode.SoftwareRayTracing) with { SamplesPerPixel = 1, Strength = 0f };
        var shadow = options.SelfShadow!;
        string directory = Path.Combine(AppContext.BaseDirectory, "raygi-stage-a-" + Guid.NewGuid().ToString("N"));
        string? previousDiagnostics = Environment.GetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS");
        bool requireInfoQueue = Environment.GetEnvironmentVariable("MMD_D3D12_DEBUG") == "1";
        try
        {
            Environment.SetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS", directory);
            using var session = new D3D12FrameSession();

            RenderedFrame Capture(OriginalFrameScene candidate, bool receivesShadow)
            {
                var image = session.Capture(candidate, W, H, rayGiOptions: gi);
                if (session.DebugLayerEnabled && session.DebugInfoQueueAvailable)
                    Assert.Empty(session.LastDebugMessages);
                Assert.Equal(samples, session.RayGiStatistics!.DispatchCount);
                Assert.Equal(samples, session.Statistics!.SpatialAccumulationDispatches);
                var files = Directory.GetFiles(directory, "normal-id-*.bin", SearchOption.AllDirectories);
                Assert.Equal(samples, files.Length);
                foreach (string file in files)
                {
                    var ids = MemoryMarshal.Cast<byte, Vector4>(File.ReadAllBytes(file));
                    Assert.Equal(W * H, ids.Length);
                    Assert.Equal(0f, ids[0].W);
                    float receiverId = ids[H / 2 * W + W / 2].W;
                    if (receivesShadow)
                        Assert.Equal(0f, receiverId);
                    else
                        Assert.InRange(receiverId, 1f, 2f);
                }
                Directory.Delete(directory, recursive: true);
                Assert.Equal(default((byte, byte, byte, byte)), SamplePixel(image, 0, 0));
                return image;
            }

            var litCenter = SamplePixel(Capture(lit, receivesShadow: false), W / 2, H / 2);
            Assert.Equal(255, litCenter.A);
            var bySlot = new Dictionary<int, nint[]>();
            var liveIdentities = new HashSet<nint>();
            int? previousSlot = null;
            for (int i = 0; i < 2 * slots; i++)
            {
                var center = SamplePixel(Capture(shadowed, receivesShadow: true), W / 2, H / 2);
                Assert.True(center.A is > 0 and < 255 && center.R > 0 && litCenter.R > center.R + 8,
                    $"A visible receiver must darken under the caster: lit={litCenter}, shadow={center}.");
                var targets = session.Runtime.Transients.RecordedTextureStates()
                    .Where(t => t.Format == Format.R32_Typeless && t.Width == (uint)shadow.Width && t.Height == shadow.Height)
                    .ToArray();
                Assert.Equal(samples, targets.Length);
                Assert.All(targets, t => Assert.Equal(ResourceStates.PixelShaderResource, t.EndState));
                var identities = targets.Select(t => t.Identity).ToArray();
                int slot = session.Runtime.SlotIndex;
                if (previousSlot is int previous)
                    Assert.Equal((previous + 1) % slots, slot);
                previousSlot = slot;
                if (i < slots)
                {
                    bySlot.Add(slot, identities);
                    Assert.All(identities, identity => Assert.True(identity != 0 && liveIdentities.Add(identity)));
                }
                else
                {
                    Assert.Equal(bySlot[slot], identities);
                }
            }
            Assert.Equal(slots, bySlot.Count);
            if (requireInfoQueue)
                Assert.True(session.DebugLayerEnabled && session.DebugInfoQueueAvailable,
                    $"MMD_D3D12_DEBUG=1 did not activate the layer/InfoQueue (layer={session.DebugLayerEnabled}, queue={session.DebugInfoQueueAvailable}).");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS", previousDiagnostics);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TranslucentIndexBufferReordersWithinOneCommandListWithoutOverwritingEarlierDraws()
    {
        const int W = 48, H = 48, trianglesPerGroup = 36;
        var left = new SceneCamera(new(-4, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, .1f, 20f, LeftHanded: true);
        var right = left with { Eye = new(4, 0, -5) };
        // The authored order (middle, left, right) is unsorted from both cameras.
        var vertices = new[] { 0f, -1.2f, 1.2f }.SelectMany(x => new SceneVertex[]
        {
            new(new(x - .22f, -.3f, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new(x + .22f, -.3f, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new(x, .3f, 0), -Vector3.UnitZ, Vector2.UnitY),
        }).ToArray();
        int[] middle = [0, 2, 1], low = [3, 5, 4], high = [6, 8, 7];
        static int[] Group(int[] triangle, int count) => Enumerable.Repeat(triangle, count).SelectMany(t => t).ToArray();
        var authored = Group(middle, trianglesPerGroup).Concat(Group(low, trianglesPerGroup)).Concat(Group(high, trianglesPerGroup)).ToArray();
        var large = Mesh(authored);
        var small = Mesh([.. middle, .. low, .. high]);
        SceneSnapshot Mesh(int[] indices) => new(vertices, indices.Select(i => (uint)i).ToArray(),
            [new("Sorted", 0, indices.Length, new(1f, 1f, 1f, .5f), Vector3.Zero, Vector3.Zero, 8f)],
            [], Matrix4x4.Identity, left, -Vector3.UnitZ);

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var renderer = new ModernV2Renderer(runtime, cache);
        var context = runtime.Begin();
        try
        {
            long frameId = runtime.FrameId;
            nint list = context.Commands.NativePointer;
            var geometry = Field<object>(renderer, "geometryPasses");
            var slots = Field<Array>(geometry, "translucentSlotIbs");
            var remapSlots = Field<Array>(geometry, "translucentSlotPrimIds");
            int slot = runtime.SlotIndex;
            renderer.BeginExternalFrame(0, 4, 1);
            var heap = context.Own(context.Device.CreateDescriptorHeap(new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 1)));
            var handle = heap.GetCPUDescriptorHandleForHeapStart();
            const Format format = Format.R16G16B16A16_Float;
            var resource = context.Own(context.Device.CreateCommittedResource(HeapType.Default,
                ResourceDescription.Texture2D(format, W, H, flags: ResourceFlags.AllowRenderTarget), ResourceStates.RenderTarget));
            context.Device.CreateRenderTargetView(resource, null, handle);
            var output = new D3D12GpuTarget("test-sorted-hdr", resource, handle, W, H, format, false);

            var first = Draw(large, left);
            var firstRemap = Assert.IsAssignableFrom<object>(remapSlots.GetValue(slot));
            var leftIndices = Group(high, trianglesPerGroup).Concat(Group(middle, trianglesPerGroup)).Concat(Group(low, trianglesPerGroup)).ToArray();
            var leftRemap = Enumerable.Range(2 * trianglesPerGroup, trianglesPerGroup)
                .Concat(Enumerable.Range(0, 2 * trianglesPerGroup)).ToArray();
            Assert.Equal(leftIndices, Read(first, authored.Length));
            Assert.Equal(leftRemap, Read(firstRemap, leftRemap.Length));
            Assert.Same(first, Draw(large, left)); // Unchanged sort can reuse the same upload.
            Assert.Same(firstRemap, remapSlots.GetValue(slot));

            var second = Draw(large, right);
            var secondRemap = Assert.IsAssignableFrom<object>(remapSlots.GetValue(slot));
            var rightIndices = Group(low, trianglesPerGroup).Concat(Group(middle, trianglesPerGroup)).Concat(Group(high, trianglesPerGroup)).ToArray();
            var rightRemap = Enumerable.Range(trianglesPerGroup, trianglesPerGroup)
                .Concat(Enumerable.Range(0, trianglesPerGroup)).Concat(Enumerable.Range(2 * trianglesPerGroup, trianglesPerGroup)).ToArray();
            Assert.Equal(rightIndices, Read(second, authored.Length));
            Assert.Equal(rightRemap, Read(secondRemap, rightRemap.Length));
            Assert.NotEqual(Address(first), Address(second));
            Assert.NotEqual(Address(firstRemap), Address(secondRemap));

            var last = Draw(small, right);
            Assert.Equal(low.Concat(middle).Concat(high).ToArray(), Read(last, 9));
            Assert.NotEqual(Address(second), Address(last));
            foreach (var entry in new[] { first, second, last })
                Assert.Equal((ulong)authored.Length * sizeof(uint), Field<ID3D12Resource>(entry, "Resource").Description.Width);
            Assert.Equal(leftIndices, Read(first, authored.Length));
            Assert.Equal(rightIndices, Read(second, authored.Length));
            Assert.Equal(leftRemap, Read(firstRemap, leftRemap.Length));
            Assert.Equal(rightRemap, Read(secondRemap, rightRemap.Length));
            runtime.Wait(runtime.Submit());

            object Draw(SceneSnapshot mesh, SceneCamera camera)
            {
                var frame = new OriginalFrameScene(new(mesh, [new(Vector3.One, DoubleSided: true)]),
                    options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                        CameraOverride: camera, BackgroundColor: Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2));
                var vb = cache.Buffer(MemoryMarshal.AsBytes(mesh.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = cache.Buffer(MemoryMarshal.AsBytes(mesh.Indices), ResourceStates.IndexBuffer);
                var result = renderer.RecordSsaaSampleHdr(context, frame, output, null, null, vb, ib);
                Assert.Equal(1, result.SceneDrawCalls);
                Assert.Equal(frameId, runtime.FrameId);
                Assert.Equal(list, context.Commands.NativePointer);
                return Assert.IsAssignableFrom<object>(slots.GetValue(slot));
            }
        }
        finally { runtime.Abort(); }

        // Test-only introspection of the actual mapped buffers bound by the draw.
        static T Field<T>(object source, string name) => Assert.IsAssignableFrom<T>(
            source.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(source));
        static ulong Address(object entry) => Field<ID3D12Resource>(entry, "Resource").GPUVirtualAddress;
        static int[] Read(object entry, int count)
        {
            var contents = new int[count];
            nint mapped = Field<nint>(entry, "MappedPtr");
            Assert.NotEqual((nint)0, mapped);
            Marshal.Copy(mapped, contents, 0, count);
            return contents;
        }
    }

    [Theory]
    [InlineData(1, FrameAlphaOutput.LegacyMax, FrameAntialiasing.Off, false)]
    [InlineData(4, FrameAlphaOutput.LegacyMax, FrameAntialiasing.Off, false)]
    [InlineData(4, FrameAlphaOutput.Straight, FrameAntialiasing.Off, false)]
    [InlineData(1, FrameAlphaOutput.Straight, FrameAntialiasing.Msaa4X, true)]
    [Trait("Category", "Gpu")]
    public void IntersectingTransparentQuadsMatchLocalSourceOverAtAllFourProbes(
        int spatialSamples, FrameAlphaOutput alphaOutput, FrameAntialiasing antialiasing, bool opaqueBackground)
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var verts = new SceneVertex[]
        {
            // Crossed Red quad: z = -0.35 on left, +0.35 on right
            new(new(-1.5f, -1.2f, -0.35f), -Vector3.UnitZ, new(0, 1)),
            new(new( 1.5f, -1.2f,  0.35f), -Vector3.UnitZ, new(1, 1)),
            new(new( 1.5f,  1.2f,  0.35f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.5f,  1.2f, -0.35f), -Vector3.UnitZ, new(0, 0)),
            // Crossed Blue quad: z = +0.35 on left, -0.35 on right
            new(new(-1.5f, -1.2f,  0.35f), -Vector3.UnitZ, new(0, 1)),
            new(new( 1.5f, -1.2f, -0.35f), -Vector3.UnitZ, new(1, 1)),
            new(new( 1.5f,  1.2f, -0.35f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.5f,  1.2f,  0.35f), -Vector3.UnitZ, new(0, 0)),
        };
        var indices = new uint[] { 0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6 };
        var mats = new[]
        {
            new SceneMaterial("CrossRed", 0, 6, new(1f, 0f, 0f, 0.55f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("CrossBlue", 6, 6, new(0f, 0f, 1f, 0.55f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
        };
        var snap = new SceneSnapshot(verts, indices, mats, [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, Antialiasing: antialiasing,
            SpatialSamples: spatialSamples, AlphaOutput: alphaOutput,
            BackgroundColor: opaqueBackground ? new(0f, 1f, 0f, 1f) : Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
        };
        var frame = new OriginalFrameScene(
            new(snap, [new(new(1f, 0f, 0f), DoubleSided: true), new(new(0f, 0f, 1f), DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            null, null, opts,
            [new(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent }, new(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent }]);

        using var session = new D3D12FrameSession();
        session.ModernV2PluginStyles = new CrossColorProbeStyle();
        RenderedFrame? last = null;
        for (int i = 0; i < 4; i++)
        {
            last = session.Capture(frame, W, H);
            Assert.Empty(session.LastDebugMessages);
            Assert.Equal(OriginalFrameMath.MsaaSampleCount(antialiasing), session.Statistics!.MsaaSampleCount);
        }
        var left = SamplePixel(last!, W / 3, H / 2);
        var right = SamplePixel(last!, (2 * W) / 3, H / 2);
        Assert.True(left.R > left.B + 20, $"Expected Red over Blue on left, got RGBA=({left.R},{left.G},{left.B},{left.A}).");
        Assert.True(right.B > right.R + 20, $"Expected Blue over Red on right, got RGBA=({right.R},{right.G},{right.B},{right.A}).");

        const float srcAlpha = 0.55f;
        float composedAlpha = opaqueBackground ? 1f : srcAlpha + srcAlpha * (1f - srcAlpha);
        float divisor = alphaOutput == FrameAlphaOutput.Straight ? composedAlpha : 1f;
        static int Encode(float linear)
            => (int)MathF.Round(255f * (linear <= 0.0031308f ? 12.92f * linear : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f));
        int front = Encode(srcAlpha / divisor);
        int back = Encode(srcAlpha * (1f - srcAlpha) / divisor);
        int expectedG = opaqueBackground ? Encode((1f - srcAlpha) * (1f - srcAlpha)) : 0;
        var background = SamplePixel(last!, 2, 2);
        Assert.Equal(opaqueBackground ? 255 : 0, background.G);
        Assert.Equal(opaqueBackground ? 255 : 0, background.A);
        (int X, int Y, bool RedInFront)[] probes = [(32, 48, true), (64, 48, false), (42, 60, true), (54, 36, false)];
        foreach (var (x, y, redInFront) in probes)
        {
            var actual = SamplePixel(last!, x, y);
            int expectedR = redInFront ? front : back;
            int expectedB = redInFront ? back : front;
            int expectedA = (int)MathF.Round(composedAlpha * 255f);
            Assert.True(Math.Abs(actual.R - expectedR) <= 1 && Math.Abs(actual.G - expectedG) <= 1 &&
                Math.Abs(actual.B - expectedB) <= 1 && Math.Abs(actual.A - expectedA) <= 1,
                $"Probe ({x},{y}) should be ({expectedR},{expectedG},{expectedB},{expectedA}), got ({actual.R},{actual.G},{actual.B},{actual.A}).");
        }
    }

    private sealed class CrossColorProbeStyle : IModernV2PluginStyleProvider
    {
        private static readonly ModernV2PluginMaterialDrawData Draw = new(SurfaceShader: new("round3-cross-colors", """
            #include "ModernV2/SurfaceContract.hlsli"
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                MdaV2SurfaceOutput output = MdaV2CreateDefaultSurfaceOutput(input);
                output.ColorLinear = drawData.BaseColor.rgb;
                output.Alpha = drawData.BaseColor.a;
                return output;
            }
            """));

        public ModernV2PluginMaterialDrawData ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole) => Draw;
    }

    [Theory]
    [InlineData("endfield")]
    [InlineData("star-rail")]
    [InlineData("wuthering-waves")]
    [InlineData("custom-ink-cel")]
    public void V2StylePlugins_SubTextureToonAlphaAndTranslucentCutoff_ClipConsistently(string styleId)
    {
        const int W = 48, H = 48;
        const float diffuseAlpha = .5f, lowCutoff = .20f, highCutoff = .35f;
        var style = (IModernV2RenderingStyleDefinition)(styleId == "custom-ink-cel" ? TestStylePlugins.CustomInkCel : TestStylePlugins.GetStyle(styleId));
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);
        var halfAlpha = SolidTex("half-alpha", 255, 255, 255, 128);
        var quarterAlpha = SolidTex("quarter-alpha", 255, 255, 255, 64);
        var verts = new SceneVertex[]
        {
            new(new(-1.5f, -1.5f, 0f), Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.5f, -1.5f, 0f), Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.5f,  1.5f, 0f), Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.5f,  1.5f, 0f), Vector3.UnitZ, new(0f, 0f)),
        };
        var addUvs = new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(0.5f, 0.5f, 0f, 0f), default, default, default), 4).ToArray());

        const int noSphere = -1;
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.05f, 0.95f, 0.05f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None,
                Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: true, SceneCsmResolution: 256, EnableContactShadow: false),
                Features: new(EnableSmoothNormalOutline: true, EnableEyeOverHairStencil: false)),
        };
        var profile = new OriginalStyleProfile(new(.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        using var renderer = new D3D12FrameRenderer();
        void SetProvider(SceneMaterial subject, SceneCamera camera, int slot, int sphereTex, OriginalSphereMode mode)
        {
            var draw = new StyleDrawContext(Guid.Empty, slot, subject.Name, StyleMaterialRole.Body, [],
                subject.Diffuse, Vector3.Zero, 8f, Vector3.Zero, 0, sphereTex, (int)mode, -1, -1,
                subject.Diffuse.W < .999f, -Vector3.UnitZ, Vector3.One, camera.Eye, null, null, null);
            renderer.ModernV2PluginStyles = D3D12V2StylePluginAdapter.CreateProvider(style, slot + 1,
                new Dictionary<int, StyleDrawContext> { [slot] = draw });
            Assert.NotNull(renderer.ModernV2PluginStyles);
        }

        RenderedFrame Surface(float alphaCutoff, bool subTexture = false, float toonWeight = 1f,
            bool outlineOnly = false, bool cutoutOutlineControl = false)
        {
            int sphereTex = subTexture ? 1 : noSphere;
            var mode = subTexture ? OriginalSphereMode.SubTexture : OriginalSphereMode.None;
            var mat = new SceneMaterial("PluginClip", 0, outlineOnly ? 12 : 6,
                new(0.95f, 0.12f, 0.12f, cutoutOutlineControl ? 1f : diffuseAlpha),
                Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0, AlphaCutoff: alphaCutoff);
            uint[] indices = outlineOnly ? [0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3] : [0, 2, 1, 0, 3, 2];
            var geometry = verts.Select(v => v with { Normal = subTexture ? Vector3.UnitX : -Vector3.UnitZ }).ToArray();
            var snap = new SceneSnapshot(geometry, indices, [mat], [cutoutOutlineControl ? quarterAlpha : halfAlpha, white],
                Matrix4x4.Identity, cam, -Vector3.UnitZ, additionalUvs: addUvs);
            var binding = new OriginalStyleMaterialBinding(new(0.95f, 0.12f, 0.12f), SphereTexture: sphereTex, SphereMode: mode, DoubleSided: true)
            {
                TextureFactors = OriginalMaterialTextureFactors.Identity with { Toon = new(new(1f, 1f, 1f, toonWeight), Vector4.Zero) },
            };
            OriginalOutlineData? outline = null;
            OriginalOutlineOptions? outlineOpts = null;
            if (outlineOnly)
            {
                snap = snap.WithSmoothNormals(new SceneSmoothNormals(geometry.Select(v => Vector3.Normalize(
                    new Vector3(v.Position.X, v.Position.Y, 0f))).ToArray()));
                outline = new(geometry.Select(v => new OriginalOutlineVertex(v.Position, v.Normal,
                    OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray(), [new(4f, new(0f, 0f, 0f, 1f), DrawEnabled: true)]);
                outlineOpts = new(new(0, 0, 0, 1), Matrix4x4.Identity, cam.Eye, 45f, 1f, Eligible: true);
            }
            var frame = new OriginalFrameScene(new(snap, [binding], profile), outline, outlineOpts, opts,
                [new(false, false, false, SurfaceEnabled: !outlineOnly) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f }]);
            SetProvider(mat, cam, 0, sphereTex, mode);
            var img = renderer.Render(frame, W, H);
            Assert.Empty(renderer.LastDebugMessages);
            return img;
        }

        var visible = Surface(lowCutoff);
        var bg = SamplePixel(visible, 0, 0);
        Assert.NotEqual(bg, SamplePixel(visible, W / 2, H / 2));
        // The cutoff straddles .5 * 128/255. Omitting diffuseAlpha would make the high-cutoff case visible.
        Assert.Equal(bg, SamplePixel(Surface(highCutoff), W / 2, H / 2));
        var subVisible = SamplePixel(Surface(lowCutoff, subTexture: true), W / 2, H / 2);
        Assert.NotEqual(bg, subVisible);
        Assert.Equal(bg, SamplePixel(Surface(lowCutoff, subTexture: true, toonWeight: 0f), W / 2, H / 2));

        // Genuine translucent materials must not enter the opaque outline pass.
        // The control has the same effective coverage, authored entirely in texture alpha.
        var outlined = Surface(lowCutoff, outlineOnly: true, cutoutOutlineControl: true);
        var clippedOutline = Surface(highCutoff, outlineOnly: true, cutoutOutlineControl: true);
        var translucentOutline = Surface(lowCutoff, outlineOnly: true);
        Assert.Contains(Enumerable.Range(0, W * H), i => SamplePixel(outlined, i % W, i / W).G + 8 < bg.G);
        Assert.Equal(clippedOutline.Rgba, translucentOutline.Rgba);
        Assert.All(Enumerable.Range(0, W * H), i => Assert.Equal(bg, SamplePixel(clippedOutline, i % W, i / W)));

        var shadow = D3D12OriginalFrameTests.Shadow(receive: true);
        var receiver = shadow.Surface.Snapshot;
        RenderedFrame Shadow(float cutoff, bool cast)
        {
            var mats = receiver.Materials.ToArray();
            mats[1] = mats[1] with { Diffuse = new(1f, 1f, 1f, diffuseAlpha), DiffuseTexture = 0, AlphaCutoff = cutoff };
            var snap = new SceneSnapshot(receiver.Vertices, receiver.Indices, mats, [halfAlpha],
                receiver.World, receiver.Camera, receiver.LightDirection);
            var flags = shadow.Materials.ToArray();
            flags[0] = flags[0] with { SemanticRole = MaterialSemanticRole.Cloth };
            flags[1] = flags[1] with { CastSelfShadow = cast, SemanticRole = MaterialSemanticRole.Cloth };
            SetProvider(mats[1], receiver.Camera, 1, noSphere, OriginalSphereMode.None);
            var img = renderer.Render(new(new(snap, shadow.Surface.Materials, shadow.Surface.Profile),
                options: opts with
                {
                    SelfShadow = shadow.Options!.SelfShadow,
                    ModernV2 = opts.ModernV2! with
                    {
                        Shadow = new(EnablePerCharacterShadow: true, EnableSceneCsm: false, EnableContactShadow: false),
                    },
                }, materials: flags), W, H);
            Assert.Empty(renderer.LastDebugMessages);
            return img;
        }
        var lit = Shadow(lowCutoff, cast: false);
        var shaded = Shadow(lowCutoff, cast: true);
        Assert.True(SamplePixel(shaded, W / 2, H / 2).R + 8 < SamplePixel(lit, W / 2, H / 2).R,
            $"A true translucent cutout caster must shade the receiver when coverage passes ({styleId}).");
        Assert.Equal(lit.Rgba, Shadow(highCutoff, cast: true).Rgba);
        // D3D12EyeMaterialTests exercises real stage CSM occlusion for these same styles.
    }

    [Fact]
    public void TranslucentExactAndReorderedMeshesPreserveOriginalMikkPrimitiveId()
    {
        const int W = 96, H = 96;
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var white = SolidTex("white", 255, 255, 255, 255);

        // Mat 0 has 2 separated translucent triangles with distinct Mikk tangent directions:
        // Tri 0 (left x in [-1.6, -0.2]): UV increases +X / -Y -> tangent along +X (R high, G low).
        // Tri 1 (right x in [0.2, 1.6]): UV rotated 90 deg -> tangent along +Y (G high, R low).
        var verts = new SceneVertex[]
        {
            new(new(-1.6f, -1.0f, -0.25f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-0.2f, -1.0f, -0.25f), -Vector3.UnitZ, new(1f, 1f)),
            new(new(-1.6f,  1.0f, -0.25f), -Vector3.UnitZ, new(0f, 0f)),

            new(new( 0.2f, -1.0f,  0.25f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 1.6f, -1.0f,  0.25f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 0.2f,  1.0f,  0.25f), -Vector3.UnitZ, new(1f, 0f)),

            // Mat 1: wide intersecting translucent plane tilted in Z across center.
            new(new(-1.2f, -1.2f,  0.40f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.2f, -1.2f, -0.40f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.2f,  1.2f, -0.40f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.2f,  1.2f,  0.40f), -Vector3.UnitZ, new(0f, 0f)),
        };
        uint[] baseIndices = [3, 5, 4, 0, 2, 1];  // Far triangle first: original IB is already sorted.
        uint[] crossedIndices = [0, 2, 1, 3, 5, 4, 6, 8, 7, 6, 9, 8];

        var style = new MikkTangentPrimV2Style();
        var drawCtx = new StyleDrawContext(Guid.Empty, 0, "MikkMat", StyleMaterialRole.Body, [],
            new(1f, 1f, 1f, 0.6f), Vector3.Zero, 8f, Vector3.Zero, 0, -1, 0, -1, -1, true,
            -Vector3.UnitZ, Vector3.One, cam.Eye, null, null, null);
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.None),
        };

        var unsplitSnap = new SceneSnapshot(verts.Take(6).ToArray(), baseIndices,
            [new SceneMaterial("MikkMat", 0, 6, new(1f, 1f, 1f, 0.6f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0)],
            [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var unsplitFrame = new OriginalFrameScene(new(unsplitSnap, [new(Vector3.One, DoubleSided: true)]), null, null, opts,
            [new(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent }]);

        var splitSnap = new SceneSnapshot(verts, crossedIndices,
            [
                new SceneMaterial("MikkMat", 0, 6, new(1f, 1f, 1f, 0.6f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
                new SceneMaterial("Crossing", 6, 6, new(0.2f, 0.2f, 0.2f, 0.2f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            ],
            [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var splitFrame = new OriginalFrameScene(new(splitSnap, [new(Vector3.One, DoubleSided: true), new(new(0.2f), DoubleSided: true)]),
            null, null, opts,
            [new(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent }, new(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent }]);
        var reorderedSnap = new SceneSnapshot(verts.Take(6).ToArray(), crossedIndices[..6],
            [unsplitSnap.Materials[0]], [white], Matrix4x4.Identity, cam, -Vector3.UnitZ);
        var reorderedFrame = new OriginalFrameScene(new(reorderedSnap, [new(Vector3.One, DoubleSided: true)]), null, null, opts,
            [new(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent }]);

        var provider = D3D12V2StylePluginAdapter.CreateProvider(style, 2, new Dictionary<int, StyleDrawContext> { [0] = drawCtx });
        using (var runtime = new D3D12GpuRuntime())
        using (var cache = new D3D12GpuCache(runtime))
        using (var bindless = new ModernV2Bindless(runtime))
        using (var textures = new ModernV2TextureManager(runtime))
        {
            var context = runtime.Begin();
            try
            {
                bindless.BeginFrame();
                var analyzer = new ModernV2SceneAnalyzer(cache, textures);
                ModernV2PreparedScene Prepare(OriginalFrameScene candidate) => analyzer.Prepare(
                    context, candidate, opts.ModernV2!, bindless, W, H, null, null, provider, transparentSamples: 1);
                var reference = Prepare(unsplitFrame);
                Assert.Null(reference.TransparencyPlan);
                Assert.False(reference.TranslucentNeedsCustomIndexBuffer);
                var reordered = Prepare(reorderedFrame);
                Assert.Null(reordered.TransparencyPlan);
                Assert.True(reordered.TranslucentNeedsCustomIndexBuffer);
                Assert.Equal(new uint[] { 1, 0 }, reordered.TranslucentSortedPrimitiveIds);
                var crossing = Prepare(splitFrame);
                Assert.NotEmpty(Assert.IsType<ModernV2TransparencyPlan>(crossing.TransparencyPlan).Tiles);
                Assert.False(crossing.TranslucentNeedsCustomIndexBuffer);
            }
            finally { runtime.Abort(); }
        }

        using var renderer = new D3D12FrameRenderer { ModernV2PluginStyles = provider };
        var refImg = renderer.Render(unsplitFrame, W, H);
        Assert.Empty(renderer.LastDebugMessages);
        var reorderedImg = renderer.Render(reorderedFrame, W, H);
        Assert.Empty(renderer.LastDebugMessages);
        Assert.Equal(refImg.Rgba, reorderedImg.Rgba);
        var splitImg = renderer.Render(splitFrame, W, H);
        Assert.Empty(renderer.LastDebugMessages);

        // Sample outer portions of Tri 0 (x=-1.3 -> px ~17, y=-0.3 -> py ~55) and Tri 1 (x=0.55 -> px ~61, y=-0.5 -> py ~60)
        // or the bottom corner of Tri 0 & top-right edge where Crossing doesn't overlap: actually sample inside x=-1.4 (beyond Mat1 x=-1.2) and near x=1.35 (beyond Mat1 x=1.2)
        int leftX = W / 2 - (int)MathF.Round((1.35f / (4f * 0.5f)) * (W * 0.5f)); // x = -1.35 (Tri 0 only)
        int rightX = W / 2 + (int)MathF.Round((1.30f / (4f * 0.5f)) * (W * 0.5f)); // x = +1.30 (Tri 1 near bottom vertex x=1.6,y=-1.0)
        int triY = H / 2 + (int)MathF.Round((0.75f / 2f) * (H * 0.5f)); // y = -0.75
        var refLeft = SamplePixel(refImg, leftX, triY);
        var splitLeft = SamplePixel(splitImg, leftX, triY);
        var refRight = SamplePixel(refImg, rightX, triY);
        var splitRight = SamplePixel(splitImg, rightX, triY);

        Assert.True(refLeft.R > refLeft.G + 80, $"Expected unsplit Tri 0 +X tangent red, got RGBA=({refLeft.R},{refLeft.G},{refLeft.B}).");
        Assert.True(refRight.G > refRight.R + 80, $"Expected unsplit Tri 1 +Y tangent green, got RGBA=({refRight.R},{refRight.G},{refRight.B}).");
        Assert.InRange(Math.Abs(splitLeft.R - refLeft.R), 0, 2);
        Assert.InRange(Math.Abs(splitLeft.G - refLeft.G), 0, 2);
        Assert.InRange(Math.Abs(splitRight.R - refRight.R), 0, 2);
        Assert.InRange(Math.Abs(splitRight.G - refRight.G), 0, 2);
    }

    private sealed class MikkTangentPrimV2Style : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "mikk-primid-probe-v2";
        public override LocalizedText DisplayName { get; } = new("Mikk PrimId Probe V2");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context) => null;
        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                ModuleId: "surface",
                HlslSource: """
                    #include "ModernV2/SurfaceContract.hlsli"
                    MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                    {
                        MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                        float4 mikk = MdaV2EvaluateMikkTangent(input, drawData, 0u);
                        o.ColorLinear = saturate(abs(mikk.xyz));
                        o.Alpha = 0.6;
                        return o;
                    }
                    """,
                EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval),
        ];
        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole) => new(
            ShaderModuleId: "surface",
            SurfaceContract: new StyleV2MaterialSurfaceContract(SemanticRole: semanticRole),
            BufferBindings: [new StyleBufferBinding(0, StyleBufferKind.MikkTangentCorners, "uv0")]);
    }
}
