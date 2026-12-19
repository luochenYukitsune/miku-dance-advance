// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class VpdMotionAdapterTests
{
    [Fact]
    public void MatchesExactNamesNotRecordIndicesAndPreservesRawComponentsAndInput()
    {
        var model = PmmMotionAdapterTests.Pmx(["B", "A"], ["smile"]);
        var pose = new VpdPose { ParentFileName = "other.pmd", Bones =
            [new() { Index = 900, BoneName = "A", Translation = new(1, 2, 3), Rotation = new(.1f, -.2f, .3f, 2) },
             new() { Index = 4, BoneName = "B", Translation = new(4, 5, 6) }],
            Morphs = [new() { Index = 800, MorphName = "smile", Weight = -.5f }] };
        string original = JsonSerializer.Serialize(pose);
        var motion = VpdMotionAdapter.Convert(pose, model, 123);
        Assert.Equal(model.Name, motion.ModelName);
        Assert.Equal(new[] { "A", "B" }, motion.BoneKeyframes.Select(k => k.BoneName));
        Assert.All(motion.BoneKeyframes, k => Assert.Equal(123u, k.Frame));
        Assert.Equal(new(.1f, -.2f, .3f, 2), motion.BoneKeyframes[0].Rotation);
        Assert.Equal(new(1, 2, 3), motion.BoneKeyframes[0].Translation);
        Assert.Equal(-.5f, Assert.Single(motion.MorphKeyframes).Weight);
        Assert.Equal(123u, motion.MorphKeyframes[0].Frame);
        Assert.Empty(motion.IkKeyframes);
        Assert.Equal(original, JsonSerializer.Serialize(pose));
        Assert.Equal(64, motion.BoneKeyframes[0].Interpolation.Count);
    }

    [Fact]
    public void PartialMatchReportsUnknownNamesAndAllUnmatchedIsRejected()
    {
        var model = PmmMotionAdapterTests.Pmx(["A"], ["smile"]);
        var pose = new VpdPose { Bones = [new() { Index = 0, BoneName = "unknown" }, new() { Index = 1, BoneName = "A" }],
            Morphs = [new() { Index = 0, MorphName = "missing", Weight = 1 }] };
        var result = VpdMotionAdapter.Convert(pose, model);
        Assert.Equal("A", Assert.Single(result.BoneKeyframes).BoneName);
        Assert.Empty(result.MorphKeyframes);
        Assert.Contains(result.Diagnostics, d => d.Contains("unknown", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Contains("missing", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => VpdMotionAdapter.Convert(new() { Bones = [new() { BoneName = "a" }] }, model));
    }

    [Theory]
    [InlineData("nullBone")]
    [InlineData("nullMorph")]
    [InlineData("nullBoneName")]
    [InlineData("nullMorphName")]
    [InlineData("nulName")]
    [InlineData("negativeIndex")]
    [InlineData("duplicateIndex")]
    [InlineData("duplicateName")]
    [InlineData("nanTranslation")]
    [InlineData("infiniteRotation")]
    [InlineData("zeroRotation")]
    [InlineData("nanWeight")]
    public void InvalidEvenUnmatchedRecordsCannotProducePartialMotion(string kind)
    {
        var good = new VpdBonePose { Index = 7, BoneName = "A" };
        var bad = kind switch
        {
            "nullBone" => null!,
            "nullBoneName" => new VpdBonePose { Index = 8, BoneName = null! },
            "nulName" => new VpdBonePose { Index = 8, BoneName = "bad\0name" },
            "negativeIndex" => new VpdBonePose { Index = -1, BoneName = "unmatched" },
            "duplicateIndex" => new VpdBonePose { Index = 7, BoneName = "unmatched" },
            "duplicateName" => new VpdBonePose { Index = 8, BoneName = "A" },
            "nanTranslation" => new VpdBonePose { Index = 8, BoneName = "unmatched", Translation = new(float.NaN, 0, 0) },
            "infiniteRotation" => new VpdBonePose { Index = 8, BoneName = "unmatched", Rotation = new(0, 0, float.PositiveInfinity, 1) },
            "zeroRotation" => new VpdBonePose { Index = 8, BoneName = "unmatched", Rotation = default },
            _ => new VpdBonePose { Index = 8, BoneName = "unmatched" }
        };
        VpdMorphPose[] morphs = kind switch
        {
            "nullMorph" => [null!],
            "nullMorphName" => [new() { MorphName = null! }],
            "nanWeight" => [new() { MorphName = "unmatched", Weight = float.NaN }],
            _ => []
        };
        var pose = new VpdPose { Bones = [good, bad], Morphs = morphs };
        Assert.ThrowsAny<ArgumentException>(() => VpdMotionAdapter.Convert(pose, PmmMotionAdapterTests.Pmx(["A"])));
    }

    [Fact]
    public void DuplicateMorphRecordsAndAmbiguousModelNamesAreRejectedButNamespacesAreSeparate()
    {
        Assert.Throws<ArgumentException>(() => VpdMotionAdapter.Convert(new() { Bones = [new() { BoneName = "A" }] },
            PmmMotionAdapterTests.Pmx(["A", "A"])));
        Assert.Throws<ArgumentException>(() => VpdMotionAdapter.Convert(new() { Morphs = [new() { MorphName = "A" }] },
            PmmMotionAdapterTests.Pmx([], ["A", "A"])));
        Assert.Throws<ArgumentException>(() => VpdMotionAdapter.Convert(new() { Morphs =
            [new() { Index = 0, MorphName = "A" }, new() { Index = 1, MorphName = "A" }] }, PmmMotionAdapterTests.Pmx([], ["A"])));
        Assert.Throws<ArgumentException>(() => VpdMotionAdapter.Convert(new() { Morphs =
            [new() { Index = 0, MorphName = "A" }, new() { Index = 0, MorphName = "B" }] }, PmmMotionAdapterTests.Pmx([], ["A", "B"])));
        var motion = VpdMotionAdapter.Convert(new() { Bones = [new() { BoneName = "A" }], Morphs = [new() { MorphName = "A", Weight = 1 }] },
            PmmMotionAdapterTests.Pmx(["A"], ["A"]));
        Assert.Single(motion.BoneKeyframes); Assert.Single(motion.MorphKeyframes);
    }

    [Fact]
    public void RegistrationUsesConflictConfirmationUndoAndCapturedMotionCanSampleThePose()
    {
        var model = EditedMotionProjectTests.Model();
        var original = new VmdMotion { ModelName = "model", BoneKeyframes = [new() { BoneName = "root", Frame = 10 }] };
        var editor = new MotionEditor(original);
        var pose = new VpdPose { Bones = [new() { Index = 999, BoneName = "root", Translation = new(3, 4, 5) }] };
        var plan = editor.PrepareRegister(VpdMotionAdapter.Convert(pose, model, 10));
        Assert.Single(plan.Conflicts);
        Assert.Throws<InvalidOperationException>(() => editor.Apply(plan));
        editor.Apply(plan, confirmOverwrite: true);
        var edited = SceneMotionAsset.FromMotion(editor.ExportMotion());
        var rest = EditedMotionProjectTests.Rest(model);
        using var controller = new CharacterAnimationController(model, edited.Motion, rest.Surface, rest.Outline!);
        var sample = controller.Sample(10);
        Assert.Equal(new Vector3(3, 4, 5), sample.Surface.Snapshot.Vertices[0].Position);
        Assert.True(editor.Undo()); Assert.Equal(Vector3.Zero, editor.ExportMotion().BoneKeyframes[0].Translation);
        Assert.True(editor.Redo()); Assert.Equal(new Vector3(3, 4, 5), editor.ExportMotion().BoneKeyframes[0].Translation);
    }

    [Theory]
    [InlineData(VpdTextEncoding.Cp932)]
    [InlineData(VpdTextEncoding.Utf8)]
    public void ExplicitVpdTextEncodingArrivesAsTheSameExactBoneName(VpdTextEncoding encoding)
    {
        var source = new VpdPose { ParentFileName = "model.pmd", Bones = [new() { BoneName = "センター", Translation = Vector3.UnitY }] };
        using var output = new MemoryStream(); VpdWriter.Write(output, source, encoding);
        output.Position = 0;
        var decoded = VpdReader.Read(output, new() { Encoding = encoding });
        var motion = VpdMotionAdapter.Convert(decoded, PmmMotionAdapterTests.Pmx(["センター"]));
        Assert.Equal("センター", motion.BoneKeyframes[0].BoneName);
        Assert.Equal(Vector3.UnitY, motion.BoneKeyframes[0].Translation);
    }

    private const string CpLeft = "L\uFF82\uFF71", CpRight = "R\uFF82\uFF70";
    private const string UtfLeft = "L±", UtfRight = "R°";

    // C2 B1 and C2 B0 are valid in both UTF-8 (L± / R°) and CP932 (Lﾂｱ / Rﾂｰ).
    private static readonly byte[] AmbiguousBoneAndMorphVpd =
        "Vocaloid Pose Data file\r\n\r\n;\r\n2;\r\n\r\nBone0{L±\r\n  7,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{R°\r\n  -13,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nMorph0{L±\r\n  0.625;\r\n}\r\n\r\n"u8.ToArray();

    [Fact]
    public void PrepareDisambiguatedDetectsCompetingUtf8AndCp932BindingsAndSamplesDistinctPosesHeadless()
    {
        // Four bones: 0=UtfLeft, 1=UtfRight, 2=CpLeft, 3=CpRight.
        // Vertices 0..3 are bound 1:1 to bones 0..3 at rest positions (0,0,0), (1,0,0), (0,1,0), (1,1,0).
        // Position morphs displace vertex 0 along +Z for UtfLeft and vertex 2 along +Y for CpLeft.
        var model = EvaluableModel(
            [UtfLeft, UtfRight, CpLeft, CpRight],
            [
                new PmxMorph
                {
                    Name = UtfLeft, EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Position,
                    PositionOffsets = [new(0, new(0, 0, 2))]
                },
                new PmxMorph
                {
                    Name = CpLeft, EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Position,
                    PositionOffsets = [new(2, new(0, 4, 0))]
                }
            ]);

        var prepared = VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 17, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(prepared.RequiresDisambiguation);
        Assert.NotNull(prepared.Automatic);
        Assert.NotNull(prepared.Alternative);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Bone, 0, UtfLeft), prepared.AutomaticDifference);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Bone, 0, CpLeft), prepared.AlternativeDifference);

        Assert.Equal([UtfLeft, UtfRight], prepared.Automatic!.BoneKeyframes.Select(k => k.BoneName));
        Assert.Equal([CpLeft, CpRight], prepared.Alternative!.BoneKeyframes.Select(k => k.BoneName));
        Assert.Equal((UtfLeft, 17u, 0.625f), (prepared.Automatic.MorphKeyframes[0].MorphName, prepared.Automatic.MorphKeyframes[0].Frame, prepared.Automatic.MorphKeyframes[0].Weight));
        Assert.Equal((CpLeft, 17u, 0.625f), (prepared.Alternative.MorphKeyframes[0].MorphName, prepared.Alternative.MorphKeyframes[0].Frame, prepared.Alternative.MorphKeyframes[0].Weight));

        // Verify final user-observable deformed pose directly via CharacterAnimationController (zero editor/project).
        var rest = EditedMotionProjectTests.Rest(model);
        using (var utfController = new CharacterAnimationController(model, prepared.Automatic, rest.Surface, rest.Outline!))
        {
            var utfSample = utfController.Sample(17);
            Assert.Equal(new Vector3(7f, 0f, 1.25f), utfSample.Surface.Snapshot.Vertices[0].Position);
            Assert.Equal(new Vector3(-12f, 0f, 0f), utfSample.Surface.Snapshot.Vertices[1].Position);
            Assert.Equal(new Vector3(0f, 1f, 0f), utfSample.Surface.Snapshot.Vertices[2].Position);
            Assert.Equal(new Vector3(1f, 1f, 0f), utfSample.Surface.Snapshot.Vertices[3].Position);
        }

        using (var cpController = new CharacterAnimationController(model, prepared.Alternative, rest.Surface, rest.Outline!))
        {
            var cpSample = cpController.Sample(17);
            Assert.Equal(new Vector3(0f, 0f, 0f), cpSample.Surface.Snapshot.Vertices[0].Position);
            Assert.Equal(new Vector3(1f, 0f, 0f), cpSample.Surface.Snapshot.Vertices[1].Position);
            Assert.Equal(new Vector3(7f, 3.5f, 0f), cpSample.Surface.Snapshot.Vertices[2].Position);
            Assert.Equal(new Vector3(-12f, 1f, 0f), cpSample.Surface.Snapshot.Vertices[3].Position);
        }
    }

    [Fact]
    public void PrepareDisambiguatedDetectsSameTargetNamesBoundFromDifferentSourceRecords()
    {
        // CP932 binds Bone0 and Morph1 to "莉陰"; UTF-8 binds Bone1 and Morph0 to the same target names.
        byte[] bytes =
            "Vocaloid Pose Data file\r\n\r\np.pmx;\r\n2;\r\n\r\nBone0{仉A\r\n  11,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{莉陰\r\n  -23,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nMorph0{莉陰\r\n  0.25;\r\n}\r\n\r\nMorph1{仉A\r\n  0.875;\r\n}\r\n\r\n"u8.ToArray();
        var model = PmmMotionAdapterTests.Pmx(["莉陰"], ["莉陰"]);

        var prepared = VpdMotionAdapter.PrepareDisambiguated(bytes, model, frame: 31, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(prepared.RequiresDisambiguation);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Bone, 1, "莉陰"), prepared.AutomaticDifference);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Bone, 0, "莉陰"), prepared.AlternativeDifference);
        Assert.Equal(("莉陰", 31u, -23f), (prepared.Automatic!.BoneKeyframes[0].BoneName, prepared.Automatic.BoneKeyframes[0].Frame, prepared.Automatic.BoneKeyframes[0].Translation.X));
        Assert.Equal(("莉陰", 31u, 0.25f), (prepared.Automatic.MorphKeyframes[0].MorphName, prepared.Automatic.MorphKeyframes[0].Frame, prepared.Automatic.MorphKeyframes[0].Weight));
        Assert.Equal(("莉陰", 31u, 11f), (prepared.Alternative!.BoneKeyframes[0].BoneName, prepared.Alternative.BoneKeyframes[0].Frame, prepared.Alternative.BoneKeyframes[0].Translation.X));
        Assert.Equal(("莉陰", 31u, 0.875f), (prepared.Alternative.MorphKeyframes[0].MorphName, prepared.Alternative.MorphKeyframes[0].Frame, prepared.Alternative.MorphKeyframes[0].Weight));
    }

    [Theory]
    [InlineData("cp-only")]
    [InlineData("split")]
    public void PrepareDisambiguatedHandlesCp932OnlyAndSplitBindingsWithoutSilentFallback(string shape)
    {
        var model = shape == "cp-only"
            ? PmmMotionAdapterTests.Pmx([CpLeft, CpRight])
            : PmmMotionAdapterTests.Pmx([UtfRight, CpLeft]);

        var prepared = VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 9, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(prepared.RequiresDisambiguation);
        Assert.NotNull(prepared.Alternative);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Bone, 0, CpLeft), prepared.AlternativeDifference);

        if (shape == "cp-only")
        {
            Assert.Null(prepared.Automatic);
            Assert.Null(prepared.AutomaticDifference);
            Assert.Equal([CpLeft, CpRight], prepared.Alternative!.BoneKeyframes.Select(k => k.BoneName));
        }
        else
        {
            Assert.NotNull(prepared.Automatic);
            Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Bone, 1, UtfRight), prepared.AutomaticDifference);
            Assert.Equal([UtfRight], prepared.Automatic!.BoneKeyframes.Select(k => k.BoneName));
            Assert.Equal([CpLeft], prepared.Alternative!.BoneKeyframes.Select(k => k.BoneName));
        }
    }

    [Theory]
    [InlineData("bom")]
    [InlineData("ascii")]
    [InlineData("utf-only")]
    [InlineData("same")]
    [InlineData("invalid-utf8")]
    [InlineData("explicit-utf8")]
    [InlineData("explicit-cp932")]
    public void PrepareDisambiguatedReturnsSingleAutomaticResultWhenUnambiguousOrExplicitEncoding(string mode)
    {
        var model = mode switch
        {
            "utf-only" => PmmMotionAdapterTests.Pmx([UtfLeft, UtfRight], [UtfLeft]),
            "ascii" or "same" => PmmMotionAdapterTests.Pmx(["root"], ["smile"]),
            _ => PmmMotionAdapterTests.Pmx([UtfLeft, UtfRight, CpLeft, CpRight], [UtfLeft, CpLeft])
        };
        byte[] bytes = mode switch
        {
            "bom" => [0xef, 0xbb, 0xbf, .. AmbiguousBoneAndMorphVpd],
            "ascii" => "Vocaloid Pose Data file\n;\n1;\nBone0{root\n2,3,4;\n0,0,0,1;\n}\nMorph0{smile\n0.5;\n}\n"u8.ToArray(),
            "same" => "Vocaloid Pose Data file\n±;\n1;\nBone0{unknown\n1,0,0;\n0,0,0,1;\n}\nMorph1{smile\n0.5;\n}\n"u8.ToArray(),
            "invalid-utf8" => [.. "Vocaloid Pose Data file\n;\n1;\nBone0{L"u8, 0xc2, 0xb1, .. "\n7,0,0;\n0,0,0,1;\n}\n//"u8, 0xb1],
            _ => AmbiguousBoneAndMorphVpd
        };
        VpdReadOptions? options = mode switch
        {
            "explicit-utf8" => new() { Encoding = VpdTextEncoding.Utf8 },
            "explicit-cp932" => new() { Encoding = VpdTextEncoding.Cp932 },
            _ => null
        };

        var prepared = VpdMotionAdapter.PrepareDisambiguated(bytes, model, frame: 5, options: options, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(prepared.RequiresDisambiguation);
        Assert.NotNull(prepared.Automatic);
        Assert.Null(prepared.Alternative);
        Assert.Null(prepared.AutomaticDifference);
        Assert.Null(prepared.AlternativeDifference);

        if (mode is "same")
        {
            Assert.Equal("smile", Assert.Single(prepared.Automatic!.MorphKeyframes).MorphName);
        }
        else if (mode is "ascii")
        {
            Assert.Equal("root", Assert.Single(prepared.Automatic!.BoneKeyframes).BoneName);
            Assert.Equal("smile", Assert.Single(prepared.Automatic.MorphKeyframes).MorphName);
        }
        else
        {
            string expectedBone = mode is "invalid-utf8" or "explicit-cp932" ? CpLeft : UtfLeft;
            Assert.Contains(prepared.Automatic!.BoneKeyframes, k => k.BoneName == expectedBone && k.Frame == 5 && k.Translation.X == 7f);
        }
    }

    [Fact]
    public void PrepareDisambiguatedComparesFullOrdinalNamesAndHonorsExplicitOptionsLimitsAndCancellation()
    {
        string prefix = new('a', 52);
        string longUtf = prefix + UtfLeft;
        string longCp = prefix + CpLeft;
        byte[] longVpd = System.Text.Encoding.UTF8.GetBytes(
            $"Vocaloid Pose Data file\r\n\r\n;\r\n0;\r\n\r\nMorph7{{{longUtf}\r\n  0.75;\r\n}}\r\n");
        var model = PmmMotionAdapterTests.Pmx([], [longUtf, longCp]);

        var prepared = VpdMotionAdapter.PrepareDisambiguated(longVpd, model, frame: 4, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(prepared.RequiresDisambiguation);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Morph, 7, longUtf), prepared.AutomaticDifference);
        Assert.Equal(new VpdBindingReference(VpdBindingTargetKind.Morph, 7, longCp), prepared.AlternativeDifference);
        Assert.True(prepared.AutomaticDifference!.TargetName.Length > 48);
        Assert.True(prepared.AlternativeDifference!.TargetName.Length > 48);

        var cpExplicit = VpdMotionAdapter.Prepare(longVpd, model, frame: 4,
            new() { Encoding = VpdTextEncoding.Cp932 }, TestContext.Current.CancellationToken);
        Assert.Equal(longCp, Assert.Single(cpExplicit.MorphKeyframes).MorphName);

        Assert.Throws<NotSupportedException>(() => VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, PmmMotionAdapterTests.Pmx(["unrelated"]), frame: 1, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<VpdFormatException>(() => VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 1, options: new() { MaxInputBytes = 16 }, cancellationToken: TestContext.Current.CancellationToken));
        byte[] invalidBom = [0xef, 0xbb, 0xbf, .. AmbiguousBoneAndMorphVpd, 0xff];
        Assert.Throws<VpdFormatException>(() => VpdMotionAdapter.PrepareDisambiguated(
            invalidBom, model, frame: 1, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<OperationCanceledException>(() => VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 1, cancellationToken: new CancellationToken(canceled: true)));
    }

    [Fact]
    public void ValidateNameReportsPoseParamNameAcrossConvertPrepareAndPrepareDisambiguated()
    {
        var model = PmmMotionAdapterTests.Pmx([UtfLeft, UtfRight, CpLeft, CpRight], [UtfLeft, CpLeft]);

        var dupBonePose = new VpdPose
        {
            Bones = [new() { Index = 0, BoneName = UtfLeft }, new() { Index = 1, BoneName = UtfLeft }]
        };
        var dupMorphPose = new VpdPose
        {
            Morphs = [new() { Index = 0, MorphName = UtfLeft, Weight = 1 }, new() { Index = 1, MorphName = UtfLeft, Weight = 0.5f }]
        };
        var blankBonePose = new VpdPose
        {
            Bones = [new() { Index = 0, BoneName = "   " }]
        };

        Assert.Throws<ArgumentException>("pose", () => VpdMotionAdapter.Convert(dupBonePose, model));
        Assert.Throws<ArgumentException>("pose", () => VpdMotionAdapter.Convert(dupMorphPose, model));
        Assert.Throws<ArgumentException>("pose", () => VpdMotionAdapter.Convert(blankBonePose, model));

        // Non-ASCII valid UTF-8 whose bytes are also valid CP932: PrepareDisambiguated enters the
        // CP932 alternative Convert(...) first; ValidateName must report "pose" (never leak "name").
        byte[] dupNonAsciiVpd =
            "Vocaloid Pose Data file\r\n\r\n;\r\n2;\r\n\r\nBone0{L±\r\n  1,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{L±\r\n  2,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\n"u8.ToArray();
        Assert.Throws<ArgumentException>("pose", () => VpdMotionAdapter.Prepare(
            dupNonAsciiVpd, model, frame: 3, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>("pose", () => VpdMotionAdapter.PrepareDisambiguated(
            dupNonAsciiVpd, model, frame: 3, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PrepareDisambiguatedFallsBackToUtf8WhenCp932AlternativeFoldsOrConflicts()
    {
        // ACP R1 counterexample: C3 81 E1 87 9B ("Á\u11DB") and C3 81 E1 81 BF ("Á\u107F") are distinct valid UTF-8 names.
        // Under default best-fit CP932 both fold to "\uFF83\u226A\u2229" (NEC 87 9B vs JIS 81 BF); under VpdReader's strict
        // DecoderFallback.ExceptionFallback, 87 9B raises VpdFormatException. Either way, UTF-8 import must succeed cleanly.
        byte[] bone0NameBytes = [0xC3, 0x81, 0xE1, 0x87, 0x9B];
        byte[] bone1NameBytes = [0xC3, 0x81, 0xE1, 0x81, 0xBF];
        string utfName0 = System.Text.Encoding.UTF8.GetString(bone0NameBytes);
        string utfName1 = System.Text.Encoding.UTF8.GetString(bone1NameBytes);
        Assert.NotEqual(utfName0, utfName1);

        byte[] vpdBytes =
        [
            .."Vocaloid Pose Data file\r\n\r\n;\r\n2;\r\n\r\nBone0{"u8, ..bone0NameBytes,
            .."\r\n  5,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{"u8, ..bone1NameBytes,
            .."\r\n  -9,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nMorph0{"u8, ..bone0NameBytes,
            .."\r\n  0.5;\r\n}\r\n\r\nMorph1{"u8, ..bone1NameBytes,
            .."\r\n  0.25;\r\n}\r\n\r\n"u8
        ];

        // Confirm default CP932 collapses both byte sequences while strict VpdReader rejects 87 9B as VpdFormatException.
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var bestFitCp932 = System.Text.Encoding.GetEncoding(932);
        Assert.Equal("\uFF83\u226A\u2229", bestFitCp932.GetString(bone0NameBytes));
        Assert.Equal(bestFitCp932.GetString(bone0NameBytes), bestFitCp932.GetString(bone1NameBytes));
        Assert.Throws<VpdFormatException>(() => VpdReader.Read(
            new MemoryStream(vpdBytes, writable: false), new() { Encoding = VpdTextEncoding.Cp932 }));

        var model = EvaluableModel(
            [utfName0, utfName1, "restA", "restB"],
            [
                new PmxMorph
                {
                    Name = utfName0, EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Position,
                    PositionOffsets = [new(0, new(0, 0, 2))]
                },
                new PmxMorph
                {
                    Name = utfName1, EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Position,
                    PositionOffsets = [new(1, new(0, 4, 0))]
                }
            ]);

        var prepared = VpdMotionAdapter.PrepareDisambiguated(
            vpdBytes, model, frame: 13, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(prepared.RequiresDisambiguation);
        Assert.NotNull(prepared.Automatic);
        Assert.Null(prepared.Alternative);
        Assert.Null(prepared.AutomaticDifference);
        Assert.Null(prepared.AlternativeDifference);
        Assert.Equal([utfName0, utfName1], prepared.Automatic!.BoneKeyframes.Select(k => k.BoneName));
        Assert.Equal((13u, new Vector3(5, 0, 0)), (prepared.Automatic.BoneKeyframes[0].Frame, prepared.Automatic.BoneKeyframes[0].Translation));
        Assert.Equal((13u, new Vector3(-9, 0, 0)), (prepared.Automatic.BoneKeyframes[1].Frame, prepared.Automatic.BoneKeyframes[1].Translation));
        Assert.Equal([(utfName0, 13u, 0.5f), (utfName1, 13u, 0.25f)],
            prepared.Automatic.MorphKeyframes.Select(k => (k.MorphName, k.Frame, k.Weight)));

        // Verify final observable deformed pose directly via CharacterAnimationController (headless).
        var rest = EditedMotionProjectTests.Rest(model);
        using var controller = new CharacterAnimationController(model, prepared.Automatic, rest.Surface, rest.Outline!);
        var sample = controller.Sample(13);
        Assert.Equal(new Vector3(5f, 0f, 1f), sample.Surface.Snapshot.Vertices[0].Position);
        Assert.Equal(new Vector3(-8f, 1f, 0f), sample.Surface.Snapshot.Vertices[1].Position);
        Assert.Equal(new Vector3(0f, 1f, 0f), sample.Surface.Snapshot.Vertices[2].Position);
        Assert.Equal(new Vector3(1f, 1f, 0f), sample.Surface.Snapshot.Vertices[3].Position);

        // Also confirm CP932 hitting ambiguous duplicate PMX model names (ParamName == "model") safely falls back to UTF-8.
        var modelWithDuplicateCpBone = PmmMotionAdapterTests.Pmx([UtfLeft, UtfRight, CpLeft, CpLeft], [UtfLeft]);
        Assert.Throws<ArgumentException>("model", () => VpdMotionAdapter.Prepare(
            AmbiguousBoneAndMorphVpd, modelWithDuplicateCpBone, frame: 17,
            new() { Encoding = VpdTextEncoding.Cp932 }, TestContext.Current.CancellationToken));
        var fallbackOnModelConflict = VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, modelWithDuplicateCpBone, frame: 17, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(fallbackOnModelConflict.RequiresDisambiguation);
        Assert.NotNull(fallbackOnModelConflict.Automatic);
        Assert.Null(fallbackOnModelConflict.Alternative);
        Assert.Equal([UtfLeft, UtfRight], fallbackOnModelConflict.Automatic!.BoneKeyframes.Select(k => k.BoneName));
    }

    [Fact]
    public void PrepareAndPrepareDisambiguatedValidateNullModelAndForwardMaxElementCount()
    {
        var token = TestContext.Current.CancellationToken;
        var model = PmmMotionAdapterTests.Pmx([UtfLeft, UtfRight, CpLeft, CpRight], [UtfLeft, CpLeft]);

        Assert.Throws<ArgumentNullException>("model", () => VpdMotionAdapter.Prepare(AmbiguousBoneAndMorphVpd, null!, 1, cancellationToken: token));
        Assert.Throws<ArgumentNullException>("model", () => VpdMotionAdapter.PrepareDisambiguated(AmbiguousBoneAndMorphVpd, null!, 1, cancellationToken: token));

        // AmbiguousBoneAndMorphVpd contains 2 bones + 1 morph = 3 elements.
        Assert.Throws<VpdFormatException>(() => VpdMotionAdapter.Prepare(
            AmbiguousBoneAndMorphVpd, model, frame: 5, options: new() { MaxElementCount = 2 }, cancellationToken: token));
        Assert.Throws<VpdFormatException>(() => VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 5, options: new() { MaxElementCount = 2 }, cancellationToken: token));

        var atLimit = VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 5, options: new() { MaxElementCount = 3 }, cancellationToken: token);
        Assert.True(atLimit.RequiresDisambiguation);
        Assert.Equal([UtfLeft, UtfRight], atLimit.Automatic!.BoneKeyframes.Select(k => k.BoneName));
        Assert.Equal([CpLeft, CpRight], atLimit.Alternative!.BoneKeyframes.Select(k => k.BoneName));
        Assert.Equal(UtfLeft, Assert.Single(atLimit.Automatic.MorphKeyframes).MorphName);
        Assert.Equal(CpLeft, Assert.Single(atLimit.Alternative.MorphKeyframes).MorphName);

        // Negative limits are caller bugs and must never be swallowed by the CP932 fallback.
        Assert.Throws<ArgumentOutOfRangeException>(() => VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 5, options: new() { MaxInputBytes = -1 }, cancellationToken: token));
        Assert.Throws<ArgumentOutOfRangeException>(() => VpdMotionAdapter.PrepareDisambiguated(
            AmbiguousBoneAndMorphVpd, model, frame: 5, options: new() { MaxElementCount = -1 }, cancellationToken: token));
    }

    private static PmxModel EvaluableModel(string[] boneNames, PmxMorph[] morphs)
    {
        Vector3[] positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(1, 1, 0)];
        return new()
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = "vpd-headless-rig", EnglishName = "", Comment = "", EnglishComment = "", Textures = [],
            Faces = [new(0, 1, 2), new(1, 3, 2)],
            Materials =
            [
                new()
                {
                    Name = "quad", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 0,
                    TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 6
                }
            ],
            Bones = boneNames.Select(name => new PmxBone
            {
                Name = name, EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }).ToArray(),
            Morphs = morphs, DisplayFrames = [], Joints = [], RigidBodies = [], SoftBodies = [],
            Vertices = positions.Select((position, index) => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [index, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
    }
}
