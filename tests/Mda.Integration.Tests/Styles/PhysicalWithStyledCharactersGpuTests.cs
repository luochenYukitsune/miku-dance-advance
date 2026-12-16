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

[Trait("Category", "Gpu")]
public sealed class PhysicalWithStyledCharactersGpuTests
{
    private const int Width = 129, Height = 97;
    private const PathTracingShadingMode Mixed = PathTracingShadingMode.PhysicalWithStyledCharacters;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FaceUsesTheSelectedStarRailMaskAndTheStageUsesPhysical(bool hardware)
    {
        using var session = new D3D12FrameSession();
        RequireBackend(session, hardware);
        var frame = MarkCharacter(D3D12FaceSdfTests.Fixture(), 0);
        D3D12SurfaceStyleMap Face(Vector3 right)
        {
            var mask = T8cTestHelpers.FaceSdfBinding("star-rail", 0, forward: -Vector3.UnitZ,
                right: right, transition: 1, offset: 1);
            return T8cTestHelpers.CreateDirectMap(["star-rail", "mmd"],
                [T8cTestHelpers.MaterialWithBinding("star-rail", mask, D3D12CharacterMaterialRole.Face, 1, 1), new()]);
        }
        var physical = session.Capture(Trace(frame, PathTracingShadingMode.Physical, hardware), Width, Height);
        var mixed = Trace(frame, Mixed, hardware);
        var face = new Vector3(0, .55f, 0);
        var stage = new Vector3(0, -.55f, 0);
        var faceColors = new List<byte[]>();
        foreach (var right in new[] { Vector3.UnitX, -Vector3.UnitX })
        {
            var styles = Face(right);
            var forward = session.Capture(frame, Width, Height, surfaceStyles: styles);
            var result = session.Capture(mixed, Width, Height, surfaceStyles: styles);
            Assert.Contains(session.LastRecordings, record => record.Channel == "path-tracing:styled-surfaces");
            Assert.Equal(Mixed, session.PathTracingStatistics!.ShadingMode);
            Assert.Equal(hardware, session.PathTracingStatistics.UsedHardwareRayTracing);
            Assert.Equal(Pixel(forward, frame, face), Pixel(result, frame, face));
            Assert.Equal(Pixel(physical, frame, stage), Pixel(result, frame, stage));
            Assert.NotEqual(Pixel(forward, frame, stage), Pixel(result, frame, stage));
            faceColors.Add(Pixel(result, frame, face));
        }
        Assert.True(Math.Abs(faceColors[0][0] - faceColors[1][0]) > 80,
            "Reversing the face SDF basis must switch the character between the two authored color plateaus.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForegroundDepthRespectsBothRolesAndCharactersCastPhysicalShadows(bool hardware)
    {
        using var session = new D3D12FrameSession();
        RequireBackend(session, hardware);
        var source = D3D12ClusteredAndPathTracingGpuTests.CreateLitBoxScene(withOccluder: true);
        var backdrop = MarkCharacter(source, 0);
        var foreground = MarkCharacter(source, 2);
        var physical = session.Capture(Trace(source, PathTracingShadingMode.Physical, hardware), Width, Height);
        var rasterBack = session.Capture(backdrop, Width, Height);
        var mixedBack = session.Capture(Trace(backdrop, Mixed, hardware), Width, Height);
        var rasterFront = session.Capture(foreground, Width, Height);
        var mixedFront = session.Capture(Trace(foreground, Mixed, hardware), Width, Height);
        var blocker = new Vector3(0, 1.5f, .2f);
        var shadow = new Vector3(0, 0, 2);
        Assert.Equal(Pixel(physical, source, blocker), Pixel(mixedBack, source, blocker));
        Assert.Equal(Pixel(rasterBack, source, shadow), Pixel(mixedBack, source, shadow));
        Assert.Equal(Pixel(rasterFront, source, blocker), Pixel(mixedFront, source, blocker));
        Assert.NotEqual(Pixel(mixedBack, source, blocker), Pixel(mixedFront, source, blocker));
        var shadowed = Pixel(mixedFront, source, shadow);
        Assert.Equal(Pixel(physical, source, shadow), shadowed);
        var empty = MarkCharacter(D3D12ClusteredAndPathTracingGpuTests.CreateLitBoxScene(), -1);
        var lit = session.Capture(Trace(empty, Mixed, hardware), Width, Height);
        Assert.DoesNotContain(session.LastRecordings, record => record.Channel == "path-tracing:styled-surfaces");
        Assert.True(Pixel(lit, empty, shadow).Take(3).Sum(channel => (int)channel)
            > shadowed.Take(3).Sum(channel => (int)channel) + 10,
            "The styled foreground object must cast a shadow on the physical backdrop.");
    }

    [Theory]
    [InlineData("mmd", RenderPipelineMode.PathTracing)]
    [InlineData("star-rail", RenderPipelineMode.PathTracing)]
    [InlineData("mmd", RenderPipelineMode.ModernV2)]
    public void AutomaticStageLightFollowsOcclusionAndProtectsCharacterMaterials(string styleId, RenderPipelineMode pipeline)
    {
        using var session = new D3D12FrameSession();
        if (pipeline == RenderPipelineMode.PathTracing) RequireBackend(session, hardware: false);
        var fixture = MarkCharacter(D3D12NativeLightTests.Fixture(), 0);
        var surface = new OriginalStyleScene(fixture.Surface.Snapshot, fixture.Surface.Materials,
            fixture.Surface.Profile with { LightAmbient = Vector3.Zero });
        var stage = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var lamp = D3D12NativeLightTests.Light(SceneLightKind.Spot) with { Color = Vector3.One };

        int Red(SceneLightReceiverMode mode, bool shadows, D3D12CharacterMaterialRole role, Guid selected)
        {
            var light = lamp with { Receivers = new(mode, [selected]), CastShadows = shadows };
            var frame = new OriginalFrameScene(surface, options: fixture.Options! with { PipelineMode = pipeline },
                materials: fixture.Materials.Select((m, i) => m with { LightReceiverObjectId = i == 0 ? actor : stage }),
                lighting: new SceneLightingSnapshot([light]));
            if (pipeline == RenderPipelineMode.PathTracing) frame = Trace(frame, Mixed, hardware: false);
            var styles = T8cTestHelpers.CreateDirectMap([styleId, "mmd"], [new(Role: role), new()]);
            return Pixel(session.Capture(frame, Width, Height, surfaceStyles: styles), frame, Vector3.Zero)[0];
        }

        var body = D3D12CharacterMaterialRole.Body;
        var auto = SceneLightReceiverMode.StageAndCharacters;
        int excluded = Red(SceneLightReceiverMode.Include, false, body, stage);
        int lit = Red(auto, false, body, stage);
        int face = Red(auto, false, D3D12CharacterMaterialRole.Face, stage)
            - Red(SceneLightReceiverMode.Include, false, D3D12CharacterMaterialRole.Face, stage);
        Assert.True(lit > excluded && face < lit - excluded, $"excluded={excluded}, body={lit}, face increment={face}");
        Assert.Equal(excluded, Red(auto, true, body, stage));
        Assert.Equal(Red(SceneLightReceiverMode.Include, false, D3D12CharacterMaterialRole.Eye, stage),
            Red(auto, false, D3D12CharacterMaterialRole.Eye, stage));
        Assert.Equal(Red(SceneLightReceiverMode.Include, false, body, actor), Red(auto, false, body, actor));
    }

    private static void RequireBackend(D3D12FrameSession session, bool hardware)
    {
        var capabilities = session.QueryRayGiCapabilities();
        if (!(hardware ? capabilities.HardwareAvailable : capabilities.SoftwareAvailable))
            Assert.Skip(capabilities.UnavailableReason ?? "Requested path-tracing backend unavailable.");
    }

    private static OriginalFrameScene MarkCharacter(OriginalFrameScene source, int index) =>
        new(source.Surface, options: source.Options, lighting: source.Lighting,
            materials: source.Materials.Select((flags, i) => flags with
            {
                PreserveDirectLightPalette = i == index,
                PhysicalStage = i != index
            }));

    private static OriginalFrameScene Trace(OriginalFrameScene frame, PathTracingShadingMode mode, bool hardware) =>
        new(frame.Surface, options: frame.Options! with
        {
            PipelineMode = RenderPipelineMode.PathTracing,
            PathTracing = new(mode, SamplesPerFrame: 4, MaxBounces: 4, ProgressiveAccumulation: false,
                Denoiser: RayGiDenoiser.Off, UseHardwareRayTracing: hardware)
        }, materials: frame.Materials, lighting: frame.Lighting);

    private static byte[] Pixel(RenderedFrame image, OriginalFrameScene frame, Vector3 point)
    {
        var clip = Vector4.Transform(new Vector4(point, 1), frame.Surface.Snapshot.Camera.ViewProjection(Width, Height));
        int x = (int)((.5f + .5f * clip.X / clip.W) * Width);
        int y = (int)((.5f - .5f * clip.Y / clip.W) * Height);
        return image.Rgba.AsSpan((y * Width + x) * 4, 4).ToArray();
    }
}
