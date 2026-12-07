using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class ModernPhase0FixesTests
{
    [Fact]
    public void OriginalSkyEnvironment_ChecksMdaSkyFlagsZ_SoCharacterDiffuseAmbientWorks()
    {
        string hlsl = D3D12EmbeddedShaders.ReadRaw("OriginalSkyEnvironment.hlsl");
        int fnIndex = hlsl.IndexOf("MdaApplySceneSkyDiffuse", StringComparison.Ordinal);
        Assert.True(fnIndex >= 0, "Expected MdaApplySceneSkyDiffuse in OriginalSkyEnvironment.hlsl");
        string fnBody = hlsl[fnIndex..];
        Assert.Contains("MdaSkyFlags.z <= 0.5", fnBody, StringComparison.Ordinal);
        Assert.DoesNotContain("MdaSkyFlags.y", fnBody, StringComparison.Ordinal);

        byte[] compiled = OriginalFrameShaders.CompileWithSkyEnvironment(
            "PSSurface",
            native: false,
            gi: false,
            textureMorph: false,
            subTexture: false,
            characterToon: false,
            characterDirectPalette: false,
            pcfSoftShadow: false,
            clustered: false);
        Assert.NotEmpty(compiled);
    }

    [Fact]
    public void PrimaryShadowHandedness_DetectsLhVsRhAndCutoutDepthShadersCompile()
    {
        var quad = CreateSingleQuadScene(doubleSided: false, diffuseAlpha: 1f, texture: null);
        var lhFit = ModernDirectionalShadowProjection.Fit(quad.Surface.Snapshot);
        var lhFrame = WithShadow(quad, lhFit);
        Assert.False(D3D12OriginalStyleRenderer.PrimaryShadowFrontCounterClockwise(lhFrame));

        var origTransform = OriginalShadowTransform.Create(
            Matrix4x4.Identity,
            new Vector3(0f, 0f, -5f),
            new Vector3(0.2f, -0.5f, 1f),
            0.05f,
            mode: 1);
        var origFrame = WithShadow(quad, origTransform.LightViewProjection);
        Assert.False(D3D12OriginalStyleRenderer.PrimaryShadowFrontCounterClockwise(origFrame));

        var rhMatrix = Matrix4x4.CreateLookAt(new Vector3(0f, 0f, 5f), Vector3.Zero, Vector3.UnitY)
            * Matrix4x4.CreateOrthographic(4f, 4f, 0.1f, 20f);
        var rhFrame = WithShadow(quad, rhMatrix);
        Assert.True(D3D12OriginalStyleRenderer.PrimaryShadowFrontCounterClockwise(rhFrame));

        // Mirrored world must still resolve the projection handedness cleanly (without flipping LH -> RH).
        var mirroredSnapshot = quad.Surface.Snapshot.WithWorld(Matrix4x4.CreateScale(-1f, 1f, 1f));
        var mirroredSurface = new OriginalStyleScene(mirroredSnapshot, quad.Surface.Materials, quad.Surface.Profile);
        var mirroredBase = new OriginalFrameScene(mirroredSurface, options: quad.Options, materials: quad.Materials);
        var mirroredLh = WithShadow(mirroredBase, ModernDirectionalShadowProjection.Fit(mirroredSnapshot));
        Assert.False(D3D12OriginalStyleRenderer.PrimaryShadowFrontCounterClockwise(mirroredLh));

        var (vs, ps) = D3D12OriginalStyleRenderer.CompilePrimaryShadowCutoutShaders();
        Assert.NotEmpty(vs);
        Assert.NotEmpty(ps);
    }

    [Fact]
    public void TranslucentClassificationAndModernDefaultOrdering_PreserveOriginalMmdAndBinaryCutout()
    {
        var binaryCutoutTex = new SceneTexture("cutout", 2, 1, [255, 255, 255, 255, 255, 255, 255, 0]);
        var partialAlphaTex = new SceneTexture("partial", 2, 1, [255, 255, 255, 255, 255, 255, 255, 128]);
        var opaqueTex = new SceneTexture("opaque", 1, 1, [255, 255, 255, 255]);

        var cutoutFrame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: binaryCutoutTex, alphaCutoff: 0.5f);
        Assert.False(D3D12OriginalStyleRenderer.IsTranslucentMaterial(cutoutFrame, 0));

        var zeroCutoffFrame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: binaryCutoutTex, alphaCutoff: 0f);
        Assert.True(D3D12OriginalStyleRenderer.IsTranslucentMaterial(zeroCutoffFrame, 0));

        var partialFrame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: partialAlphaTex, alphaCutoff: 1f / 255f);
        Assert.True(D3D12OriginalStyleRenderer.IsTranslucentMaterial(partialFrame, 0));

        var materialAlphaFrame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 0.5f, texture: opaqueTex);
        Assert.True(D3D12OriginalStyleRenderer.IsTranslucentMaterial(materialAlphaFrame, 0));

        var opaqueFrame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: opaqueTex);
        Assert.False(D3D12OriginalStyleRenderer.IsTranslucentMaterial(opaqueFrame, 0));

        // Two-material scene: index 0 is translucent, index 1 is opaque.
        var mixed = CreateTwoQuadScene(firstAlpha: 0.5f, secondAlpha: 1f, surfaceOrder: SurfaceDrawOrder.Original);

        // Strict original "mmd" keeps source order and depth write.
        var strictOrder = D3D12OriginalStyleRenderer.ResolveSurfaceDrawOrder(mixed, surfaceStyles: null, out bool strictDisableDepth);
        Assert.Equal([0, 1], strictOrder);
        Assert.False(strictDisableDepth);

        // Explicit OpaqueFirst reorders opaque before translucent and enables DepthWriteMask.Zero for translucent materials.
        var opaqueFirstFrame = new OriginalFrameScene(
            mixed.Surface,
            options: mixed.Options! with { SurfaceOrder = SurfaceDrawOrder.OpaqueFirst },
            materials: mixed.Materials);
        var explicitOrder = D3D12OriginalStyleRenderer.ResolveSurfaceDrawOrder(opaqueFirstFrame, surfaceStyles: null, out bool explicitDisableDepth);
        Assert.Equal([1, 0], explicitOrder);
        Assert.True(explicitDisableDepth);

        // Modern style defaults to OpaqueFirst even when SurfaceOrder was left at Original.
        var modernStyles = new D3D12SurfaceStyleMap(["star-rail", "star-rail"], null, TestStylePlugins.AllPresetCatalog);
        var modernOrder = D3D12OriginalStyleRenderer.ResolveSurfaceDrawOrder(mixed, modernStyles, out bool modernDisableDepth);
        Assert.Equal([1, 0], modernOrder);
        Assert.True(modernDisableDepth);
    }

    [Fact]
    public void CharacterOutlineShaders_DoNotCallFullSurfaceShadingAndCompileCleanly()
    {
        string modernHlsl = D3D12EmbeddedShaders.ReadRaw("ModernCharacterOutline.hlsl");
        Assert.DoesNotContain("PSSurface(", modernHlsl, StringComparison.Ordinal);
        Assert.DoesNotContain("VSSurface(", modernHlsl, StringComparison.Ordinal);

        string styleOutlinePs = D3D12EmbeddedShaders.ReadRaw("StyleCharacterOutlinePs.hlsl");
        Assert.DoesNotContain("MdaPSSurface(", styleOutlinePs, StringComparison.Ordinal);

        foreach (bool subTexture in new[] { false, true })
        {
            var (vs, ps) = OriginalFrameShaders.CompileCharacterOutline(subTexture);
            Assert.NotEmpty(vs);
            Assert.NotEmpty(ps);
        }

        const string hookHlsl = """
            float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor) {
                return float4(saturate(outlineColor.rgb * 0.9), outlineColor.a);
            }
            """;
        var module = new D3D12PluginShaderModule("phase0-outline-test", hookHlsl, D3D12StyleShaderHookMask.OutlineColor);
        foreach (bool subTexture in new[] { false, true })
        {
            string psSource = D3D12StyleShaderAssembler.AssembleCharacterOutlineSource(
                module, module.EffectiveHooks, D3D12StyleGeometryRequirements.None, subTexture, skyEnvironment: false, vertexTarget: false);
            int entryIdx = psSource.IndexOf("PSCharacterOutline(", StringComparison.Ordinal);
            Assert.True(entryIdx >= 0);
            Assert.DoesNotContain("MdaPSSurface(", psSource[entryIdx..], StringComparison.Ordinal);

            var (vs, ps) = D3D12StyleShaderAssembler.CompileCharacterOutline(
                "phase0-style", module, module.EffectiveHooks, D3D12StyleGeometryRequirements.None, subTexture);
            Assert.NotEmpty(vs);
            Assert.NotEmpty(ps);
        }
    }

    [Fact]
    public void ValidateOutputModes_RejectsSimultaneousFsr1RcasAndStandaloneSharpening()
    {
        var frame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: null);
        var activeSharpening = new D3D12SharpeningOptions(Enabled: true, Sharpness: 0.2f);
        var offSharpening = new D3D12SharpeningOptions(Enabled: false, Sharpness: 0.2f);

        // Simultaneous FSR1 EnableRcas + standalone Sharpening must be rejected.
        Assert.Throws<NotSupportedException>(() => D3D12FrameRenderer.ValidateOutputModes(
            frame,
            capture: true,
            D3D12SpatialUpscalingMode.Fsr1,
            D3D12TemporalUpscalingMode.Off,
            spatialEnableRcas: true,
            sharpening: activeSharpening));

        // FSR1 with EnableRcas = false + standalone Sharpening is allowed.
        D3D12FrameRenderer.ValidateOutputModes(
            frame,
            capture: true,
            D3D12SpatialUpscalingMode.Fsr1,
            D3D12TemporalUpscalingMode.Off,
            spatialEnableRcas: false,
            sharpening: activeSharpening);

        // FSR1 with EnableRcas = true + disabled/null Sharpening is allowed.
        D3D12FrameRenderer.ValidateOutputModes(
            frame,
            capture: true,
            D3D12SpatialUpscalingMode.Fsr1,
            D3D12TemporalUpscalingMode.Off,
            spatialEnableRcas: true,
            sharpening: offSharpening);

        // Spatial Off (even with default EnableRcas = true) + standalone Sharpening is allowed.
        D3D12FrameRenderer.ValidateOutputModes(
            frame,
            capture: true,
            D3D12SpatialUpscalingMode.Off,
            D3D12TemporalUpscalingMode.Off,
            spatialEnableRcas: true,
            sharpening: activeSharpening);
    }

    [Fact]
    public void PostProcessPluginAdapter_ResolveRenderDimensions_ReturnsSdkInputSizeForXeSsAndDlss()
    {
        var frame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: null);
        var xess = new D3D12TemporalUpscalingOptions { Mode = D3D12TemporalUpscalingMode.XeSs, XeSsQuality = D3D12XeSsQuality.Quality };
        var dlss = new D3D12TemporalUpscalingOptions { Mode = D3D12TemporalUpscalingMode.Dlss, DlssQuality = D3D12DlssQuality.Performance };

        var xessDims = D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
            frame, 1920, 1080, D3D12SpatialUpscalingOptions.Off, xess,
            sdkInputDimensionsResolver: (_, _, opt) => opt.Mode == D3D12TemporalUpscalingMode.XeSs ? (1280, 720) : null);
        Assert.Equal((1280, 720), xessDims);

        var dlssDims = D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
            frame, 1920, 1080, D3D12SpatialUpscalingOptions.Off, dlss,
            sdkInputDimensionsResolver: (_, _, opt) => opt.Mode == D3D12TemporalUpscalingMode.Dlss ? (960, 540) : null);
        Assert.Equal((960, 540), dlssDims);

        // Out-of-bounds or unavailable SDK probe safely falls back to display dimensions.
        Assert.Equal((1920, 1080), D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
            frame, 1920, 1080, D3D12SpatialUpscalingOptions.Off, xess,
            sdkInputDimensionsResolver: (_, _, _) => null));
        Assert.Equal((1920, 1080), D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
            frame, 1920, 1080, D3D12SpatialUpscalingOptions.Off, dlss,
            sdkInputDimensionsResolver: (_, _, _) => (0, 540)));
        Assert.Equal((1920, 1080), D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
            frame, 1920, 1080, D3D12SpatialUpscalingOptions.Off, dlss,
            sdkInputDimensionsResolver: (_, _, _) => (2560, 1440)));

        // FSR uses its own deterministic GetDimensions without invoking the XeSS/DLSS SDK resolver.
        bool resolverInvoked = false;
        var fsr = new D3D12TemporalUpscalingOptions { Mode = D3D12TemporalUpscalingMode.Fsr, QualityPreset = D3D12FsrQualityPreset.Performance };
        var fsrDims = D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
            frame, 1920, 1080, D3D12SpatialUpscalingOptions.Off, fsr,
            sdkInputDimensionsResolver: (_, _, _) => { resolverInvoked = true; return (100, 100); });
        Assert.False(resolverInvoked);
        Assert.Equal((960, 540), fsrDims);
    }

    [Fact, Trait("Category", "Gpu")]
    public void SkyDiffuseAmbient_AppliesToHostCharacterOnlyWhenAllowCharacterDiffuseAmbientEnabled()
    {
        using var session = new D3D12FrameSession();
        var gray = new SceneTexture("gray", 1, 1, [120, 120, 120, 255]);
        var frame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: gray, lightAmbient: new Vector3(0.1f));

        byte[] greenEq = [0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255];
        var skyBlocked = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "phase0-green",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("phase0-green-eq", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, greenEq),
            Intensity: 3f,
            AllowCharacterDiffuseAmbient: false,
            RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);
        var skyAllowed = skyBlocked with { AllowCharacterDiffuseAmbient = true };

        var baseline = session.Capture(frame, 48, 48);
        var blocked = session.Capture(frame, 48, 48, skyEnvironment: skyBlocked);
        var allowed = session.Capture(frame, 48, 48, skyEnvironment: skyAllowed);

        int center = (24 * 48 + 24) * 4;
        Assert.Equal(baseline.Rgba[center + 0], blocked.Rgba[center + 0]);
        Assert.Equal(baseline.Rgba[center + 1], blocked.Rgba[center + 1]);
        Assert.Equal(baseline.Rgba[center + 2], blocked.Rgba[center + 2]);
        // baseColor = 0.1 * (120/255) -> 12/255; with green sky Intensity=3, MdaApplySceneSkyDiffuse adds +3*baseColor -> ~48/255.
        Assert.True(allowed.Rgba[center + 1] > blocked.Rgba[center + 1] + 30,
            $"Expected AllowCharacterDiffuseAmbient=true to apply sky diffuse via MdaApplySceneSkyDiffuse: blockedG={blocked.Rgba[center + 1]}, allowedG={allowed.Rgba[center + 1]}");
        Assert.InRange(allowed.Rgba[center + 1], 44, 52);
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact, Trait("Category", "Gpu")]
    public void PrimaryShadow_SingleSidedLhCasterCastsShadowAndCutoutClipsTransparentHalf()
    {
        using var session = new D3D12FrameSession();
        // Material 0: receiver at z = 0; Material 1: single-sided PMX front-facing caster at z = -1 facing light at -Z.
        SceneVertex[] vertices =
        [
            new(new(-2f, -2f, 0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(2f, -2f, 0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new(2f, 2f, 0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-2f, 2f, 0f), -Vector3.UnitZ, new(0f, 0f)),

            new(new(-1.2f, -1.2f, -1f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(1.2f, -1.2f, -1f), -Vector3.UnitZ, new(1f, 1f)),
            new(new(1.2f, 1.2f, -1f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.2f, 1.2f, -1f), -Vector3.UnitZ, new(0f, 0f)),
        ];
        // PMX front-facing winding ([0,2,1], [0,3,2]) whose cross product points in -Z (toward camera and light).
        uint[] indices = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        var cutoutTex = new SceneTexture("half-cutout", 2, 1, [255, 255, 255, 255, 255, 255, 255, 0]);
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [
                new("receiver", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1f),
                new("single-sided-caster", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0, AlphaCutoff: 0.5f),
            ],
            [cutoutTex],
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 4.5f, 0.1f, 20f, LeftHanded: true),
            lightDirection: -Vector3.UnitZ);

        var lhShadowVp = ModernDirectionalShadowProjection.Fit(snapshot);
        var shadow = new OriginalSelfShadowOptions(
            lhShadowVp, 128, 128, Generate: true, PartialFar: false,
            OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual);
        var surface = new OriginalStyleScene(
            snapshot,
            [new(new Vector3(0.2f), DoubleSided: false), new(new Vector3(0.2f), DoubleSided: false)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));

        // SurfaceEnabled=false on caster so we directly read shadow received on the receiver behind it.
        var modernFrame = new OriginalFrameScene(
            surface,
            options: new(OriginalAlphaBlendMode.Normal, true, false, SelfShadow: shadow, SurfaceOrder: SurfaceDrawOrder.OpaqueFirst),
            materials:
            [
                new OriginalFrameMaterialFlags(CastSelfShadow: false, ReceiveSelfShadow: true, CastGroundShadow: false),
                new OriginalFrameMaterialFlags(CastSelfShadow: true, ReceiveSelfShadow: false, CastGroundShadow: false, SurfaceEnabled: false, ShadowDoubleSided: false),
            ]);

        var img = session.Capture(modernFrame, 96, 96);
        // Under LH camera: x < 0 (UV.x < 0.5, opaque alpha=255) is screen-left; x > 0 (UV.x > 0.5, cutout alpha=0) is screen-right.
        int opaqueHalfPixel = (48 * 96 + 34) * 4;
        int cutoutHalfPixel = (48 * 96 + 62) * 4;
        Assert.True(img.Rgba[opaqueHalfPixel] < 90,
            $"Expected single-sided LH front-facing opaque half to cast shadow, got R={img.Rgba[opaqueHalfPixel]}");
        Assert.True(img.Rgba[cutoutHalfPixel] > 200,
            $"Expected cutout transparent half to be clipped out of primary shadow, got R={img.Rgba[cutoutHalfPixel]}");
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact, Trait("Category", "Gpu")]
    public void TranslucentSurfaces_DisableDepthWriteInModernModeAndKeepSourceDepthWriteInOriginalMmd()
    {
        using var session = new D3D12FrameSession();
        // Red quad at z = -0.2 (front, drawn first) and Blue quad at z = +0.2 (behind red, drawn second), both alpha = 0.5.
        var originalFrame = CreateTwoQuadScene(firstAlpha: 0.5f, secondAlpha: 0.5f, surfaceOrder: SurfaceDrawOrder.Original, firstZ: -0.2f, secondZ: 0.2f);
        var modernFrame = new OriginalFrameScene(
            originalFrame.Surface,
            options: originalFrame.Options! with { SurfaceOrder = SurfaceDrawOrder.OpaqueFirst },
            materials: originalFrame.Materials);

        var originalImg = session.Capture(originalFrame, 64, 64);
        var modernImg = session.Capture(modernFrame, 64, 64);

        int center = (32 * 64 + 32) * 4;
        // Original MMD: red wrote depth at z=-0.2 so blue at z=+0.2 was Z-culled (blue channel stays near dark background ~16).
        Assert.True(originalImg.Rgba[center + 2] < 40,
            $"Expected strict original MMD to Z-cull rear translucent quad, got B={originalImg.Rgba[center + 2]}");
        // Modern mode: translucent red uses DepthWriteMask.Zero so blue behind it blends cleanly.
        Assert.True(modernImg.Rgba[center + 2] > 110,
            $"Expected modern DepthWriteMask.Zero translucent PSO to let rear translucent quad blend, got B={modernImg.Rgba[center + 2]}");
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact, Trait("Category", "Gpu")]
    public void NativeTaa_ResetsHistoryOnSurfaceStyleChange()
    {
        using var renderer = new D3D12FrameRenderer();
        var baseFrame = CreateSingleQuadScene(doubleSided: true, diffuseAlpha: 1f, texture: null);
        var taaFrame = new OriginalFrameScene(
            baseFrame.Surface,
            options: baseFrame.Options! with { Antialiasing = FrameAntialiasing.Taa },
            materials: baseFrame.Materials);
        var starRailStyle = new D3D12SurfaceStyleMap(["star-rail"], null, TestStylePlugins.AllPresetCatalog);

        _ = renderer.Render(taaFrame, 64, 48);
        Assert.True(renderer.LastNativeTaaReset);
        Assert.Equal(1, renderer.NativeTaaPhase);

        _ = renderer.Render(taaFrame, 64, 48);
        Assert.False(renderer.LastNativeTaaReset);
        Assert.Equal("None", renderer.LastNativeTaaResetReason);
        Assert.Equal(2, renderer.NativeTaaPhase);

        // Switching surface style must reset Native TAA history and phase.
        _ = renderer.Render(taaFrame, 64, 48, new D3D12FrameRenderOptions { SurfaceStyles = starRailStyle });
        Assert.True(renderer.LastNativeTaaReset);
        Assert.Equal("SurfaceStyleChanged", renderer.LastNativeTaaResetReason);
        Assert.Equal(1, renderer.NativeTaaPhase);

        // Subsequent frame with the same style continues accumulating without resetting.
        _ = renderer.Render(taaFrame, 64, 48, new D3D12FrameRenderOptions { SurfaceStyles = starRailStyle });
        Assert.False(renderer.LastNativeTaaReset);
        Assert.Equal("None", renderer.LastNativeTaaResetReason);
        Assert.Equal(2, renderer.NativeTaaPhase);

        // Switching back to default "mmd" also resets Native TAA history.
        _ = renderer.Render(taaFrame, 64, 48);
        Assert.True(renderer.LastNativeTaaReset);
        Assert.Equal("SurfaceStyleChanged", renderer.LastNativeTaaResetReason);
        Assert.Equal(1, renderer.NativeTaaPhase);
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Theory, Trait("Category", "Gpu")]
    [InlineData(false)]
    [InlineData(true)]
    public void TranslucentMaterialWithEnabledDarkOutline_IsNotBlackenedByBackfaceOutlineInModernMode(bool useCharacterOutlineStyle)
    {
        using var session = new D3D12FrameSession();
        // RH camera looking from z = -5 toward +Z: world -X is screen-right, world +X is screen-left.
        // Material 0 (opaque, world x in [0.4, 1.0]) writes depth and keeps its dark inverted-hull outline rim.
        // Material 1 (translucent via partial-alpha atlas, world x in [-1.0, -0.4]) uses DepthWriteMask.Zero
        // and has both front (z=0) and back (z=0.2) faces with a dark outline enabled; its front face must
        // stay bright white rather than being overwritten by its own backface outline.
        SceneVertex[] vertices =
        [
            // Material 0 front (0..3) and back (4..7) — opaque white
            new(new(0.4f, -0.35f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(1.0f, -0.35f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(1.0f,  0.35f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(0.4f,  0.35f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),

            new(new(0.4f, -0.35f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(1.0f, -0.35f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(1.0f,  0.35f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(0.4f,  0.35f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),

            // Material 1 front (8..11) and back (12..15) — white on partial-alpha atlas
            new(new(-1.0f, -0.45f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(-0.4f, -0.45f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(-0.4f,  0.45f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(-1.0f,  0.45f, 0f), -Vector3.UnitZ, new(0.25f, 0.5f)),

            new(new(-1.0f, -0.45f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(-0.4f, -0.45f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(-0.4f,  0.45f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
            new(new(-1.0f,  0.45f, 0.2f), Vector3.UnitZ, new(0.25f, 0.5f)),
        ];
        uint[] indices =
        [
            // Material 0: front (CCW in RH screen space) + back (CW in RH screen space -> rendered by outline CullMode.Front)
            0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7,
            // Material 1: front + back
            8, 10, 9, 8, 11, 10, 12, 13, 14, 12, 14, 15,
        ];
        var opaqueTex = new SceneTexture("opaque-white", 1, 1, [255, 255, 255, 255]);
        var partialAtlasTex = new SceneTexture("partial-atlas", 2, 1, [255, 255, 255, 255, 255, 255, 255, 128]);
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [
                new("opaque-part", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0),
                new("translucent-atlas-part", 12, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 1),
            ],
            [opaqueTex, partialAtlasTex],
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 3f, 0.1f, 20f),
            lightDirection: -Vector3.UnitZ);

        // Expand each quad slightly outward in XY for the inverted-hull outline.
        static Vector3 OutwardDir(Vector3 pos, float centerX) => Vector3.Normalize(new(pos.X - centerX, pos.Y, 0f));
        var outlineVerts = new OriginalOutlineVertex[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            float cx = i < 8 ? 0.7f : -0.7f;
            int matIndex = i < 8 ? 0 : 1;
            outlineVerts[i] = new(vertices[i].Position, OutwardDir(vertices[i].Position, cx), OriginalOutlineVertexMode.Expand, 1f, matIndex);
        }
        var outlineData = new OriginalOutlineData(
            outlineVerts,
            [
                new OriginalOutlineMaterial(1f, new Vector4(0f, 0f, 0f, 1f), DrawEnabled: true),
                new OriginalOutlineMaterial(1f, new Vector4(0f, 0f, 0f, 1f), DrawEnabled: true),
            ]);
        var outlineOptions = new OriginalOutlineOptions(
            ReferencePoint: new Vector4(0f, 0f, 0f, 1f),
            DistanceTransform: Matrix4x4.Identity,
            CameraPosition: new Vector3(0f, 0f, -5f),
            FovDegrees: 45f,
            ModelWidth: 25f,
            Eligible: true);

        CharacterOutlineStyle? charOutline = useCharacterOutlineStyle
            ? new CharacterOutlineStyle(Width: 1f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true)
            : null;
        var profile = new OriginalStyleProfile(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        var frame = new OriginalFrameScene(
            new(snapshot, [new(Vector3.One, DoubleSided: false), new(Vector3.One, DoubleSided: false)], profile),
            outline: outlineData,
            outlineOptions: outlineOptions,
            options: new(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new Vector4(0.2f, 0.5f, 0.8f, 1f),
                SurfaceOrder: SurfaceDrawOrder.OpaqueFirst),
            materials:
            [
                new OriginalFrameMaterialFlags(false, false, false) { CharacterOutlineStyle = charOutline },
                new OriginalFrameMaterialFlags(false, false, false) { CharacterOutlineStyle = charOutline },
            ]);

        const int size = 128;
        var img = session.Capture(frame, size, size);

        // Translucent part (world x = -0.7 -> NDC x = +0.7/1.5 = +0.467 -> screen x ~= 94, y = 64) must stay bright white.
        int transCenter = (64 * size + 94) * 4;
        Assert.True(img.Rgba[transCenter + 0] > 230 && img.Rgba[transCenter + 1] > 230 && img.Rgba[transCenter + 2] > 230,
            $"Expected translucent material front face to stay bright white (not blackened by backface outline), got RGB=({img.Rgba[transCenter]},{img.Rgba[transCenter + 1]},{img.Rgba[transCenter + 2]})");

        // Opaque part (world x = +0.7 -> NDC x = -0.467 -> screen x ~= 34, y = 64) must stay bright white inside
        // AND still render a dark outline outside its top edge (world y = +0.35..+0.55 -> screen y ~= 44..48).
        int opaqueCenter = (64 * size + 34) * 4;
        Assert.True(img.Rgba[opaqueCenter + 0] > 230 && img.Rgba[opaqueCenter + 1] > 230 && img.Rgba[opaqueCenter + 2] > 230,
            $"Expected opaque material front face to stay bright white, got RGB=({img.Rgba[opaqueCenter]},{img.Rgba[opaqueCenter + 1]},{img.Rgba[opaqueCenter + 2]})");

        bool foundOpaqueOutlineRim = false;
        for (int y = 30; y < 50; y++)
        {
            int idx = (y * size + 34) * 4;
            if (img.Rgba[idx + 0] < 20 && img.Rgba[idx + 1] < 20 && img.Rgba[idx + 2] < 20)
            {
                foundOpaqueOutlineRim = true;
                break;
            }
        }
        Assert.True(foundOpaqueOutlineRim, "Expected opaque depth-writing material to retain its dark inverted-hull outline rim.");
        Assert.Empty(session.LastDebugMessages);
    }

    private static OriginalFrameScene WithShadow(OriginalFrameScene frame, Matrix4x4 lightVp)
    {
        var shadow = new OriginalSelfShadowOptions(
            lightVp, 64, 64, Generate: true, PartialFar: false,
            OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual);
        return new(frame.Surface, options: frame.Options! with { SelfShadow = shadow }, materials: frame.Materials);
    }

    private static OriginalFrameScene CreateSingleQuadScene(
        bool doubleSided,
        float diffuseAlpha,
        SceneTexture? texture,
        float alphaCutoff = 1f / 255f,
        Vector3? lightAmbient = null)
    {
        SceneVertex[] vertices =
        [
            new(new(-1f, -1f, 0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(1f, -1f, 0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new(1f, 1f, 0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1f, 1f, 0f), -Vector3.UnitZ, new(0f, 0f)),
        ];
        uint[] indices = [0, 2, 1, 0, 3, 2];
        var textures = texture is null ? Array.Empty<SceneTexture>() : [texture];
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [new("quad", 0, 6, new Vector4(1f, 1f, 1f, diffuseAlpha), Vector3.Zero, Vector3.Zero, 1f, texture is null ? -1 : 0, AlphaCutoff: alphaCutoff)],
            textures,
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 3f, 0.1f, 20f),
            lightDirection: -Vector3.UnitZ);
        var profile = new OriginalStyleProfile(lightAmbient ?? Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        return new(
            new(snapshot, [new(Vector3.One, DoubleSided: doubleSided)], profile),
            options: new(OriginalAlphaBlendMode.Normal, true, false),
            materials: [new OriginalFrameMaterialFlags(true, true, false)]);
    }

    private static OriginalFrameScene CreateTwoQuadScene(
        float firstAlpha,
        float secondAlpha,
        SurfaceDrawOrder surfaceOrder,
        float firstZ = 0f,
        float secondZ = 0.5f)
    {
        SceneVertex[] vertices =
        [
            new(new(-1f, -1f, firstZ), -Vector3.UnitZ, new(0f, 1f)),
            new(new(1f, -1f, firstZ), -Vector3.UnitZ, new(1f, 1f)),
            new(new(1f, 1f, firstZ), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1f, 1f, firstZ), -Vector3.UnitZ, new(0f, 0f)),

            new(new(-1f, -1f, secondZ), -Vector3.UnitZ, new(0f, 1f)),
            new(new(1f, -1f, secondZ), -Vector3.UnitZ, new(1f, 1f)),
            new(new(1f, 1f, secondZ), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1f, 1f, secondZ), -Vector3.UnitZ, new(0f, 0f)),
        ];
        uint[] indices = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [
                new("first-red", 0, 6, new Vector4(1f, 0f, 0f, firstAlpha), Vector3.Zero, Vector3.Zero, 1f),
                new("second-blue", 6, 6, new Vector4(0f, 0f, 1f, secondAlpha), Vector3.Zero, Vector3.Zero, 1f),
            ],
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 3f, 0.1f, 20f),
            lightDirection: -Vector3.UnitZ);
        var profile = new OriginalStyleProfile(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        return new(
            new(snapshot, [new(Vector3.One, DoubleSided: true), new(Vector3.One, DoubleSided: true)], profile),
            options: new(OriginalAlphaBlendMode.Normal, true, false, SurfaceOrder: surfaceOrder),
            materials: [new OriginalFrameMaterialFlags(false, false, false), new OriginalFrameMaterialFlags(false, false, false)]);
    }
}
