// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class PmdExportDiagnosticsTests
{
    [Fact]
    public void AnalyzeRejectsNullModel()
        => Assert.Throws<ArgumentNullException>(() => PmdExportDiagnostics.Analyze(null!));

    [Fact]
    public void CleanPmdCompatibleModelAndPmdAdapterRoundtripReportZeroDiagnostics()
    {
        var clean = CreateCleanModel();
        var cleanReport = PmdExportDiagnostics.Analyze(clean);
        Assert.True(cleanReport.CanExportLosslessly);
        Assert.True(cleanReport.CanExportWithDowngrade);
        Assert.False(cleanReport.HasLimitExceeded);
        Assert.False(cleanReport.HasDataLoss);
        Assert.False(cleanReport.HasApproximation);
        Assert.Empty(cleanReport.Diagnostics);

        // Also verify a real PmdModel converted via PmdPmxAdapter produces zero diagnostics.
        var pmd = new PmdModel(
            "モデル",
            [
                new(Vector3.Zero, Vector3.UnitY, Vector2.Zero, 0, 1, 0.5f),
                new(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX, 0, 1, 0.25f),
                new(Vector3.UnitZ, Vector3.UnitY, Vector2.UnitY, 0, 1, 1f) { EdgeFlag = 1 },
            ],
            [0, 1, 2],
            [new(Vector4.One, Vector3.One, Vector3.Zero, 8f, "a.png*b.spa", 0, 3) { ToonIndex = 0, EdgeFlag = 1 }],
            [
                new("センター", -1, Vector3.Zero) { Type = 1, TailIndex = 1 },
                new("左ひざ", 0, Vector3.UnitY) { Type = 4, TailIndex = -1 },
                new("足ＩＫ", -1, Vector3.UnitY) { Type = 2, TailIndex = -1 },
                new("追従", -1, Vector3.Zero) { Type = 9, TailIndex = 1, IkParent = 50 },
            ],
            0)
        {
            Comment = "コメント",
            HasAnimationTail = true,
            HasEnglishExtension = true,
            HasToonExtension = true,
            HasPhysicsExtension = true,
            EnglishName = "model-en",
            EnglishComment = "comment-en",
            IkChains = [new(2, 1, 20, 0.25f, [1])],
            Morphs = [new("base", 0, [new(0, Vector3.Zero)]), new("笑い", 3, [new(0, new(0, 0.1f, 0))]) { EnglishName = "smile" }],
            MorphDisplay = [1],
            BoneDisplayFrames = [new("センター", [0]), new("体", [1, 2]) { EnglishName = "body" }],
            RigidBodies = [new("body0", 0, 3, 0x1234, 0, Vector3.One, Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0)],
            Joints = [new("joint0", 0, 0, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero)],
        };

        var converted = PmdPmxAdapter.Convert(pmd);
        var roundtripReport = PmdExportDiagnostics.Analyze(converted);
        Assert.True(roundtripReport.CanExportLosslessly,
            string.Join("; ", roundtripReport.Diagnostics.Select(d => $"{d.Code}:{d.Subject}:{d.Message}")));
    }

    [Fact]
    public void VertexAndBoneCountBoundariesReportLimitExceededOnlyAbove65535()
    {
        var singleVertex = CreateVertex();
        var singleBone = CreateBone("b");

        var atLimitVertices = Enumerable.Repeat(singleVertex, PmdExportDiagnostics.MaxVertexCount).ToArray();
        var atLimitBones = Enumerable.Repeat(singleBone, PmdExportDiagnostics.MaxBoneCount).ToArray();
        var atLimitReport = PmdExportDiagnostics.Analyze(CreateCleanModel(vertices: atLimitVertices, bones: atLimitBones));
        Assert.False(atLimitReport.HasLimitExceeded);
        Assert.True(atLimitReport.CanExportLosslessly);

        var overVertices = Enumerable.Repeat(singleVertex, PmdExportDiagnostics.MaxVertexCount + 1).ToArray();
        var overBones = Enumerable.Repeat(singleBone, PmdExportDiagnostics.MaxBoneCount + 1).ToArray();
        var overReport = PmdExportDiagnostics.Analyze(CreateCleanModel(vertices: overVertices, bones: overBones));
        Assert.True(overReport.HasLimitExceeded);
        Assert.False(overReport.CanExportWithDowngrade);
        Assert.Equal(2, overReport.LimitExceededCount);

        var vertDiag = Assert.Single(overReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.VertexCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, vertDiag.Severity);
        Assert.Equal(PmdExportDiagnostics.MaxVertexCount, vertDiag.Limit);
        Assert.Equal(PmdExportDiagnostics.MaxVertexCount + 1, vertDiag.Actual);

        var boneDiag = Assert.Single(overReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.BoneCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, boneDiag.Severity);
        Assert.Equal(PmdExportDiagnostics.MaxBoneCount, boneDiag.Limit);
        Assert.Equal(PmdExportDiagnostics.MaxBoneCount + 1, boneDiag.Actual);
    }

    [Fact]
    public void IkLinksMorphCountDisplayFramesAndRigidBodyGroupLimitsAreCheckedAtExactBoundaries()
    {
        // 256 IK links exceeds 255 limit; 255 is exact limit.
        var links255 = Enumerable.Repeat(new PmxIkLink(0, false, Vector3.Zero, Vector3.Zero), 255).ToArray();
        var links256 = Enumerable.Repeat(new PmxIkLink(0, false, Vector3.Zero, Vector3.Zero), 256).ToArray();
        var ikBoneAtLimit = CreateBone("ik", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikLinks: links255, ikTarget: 0);
        var ikBoneOver = CreateBone("ik", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikLinks: links256, ikTarget: 0);

        Assert.False(PmdExportDiagnostics.Analyze(CreateCleanModel(bones: [CreateBone("root"), ikBoneAtLimit])).HasLimitExceeded);
        var ikOverReport = PmdExportDiagnostics.Analyze(CreateCleanModel(bones: [CreateBone("root"), ikBoneOver]));
        var ikLinkDiag = Assert.Single(ikOverReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.IkLinkCountExceeded);
        Assert.Equal(255, ikLinkDiag.Limit);
        Assert.Equal(256, ikLinkDiag.Actual);
        Assert.Equal([1], ikLinkDiag.SampleIndices);

        // 256 morph display targets & 256 custom bone frames exceed 255 limit.
        var morphTargets256 = Enumerable.Range(0, 256).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Morph, i)).ToArray();
        var customFrames256 = Enumerable.Range(0, 256)
            .Select(i => new PmxDisplayFrame { Name = $"f{i}", EnglishName = "", Type = PmxDisplayFrameType.Default, Targets = [] })
            .ToArray();
        var frames = new List<PmxDisplayFrame>
        {
            new() { Name = "表情", EnglishName = "Expression", Type = PmxDisplayFrameType.Special, Targets = morphTargets256 },
            new() { Name = "センター", EnglishName = "", Type = PmxDisplayFrameType.Special, Targets = [new(PmxDisplayTargetType.Bone, 0)] },
        };
        frames.AddRange(customFrames256);

        var frameReport = PmdExportDiagnostics.Analyze(CreateCleanModel(displayFrames: frames));
        Assert.True(frameReport.HasCode(PmdExportDiagnosticCode.MorphDisplayCountExceeded));
        Assert.True(frameReport.HasCode(PmdExportDiagnosticCode.BoneDisplayFrameCountExceeded));

        // 65535 Position morphs exceeds 65534 (slot 0 reserved for base morph).
        var posMorph = new PmxMorph { Name = "m", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position };
        Assert.False(PmdExportDiagnostics.Analyze(
            CreateCleanModel(morphs: Enumerable.Repeat(posMorph, PmdExportDiagnostics.MaxExpressionMorphCount).ToArray())).HasLimitExceeded);
        var morphOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(morphs: Enumerable.Repeat(posMorph, PmdExportDiagnostics.MaxExpressionMorphCount + 1).ToArray()));
        var morphDiag = Assert.Single(morphOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MorphCountExceeded);
        Assert.Equal(PmdExportDiagnostics.MaxExpressionMorphCount, morphDiag.Limit);
        Assert.Equal(PmdExportDiagnostics.MaxExpressionMorphCount + 1, morphDiag.Actual);

        // RigidBody Group 15 is valid; Group 16 exceeds limit.
        var bodyOk = CreateRigidBody("rbOk", group: 15);
        var bodyBad = CreateRigidBody("rbBad", group: 16);
        Assert.False(PmdExportDiagnostics.Analyze(CreateCleanModel(rigidBodies: [bodyOk])).HasLimitExceeded);
        var bodyReport = PmdExportDiagnostics.Analyze(CreateCleanModel(rigidBodies: [bodyOk, bodyBad]));
        var groupDiag = Assert.Single(bodyReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.RigidBodyGroupExceeded);
        Assert.Equal(15, groupDiag.Limit);
        Assert.Equal(16, groupDiag.Actual);
        Assert.Equal([1], groupDiag.SampleIndices);
    }

    [Fact]
    public void AdditionalUvsBdef4SdefQdefAndVertexQuantizationAreReportedExplicitly()
    {
        var vertices = new List<PmxVertex>
        {
            CreateVertex(weightType: PmxVertexWeightType.Bdef4, additionalUvs: [Vector4.One, Vector4.UnitX]),
            CreateVertex(weightType: PmxVertexWeightType.Sdef, additionalUvs: [Vector4.One, Vector4.UnitY]),
            CreateVertex(weightType: PmxVertexWeightType.Qdef, additionalUvs: [Vector4.One, Vector4.UnitZ]),
            CreateVertex(weightType: PmxVertexWeightType.Bdef2, weight0: 0.1234f, edgeScale: 0.5f),
        };
        // Add 10 more QDEF vertices to verify bounded SampleIndices (capped at 8) with exact AffectedCount (11).
        for (int i = 0; i < 10; i++)
            vertices.Add(CreateVertex(weightType: PmxVertexWeightType.Qdef));

        var model = CreateCleanModel(additionalUvCount: 2, vertices: vertices);
        var report = PmdExportDiagnostics.Analyze(model);

        Assert.False(report.CanExportLosslessly);
        Assert.True(report.CanExportWithDowngrade);

        var uvDiag = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.AdditionalUvChannelsUnsupported);
        Assert.Equal(PmdExportDiagnosticSeverity.DataLoss, uvDiag.Severity);
        Assert.Equal(2, uvDiag.Actual);
        Assert.Equal(3, uvDiag.AffectedCount);
        Assert.Equal([0, 1, 2], uvDiag.SampleIndices);

        var bdef4Diag = Assert.Single(report.Diagnostics, d => d.Subject == "Vertices.Bdef4");
        Assert.Equal(PmdExportDiagnosticCode.UnsupportedVertexWeightType, bdef4Diag.Code);
        Assert.Equal(1, bdef4Diag.AffectedCount);
        Assert.Equal([0], bdef4Diag.SampleIndices);

        var sdefDiag = Assert.Single(report.Diagnostics, d => d.Subject == "Vertices.Sdef");
        Assert.Equal(PmdExportDiagnosticCode.UnsupportedVertexWeightType, sdefDiag.Code);
        Assert.Equal(1, sdefDiag.AffectedCount);
        Assert.Equal([1], sdefDiag.SampleIndices);

        var qdefDiag = Assert.Single(report.Diagnostics, d => d.Subject == "Vertices.Qdef");
        Assert.Equal(PmdExportDiagnosticCode.UnsupportedVertexWeightType, qdefDiag.Code);
        Assert.Equal(11, qdefDiag.AffectedCount);
        Assert.Equal(8, qdefDiag.SampleIndices.Count);
        Assert.Equal([2, 4, 5, 6, 7, 8, 9, 10], qdefDiag.SampleIndices);

        var weightQuant = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.VertexWeightQuantization);
        Assert.Equal(PmdExportDiagnosticSeverity.Approximation, weightQuant.Severity);
        Assert.Equal([3], weightQuant.SampleIndices);

        var edgeQuant = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.VertexEdgeScaleQuantization);
        Assert.Equal(PmdExportDiagnosticSeverity.Approximation, edgeQuant.Severity);
        Assert.Equal([3], edgeQuant.SampleIndices);
    }

    [Fact]
    public void NonPositionMorphTypesAndInvalidControlPanelAreReportedPerType()
    {
        PmxMorph[] morphs =
        [
            new() { Name = "group", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Group },
            new() { Name = "bone", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Bone },
            new() { Name = "uv0", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Uv },
            new() { Name = "uv1", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.AdditionalUv1 },
            new() { Name = "uv2", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.AdditionalUv2 },
            new() { Name = "uv3", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.AdditionalUv3 },
            new() { Name = "uv4", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.AdditionalUv4 },
            new() { Name = "mat", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Material },
            new() { Name = "flip", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Flip },
            new() { Name = "impulse", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Impulse },
            new() { Name = "badPanel", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Position },
        ];

        var report = PmdExportDiagnostics.Analyze(CreateCleanModel(morphs: morphs));
        var unsupportedMorphs = report.Diagnostics
            .Where(d => d.Code == PmdExportDiagnosticCode.UnsupportedMorphType)
            .ToArray();

        Assert.Equal(10, unsupportedMorphs.Length);
        Assert.All(unsupportedMorphs, d => Assert.Equal(PmdExportDiagnosticSeverity.DataLoss, d.Severity));
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.Group");
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.Bone");
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.Uv");
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.AdditionalUv1");
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.Material");
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.Flip");
        Assert.Contains(unsupportedMorphs, d => d.Subject == "Morphs.Impulse");

        var panelDiag = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.UnsupportedMorphControlPanel);
        Assert.Equal(PmdExportDiagnosticSeverity.Approximation, panelDiag.Severity);
        Assert.Equal([10], panelDiag.SampleIndices);
    }

    [Fact]
    public void PmxOnlyBoneFlagsAppendWeightsAndCustomIkLimitsAreDiagnosed()
    {
        PmxBone[] bones =
        [
            CreateBone("root"),
            CreateBone("flags", flags: PmxBoneFlags.AllowRotate
                | PmxBoneFlags.AppendTranslate
                | PmxBoneFlags.AppendLocal
                | PmxBoneFlags.LocalAxis
                | PmxBoneFlags.DeformAfterPhysics
                | PmxBoneFlags.DeformOuterParent),
            CreateBone("negAppend", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.AppendRotate, appendWeight: -0.5f),
            CreateBone("fracAppend", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.AppendRotate, appendWeight: 0.333f),
            CreateBone("customIk", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikTarget: 0,
                ikLinks: [new PmxIkLink(0, true, new(-0.5f, 0, 0), new(0.5f, 0, 0))]),
        ];

        var report = PmdExportDiagnostics.Analyze(CreateCleanModel(bones: bones));

        var flagDiags = report.Diagnostics.Where(d => d.Code == PmdExportDiagnosticCode.UnsupportedBoneFlags).ToArray();
        Assert.Equal(5, flagDiags.Length);
        Assert.Contains(flagDiags, d => d.Subject == "Bones.Flags.AppendTranslate");
        Assert.Contains(flagDiags, d => d.Subject == "Bones.Flags.AppendLocal");
        Assert.Contains(flagDiags, d => d.Subject == "Bones.Flags.LocalAxis");
        Assert.Contains(flagDiags, d => d.Subject == "Bones.Flags.DeformAfterPhysics");
        Assert.Contains(flagDiags, d => d.Subject == "Bones.Flags.DeformOuterParent");

        Assert.Contains(report.Diagnostics, d =>
            d.Code == PmdExportDiagnosticCode.BoneAppendWeightOutOfRange
            && d.Severity == PmdExportDiagnosticSeverity.DataLoss
            && d.SampleIndices.SequenceEqual([2]));

        Assert.Contains(report.Diagnostics, d =>
            d.Code == PmdExportDiagnosticCode.BoneAppendWeightOutOfRange
            && d.Severity == PmdExportDiagnosticSeverity.Approximation
            && d.SampleIndices.SequenceEqual([3]));

        var ikLimitDiag = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.UnsupportedIkLinkLimits);
        Assert.Equal(PmdExportDiagnosticSeverity.DataLoss, ikLimitDiag.Severity);
        Assert.Equal([4], ikLimitDiag.SampleIndices);
    }

    [Fact]
    public void MaterialCapabilitiesToonSlotOverflowJointTypesAndSoftBodiesAreDiagnosed()
    {
        var textures = Enumerable.Range(0, 11).Select(i => $"custom_toon_{i:00}.bmp").ToList();
        textures.Add("bad*star.png"); // index 11
        textures.Add("not_sphere.png"); // index 12

        var materials = new List<PmxMaterial>();
        for (int i = 0; i < 11; i++)
        {
            materials.Add(CreateMaterial(
                toonMode: PmxToonMode.Separate,
                toonIndex: i,
                sphereMode: i == 0 ? PmxSphereMode.SubTexture : PmxSphereMode.None,
                drawMode: i == 1
                    ? PmxDrawModeFlags.VertexColor | PmxDrawModeFlags.DrawEdge
                    : PmxDrawModeFlags.GroundShadow,
                edgeColor: i == 1 ? new Vector4(1f, 0f, 0f, 1f) : new Vector4(0f, 0f, 0f, 1f),
                edgeSize: i == 1 ? 2.5f : 1f,
                textureIndex: i == 2 ? 11 : -1,
                sphereIndex: i == 3 ? 12 : -1));
        }
        // Set material 3 sphere mode to Multiply with .png extension to trigger packing incompatibility.
        materials[3] = CreateMaterial(
            toonMode: PmxToonMode.Separate,
            toonIndex: 3,
            sphereMode: PmxSphereMode.Multiply,
            sphereIndex: 12);

        PmxJoint[] joints =
        [
            CreateJoint("ok", PmxJointType.SpringDof6),
            CreateJoint("p2p", PmxJointType.P2P),
            CreateJoint("hinge", PmxJointType.Hinge),
        ];

        PmxSoftBody[] softBodies =
        [
            new()
            {
                Name = "cloth",
                EnglishName = "",
                Type = PmxSoftBodyType.TriMesh,
                MaterialIndex = 0,
                Group = 0,
                CollisionGroup = 0xFFFF,
                Flags = PmxSoftBodyFlags.None,
                BLinkLength = 0,
                ClusterCount = 0,
                TotalMass = 1f,
                CollisionMargin = 0.05f,
                AeroModel = 0,
                Config = default,
                ClusterConfig = default,
                Iterations = default,
                MaterialConfig = default,
                Anchors = [],
                PinVertexIndices = [],
            },
        ];

        var report = PmdExportDiagnostics.Analyze(CreateCleanModel(
            textures: textures,
            materials: materials,
            joints: joints,
            softBodies: softBodies));

        Assert.True(report.HasCode(PmdExportDiagnosticCode.UnsupportedSphereMode));
        Assert.True(report.HasCode(PmdExportDiagnosticCode.UnsupportedDrawModeFlags));
        Assert.True(report.HasCode(PmdExportDiagnosticCode.MaterialEdgeStyleApproximated));
        Assert.True(report.HasCode(PmdExportDiagnosticCode.MaterialTextureFormatIncompatible));

        var toonDiag = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MaterialToonSlotsExceeded);
        Assert.Equal(10, toonDiag.Limit);
        Assert.Equal(11, toonDiag.Actual);

        var jointDiags = report.Diagnostics.Where(d => d.Code == PmdExportDiagnosticCode.UnsupportedJointType).ToArray();
        Assert.Equal(2, jointDiags.Length);
        Assert.Contains(jointDiags, d => d.Subject == "Joints.P2P" && d.SampleIndices.SequenceEqual([1]));
        Assert.Contains(jointDiags, d => d.Subject == "Joints.Hinge" && d.SampleIndices.SequenceEqual([2]));

        var softDiag = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.SoftBodiesUnsupported);
        Assert.Equal(1, softDiag.AffectedCount);
        Assert.Equal([0], softDiag.SampleIndices);
    }

    [Fact]
    public void Cp932ByteLengthLimitsNonCp932CharactersAndEmbeddedNulAreDiagnosedAcrossSections()
    {
        // 10 Japanese kanji = exact 20 CP932 bytes (valid); 11 kanji = 22 CP932 bytes (overflow!).
        string kanji20Bytes = "一二三四五六七八九十";
        string kanji22Bytes = "一二三四五六七八九十一";
        Assert.True(PmdExportDiagnostics.Analyze(CreateCleanModel(name: kanji20Bytes)).CanExportLosslessly);

        var textures = new[]
        {
            "long_diffuse_name.png", // combined with sphere exceeds 20 bytes
            "spec.spa",
            new string('t', 101) + ".bmp", // custom toon exceeds 100 bytes
        };

        var model = CreateCleanModel(
            name: kanji22Bytes,                          // 22 > 20
            englishName: "emoji🙂",                      // non-CP932
            comment: "bad\0comment",                     // embedded NUL
            englishComment: new string('c', 257),        // 257 > 256
            textures: textures,
            materials:
            [
                CreateMaterial(
                    textureIndex: 0,
                    sphereIndex: 1,
                    sphereMode: PmxSphereMode.Add,
                    toonMode: PmxToonMode.Separate,
                    toonIndex: 2),
            ],
            bones:
            [
                CreateBone(kanji22Bytes, englishName: new string('b', 21)),
            ],
            morphs:
            [
                new() { Name = new string('m', 21), EnglishName = "🙂", ControlPanel = 1, Type = PmxMorphType.Position },
            ],
            displayFrames:
            [
                new() { Name = "センター", EnglishName = "", Type = PmxDisplayFrameType.Special, Targets = [] },
                new() { Name = new string('f', 51), EnglishName = new string('e', 51), Type = PmxDisplayFrameType.Default, Targets = [] },
            ],
            rigidBodies:
            [
                CreateRigidBody(new string('r', 21)),
            ],
            joints:
            [
                CreateJoint("j\0bad", PmxJointType.SpringDof6),
            ]);

        var report = PmdExportDiagnostics.Analyze(model);

        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Model.Name" && d.Limit == 20 && d.Actual == 22);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextNotCp932Encodable && d.Subject == "Model.EnglishName");
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextContainsNul && d.Subject == "Model.Comment");
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Model.EnglishComment" && d.Limit == 256 && d.Actual == 257);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Materials.Texture" && d.Limit == 20 && d.Actual == 30);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "ToonTextures" && d.Limit == 100 && d.Actual == 105);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Bones.Name" && d.Limit == 20 && d.Actual == 22);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Bones.EnglishName" && d.Limit == 20 && d.Actual == 21);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Morphs.Name" && d.Limit == 20 && d.Actual == 21);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextNotCp932Encodable && d.Subject == "Morphs.EnglishName");
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "DisplayFrames.Name" && d.Limit == 50 && d.Actual == 51);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "DisplayFrames.EnglishName" && d.Limit == 50 && d.Actual == 51);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "RigidBodies.Name" && d.Limit == 20 && d.Actual == 21);
        Assert.Contains(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextContainsNul && d.Subject == "Joints.Name");
    }

    private static PmxModel CreateCleanModel(
        string name = "model",
        string englishName = "",
        string comment = "",
        string englishComment = "",
        int additionalUvCount = 0,
        IReadOnlyList<PmxVertex>? vertices = null,
        IReadOnlyList<PmxTriangle>? faces = null,
        IReadOnlyList<string>? textures = null,
        IReadOnlyList<PmxMaterial>? materials = null,
        IReadOnlyList<PmxBone>? bones = null,
        IReadOnlyList<PmxMorph>? morphs = null,
        IReadOnlyList<PmxDisplayFrame>? displayFrames = null,
        IReadOnlyList<PmxRigidBody>? rigidBodies = null,
        IReadOnlyList<PmxJoint>? joints = null,
        IReadOnlyList<PmxSoftBody>? softBodies = null)
        => new()
        {
            Header = new()
            {
                Version = 2.0f,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = additionalUvCount,
                VertexIndexSize = 4,
                TextureIndexSize = 4,
                MaterialIndexSize = 4,
                BoneIndexSize = 4,
                MorphIndexSize = 4,
                RigidBodyIndexSize = 4,
            },
            Name = name,
            EnglishName = englishName,
            Comment = comment,
            EnglishComment = englishComment,
            Vertices = vertices ?? [CreateVertex(), CreateVertex(), CreateVertex()],
            Faces = faces ?? [new PmxTriangle(0, 1, 2)],
            Textures = textures ?? [],
            Materials = materials ?? [CreateMaterial()],
            Bones = bones ?? [CreateBone("root")],
            Morphs = morphs ?? [],
            DisplayFrames = displayFrames ?? [],
            RigidBodies = rigidBodies ?? [],
            Joints = joints ?? [],
            SoftBodies = softBodies ?? [],
        };

    private static PmxVertex CreateVertex(
        PmxVertexWeightType weightType = PmxVertexWeightType.Bdef2,
        float weight0 = 0.5f,
        float edgeScale = 1f,
        IReadOnlyList<Vector4>? additionalUvs = null)
        => new()
        {
            Position = Vector3.Zero,
            Normal = Vector3.UnitY,
            Uv = Vector2.Zero,
            AdditionalUvs = additionalUvs ?? [],
            WeightType = weightType,
            BoneIndices = [0, 0, -1, -1],
            BoneWeights = [weight0, 1f - weight0, 0f, 0f],
            EdgeScale = edgeScale,
        };

    private static PmxBone CreateBone(
        string name,
        string englishName = "",
        PmxBoneFlags flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible,
        float appendWeight = 0f,
        int ikTarget = -1,
        IReadOnlyList<PmxIkLink>? ikLinks = null)
        => new()
        {
            Name = name,
            EnglishName = englishName,
            Position = Vector3.Zero,
            ParentIndex = -1,
            DeformDepth = 0,
            Flags = flags,
            AppendBoneIndex = flags.HasFlag(PmxBoneFlags.AppendRotate) ? 0 : -1,
            AppendWeight = appendWeight,
            IkTargetBoneIndex = ikTarget,
            IkIterationCount = flags.HasFlag(PmxBoneFlags.Ik) ? 8 : 0,
            IkLimit = flags.HasFlag(PmxBoneFlags.Ik) ? 1f : 0f,
            IkLinks = ikLinks ?? [],
        };

    private static PmxMaterial CreateMaterial(
        int textureIndex = -1,
        int sphereIndex = -1,
        PmxSphereMode sphereMode = PmxSphereMode.None,
        PmxToonMode toonMode = PmxToonMode.Common,
        int toonIndex = 0,
        PmxDrawModeFlags drawMode = PmxDrawModeFlags.GroundShadow,
        Vector4? edgeColor = null,
        float edgeSize = 1f)
        => new()
        {
            Name = "mat",
            EnglishName = "",
            Diffuse = Vector4.One,
            Specular = Vector3.Zero,
            SpecularPower = 1f,
            Ambient = Vector3.Zero,
            DrawMode = drawMode,
            EdgeColor = edgeColor ?? new Vector4(0f, 0f, 0f, 1f),
            EdgeSize = edgeSize,
            TextureIndex = textureIndex,
            SphereTextureIndex = sphereIndex,
            SphereMode = sphereMode,
            ToonMode = toonMode,
            ToonTextureIndex = toonIndex,
            Memo = "",
            FaceVertexCount = 3,
        };

    private static PmxRigidBody CreateRigidBody(string name, byte group = 0)
        => new()
        {
            Name = name,
            EnglishName = "",
            BoneIndex = 0,
            Group = group,
            CollisionGroup = 0xFFFF,
            Shape = PmxRigidBodyShape.Sphere,
            ShapeSize = Vector3.One,
            Translation = Vector3.Zero,
            Rotation = Vector3.Zero,
            Mass = 1f,
            TranslationDamping = 0f,
            RotationDamping = 0f,
            Repulsion = 0f,
            Friction = 0f,
            Operation = PmxRigidBodyOperation.Static,
        };

    private static PmxJoint CreateJoint(string name, PmxJointType type)
        => new()
        {
            Name = name,
            EnglishName = "",
            Type = type,
            RigidBodyAIndex = 0,
            RigidBodyBIndex = 0,
            Translation = Vector3.Zero,
            Rotation = Vector3.Zero,
            TranslationLowerLimit = Vector3.Zero,
            TranslationUpperLimit = Vector3.Zero,
            RotationLowerLimit = Vector3.Zero,
            RotationUpperLimit = Vector3.Zero,
            SpringTranslationFactor = Vector3.Zero,
            SpringRotationFactor = Vector3.Zero,
        };
}
