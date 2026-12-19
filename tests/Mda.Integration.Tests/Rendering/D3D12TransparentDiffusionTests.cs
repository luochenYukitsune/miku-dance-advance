// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Yukiori.ViewOutput.Images;
using Vortice.D3DCompiler;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12TransparentDiffusionTests
{
    [Theory]
    [InlineData("PostBloom.hlsl", "PSDiffusionBlur")]
    [InlineData("PostToneMap.hlsl", "PSToneMap")]
    public void CoverageStagesCompile(string fileName, string entry)
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = dxc.CompilePixel(
            ModernV2ShaderLibrary.ReadEmbedded(fileName),
            entry,
            "ps_6_0",
            ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: $"ModernV2/{fileName}");
        Assert.NotEmpty(compiled.Dxil);
    }

    [Theory, Trait("Category", "Gpu")]
    [InlineData(97, 73, 1, false, 0f)]
    [InlineData(97, 73, 1, false, .01f)]
    [InlineData(1, 17, 1, false, .01f)]
    [InlineData(23, 1, 1, false, .01f)]
    public void AlphaHolesAndSilhouetteRetainCoverageAndMatchNormalizedOracle(int width, int height, int samples, bool smaa, float extent)
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(samples, smaa);
        var before = session.Capture(frame, width, height);
        int beforeRgPasses = session.ModernV2Statistics!.RenderGraph!.ExecutedPasses;
        var after = session.Capture(frame, width, height, diffusion: new(true, .7f, extent));
        var expected = TransparentDiffusionReferenceImage.Apply(before.Rgba, width, height, .7, extent);
        AssertCoverage(before.Rgba, after.Rgba);
        for (int p = 0; p < after.Rgba.Length; p++)
            if ((p & 3) != 3) Assert.InRange(Math.Abs(expected[p] - after.Rgba[p]), 0, 2);
        Assert.Equal(beforeRgPasses + 2, session.ModernV2Statistics!.RenderGraph!.ExecutedPasses);
        Assert.Equal(smaa ? "alpha:straight" : "modern-v2:tonemap-srgb", session.LastRecordings.Last().Channel);
        Assert.Equal(before.Rgba, session.Capture(frame, width, height).Rgba);
    }

    [Fact, Trait("Category", "Gpu")]
    public void FourSampleSmaaRetainsCoverageAndExecutesDiffusionPasses()
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(samples: 4, smaa: true);
        var before = session.Capture(frame, 97, 73);
        int beforeRgPasses = session.ModernV2Statistics!.RenderGraph!.ExecutedPasses;
        var after = session.Capture(frame, 97, 73, diffusion: new(true, .7f, .01f));
        AssertCoverage(before.Rgba, after.Rgba);
        Assert.NotEqual(before.Rgba, after.Rgba);
        Assert.Equal(beforeRgPasses + 2, session.ModernV2Statistics!.RenderGraph!.ExecutedPasses);
        Assert.Equal("alpha:straight", session.LastRecordings.Last().Channel);
    }

    [Theory, Trait("Category", "Gpu")]
    [InlineData(0f)] [InlineData(1f / 1024)] [InlineData(.0021f)] [InlineData(1f / 255)] [InlineData(.01f)] [InlineData(.5f)] [InlineData(1f)]
    public void ConstantColorDoesNotAcquireDarkFringeAndLowAlphaIsNotSquared(float alpha)
    {
        using var session = new D3D12FrameSession();
        var color = new Vector4(.2f, .45f, .7f, alpha);
        // Check both the analytic palette and the production lighting path. Specular
        // highlights affect RGB before diffusion, independently of coverage.
        var authored = Frame(color: color, feedback: ModernV2LightingFeedbackOptions.Default with { SurfaceResponse = 0f });
        CheckConstantDiffusion(session, authored, color, opaqueReference: null);

        var opaque = session.Capture(Frame(color: color with { W = 1f }), 97, 73);
        CheckConstantDiffusion(session, Frame(color: color), color, opaque.Rgba);
    }

    private static void CheckConstantDiffusion(D3D12FrameSession session, OriginalFrameScene frame,
        Vector4 color, byte[]? opaqueReference)
    {
        float alpha = color.W;
        var before = session.Capture(frame, 97, 73);
        var after = session.Capture(frame, 97, 73, diffusion: new(true, .7f, .01f));
        AssertCoverage(before.Rgba, after.Rgba);
        int interior = ((73 / 2) * 97 + 97 / 2) * 4;
        byte expectedAlpha = alpha <= 0.001f ? (byte)0 : (byte)Math.Round((double)(Half)alpha * 255, MidpointRounding.ToEven);
        Assert.InRange(Math.Abs(before.Rgba[interior + 3] - expectedAlpha), 0, 1);
        static float SrgbToLin(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        static float LinToSrgb(float c) { c = Math.Clamp(c, 0f, 1f); return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f; }
        // Check strictly interior pixels (y in [26..47], x in [34..63]) away from the quad boundary blur falloff.
        for (int y = 26; y <= 47; y++)
        for (int x = 34; x <= 63; x++)
        {
            int p = (y * 97 + x) * 4;
            if (after.Rgba[p + 3] == 0) continue;
            for (int c = 0; c < 3; c++)
            {
                // The neutral fixture has a known linear irradiance. For the default
                // surface, obtain the unattenuated input from an independent opaque
                // draw. Never derive the expectation from the tested alpha draw.
                float lin = opaqueReference is null
                    ? SrgbToLin(color[c]) * (1f / 0.602f * 1.05f) * MathF.Pow(2f, -1.5f)
                    : SrgbToLin(opaqueReference[p + c] / 255f);
                Assert.InRange(Math.Abs(before.Rgba[p + c] - MathF.Round(LinToSrgb(lin) * 255)), 0, 1);
                float expected = LinToSrgb(lin * (1f + 0.7f * 0.3375f * alpha));
                Assert.InRange(Math.Abs(after.Rgba[p + c] - MathF.Round(expected * 255)), 0, 1);
            }
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public void EveryHalfCoverageAroundFirstRgba8BoundaryQuantizesBeforeZeroRgbDecision()
    {
        const int width = 66, height = 1;
        float threshold = .5f / 255;
        ushort center = BitConverter.HalfToUInt16Bits((Half)threshold);
        float[] values = Enumerable.Range(-16, 33).Select(delta => (float)BitConverter.UInt16BitsToHalf((ushort)(center + delta))).ToArray();
        var vertices = new List<SceneVertex>(); var indices = new List<uint>(); var materials = new List<SceneMaterial>();
        for (int i = 0; i < values.Length; i++)
        {
            float left = -1 + 2f * i / values.Length, right = -1 + 2f * (i + 1) / values.Length;
            uint start = (uint)vertices.Count;
            vertices.AddRange([new(new(left, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(right, -1, 0), -Vector3.UnitZ, Vector2.Zero),
                new(new(right, 1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(left, 1, 0), -Vector3.UnitZ, Vector2.Zero)]);
            int first = indices.Count; indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
            materials.Add(new("explicit half coverage " + i, first, 6, new(.2f, .45f, .7f, values[i]), Vector3.Zero, Vector3.Zero, 1, AlphaCutoff: 0));
        }
        var snapshot = new SceneSnapshot(vertices.ToArray(), indices.ToArray(), materials,
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 2f / width, .1f, 20));
        var frame = new OriginalFrameScene(new(snapshot, materials.Select(_ => new OriginalStyleMaterialBinding(Vector3.One, DoubleSided: true)),
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, false, false, BackgroundColor: Vector4.Zero, AlphaOutput: FrameAlphaOutput.Straight)
            {
                ModernV2 = new ModernV2Options(ExposureEv: -1.5f, ToneMapping: ModernV2ToneMappingMode.None, Shadow: new ModernV2ShadowOptions(EnableContactShadow: false))
            });
        using var session = new D3D12FrameSession();
        // Match aspect to stripe geometry to avoid an empty one-pixel-high view.
        var before = session.Capture(frame, width, height);
        var after = session.Capture(frame, width, height, diffusion: new(true, .7f, 0));
        int nonzero = 0, zero = 0;
        for (int x = 0; x < width; x++)
        {
            int index = Math.Clamp((int)((1 - (x + .5f) / width) * values.Length), 0, values.Length - 1);
            byte expected = values[index] <= 0.001f ? (byte)0 : (byte)Math.Round((double)(Half)values[index] * 255, MidpointRounding.ToEven);
            Assert.InRange(Math.Abs(before.Rgba[x * 4 + 3] - expected), 0, 1);
            Assert.Equal(before.Rgba[x * 4 + 3], after.Rgba[x * 4 + 3]);
            if (after.Rgba[x * 4 + 3] == 0)
            {
                if (values[index] <= 0.001f) Assert.Equal(new byte[3], after.Rgba.AsSpan(x * 4, 3).ToArray());
                zero++;
            }
            else
            {
                nonzero++;
            }
        }
        Assert.True(zero > 0 && nonzero > 0, $"zero={zero}, nonzero={nonzero}, beforeRGB0=({before.Rgba[0]},{before.Rgba[1]},{before.Rgba[2]},{before.Rgba[3]}), beforeRGB65=({before.Rgba[65*4]},{before.Rgba[65*4+1]},{before.Rgba[65*4+2]},{before.Rgba[65*4+3]})");
    }

    [Theory, Trait("Category", "Gpu")]
    [InlineData(LightingMode.SoftwareRayTracing)] [InlineData(LightingMode.HardwareRayTracing)]
    public void GiSsaaAndSmaaFeedFilterBeforeFinalResolve(LightingMode mode)
    {
        using var session = new D3D12FrameSession();
        var source = D3D12RayGiTests.Bounce();
        var frame = new OriginalFrameScene(source.Surface, source.Outline, source.OutlineOptions,
            source.Options! with { AlphaOutput = FrameAlphaOutput.Straight, BackgroundColor = Vector4.Zero,
                SpatialSamples = 2, Antialiasing = FrameAntialiasing.Smaa1X }, source.Materials, source.Lighting);
        var gi = new RayGiOptions(mode, SamplesPerPixel: 4, Seed: 17, MaxRayDistance: 50, RayEpsilon: .001f);
        var before = session.Capture(frame, 97, 73, rayGiOptions: gi);
        var after = session.Capture(frame, 97, 73, rayGiOptions: gi, diffusion: new(true));
        AssertCoverage(before.Rgba, after.Rgba);
        Assert.Equal(mode, session.RayGiStatistics!.Effective);
        Assert.Equal("alpha:straight", session.LastRecordings.Last().Channel);
    }

    [Fact, Trait("Category", "Gpu")]
    public void AbortResizeAndSlidersKeepOneSubmissionZeroReadbacksAndBoundedCache()
    {
        using var session = new D3D12FrameSession(); var frame = Frame();
        var options = new D3D12DiffusionOptions(true, .6f, .008f);
        var expected = session.Capture(frame, 97, 73, diffusion: options);
        long submissions = session.Runtime.Submissions;
        Assert.Throws<OperationCanceledException>(() => session.RenderForPresent(frame, 97, 73, null, (_, target) =>
        {
            Assert.NotNull(target);
            throw new OperationCanceledException();
        }, diffusion: options));
        Assert.Equal(submissions, session.Runtime.Submissions);
        Assert.Equal(expected.Rgba, session.Capture(frame, 97, 73, diffusion: options).Rgba);
        var warm = session.Statistics!; long reads = session.Runtime.Readbacks;
        for (int i = 0; i < 8; i++)
        {
            using var output = session.Render(frame, 97 + i % 2, 73 + i % 3,
                diffusion: options with { Strength = .1f + i * .1f });
            Assert.Equal(0, output.Statistics.ReadbackCount); Assert.Equal(1, output.Statistics.SubmissionCount);
            Assert.Equal(warm.CachedResources, output.Statistics.CachedResources);
            Assert.Equal(warm.ShaderCompilations, output.Statistics.ShaderCompilations);
            Assert.Equal(warm.PipelineCreations, output.Statistics.PipelineCreations);
            Assert.InRange(output.Statistics.PendingFrames, 0, 3);
        }
        Assert.Equal(reads, session.Runtime.Readbacks);
        Assert.True(session.ModernV2Statistics!.Active);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task ViewCaptureAutomaticallyUsesCoveragePreservingVariant()
    {
        var source = Frame();
        var scene = new OriginalFrameScene(source.Surface, options: source.Options! with { AlphaOutput = FrameAlphaOutput.LegacyMax });
        await using var renderer = new D3D12ViewRenderer(new(97, 73, new(Diffusion: new(true, .7f, .01f))));
        var plan = new OfflineFramePlan(97, 73, new(30), 0, 0); var sample = plan.GetSample(0);
        using var actual = await renderer.CaptureAsync(new(sample, 97, 73, scene, null, null, null), TestContext.Current.CancellationToken);
        using var direct = new D3D12FrameSession();
        var expected = direct.Capture(source, 97, 73, diffusion: new(true, .7f, .01f));
        Assert.Equal(FrameAlphaMode.Straight, actual.Alpha);
        Assert.Equal(expected.Rgba, actual.Pixels.ToArray());
        string directory = Path.Combine(Path.GetTempPath(), "mda-alpha-diffusion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "filtered.png");
        await using (var sink = new PngFrameSink(path))
        {
            await sink.BeginAsync(new(plan), TestContext.Current.CancellationToken);
            await sink.WriteAsync(sample, actual, TestContext.Current.CancellationToken);
            await sink.CompleteAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(actual.Pixels.ToArray(), ReadPng(File.ReadAllBytes(path)));
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task CoordinatorPreflightAndPngUseTheSameTransparentCaptureContract()
    {
        var source = Frame();
        var transparent = new OriginalFrameScene(source.Surface, options: source.Options! with { AlphaOutput = FrameAlphaOutput.LegacyMax });
        var outline = new OriginalOutlineData(source.Surface.Snapshot.Vertices.ToArray().Select(v =>
            new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 0, 0)), [new(0, Vector4.Zero, false)]);
        var layout = new SceneCompositionEditor();
        layout.Add("static test pattern", "fixture.pmx", ModelRole.Prop, new(source.Surface, outline,
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, -5), 30, 1)));
        var coordinator = new ExportCoordinator(token => ValueTask.FromResult(new SceneAnimationSession(layout.Objects, [],
            _ => throw new InvalidOperationException("Static fixture requires no physics"), cancellationToken: token)),
            (request, _) => ValueTask.FromResult<IViewRenderer>(new TransparentExportRenderer(new(request), transparent)));
        string directory = Path.Combine(Path.GetTempPath(), "mda-alpha-diffusion-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); string path = Path.Combine(directory, "coordinator.png");
        await coordinator.RunAsync(new(new(97, 73, new(30), 0, 0), DiffusionQuality()), new PngFrameSink(path),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ExportTaskState.Completed, coordinator.State);
        using var direct = new D3D12FrameSession();
        Assert.Equal(direct.Capture(source, 97, 73, diffusion: new(true, .7f, .01f)).Rgba, ReadPng(File.ReadAllBytes(path)));
    }

    // Static scene owner intentionally strips source Options. This test-only host
    // selects the authored transparent frame consistently at both real renderer
    // boundaries; the coordinator, preflight, GPU renderer and PNG sink are real.
    private sealed class TransparentExportRenderer(D3D12ViewRenderer renderer, OriginalFrameScene scene)
        : IViewRenderer, IViewSceneInputPreflight
    {
        public ViewRendererCapabilities Capabilities => renderer.Capabilities;
        public void ValidateSceneInputs(PreviewFrame frame) => renderer.ValidateSceneInputs(frame with { Scene = scene });
        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
            => renderer.CaptureAsync(frame with { Scene = scene }, cancellationToken);
        public ValueTask DisposeAsync() => renderer.DisposeAsync();
    }
    private static ViewQualityOptions DiffusionQuality() => new(Diffusion: new(true, .7f, .01f));

    private static void AssertCoverage(byte[] before, byte[] after)
    {
        for (int p = 0; p < before.Length; p += 4)
        {
            Assert.Equal(before[p + 3], after[p + 3]);
            if (after[p + 3] == 0 && before[p] == 0 && before[p + 1] == 0 && before[p + 2] == 0)
                Assert.Equal(new byte[3], after.AsSpan(p, 3).ToArray());
        }
    }
    private static byte[] ReadPng(byte[] png)
    {
        int width = 0, height = 0; using var compressed = new MemoryStream();
        for (int p = 8; p < png.Length;)
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p));
            string type = System.Text.Encoding.ASCII.GetString(png, p + 4, 4);
            if (type == "IHDR") { width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p + 8)); height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p + 12)); }
            if (type == "IDAT") compressed.Write(png.AsSpan(p + 8, count));
            p += count + 12;
        }
        compressed.Position = 0; using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var raw = new MemoryStream(); zlib.CopyTo(raw);
        byte[] scanlines = raw.ToArray(), result = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            Assert.Equal(0, scanlines[y * (width * 4 + 1)]);
            scanlines.AsSpan(y * (width * 4 + 1) + 1, width * 4).CopyTo(result.AsSpan(y * width * 4));
        }
        return result;
    }
    internal static OriginalFrameScene Frame(int samples = 1, bool smaa = false, Vector4? color = null,
        ModernV2LightingFeedbackOptions? feedback = null)
    {
        var quad = D3D12MeshTests.Quad();
        byte[] pattern = new byte[8 * 8 * 4];
        for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++)
        {
            int p = (y * 8 + x) * 4;
            pattern[p] = (byte)(25 + x * 25); pattern[p + 1] = (byte)(35 + y * 20);
            pattern[p + 2] = (byte)((x + y) % 2 == 0 ? 210 : 40);
            pattern[p + 3] = (byte)((x is 3 or 4 && y is 3 or 4) ? 0 : (x % 2 == 0 ? 128 : 255));
        }
        var scene = new SceneSnapshot(quad.Vertices, quad.Indices,
            [new("explicit alpha test", 0, 6, color ?? Vector4.One, Vector3.Zero, Vector3.Zero, 1, color is null ? 0 : -1, AlphaCutoff: 0)],
            color is null ? [new("coverage holes", 8, 8, pattern)] : [], camera: quad.Camera, lightDirection: -Vector3.UnitZ);
        return new(new(scene, [new(Vector3.One, DoubleSided: true)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, false, false, BackgroundColor: Vector4.Zero,
                AlphaOutput: FrameAlphaOutput.Straight, SpatialSamples: samples,
                Antialiasing: smaa ? FrameAntialiasing.Smaa1X : FrameAntialiasing.Off)
            {
                ModernV2 = new ModernV2Options(ExposureEv: -1.5f, ToneMapping: ModernV2ToneMappingMode.None,
                    Shadow: new ModernV2ShadowOptions(EnableContactShadow: false), LightingFeedback: feedback)
            });
    }
}
