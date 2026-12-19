// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;
using Role = Yukiori.Core.MaterialSemanticRole;

namespace Mda.Integration.Tests;

public sealed partial class ModernV2DirectionCGpuTests
{
    // Isolate linear scene lighting from exposure, post AA and ambient floor effects.
    private static OriginalFrameScene LightingScene(OriginalFrameScene frame,
        IEnumerable<OriginalFrameMaterialFlags> flags, NativeSceneLight[]? lamps = null,
        ModernV2LightingFeedbackOptions? feedback = null)
    {
        var core = frame.Options!.ModernV2!;
        return new(frame.Surface, options: frame.Options with
        {
            ModernV2 = core with { ToneMapping = ModernV2ToneMappingMode.None, LightingFeedback = feedback ?? core.LightingFeedback }
        }, materials: flags, lighting: new SceneLightingSnapshot(lamps ?? [], settings: new(EnvironmentStrength: 0)));
    }

    private static NativeSceneLight WhitePoint(Vector3 position, float intensity)
        => new(Guid.NewGuid(), "Point", SceneLightKind.Point, position, Quaternion.Identity, Vector3.One,
            intensity, 10f, CastShadows: false);

    private static NativeSceneLight WhiteSun(float intensity)
        => new(Guid.NewGuid(), "Sun", SceneLightKind.Directional, Vector3.Zero,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.One, intensity, 30f, CastShadows: false);

    private static OriginalFrameScene WithQuadRamp(OriginalFrameScene frame, SceneToonRampMetadata ramp)
    {
        var source = frame.Surface.Snapshot;
        var mesh = new SceneSnapshot(source.Vertices.ToArray(), source.Indices.ToArray(),
            [source.Materials[0] with { ToonRamp = ramp }], camera: source.Camera, lightDirection: source.LightDirection);
        return new OriginalFrameScene(new(mesh, frame.Surface.Materials, frame.Surface.Profile),
            options: frame.Options, materials: frame.Materials);
    }

    [Fact]
    public void CommonSkin_BackLightKeepsShouldersCloserToTheFaceThanTheUnclassifiedBody()
    {
        using var session = new D3D12FrameSession();
        var preset = new SceneToonRampMetadata(SceneToonSourceKind.CommonPreset, CommonToonIndex: 1);
        double Capture(Role role, Vector3 light)
        {
            var frame = CreateQuadScene([GrayQuad("Part", role, 1f)], light, new(0.602f), charSpecularIblStrength: 0f);
            var scene = WithQuadRamp(frame, preset);
            return Luma(SampleQuadCenter(CaptureChecked(session, LightingScene(scene, frame.Materials)), 0, 1));
        }

        double face = Capture(Role.Face, Vector3.UnitZ);
        double skin = Capture(Role.Skin, Vector3.UnitZ);
        double body = Capture(Role.Body, Vector3.UnitZ);
        Assert.True(Math.Abs(skin - face) < Math.Abs(skin - body), $"face={face}, skin={skin}, body={body}");
        Assert.True(skin < Capture(Role.Skin, -Vector3.UnitZ));
    }

    [Fact]
    public void CommonHair_ShadowRespondsToOrientationEvenWithoutSpecular()
    {
        using var session = new D3D12FrameSession();
        var preset = new SceneToonRampMetadata(SceneToonSourceKind.CommonPreset, CommonToonIndex: 0);
        double Capture(Vector3 light)
        {
            var frame = CreateQuadScene([GrayQuad("Hair", Role.Hair, 1f)], light, new(0.602f), charSpecularIblStrength: 0f);
            var scene = WithQuadRamp(frame, preset);
            var feedback = frame.Options!.ModernV2!.EffectiveLightingFeedback with
            {
                HairAnisotropicSpecularStrength = 0, RimStrength = 0
            };
            return Luma(SampleQuadCenter(CaptureChecked(session,
                LightingScene(scene, frame.Materials, feedback: feedback)), 0, 1));
        }

        // Both normals sample the same unlit texel in the procedural ramp.
        double away = Capture(Vector3.UnitZ);
        double grazing = Capture(Vector3.Normalize(new Vector3(1, 0, 0.4f)));
        Assert.True(grazing > away, $"away={away}, grazing={grazing}");
        Assert.True(grazing < Capture(-Vector3.UnitZ));
    }

    [Fact]
    public void SharedToon_OnlySynthesizedBandsFollowMaterialResponse()
    {
        using var session = new D3D12FrameSession();
        double Capture(SceneToonRampMetadata ramp, Vector3 light, float response)
        {
            var frame = CreateQuadScene([GrayQuad("Cloth", Role.Cloth, 1f)], light,
                new(0.602f), charSpecularIblStrength: 0f);
            var scene = WithQuadRamp(frame, ramp);
            var feedback = frame.Options!.ModernV2!.EffectiveLightingFeedback with { SurfaceResponse = response };
            return Luma(SampleQuadCenter(CaptureChecked(session,
                LightingScene(scene, frame.Materials, feedback: feedback)), 0, 1));
        }

        // Hold the image bytes constant. A bitmap in the same slot is authored,
        // even when it happens to reproduce the built-in flat preset exactly.
        var generated = new SceneToonRampMetadata(SceneToonSourceKind.CommonPreset, CommonToonIndex: 9);
        var texture = generated.ResolveTexture()!;
        var bitmap = new SceneTexture("ramp", texture.Width, texture.Height, texture.Rgba);
        var shared = generated with { Texture = bitmap };
        var separate = new SceneToonRampMetadata(SceneToonSourceKind.AuthoredSeparate, Texture: bitmap);
        Assert.Equal(Capture(shared, Vector3.UnitZ, 1), Capture(separate, Vector3.UnitZ, 1));
        Assert.Equal(Capture(shared, Vector3.UnitZ, 0), Capture(generated, Vector3.UnitZ, 0));
        Assert.Equal(Capture(shared, -Vector3.UnitZ, 1), Capture(generated, -Vector3.UnitZ, 1));
        Assert.True(Capture(generated, Vector3.UnitZ, 1) < Capture(shared, Vector3.UnitZ, 1));
    }

    [Fact]
    public void DarkCloth_OnlyAutomaticShadingCanBroadenTheReflection()
    {
        using var session = new D3D12FrameSession();
        var common = new SceneToonRampMetadata(SceneToonSourceKind.CommonPreset, CommonToonIndex: 9);
        var texture = common.ResolveTexture()!;
        var authored = common with { Texture = new SceneTexture("ramp", texture.Width, texture.Height, texture.Rgba) };
        double Capture(float albedo, float gain, SceneToonRampMetadata ramp)
        {
            // At normal incidence both the authored and synthesized ramps have
            // the same white endpoint, so only the textile lobe can differ.
            var frame = CreateQuadScene(
                [new("Cloth", Role.Cloth, new(albedo, albedo, albedo, 1), Vector3.Zero, 5)],
                -Vector3.UnitZ, new(0.602f), charSpecularIblStrength: gain);
            var scene = WithQuadRamp(frame, ramp);
            return Luma(SampleQuadCenter(CaptureChecked(session, LightingScene(scene, frame.Materials)), 0, 1));
        }

        Assert.Equal(Capture(0.02f, 0, authored), Capture(0.02f, 0, common));
        Assert.Equal(Capture(0.8f, 1, authored), Capture(0.8f, 1, common));
        Assert.True(Capture(0.02f, 1, common) > Capture(0.02f, 1, authored));
    }

    [Fact]
    public void ExplicitToonThreshold_PreservesTheLitEndpointWithSurfaceFeedback()
    {
        using var session = new D3D12FrameSession();
        // Half Lambert = 0.3, above the explicit upper edge of 0.25.
        var frame = CreateQuadScene([GrayQuad("Cloth", Role.Cloth, 1f)],
            new(MathF.Sqrt(0.84f), 0, 0.4f), new(0.602f), charSpecularIblStrength: 0f);
        var flags = frame.Materials[0] with { CharacterToonResponse = new(0.2f, 0.1f) };
        var feedback = frame.Options!.ModernV2!.EffectiveLightingFeedback;
        var styled = CaptureChecked(session, LightingScene(frame, [flags]));
        var reference = CaptureChecked(session, LightingScene(frame, [flags], feedback: feedback with { SurfaceResponse = 0f }));
        var shadow = CaptureChecked(session, LightingScene(frame, [flags with { CharacterToonResponse = new(0.5f, 0.1f) }]));
        Assert.Equal(reference.Rgba, styled.Rgba);
        Assert.True(Luma(SampleQuadCenter(styled, 0, 1)) > Luma(SampleQuadCenter(shadow, 0, 1)) + 10);
    }

    [Theory]
    [InlineData(Role.Eye, true)]
    [InlineData(Role.Cloth, true)]
    [InlineData(Role.Cloth, false)]
    public void RoomLight_FadingOutCannotSwitchTheDirectionalKey(Role role, bool protect)
    {
        using var session = new D3D12FrameSession();
        var frame = CreateQuadScene([GrayQuad(role.ToString(), role), GrayQuad("Room", Role.Stage)],
            -Vector3.UnitZ, new(0.25f));
        OriginalFrameMaterialFlags[] flags =
        [
            frame.Materials[0] with { PreserveDirectLightPalette = protect },
            frame.Materials[1] with { PhysicalStage = true, UseSceneLighting = true },
        ];
        var sun = WhiteSun(1.8f);
        var point = WhitePoint(new(-1.2f, 0, -1f), 3f);
        byte[] Pixel(params NativeSceneLight[] lamps)
            => SampleQuadCenter(CaptureChecked(session, LightingScene(frame, flags, lamps)), 0, 2);

        // Either side of the indirect falloff boundary sqrt(5) * range. Both are
        // outside the light's direct reach, and the directional lamp is unchanged.
        var directional = Pixel(sun);
        foreach (float z in new[] { -22.37f, -22.36f })
        {
            var far = point with { Position = new(-1.2f, 0, z) };
            Assert.Equal(Pixel(), Pixel(far));
            Assert.Equal(directional, Pixel(sun, far));
        }
        if (role == Role.Eye)
        {
            Assert.Equal(Pixel(), Pixel(point));
            flags[0] = flags[0] with { PreserveDirectLightPalette = false };
            Assert.True(Luma(Pixel(point)) > Luma(Pixel()) + 20);
        }
    }

    [Fact]
    public void SilkHighlight_FollowsTheUvAxisAcrossTheWorldUpThreshold()
    {
        using var session = new D3D12FrameSession();
        byte[] Sample(float y, bool rotateUv = false)
        {
            var frame = CreateQuadScene([GrayQuad("Silk", Role.Cloth, 1f)], new(0.062136946f, 0.587342062f, 0.80695f),
                new(0.1f), normal: new(0, y, -MathF.Sqrt(1 - y * y)));
            if (rotateUv)
            {
                var mesh = frame.Surface.Snapshot;
                var vertices = mesh.Vertices.ToArray();
                for (int i = 0; i < vertices.Length; i++)
                {
                    var uv = vertices[i].Uv;
                    vertices[i] = vertices[i] with { Uv = new(uv.Y, uv.X) };
                }
                var rotated = new SceneSnapshot(vertices, mesh.Indices.ToArray(), mesh.Materials,
                    camera: mesh.Camera, lightDirection: mesh.LightDirection);
                frame = new OriginalFrameScene(new(rotated, frame.Surface.Materials, frame.Surface.Profile),
                    options: frame.Options, materials: frame.Materials);
            }
            return SampleQuadCenter(CaptureChecked(session, LightingScene(frame, frame.Materials)), 0, 1);
        }

        var before = Sample(0.94999f);
        var after = Sample(0.95001f);
        Assert.InRange(MaxRgbDelta(before, after), 0, 1);
        Assert.True(MaxRgbDelta(before, Sample(0.94999f, rotateUv: true)) > 20);
    }

    [Fact]
    public void AmbientTint_DoesNotChangeWhiteDirectLightingWithoutAnEnvironment()
    {
        using var session = new D3D12FrameSession();
        var frame = CreateQuadScene([GrayQuad("Stage", Role.Stage), GrayQuad("Leather", Role.Cloth)],
            -Vector3.UnitZ, Vector3.Zero);
        var sun = WhiteSun(0.8f);
        var flags = frame.Materials.ToArray();
        flags[0] = flags[0] with { UseSceneLighting = true, PhysicalStage = true };
        RenderedFrame Capture(float tint) => CaptureChecked(session,
            LightingScene(frame, flags, [sun], new(ChromaticAmbientTintStrength: tint)));
        var zero = Capture(0f);
        Assert.True(SampleQuadCenter(zero, 0, 2)[0] > 50);
        foreach (float tint in new[] { 0.1f, 0.25f, 0.45f, 0.9f })
            Assert.Equal(zero.Rgba, Capture(tint).Rgba);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    public void BlackSky_ReflectionGainCannotChangeDirectMetalLighting(float response)
    {
        using var session = new D3D12FrameSession();
        // Keep the frontal glint below the clipping point with tone mapping disabled.
        var frame = CreateQuadScene([GrayQuad("Metal", Role.Metal, 1f)],
            -Vector3.UnitZ, new(0.02f));
        var sky = CreateRedBlueSky(0f) with
        {
            EnvironmentId = "black",
            ProceduralHlslSource = "float3 MdaSampleProceduralSky(float3 d) { return 0.0; }",
        };
        RenderedFrame Capture(float gain, float blend)
        {
            var feedback = new ModernV2LightingFeedbackOptions { CharacterSpecularIblStrength = gain, SurfaceResponse = blend };
            return CaptureChecked(session, LightingScene(frame, frame.Materials, feedback: feedback), sky);
        }

        var reference = Capture(0f, response);
        Assert.Equal(reference.Rgba, Capture(1f, response).Rgba);
        var neutral = SampleQuadCenter(reference, 0, 1);
        var styled = SampleQuadCenter(Capture(0f, 1f), 0, 1);
        Assert.InRange(styled[0], 1, 254);
        Assert.True(MaxRgbDelta(neutral, styled) > 5, $"Metal response={response}: {neutral[0]} vs full {styled[0]}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PluginRimWeight_MasksPrimaryAndLocalRims(bool local)
    {
        using var session = new D3D12FrameSession();
        Vector3 grazing = new(MathF.Sqrt(0.99f), 0, -0.1f);
        var frame = CreateQuadScene([GrayQuad("Cloth", Role.Cloth, 1f)], grazing,
            local ? Vector3.Zero : new(0.3f), normal: grazing);
        NativeSceneLight[] lamps = local ? [WhitePoint(grazing, 1f)] : [];
        byte[] Pixel(float mask, float strength)
        {
            session.ModernV2PluginStyles = new RoleOverrideStyle(new(Overrides: new(RimMaskWeight: mask)), Role.Cloth);
            var scene = LightingScene(frame, frame.Materials, lamps, new(RimStrength: strength));
            return SampleQuadCenter(CaptureChecked(session, scene), 0, 1);
        }

        var off = Pixel(1, 0);
        Assert.Equal(off, Pixel(0, 1));
        double partial = Luma(Pixel(0.5f, 1));
        Assert.True(Luma(off) < partial && partial < Luma(Pixel(1, 1)));
    }

    [Theory]
    [InlineData("floor", Role.Stage)]
    [InlineData("Metal", Role.Metal)]
    public void ExplicitSkyAssignment_OverridesSurfaceSemantics(string name, Role role)
    {
        using var session = new D3D12FrameSession();
        var frame = CreateQuadScene([GrayQuad(name, role)], Vector3.UnitZ, new(0.03f));
        var scene = LightingScene(frame, frame.Materials);
        var sky = new D3D12SkyEnvironmentDescriptor(true, "role", D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return float3(0.02, 1, 0.02); }",
            AllowCharacterDiffuseAmbient: false, RenderBackground: false, MaterialRoles: [D3D12SkyMaterialRole.Character]);
        var environment = sky with { MaterialRoles = [D3D12SkyMaterialRole.Environment] };
        var off = CaptureChecked(session, scene);
        Assert.Equal(off.Rgba, CaptureChecked(session, scene, sky).Rgba);
        var lit = CaptureChecked(session, scene, environment);
        var pixel = SampleQuadCenter(lit, 0, 1);
        Assert.True(pixel[1] > pixel[0] + 20);
        Assert.Equal(lit.Rgba, CaptureChecked(session, scene, environment with { AllowCharacterDiffuseAmbient = true }).Rgba);
    }

    [Theory]
    [InlineData("Gem", Role.Body)]
    [InlineData("Cloth", Role.Cloth)]
    public void MultiplySphere_MasksGeneratedHighlightsPerChannelWithoutChangingCoverage(string name, Role role)
    {
        using var session = new D3D12FrameSession();
        // A black dielectric still has a reflection. Only the authored sphere mask removes it.
        var source = CreateQuadScene([new(name, role, new(0f, 0f, 0f, 1f), Vector3.Zero, 16f)],
            -Vector3.UnitZ, new(0.35f));
        var mesh = source.Surface.Snapshot;
        var snapshot = new SceneSnapshot(mesh.Vertices.ToArray(), mesh.Indices.ToArray(), mesh.Materials,
            textures: [new("red-mask", 1, 1, [255, 0, 0, 0])], camera: mesh.Camera, lightDirection: mesh.LightDirection);
        var binding = source.Surface.Materials[0] with { SphereTexture = 0, SphereMode = OriginalSphereMode.Multiply };
        var masked = new OriginalFrameScene(new(snapshot, [binding], source.Surface.Profile),
            options: source.Options, materials: source.Materials);

        var original = SampleQuadCenter(CaptureChecked(session, source), 0, 1);
        var filtered = SampleQuadCenter(CaptureChecked(session, masked), 0, 1);
        TestContext.Current.TestOutputHelper?.WriteLine($"Reflection {string.Join(",", original)} masked {string.Join(",", filtered)}");
        Assert.True(original[0] > 0 && original[1] > 0 && original[2] > 0);
        Assert.Equal(new byte[] { original[0], 0, 0, 255 }, filtered);
    }

    [Fact]
    public void MetalSkyGain_RemainsAdjustableAtPartialSurfaceResponse()
    {
        using var session = new D3D12FrameSession();
        var frame = CreateQuadScene([GrayQuad("Metal", Role.Metal)], Vector3.UnitZ, new(0.02f));
        var sky = CreateRedBlueSky(0f);
        byte Red(float gain)
        {
            var feedback = new ModernV2LightingFeedbackOptions { CharacterSpecularIblStrength = gain, SurfaceResponse = 0.5f };
            return SampleQuadCenter(CaptureChecked(session, LightingScene(frame, frame.Materials, feedback: feedback), sky), 0, 1)[0];
        }

        var samples = new[] { Red(0f), Red(0.5f), Red(0.75f), Red(1f) };
        TestContext.Current.TestOutputHelper?.WriteLine($"Metal red by gain {string.Join(",", samples)}");
        for (int i = 1; i < samples.Length; ++i)
            Assert.True(samples[i] > samples[i - 1], $"Metal red by gain {string.Join(",", samples)}");
    }

    [Fact]
    public void HairCrown_OnlyFollowsItsOwnHead()
    {
        using var session = new D3D12FrameSession();
        var frame = CreateQuadScene([GrayQuad("Hair", Role.Hair), GrayQuad("Face", Role.Face)],
            -Vector3.UnitZ, new(0.3f), charSpecularIblStrength: 0f);
        var hairId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        RenderedFrame Capture(float faceY, Guid faceId)
        {
            var mesh = frame.Surface.Snapshot;
            var vertices = mesh.Vertices.ToArray();
            for (int i = 4; i < vertices.Length; i++)
                vertices[i] = vertices[i] with { Position = vertices[i].Position + new Vector3(-2.4f, faceY, 100f) };
            var posed = new SceneSnapshot(vertices, mesh.Indices.ToArray(), mesh.Materials,
                camera: mesh.Camera, lightDirection: mesh.LightDirection);
            var flags = new[]
            {
                frame.Materials[0] with { LightReceiverObjectId = hairId },
                frame.Materials[1] with { LightReceiverObjectId = faceId },
            };
            var scene = new OriginalFrameScene(new(posed, frame.Surface.Materials, frame.Surface.Profile),
                options: frame.Options, materials: flags);
            return CaptureChecked(session, scene);
        }

        // The face is outside the frustum. Its position can only affect the crown of its own character.
        var upper = Capture(-40f, hairId);
        var lower = Capture(40f, hairId);
        Assert.True(LumaDelta(SampleQuadCenter(lower, 0, 2), SampleQuadCenter(upper, 0, 2)) > 10);
        Assert.Equal(Capture(-40f, otherId).Rgba, Capture(40f, otherId).Rgba);
    }

    [Fact]
    public void NativeLeatherHighlight_RespondsToAuthoredRoughnessOffPeak()
    {
        using var session = new D3D12FrameSession();
        var lamp = WhitePoint(new(0.25f, 0, -0.96824586f), 0.5f);
        double Sample(float shininess)
        {
            var frame = CreateQuadScene([GrayQuad("Leather", Role.Cloth, shininess)], -Vector3.UnitZ, Vector3.Zero,
                charSpecularIblStrength: 0f);
            var image = CaptureChecked(session, LightingScene(frame, frame.Materials, [lamp]));
            return Luma(SampleQuadCenter(image, 0, 1));
        }
        // Narrowing the lobe moves energy away from this off-axis sample.
        Assert.True(Sample(10f) > Sample(500f));
    }
}
