// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class PmxCharacterRigAdapterTests
{
    [Theory]
    // Original 9.32 PMX loader working values. Its single-precision pi makes the toe minimum 39, not 40.
    [InlineData(40, 2.0000007f, 40, .5000001788139343f)]
    [InlineData(3, .31415927f, 39, .07853981852531433f)]
    [InlineData(0, 1f, 12, .25f)]
    [InlineData(3, 0f, 3, 0f)]
    [InlineData(3, .001f, 360, .00025f)]
    [InlineData(2048, .001f, 2048, .00025f)]
    public void PmxParametersMatchOriginalLoaderWithoutChangingRawModel(
        int rawIterations, float rawLimit, int expectedIterations, float expectedLimit)
    {
        var model = Model(rawIterations, rawLimit);
        var ik = PmxCharacterRigAdapter.Convert(model, Rest(model)).Bones[2].Ik!;

        Assert.Equal(expectedIterations, ik.Iterations);
        Assert.Equal(expectedLimit, ik.AngleLimit);
        Assert.Equal(IkAnglePolicy.Mmd, ik.AnglePolicy);
        Assert.Equal(rawIterations, model.Bones[2].IkIterationCount);
        Assert.Equal(rawLimit, model.Bones[2].IkLimit);
    }

    [Theory]
    [InlineData(-1, 1f)]
    [InlineData(2049, 1f)]
    [InlineData(65535, 1f)]
    [InlineData(65536, 1f)]
    [InlineData(3, -1f)]
    [InlineData(3, 8f)]
    [InlineData(3, float.NaN)]
    [InlineData(3, float.PositiveInfinity)]
    public void NormalizationDoesNotHideInvalidRawParameters(int iterations, float limit)
    {
        var model = Model(iterations, limit);
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxCharacterRigAdapter.Convert(model, Rest(model)));
    }

    [Fact]
    public void PmdConversionRestoresItsAngleBeforeApplyingTheSharedLoaderMinimum()
    {
        var vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }
            .Select(position => new ModelVertex(position, Vector3.UnitZ, Vector2.Zero, 0, 0, 1)).ToArray();
        var source = new PmdModel("pmd", vertices, [0, 1, 2],
            [new(Vector4.One, Vector3.Zero, Vector3.Zero, 1, "", 0, 3)],
            [new("link", -1, Vector3.Zero), new("tip", 0, Vector3.UnitX), new("goal", -1, Vector3.UnitY)], 0)
        {
            IkChains = [new(2, 1, 8, .25f, [0])]
        };
        var model = PmdPmxAdapter.Convert(source);
        // PmdPmxAdapter already multiplies the PMD angle by four for the raw PMX representation.
        Assert.Equal(1f, model.Bones[2].IkLimit);
        var ik = PmxCharacterRigAdapter.Convert(model, Rest(model)).Bones[2].Ik!;
        Assert.Equal(.25f, ik.AngleLimit);
        Assert.Equal(12, ik.Iterations);
        Assert.Equal(8, source.IkChains[0].Iterations);
        Assert.Equal(.25f, source.IkChains[0].AngleLimit);
    }

    [Fact]
    public void NormalizesNonUnitPmxSkinWeightsWithoutMutatingRawModel()
    {
        var template = EditedMotionProjectTests.Model();
        var rawWeights = new float[] { 0.33f, 0.33f, 0.33f, 0f };
        var vertices = new PmxVertex[]
        {
            // BDEF4 sum = 0.99 (common PMXEditor/Blender export truncation)
            Vertex(PmxVertexWeightType.Bdef4, [0, 1, 2, -1], rawWeights),
            // BDEF4 sum = 2.0
            Vertex(PmxVertexWeightType.Bdef4, [0, 1, 2, 0], [0.5f, 0.5f, 0.5f, 0.5f]),
            // QDEF sum = 0.8
            Vertex(PmxVertexWeightType.Qdef, [0, 1, -1, -1], [0.4f, 0.4f, 0f, 0f]),
            // BDEF4 with residual weight on unassigned (-1) slot
            Vertex(PmxVertexWeightType.Bdef4, [1, -1, 2, -1], [0.3f, 0.4f, 0.3f, 0f]),
            // BDEF2 with slight >1 / <0 float overshoot
            Vertex(PmxVertexWeightType.Bdef2, [0, 1, -1, -1], [1.001f, -0.001f, 0f, 0f]),
            // SDEF with one unassigned (-1) bone downgrades cleanly to BDEF1 on the valid bone
            Vertex(PmxVertexWeightType.Sdef, [-1, 2, -1, -1], [0.4f, 0.6f, 0f, 0f], Vector3.Zero, Vector3.UnitX, Vector3.UnitY),
            // Zero-weight vertex with valid bone falls back to first valid bone
            Vertex(PmxVertexWeightType.Bdef4, [2, 1, -1, -1], [0f, 0f, 0f, 0f]),
            // All-unassigned (-1) zero-weight vertex falls back to root bone 0
            Vertex(PmxVertexWeightType.Bdef4, [-1, -1, -1, -1], [0f, 0f, 0f, 0f]),
        };

        var model = ModelWithVertices(template, vertices);
        var rig = PmxCharacterRigAdapter.Convert(model, Rest(model));

        // Raw PMX weights remain untouched.
        Assert.Equal([0.33f, 0.33f, 0.33f, 0f], rawWeights);

        // 0: BDEF4 0.99 -> 1/3 each
        Assert.Equal(SkinningKind.Bdef4, rig.Bindings[0].Kind);
        Assert.Equal(1f / 3f, rig.Bindings[0].Weights.X, 4);
        Assert.Equal(1f / 3f, rig.Bindings[0].Weights.Y, 4);
        Assert.Equal(1f / 3f, rig.Bindings[0].Weights.Z, 4);
        Assert.Equal(0f, rig.Bindings[0].Weights.W);

        // 1: BDEF4 2.0 -> 0.25 each
        Assert.Equal(new Vector4(0.25f), rig.Bindings[1].Weights);

        // 2: QDEF 0.8 -> preserves QDEF and normalizes to 0.5 / 0.5
        Assert.Equal(SkinningKind.Qdef, rig.Bindings[2].Kind);
        Assert.Equal(new Vector4(0.5f, 0.5f, 0f, 0f), rig.Bindings[2].Weights);

        // 3: residual weight on bone -1 dropped, remaining valid slots renormalized
        Assert.Equal(new Vector4(0.5f, 0f, 0.5f, 0f), rig.Bindings[3].Weights);

        // 4: BDEF2 overshoot clamped & normalized
        Assert.Equal(SkinningKind.Bdef2, rig.Bindings[4].Kind);
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), rig.Bindings[4].Weights);

        // 5: SDEF missing bone0 downgraded to BDEF1 on bone 2
        Assert.Equal(SkinningKind.Bdef1, rig.Bindings[5].Kind);
        Assert.Equal(2, rig.Bindings[5].Bone0);
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), rig.Bindings[5].Weights);

        // 6: zero-weight vertex uses first valid bone (2)
        Assert.Equal(SkinningKind.Bdef1, rig.Bindings[6].Kind);
        Assert.Equal(2, rig.Bindings[6].Bone0);
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), rig.Bindings[6].Weights);

        // 7: all-unassigned vertex falls back to root bone 0
        Assert.Equal(SkinningKind.Bdef1, rig.Bindings[7].Kind);
        Assert.Equal(0, rig.Bindings[7].Bone0);
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), rig.Bindings[7].Weights);

        // Verify CharacterAnimator skins the normalized rig cleanly without throwing.
        var animator = new CharacterAnimator(rig, new([]));
        var pose = animator.Sample(0);
        Assert.Equal(vertices.Length, pose.Vertices.Length);
    }

    [Fact]
    public void SkinWeightNormalizationStillRejectsMalformedWeightsAndBoneIndices()
    {
        var template = EditedMotionProjectTests.Model();

        // Non-finite weight
        var nanModel = ModelWithVertices(template, [Vertex(PmxVertexWeightType.Bdef4, [0, -1, -1, -1], [float.NaN, 0f, 0f, 0f])]);
        Assert.Throws<ArgumentException>(() => PmxCharacterRigAdapter.Convert(nanModel, Rest(nanModel)));

        // Out-of-range positive bone index
        var oobBoneModel = ModelWithVertices(template, [Vertex(PmxVertexWeightType.Bdef4, [99, -1, -1, -1], [1f, 0f, 0f, 0f])]);
        Assert.Throws<ArgumentException>(() => PmxCharacterRigAdapter.Convert(oobBoneModel, Rest(oobBoneModel)));

        // Invalid negative bone index (< -1)
        var negBoneModel = ModelWithVertices(template, [Vertex(PmxVertexWeightType.Bdef4, [-2, 0, -1, -1], [0.5f, 0.5f, 0f, 0f])]);
        Assert.Throws<ArgumentException>(() => PmxCharacterRigAdapter.Convert(negBoneModel, Rest(negBoneModel)));

        // Non-zero weight in an inactive slot (BDEF1 slot 1)
        var inactiveSlotModel = ModelWithVertices(template, [Vertex(PmxVertexWeightType.Bdef1, [0, 1, -1, -1], [0.5f, 0.5f, 0f, 0f])]);
        Assert.Throws<ArgumentException>(() => PmxCharacterRigAdapter.Convert(inactiveSlotModel, Rest(inactiveSlotModel)));

        // Non-finite SDEF coordinates must still fail even if a bone is -1
        var nanSdefModel = ModelWithVertices(template, [Vertex(PmxVertexWeightType.Sdef, [-1, 0, -1, -1], [0.5f, 0.5f, 0f, 0f], new(float.NaN, 0, 0))]);
        Assert.Throws<ArgumentException>(() => PmxCharacterRigAdapter.Convert(nanSdefModel, Rest(nanSdefModel)));
    }

    private static PmxVertex Vertex(
        PmxVertexWeightType type,
        int[] bones,
        float[] weights,
        Vector3 sdefC = default,
        Vector3 sdefR0 = default,
        Vector3 sdefR1 = default) => new()
    {
        Position = Vector3.Zero,
        Normal = Vector3.UnitZ,
        Uv = Vector2.Zero,
        AdditionalUvs = [],
        WeightType = type,
        BoneIndices = bones,
        BoneWeights = weights,
        SdefC = sdefC,
        SdefR0 = sdefR0,
        SdefR1 = sdefR1,
        EdgeScale = 1f,
    };

    private static PmxModel ModelWithVertices(PmxModel template, PmxVertex[] vertices)
    {
        int faceCount = Math.Max(1, (vertices.Length + 2) / 3);
        var faces = Enumerable.Range(0, faceCount)
            .Select(i => new PmxTriangle(
                Math.Min(i * 3, vertices.Length - 1),
                Math.Min(i * 3 + 1, vertices.Length - 1),
                Math.Min(i * 3 + 2, vertices.Length - 1)))
            .ToArray();
        return new()
        {
            Header = template.Header, Name = template.Name, EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = vertices, Faces = faces, Textures = template.Textures,
            Materials = [new() { Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero,
                SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero,
                EdgeSize = 0, TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = faces.Length * 3 }],
            Bones =
            [
                new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.None },
                new() { Name = "b1", EnglishName = "", Position = Vector3.UnitX, ParentIndex = 0, DeformDepth = 0, Flags = PmxBoneFlags.None },
                new() { Name = "b2", EnglishName = "", Position = Vector3.UnitY, ParentIndex = 1, DeformDepth = 0, Flags = PmxBoneFlags.None },
            ],
            Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
        };
    }

    private static SceneSnapshot Rest(PmxModel model) => EditedMotionProjectTests.Rest(model).Surface.Snapshot;

    private static PmxModel Model(int iterations, float limit)
    {
        var template = EditedMotionProjectTests.Model();
        return new()
        {
            Header = template.Header, Name = template.Name, EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = template.Vertices, Faces = template.Faces, Textures = template.Textures, Materials = template.Materials,
            Bones =
            [
                new() { Name = "link", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.None },
                new() { Name = "tip", EnglishName = "", Position = Vector3.UnitX, ParentIndex = 0, DeformDepth = 0, Flags = PmxBoneFlags.None },
                new() { Name = "goal", EnglishName = "", Position = Vector3.UnitY, ParentIndex = -1, DeformDepth = 0,
                    Flags = PmxBoneFlags.Ik, IkTargetBoneIndex = 1, IkIterationCount = iterations, IkLimit = limit,
                    IkLinks = [new(0, false, default, default)] }
            ],
            Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
        };
    }
}
