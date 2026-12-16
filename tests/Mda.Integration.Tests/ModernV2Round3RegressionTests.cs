// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ModernV2Round3RegressionTests
{
    [Fact]
    public void VertexColorClassificationDoesNotReuseAnotherIndexStreamsAlpha()
    {
        var vertices = Enumerable.Repeat(
            new SceneVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero), 1819).ToArray();
        var rgba = Enumerable.Repeat(Vector4.One, vertices.Length).ToArray();
        rgba[6].W = 0.4f;
        var colors = new SceneVertexColors(rgba);
        var material = new SceneMaterial("Vertex alpha", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f)
        {
            UseVertexColor = true,
        };
        var camera = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f);

        OriginalFrameScene Frame(uint[] indices) => new(
            new(new SceneSnapshot(vertices, indices, [material], [], Matrix4x4.Identity, camera, -Vector3.UnitZ,
                vertexColors: colors), [new(Vector3.One)]));

        var opaque = Frame([0, 1, 2, 3, 4, 5]);
        var translucent = Frame([0, 6, 2, 1818, 4, 5]);
        Assert.False(OriginalStyleHelpers.ClassifyMaterialSurface(opaque, 0).IsTranslucent);
        Assert.True(OriginalStyleHelpers.ClassifyMaterialSurface(translucent, 0).IsTranslucent);
        Assert.False(OriginalStyleHelpers.ClassifyMaterialSurface(opaque, 0).IsTranslucent);
    }
}

[Collection(RayGiTimingEnvironmentCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class ModernV2Round3GpuRegressionTests
{
    private delegate SceneSnapshot? ReuseDeformation(SceneSnapshot previous, ReadOnlySpan<SceneVertex> vertices);

    [Fact]
    public void FrustumCullingDoesNotReuseBoundsForCollidingIndexStreamsWithSharedVertexRevision()
    {
        var vertices = Enumerable.Repeat(
            new SceneVertex(new(200, 0, 0), -Vector3.UnitZ, Vector2.Zero), 1305).ToArray();
        vertices[6] = vertices[6] with { Position = new(-1f, -1f, 0f) };
        vertices[1304] = vertices[1304] with { Position = new(1f, 1f, 0f) };
        var material = new SceneMaterial("Bounds", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f);
        var camera = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        SceneSnapshot Mesh(uint[] indices) => new(vertices, indices, [material], [], Matrix4x4.Identity, camera, -Vector3.UnitZ);
        var outside = Mesh([0, 1, 2, 3, 4, 5]);
        var reuse = typeof(SceneSnapshot).GetMethod("ReuseUnchangedDeformation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<ReuseDeformation>(Mesh([0, 6, 2, 1304, 4, 5]));
        var inside = Assert.IsType<SceneSnapshot>(reuse(outside, vertices));
        Assert.Same(outside.VertexRevision, inside.VertexRevision);
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            EnableFrustumCulling: true, BackgroundColor: Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2);
        OriginalFrameScene Frame(SceneSnapshot mesh) => new(new(mesh, [new(Vector3.One)]), options: options);
        using var session = new D3D12FrameSession();
        session.Capture(Frame(outside), 64, 48);
        Assert.Equal(0, session.Statistics!.SceneDrawCalls);
        session.Capture(Frame(inside), 64, 48);
        Assert.Equal(1, session.Statistics!.SceneDrawCalls);
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact]
    public void RayGiPrimaryShadowSrvCanBeReusedAsDepthAfterAFullRecordingSlotCycle()
    {
        using var session = new D3D12FrameSession();
        var source = D3D12SubTextureGiReceiverTests.Fixture(noDiffuse: false, additive: false, receive: true);
        var frame = new OriginalFrameScene(source.Surface,
            options: source.Options! with { SpatialSamples = 2, PipelineMode = RenderPipelineMode.ModernV2 },
            materials: source.Materials);
        var gi = D3D12GiTextureFactorTests.Options(LightingMode.SoftwareRayTracing, true) with { SamplesPerPixel = 1 };
        int slots = D3D12SsaaGiMemoryBudget.MaximumInFlightFrames;
        using var directory = new DiagnosticDirectory();
        var litSource = D3D12SubTextureGiReceiverTests.Fixture(noDiffuse: false, additive: false, receive: false);
        var lit = new OriginalFrameScene(litSource.Surface, options: frame.Options, materials: litSource.Materials);
        int center = 48 / 2 * 64 + 64 / 2;
        session.Capture(lit, 64, 48, rayGiOptions: gi);
        Assert.All(directory.ReadNormalIds(), ids => Assert.InRange(ids[center].W, 1f, 2f));
        Assert.Empty(session.LastDebugMessages);
        var shadow = frame.Options!.SelfShadow!;
        var perSlot = new Dictionary<int, nint[]>();

        for (int i = 0; i <= 2 * slots; i++)
        {
            session.Capture(frame, 64, 48, rayGiOptions: gi);
            Assert.Empty(session.LastDebugMessages);
            Assert.Equal(2, session.RayGiStatistics!.DispatchCount);
            Assert.All(directory.ReadNormalIds(), ids => Assert.Equal(0f, ids[center].W));
            var targets = session.Runtime.Transients.RecordedTextureStates()
                .Where(t => t.Format == Format.R32_Typeless && t.Width == (uint)shadow.Width && t.Height == shadow.Height)
                .ToArray();
            Assert.NotEmpty(targets);
            Assert.All(targets, t => Assert.Equal(ResourceStates.PixelShaderResource, t.EndState));
            var identities = targets.Select(t => t.Identity).ToArray();
            Assert.Equal(identities.Length, identities.Distinct().Count());
            if (perSlot.TryGetValue(session.Runtime.SlotIndex, out var previous))
                Assert.Equal(previous, identities);
            else
                perSlot.Add(session.Runtime.SlotIndex, identities);
        }
        Assert.Equal(slots, perSlot.Count);
    }

    [Fact]
    public void RayGiGBufferKeepsOpaqueReceiverWithTwoNearOneAlphaFactors()
    {
        using var session = new D3D12FrameSession();
        using var directory = new DiagnosticDirectory();
        var frame = Quad(0.9992f, vertexAlpha: 0.9992f);
        Assert.Equal(new(false, false), OriginalStyleHelpers.ClassifyMaterialSurface(frame, 0));
        var gi = D3D12GiTextureFactorTests.Options(LightingMode.SoftwareRayTracing, true) with { SamplesPerPixel = 1 };
        var image = session.Capture(frame, 64, 48, rayGiOptions: gi);
        int center = 48 / 2 * 64 + 64 / 2;
        Assert.InRange(image.Rgba[center * 4 + 3], 254, 255);
        Assert.InRange(Assert.Single(directory.ReadNormalIds())[center].W, 1f, 2f);
        Assert.Empty(session.LastDebugMessages);
    }

    [Theory]
    [InlineData(ModernV2GeometryInputs.VertexColor)]
    [InlineData(ModernV2GeometryInputs.SmoothNormal)]
    public void PluginGeometryCannotEnableGloballyDisabledOutlineExtrusion(ModernV2GeometryInputs geometry)
    {
        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var bindless = new ModernV2Bindless(runtime);
        using var textures = new ModernV2TextureManager(runtime);
        var analyzer = new ModernV2SceneAnalyzer(cache, textures);
        var context = runtime.Begin();
        try
        {
            bindless.BeginFrame();
            var frame = Quad(1f, vertexAlpha: 1f);
            var options = new ModernV2Options(Features: new ModernV2FeatureOptions(EnableSmoothNormalOutline: false));
            var plugin = new ProbeProvider(new(
                SurfaceShader: new("outline-contract", "", GeometryInputs: geometry),
                Overrides: new(UseSmoothNormalOutline: true)));
            var prepared = analyzer.Prepare(context, frame, options, bindless, 64, 48, null, null, plugin);
            Assert.NotNull(prepared.VertexExtrasBuffer);
            Assert.False(prepared.Materials[0].MaterialFlags.HasFlag(ModernV2MaterialFlags.UseSmoothNormalOutline));
            Assert.Equal(geometry == ModernV2GeometryInputs.SmoothNormal,
                prepared.Materials[0].MaterialFlags.HasFlag(ModernV2MaterialFlags.HasSmoothNormalStream));
            Assert.Equal(geometry == ModernV2GeometryInputs.SmoothNormal, prepared.HasSmoothNormals);
        }
        finally { runtime.Abort(); }
    }

    [Fact]
    public void ExplicitMikkRejectsTheSameKeyWithAShortBufferBeforeDrawing()
    {
        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var bindless = new ModernV2Bindless(runtime);
        using var textures = new ModernV2TextureManager(runtime);
        var analyzer = new ModernV2SceneAnalyzer(cache, textures);
        var context = runtime.Begin();
        try
        {
            bindless.BeginFrame();
            var frame = Quad(1f);
            ProbeProvider Provider(int bytes) => new(new(Buffers:
            [
                new(0, ModernV2PluginBufferKind.MikkTangentCorners, "stable-key", Data: new byte[bytes]),
            ]));

            var valid = analyzer.Prepare(context, frame, ModernV2Options.Default, bindless, 64, 48, null, null,
                Provider(6 * 64));
            Assert.NotEqual(uint.MaxValue, valid.Materials[0].PluginBufferIndices.X);
            Assert.Throws<ArgumentException>(() =>
                analyzer.Prepare(context, frame, ModernV2Options.Default, bindless, 64, 48, null, null, Provider(3 * 64)));
        }
        finally { runtime.Abort(); }
    }

    [Theory]
    [InlineData(ModernV2PluginBufferKind.MikkTangentCorners, 6 * 64)]
    [InlineData(ModernV2PluginBufferKind.RawRadialSeeds, 4 * 12)]
    public void ExplicitPluginBufferContentChangesEvenWithTheSameKeyAndSize(ModernV2PluginBufferKind kind, int size)
    {
        const string Shader = """
            #include "ModernV2/SurfaceContract.hlsli"
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                MdaV2SurfaceOutput output = MdaV2CreateDefaultSurfaceOutput(input);
                output.ColorLinear = MdaV2LoadPluginBufferFloat4(drawData, 0u, 32u).rgb;
                output.Alpha = 1.0;
                return output;
            }
            """;
        using var session = new D3D12FrameSession();
        var baseFrame = Quad(1f);
        var frame = new OriginalFrameScene(baseFrame.Surface,
            options: baseFrame.Options! with { ModernV2 = new(ModernV2ToneMappingMode.None) },
            materials: baseFrame.Materials);
        byte[] Capture(Vector4 value)
        {
            var bytes = new byte[size];
            MemoryMarshal.Write(bytes.AsSpan(32), in value);
            session.ModernV2PluginStyles = new ProbeProvider(new(
                SurfaceShader: new("round3-explicit-buffer", Shader),
                Buffers: [new(0, kind, "stable-key", Data: bytes)]));
            const int width = 64, height = 48;
            var img = session.Capture(frame, width, height);
            Assert.Empty(session.LastDebugMessages);
            return img.Rgba.AsSpan((height / 2 * width + width / 2) * 4, 4).ToArray();
        }

        var red = Capture(Vector4.UnitX);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, red);
        var green = Capture(Vector4.UnitY);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, green);
        Assert.Equal(red, Capture(Vector4.UnitX));
    }

    [Fact]
    public void EmptySceneStraightAlphaWithoutDeferredUnpremultiplyPreservesStraightBackgroundRgb()
    {
        using var session = new D3D12FrameSession();
        var camera = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var emptySnapshot = SceneSnapshot.CreateEmpty(camera);

        var partialBg = new OriginalFrameScene(
            new(emptySnapshot, [], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new Vector4(1f, 0f, 0f, 0.5f),
                AlphaOutput: FrameAlphaOutput.Straight,
                PipelineMode: RenderPipelineMode.ModernV2,
                Antialiasing: FrameAntialiasing.Off)
            {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None),
            });
        var partialImage = session.Capture(partialBg, 32, 24);
        Assert.Equal(0, partialImage.DrawCalls);
        int center = (24 / 2 * 32 + 32 / 2) * 4;
        Assert.InRange(partialImage.Rgba[center], (byte)254, (byte)255);
        Assert.InRange(partialImage.Rgba[center + 1], (byte)0, (byte)1);
        Assert.InRange(partialImage.Rgba[center + 2], (byte)0, (byte)1);
        Assert.InRange(partialImage.Rgba[center + 3], (byte)127, (byte)129);

        var zeroAlphaBg = new OriginalFrameScene(
            partialBg.Surface,
            options: partialBg.Options! with { BackgroundColor = new Vector4(1f, 0f, 0f, 0f) });
        var zeroImage = session.Capture(zeroAlphaBg, 32, 24);
        Assert.Equal(0, zeroImage.DrawCalls);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, zeroImage.Rgba.AsSpan(center, 4).ToArray());
    }

    [Fact]
    public void EmptySceneWithDisplayGradingMatchesNonFastPathBackground()
    {
        using var session = new D3D12FrameSession();
        var camera = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var emptySnapshot = SceneSnapshot.CreateEmpty(camera);
        var bgColor = new Vector4(0.5f, 0.25f, 0.1f, 1f);
        byte[] rawBg = [128, 64, 26, 255];

        static byte[] CenterPixel(RenderedFrame frame)
            => frame.Rgba.AsSpan((frame.Height / 2 * frame.Width + frame.Width / 2) * 4, 4).ToArray();

        static void AssertPixelNear(byte[] expected, byte[] actual)
        {
            for (int c = 0; c < 4; c++)
                Assert.InRange(Math.Abs(expected[c] - actual[c]), 0, 1);
        }

        OriginalFrameScene EmptyScene(ModernV2Options modernV2, float renderScale = 1f) => new(
            new(emptySnapshot, [], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: bgColor,
                PipelineMode: RenderPipelineMode.ModernV2,
                Antialiasing: FrameAntialiasing.Off,
                RenderScale: renderScale)
            {
                ModernV2 = modernV2,
            });

        // 1. Default GtUchimura + positive ExposureEv: empty fast path must not bypass exposure/tone mapping.
        var exposedOpts = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura, ExposureEv: 1.2f);
        var emptyExposed = session.Capture(EmptyScene(exposedOpts), 32, 24);
        Assert.Equal(0, session.Statistics!.SceneDrawCalls);
        var splitExposed = session.Capture(EmptyScene(exposedOpts, renderScale: 0.75f), 32, 24);
        byte[] emptyExposedPx = CenterPixel(emptyExposed);
        byte[] splitExposedPx = CenterPixel(splitExposed);
        AssertPixelNear(splitExposedPx, emptyExposedPx);
        Assert.True(emptyExposedPx[0] > rawBg[0] + 40,
            $"Expected exposed empty background to be brighter than raw [{string.Join(",", rawBg)}], got [{string.Join(",", emptyExposedPx)}]");
        Assert.Empty(session.LastDebugMessages);

        // 2. ToneMapping=None + active D3D12ToneCurveOptions: must apply tone-curve display grading.
        var curve = new D3D12ToneCurveOptions(
            Enabled: true,
            Contrast: 0.35f,
            Shoulder: 0.25f,
            Saturation: 1.25f,
            ShadowTint: new(0.8f, 1f, 1.2f),
            HighlightTint: new(1.1f, 0.95f, 0.9f));
        var unmappedOpts = new ModernV2Options(ModernV2ToneMappingMode.None);
        var emptyCurved = session.Capture(EmptyScene(unmappedOpts), 32, 24, toneCurve: curve);
        Assert.Equal(0, session.Statistics!.SceneDrawCalls);
        var splitCurved = session.Capture(EmptyScene(unmappedOpts, renderScale: 0.75f), 32, 24, toneCurve: curve);
        byte[] emptyCurvedPx = CenterPixel(emptyCurved);
        byte[] splitCurvedPx = CenterPixel(splitCurved);
        AssertPixelNear(splitCurvedPx, emptyCurvedPx);
        Assert.NotEqual(rawBg, emptyCurvedPx);
        Assert.Empty(session.LastDebugMessages);

        // 3. ToneMapping=None + active D3D12DiffusionOptions: must match non-fast-path diffusion lift.
        var diffusion = new D3D12DiffusionOptions(Enabled: true, Strength: 0.8f, Extent: 0.01f);
        var emptyDiffused = session.Capture(EmptyScene(unmappedOpts), 32, 24, diffusion: diffusion);
        Assert.Equal(0, session.Statistics!.SceneDrawCalls);
        var splitDiffused = session.Capture(EmptyScene(unmappedOpts, renderScale: 0.75f), 32, 24, diffusion: diffusion);
        byte[] emptyDiffusedPx = CenterPixel(emptyDiffused);
        byte[] splitDiffusedPx = CenterPixel(splitDiffused);
        AssertPixelNear(splitDiffusedPx, emptyDiffusedPx);
        Assert.True(emptyDiffusedPx[0] > rawBg[0] + 5,
            $"Expected diffusion empty background to lift above raw [{string.Join(",", rawBg)}], got [{string.Join(",", emptyDiffusedPx)}]");
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact]
    public void PathTracingWithRenderScaleResamplesToDisplayResolution()
    {
        using var session = new D3D12FrameSession();
        var baseFrame = Quad(1f);
        var baseSnap = baseFrame.Surface.Snapshot;
        var emissiveSnap = baseSnap.WithMaterials(
            [baseSnap.Materials[0] with { Diffuse = new(1f, 0f, 0f, 1f), Emission = new(2f, 0f, 0f) }]);

        byte[] Pixel(RenderedFrame img, int x, int y)
            => img.Rgba.AsSpan((y * img.Width + x) * 4, 4).ToArray();

        OriginalFrameScene MakeScene(float renderScale) => new(
            new(emissiveSnap, baseFrame.Surface.Materials, baseFrame.Surface.Profile),
            options: baseFrame.Options! with
            {
                PipelineMode = RenderPipelineMode.PathTracing,
                Antialiasing = FrameAntialiasing.Off,
                BackgroundColor = new Vector4(0f, 0f, 1f, 1f),
                RenderScale = renderScale,
            });

        var downscaled = session.Capture(MakeScene(0.5f), 64, 48);
        var halfCenter = Pixel(downscaled, 32, 24);
        var halfCorner = Pixel(downscaled, 60, 44);
        Assert.True(halfCenter[0] > 180 && halfCenter[2] < 50, $"Expected red quad at 0.5x center, got [{string.Join(",", halfCenter)}]");
        Assert.True(halfCorner[2] >= 200 && halfCorner[0] < 30, $"Expected blue background at 0.5x bottom-right, got [{string.Join(",", halfCorner)}]");

        var supersampled = session.Capture(MakeScene(1.5f), 64, 48);
        var superCenter = Pixel(supersampled, 32, 24);
        var superTopLeft = Pixel(supersampled, 2, 2);
        var superBottomRight = Pixel(supersampled, 61, 45);
        Assert.True(superCenter[0] > 180 && superCenter[2] < 50, $"Expected red quad at 1.5x center, got [{string.Join(",", superCenter)}]");
        Assert.True(superTopLeft[2] >= 200 && superTopLeft[0] < 30, $"Expected blue background at 1.5x top-left, got [{string.Join(",", superTopLeft)}]");
        Assert.True(superBottomRight[2] >= 200 && superBottomRight[0] < 30, $"Expected blue background at 1.5x bottom-right, got [{string.Join(",", superBottomRight)}]");
    }

    [Fact]
    public void RgHeapPoolRestoresPreRecordingPlacedResourceStateAfterMultiGraphAbort()
    {
        using var runtime = new D3D12GpuRuntime();
        using var pool = new RgHeapPool(runtime);

        var desc = ResourceDescription.Texture2D(
            Format.R8G8B8A8_UNorm, 64, 64, arraySize: 1, mipLevels: 1, sampleCount: 1, sampleQuality: 0,
            flags: ResourceFlags.AllowRenderTarget);
        var key = new RgHeapPool.PlacedResourceKey(
            RgResourceKind.Texture,
            0UL, desc.Dimension, 65536UL, desc.Width, desc.Height,
            desc.DepthOrArraySize, desc.MipLevels, desc.Format,
            desc.SampleDescription.Count, desc.SampleDescription.Quality,
            desc.Layout, desc.Flags,
            HasClearValue: false, IsDepthClear: false, Format.Unknown, 0f, 0f, 0f, 0f, 0);

        void BeginOnSlot(int targetSlot)
        {
            while (true)
            {
                runtime.Begin();
                if (runtime.SlotIndex == targetSlot)
                    return;
                runtime.Abort();
            }
        }

        (ResourceStates State, long FrameId, long GraphId) ReadPlacedEntryState(int slot)
        {
            var slotsField = typeof(RgHeapPool).GetField("slots", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var slotsArray = (Array)slotsField.GetValue(pool)!;
            var list = (System.Collections.IList)slotsArray.GetValue(slot, (int)RgHeapCategory.RtDsTexture)!;
            var pooledHeap = list[0]!;
            var placedList = (System.Collections.IList)pooledHeap.GetType().GetField("PlacedResources")!.GetValue(pooledHeap)!;
            var entry = Assert.Single(placedList.Cast<object>());
            var t = entry.GetType();
            return (
                (ResourceStates)t.GetField("CurrentState")!.GetValue(entry)!,
                (long)t.GetField("LastFrameId")!.GetValue(entry)!,
                (long)t.GetField("LastGraphId")!.GetValue(entry)!);
        }

        // Recording 1: create placed resource in Graph 1 (RenderTarget -> PixelShaderResource),
        // then reuse it in Graph 2 (CopySource) in the same recording, and abort.
        runtime.Begin();
        int targetSlot = runtime.SlotIndex;
        var heap1 = pool.Acquire(RgHeapCategory.RtDsTexture, 1024UL * 1024UL, 65536UL, graphId: 1, out _, out _);
        var res1 = pool.AcquirePlacedResource(
            RgHeapCategory.RtDsTexture, heap1, in key, desc,
            ResourceStates.RenderTarget, ResourceStates.PixelShaderResource,
            clearValue: null, "rg-abort-probe", graphId: 1, out bool reused1, out ResourceStates prev1);
        Assert.False(reused1);
        Assert.Equal(ResourceStates.RenderTarget, prev1);

        var heap2 = pool.Acquire(RgHeapCategory.RtDsTexture, 1024UL * 1024UL, 65536UL, graphId: 2, out _, out bool sameFrame2);
        Assert.Same(heap1, heap2);
        Assert.True(sameFrame2);
        var res2 = pool.AcquirePlacedResource(
            RgHeapCategory.RtDsTexture, heap2, in key, desc,
            ResourceStates.RenderTarget, ResourceStates.CopySource,
            clearValue: null, "rg-abort-probe", graphId: 2, out bool reused2, out ResourceStates prev2);
        Assert.Same(res1, res2);
        Assert.True(reused2);
        Assert.Equal(ResourceStates.PixelShaderResource, prev2);
        runtime.Abort();
        Assert.Equal((ResourceStates.RenderTarget, -1L, -1L), ReadPlacedEntryState(targetSlot));

        // Recording 2 (same slot): stale -1 entry from aborted creation is cleanly pruned,
        // so acquisition recreates in RenderTarget and commits a valid transition to PixelShaderResource.
        BeginOnSlot(targetSlot);
        long committedFrame = runtime.FrameId;
        var heap3 = pool.Acquire(RgHeapCategory.RtDsTexture, 1024UL * 1024UL, 65536UL, graphId: 3, out _, out _);
        var res3 = pool.AcquirePlacedResource(
            RgHeapCategory.RtDsTexture, heap3, in key, desc,
            ResourceStates.RenderTarget, ResourceStates.PixelShaderResource,
            clearValue: null, "rg-abort-probe", graphId: 3, out bool reused3, out ResourceStates prev3);
        Assert.False(reused3);
        Assert.Equal(ResourceStates.RenderTarget, prev3);
        ulong fence = runtime.Submit();
        runtime.Wait(fence);
        Assert.Equal((ResourceStates.PixelShaderResource, committedFrame, 3L), ReadPlacedEntryState(targetSlot));

        // Recording 4 (same slot): reuse committed resource across two graphs in one recording and abort.
        BeginOnSlot(targetSlot);
        var heap4 = pool.Acquire(RgHeapCategory.RtDsTexture, 1024UL * 1024UL, 65536UL, graphId: 4, out _, out _);
        Assert.Same(heap3, heap4);
        var res4 = pool.AcquirePlacedResource(
            RgHeapCategory.RtDsTexture, heap4, in key, desc,
            ResourceStates.RenderTarget, ResourceStates.RenderTarget,
            clearValue: null, "rg-abort-probe", graphId: 4, out bool reused4, out ResourceStates prev4);
        Assert.Same(res3, res4);
        Assert.True(reused4);
        Assert.Equal(ResourceStates.PixelShaderResource, prev4);

        var heap5 = pool.Acquire(RgHeapCategory.RtDsTexture, 1024UL * 1024UL, 65536UL, graphId: 5, out _, out _);
        Assert.Same(heap3, heap5);
        var res5 = pool.AcquirePlacedResource(
            RgHeapCategory.RtDsTexture, heap5, in key, desc,
            ResourceStates.RenderTarget, ResourceStates.CopySource,
            clearValue: null, "rg-abort-probe", graphId: 5, out bool reused5, out ResourceStates prev5);
        Assert.Same(res3, res5);
        Assert.True(reused5);
        Assert.Equal(ResourceStates.RenderTarget, prev5);
        runtime.Abort();

        // Must roll back to last committed PixelShaderResource / committedFrame / graph 3 (not RenderTarget or CopySource).
        Assert.Equal((ResourceStates.PixelShaderResource, committedFrame, 3L), ReadPlacedEntryState(targetSlot));
    }

    private static OriginalFrameScene Quad(float alpha, float? vertexAlpha = null)
    {
        var vertices = new SceneVertex[]
        {
            new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new(1, 1, 0), -Vector3.UnitZ, Vector2.One),
            new(new(-1, 1, 0), -Vector3.UnitZ, Vector2.UnitY),
        };
        var material = new SceneMaterial("Quad", 0, 6, new(1f, 1f, 1f, alpha), Vector3.Zero, Vector3.Zero, 8f)
        {
            UseVertexColor = vertexAlpha.HasValue,
        };
        var camera = new SceneCamera(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, LeftHanded: true);
        var colors = vertexAlpha.HasValue
            ? new SceneVertexColors(Enumerable.Repeat(new Vector4(1f, 1f, 1f, vertexAlpha.Value), 4).ToArray())
            : null;
        return new(new(new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2], [material], [],
                Matrix4x4.Identity, camera, -Vector3.UnitZ, vertexColors: colors), [new(Vector3.One, DoubleSided: true)]),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: Vector4.Zero, PipelineMode: RenderPipelineMode.ModernV2));
    }

    private sealed class ProbeProvider(ModernV2PluginMaterialDrawData data) : IModernV2PluginStyleProvider
    {
        public ModernV2PluginMaterialDrawData ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole) => data;
    }

    private sealed class DiagnosticDirectory : IDisposable
    {
        private readonly string path = Path.Combine(AppContext.BaseDirectory, "raygi-round3-" + Guid.NewGuid().ToString("N"));
        private readonly string? previous = Environment.GetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS");

        internal DiagnosticDirectory() => Environment.SetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS", path);

        internal Vector4[][] ReadNormalIds()
        {
            var files = Directory.GetFiles(path, "normal-id-*.bin", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            var result = files.Select(file => MemoryMarshal.Cast<byte, Vector4>(File.ReadAllBytes(file)).ToArray()).ToArray();
            Directory.Delete(path, recursive: true);
            return result;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("MMD_RAYGI_DIAGNOSTICS", previous);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }
}
