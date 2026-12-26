// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorVpdImportTests : IAsyncDisposable
{
    private const string CpLeft = "L\uFF82\uFF71", CpRight = "R\uFF82\uFF70";
    private const string UtfLeft = "L±", UtfRight = "R°";
    private static readonly string[] Both = [UtfRight, CpLeft, UtfLeft, CpRight];

    // C2 B1 and C2 B0 are legal in both encodings. The source indices do not select PMX slots.
    private static readonly byte[] Ambiguous =
        "Vocaloid Pose Data file\r\n\r\n;\r\n2;\r\n\r\nBone0{L±\r\n  7,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{R°\r\n  -13,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\n"u8.ToArray();

    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);

    [Theory]
    [InlineData("cancel-encoding")]
    [InlineData("change-selection")]
    [InlineData("register")]
    public Task DraftDecisionBelongsToThePreparedPoseAndItsTarget(string action) => Run(Both, async (shell, window, path) =>
    {
        shell.Browser.SelectedBoneIndex = Array.IndexOf(Both, UtfLeft);
        shell.Animation.PositionX = 5.5m;
        Assert.True(shell.Animation.HasAnyDraft);
        var original = Assert.Single(shell.Workspace.Motions).Motion;
        var import = window.ImportPoseAsync(path);
        var encoding = await EncodingPrompt(window, import);
        Assert.True(shell.Animation.HasAnyDraft);
        encoding.Close(action == "cancel-encoding" ? 0 : 2);
        if (action != "cancel-encoding")
        {
            var drafts = await NextDialog(window, import);
            Assert.Equal(EditorLocalization.Text("未登记姿态"), drafts.Title);
            if (action == "change-selection") shell.Browser.SelectedModel = null;
            drafts.Close(action == "register" ? 2 : 1);
        }
        await WaitForResultOrDialog(window, import);
        Assert.Empty(window.OwnedWindows);
        if (action == "register")
        {
            Assert.True(await import);
            var keys = Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes;
            Assert.Contains(keys, key => key.Frame == 17 && key.BoneName == UtfLeft && key.Translation.X == 5.5f);
            Assert.Contains(keys, key => key.Frame == 17 && key.BoneName == CpLeft && key.Translation.X == 7);
        }
        else
        {
            Assert.False(await import);
            Assert.Same(original, Assert.Single(shell.Workspace.Motions).Motion);
            Assert.True(shell.Animation.HasAnyDraft);
        }
    });

    [Theory]
    [InlineData("both", 1)]
    [InlineData("both", 2)]
    [InlineData("split", 2)]
    [InlineData("cp-only", 2)]
    public Task ChooseEncodingBeforeRegisteringFromTheOriginalSnapshot(string shape, int choice)
    {
        string[] names = shape switch
        {
            "both" => Both,
            "split" => [UtfRight, CpLeft],
            "cp-only" => [CpLeft, CpRight],
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        return Run(names, async (shell, window, path) =>
        {
            Assert.Equal(114, Ambiguous.Length);
            var original = Assert.Single(shell.Workspace.Motions).Motion;
            var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
            var prompt = await EncodingPrompt(window, import);
            Assert.Same(original, Assert.Single(shell.Workspace.Motions).Motion);
            var message = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(prompt.Content).Children[0]).Text;
            Assert.Contains("Bone0 → " + CpLeft, message);
            if (shape == "split") Assert.Contains("Bone1 → " + UtfRight, message);
            File.WriteAllText(path, "replaced after inspection");
            var buttons = Assert.IsType<WrapPanel>(Assert.IsType<StackPanel>(prompt.Content).Children[1]);
            var cancel = Assert.Single(buttons.Children.OfType<Button>(), b => b.IsCancel);
            Assert.Same(buttons.Children[0], cancel);
            Assert.Equal(EditorLocalization.Text("取消"), cancel.Content);
            var button = Assert.Single(buttons.Children.OfType<Button>(), b => Equals(b.Content, choice == 1 ? "UTF-8" : "CP932"));
            button.RaiseEvent(new(Button.ClickEvent));
            Assert.True(await import);
            var keys = Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes;
            Assert.Equal(shape == "split" ? 1 : 2, keys.Count);
            Assert.Contains(keys, k => k.Frame == 17 && k.BoneName == (choice == 1 ? UtfLeft : CpLeft) && k.Translation.X == 7);
            if (shape != "split")
                Assert.Contains(keys, k => k.Frame == 17 && k.BoneName == (choice == 1 ? UtfRight : CpRight) && k.Translation.X == -13);
            Assert.True(shell.Workspace.Undo());
            Assert.Empty(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes);
        });
    }

    [Theory]
    [InlineData("close")]
    [InlineData("cancel")]
    [InlineData("frame")]
    [InlineData("selection")]
    [InlineData("session")]
    [InlineData("motion")]
    public Task CancelOrStaleTargetDoesNotRegisterKeys(string change) => Run(Both, async (shell, window, path) =>
    {
        var original = Assert.Single(shell.Workspace.Motions);
        var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
        var prompt = await EncodingPrompt(window, import);
        switch (change)
        {
            case "cancel": window.FindControl<Button>("CancelOperationButton")!.RaiseEvent(new(Button.ClickEvent)); break;
            case "frame": shell.CurrentFrame++; break;
            case "selection": shell.Browser.SelectedModel = null; break;
            case "session": shell.Workspace.New(); break;
            case "motion": shell.Workspace.CommitMotion(original.ObjectId, new VmdMotion
                { BoneKeyframes = [new() { BoneName = CpLeft, Frame = 8 }] }); break;
        }
        var expected = shell.Workspace.Motions.SingleOrDefault()?.Motion;
        if (change == "close") prompt.Close();
        else prompt.Close(2);
        Assert.False(await import);
        Assert.Same(expected, shell.Workspace.Motions.SingleOrDefault()?.Motion);
        Assert.Equal(EditorActivityState.Cancelled, shell.ActivityState);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task EncodingChoiceDoesNotApproveAnOverwrite(bool approve, bool changeFrame) => Run(Both, async (shell, window, path) =>
    {
        var actor = Assert.Single(shell.Workspace.Motions);
        shell.Workspace.CommitMotion(actor.ObjectId, new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = CpLeft, Frame = 17, Translation = new(41, 0, 0) }],
        });
        var before = Assert.Single(shell.Workspace.Motions).Motion;
        var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
        (await EncodingPrompt(window, import)).Close(2);
        var overwrite = await NextDialog(window, import);
        Assert.Equal(EditorLocalization.Text("覆盖关键帧"), overwrite.Title);
        Assert.Same(before, Assert.Single(shell.Workspace.Motions).Motion);
        if (changeFrame) shell.CurrentFrame++;
        overwrite.Close(approve ? 1 : 0);
        Assert.Equal(approve && !changeFrame, await import);
        if (approve && !changeFrame)
        {
            Assert.Contains(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes,
                key => key.BoneName == CpLeft && key.Translation.X == 7);
            Assert.True(shell.Workspace.Undo());
        }
        Assert.Equal(41, Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes).Translation.X);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task SameTargetNamesFromDifferentSourceRecordsRequireAChoice(int choice) => Run(["莉陰"], async (shell, window, path) =>
    {
        // CP932 binds Bone0 and Morph1. UTF-8 binds Bone1 and Morph0 to the same two targets.
        File.WriteAllBytes(path, "Vocaloid Pose Data file\r\n\r\np.pmx;\r\n2;\r\n\r\nBone0{仉A\r\n  11,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{莉陰\r\n  -23,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nMorph0{莉陰\r\n  0.25;\r\n}\r\n\r\nMorph1{仉A\r\n  0.875;\r\n}\r\n\r\n"u8.ToArray());
        shell.CurrentFrame = 31;
        var before = Assert.Single(shell.Workspace.Motions).Motion;
        var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
        var prompt = await EncodingPrompt(window, import);
        var message = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(prompt.Content).Children[0]).Text;
        Assert.Contains("Bone0 → 莉陰", message);
        Assert.Contains("Bone1 → 莉陰", message);
        prompt.Close(choice);
        Assert.Equal(choice != 0, await import);
        var result = Assert.Single(shell.Workspace.Motions).Motion;
        if (choice == 0) { Assert.Same(before, result); return; }
        var bone = Assert.Single(result.BoneKeyframes);
        var morph = Assert.Single(result.MorphKeyframes);
        Assert.Equal(("莉陰", 31u, choice == 1 ? -23f : 11f), (bone.BoneName, bone.Frame, bone.Translation.X));
        Assert.Equal(("莉陰", 31u, choice == 1 ? .25f : .875f), (morph.MorphName, morph.Frame, morph.Weight));
    });

    [Fact]
    public Task MorphAssignmentsAlsoRequireAChoice() => Run(["root"], async (shell, window, path) =>
    {
        File.WriteAllBytes(path, "Vocaloid Pose Data file\n;\n0;\nMorph9{L±\n0.625;\n}\n"u8.ToArray());
        var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
        var prompt = await EncodingPrompt(window, import);
        var message = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(prompt.Content).Children[0]).Text;
        Assert.Contains("Morph9 → " + CpLeft, message);
        Assert.Contains("Morph9 → " + UtfLeft, message);
        prompt.Close(2);
        Assert.True(await import);
        var key = Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.MorphKeyframes);
        Assert.Equal((CpLeft, 17u, .625f), (key.MorphName, key.Frame, key.Weight));
    });

    [Theory]
    [InlineData("bom")]
    [InlineData("utf-only")]
    [InlineData("same")]
    [InlineData("cp932")]
    public Task UnambiguousMappingsKeepAutomaticImport(string mode) =>
        Run(mode == "utf-only" ? [UtfLeft, UtfRight] : Both, async (shell, window, path) =>
        {
            if (mode == "bom") File.WriteAllBytes(path, [0xef, 0xbb, 0xbf, .. Ambiguous]);
            if (mode == "same") File.WriteAllBytes(path, "Vocaloid Pose Data file\n±;\n1;\nBone0{unknown\n1,0,0;\n0,0,0,1;\n}\nMorph1{smile\n0.5;\n}\n"u8.ToArray());
            if (mode == "cp932") File.WriteAllBytes(path, [.. "Vocaloid Pose Data file\n;\n1;\nBone0{L"u8, 0xc2, 0xb1,
                .. "\n7,0,0;\n0,0,0,1;\n}\n//"u8, 0xb1]);
            var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
            await WaitForResultOrDialog(window, import);
            Assert.True(import.IsCompleted);
            Assert.True(await import);
            var motion = Assert.Single(shell.Workspace.Motions).Motion;
            if (mode == "same") Assert.Equal("smile", Assert.Single(motion.MorphKeyframes).MorphName);
            else Assert.Contains(motion.BoneKeyframes, k => k.BoneName == (mode == "cp932" ? CpLeft : UtfLeft) && k.Translation.X == 7);
        });

    [Fact]
    public Task InvalidInputShowsAnErrorWithoutChangingTheMotion() => Run(Both, async (shell, window, path) =>
    {
        File.WriteAllBytes(path, [.. Ambiguous, .. "Morph3{smile\nNaN;\n}\n"u8]);
        var before = Assert.Single(shell.Workspace.Motions).Motion;
        var import = window.OpenAssociatedFileAsync(new(path, EditorFileOpenKind.Pose, null));
        var dialog = await NextDialog(window, import);
        Assert.Equal(EditorLocalization.Text("操作失败"), dialog.Title);
        dialog.Close();
        Assert.False(await import);
        Assert.Same(before, Assert.Single(shell.Workspace.Motions).Motion);
        Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
    });

    [Fact]
    public void PublicOptionsStayExplicitAndInvalidInputsDoNotGainAFallback()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vpd");
        var model = Model(Both);
        try
        {
            File.WriteAllBytes(path, Ambiguous);
            foreach (var encoding in new[] { VpdTextEncoding.Auto, VpdTextEncoding.Utf8, VpdTextEncoding.Cp932 })
            {
                var motion = EditorProjectInterchange.PrepareVpd(path, model, 17, new() { Encoding = encoding }, TestContext.Current.CancellationToken);
                Assert.Equal(encoding == VpdTextEncoding.Cp932 ? new[] { CpLeft, CpRight } : new[] { UtfLeft, UtfRight },
                    motion.BoneKeyframes.Select(k => k.BoneName));
            }
            Assert.Throws<NotSupportedException>(() => EditorVpdImport.Prepare(path, Model(["root"]), 17, TestContext.Current.CancellationToken));
            Assert.Throws<OperationCanceledException>(() => EditorVpdImport.Prepare(path, model, 17, new(true)));
            File.WriteAllBytes(path, [0xef, 0xbb, 0xbf, .. Ambiguous, 0xff]);
            Assert.Throws<VpdFormatException>(() => EditorVpdImport.Prepare(path, model, 17, TestContext.Current.CancellationToken));
            using (var stream = File.Create(path)) stream.SetLength(new VpdReadOptions().MaxInputBytes + 1L);
            Assert.Throws<InvalidDataException>(() => EditorVpdImport.Prepare(path, model, 17, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PrepareVpdAndPrepareVpdDisambiguatedEnforceNullModelZeroLimitAndElementCount()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vpd");
        var model = Model(Both);
        var token = TestContext.Current.CancellationToken;
        try
        {
            File.WriteAllBytes(path, Ambiguous);

            Assert.Throws<ArgumentNullException>("model", () => EditorProjectInterchange.PrepareVpd(path, null!, 17, token: token));
            Assert.Throws<ArgumentNullException>("model", () => EditorProjectInterchange.PrepareVpdDisambiguated(path, null!, 17, token: token));

            // Exceeding MaxInputBytes (including MaxInputBytes == 0 on a non-empty file) fails during byte freezing with InvalidDataException.
            Assert.Throws<InvalidDataException>(() => EditorProjectInterchange.PrepareVpd(path, model, 17, new() { MaxInputBytes = 16 }, token));
            Assert.Throws<InvalidDataException>(() => EditorProjectInterchange.PrepareVpdDisambiguated(path, model, 17, new() { MaxInputBytes = 16 }, token));
            Assert.Throws<InvalidDataException>(() => EditorProjectInterchange.PrepareVpdDisambiguated(path, model, 17, new() { MaxInputBytes = 0 }, token));

            // MaxElementCount is forwarded into VpdMotionAdapter (Ambiguous contains 2 bones).
            Assert.Throws<VpdFormatException>(() => EditorProjectInterchange.PrepareVpdDisambiguated(path, model, 17, new() { MaxElementCount = 1 }, token));
            var prepared = EditorProjectInterchange.PrepareVpdDisambiguated(path, model, 17, new() { MaxElementCount = 2 }, token);
            Assert.True(prepared.RequiresDisambiguation);
            Assert.Equal([UtfLeft, UtfRight], prepared.Automatic!.BoneKeyframes.Select(k => k.BoneName));
            Assert.Equal([CpLeft, CpRight], prepared.Alternative!.BoneKeyframes.Select(k => k.BoneName));

            // Empty file with MaxInputBytes == 0 passes freezing (EOF confirmed) and reaches VpdReader validation.
            File.WriteAllBytes(path, []);
            Assert.Throws<VpdFormatException>(() => EditorProjectInterchange.PrepareVpdDisambiguated(path, model, 17, new() { MaxInputBytes = 0 }, token));
            Assert.Throws<OperationCanceledException>(() => EditorProjectInterchange.PrepareVpdDisambiguated(path, model, 17, new() { MaxInputBytes = 0 }, new(canceled: true)));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task DisambiguatedVpdImportRoundTripsThroughVmdExportAndProjectReload(int choice) => session.Dispatch(async () =>
    {
        var token = TestContext.Current.CancellationToken;
        string expectedLeft = choice == 1 ? UtfLeft : CpLeft;
        string expectedRight = choice == 1 ? UtfRight : CpRight;
        string dir = Path.Combine(Path.GetTempPath(), $"vpd-vmd-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var shell = new EditorShellViewModel();
        var window = new EditorWindow(false);
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
        window.DataContext = shell;
        window.Show();
        try
        {
            var model = Model(Both);
            string modelPath = Path.Combine(dir, "rig.pmx");
            string vpdPath = Path.Combine(dir, "ambiguous.vpd");
            string vmdPath = Path.Combine(dir, "exported.vmd");
            string projectPath = Path.Combine(dir, "roundtrip.pma");
            File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
            File.WriteAllBytes(vpdPath,
                "Vocaloid Pose Data file\r\n\r\n;\r\n2;\r\n\r\nBone0{L±\r\n  7,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nBone1{R°\r\n  -13,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\nMorph0{L±\r\n  0.625;\r\n}\r\n\r\n"u8.ToArray());

            shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath), ModelRole.Character);
            shell.CurrentFrame = 17;
            Dispatcher.UIThread.RunJobs();

            var actor = Assert.Single(shell.Workspace.Motions);
            shell.Workspace.CommitMotion(actor.ObjectId, new VmdMotion
            {
                ModelName = "rig",
                BoneKeyframes = [new() { BoneName = expectedLeft, Frame = 17, Translation = new(41, 0, 0) }],
            });

            var import = window.OpenAssociatedFileAsync(new(vpdPath, EditorFileOpenKind.Pose, null));
            (await EncodingPrompt(window, import)).Close(choice);
            var overwrite = await NextDialog(window, import);
            Assert.Equal(EditorLocalization.Text("覆盖关键帧"), overwrite.Title);
            overwrite.Close(1);
            Assert.True(await import);

            var updated = Assert.Single(shell.Workspace.Motions);
            Assert.NotNull(updated.Asset);
            Assert.Equal(2, updated.Motion.BoneKeyframes.Count);
            Assert.Contains(updated.Motion.BoneKeyframes, k => k.Frame == 17 && k.BoneName == expectedLeft && k.Translation.X == 7);
            Assert.Contains(updated.Motion.BoneKeyframes, k => k.Frame == 17 && k.BoneName == expectedRight && k.Translation.X == -13);
            var morph = Assert.Single(updated.Motion.MorphKeyframes);
            Assert.Equal((expectedLeft, 17u, .625f), (morph.MorphName, morph.Frame, morph.Weight));

            EditorProjectInterchange.ExportVmd(vmdPath, updated.Motion, updated.Asset!.AnsiCodePage, token: token);
            VmdMotion exported;
            using (var input = File.OpenRead(vmdPath)) exported = VmdReader.Read(input);
            Assert.Equal(2, exported.BoneKeyframes.Count);
            Assert.Contains(exported.BoneKeyframes, k => k.Frame == 17 && k.BoneName == expectedLeft && k.Translation.X == 7);
            Assert.Contains(exported.BoneKeyframes, k => k.Frame == 17 && k.BoneName == expectedRight && k.Translation.X == -13);
            var exportedMorph = Assert.Single(exported.MorphKeyframes);
            Assert.Equal((expectedLeft, 17u, .625f), (exportedMorph.MorphName, exportedMorph.Frame, exportedMorph.Weight));

            shell.Workspace.Save(projectPath, token);
            using var reloaded = new EditorProjectWorkspace();
            reloaded.Open(projectPath, token);
            var reopened = Assert.Single(reloaded.Motions);
            Assert.NotNull(reopened.Asset);
            Assert.Equal(updated.Asset.Sha256, reopened.Asset!.Sha256);
            Assert.Equal(2, reopened.Motion.BoneKeyframes.Count);
            Assert.Contains(reopened.Motion.BoneKeyframes, k => k.Frame == 17 && k.BoneName == expectedLeft && k.Translation.X == 7);
            Assert.Contains(reopened.Motion.BoneKeyframes, k => k.Frame == 17 && k.BoneName == expectedRight && k.Translation.X == -13);
            var reopenedMorph = Assert.Single(reopened.Motion.MorphKeyframes);
            Assert.Equal((expectedLeft, 17u, .625f), (reopenedMorph.MorphName, reopenedMorph.Frame, reopenedMorph.Weight));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close(0);
            window.DataContext = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task EncodedByteCollisionAfterVpdImportBlocksExportAndProjectSaveWhilePreservingSnapshot() => session.Dispatch(async () =>
    {
        var token = TestContext.Current.CancellationToken;
        string dir = Path.Combine(Path.GetTempPath(), $"vpd-vmd-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var shell = new EditorShellViewModel();
        var window = new EditorWindow(false);
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
        window.DataContext = shell;
        window.Show();
        try
        {
            var model = Model(["中", "ﾖﾐ"]);
            string modelPath = Path.Combine(dir, "rig.pmx");
            string vpdPath = Path.Combine(dir, "alias.vpd");
            string vmdPath = Path.Combine(dir, "retained.vmd");
            string projectPath = Path.Combine(dir, "snapshot.pma");
            File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
            File.WriteAllBytes(vpdPath, [0xef, 0xbb, 0xbf, .. "Vocaloid Pose Data file\r\n\r\n;\r\n1;\r\n\r\nBone0{ﾖﾐ\r\n  14,0,0;\r\n  0,0,0,1;\r\n}\r\n\r\n"u8]);

            shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath), ModelRole.Character);
            shell.CurrentFrame = 17;
            Dispatcher.UIThread.RunJobs();

            // CP936 中 and CP932 ﾖﾐ both serialize to bytes D6 D0.
            var actor = Assert.Single(shell.Workspace.Motions);
            var originalAsset = SceneMotionAsset.FromMotion(new VmdMotion
            {
                ModelName = "rig",
                BoneKeyframes = [new() { BoneName = "中", Frame = 3, Translation = new(3, 0, 0), OriginalName = new("中", [0xd6, 0xd0], 936) }],
            }, options: new() { AnsiCodePage = 932 });
            shell.Workspace.BindMotion(actor.ObjectId, originalAsset);

            EditorProjectInterchange.ExportVmd(vmdPath, originalAsset.Motion, originalAsset.AnsiCodePage, token: token);
            shell.Workspace.Save(projectPath, token);
            byte[] retainedVmdBytes = File.ReadAllBytes(vmdPath);
            byte[] retainedProjectBytes = File.ReadAllBytes(projectPath);

            var import = window.OpenAssociatedFileAsync(new(vpdPath, EditorFileOpenKind.Pose, null));
            await WaitForResultOrDialog(window, import);
            Assert.True(await import);

            var colliding = Assert.Single(shell.Workspace.Motions);
            Assert.Null(colliding.Asset);
            Assert.Throws<ArgumentException>("bones[1].name", () => SceneMotionAsset.FromMotion(colliding.Motion));
            Assert.Throws<ArgumentException>("bones[1].name", () => VmdWriter.ToBytes(colliding.Motion));
            Assert.Throws<ArgumentException>("bones[1].name", () => EditorProjectInterchange.ExportVmd(vmdPath, colliding.Motion, 932, token: token));
            Assert.Throws<NotSupportedException>(() => shell.Workspace.Save(projectPath, token));
            Assert.Equal(retainedVmdBytes, File.ReadAllBytes(vmdPath));
            Assert.Equal(retainedProjectBytes, File.ReadAllBytes(projectPath));

            using (var reopened = new EditorProjectWorkspace())
            {
                reopened.Open(projectPath, token);
                var snapshotActor = Assert.Single(reopened.Motions);
                Assert.Equal(originalAsset.Sha256, snapshotActor.Asset!.Sha256);
                var snapshotKey = Assert.Single(snapshotActor.Motion.BoneKeyframes);
                Assert.Equal(("中", 3u, 3f), (snapshotKey.BoneName, snapshotKey.Frame, snapshotKey.Translation.X));
            }

            byte[] transcodedBytes = VmdWriter.ToBytes(colliding.Motion, new() { PreserveOriginalNames = false });
            Assert.Equal(new byte[] { 0x92, 0x86 }, transcodedBytes[54..56]);
            Assert.Equal(new byte[] { 0xd6, 0xd0 }, transcodedBytes[165..167]);
            var transcoded = SceneMotionAsset.FromMotion(colliding.Motion, options: new() { PreserveOriginalNames = false });
            Assert.Equal(new[] { ("中", 3u, 3f), ("ﾖﾐ", 17u, 14f) },
                transcoded.Motion.BoneKeyframes.Select(k => (k.BoneName, k.Frame, k.Translation.X)));

            Assert.True(shell.Workspace.Undo());
            var restored = Assert.Single(shell.Workspace.Motions);
            Assert.Equal(originalAsset.Sha256, restored.Asset!.Sha256);
            var restoredKey = Assert.Single(restored.Motion.BoneKeyframes);
            Assert.Equal(("中", 3u, 3f), (restoredKey.BoneName, restoredKey.Frame, restoredKey.Translation.X));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close(0);
            window.DataContext = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        return true;
    }, TestContext.Current.CancellationToken);

    private static async Task<Window> EncodingPrompt(EditorWindow owner, Task<bool> import)
    {
        var dialog = await NextDialog(owner, import);
        Assert.Equal(EditorLocalization.Text("Mda.Text.Vpd.EncodingTitle"), dialog.Title);
        return dialog;
    }

    private static async Task<Window> NextDialog(EditorWindow owner, Task<bool> import)
    {
        await WaitForResultOrDialog(owner, import);
        Assert.False(import.IsCompleted);
        return Assert.Single(owner.OwnedWindows, child => child.IsVisible);
    }

    private static async Task WaitForResultOrDialog(EditorWindow owner, Task<bool> import)
    {
        while (!import.IsCompleted && !owner.OwnedWindows.Any(child => child.IsVisible))
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    private Task Run(string[] names, Func<EditorShellViewModel, EditorWindow, string, Task> exercise)
        => session.Dispatch(async () =>
        {
            using var shell = new EditorShellViewModel();
            var window = new EditorWindow(false);
            window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
            window.DataContext = shell;
            window.Show();
            string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vpd");
            try
            {
                File.WriteAllBytes(path, Ambiguous);
                string modelPath = Path.ChangeExtension(path, ".pmx");
                shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(Model(names), modelPath), ModelRole.Character);
                shell.CurrentFrame = 17;
                Dispatcher.UIThread.RunJobs();
                await exercise(shell, window, path);
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close(0);
                window.DataContext = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
                File.Delete(path);
            }
            return true;
        }, TestContext.Current.CancellationToken);

    private static PmxModel Model(string[] names)
    {
        var mesh = MorphApplicationTests.Model([MorphApplicationTests.Position("smile", Vector3.UnitY),
            MorphApplicationTests.Position("莉陰", Vector3.UnitX),
            MorphApplicationTests.Position(CpLeft, Vector3.UnitX), MorphApplicationTests.Position(UtfLeft, Vector3.UnitZ)]);
        return new()
        {
            Header = mesh.Header, Name = "rig", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = mesh.Vertices, Faces = mesh.Faces, Textures = mesh.Textures, Materials = mesh.Materials,
            Bones = names.Select(name => new PmxBone
            {
                Name = name, EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate,
            }).ToArray(),
            Morphs = mesh.Morphs, DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
        };
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
