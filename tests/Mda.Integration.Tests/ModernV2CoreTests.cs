// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

public sealed class ModernV2CoreTests
{
    [Fact]
    public void CoreAndContractsMaintainZeroGpuGuiOrExternalDependencies()
    {
        var coreRefs = typeof(ModernV2Options).Assembly.GetReferencedAssemblies();
        Assert.All(coreRefs, asm =>
        {
            string name = asm.Name ?? string.Empty;
            Assert.True(
                name.StartsWith("System.", StringComparison.Ordinal)
                || name is "System" or "netstandard" or "mscorlib",
                $"Yukiori.Core must remain dependency-free, found reference: {name}");
        });

        var contractRefs = typeof(StyleShaderAbiVersion).Assembly.GetReferencedAssemblies();
        Assert.All(contractRefs, asm =>
        {
            string name = asm.Name ?? string.Empty;
            Assert.True(
                name.StartsWith("System.", StringComparison.Ordinal)
                || name is "System" or "netstandard" or "mscorlib",
                $"Yukiori.Plugins.Contracts must remain dependency-free, found reference: {name}");
        });
    }

    [Fact]
    public void RenderPipelineModeAndModernV2OptionsDefaultsAndValidation()
    {
        Assert.Equal(2, (int)RenderPipelineMode.PathTracing);
        Assert.Equal(3, (int)RenderPipelineMode.ModernV2);

        var defaults = ModernV2Options.Default;
        Assert.Equal(ModernV2ToneMappingMode.GtUchimura, defaults.ToneMapping);
        defaults.Validate();

        foreach (var tm in Enum.GetValues<ModernV2ToneMappingMode>())
            (defaults with { ToneMapping = tm }).Validate();

        var frameOptions = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal,
            WriteDepth: true,
            Transp: false,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = defaults,
        };
        OriginalFrameMath.Validate(frameOptions);

        // Invalid values must be rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { ToneMapping = (ModernV2ToneMappingMode)99 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { ExposureEv = float.NaN }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { Shadow = ModernV2ShadowOptions.Default with { PerCharacterShadowResolution = 300 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { Shadow = ModernV2ShadowOptions.Default with { SceneCsmCascadeCount = 4 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { Shadow = ModernV2ShadowOptions.Default with { SceneCsmCascadeCount = 1 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { LightingFeedback = ModernV2LightingFeedbackOptions.Default with { MultiLightBands = 1 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { Features = ModernV2FeatureOptions.Default with { OutlineClipWClampMax = 0.2f, OutlineClipWClampMin = 1f } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => OriginalFrameMath.Validate(frameOptions with { ModernV2 = defaults with { ExposureEv = 20f } }));
    }

    [Fact]
    public void SemanticRolesEnumParityBetweenCoreAndPluginContracts()
    {
        var coreRoles = Enum.GetValues<MaterialSemanticRole>();
        var contractRoles = Enum.GetValues<StyleV2SemanticRole>();
        Assert.Equal(11, coreRoles.Length);
        Assert.Equal(coreRoles.Length, contractRoles.Length);
        for (int i = 0; i < coreRoles.Length; i++)
        {
            Assert.Equal((byte)coreRoles[i], (byte)contractRoles[i]);
            Assert.Equal(coreRoles[i].ToString(), contractRoles[i].ToString());
        }
    }

    [Theory]
    // Positive role classifications across EN / JP / CN
    [InlineData("face", MaterialSemanticRole.Face)]
    [InlineData("face_skin", MaterialSemanticRole.Face)]
    [InlineData("顔", MaterialSemanticRole.Face)]
    [InlineData("脸部", MaterialSemanticRole.Face)]
    [InlineData("mouth", MaterialSemanticRole.Face)]
    [InlineData("口内", MaterialSemanticRole.Face)]
    [InlineData("LeftEye", MaterialSemanticRole.Eye)]
    [InlineData("iris", MaterialSemanticRole.Eye)]
    [InlineData("左目", MaterialSemanticRole.Eye)]
    [InlineData("白目", MaterialSemanticRole.Eye)]
    [InlineData("瞳", MaterialSemanticRole.Eye)]
    [InlineData("眼睛", MaterialSemanticRole.Eye)]
    [InlineData("eyebrow", MaterialSemanticRole.Eyebrow)]
    [InlineData("眉", MaterialSemanticRole.Eyebrow)]
    [InlineData("まゆ", MaterialSemanticRole.Eyebrow)]
    [InlineData("eyelash", MaterialSemanticRole.Eyelash)]
    [InlineData("まつげ", MaterialSemanticRole.Eyelash)]
    [InlineData("睫毛", MaterialSemanticRole.Eyelash)]
    [InlineData("hair_front", MaterialSemanticRole.Hair)]
    [InlineData("前髪", MaterialSemanticRole.Hair)]
    [InlineData("头发", MaterialSemanticRole.Hair)]
    [InlineData("刘海", MaterialSemanticRole.Hair)]
    [InlineData("hair_highlight", MaterialSemanticRole.Hair)]
    [InlineData("body_skin", MaterialSemanticRole.Skin)]
    [InlineData("肌", MaterialSemanticRole.Skin)]
    [InlineData("皮肤", MaterialSemanticRole.Skin)]
    [InlineData("dress", MaterialSemanticRole.Cloth)]
    [InlineData("スカート", MaterialSemanticRole.Cloth)]
    [InlineData("裙子", MaterialSemanticRole.Cloth)]
    [InlineData("metal_buckle", MaterialSemanticRole.Metal)]
    [InlineData("金具", MaterialSemanticRole.Metal)]
    [InlineData("stage_floor", MaterialSemanticRole.Stage)]
    [InlineData("ステージ", MaterialSemanticRole.Stage)]
    [InlineData("glass_window", MaterialSemanticRole.Translucent)]
    [InlineData("半透明", MaterialSemanticRole.Translucent)]
    [InlineData("", MaterialSemanticRole.Body)]
    // False-positive regression cases
    [InlineData("eyeglass", MaterialSemanticRole.Body)]
    [InlineData("eyeglasses", MaterialSemanticRole.Body)]
    [InlineData("eyeglass_lens", MaterialSemanticRole.Translucent)]
    [InlineData("eyeglass_frame", MaterialSemanticRole.Metal)]
    [InlineData("眼鏡", MaterialSemanticRole.Body)]
    [InlineData("網目", MaterialSemanticRole.Cloth)]
    [InlineData("縫い目", MaterialSemanticRole.Cloth)]
    [InlineData("1枚目", MaterialSemanticRole.Body)]
    [InlineData("hair_metal", MaterialSemanticRole.Metal)]
    [InlineData("HairMetal", MaterialSemanticRole.Metal)]
    [InlineData("hairpin", MaterialSemanticRole.Metal)]
    [InlineData("hair_ribbon", MaterialSemanticRole.Cloth)]
    [InlineData("髪飾り", MaterialSemanticRole.Body)]
    [InlineData("发饰", MaterialSemanticRole.Body)]
    [InlineData("eyepatch", MaterialSemanticRole.Cloth)]
    [InlineData("surface", MaterialSemanticRole.Body)]
    [InlineData("袖口", MaterialSemanticRole.Cloth)]
    [InlineData("发光", MaterialSemanticRole.Body)]
    public void UnifiedMaterialSemanticClassifierAvoidsFalsePositives(string name, MaterialSemanticRole expected)
    {
        Assert.Equal(expected, MaterialSemanticClassifier.Guess(name));
        Assert.Equal((byte)expected, (byte)RenderingStyleDefinitionBase.GuessV2SemanticRole(name));
    }

    [Fact]
    public void LegacyContractRoleGuessingBlocksFalsePositivesWhilePreservingV1Mapping()
    {
        Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole("eyeglass"));
        Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole("網目"));
        Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole("hair_metal"));
        Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole("surface"));
        Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole("袖口"));
        Assert.Equal(StyleMaterialRole.Face, RenderingStyleDefinitionBase.GuessMaterialRole("eyebrow"));
        Assert.Equal(StyleMaterialRole.Eye, RenderingStyleDefinitionBase.GuessMaterialRole("eyelash"));
        Assert.Equal(StyleMaterialRole.Eye, RenderingStyleDefinitionBase.GuessMaterialRole("LeftEye"));
        Assert.Equal(StyleMaterialRole.Hair, RenderingStyleDefinitionBase.GuessMaterialRole("前髪"));
    }

    [Fact]
    public void MaterialSemanticClassifierResolveAndPolicyHelpersWorkCorrectly()
    {
        var faceMat = new SceneMaterial("顔", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f);
        var translucentMat = new SceneMaterial("mystery", 0, 3, new Vector4(1, 1, 1, 0.5f), Vector3.Zero, Vector3.Zero, 1f);

        Assert.Equal(MaterialSemanticRole.Face, MaterialSemanticClassifier.Resolve(faceMat));
        Assert.Equal(MaterialSemanticRole.Stage, MaterialSemanticClassifier.Resolve(faceMat, new OriginalFrameMaterialFlags(false, false, false) { UseSceneLighting = true }));
        Assert.Equal(MaterialSemanticRole.Stage, MaterialSemanticClassifier.Resolve(faceMat, new OriginalFrameMaterialFlags(false, false, false) { GiToonResponseOverride = RayGiToonResponse.Continuous }));
        Assert.Equal(MaterialSemanticRole.Metal, MaterialSemanticClassifier.Resolve(faceMat, new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Metal }));
        Assert.Equal(MaterialSemanticRole.Translucent, MaterialSemanticClassifier.Resolve(translucentMat));

        Assert.True(MaterialSemanticClassifier.SuppressesSsao(MaterialSemanticRole.Face));
        Assert.True(MaterialSemanticClassifier.SuppressesSsao(MaterialSemanticRole.Eye));
        Assert.False(MaterialSemanticClassifier.SuppressesSsao(MaterialSemanticRole.Cloth));
        Assert.False(MaterialSemanticClassifier.ReceivesDepthRim(MaterialSemanticRole.Stage));
        Assert.True(MaterialSemanticClassifier.ReceivesDepthRim(MaterialSemanticRole.Cloth));
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eyebrow));
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eyelash));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eye));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Face));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Hair));
        var scleraCn = MaterialSemanticClassifier.Guess("眼白");
        var scleraJp = MaterialSemanticClassifier.Guess("白目");
        Assert.Equal(MaterialSemanticRole.Eye, scleraCn);
        Assert.Equal(MaterialSemanticRole.Eye, scleraJp);
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(scleraCn));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(scleraJp));
        Assert.True(MaterialSemanticClassifier.CastsHairOnFaceShadow(MaterialSemanticRole.Hair));
        Assert.True(MaterialSemanticClassifier.ReceivesHairOnFaceShadow(MaterialSemanticRole.Face));
    }

    [Fact]
    public void SmoothNormalBakerWeldsHardEdgeCubeCornersIntoCrackFreeUnitDiagonals()
    {
        var (vertices, indices) = BuildHardEdgedUnitCube();
        var smooth = SmoothNormalBaker.Bake(vertices, indices);
        Assert.Equal(vertices.Length, smooth.Normals.Length);

        float invSqrt3 = 1f / MathF.Sqrt(3f);
        for (int i = 0; i < vertices.Length; i++)
        {
            var p = vertices[i].Position;
            var expected = new Vector3(
                p.X >= 0 ? invSqrt3 : -invSqrt3,
                p.Y >= 0 ? invSqrt3 : -invSqrt3,
                p.Z >= 0 ? invSqrt3 : -invSqrt3);
            var actual = smooth.Normals[i];
            Assert.True(Vector3.Distance(expected, actual) < 1e-4f,
                $"Vertex {i} at {p}: expected {expected}, got {actual}");
        }

        // Verify double-sided opposing triangles fall back to each vertex's own render normal without NaN.
        SceneVertex[] twoSided =
        [
            new(new(0, 0, 0), Vector3.UnitZ, Vector2.Zero),
            new(new(1, 0, 0), Vector3.UnitZ, Vector2.UnitX),
            new(new(0, 1, 0), Vector3.UnitZ, Vector2.UnitY),
            new(new(0, 0, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new(0, 1, 0), -Vector3.UnitZ, Vector2.UnitY),
            new(new(1, 0, 0), -Vector3.UnitZ, Vector2.UnitX),
        ];
        uint[] twoSidedIdx = [0, 1, 2, 3, 4, 5];
        var fallbackSmooth = SmoothNormalBaker.Bake(twoSided, twoSidedIdx);
        Assert.Equal(Vector3.UnitZ, fallbackSmooth.Normals[0]);
        Assert.Equal(-Vector3.UnitZ, fallbackSmooth.Normals[3]);
    }

    [Fact]
    public void PerCharacterShadowProjectionFitsTightXYAndTightZWithWorldSpaceTexelSnapping()
    {
        // Large stage (-200..200) + small character (0..1, 0..2, 0..1)
        var lightDir = Vector3.Normalize(new Vector3(-0.35f, 0.8f, -0.45f));
        var charMin = new Vector3(0f, 0f, 0f);
        var charMax = new Vector3(1f, 2f, 1f);

        SceneVertex[] verts =
        [
            // Stage triangle (material 0)
            new(new(-200, 0, -200), Vector3.UnitY, Vector2.Zero),
            new(new( 200, 0, -200), Vector3.UnitY, Vector2.UnitX),
            new(new(   0, 0,  200), Vector3.UnitY, Vector2.UnitY),
            // Character triangles (material 1)
            new(new(0, 0, 0), Vector3.UnitZ, Vector2.Zero),
            new(new(1, 0, 1), Vector3.UnitZ, Vector2.UnitX),
            new(new(0.5f, 2, 0.5f), Vector3.UnitZ, Vector2.UnitY),
        ];
        uint[] indices = [0, 1, 2, 3, 4, 5];
        SceneMaterial[] materials =
        [
            new("stage_floor", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f),
            new("character_body", 3, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f),
        ];
        var snapshot = new SceneSnapshot(verts, indices, materials, lightDirection: lightDir);

        var pcsm = PerCharacterShadowProjection.Fit(snapshot, [1], shadowResolution: 1024, paddingFraction: 0.05f);

        // Z range must be tight around the character ONLY (not diluted by the 400-unit stage!).
        Assert.True(pcsm.DepthRange < 4.0f, $"Expected tight character Z range < 4, got {pcsm.DepthRange}");
        Assert.Equal(1024, pcsm.Resolution);

        // Every character corner must project inside D3D NDC [-1, 1] x [-1, 1] x [0, 1].
        for (int c = 0; c < 8; c++)
        {
            var corner = new Vector3(
                (c & 1) == 0 ? charMin.X : charMax.X,
                (c & 2) == 0 ? charMin.Y : charMax.Y,
                (c & 4) == 0 ? charMin.Z : charMax.Z);
            var clip = Vector4.Transform(new Vector4(corner, 1f), pcsm.WorldToLightClip);
            var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
            Assert.InRange(ndc.X, -1.0001f, 1.0001f);
            Assert.InRange(ndc.Y, -1.0001f, 1.0001f);
            Assert.InRange(ndc.Z, -0.0001f, 1.0001f);
        }

        // World-space Texel Snapping proof: translating identical-size character bounds by a fractional offset
        // must shift any fixed world point P by an EXACT integer number of shadow map texels.
        var offset = new Vector3(0.137f, 0.042f, -0.291f);
        var pcsmA = PerCharacterShadowProjection.FitFromWorldBounds(charMin, charMax, lightDir, shadowResolution: 1024);
        var pcsmB = PerCharacterShadowProjection.FitFromWorldBounds(charMin + offset, charMax + offset, lightDir, shadowResolution: 1024);

        Assert.True(MathF.Abs(pcsmA.TexelWorldSize.X - pcsmB.TexelWorldSize.X) < 1e-6f);
        Assert.True(MathF.Abs(pcsmA.TexelWorldSize.Y - pcsmB.TexelWorldSize.Y) < 1e-6f);

        var probe = new Vector3(0.45f, 1.1f, 0.35f);
        var pxA = ProjectToShadowTexels(probe, pcsmA.LightViewProjection, 1024);
        var pxB = ProjectToShadowTexels(probe, pcsmB.LightViewProjection, 1024);
        AssertNearIntegerDelta(pxB.X - pxA.X);
        AssertNearIntegerDelta(pxB.Y - pxA.Y);

        // Verify orthographic camera CSM also produces valid invertible texel-snapped cascades.
        var orthoCam = new SceneCamera(new Vector3(0, 10, -25), new Vector3(0, 8, 0), Vector3.UnitY, 20f, 0.2f, 150f, VerticalFovDegrees: null);
        var orthoCsm = SceneCsmProjection.Fit(orthoCam, 1280, 720, lightDir, cascadeCount: 2, shadowResolution: 1024, maxDistance: 80f);
        Assert.Equal(2, orthoCsm.Cascades.Count);
        Assert.All(orthoCsm.Cascades, c => Assert.True(c.TexelWorldSize > 0f && c.DepthRange > 0f));
    }

    [Fact]
    public void PerCharacterShadowProjectionReceiverBackExtensionCoversStageGroundWithoutChangingTexelSize()
    {
        var lightDir = Vector3.Normalize(new Vector3(-0.35f, 0.8f, -0.45f));
        var charMin = new Vector3(-2f, 0f, -2f);
        var charMax = new Vector3(2f, 16f, 2f);
        const float extension = 35f;

        var baseline = PerCharacterShadowProjection.FitFromWorldBounds(charMin, charMax, lightDir, shadowResolution: 2048);
        var extended = PerCharacterShadowProjection.FitFromWorldBounds(
            charMin, charMax, lightDir, shadowResolution: 2048, receiverBackExtension: extension);

        // XY tight bounds and millimeter-scale TexelWorldSize must remain bit-for-bit identical.
        Assert.Equal(baseline.TexelWorldSize, extended.TexelWorldSize);
        Assert.Equal(extension, extended.DepthRange - baseline.DepthRange, precision: 3);

        // A stage ground point behind the character along the light propagation direction (-lightDir)
        // lies beyond baseline far plane (ndc.Z > 1) but lands cleanly inside [0, 1] with receiverBackExtension.
        Vector3 charCenter = (charMin + charMax) * 0.5f;
        Vector3 stageGroundBehindCharacter = charCenter - lightDir * 15f;

        var baseClip = Vector4.Transform(new Vector4(stageGroundBehindCharacter, 1f), baseline.LightViewProjection);
        var extClip = Vector4.Transform(new Vector4(stageGroundBehindCharacter, 1f), extended.LightViewProjection);
        var baseNdc = new Vector3(baseClip.X, baseClip.Y, baseClip.Z) / baseClip.W;
        var extNdc = new Vector3(extClip.X, extClip.Y, extClip.Z) / extClip.W;

        Assert.True(baseNdc.Z > 1f, $"Expected ground point behind character to exceed unextended PCSM far plane, got Z={baseNdc.Z}");
        Assert.InRange(extNdc.X, -1.0001f, 1.0001f);
        Assert.InRange(extNdc.Y, -1.0001f, 1.0001f);
        Assert.InRange(extNdc.Z, 0f, 1f);

        // Invalid receiverBackExtension values must be rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PerCharacterShadowProjection.FitFromWorldBounds(charMin, charMax, lightDir, receiverBackExtension: -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PerCharacterShadowProjection.FitFromWorldBounds(charMin, charMax, lightDir, receiverBackExtension: float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PerCharacterShadowProjection.FitFromWorldBounds(charMin, charMax, lightDir, receiverBackExtension: float.PositiveInfinity));

        // Fit(SceneSnapshot, ...) overload must forward receiverBackExtension cleanly.
        SceneVertex[] verts =
        [
            new(charMin, Vector3.UnitZ, Vector2.Zero),
            new(new(charMax.X, charMin.Y, charMax.Z), Vector3.UnitZ, Vector2.UnitX),
            new(charMax, Vector3.UnitZ, Vector2.UnitY),
        ];
        uint[] indices = [0, 1, 2];
        SceneMaterial[] materials = [new("character_body", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f)];
        var snapshot = new SceneSnapshot(verts, indices, materials, lightDirection: lightDir);
        var sceneBase = PerCharacterShadowProjection.Fit(snapshot, [0], shadowResolution: 2048);
        var sceneExt = PerCharacterShadowProjection.Fit(snapshot, [0], shadowResolution: 2048, receiverBackExtension: extension);
        Assert.Equal(sceneBase.TexelWorldSize, sceneExt.TexelWorldSize);
        Assert.Equal(extension, sceneExt.DepthRange - sceneBase.DepthRange, precision: 3);
    }

    [Fact]
    public void ModernV2ShadowOptionsCalibratedMmdScaleDefaultsAndBounds()
    {
        var shadow = ModernV2ShadowOptions.Default;
        shadow.Validate();

        Assert.Equal(0.015f, shadow.NormalOffsetBias);
        Assert.Equal(0.24f, shadow.HairOnFaceShadowOffset);
        Assert.Equal(0.95f, shadow.HairOnFaceDepthThickness);
        Assert.Equal(0.94f, shadow.SphereNormalFaceStrength);
        Assert.Equal(0.62f, shadow.ContactShadowStrength);
        Assert.Equal(0.55f, shadow.ContactShadowLength);

        // Relaxed HairOnFaceShadowOffset upper bound [0, 0.5] must accept 0.5 and reject > 0.5 or < 0.
        (shadow with { HairOnFaceShadowOffset = 0.0f }).Validate();
        (shadow with { HairOnFaceShadowOffset = 0.5f }).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => (shadow with { HairOnFaceShadowOffset = -0.001f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (shadow with { HairOnFaceShadowOffset = 0.501f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (shadow with { HairOnFaceShadowOffset = float.NaN }).Validate());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void SceneCsmProjectionContainsAllFrustumCornersAndSnapsTexelsUnderCameraMotionAndRotation(int cascadeCount)
    {
        var lightDir = Vector3.Normalize(new Vector3(-0.3f, 0.75f, -0.6f));
        var camA = new SceneCamera(new Vector3(0, 10, -25), new Vector3(0, 8, 0), Vector3.UnitY, 20f, 0.2f, 200f, VerticalFovDegrees: 35f);
        var camB = new SceneCamera(new Vector3(1.73f, 10.41f, -24.19f), new Vector3(4.5f, 7.2f, 2.3f), Vector3.UnitY, 20f, 0.2f, 200f, VerticalFovDegrees: 35f);

        var csmA = SceneCsmProjection.Fit(camA, 1280, 720, lightDir, cascadeCount, shadowResolution: 2048, maxDistance: 100f, splitLambda: 0.65f);
        var csmB = SceneCsmProjection.Fit(camB, 1280, 720, lightDir, cascadeCount, shadowResolution: 2048, maxDistance: 100f, splitLambda: 0.65f);

        Assert.Equal(cascadeCount, csmA.Cascades.Count);
        Assert.Equal(0.2f, csmA.Cascades[0].SplitNear, 4);
        Assert.Equal(100f, csmA.Cascades[^1].SplitFar, 4);

        var probe = new Vector3(0.5f, 5.0f, 2.0f);
        float aspect = 1280f / 720f;
        float tanHalfFov = MathF.Tan(35f * MathF.PI / 360f);
        Vector3 forward = Vector3.Normalize(camA.Target - camA.Eye);
        Vector3 right = Vector3.Normalize(Vector3.Cross(forward, camA.Up));
        Vector3 up = Vector3.Cross(right, forward);

        for (int i = 0; i < cascadeCount; i++)
        {
            var ca = csmA.Cascades[i];
            var cb = csmB.Cascades[i];

            Assert.True(ca.SplitFar > ca.SplitNear);
            if (i > 0)
                Assert.Equal(csmA.Cascades[i - 1].SplitFar, ca.SplitNear, 5);

            // Rotation- & translation-invariant bounding sphere radius and texel world size!
            Assert.True(MathF.Abs(ca.TexelWorldSize - cb.TexelWorldSize) / ca.TexelWorldSize < 1e-5f,
                $"Cascade {i} texel size drifted under camera translation+rotation: {ca.TexelWorldSize} vs {cb.TexelWorldSize}");

            // Every world point shifts by an EXACT integer number of texels when camera moves & rotates!
            var pxA = ProjectToShadowTexels(probe, ca.LightViewProjection, 2048);
            var pxB = ProjectToShadowTexels(probe, cb.LightViewProjection, 2048);
            AssertNearIntegerDelta(pxB.X - pxA.X, tolerance: 2e-3f);
            AssertNearIntegerDelta(pxB.Y - pxA.Y, tolerance: 2e-3f);

            // All 8 frustum slice corners of camA must project strictly inside [-1, 1] x [-1, 1] x [0, 1].
            foreach (float d in new[] { ca.SplitNear, ca.SplitFar })
            {
                float hh = d * tanHalfFov;
                float hw = hh * aspect;
                Vector3 c = camA.Eye + forward * d;
                for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    Vector3 corner = c + right * (sx * hw) + up * (sy * hh);
                    var clip = Vector4.Transform(new Vector4(corner, 1f), ca.LightViewProjection);
                    var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
                    Assert.InRange(ndc.X, -1.0001f, 1.0001f);
                    Assert.InRange(ndc.Y, -1.0001f, 1.0001f);
                    Assert.InRange(ndc.Z, -0.0001f, 1.0001f);
                }
            }
        }
    }

    [Fact]
    public void ProjectSceneAssemblerComposesVertexColorsAndSmoothNormalsAcrossMixedModels()
    {
        var (verts, indices) = BuildHardEdgedUnitCube();
        var smooth = SmoothNormalBaker.Bake(verts, indices);
        var colors = new SceneVertexColors(Enumerable.Repeat(new Vector4(0.8f, 0.6f, 0.4f, 1f), verts.Length).ToArray());
        var mat = new SceneMaterial("char_cloth", 0, indices.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 1f) { UseVertexColor = true };

        var snapA = new SceneSnapshot(verts, indices, [mat], vertexColors: colors, smoothNormals: smooth,
            world: Matrix4x4.CreateRotationY(MathF.PI * 0.5f));
        var snapB = new SceneSnapshot(verts, indices, [new SceneMaterial("stage_wall", 0, indices.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 1f)]);

        OriginalOutlineData MakeOutline(SceneSnapshot s) => new(
            s.Vertices.ToArray().Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)),
            [new OriginalOutlineMaterial(1f, Vector4.One)]);

        var outlineOpts = new OriginalOutlineOptions(Vector4.UnitW, Matrix4x4.Identity, Vector3.UnitZ, 30f, 1f);
        var frameA = new OriginalFrameScene(new OriginalStyleScene(snapA, [new OriginalStyleMaterialBinding(Vector3.One)]), MakeOutline(snapA), outlineOpts);
        var frameB = new OriginalFrameScene(new OriginalStyleScene(snapB, [new OriginalStyleMaterialBinding(Vector3.One)]), MakeOutline(snapB), outlineOpts);

        var combined = ProjectSceneAssembler.Combine([frameA, frameB], new Vector3(0.6f), Vector3.Normalize(new Vector3(0, 1, -1)));
        var combinedSnap = combined.Surface.Snapshot;

        Assert.NotNull(combinedSnap.VertexColors);
        Assert.Equal(verts.Length * 2, combinedSnap.VertexColors!.Vertices.Length);
        Assert.Equal(new Vector4(0.8f, 0.6f, 0.4f, 1f), combinedSnap.VertexColors.Vertices[0]);
        // Model B had no vertex colors -> graceful white fallback (1,1,1,1)
        Assert.Equal(Vector4.One, combinedSnap.VertexColors.Vertices[verts.Length]);

        Assert.NotNull(combinedSnap.SmoothNormals);
        Assert.Equal(verts.Length * 2, combinedSnap.SmoothNormals!.Normals.Length);
        // Model A's smooth normals were rotated 90 deg around Y matching its World matrix.
        var expectedRotated0 = Vector3.Normalize(Vector3.TransformNormal(smooth.Normals[0], Matrix4x4.CreateRotationY(MathF.PI * 0.5f)));
        Assert.True(Vector3.Distance(expectedRotated0, combinedSnap.SmoothNormals.Normals[0]) < 1e-4f);
        // Model B had no smooth normals -> graceful fallback to its render normals.
        Assert.True(Vector3.Distance(Vector3.Normalize(verts[0].Normal), combinedSnap.SmoothNormals.Normals[verts.Length]) < 1e-4f);
    }

    [Fact]
    public void PluginContractsV2AbiPreservesV1DefaultsAndSupportsModularHlsliModules()
    {
        Assert.Equal(1, (int)StyleShaderAbiVersion.V1);
        Assert.Equal(2, (int)StyleShaderAbiVersion.V2);

        var legacyModule = new StyleShaderModule("legacy-body", "float4 fn() { return 1; }");
        Assert.Equal(StyleShaderAbiVersion.V1, legacyModule.AbiVersion);

        var v2Style = new SampleV2StyleDefinition();
        Assert.Equal(StyleShaderAbiVersion.V2, v2Style.SupportedShaderAbi);
        var v2Module = Assert.Single(v2Style.GetV2ShaderModules());
        Assert.Equal(StyleShaderAbiVersion.V2, v2Module.AbiVersion);
        Assert.Equal(StyleV2ShaderAbi.DefaultSurfaceEntryPoint, v2Module.EntryPoint);
        Assert.Contains(StyleV2ShaderAbi.SurfaceContractHeader, v2Module.HlslSource, StringComparison.Ordinal);
        Assert.Single(v2Module.IncludeFiles!);

        var draw = v2Style.BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.NewGuid(), 0, "face", StyleMaterialRole.Face, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero,
            -1, -1, 0, -1, -1, false, Vector3.UnitY, Vector3.One, Vector3.UnitZ,
            null, null, null), StyleV2SemanticRole.Face);
        Assert.NotNull(draw);
        Assert.Equal(StyleV2SemanticRole.Face, draw!.SurfaceContract.SemanticRole);
        Assert.Equal(-0.5f, draw.SurfaceContract.MipBias);
    }

    private static Vector2 ProjectToShadowTexels(Vector3 worldPos, Matrix4x4 lightViewProj, int resolution)
    {
        var clip = Vector4.Transform(new Vector4(worldPos, 1f), lightViewProj);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        return new Vector2((ndcX * 0.5f + 0.5f) * resolution, (0.5f - ndcY * 0.5f) * resolution);
    }

    private static void AssertNearIntegerDelta(float delta, float tolerance = 1e-3f)
    {
        float rounded = MathF.Round(delta);
        Assert.True(MathF.Abs(delta - rounded) < tolerance,
            $"Expected world-space texel snapped integer delta, got {delta} (diff from {rounded}: {MathF.Abs(delta - rounded)})");
    }

    private static (SceneVertex[] Vertices, uint[] Indices) BuildHardEdgedUnitCube()
    {
        var verts = new List<SceneVertex>(24);
        var indices = new List<uint>(36);

        void AddFace(Vector3 n, Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3)
        {
            uint b = (uint)verts.Count;
            verts.Add(new(v0, n, new(0, 0)));
            verts.Add(new(v1, n, new(1, 0)));
            verts.Add(new(v2, n, new(1, 1)));
            verts.Add(new(v3, n, new(0, 1)));
            indices.Add(b); indices.Add(b + 1); indices.Add(b + 2);
            indices.Add(b); indices.Add(b + 2); indices.Add(b + 3);
        }

        // Right-handed outward winding: cross(v1 - v0, v2 - v0) aligns with outward normal n.
        AddFace(Vector3.UnitZ, new(-1, -1, 1), new(1, -1, 1), new(1, 1, 1), new(-1, 1, 1));
        AddFace(-Vector3.UnitZ, new(1, -1, -1), new(-1, -1, -1), new(-1, 1, -1), new(1, 1, -1));
        AddFace(Vector3.UnitX, new(1, -1, 1), new(1, -1, -1), new(1, 1, -1), new(1, 1, 1));
        AddFace(-Vector3.UnitX, new(-1, -1, -1), new(-1, -1, 1), new(-1, 1, 1), new(-1, 1, -1));
        AddFace(Vector3.UnitY, new(-1, 1, 1), new(1, 1, 1), new(1, 1, -1), new(-1, 1, -1));
        AddFace(-Vector3.UnitY, new(-1, -1, -1), new(1, -1, -1), new(1, -1, 1), new(-1, -1, 1));

        return (verts.ToArray(), indices.ToArray());
    }

    private sealed class SampleV2StyleDefinition : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "test.v2.sample";
        public override LocalizedText DisplayName { get; } = LocalizedText.From("Sample V2");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                ModuleId: "v2-surface",
                HlslSource: $"#include \"{StyleV2ShaderAbi.SurfaceContractHeader}\"\n#include \"SampleV2/Helper.hlsli\"\n",
                Features: StyleV2SurfaceFeatures.CustomSurfaceEval | StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback,
                GeometryInputs: StyleV2GeometryInputs.VertexColor | StyleV2GeometryInputs.SmoothNormal | StyleV2GeometryInputs.Uv2,
                IncludeFiles: [new StyleV2ShaderIncludeFile("SampleV2/Helper.hlsli", "float3 SampleHelper(float3 c) { return c; }")]),
        ];

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole) =>
            new(
                ShaderModuleId: "v2-surface",
                SurfaceContract: new StyleV2MaterialSurfaceContract(
                    SemanticRole: semanticRole,
                    HairOnFaceShadowReceiveStrength: semanticRole == StyleV2SemanticRole.Face ? 0.9f : 0f,
                    EnableEyeOverHairStencil: semanticRole is StyleV2SemanticRole.Eye or StyleV2SemanticRole.Eyebrow));
    }
}
