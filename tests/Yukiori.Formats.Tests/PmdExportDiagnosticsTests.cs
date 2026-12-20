// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections;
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
        // Independent PMD 1.0 binary spec literals (do not reference PmdExportDiagnostics.Max* constants).
        var singleVertex = CreateVertex();
        var singleBone = CreateBone("b");

        var atLimitReport = PmdExportDiagnostics.Analyze(CreateCleanModel(
            vertices: new RepeatReadOnlyList<PmxVertex>(singleVertex, 65_535),
            bones: new RepeatReadOnlyList<PmxBone>(singleBone, 65_535)));
        Assert.False(atLimitReport.HasLimitExceeded);
        Assert.True(atLimitReport.CanExportLosslessly);

        var overReport = PmdExportDiagnostics.Analyze(CreateCleanModel(
            vertices: new RepeatReadOnlyList<PmxVertex>(singleVertex, 65_536),
            bones: new RepeatReadOnlyList<PmxBone>(singleBone, 65_536)));
        Assert.True(overReport.HasLimitExceeded);
        Assert.False(overReport.CanExportWithDowngrade);
        Assert.Equal(2, overReport.LimitExceededCount);

        var vertDiag = Assert.Single(overReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.VertexCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, vertDiag.Severity);
        Assert.Equal(65_535, vertDiag.Limit);
        Assert.Equal(65_536, vertDiag.Actual);

        var boneDiag = Assert.Single(overReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.BoneCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, boneDiag.Severity);
        Assert.Equal(65_535, boneDiag.Limit);
        Assert.Equal(65_536, boneDiag.Actual);
    }

    [Fact]
    public void IndexMaterialIkChainDisplayBoneRigidBodyAndJointLimitsAreCheckedAtExactBoundaries()
    {
        // 1) IndexCountExceeded: 6,666,666 triangles = 19,999,998 indices (valid); 6,666,667 = 20,000,001 (overflow).
        var tri = new PmxTriangle(0, 1, 2);
        Assert.True(PmdExportDiagnostics.Analyze(
            CreateCleanModel(faces: new RepeatReadOnlyList<PmxTriangle>(tri, 6_666_666))).CanExportLosslessly);
        var indexOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(faces: new RepeatReadOnlyList<PmxTriangle>(tri, 6_666_667)));
        var indexDiag = Assert.Single(indexOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.IndexCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, indexDiag.Severity);
        Assert.Equal(20_000_000L, indexDiag.Limit);
        Assert.Equal(20_000_001L, indexDiag.Actual);
        Assert.False(indexOver.CanExportWithDowngrade);

        // 2) MaterialCountExceeded: 100,000 valid; 100,001 overflow.
        var mat = CreateMaterial();
        Assert.True(PmdExportDiagnostics.Analyze(
            CreateCleanModel(materials: new RepeatReadOnlyList<PmxMaterial>(mat, 100_000))).CanExportLosslessly);
        var matOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(materials: new RepeatReadOnlyList<PmxMaterial>(mat, 100_001)));
        var matDiag = Assert.Single(matOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MaterialCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, matDiag.Severity);
        Assert.Equal(100_000, matDiag.Limit);
        Assert.Equal(100_001, matDiag.Actual);

        // 3) IkChainCountExceeded: 65,535 IK chains valid; 65,536 overflow.
        var ikBone = CreateBone("ik", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikTarget: 0);
        Assert.True(PmdExportDiagnostics.Analyze(
            CreateCleanModel(bones: new RepeatReadOnlyList<PmxBone>(ikBone, 65_535))).CanExportLosslessly);
        var ikOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(bones: new RepeatReadOnlyList<PmxBone>(ikBone, 65_536)));
        var ikDiag = Assert.Single(ikOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.IkChainCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, ikDiag.Severity);
        Assert.Equal(65_535, ikDiag.Limit);
        Assert.Equal(65_536, ikDiag.Actual);
        Assert.True(ikOver.HasCode(PmdExportDiagnosticCode.BoneCountExceeded));

        // 4) DisplayBoneCountExceeded: 20,000,000 entries valid; 20,000,001 overflow (O(1) memory virtual list).
        var boneTarget = new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0);
        var displayAtLimit = new PmxDisplayFrame
        {
            Name = "センター",
            EnglishName = "",
            Type = PmxDisplayFrameType.Special,
            Targets = new RepeatReadOnlyList<PmxDisplayTarget>(boneTarget, 20_000_000),
        };
        var displayOverLimit = new PmxDisplayFrame
        {
            Name = "センター",
            EnglishName = "",
            Type = PmxDisplayFrameType.Special,
            Targets = new RepeatReadOnlyList<PmxDisplayTarget>(boneTarget, 20_000_001),
        };
        Assert.True(PmdExportDiagnostics.Analyze(CreateCleanModel(displayFrames: [displayAtLimit])).CanExportLosslessly);
        var displayBoneOver = PmdExportDiagnostics.Analyze(CreateCleanModel(displayFrames: [displayOverLimit]));
        var displayBoneDiag = Assert.Single(displayBoneOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.DisplayBoneCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, displayBoneDiag.Severity);
        Assert.Equal(20_000_000L, displayBoneDiag.Limit);
        Assert.Equal(20_000_001L, displayBoneDiag.Actual);

        // 5) RigidBodyCountExceeded: 100,000 valid; 100,001 overflow.
        var body = CreateRigidBody("rb");
        Assert.True(PmdExportDiagnostics.Analyze(
            CreateCleanModel(rigidBodies: new RepeatReadOnlyList<PmxRigidBody>(body, 100_000))).CanExportLosslessly);
        var bodyOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(rigidBodies: new RepeatReadOnlyList<PmxRigidBody>(body, 100_001)));
        var bodyDiag = Assert.Single(bodyOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.RigidBodyCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, bodyDiag.Severity);
        Assert.Equal(100_000, bodyDiag.Limit);
        Assert.Equal(100_001, bodyDiag.Actual);

        // 6) JointCountExceeded: 100,000 valid; 100,001 overflow.
        var joint = CreateJoint("jt", PmxJointType.SpringDof6);
        Assert.True(PmdExportDiagnostics.Analyze(
            CreateCleanModel(joints: new RepeatReadOnlyList<PmxJoint>(joint, 100_000))).CanExportLosslessly);
        var jointOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(joints: new RepeatReadOnlyList<PmxJoint>(joint, 100_001)));
        var jointDiag = Assert.Single(jointOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.JointCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, jointDiag.Severity);
        Assert.Equal(100_000, jointDiag.Limit);
        Assert.Equal(100_001, jointDiag.Actual);
    }

    [Fact]
    public void IkLinksMorphCountDisplayFramesAndRigidBodyGroupLimitsAreCheckedAtExactBoundaries()
    {
        // 255 IK links is exact limit; 256 exceeds 255 limit.
        var links255 = Enumerable.Repeat(new PmxIkLink(0, false, Vector3.Zero, Vector3.Zero), 255).ToArray();
        var links256 = Enumerable.Repeat(new PmxIkLink(0, false, Vector3.Zero, Vector3.Zero), 256).ToArray();
        var ikBoneAtLimit = CreateBone("ik", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikLinks: links255, ikTarget: 0);
        var ikBoneOver = CreateBone("ik", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikLinks: links256, ikTarget: 0);

        Assert.True(PmdExportDiagnostics.Analyze(CreateCleanModel(bones: [CreateBone("root"), ikBoneAtLimit])).CanExportLosslessly);
        var ikOverReport = PmdExportDiagnostics.Analyze(CreateCleanModel(bones: [CreateBone("root"), ikBoneOver]));
        var ikLinkDiag = Assert.Single(ikOverReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.IkLinkCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, ikLinkDiag.Severity);
        Assert.Equal(255, ikLinkDiag.Limit);
        Assert.Equal(256, ikLinkDiag.Actual);
        Assert.Equal([1], ikLinkDiag.SampleIndices);

        // Morph display targets & custom bone frames: 255 is exact valid boundary; 256 exceeds 255 limit.
        var morphTargets255 = Enumerable.Range(0, 255).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Morph, i)).ToArray();
        var customFrames255 = Enumerable.Range(0, 255)
            .Select(i => new PmxDisplayFrame { Name = $"f{i}", EnglishName = "", Type = PmxDisplayFrameType.Default, Targets = [] })
            .ToArray();
        var framesAtLimit = new List<PmxDisplayFrame>
        {
            new() { Name = "表情", EnglishName = "Expression", Type = PmxDisplayFrameType.Special, Targets = morphTargets255 },
            new() { Name = "センター", EnglishName = "", Type = PmxDisplayFrameType.Special, Targets = [new(PmxDisplayTargetType.Bone, 0)] },
        };
        framesAtLimit.AddRange(customFrames255);
        var frameAtLimitReport = PmdExportDiagnostics.Analyze(CreateCleanModel(displayFrames: framesAtLimit));
        Assert.True(frameAtLimitReport.CanExportLosslessly);
        Assert.False(frameAtLimitReport.HasLimitExceeded);

        var morphTargets256 = Enumerable.Range(0, 256).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Morph, i)).ToArray();
        var customFrames256 = Enumerable.Range(0, 256)
            .Select(i => new PmxDisplayFrame { Name = $"f{i}", EnglishName = "", Type = PmxDisplayFrameType.Default, Targets = [] })
            .ToArray();
        var framesOver = new List<PmxDisplayFrame>
        {
            new() { Name = "表情", EnglishName = "Expression", Type = PmxDisplayFrameType.Special, Targets = morphTargets256 },
            new() { Name = "センター", EnglishName = "", Type = PmxDisplayFrameType.Special, Targets = [new(PmxDisplayTargetType.Bone, 0)] },
        };
        framesOver.AddRange(customFrames256);

        var frameOverReport = PmdExportDiagnostics.Analyze(CreateCleanModel(displayFrames: framesOver));
        var morphDispDiag = Assert.Single(frameOverReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MorphDisplayCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, morphDispDiag.Severity);
        Assert.Equal(255, morphDispDiag.Limit);
        Assert.Equal(256, morphDispDiag.Actual);

        var boneFrameDiag = Assert.Single(frameOverReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.BoneDisplayFrameCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, boneFrameDiag.Severity);
        Assert.Equal(255, boneFrameDiag.Limit);
        Assert.Equal(256, boneFrameDiag.Actual);

        // 65,534 Position morphs is exact limit (slot 0 reserved for base morph); 65,535 exceeds limit.
        var posMorph = new PmxMorph { Name = "m", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position };
        Assert.True(PmdExportDiagnostics.Analyze(
            CreateCleanModel(morphs: new RepeatReadOnlyList<PmxMorph>(posMorph, 65_534))).CanExportLosslessly);
        var morphOver = PmdExportDiagnostics.Analyze(
            CreateCleanModel(morphs: new RepeatReadOnlyList<PmxMorph>(posMorph, 65_535)));
        var morphDiag = Assert.Single(morphOver.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MorphCountExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, morphDiag.Severity);
        Assert.Equal(65_534, morphDiag.Limit);
        Assert.Equal(65_535, morphDiag.Actual);

        // RigidBody Group 15 is valid; Group 16 exceeds limit.
        var bodyOk = CreateRigidBody("rbOk", group: 15);
        var bodyBad = CreateRigidBody("rbBad", group: 16);
        Assert.True(PmdExportDiagnostics.Analyze(CreateCleanModel(rigidBodies: [bodyOk])).CanExportLosslessly);
        var bodyReport = PmdExportDiagnostics.Analyze(CreateCleanModel(rigidBodies: [bodyOk, bodyBad]));
        var groupDiag = Assert.Single(bodyReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.RigidBodyGroupExceeded);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, groupDiag.Severity);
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

    [Fact]
    public void MaterialToonSlotsAllowExactTenCombinedAndDeduplicatedCommonSlots()
    {
        // 5 Common slots (0..4) + Separate "toon01.bmp" deduplicated into Common slot 0 + 5 custom Separate toons = exact 10 slots.
        string[] textures = ["toon01.bmp", "c0.bmp", "c1.bmp", "c2.bmp", "c3.bmp", "c4.bmp"];
        var materials = new List<PmxMaterial>();
        for (int i = 0; i < 5; i++)
            materials.Add(CreateMaterial(toonMode: PmxToonMode.Common, toonIndex: i));
        materials.Add(CreateMaterial(toonMode: PmxToonMode.Separate, toonIndex: 0)); // deduplicates with Common 0
        for (int i = 1; i <= 5; i++)
            materials.Add(CreateMaterial(toonMode: PmxToonMode.Separate, toonIndex: i));

        var atTenReport = PmdExportDiagnostics.Analyze(CreateCleanModel(textures: textures, materials: materials));
        Assert.True(atTenReport.CanExportLosslessly);
        Assert.False(atTenReport.HasCode(PmdExportDiagnosticCode.MaterialToonSlotsExceeded));
    }

    [Fact]
    public void PmdWriterFatalNumericNormalRigidBodyAndIkRejectionsAreDetected()
    {
        // 1) Non-finite floats across Vertices, Materials, Bones, IK Limit, Morphs, RigidBodies, Joints.
        var badVertPos = new PmxVertex
        {
            Position = new(float.NaN, 0f, 0f),
            Normal = Vector3.UnitY,
            Uv = Vector2.Zero,
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef2,
            BoneIndices = [0, 0, -1, -1],
            BoneWeights = [0.5f, 0.5f, 0f, 0f],
            EdgeScale = 1f,
        };
        var badVertUv = new PmxVertex
        {
            Position = Vector3.Zero,
            Normal = Vector3.UnitY,
            Uv = new(0f, float.PositiveInfinity),
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = float.NegativeInfinity,
        };
        var badMat = new PmxMaterial
        {
            Name = "badMat",
            EnglishName = "",
            Diffuse = new(1f, 1f, 1f, float.NaN),
            Specular = Vector3.Zero,
            SpecularPower = 1f,
            Ambient = Vector3.Zero,
            DrawMode = PmxDrawModeFlags.GroundShadow,
            EdgeColor = new(0f, 0f, 0f, 1f),
            EdgeSize = 1f,
            TextureIndex = -1,
            SphereTextureIndex = -1,
            SphereMode = PmxSphereMode.None,
            ToonMode = PmxToonMode.Common,
            ToonTextureIndex = 0,
            Memo = "",
            FaceVertexCount = 3,
        };
        var badBonePos = new PmxBone
        {
            Name = "badPos",
            EnglishName = "",
            Position = new(0f, float.PositiveInfinity, 0f),
            ParentIndex = -1,
            DeformDepth = 0,
            Flags = PmxBoneFlags.AllowRotate,
        };
        var badIkNonFinite = new PmxBone
        {
            Name = "badIkNan",
            EnglishName = "",
            Position = Vector3.Zero,
            ParentIndex = -1,
            DeformDepth = 0,
            Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik,
            IkTargetBoneIndex = 0,
            IkIterationCount = 8,
            IkLimit = float.NaN,
            IkLinks = [],
        };
        var badMorph = new PmxMorph
        {
            Name = "badMorph",
            EnglishName = "",
            ControlPanel = 1,
            Type = PmxMorphType.Position,
            PositionOffsets = [new(0, new(0f, 0f, float.NegativeInfinity))],
        };
        var badBodyNan = new PmxRigidBody
        {
            Name = "badBodyNan",
            EnglishName = "",
            BoneIndex = 0,
            Group = 0,
            CollisionGroup = 0xFFFF,
            Shape = PmxRigidBodyShape.Sphere,
            ShapeSize = Vector3.One,
            Translation = Vector3.Zero,
            Rotation = Vector3.Zero,
            Mass = float.NaN,
            TranslationDamping = 0f,
            RotationDamping = 0f,
            Repulsion = 0f,
            Friction = 0f,
            Operation = PmxRigidBodyOperation.Static,
        };
        var badJointNan = new PmxJoint
        {
            Name = "badJointNan",
            EnglishName = "",
            Type = PmxJointType.SpringDof6,
            RigidBodyAIndex = 0,
            RigidBodyBIndex = 0,
            Translation = Vector3.Zero,
            Rotation = Vector3.Zero,
            TranslationLowerLimit = Vector3.Zero,
            TranslationUpperLimit = Vector3.Zero,
            RotationLowerLimit = Vector3.Zero,
            RotationUpperLimit = Vector3.Zero,
            SpringTranslationFactor = new(float.PositiveInfinity, 0f, 0f),
            SpringRotationFactor = Vector3.Zero,
        };

        var nonFiniteReport = PmdExportDiagnostics.Analyze(CreateCleanModel(
            vertices: [badVertPos, badVertUv, CreateVertex()],
            materials: [badMat],
            bones: [badBonePos, badIkNonFinite],
            morphs: [badMorph],
            rigidBodies: [badBodyNan],
            joints: [badJointNan]));

        Assert.False(nonFiniteReport.CanExportLosslessly);
        Assert.False(nonFiniteReport.CanExportWithDowngrade);
        Assert.True(nonFiniteReport.HasLimitExceeded);
        var nfDiags = nonFiniteReport.Diagnostics.Where(d => d.Code == PmdExportDiagnosticCode.NonFiniteNumericValue).ToArray();
        Assert.All(nfDiags, d => Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, d.Severity));
        Assert.Contains(nfDiags, d => d.Subject == "Vertices.NumericFields" && d.SampleIndices.SequenceEqual([0, 1]));
        Assert.Contains(nfDiags, d => d.Subject == "Materials.Lighting" && d.SampleIndices.SequenceEqual([0]));
        Assert.Contains(nfDiags, d => d.Subject == "Bones.Position" && d.SampleIndices.SequenceEqual([0]));
        Assert.Contains(nfDiags, d => d.Subject == "Bones.IkLimit" && d.SampleIndices.SequenceEqual([1]));
        Assert.Contains(nfDiags, d => d.Subject == "Morphs.PositionOffsets" && d.SampleIndices.SequenceEqual([0]));
        Assert.Contains(nfDiags, d => d.Subject == "RigidBodies.NumericFields" && d.SampleIndices.SequenceEqual([0]));
        Assert.Contains(nfDiags, d => d.Subject == "Joints.NumericFields" && d.SampleIndices.SequenceEqual([0]));

        // 2) Degenerate vertex normals (zero, sub-threshold, and squared-length overflow).
        PmxVertex MakeNormalVertex(Vector3 normal) => new()
        {
            Position = Vector3.Zero,
            Normal = normal,
            Uv = Vector2.Zero,
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = 1f,
        };
        var normalReport = PmdExportDiagnostics.Analyze(CreateCleanModel(
            vertices: [MakeNormalVertex(Vector3.Zero), MakeNormalVertex(new(1e-7f, 0f, 0f)), MakeNormalVertex(new(1e20f, 0f, 0f))]));
        var normalDiag = Assert.Single(normalReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.DegenerateVertexNormal);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, normalDiag.Severity);
        Assert.Equal(3, normalDiag.AffectedCount);
        Assert.Equal([0, 1, 2], normalDiag.SampleIndices);
        Assert.False(normalReport.CanExportWithDowngrade);

        // 3) RigidBody negative physical parameters and out-of-range Shape/Operation enums.
        PmxRigidBody MakeBody(PmxRigidBodyShape shape = PmxRigidBodyShape.Sphere, PmxRigidBodyOperation op = PmxRigidBodyOperation.Static,
            Vector3? size = null, float mass = 1f, float lin = 0f, float ang = 0f, float rep = 0f, float fric = 0f) => new()
        {
            Name = "rb",
            EnglishName = "",
            BoneIndex = 0,
            Group = 0,
            CollisionGroup = 0xFFFF,
            Shape = shape,
            ShapeSize = size ?? Vector3.One,
            Translation = Vector3.Zero,
            Rotation = Vector3.Zero,
            Mass = mass,
            TranslationDamping = lin,
            RotationDamping = ang,
            Repulsion = rep,
            Friction = fric,
            Operation = op,
        };
        var bodyParamsReport = PmdExportDiagnostics.Analyze(CreateCleanModel(rigidBodies:
        [
            MakeBody(shape: (PmxRigidBodyShape)3),
            MakeBody(op: (PmxRigidBodyOperation)3),
            MakeBody(size: new(-0.1f, 1f, 1f)),
            MakeBody(mass: -1f),
            MakeBody(lin: -0.01f),
            MakeBody(ang: -0.01f),
            MakeBody(rep: -0.01f),
            MakeBody(fric: -0.01f),
        ]));
        var bodyParamsDiag = Assert.Single(bodyParamsReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.InvalidRigidBodyParameters);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, bodyParamsDiag.Severity);
        Assert.Equal(8, bodyParamsDiag.AffectedCount);
        Assert.False(bodyParamsReport.CanExportWithDowngrade);

        // 4) IK negative IkLimit and IkIterationCount outside [0, 65535] (exact valid boundaries 0 and 65535 pass).
        var ikBoundaryValid = new[]
        {
            new PmxBone { Name = "ik0", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = 0, IkLimit = 0f, IkLinks = [] },
            new PmxBone { Name = "ikMax", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = 65_535, IkLimit = 1f, IkLinks = [] },
        };
        Assert.True(PmdExportDiagnostics.Analyze(CreateCleanModel(bones: ikBoundaryValid)).CanExportLosslessly);

        var ikBadParams = new[]
        {
            new PmxBone { Name = "ikNegLim", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = 4, IkLimit = -0.1f, IkLinks = [] },
            new PmxBone { Name = "ikNegIter", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = -1, IkLimit = 1f, IkLinks = [] },
            new PmxBone { Name = "ikOverIter", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = 65_536, IkLimit = 1f, IkLinks = [] },
        };
        var ikBadReport = PmdExportDiagnostics.Analyze(CreateCleanModel(bones: ikBadParams));
        Assert.False(ikBadReport.CanExportWithDowngrade);
        var ikNegLimDiag = Assert.Single(ikBadReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.InvalidIkParameters && d.Subject == "Bones.IkLimit");
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, ikNegLimDiag.Severity);
        Assert.Equal([0], ikNegLimDiag.SampleIndices);
        var ikIterDiag = Assert.Single(ikBadReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.InvalidIkParameters && d.Subject == "Bones.IkIterationCount");
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, ikIterDiag.Severity);
        Assert.Equal(65_535, ikIterDiag.Limit);
        Assert.Equal(65_536, ikIterDiag.Actual);
        Assert.Equal([1, 2], ikIterDiag.SampleIndices);
    }

    [Fact]
    public void Bdef2OutOfRangeOrNonFiniteWeightsAreDataLossAlignedWithAppendWeights()
    {
        var report = PmdExportDiagnostics.Analyze(CreateCleanModel(vertices:
        [
            CreateVertex(weightType: PmxVertexWeightType.Bdef2, weight0: -0.1f),
            CreateVertex(weightType: PmxVertexWeightType.Bdef2, weight0: 1.25f),
            CreateVertex(weightType: PmxVertexWeightType.Bdef2, weight0: float.NaN),
            CreateVertex(weightType: PmxVertexWeightType.Bdef2, weight0: float.PositiveInfinity),
            CreateVertex(weightType: PmxVertexWeightType.Bdef2, weight0: 0.1234f), // in-range quantization -> Approximation
        ]));

        var outOfRange = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.VertexWeightOutOfRange);
        Assert.Equal(PmdExportDiagnosticSeverity.DataLoss, outOfRange.Severity);
        Assert.Equal(4, outOfRange.AffectedCount);
        Assert.Equal([0, 1, 2, 3], outOfRange.SampleIndices);

        var quant = Assert.Single(report.Diagnostics, d => d.Code == PmdExportDiagnosticCode.VertexWeightQuantization);
        Assert.Equal(PmdExportDiagnosticSeverity.Approximation, quant.Severity);
        Assert.Equal(1, quant.AffectedCount);
        Assert.Equal([4], quant.SampleIndices);
    }

    [Fact]
    public void ReportImmutabilityMultiDefectTextAndStructuralEdgeCasesAreHandledCleanly()
    {
        // 1) Report copies external mutable list and rejects null entries.
        var list = new List<PmdExportDiagnostic>
        {
            new(PmdExportDiagnosticCode.SoftBodiesUnsupported, PmdExportDiagnosticSeverity.DataLoss, "Physics", "SoftBodies", 1, 0, 1, [0], "msg"),
        };
        var report = new PmdExportDiagnosticReport(list);
        list.Clear();
        Assert.Single(report.Diagnostics);
        Assert.Equal(1, report.DataLossCount);
        Assert.False(report.CanExportLosslessly);

        Assert.Throws<ArgumentException>(() => new PmdExportDiagnosticReport([null!]));

        // 2) NUL + overlong / non-CP932 text does not short-circuit and reports all coexisting issues;
        //    incompatible texture packing still checks text length; Windows backslash directory dots are normalized.
        var multiTextReport = PmdExportDiagnostics.Analyze(CreateCleanModel(
            name: "a\0" + new string('x', 25),       // NUL + >20 bytes
            englishName: "b\0🙂",                    // NUL + non-CP932
            textures:
            [
                "very_long_bad*star_texture_name.png", // incompatible '*' AND >20 bytes
                @"dir.sph\tex",                        // backslash dir with '.sph' must NOT misclassify as .sph
            ],
            materials:
            [
                CreateMaterial(textureIndex: 0),
                CreateMaterial(textureIndex: 1, sphereMode: (PmxSphereMode)9, toonMode: PmxToonMode.Common, toonIndex: 12),
            ],
            bones:
            [
                CreateBone("左ひざ"),
                CreateBone("ik", flags: PmxBoneFlags.AllowRotate | PmxBoneFlags.Ik, ikTarget: 0,
                    ikLinks: [new PmxIkLink(0, false, Vector3.Zero, Vector3.Zero)]), // knee bone with EnableLimit == false
            ]));

        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextContainsNul && d.Subject == "Model.Name");
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Model.Name");
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextContainsNul && d.Subject == "Model.EnglishName");
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextNotCp932Encodable && d.Subject == "Model.EnglishName");
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MaterialTextureFormatIncompatible && d.Subject == "Materials.TexturePacking" && d.SampleIndices.SequenceEqual([0]));
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.TextByteLengthExceeded && d.Subject == "Materials.Texture" && d.SampleIndices.SequenceEqual([0]));
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.UnsupportedSphereMode && d.Subject == "Materials.SphereMode.Invalid" && d.SampleIndices.SequenceEqual([1]));
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MaterialTextureFormatIncompatible && d.Subject == "Materials.CommonToonIndex" && d.SampleIndices.SequenceEqual([1]));
        Assert.Contains(multiTextReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.UnsupportedIkLinkLimits && d.SampleIndices.SequenceEqual([1]));

        // 3) Vertices with zero bones violates PMD vertex bone reference requirement.
        var zeroBoneReport = PmdExportDiagnostics.Analyze(CreateCleanModel(bones: []));
        var zeroBoneDiag = Assert.Single(zeroBoneReport.Diagnostics, d => d.Code == PmdExportDiagnosticCode.MissingBonesForVertices);
        Assert.Equal(PmdExportDiagnosticSeverity.LimitExceeded, zeroBoneDiag.Severity);
        Assert.False(zeroBoneReport.CanExportWithDowngrade);
    }

    /// <summary>O(1)-memory virtual read-only list for exercising 20,000,000-scale PMD hard limits without heap blowup.</summary>
    private sealed class RepeatReadOnlyList<T>(T value, int count) : IReadOnlyList<T>
    {
        public int Count { get; } = count;

        public T this[int index] => (uint)index < (uint)Count ? value : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
                yield return value;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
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
