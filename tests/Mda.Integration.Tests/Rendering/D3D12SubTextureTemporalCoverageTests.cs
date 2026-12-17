// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category", "Gpu")]
public sealed class D3D12SubTextureTemporalCoverageTests
{
    private const int Size = 64, Center = 32 * Size + 32;

    [Fact]
    public void SubTextureTaaPreservesStraightAlphaAndResetsHistoryOnUvEdit()
    {
        using var session = new D3D12FrameSession();
        var frameA = Copy(Fixture(new(.25f)), options: Fixture(new(.25f)).Options! with { Antialiasing = FrameAntialiasing.Taa });
        var frameB = Copy(Fixture(new(.75f)), options: frameA.Options);
        var straightUnsupported = Copy(frameA, options: frameA.Options! with { AlphaOutput = FrameAlphaOutput.Straight });

        Assert.Throws<NotSupportedException>(() => session.Capture(straightUnsupported, Size, Size));

        var imgA1 = session.Capture(frameA, Size, Size);
        Assert.True(session.LastNativeTaaReset);
        Assert.Equal(1, session.NativeTaaPhase);
        Assert.Equal(255, imgA1.Rgba[Center * 4 + 3]);
        Assert.InRange(imgA1.Rgba[Center * 4], 1, 254);

        var imgA2 = session.Capture(frameA, Size, Size);
        Assert.False(session.LastNativeTaaReset);
        Assert.Equal(2, session.NativeTaaPhase);

        var imgB = session.Capture(frameB, Size, Size);
        Assert.True(session.LastNativeTaaReset);
        Assert.Equal(1, session.NativeTaaPhase);
        Assert.Equal(Size * Size * 4, imgB.Rgba.Length);
        Assert.NotEqual(imgA2.Rgba, imgB.Rgba);
        Assert.Empty(session.LastDebugMessages);
    }

    [Theory]
    [InlineData(0f, false, false, false, false)]
    [InlineData(.5f, false, false, false, false)]
    [InlineData(1f, false, false, false, false)]
    [InlineData(0f, true, false, false, false)]
    [InlineData(.5f, true, true, false, false)]
    [InlineData(0f, false, true, false, false)]
    [InlineData(0f, false, true, true, false)]
    [InlineData(0f, false, false, true, true)]
    public void ActualTwoMapAlphaUsesOriginalLightToonWeightProjectionAndTransp(float c, bool noDiffuse,
        bool inheritedAdd, bool transp, bool outside)
    {
        using var runtime = new D3D12GpuRuntime();
        var source = D3D12SubTextureTests.Fixture(new(.25f), c, 128 / 255f, .2f, noDiffuse, transp, inheritedAdd);
        var options = source.Options! with { BackgroundColor = Vector4.One };
        if (outside) options = options with
        {
            SelfShadow = new(Matrix4x4.CreateTranslation(10, 0, 0), 8, 8,
                false, false, OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual)
        };
        var frame = Copy(source, options: options);
        var actual = CaptureTemporal(runtime, frame, frame);
        // Partial-alpha diffuse/subtexture or SubTexture toonWeight < 1 classifies as translucent in V2:
        // DepthWriteMask.Zero keeps exported depth at 1.0, motion stays 0, and ReactiveMask rises >= 200 (0.80 * 255).
        Assert.Equal(1f, actual.Depth[Center]);
        Assert.Equal(Vector2.Zero, actual.Motion[Center]);
        Assert.InRange(actual.Reactive[Center], 202, 206);
        if (!outside && !transp)
        {
            // Fully opaque diffuse + SubTexture (alpha=1, toonWeight=1) writes opaque depth (< 1) and low/non-translucent reactive (< 20).
            var opaque = D3D12SubTextureTests.Fixture(new(.25f), c, 1f, 1f, noDiffuse, false, inheritedAdd);
            var slice = CaptureTemporal(runtime, opaque, opaque);
            Assert.True(slice.Depth[Center] < 1f, $"Expected opaque SubTexture depth < 1, got {slice.Depth[Center]}");
            Assert.True(slice.Reactive[Center] < 20, $"Expected opaque SubTexture reactive < 20, got {slice.Reactive[Center]}");
        }
        Assert.Equal(0, runtime.Readbacks);

        // Verify per-case composited color against independent shader math over white background.
        using var session = new D3D12FrameSession();
        var rendered = session.Capture(frame, Size, Size);
        float d = c / 3f;
        float litFactor = SmoothStep(-0.04f, 0.58f, d);
        float cel = SmoothStep(0.45f, 0.55f, litFactor);
        Vector3 toonShadow = SrgbToLin(new Vector3(0.4f));
        Vector3 toon = Vector3.Lerp(toonShadow, Vector3.One, cel);
        Vector3 lc = new(0.5f / 0.602f);
        Vector3 direct = Vector3.Lerp(toon * lc * 0.92f, toon * lc * 1.05f, litFactor);
        Vector3 subLin = SrgbToLin(new Vector3(160f / 255f, 32f / 255f, 16f / 255f));
        Vector3 albedo = (inheritedAdd && !noDiffuse) ? Vector3.One + subLin : subLin;
        // MaterialCommon.hlsli: SubTextureAdd never modifies alpha; only SubTextureMultiply (or noDiffuse fallback) multiplies by sub.a.
        bool subAdd = inheritedAdd && !noDiffuse;
        float raw = (noDiffuse ? 1f : 128f / 255f) * (subAdd ? 1f : 128f / 255f);
        float effToon = (noDiffuse || c >= 1f) ? 1f : (c + 0.2f * (1f - c));
        float expectedAlpha = raw * effToon;
        Vector3 expectedLin = albedo * direct * expectedAlpha + Vector3.One * (1f - expectedAlpha);
        Vector3 expectedSrgb = LinToSrgb(expectedLin);
        int pxOff = Center * 4;
        for (int ch = 0; ch < 3; ch++)
        {
            int expectedByte = (int)MathF.Round(Math.Clamp(expectedSrgb[ch], 0f, 1f) * 255f);
            Assert.InRange((int)rendered.Rgba[pxOff + ch], Math.Max(0, expectedByte - 3), Math.Min(255, expectedByte + 3));
        }

        static float SrgbToLin1(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        static Vector3 SrgbToLin(Vector3 v) => new(SrgbToLin1(v.X), SrgbToLin1(v.Y), SrgbToLin1(v.Z));
        static float LinToSrgb1(float v) { v = Math.Clamp(v, 0f, 1f); return v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f; }
        static Vector3 LinToSrgb(Vector3 v) => new(LinToSrgb1(v.X), LinToSrgb1(v.Y), LinToSrgb1(v.Z));
        static float SmoothStep(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f); return t * t * (3f - 2f * t); }
    }

    [Theory]
    [InlineData(.25f, 0)]
    [InlineData(.75f, 255)]
    public void Uv1SelectsRawSphereAlphaAndRgbTextureFactorsNeverChangeCoverage(float u, int expected)
    {
        using var runtime = new D3D12GpuRuntime();
        var frame = Fixture(new(u, .5f));
        var s = frame.Surface.Snapshot;
        var textures = s.Textures.ToArray();
        textures[1] = new("UV1 alpha", 2, 1, [255, 255, 255, 0, 255, 255, 255, 255]);
        var mats = new[] { s.Materials[0] with { AlphaCutoff = 0.5f } };
        var snapshot = new SceneSnapshot(s.Vertices, s.Indices, mats, textures, s.World, s.Camera, s.LightDirection, additionalUvs: s.AdditionalUvs);
        var opaqueToon = frame.Surface.Materials[0] with { TextureFactors = OriginalMaterialTextureFactors.Identity };
        frame = Copy(frame, new(snapshot, [opaqueToon], frame.Surface.Profile));
        var a = CaptureTemporal(runtime, frame, frame);
        var binding = opaqueToon with
        {
            TextureFactors = new(new(new(.2f), new(.6f)), new(new(.3f), new(.1f)), OriginalTextureFactor.Identity)
        };
        var changed = Copy(frame, new(snapshot, [binding], frame.Surface.Profile));
        var b = CaptureTemporal(runtime, changed, changed);
        Assert.Equal(expected == 255, a.Depth[Center] < 1f);
        Assert.True(a.Reactive[Center] < 20, $"Expected opaque cutout reactive < 20, got {a.Reactive[Center]}");
        Assert.Equal(a.Depth, b.Depth);
        Assert.Equal(a.Motion, b.Motion);
        Assert.Equal(a.Reactive, b.Reactive);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CurrentGeneratedPrimaryShadowDeterminesDepthMotionAndReactive(bool noDiffuse, bool inheritedAdd)
    {
        using var runtime = new D3D12GpuRuntime();
        var source = D3D12SubTextureGiReceiverTests.Fixture(noDiffuse, inheritedAdd, true);
        var shadowed = Copy(source, options: source.Options! with { BackgroundColor = Vector4.One });
        var lit = Copy(shadowed, materials: shadowed.Materials.Select((f, i) => i == 0 ? f with { ReceiveSelfShadow = false } : f));
        var a = CaptureTemporal(runtime, shadowed, shadowed);
        var b = CaptureTemporal(runtime, lit, lit);
        // With DiffuseTexture present and ToonWeight=0.2, SubTextureToonAlpha classifies as translucent (depth=1, reactive~204);
        // with noDiffuse=true, SubTextureToonAlpha does not apply so surface stays opaque (depth<1, reactive=0).
        Assert.Equal(noDiffuse, a.Depth[Center] < 1f);
        Assert.Equal(Vector2.Zero, a.Motion[Center]);
        Assert.InRange(a.Reactive[Center], noDiffuse ? 0 : 202, noDiffuse ? 0 : 206);
        Assert.Equal(noDiffuse, b.Depth[Center] < 1f);
        Assert.Equal(Vector2.Zero, b.Motion[Center]);
        Assert.Equal(0, runtime.Readbacks);

        // SelfShadow on/off must produce genuinely different lit vs shadowed pixels.
        using var session = new D3D12FrameSession();
        var shadImg = session.Capture(shadowed, Size, Size);
        var litImg = session.Capture(lit, Size, Size);
        Assert.NotEqual(shadImg.Rgba, litImg.Rgba);
        Assert.True(litImg.Rgba[Center * 4] > shadImg.Rgba[Center * 4],
            $"Expected unshadowed pixel to be brighter than shadowed pixel: lit={litImg.Rgba[Center * 4]}, shad={shadImg.Rgba[Center * 4]}");
    }

    [Fact]
    public void ModernOutlineKeepsOriginalSurfaceAlphaAttributesAndExpandedMotion()
    {
        using var runtime = new D3D12GpuRuntime();
        var source = Fixture(new(.25f), c: 0);
        var s = source.Surface.Snapshot;
        var smoothNormals = new SceneSmoothNormals(s.Vertices.ToArray()
            .Select(v => Vector3.Normalize(new(v.Position.X, v.Position.Y, 0))).ToArray());
        var snapshot = new SceneSnapshot(
            s.Vertices,
            s.Indices.ToArray().Concat(s.Indices.ToArray().Reverse()).ToArray(),
            [s.Materials[0] with { IndexCount = 12, AlphaCutoff = 0.1f }],
            s.Textures,
            s.World,
            s.Camera with { OrthographicHeight = 4 },
            s.LightDirection,
            additionalUvs: s.AdditionalUvs).WithSmoothNormals(smoothNormals);
        var outline = new OriginalOutlineData(
            s.Vertices.ToArray().Select(v => new OriginalOutlineVertex(
                v.Position, Vector3.Normalize(new(v.Position.X, v.Position.Y, 0)), OriginalOutlineVertexMode.Expand, 1, 0)),
            [new(200, Vector4.One)]);
        var opaqueMat = source.Surface.Materials[0] with { TextureFactors = OriginalMaterialTextureFactors.Identity };
        var wide = new OriginalFrameScene(
            new(snapshot, [opaqueMat], source.Surface.Profile),
            outline,
            new(Vector4.Zero, Matrix4x4.Identity, s.Camera.Eye, 45f, 1f, Eligible: true),
            source.Options!,
            [new(false, false, false, SurfaceEnabled: false) { CharacterOutlineStyle = new(0.8f, new(1, 0, 0, .5f)) }]);
        var thin = Copy(wide, materials: [wide.Materials[0] with { CharacterOutlineStyle = new(0.2f, new(1, 0, 0, .5f)) }]);
        var actual = CaptureTemporal(runtime, wide, thin);
        // Modern V2 OutlinePass writes DepthWriteMask.Zero (depth=1) and SemanticMask ReactiveMask=0.90 (~230).
        Assert.True(actual.Reactive.Count(v => v >= 225) > 100, $"Expected >100 reactive outline pixels, got {actual.Reactive.Count(v => v >= 225)}");
        Assert.All(actual.Depth, v => Assert.Equal(1f, v));
        Assert.All(actual.Motion, v => Assert.Equal(Vector2.Zero, v));

        var opaque = Copy(wide, materials: [wide.Materials[0] with { CharacterOutlineStyle = new(0.8f, new(1, 0, 0, 1)) }]);
        var bindings = opaque.Surface.Materials.Select(b => b with { TextureFactors = OriginalMaterialTextureFactors.Identity });
        opaque = Copy(opaque, new(snapshot, bindings, source.Surface.Profile));
        var translatedSnap = new SceneSnapshot(
            snapshot.Vertices, snapshot.Indices, snapshot.Materials, snapshot.Textures,
            Matrix4x4.CreateTranslation(0.25f, 0.125f, 0f), snapshot.Camera, snapshot.LightDirection,
            additionalUvs: snapshot.AdditionalUvs);
        var movedCurrent = Copy(opaque, new(translatedSnap, opaque.Surface.Materials, opaque.Surface.Profile));
        var moving = CaptureTemporal(runtime, movedCurrent, opaque);
        Assert.True(moving.Motion.Count(v => v.LengthSquared() > .001f) > 100,
            $"Expected >100 non-zero motion pixels on moved outline, got {moving.Motion.Count(v => v.LengthSquared() > .001f)}");
    }

    [Fact]
    public void OpaqueUv1SurfaceUsesUnjitteredBackwardMotionAndBlendedSourceOrderRetainsVisibilityDepth()
    {
        using var runtime = new D3D12GpuRuntime();
        var source = Fixture(new(.25f));
        var opaqueBinding = source.Surface.Materials[0] with { TextureFactors = OriginalMaterialTextureFactors.Identity };
        var s = source.Surface.Snapshot;
        var camera = s.Camera with { LeftHanded = true, ProjectionJitterPixels = new(.4f, -.3f) };
        var old = Copy(source, new(s.WithCamera(camera with { ProjectionJitterPixels = new(-.2f, .1f) }), [opaqueBinding], source.Surface.Profile));
        var translated = new SceneSnapshot(s.Vertices, s.Indices, s.Materials, s.Textures, Matrix4x4.CreateTranslation(.25f, .125f, 0),
            camera, s.LightDirection, additionalUvs: s.AdditionalUvs);
        var current = Copy(source, new(translated, [opaqueBinding], source.Surface.Profile));
        var moving = CaptureTemporal(runtime, current, old);
        Assert.True(moving.Depth[Center] < 1f);
        Assert.InRange(moving.Motion[Center].X, -4.0001f, -3.9999f);
        Assert.InRange(moving.Motion[Center].Y, 1.9999f, 2.0001f);
        Assert.True(moving.Reactive[Center] < 20, $"Expected opaque surface reactive < 20, got {moving.Reactive[Center]}");

        // Translucent front layer (z=0) over opaque back layer (z=1): opaque writes visibility depth (< 1),
        // while translucent pass raises ReactiveMask (~204) via Max blend without clobbering depth.
        var vertices = s.Vertices.ToArray().Concat(s.Vertices.ToArray().Select(v => v with { Position = v.Position + Vector3.UnitZ })).ToArray();
        var uv = new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f), default, default, default), vertices.Length).ToArray());
        var snapshot = new SceneSnapshot(vertices, [.. s.Indices.ToArray(), .. s.Indices.ToArray().Select(i => i + 4u)],
            [s.Materials[0] with { Diffuse = new(1, 1, 1, .5f) }, s.Materials[0] with { StartIndex = 6 }], s.Textures,
            camera: s.Camera with { LeftHanded = true }, lightDirection: s.LightDirection, additionalUvs: uv);
        var opaqueBackBinding = source.Surface.Materials[0] with { TextureFactors = OriginalMaterialTextureFactors.Identity, DoubleSided = true };
        var layered = new OriginalFrameScene(new(snapshot, [source.Surface.Materials[0], opaqueBackBinding], source.Surface.Profile), options: source.Options);
        var covered = CaptureTemporal(runtime, layered, layered);
        Assert.True(covered.Depth[Center] < 1f);
        Assert.Equal(Vector2.Zero, covered.Motion[Center]);
        Assert.InRange(covered.Reactive[Center], 202, 206);

        // Single translucent layer without opaque backing retains Depth == 1 and Reactive ~ 204.
        var singleTranslucent = new SceneSnapshot(s.Vertices, s.Indices, [s.Materials[0] with { Diffuse = new(1, 1, 1, .5f) }],
            s.Textures, camera: s.Camera with { LeftHanded = true }, lightDirection: s.LightDirection,
            additionalUvs: new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f), default, default, default), 4).ToArray()));
        var singleScene = new OriginalFrameScene(new(singleTranslucent, [source.Surface.Materials[0]], source.Surface.Profile), options: source.Options);
        var singleCaptured = CaptureTemporal(runtime, singleScene, singleScene);
        Assert.Equal(1f, singleCaptured.Depth[Center]);
        Assert.InRange(singleCaptured.Reactive[Center], 202, 206);
    }

    internal static OriginalFrameScene Fixture(Vector2 uv, float c = 1)
    {
        var source = D3D12SubTextureTests.Fixture(uv, c, 1, .2f);
        return Copy(source, options: source.Options! with { BackgroundColor = new(0, 0, 0, 1) });
    }

    internal static OriginalFrameScene Copy(OriginalFrameScene frame, OriginalStyleScene? surface = null,
        OriginalFrameOptions? options = null, IEnumerable<OriginalFrameMaterialFlags>? materials = null)
        => new(surface ?? frame.Surface, frame.Outline, frame.OutlineOptions, options ?? frame.Options,
            materials ?? frame.Materials, frame.Lighting, frame.EditorOverlay);

    private static (float[] Depth, Vector2[] Motion, byte[] Reactive) CaptureTemporal(
        D3D12GpuRuntime runtime, OriginalFrameScene current, OriginalFrameScene previous)
    {
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        D3D12GpuTarget CreateDisplayTarget(D3D12RecordingContext context)
        {
            var res = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, Size, Size, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
            var rtv = rtvHeap.GetCPUDescriptorHandleForHeapStart();
            runtime.Device.CreateRenderTargetView(res, null, rtv);
            return runtime.Transients.Track(new D3D12GpuTarget("$subtex-cov-display", res, rtv, Size, Size, Format.R8G8B8A8_UNorm, false));
        }

        // Warm previous frame so ModernV2Renderer commits PrevWorld/PrevViewProj/PrevJitter/PrevVertices.
        {
            var prevSnap = previous.Surface.Snapshot;
            var context = runtime.Begin();
            try
            {
                var disp = CreateDisplayTarget(context);
                var vb = prevSnap.IsEmpty ? null : cache.FrameBuffer(MemoryMarshal.AsBytes(prevSnap.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = prevSnap.IsEmpty ? null : cache.FrameBuffer(MemoryMarshal.AsBytes(prevSnap.Indices), ResourceStates.IndexBuffer);
                v2.Record(context, previous, disp, Size, Size, vb, ib, resetVelocityHistory: true);
                runtime.Wait(runtime.Submit());
                v2.CommitFrame();
            }
            catch
            {
                v2.AbortFrame();
                runtime.Abort();
                throw;
            }
        }

        // Record current frame and read back ModernV2's real exported Depth / MotionVectors / ReactiveMask.
        {
            var currSnap = current.Surface.Snapshot;
            var context = runtime.Begin();
            try
            {
                var disp = CreateDisplayTarget(context);
                var vb = currSnap.IsEmpty ? null : cache.FrameBuffer(MemoryMarshal.AsBytes(currSnap.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = currSnap.IsEmpty ? null : cache.FrameBuffer(MemoryMarshal.AsBytes(currSnap.Indices), ResourceStates.IndexBuffer);
                (ID3D12Resource Resource, PlacedSubresourceFootPrint Footprint, int Bytes) depthRb = default, motionRb = default, reactiveRb = default;

                (ID3D12Resource Resource, PlacedSubresourceFootPrint Footprint, int Bytes) CopyTarget(ID3D12Resource source)
                {
                    var layout = new PlacedSubresourceFootPrint[1];
                    runtime.Device.GetCopyableFootprints(source.Description, 0, 1, 0, layout, new int[1], new ulong[1], out ulong size);
                    var buffer = context.Own(runtime.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(size), ResourceStates.CopyDest));
                    context.Commands.ResourceBarrierTransition(source, D3D12TemporalInputs.ShaderReadState, ResourceStates.CopySource);
                    context.Commands.CopyTextureRegion(new TextureCopyLocation(buffer, layout[0]), 0, 0, 0, new TextureCopyLocation(source, 0));
                    context.Commands.ResourceBarrierTransition(source, ResourceStates.CopySource, D3D12TemporalInputs.ShaderReadState);
                    return (buffer, layout[0], checked((int)size));
                }

                v2.Record(context, current, disp, Size, Size, vb, ib,
                    resetVelocityHistory: false,
                    hdrUpscaleOrTaa: (hdr, inputs) =>
                    {
                        depthRb = CopyTarget(inputs.Depth);
                        motionRb = CopyTarget(inputs.MotionVectors);
                        reactiveRb = CopyTarget(inputs.ReactiveMask!);
                        return hdr;
                    });
                runtime.Wait(runtime.Submit());
                v2.CommitFrame();

                if (runtime.DebugQueue is { } dq)
                {
                    Assert.Equal(0UL, dq.NumStoredMessages);
                }

                return (Read<float>(depthRb, 4), Read<Vector2>(motionRb, 8), Read<byte>(reactiveRb, 1));

                T[] Read<T>((ID3D12Resource Resource, PlacedSubresourceFootPrint Footprint, int Bytes) src, int stride) where T : unmanaged
                {
                    var output = new T[Size * Size];
                    var data = src.Resource.Map<byte>(0, src.Bytes);
                    try
                    {
                        for (int y = 0; y < Size; y++)
                            MemoryMarshal.Cast<byte, T>(data.Slice(y * src.Footprint.Footprint.RowPitch, Size * stride))
                                .CopyTo(output.AsSpan(y * Size, Size));
                    }
                    finally { src.Resource.Unmap(0); }
                    return output;
                }
            }
            catch
            {
                v2.AbortFrame();
                runtime.Abort();
                throw;
            }
        }
    }
}
