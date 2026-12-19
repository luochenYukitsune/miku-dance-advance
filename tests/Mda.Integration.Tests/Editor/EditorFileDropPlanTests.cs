// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Headless;
using Mda.App;
using Yukiori.Application;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorFileDropPlanTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly string directory = Path.Combine(MdaWorkRoot.Path("editor/20261113/drop688/unit"), Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void DragHintOnlyChecksBoundedSupportedPathsWithoutReadingFiles()
    {
        string[] extensions = [".pma", ".PMC", ".pmm", ".pmx", ".pmd", ".vmd", ".vpd"];
        Assert.All(extensions, extension => Assert.True(EditorFileDropPlan.CanAcceptPaths([Path.Combine(directory, "missing" + extension)])));
        Assert.True(EditorFileDropPlan.CanAcceptPaths(Enumerable.Repeat("missing.pmx", 32).ToArray()));
        Assert.False(EditorFileDropPlan.CanAcceptPaths([]));
        Assert.False(EditorFileDropPlan.CanAcceptPaths(Enumerable.Repeat("missing.pmx", 33).ToArray()));
        Assert.False(EditorFileDropPlan.CanAcceptPaths([" "]));
        Assert.False(EditorFileDropPlan.CanAcceptPaths(["model.pmx", "plugin.zip"]));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void InspectSelectionClassifiesAllValidAndRejectedBranchesWithoutReadingDisk()
    {
        var project = EditorFileDropPlan.InspectSelection([Path.Combine(directory, "scene.pma"), Path.Combine(directory, ".", "scene.pma")]);
        Assert.True(project.CanAccept);
        Assert.Equal(EditorFileDropIssue.None, project.Issue);
        Assert.True(project.HasProject);
        Assert.Equal(1, project.AcceptedCount);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.Hint.OpenProject"), project.FormatMessage());

        var models = EditorFileDropPlan.InspectSelection([Path.Combine(directory, "a.pmx"), Path.Combine(directory, "b.pmd")]);
        Assert.True(models.CanAccept);
        Assert.True(models.HasModel && !models.HasMotionOrPose);
        Assert.Equal(2, models.AcceptedCount);
        Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.Hint.ImportModels", 2), models.FormatMessage());

        var motions = EditorFileDropPlan.InspectSelection([Path.Combine(directory, "a.vmd"), Path.Combine(directory, "b.vpd")]);
        Assert.True(motions.CanAccept);
        Assert.True(!motions.HasModel && motions.HasMotionOrPose);
        Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.Hint.ImportMotions", 2), motions.FormatMessage());

        var mixed = EditorFileDropPlan.InspectSelection([Path.Combine(directory, "a.pmx"), Path.Combine(directory, "b.vmd")]);
        Assert.True(mixed.CanAccept);
        Assert.True(mixed.HasModel && mixed.HasMotionOrPose);
        Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.Hint.ImportModelsAndMotions", 2), mixed.FormatMessage());

        var blocked = EditorFileDropPlan.InspectSelection(["a.pmx"], blockedByDialogOrBusy: true);
        Assert.False(blocked.CanAccept);
        Assert.Equal(EditorFileDropIssue.BlockedByDialogOrBusy, blocked.Issue);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.BlockedByDialog"), blocked.FormatMessage());

        var folder = EditorFileDropPlan.InspectSelection(["a.pmx"], containsFolder: true);
        Assert.False(folder.CanAccept);
        Assert.Equal(EditorFileDropIssue.ContainsFolder, folder.Issue);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.FolderNotSupported"), folder.FormatMessage());

        var tooMany = EditorFileDropPlan.InspectSelection(Enumerable.Repeat("a.pmx", 33).ToArray());
        Assert.False(tooMany.CanAccept);
        Assert.Equal(EditorFileDropIssue.TooManyFiles, tooMany.Issue);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.TooManyFiles"), tooMany.FormatMessage());

        var tooManyFlag = EditorFileDropPlan.InspectSelection(null, exceedsLimit: true);
        Assert.False(tooManyFlag.CanAccept);
        Assert.Equal(EditorFileDropIssue.TooManyFiles, tooManyFlag.Issue);

        var empty = EditorFileDropPlan.InspectSelection([]);
        Assert.False(empty.CanAccept);
        Assert.Equal(EditorFileDropIssue.Empty, empty.Issue);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.InvalidSelection"), empty.FormatMessage());

        var unsupported = EditorFileDropPlan.InspectSelection(["model.pmx", "archive.zip"]);
        Assert.False(unsupported.CanAccept);
        Assert.Equal(EditorFileDropIssue.UnsupportedExtension, unsupported.Issue);
        Assert.Equal(".zip", unsupported.RejectedExample);
        Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.UnsupportedExtension", ".zip"), unsupported.FormatMessage());

        var noExt = EditorFileDropPlan.InspectSelection(["README"]);
        Assert.False(noExt.CanAccept);
        Assert.Equal(EditorFileDropIssue.UnsupportedExtension, noExt.Issue);
        Assert.Equal("README", noExt.RejectedExample);

        var blank = EditorFileDropPlan.InspectSelection([" "]);
        Assert.False(blank.CanAccept);
        Assert.Equal(EditorFileDropIssue.UnsupportedExtension, blank.Issue);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.InvalidSelection"), blank.FormatMessage());

        var projectCombo = EditorFileDropPlan.InspectSelection([Path.Combine(directory, "scene.pma"), Path.Combine(directory, "model.pmx")]);
        Assert.False(projectCombo.CanAccept);
        Assert.Equal(EditorFileDropIssue.ProjectMustBeAlone, projectCombo.Issue);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.ProjectAlone"), projectCombo.FormatMessage());

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void AssetBatchDeduplicatesNormalizedPathsAndMovesModelsBeforeMotionAndPose()
    {
        string motion = Asset("first.vmd"), model = Asset("second.pmx"), pose = Asset("third.vpd"), otherModel = Asset("fourth.pmd"), otherMotion = Asset("fifth.vmd");
        var paths = new List<string> { motion, model, pose, otherModel, otherMotion, Path.Combine(directory, ".", "second.pmx") };
        if (OperatingSystem.IsWindows()) paths.Add(model.ToUpperInvariant());
        var plan = EditorFileDropPlan.Prepare(paths, new(), EditorProjectFormat.Modern, Token);

        Assert.Equal(new[] { model, otherModel, motion, pose, otherMotion }.Select(Path.GetFullPath), plan.Requests.Select(request => request.FullPath));
        Assert.Equal(new[] { EditorFileOpenKind.Model, EditorFileOpenKind.Model, EditorFileOpenKind.Motion, EditorFileOpenKind.Pose, EditorFileOpenKind.Motion },
            plan.Requests.Select(request => request.Kind));
        paths.Clear();
        Assert.Equal(5, plan.Requests.Count);
        Assert.Throws<NotSupportedException>(() => ((IList<EditorFileOpenRequest>)plan.Requests).Clear());
    }

    [Theory]
    [InlineData("first.pma", "second.pmx")]
    [InlineData("first.pma", "second.pmc")]
    [InlineData("first.pmm", "second.vmd")]
    public void ProjectOrPmmCannotBeCombinedWithAnotherFileBeforeAnyRead(string first, string second)
    {
        var error = Assert.Throws<EditorLocalizedArgumentException>(() => EditorFileDropPlan.Prepare(
            [Path.Combine(directory, first), Path.Combine(directory, second)], new(), EditorProjectFormat.Modern, Token));
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.ProjectAlone"), error.Message);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void RepeatedProjectPathIsOneRequestAndPmmUsesTheExistingKind()
    {
        string project = Package("single.pma", PmaProjectStore.Format);
        var plan = EditorFileDropPlan.Prepare([project, Path.Combine(directory, ".", "single.pma")], new(), EditorProjectFormat.Modern, Token);
        Assert.Equal(EditorProjectFormat.Modern, Assert.Single(plan.Requests).ProjectFormat);
        string pmm = Asset("single.pmm");
        Assert.Equal(EditorFileOpenKind.Pmm, Assert.Single(EditorFileDropPlan.Prepare([pmm], new(), EditorProjectFormat.Classic, Token).Requests).Kind);
    }

    [Theory]
    [InlineData(".pma", PmaProjectStore.Format)]
    [InlineData(".pmc", PmcProjectStore.Format)]
    public void NativePackageIdentityMustMatchTheCurrentEngine(string extension, string format)
    {
        string project = Package("native" + extension, format);
        var expected = extension == ".pma" ? EditorProjectFormat.Modern : EditorProjectFormat.Classic;
        var other = extension == ".pma" ? EditorProjectFormat.Classic : EditorProjectFormat.Modern;
        var request = Assert.Single(EditorFileDropPlan.Prepare([project], new(), expected, Token).Requests);
        Assert.Equal(format, request.ProjectFormat!.PackageFormat);
        var error = Assert.ThrowsAny<NotSupportedException>(() => EditorFileDropPlan.Prepare([project], new(), other, Token));
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"), error.Message);
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"),
            EditorShellViewModel.DescribeActivityFailure(error, previewFailure: false));
        Assert.False(Directory.Exists(Path.Combine(directory, "cache")));
    }

    [Fact]
    public void NativePreflightKeepsPackageIdentityAndBudgetChecks()
    {
        string renamed = Package("renamed.pma", PmcProjectStore.Format);
        Assert.Throws<NotSupportedException>(() => EditorFileDropPlan.Prepare([renamed], new(), EditorProjectFormat.Modern, Token));
        string project = Package("bounded.pma", PmaProjectStore.Format);
        Assert.Throws<InvalidDataException>(() => EditorFileDropPlan.Prepare([project], new() { PmaPackageMaxBytes = 1 }, EditorProjectFormat.Modern, Token));
    }

    [Fact]
    public void InvalidOrMissingInputsAndCancellationCannotReturnAPartialPlan()
    {
        var error = Assert.Throws<EditorLocalizedArgumentException>(() => EditorFileDropPlan.Prepare([], new(), EditorProjectFormat.Modern, Token));
        Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.InvalidSelection"), error.Message);
        string model = Asset("present.pmx");
        Assert.Throws<FileNotFoundException>(() => EditorFileDropPlan.Prepare([model, Path.Combine(directory, "missing.vmd")], new(), EditorProjectFormat.Modern, Token));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => EditorFileDropPlan.Prepare([model], new(), EditorProjectFormat.Modern, cancelled.Token));
    }

    private string Asset(string name)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, "The existing importer validates asset contents.");
        return path;
    }

    private string Package(string name, string format)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        byte[] project = Encoding.UTF8.GetBytes("{}");
        string hash = Convert.ToHexStringLower(SHA256.HashData(project));
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var stream = zip.CreateEntry("manifest.json").Open())
            JsonSerializer.Serialize(stream, new
            {
                format, version = 1, minimumReaderVersion = 1, producer = "file-drop-plan-test", projectId = Guid.NewGuid(),
                projectPath = "project.mmdscene", projectSchema = SceneAnimationProjectStore.Version,
                files = new[] { new { path = "project.mmdscene", length = project.Length, sha256 = hash } },
                models = Array.Empty<object>(), requiredExtensions = Array.Empty<string>(), optionalExtensions = new { }
            });
        using (var stream = zip.CreateEntry("blobs/" + hash).Open()) stream.Write(project);
        return path;
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
        string root = Path.GetFullPath(MdaWorkRoot.Path("editor/20261113/drop688/unit")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string owned = Path.GetFullPath(directory);
        if (!owned.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Drop-plan test cleanup escaped its owned directory.");
        if (Directory.Exists(owned)) Directory.Delete(owned, recursive: true);
    }
}
