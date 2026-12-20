// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Core;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ModernV2RendererCollaboratorsTests
{
    private static SceneSnapshot CreateTriangleScene(
        int vertexCount = 3,
        uint[]? indices = null,
        SceneMaterial[]? materials = null,
        Matrix4x4? world = null)
    {
        var vertices = new SceneVertex[vertexCount];
        for (int i = 0; i < vertexCount; i++)
            vertices[i] = new SceneVertex(new Vector3(i, i % 2, 0f), Vector3.UnitZ, Vector2.Zero);

        indices ??= [0u, 1u, 2u];
        materials ??=
        [
            new SceneMaterial(
                "body",
                StartIndex: 0,
                IndexCount: indices.Length,
                Diffuse: Vector4.One,
                Specular: Vector3.Zero,
                Ambient: new Vector3(0.5f, 0.5f, 0.5f),
                Shininess: 5f),
        ];

        return new SceneSnapshot(vertices, indices, materials, world: world);
    }

    [Fact]
    public void ModernV2RendererDelegatesToDedicatedNonPartialCollaboratorsAndOwnsNoVelocityHistoryFields()
    {
        var rendererType = typeof(ModernV2Renderer);
        var velocityType = typeof(ModernV2VelocityHistory);
        var constantsBuilderType = typeof(ModernV2FrameConstantsBuilder);
        var composerType = typeof(ModernV2RenderGraphComposer);
        var auxiliaryType = typeof(ModernV2AuxiliaryModeRecorder);

        Assert.True(rendererType.IsSealed);
        Assert.True(velocityType.IsSealed);
        Assert.True(typeof(IDisposable).IsAssignableFrom(velocityType));
        Assert.True(constantsBuilderType.IsSealed);
        Assert.True(composerType.IsSealed);
        Assert.True(auxiliaryType.IsSealed);

        var rendererFields = rendererType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Contains(rendererFields, f => f.FieldType == velocityType);
        Assert.Contains(rendererFields, f => f.FieldType == constantsBuilderType);
        Assert.Contains(rendererFields, f => f.FieldType == composerType);
        Assert.Contains(rendererFields, f => f.FieldType == auxiliaryType);

        // Velocity/vertex history state must live exclusively inside ModernV2VelocityHistory.
        Assert.DoesNotContain(rendererFields, f =>
            f.Name.StartsWith("committedPrev", StringComparison.Ordinal)
            || f.Name.StartsWith("pending", StringComparison.Ordinal)
            || f.Name.StartsWith("stagingPrev", StringComparison.Ordinal)
            || f.Name.StartsWith("hasCommittedPrev", StringComparison.Ordinal)
            || f.Name.StartsWith("hasPendingCommit", StringComparison.Ordinal));

        var velocityFields = velocityType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.Contains(velocityFields, f => f.Name == "committedPrevVertexBuffer");
        Assert.Contains(velocityFields, f => f.Name == "stagingPrevVertexBuffer");
        Assert.Contains(velocityFields, f => f.Name == "pendingNewStagingVertexBuffer");
        Assert.Contains(velocityFields, f => f.Name == "pendingPrevVertexCopied");
    }

    [Fact]
    public void CollaboratorConstructorsRejectNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new ModernV2VelocityHistory(null!));
        Assert.Throws<ArgumentNullException>(() => new ModernV2FrameConstantsBuilder(null!, null!, null!));
        Assert.Throws<ArgumentNullException>(() => new ModernV2RenderGraphComposer(null!, null!, null!, null!, null!));
        Assert.Throws<ArgumentNullException>(() => new ModernV2AuxiliaryModeRecorder(
            null!, null!, null!, null!, null!, null!, null!, null!, null!));
    }

    [Fact]
    public void VelocityHistoryTopologyHashIsDeterministicAndSensitiveToTopologyChanges()
    {
        var baseScene = CreateTriangleScene();
        ulong hash1 = ModernV2VelocityHistory.ComputeVertexTopologyHash(baseScene);
        ulong hash2 = ModernV2VelocityHistory.ComputeVertexTopologyHash(CreateTriangleScene());
        Assert.Equal(hash1, hash2);

        var moreVertices = CreateTriangleScene(vertexCount: 4);
        Assert.NotEqual(hash1, ModernV2VelocityHistory.ComputeVertexTopologyHash(moreVertices));

        var twoTriangles = CreateTriangleScene(vertexCount: 4, indices: [0u, 1u, 2u, 1u, 3u, 2u]);
        Assert.NotEqual(hash1, ModernV2VelocityHistory.ComputeVertexTopologyHash(twoTriangles));

        var splitMaterials = CreateTriangleScene(
            vertexCount: 4,
            indices: [0u, 1u, 2u, 1u, 3u, 2u],
            materials:
            [
                new SceneMaterial("partA", 0, 3, Vector4.One, Vector3.Zero, new Vector3(0.5f), 5f),
                new SceneMaterial("partB", 3, 3, Vector4.One, Vector3.Zero, new Vector3(0.5f), 5f),
            ]);
        Assert.NotEqual(
            ModernV2VelocityHistory.ComputeVertexTopologyHash(twoTriangles),
            ModernV2VelocityHistory.ComputeVertexTopologyHash(splitMaterials));
    }

    [Fact]
    public void VelocityHistoryStaticMotionReturnsCurrentTransformsAndClearsBufferWhenEmpty()
    {
        var world = Matrix4x4.CreateTranslation(1f, 2f, 3f);
        var scene = CreateTriangleScene(world: world);
        var viewProj = Matrix4x4.CreateScale(2f, 3f, 4f);

        var motion = ModernV2VelocityHistory.CreateStaticMotion(scene, viewProj, currentVertexBuffer: null, emptyScene: true);
        Assert.Equal(viewProj, motion.PrevViewProj);
        Assert.Equal(world, motion.PrevWorld);
        Assert.Equal(Vector2.Zero, motion.PrevJitter);
        Assert.Equal(0UL, motion.TopologyHash);
        Assert.Null(motion.PrevVertexBuffer);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void FrameConstantsBuilderComputesInvertibleCameraMatricesWithExpectedDepthConvention(
        bool leftHanded, bool perspective, bool reverseZ)
    {
        var camera = new SceneCamera(
            Eye: new Vector3(0f, 10f, leftHanded ? -20f : 20f),
            Target: new Vector3(0f, 10f, 0f),
            Up: Vector3.UnitY,
            VerticalFovDegrees: perspective ? 45f : null,
            OrthographicHeight: 16f,
            Near: 0.5f,
            Far: 100f,
            LeftHanded: leftHanded)
        {
            ProjectionJitterPixels = new Vector2(0.25f, -0.5f),
        };

        var matrices = ModernV2FrameConstantsBuilder.ComputeCameraMatrices(camera, width: 1280, height: 720, reverseZ: reverseZ);
        var product = matrices.ViewProj * matrices.InvViewProj;
        Assert.InRange(MathF.Abs(product.M11 - 1f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(product.M22 - 1f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(product.M33 - 1f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(product.M44 - 1f), 0f, 1e-4f);

        var forward = Vector3.Normalize(camera.Target - camera.Eye);
        var nearWorld = camera.Eye + forward * camera.Near;
        var farWorld = camera.Eye + forward * camera.Far;

        var nearClip = Vector4.Transform(new Vector4(nearWorld, 1f), matrices.ViewProj);
        var farClip = Vector4.Transform(new Vector4(farWorld, 1f), matrices.ViewProj);
        float nearNdcZ = nearClip.Z / nearClip.W;
        float farNdcZ = farClip.Z / farClip.W;

        if (reverseZ)
        {
            Assert.InRange(nearNdcZ, 0.999f, 1.001f);
            Assert.InRange(farNdcZ, -0.001f, 0.001f);
        }
        else
        {
            Assert.InRange(nearNdcZ, -0.001f, 0.001f);
            Assert.InRange(farNdcZ, 0.999f, 1.001f);
        }
    }

    [Fact]
    public void FrameConstantsBuilderPatchesShadowIndicesAndBuildsDisplayConstantsAccurately()
    {
        var cb = new ModernV2FrameConstants
        {
            AuxResourceIndices = new UInt4(99u, 12u, 34u, 56u),
        };
        var srvs = new ModernV2ShadowSrvBindings(Pcsm: 10u, Csm0: 11u, Csm1: 12u, Csm2: 13u, HairDepth: 14u, NativeShadow: 15u);

        ModernV2FrameConstantsBuilder.PatchShadowFrameConstants(
            ref cb,
            nativeShadowMatricesBufferSrv: 20u,
            nativeShadowAtlasColumns: 4,
            nativeShadowAtlasRows: 2,
            in srvs);

        Assert.Equal(new UInt4(10u, 11u, 12u, 13u), cb.ShadowTexIndices);
        Assert.Equal(new UInt4(14u, 12u, 34u, 56u), cb.AuxResourceIndices);
        Assert.Equal(new UInt4(15u, 20u, 4u, 2u), cb.NativeShadowMeta);

        var displayCb = ModernV2FrameConstantsBuilder.BuildDisplayOnlyFrameConstants(
            displayWidth: 800,
            displayHeight: 400,
            totalExposureEv: 15f,
            toneMappingMode: ModernV2ToneMappingMode.AgX);
        Assert.Equal(new Vector4(800f, 400f, 1f / 800f, 1f / 400f), displayCb.ViewportMetrics);
        Assert.Equal(MathF.Pow(2f, 10f), displayCb.ToneMapParams.X, precision: 3);
        Assert.Equal((float)(uint)ModernV2ToneMappingMode.AgX, displayCb.ToneMapParams.Y);
        Assert.Equal(Vector4.One, displayCb.ToneMapTints);
        Assert.Equal(new UInt4(uint.MaxValue, uint.MaxValue, 0u, 0u), displayCb.NativeShadowMeta);

        var minimalCb = ModernV2FrameConstantsBuilder.BuildMinimalViewportFrameConstants(640, 360);
        Assert.Equal(new Vector4(640f, 360f, 1f / 640f, 1f / 360f), minimalCb.ViewportMetrics);
        Assert.Equal(new UInt4(uint.MaxValue, uint.MaxValue, 0u, 0u), minimalCb.NativeShadowMeta);

        Assert.True(ModernV2FrameConstantsBuilder.IsContactShadowEnabled(
            ModernV2ShadowOptions.Default with { EnableContactShadow = true, ContactShadowStrength = 0.25f }));
        Assert.False(ModernV2FrameConstantsBuilder.IsContactShadowEnabled(
            ModernV2ShadowOptions.Default with { EnableContactShadow = false, ContactShadowStrength = 0.25f }));
        Assert.False(ModernV2FrameConstantsBuilder.IsContactShadowEnabled(
            ModernV2ShadowOptions.Default with { EnableContactShadow = true, ContactShadowStrength = 0f }));
    }

    [Fact]
    public void RenderGraphComposerCombinesExecutionStatisticsAdditively()
    {
        var a = new RgExecutionStatistics(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12);
        var b = new RgExecutionStatistics(10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120);

        var combined = ModernV2RenderGraphComposer.CombineRenderGraphStatistics(a, b);
        var viaFacade = ModernV2Renderer.CombineRenderGraphStatistics(a, b);

        Assert.Equal(combined, viaFacade);
        Assert.Equal(new RgExecutionStatistics(11, 22, 33, 44, 55, 66, 77, 88, 99, 110, 121, 132), combined);
    }
}
