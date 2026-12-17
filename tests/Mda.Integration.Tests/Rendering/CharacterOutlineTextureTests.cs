// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>Actual modern hull fragments: atlas colour, alpha holes, secondary mask and alpha output.</summary>
[Trait("Category", "Gpu")]
public sealed class CharacterOutlineTextureTests
{
    private const int Width = 257, Height = 191;
    private static readonly Vector4 Explicit = new(1, 0, 1, 1);

    [Fact]
    public void TransparentTextureStripeDoesNotBecomeAnOpaqueHullAndNullRestoresSourceBytes()
    {
        using var session = new D3D12FrameSession();
        var source = Sheet(new("cutout", 3, 1, [255, 0, 0, 255, 0, 255, 0, 0, 0, 0, 255, 255]), null);
        var baseline = session.Capture(source, Width, Height);
        var modern = WithStyle(source, new(1, Explicit));
        var image = session.Capture(modern, Width, Height);
        Assert.Equal(new byte[4], Pixel(image, Width / 2, Height / 2));
        Assert.Equal(new byte[] { 255, 0, 255, 255 }, Pixel(image, 100, Height / 2));
        Assert.Equal(new byte[] { 255, 0, 255, 255 }, Pixel(image, 156, Height / 2));
        Assert.NotEqual(baseline.Rgba, image.Rgba);
        Assert.Equal(baseline.Rgba, session.Capture(WithStyle(modern, null), Width, Height).Rgba);
        long reads = session.Runtime.Readbacks;
        using var rendered = session.Render(modern, Width, Height);
        Assert.Equal(0, rendered.Statistics.ReadbackCount);
        Assert.Equal(reads, session.Runtime.Readbacks);
    }

    [Fact]
    public void AutomaticOutlineUsesEachFragmentTextureHueInsteadOfOneMaterialAverage()
    {
        using var session = new D3D12FrameSession();
        var baseSheet = Sheet(new("atlas", 2, 1, [255, 32, 0, 255, 0, 32, 255, 255]), null, outlineColor: new(0, 0, 0, 1));
        var frame = WithStyle(baseSheet, new(1));
        var image = session.Capture(frame, Width, Height);
        var first = Pixel(image, 100, Height / 2); var second = Pixel(image, 156, Height / 2);
        Assert.True(first[0] > first[2] + 45 || first[2] > first[0] + 45);
        Assert.Equal(first[0], second[2]); Assert.Equal(first[2], second[0]);
        Assert.Equal(first[1], second[1]); Assert.Equal(255, first[3]); Assert.Equal(255, second[3]);
        Assert.InRange(Math.Max(first[0], first[2]), 55, 58);
        var explicitImage = session.Capture(WithStyle(frame, new(1, Explicit)), Width, Height);
        Assert.Equal(Pixel(explicitImage, 100, Height / 2), Pixel(explicitImage, 156, Height / 2));
        Assert.Equal(new byte[] { 255, 0, 255, 255 }, Pixel(explicitImage, 100, Height / 2));
    }

    [Theory]
    [InlineData(OriginalSphereMode.Multiply, false)]
    [InlineData(OriginalSphereMode.Add, false)]
    [InlineData(OriginalSphereMode.SubTexture, false)]
    [InlineData(OriginalSphereMode.SubTexture, true)]
    public void DiffuseCutoutControlsHullCoverageAndSecondaryTextureAlphaFollowsSubTextureMultiplyPolicy(OriginalSphereMode mode, bool subTextureAdditive)
    {
        using var session = new D3D12FrameSession();
        // R1.4: OutlinePass samples diffuse alpha and SubTextureMultiply secondary alpha; ordinary .sph/.spa and SubTextureAdd exclude secondary alpha.
        var cutoutDiff = new SceneTexture("diffuse-cutout", 2, 1, [255, 255, 255, 255, 255, 255, 255, 0]);
        var opaqueMask = new SceneTexture("secondary-opaque", 2, 1, [255, 255, 255, 255, 255, 255, 255, 255]);
        var cutoutFrame = WithStyle(Sheet(cutoutDiff, opaqueMask, mode, subTextureAdditive: subTextureAdditive, alphaCutoff: 0.5f), new(1, Explicit));
        var cutoutImg = session.Capture(cutoutFrame, Width, Height);
        // RH camera looking +Z maps -X (u < 0.5, opaque) to right half (x = 156) and +X (u > 0.5, alpha 0) to left half (x = 100).
        Assert.Equal(new byte[] { 255, 0, 255, 255 }, Pixel(cutoutImg, 156, Height / 2));
        Assert.Equal(new byte[4], Pixel(cutoutImg, 100, Height / 2));

        var zeroSecondary = new SceneTexture("secondary-mask", 2, 1, [255, 255, 255, 255, 255, 255, 255, 0]);
        var opaqueDiff = new SceneTexture("opaque", 1, 1, [255, 255, 255, 255]);
        var frame = WithStyle(Sheet(opaqueDiff, zeroSecondary, mode, subTextureAdditive: subTextureAdditive, alphaCutoff: 0.5f), new(1, Explicit));
        bool usesSecondaryAlpha = mode == OriginalSphereMode.SubTexture && !subTextureAdditive;
        Assert.Equal(usesSecondaryAlpha ? new byte[4] : new byte[] { 255, 0, 255, 255 },
            Pixel(session.Capture(frame, Width, Height), Width / 2, Height / 2));
        if (usesSecondaryAlpha)
        {
            var opaqueUv1 = WithStyle(Sheet(opaqueDiff, zeroSecondary, mode, subTextureAdditive: false, alphaCutoff: 0.5f, additionalUv: new(.25f, .5f)), new(1, Explicit));
            Assert.Equal(new byte[] { 255, 0, 255, 255 }, Pixel(session.Capture(opaqueUv1, Width, Height), Width / 2, Height / 2));
        }
    }

    [Fact]
    public void TranslucentMaterialOmitsHullWhileOpaqueCutoutAndExplicitColorAlphaBlendIndependently()
    {
        using var session = new D3D12FrameSession();
        // Modern V2 omits outlines on partial-alpha translucent materials (ModernV2SceneAnalyzer: !isTranslucent).
        var translucent = WithStyle(Sheet(new("half", 1, 1, [255, 255, 255, 128]), null, materialAlpha: .5f), new(1, new(1, 0, 1, .5f)));
        Assert.Equal(new byte[4], Pixel(session.Capture(translucent, Width, Height), Width / 2, Height / 2));

        // Opaque diffuse with explicit Color.W = 0.5 blends over black background (LinearToSrgb(0.5) = 188; alpha = 128).
        var opaqueHalfAlpha = WithStyle(Sheet(new("opaque", 1, 1, [255, 255, 255, 255]), null), new(1, new(1, 0, 1, .5f)));
        var pixel = Pixel(session.Capture(opaqueHalfAlpha, Width, Height), Width / 2, Height / 2);
        Assert.InRange(pixel[0], (byte)186, (byte)190); Assert.Equal(0, pixel[1]);
        Assert.Equal(pixel[0], pixel[2]); Assert.InRange(pixel[3], (byte)127, (byte)129);

        // Textureless outline-only mesh with non-null style without explicit color blends 25% darkened white surface albedo (~230 sRGB).
        var absent = WithStyle(Sheet(null, null), new(1));
        var noTexture = Pixel(session.Capture(absent, Width, Height), Width / 2, Height / 2);
        Assert.InRange(noTexture[0], (byte)228, (byte)232);
        Assert.Equal(noTexture[0], noTexture[1]); Assert.Equal(noTexture[0], noTexture[2]); Assert.Equal((byte)255, noTexture[3]);
    }

    [Fact]
    public void SubTextureHullOmitsTranslucentMaterialAndRendersOpaqueMaterial()
    {
        using var session = new D3D12FrameSession();
        var translucent = WithStyle(Sheet(new("diffuse-half", 1, 1, [255, 255, 255, 128]),
            new("sphere-half", 1, 1, [255, 255, 255, 128]), OriginalSphereMode.SubTexture), new(1, Explicit));
        Assert.Equal(new byte[4], Pixel(session.Capture(translucent, Width, Height), Width / 2, Height / 2));

        // R1.2/R1.4: SubTextureMultiply with partial secondary alpha (128) is translucent and omits its hull;
        // SubTextureAdd with opaque diffuse ignores secondary alpha, stays opaque, and renders its hull.
        var translucentSubMul = WithStyle(Sheet(new("diffuse-opaque", 1, 1, [255, 255, 255, 255]),
            new("sphere-half", 1, 1, [255, 255, 255, 128]), OriginalSphereMode.SubTexture, subTextureAdditive: false), new(1, Explicit));
        Assert.Equal(new byte[4], Pixel(session.Capture(translucentSubMul, Width, Height), Width / 2, Height / 2));

        var opaqueSubAdd = WithStyle(Sheet(new("diffuse-opaque", 1, 1, [255, 255, 255, 255]),
            new("sphere-half", 1, 1, [255, 255, 255, 128]), OriginalSphereMode.SubTexture, subTextureAdditive: true), new(1, Explicit));
        Assert.Equal(new byte[] { 255, 0, 255, 255 }, Pixel(session.Capture(opaqueSubAdd, Width, Height), Width / 2, Height / 2));
    }

    private static OriginalFrameScene Sheet(SceneTexture? diffuse, SceneTexture? sphere,
        OriginalSphereMode mode = OriginalSphereMode.None, float materialAlpha = 1,
        Vector4? outlineColor = null, float alphaCutoff = 1f / 255f, bool subTextureAdditive = false, Vector2? additionalUv = null)
    {
        var box = D3D12OriginalOutlineTests.Box();
        Vector3[] positions = [new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0)];
        var vertices = positions.Select(p => new SceneVertex(p, Vector3.UnitZ, new((p.X + 1) * .5f, (1 - p.Y) * .5f))).ToArray();
        uint[] indices = [0, 1, 2, 0, 2, 3]; // Back side: the hull renders, and the surface-only entry culls it.
        var textures = new List<SceneTexture>();
        int diffuseIndex = diffuse is null ? -1 : textures.Count;
        if (diffuse is not null) textures.Add(diffuse);
        int sphereIndex = sphere is null ? -1 : textures.Count;
        if (sphere is not null) textures.Add(sphere);
        var uv1 = additionalUv ?? new Vector2(.75f, .5f);
        var additional = mode == OriginalSphereMode.SubTexture ? new SceneAdditionalUvs(1,
            vertices.Select(_ => new SceneAdditionalUvVertex(new(uv1.X, uv1.Y, 0, 0), Vector4.Zero, Vector4.Zero, Vector4.Zero)).ToArray()) : null;
        var snapshot = new SceneSnapshot(vertices, indices,
            [new("cutout-sheet", 0, indices.Length, new(1, 1, 1, materialAlpha), Vector3.Zero, Vector3.Zero, 1, diffuseIndex, AlphaCutoff: alphaCutoff)],
            textures, camera: box.Surface.Snapshot.Camera, lightDirection: Vector3.UnitZ, additionalUvs: additional);
        var surface = new OriginalStyleScene(snapshot, [new(Vector3.One, sphereIndex, mode) { SubTextureAdditive = subTextureAdditive }], box.Surface.Profile);
        var outline = new OriginalOutlineData(vertices.Select(v => new OriginalOutlineVertex(v.Position,
            new(v.Position.X, v.Position.Y, 0), OriginalOutlineVertexMode.Expand, 1, 0)), [new(1, outlineColor ?? Vector4.One, false)]);
        var options = D3D12OriginalFrameTests.Options() with
        {
            BackgroundColor = Vector4.Zero,
            ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None),
        };
        return new(surface, outline, box.OutlineOptions, options, [new(false, false, false, SurfaceEnabled: false)]);
    }

    private static OriginalFrameScene WithStyle(OriginalFrameScene frame, CharacterOutlineStyle? style) =>
        new(frame.Surface, frame.Outline, frame.OutlineOptions, frame.Options,
            frame.Materials.Select(flags => flags with { CharacterOutlineStyle = style }));
    private static byte[] Pixel(RenderedFrame image, int x, int y) => image.Rgba.AsSpan((y * image.Width + x) * 4, 4).ToArray();
}
