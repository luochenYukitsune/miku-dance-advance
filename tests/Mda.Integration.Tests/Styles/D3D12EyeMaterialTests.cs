// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12EyeMaterialTests
{
    private const int Width = 129, Height = 97;

    [Fact]
    public void ExplicitEyeHasItsOwnCastShadowDefaultAndKeepsTheAuthoredNormalResponse()
    {
        var eye = new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Eye,
            FaceNormalShadeStrength: 0, FaceGeometricShadowStrength: 0);
        eye.Validate();
        Assert.Equal(.2f, eye.EyeGeometricShadowStrength);
        Assert.Equal(D3D12CharacterMaterialRole.Body, new D3D12CharacterMaterialStyle().Role);
        Assert.Equal(1f, new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Face).FaceGeometricShadowStrength);
        var styles = new[]
        {
            T8cTestHelpers.MmdStyleId,
            T8cTestHelpers.StarRailStyleId,
            T8cTestHelpers.WutheringStyleId,
            T8cTestHelpers.EndfieldStyleId,
        };
        var map = T8cTestHelpers.CreateDirectMap(styles, styles.Select(_ => eye));
        for (int i = 0; i < styles.Length; i++)
        {
            Assert.Equal(1f, map.EffectiveNormalShadeStrength(i));
            Assert.Equal(styles[i] == T8cTestHelpers.MmdStyleId ? 1f : .2f,
                map.EffectiveGeometricShadowStrength(i));
        }
    }

    [Theory]
    [InlineData(-.01f)]
    [InlineData(1.01f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void EyeContrastRejectsInvalidValuesEvenOnAnUnusedBody(float strength)
    {
        foreach (var role in Enum.GetValues<D3D12CharacterMaterialRole>())
        {
            var style = new D3D12CharacterMaterialStyle(role, EyeGeometricShadowStrength: strength);
            Assert.Throws<ArgumentOutOfRangeException>(style.Validate);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => Map(T8cTestHelpers.StarRailStyleId,
            new(EyeGeometricShadowStrength: strength)).Validate(Fixture()));
    }

    [Fact]
    public void FaceSdfCannotBeAccidentallyAssignedToTheEye()
    {
        var id = Guid.NewGuid();
        foreach (string styleId in T8cTestHelpers.ModernStyleIds)
        {
            var faceSdf = T8cTestHelpers.FaceSdfBinding(styleId, 0, secondaryTextureSlot: styleId is T8cTestHelpers.EndfieldStyleId ? 0 : -1,
                forward: -Vector3.UnitZ, right: Vector3.UnitX);
            var validation = T8cTestHelpers.ValidateMaterialBinding(styleId, faceSdf, D3D12CharacterMaterialRole.Eye);
            Assert.False(validation.IsValid);
            Assert.Throws<ArgumentException>(() => D3D12ViewPluginMaterialBindings.Validate(
                [new(id, 0, D3D12CharacterMaterialRole.Eye)],
                [TestStylePlugins.Bind(id, 0, faceSdf)],
                TestStylePlugins.AllViewCatalog));
        }
    }

    [Theory]
    [InlineData(T8cTestHelpers.StarRailStyleId)]
    [InlineData(T8cTestHelpers.WutheringStyleId)]
    [InlineData(T8cTestHelpers.EndfieldStyleId)]
    public void EqualityTracksOnlyConsumedEyeContrastAndUsesTheExistingHistoryContract(string family)
    {
        var eye = Map(family, new(D3D12CharacterMaterialRole.Eye));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(eye,
            Map(family, new(D3D12CharacterMaterialRole.Eye, 0, 0))));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(eye,
            Map(family, new(D3D12CharacterMaterialRole.Face, 1, .2f))));
        Assert.False(D3D12SurfaceStyleMap.Equivalent(eye,
            Map(family, new(D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: .21f))));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(Map(family, new()),
            Map(family, new(EyeGeometricShadowStrength: 0))));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(Map(family, new()),
            Map(family, new(D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: 1))));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(
            Map(family, new(D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: 0)),
            Map(family, new(D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: -0f))));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(null, Map(T8cTestHelpers.MmdStyleId,
            new(D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: 0))));
    }

    [Fact]
    public void EquivalentDistinguishesStylizedBodyFromHairWhileKeepingUnstylizedEyeAndFaceEqual()
    {
        var stylized = new D3D12StylizedShading(
            ShadowStrength: 1f, ShadowValue: .8f, ShadowHue: .5f, ShadowTint: Vector3.One, FaceFlatten: 0f,
            WarmColor: Vector3.One, WarmStrength: 0f, RimEdge: .2f, RimStrength: .38f,
            Saturation: 1.02f, Contrast: 0f, Brightness: 1.28f);
        var stylizedBody = Map(T8cTestHelpers.EndfieldStyleId,
            new(D3D12CharacterMaterialRole.Body, StylizedShading: stylized));
        var stylizedHair = Map(T8cTestHelpers.EndfieldStyleId,
            new(D3D12CharacterMaterialRole.Hair, StylizedShading: stylized));
        Assert.False(D3D12SurfaceStyleMap.Equivalent(stylizedBody, stylizedHair));

        var stylizedRoleBody = new D3D12SurfaceStyleMap([T8cTestHelpers.EndfieldStyleId], null, TestStylePlugins.AllPresetCatalog)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Body]
        };
        var stylizedRoleHair = new D3D12SurfaceStyleMap([T8cTestHelpers.EndfieldStyleId], null, TestStylePlugins.AllPresetCatalog)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Hair]
        };
        Assert.False(D3D12SurfaceStyleMap.Equivalent(stylizedRoleBody, stylizedRoleHair));

        var unstylizedEye = Map(T8cTestHelpers.EndfieldStyleId,
            new(D3D12CharacterMaterialRole.Eye));
        var unstylizedFace = Map(T8cTestHelpers.EndfieldStyleId,
            new(D3D12CharacterMaterialRole.Face, 1, .2f));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(unstylizedEye, unstylizedFace));
    }

    [Fact]
    public void ViewInputUsesExplicitLocalIndicesAndDoesNotClassifyOtherMaterials()
    {
        var scene = Fixture();
        var instance = new SceneRenderingStyleBinding(Guid.NewGuid(), new("star-rail"),
            ModelRole.Character, 0, scene.Materials.Count, true);
        var source = new[] { new D3D12ViewCharacterMaterial(instance.ObjectId, 0, D3D12CharacterMaterialRole.Eye) };
        var resolved = D3D12ViewRenderingStyles.Resolve(scene, TestStylePlugins.AllPresetCatalog,
            [instance], source, styleCatalog: TestStylePlugins.AllViewCatalog);
        source[0] = source[0] with { LocalMaterialIndex = 1, Role = D3D12CharacterMaterialRole.Body };
        Assert.Equal(D3D12CharacterMaterialRole.Eye, resolved.SurfaceStyles.CharacterMaterials[0].Role);
        Assert.Equal(.2f, resolved.SurfaceStyles.EffectiveGeometricShadowStrength(0));
        Assert.Equal(1f, resolved.SurfaceStyles.EffectiveNormalShadeStrength(0));
        Assert.Equal(D3D12CharacterMaterialRole.Body, resolved.SurfaceStyles.CharacterMaterials[1].Role);
        Assert.Equal(1f, resolved.SurfaceStyles.EffectiveGeometricShadowStrength(1));
        Assert.Contains(resolved.Diagnostics, diagnostic => diagnostic.Contains(instance.ObjectId.ToString("D")));
        Assert.Throws<ArgumentOutOfRangeException>(() => D3D12ViewRenderingStyles.Resolve(scene,
            TestStylePlugins.AllPresetCatalog, [instance], [new(instance.ObjectId, 0,
                D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: float.NaN)],
            styleCatalog: TestStylePlugins.AllViewCatalog));
    }

    public static IEnumerable<object[]> RenderVariants()
    {
        foreach (string family in T8cTestHelpers.ModernStyleIds)
        foreach (bool subTexture in new[] { false, true })
            yield return [family, subTexture];
    }

    [Theory, MemberData(nameof(RenderVariants))]
    [Trait("Category", "Gpu")]
    public void EyeMatchesTheAcceptedCandidateAndRetainsRealShadowShapeCoverageBodyAndSpecular(
        string family, bool subTexture)
    {
        using var session = new D3D12FrameSession();
        var frame = Fixture(subTexture);
        var bodyMap = Map(family, new());
        var eyeMap = Map(family, new(D3D12CharacterMaterialRole.Eye));
        var original = session.Capture(frame, Width, Height, surfaceStyles: bodyMap);
        var eye = session.Capture(frame, Width, Height, surfaceStyles: eyeMap);
        var candidate = session.Capture(frame, Width, Height, surfaceStyles:
            Map(family, new(D3D12CharacterMaterialRole.Face, 1, .2f)));

        var shadowPoint = Project(frame, new(-.9f, 0, 0));
        var shadow = Pixel(eye, shadowPoint);
        var originalShadow = Pixel(original, shadowPoint);
        var faceShadow = Pixel(candidate, shadowPoint);
        // V2 Eye uses MdaV2SampleFaceStageShadow (0.35 floor) > Face (0.26) > Body (0.22).
        float rawAlpha = subTexture ? .75f * (128 / 255f) * (128 / 255f) * (.35f + .8f * .65f) : 1;
        var diffLin = SrgbToLinear(new Vector3(.9f, .8f, .7f)) * (subTexture ? SrgbToLinear(128 / 255f) : 1f);
        float eyeCel = float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, .35f);
        var expectedShadow = LinearToSrgb(diffLin * eyeCel * rawAlpha);
        for (int channel = 0; channel < 3; channel++)
        {
            Assert.InRange(Math.Abs(shadow[channel] - expectedShadow[channel] * 255), 0, 1.5f);
            Assert.True(shadow[channel] > faceShadow[channel]);
            Assert.True(faceShadow[channel] > originalShadow[channel]);
        }
        int changed = 0, unchangedBody = 0;
        var bodyPoint = Project(frame, new(.9f, 0, 0));
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            var before = Pixel(original, (x, y)); var after = Pixel(eye, (x, y));
            if (!subTexture)
                Assert.Equal(before[3], after[3]);
            if (!before.SequenceEqual(after)) changed++;
            if (bodyPoint.X < Width / 2 ? x < Width / 2 : x > Width / 2)
            {
                Assert.Equal(before, after);
                if (before[3] != 0) unchangedBody++;
            }
        }
        Assert.True(changed > 100);
        Assert.True(unchangedBody > 200);
        Assert.InRange(Math.Abs(shadow[3] - rawAlpha * 255), 0, 1.5f);

        // V2 Eye omits plastic Blinn highlights while Body preserves Blinn specular.
        var unoccludedFrame = Fixture(subTexture, occluded: false);
        var specularFrame = Fixture(subTexture, new(.5f, .4f, .3f), occluded: false);
        var bodyPlain = session.Capture(unoccludedFrame, Width, Height, surfaceStyles: bodyMap);
        var bodySpecular = session.Capture(specularFrame, Width, Height, surfaceStyles: bodyMap);
        var eyePlain = session.Capture(unoccludedFrame, Width, Height, surfaceStyles: eyeMap);
        var eyeSpecular = session.Capture(specularFrame, Width, Height, surfaceStyles: eyeMap);
        var a = Pixel(bodyPlain, bodyPoint); var b = Pixel(bodySpecular, bodyPoint);
        var c = Pixel(eyePlain, shadowPoint); var d = Pixel(eyeSpecular, shadowPoint);
        for (int channel = 0; channel < 3; channel++)
            Assert.True(b[channel] > a[channel] + 2, "The authored specular must remain observable on Body.");
        Assert.Equal(c, d);
        Assert.Equal(original.Rgba, session.Capture(frame, Width, Height, surfaceStyles: bodyMap).Rgba);

        var warm = session.Statistics!;
        long readbacks = session.Runtime.Readbacks;
        using var output = session.Render(frame, Width, Height, surfaceStyles: eyeMap);
        Assert.Equal(0, output.Statistics.ReadbackCount);
        Assert.Equal(warm.ShaderCompilations, output.Statistics.ShaderCompilations);
        Assert.Equal(warm.PipelineCreations, output.Statistics.PipelineCreations);
        Assert.Equal(readbacks, session.Runtime.Readbacks);
        long submissions = session.Runtime.Submissions;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Render(frame, Width, Height, surfaceStyles:
            Map(family, new(D3D12CharacterMaterialRole.Eye, EyeGeometricShadowStrength: float.NaN))));
        Assert.Equal(submissions, session.Runtime.Submissions);
        Assert.False(session.Runtime.IsRecording);
    }

    [Theory]
    [InlineData(T8cTestHelpers.MmdStyleId)]
    [InlineData(T8cTestHelpers.EndfieldStyleId)]
    [InlineData(T8cTestHelpers.StarRailStyleId)]
    [InlineData(T8cTestHelpers.WutheringStyleId)]
    [InlineData("custom-ink-cel")]
    [Trait("Category", "Gpu")]
    public void StageShadowShadesTheEyeWithoutPunchingThroughItsAuthoredCutout(string family)
    {
        static OriginalFrameScene WithCutout(OriginalFrameScene source, float cutoff)
        {
            var materials = source.Surface.Snapshot.Materials.ToArray();
            // Unoccluded coverage is .75 * (128/255)^2 ~= .189; if stage visibility
            // leaks into cutout the eye's shadowed alpha falls below this threshold.
            materials[0] = materials[0] with { AlphaCutoff = cutoff };
            return new(new(source.Surface.Snapshot.WithMaterials(materials), source.Surface.Materials,
                source.Surface.Profile), options: source.Options, materials: source.Materials);
        }

        using var session = new D3D12FrameSession();
        var map = Map(family, new(D3D12CharacterMaterialRole.Eye));
        var litScene = WithCutout(Fixture(subTexture: true, occluded: false), .176f);
        var shadowScene = WithCutout(Fixture(subTexture: true), .176f);
        var probe = Project(litScene, new(-.9f, 0, 0));
        var lit = Pixel(session.Capture(litScene, Width, Height, surfaceStyles: map), probe);
        Assert.Empty(session.LastDebugMessages);
        var shadow = Pixel(session.Capture(shadowScene, Width, Height, surfaceStyles: map), probe);
        Assert.Empty(session.LastDebugMessages);
        Assert.True(lit[3] > 40, $"Unoccluded eye did not render for {family}.");
        Assert.True(shadow[3] > 0, $"Eye coverage was clipped by a stage shadow for {family}.");
        if (family == "custom-ink-cel")
        {
            // This style deliberately keeps 85% of its eye band lit. Verify the occluded
            // blend alpha against its stronger, independently predictable toon response.
            float unoccluded = .75f * 128f / 255f * (128f / 255f);
            Assert.InRange(Math.Abs(lit[3] - unoccluded * 255f), 0f, 1f);
            Assert.InRange(Math.Abs(shadow[3] - unoccluded * (.8f + .2f * .35f) * 255f), 0f, 1f);
        }
        else
        {
            Assert.True(shadow[0] + 8 < lit[0], $"Stage shadow did not shade the eye for {family}.");
        }
        var knockout = Pixel(session.Capture(WithCutout(shadowScene, .2f), Width, Height, surfaceStyles: map), probe);
        Assert.Empty(session.LastDebugMessages);
        Assert.Equal(0, knockout[3]);
    }

    private static D3D12SurfaceStyleMap Map(string family, D3D12CharacterMaterialStyle eye)
        => new([family, family, T8cTestHelpers.MmdStyleId, family],
            [eye, new(), new(), new(D3D12CharacterMaterialRole.Face)], TestStylePlugins.PresetCatalogWithExample);

    private static OriginalFrameScene Fixture(bool subTexture = false, Vector3? specular = null, bool occluded = true)
    {
        SceneVertex[] Quad(float left, float right, float lower, float upper, float z) =>
            [new(new(left, lower, z), -Vector3.UnitZ, Vector2.Zero),
                new(new(right, lower, z), -Vector3.UnitZ, Vector2.Zero),
                new(new(right, upper, z), -Vector3.UnitZ, Vector2.Zero),
                new(new(left, upper, z), -Vector3.UnitZ, Vector2.Zero)];
        var vertices = Quad(-1.8f, -.2f, -.8f, .8f, 0).Concat(Quad(.2f, 1.8f, -.8f, .8f, 0))
            .Concat(Quad(-1.8f, -.1f, -.8f, .8f, -4)).Concat(Quad(-1.8f, -.2f, -.8f, .8f, .2f)).ToArray();
        var materials = Enumerable.Range(0, 4).Select(i => new SceneMaterial(
            i == 2 ? "stage occluder" : i == 3 ? "head face" : "same-source.pmx", i * 6, 6,
            i == 3 ? Vector4.Zero : new(.9f, .8f, .7f, !subTexture ? 1f : .75f), specular ?? Vector3.Zero, Vector3.Zero, 1,
            i == 3 || !subTexture ? -1 : 0)).ToArray();
        var binding = new OriginalStyleMaterialBinding(new(.2f), subTexture ? 1 : -1,
            subTexture ? OriginalSphereMode.SubTexture : OriginalSphereMode.None, true);
        if (subTexture) binding = binding with { TextureFactors = OriginalMaterialTextureFactors.Identity with
            { Toon = new(new(1, 1, 1, .8f), Vector4.Zero) } };
        var plainBinding = new OriginalStyleMaterialBinding(new(.2f), DoubleSided: true);
        var additional = subTexture ? new SceneAdditionalUvs(1, Enumerable.Repeat(
            new SceneAdditionalUvVertex(new(.25f, .25f, 0, 0), default, default, default), 16).ToArray()) : null;
        var scene = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6, 8, 10, 9, 8, 11, 10, 12, 14, 13, 12, 15, 14], materials,
            subTexture ? [new("coverage", 1, 1, [255, 255, 255, 128]), new("subtexture", 1, 1, [128, 128, 128, 128])] : null,
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3.6f, .1f, 20),
            lightDirection: -Vector3.UnitZ, additionalUvs: additional);
        var projection = Matrix4x4.CreateLookAt(new(0, 0, -5), Vector3.Zero, Vector3.UnitY)
            * Matrix4x4.CreateOrthographic(4, 4, .1f, 20);
        return new(new(scene, [binding, binding, binding, plainBinding],
            new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                SelfShadow: new(projection, 64, 64, true, false, OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual),
                BackgroundColor: Vector4.Zero) with { ModernV2 = NeutralModernV2(enableSceneCsm: occluded) },
            materials: [new(false, true, false), new(false, true, false),
                new(true, false, false, SurfaceEnabled: false, ShadowDoubleSided: true),
                new(false, false, false)]);
    }

    private static ModernV2Options NeutralModernV2(bool enableSceneCsm = false) => new(ToneMapping: ModernV2ToneMappingMode.None,
        LightingFeedback: ModernV2TestOptions.NeutralFeedback,
        Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: enableSceneCsm, EnableContactShadow: false));
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));

    private static (int X, int Y) Project(OriginalFrameScene frame, Vector3 point)
    {
        var p = Vector4.Transform(new Vector4(point, 1), frame.Surface.Snapshot.Camera.ViewProjection(Width, Height));
        return ((int)((p.X / p.W * .5f + .5f) * Width), (int)((.5f - p.Y / p.W * .5f) * Height));
    }

    private static byte[] Pixel(RenderedFrame frame, (int X, int Y) p)
        => frame.Rgba.AsSpan((p.Y * Width + p.X) * 4, 4).ToArray();
}
