// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed partial class EditorProjectPersistenceRoutingTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession dispatcher = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneCameraVmdRoutesToSceneAndSurvivesUndoSaveAndExport(bool classic)
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var compatible = files.Workspace();
            var engine = classic ? compatible.RenderEngine : EditorModernRenderEngine.Instance;
            using var shell = new EditorShellViewModel(new PmmCameraPose(new(0, 10, 0), default, -45, 30, true), engine);
            shell.Workspace.PackageCacheDirectory = files.Path("motion-cache");
            var actor = files.AddModel(shell.Workspace);
            var dance = new VmdMotion { ModelName = "dance", BoneKeyframes = [new() { BoneName = "root", Frame = 12, Rotation = Quaternion.Identity }] };
            shell.Workspace.BindMotion(actor, SceneMotionAsset.FromMotion(dance));
            shell.Workspace.CommitSceneMotion(new() { ModelName = "カメラ・照明", LightKeyframes = [new() { Frame = 5, Color = Vector3.One, Direction = -Vector3.UnitY }] });
            byte[] interpolation = Enumerable.Range(1, 24).Select(i => (byte)i).ToArray();
            var camera = new VmdCameraKeyframe { Frame = 33, Distance = -42, Interest = new(2, 9, 0),
                Rotation = new(.1f, .2f, .3f), ViewAngle = 36, Perspective = false, Interpolation = interpolation };
            string input = files.Path("camera-in.vmd");
            EditorProjectInterchange.ExportSceneVmd(input, new() { CameraKeyframes = [camera] }, Token);
            var window = new EditorWindow(false);
            try
            {
                window.DataContext = shell;
                Assert.True(await window.OpenAssociatedFileAsync(new(input, EditorFileOpenKind.Motion, null)));
                VmdMotion Scene() => shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion!.Motion;
                Assert.Equal(33u, Assert.Single(Scene().CameraKeyframes).Frame);
                Assert.True(shell.Workspace.Undo());
                Assert.Empty(Scene().CameraKeyframes);
                Assert.True(shell.Workspace.Redo());
                string project = files.Path(classic ? "motion.pmc" : "motion.pma");
                shell.Workspace.Save(project, Token);
                shell.Workspace.New();
                shell.Workspace.Open(project, Token);
                Assert.Equal(12u, Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes).Frame);
                string output = files.Path("camera-out.vmd");
                EditorProjectInterchange.ExportSceneVmd(output, Scene(), Token);
                var exported = EditorProjectInterchange.PrepareVmd(output, token: Token).Motion;
                Assert.Equal("カメラ・照明", exported.ModelName);
                Assert.Empty(exported.BoneKeyframes);
                Assert.Equal(5u, Assert.Single(exported.LightKeyframes).Frame);
                var actual = Assert.Single(exported.CameraKeyframes);
                Assert.Equal(camera.Frame, actual.Frame);
                Assert.Equal(camera.Interest, actual.Interest);
                Assert.Equal(camera.Distance, actual.Distance);
                Assert.Equal(camera.Rotation, actual.Rotation);
                Assert.Equal(camera.ViewAngle, actual.ViewAngle);
                Assert.False(actual.Perspective);
                Assert.Equal(interpolation, actual.Interpolation.ToArray());
            }
            finally
            {
                window.DataContext = null;
                window.FindControl<EditorViewportHost>("SceneViewport")!.Dispose();
                window.Close();
            }
            return true;
        }, Token);

    [Fact]
    public async Task SceneVmdReplacesOnlySuppliedChannelsAndExportsSceneRecordsWithOriginalHeader()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            var previous = new VmdMotion
            {
                ModelName = "legacy", CameraKeyframes = [new() { Frame = 2 }],
                LightKeyframes = [new() { Frame = 3 }], SelfShadowKeyframes = [new() { Frame = 4, Mode = 1 }],
                BoneKeyframes = [new() { BoneName = "retained", Frame = 1, Rotation = Quaternion.Identity }]
            };
            var imported = new VmdMotion
            {
                ModelName = "mixed", LightKeyframes = [new() { Frame = 20 }, new() { Frame = 20, Color = Vector3.One }],
                IkKeyframes = [new() { Frame = 6 }]
            };
            Assert.False(EditorProjectInterchange.IsStandaloneSceneMotion(imported));
            var merged = EditorProjectInterchange.MergeSceneVmd(previous, imported);
            Assert.Same(previous.CameraKeyframes, merged.CameraKeyframes);
            Assert.Same(previous.SelfShadowKeyframes, merged.SelfShadowKeyframes);
            Assert.Same(previous.BoneKeyframes, merged.BoneKeyframes);
            Assert.Same(imported.LightKeyframes, merged.LightKeyframes);
            Assert.Empty(merged.IkKeyframes);
            string path = files.Path("scene.vmd");
            EditorProjectInterchange.ExportSceneVmd(path, merged, Token);
            var bytes = File.ReadAllBytes(path);
            var exported = EditorProjectInterchange.PrepareVmd(path, token: Token).Motion;
            Assert.True(EditorProjectInterchange.IsStandaloneSceneMotion(exported));
            Assert.Equal(2, exported.LightKeyframes.Count);
            Assert.Equal(Vector3.One, exported.LightKeyframes[1].Color);
            Assert.Equal(1, Assert.Single(exported.SelfShadowKeyframes).Mode);
            Assert.Equal("カメラ・照明", exported.ModelName);
            Assert.Throws<InvalidDataException>(() => EditorProjectInterchange.ExportSceneVmd(path, new(), Token));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            return true;
        }, Token);

    [Fact]
    public void SelectedEngineDeclaresAnImmutableNativePackageIdentity()
    {
        using var files = new Fixture();
        using var modern = new EditorProjectWorkspace();
        using var classic = files.Workspace();
        Assert.Same(EditorProjectFormat.Modern, modern.ProjectFormat);
        Assert.Same(EditorProjectFormat.Classic, classic.ProjectFormat);
        Assert.Equal(PmaProjectStore.Format, modern.ProjectFormat.PackageFormat);
        Assert.Equal(PmcProjectStore.Format, classic.ProjectFormat.PackageFormat);
        Assert.Equal(".pma", modern.ProjectFormat.Extension);
        Assert.Equal(".pmc", classic.ProjectFormat.Extension);
        Assert.Throws<InvalidDataException>(() => EditorProjectFormat.FromPackageFormat("unknown"));
    }

    [Fact]
    public async Task ClearingTheLastMaterialMappingIsSavedAndReopensWithoutIt()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
            Guid id = files.AddModel(workspace);
            var profile = new D3D12MaterialBindingProfile("route.mapping", "Route mapping",
                D3D12MaterialBindingLayout.Capture(workspace.Session!.Objects.Single().Source).Fingerprint, []);
            workspace.MaterialBindings.Add(id, profile);
            string path = files.Path("mapping.pma");
            workspace.Save(path, Token);
            Assert.Contains(ReadPackageFiles(path), p => p.StartsWith(D3D12MaterialBindingPma.ResourcePrefix, StringComparison.OrdinalIgnoreCase));
            await Task.Run(() => workspace.Open(path, Token), Token);
            Assert.Single(workspace.MaterialBindings);

            // Clearing the last mapping must omit the retained mapping index and its orphaned resources from the saved package.
            workspace.MaterialBindings.Clear();
            string cleared = files.Path("cleared.pma");
            workspace.Save(cleared, Token);
            Assert.DoesNotContain(ReadPackageFiles(cleared), p => p.StartsWith(D3D12MaterialBindingPma.ResourcePrefix, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(D3D12MaterialBindingPma.ExtensionName, ReadPackageExtensions(cleared));
            await Task.Run(() => workspace.Open(cleared, Token), Token);
            Assert.Empty(workspace.MaterialBindings);

            // Removing the mapped model while keeping another model must reopen without InvalidDataException and drop its resources.
            await Task.Run(() => workspace.Open(path, Token), Token);
            Guid mappedId = Assert.Single(workspace.MaterialBindings).Key;
            Guid keptId = files.AddModel(workspace);
            workspace.RemoveModel(mappedId);
            Assert.Empty(workspace.MaterialBindings);
            string removed = files.Path("removed-mapped.pma");
            workspace.Save(removed, Token);
            Assert.DoesNotContain(ReadPackageFiles(removed), p => p.StartsWith(D3D12MaterialBindingPma.ResourcePrefix, StringComparison.OrdinalIgnoreCase));
            await Task.Run(() => workspace.Open(removed, Token), Token);
            Assert.Empty(workspace.MaterialBindings);
            Assert.Single(workspace.Session!.Objects);

            // Removing one of two mapped models must retain only the remaining mapping's resources.
            await Task.Run(() => workspace.Open(path, Token), Token);
            Guid firstId = Assert.Single(workspace.MaterialBindings).Key;
            Guid secondId = files.AddModel(workspace);
            var secondProfile = new D3D12MaterialBindingProfile("route.mapping.2", "Second mapping",
                D3D12MaterialBindingLayout.Capture(workspace.Session!.Objects.Single(o => o.Id == secondId).Source).Fingerprint, []);
            workspace.MaterialBindings.Add(secondId, secondProfile);
            string both = files.Path("both-mapped.pma");
            workspace.Save(both, Token);
            await Task.Run(() => workspace.Open(both, Token), Token);
            workspace.MaterialBindings.Remove(firstId);
            string oneLeft = files.Path("one-mapped.pma");
            workspace.Save(oneLeft, Token);
            string[] remainingFiles = ReadPackageFiles(oneLeft);
            Assert.DoesNotContain(remainingFiles, p => p.StartsWith(D3D12MaterialBindingPma.ResourcePrefix + firstId.ToString("N") + "/", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(remainingFiles, p => p.StartsWith(D3D12MaterialBindingPma.ResourcePrefix + secondId.ToString("N") + "/", StringComparison.OrdinalIgnoreCase));
            await Task.Run(() => workspace.Open(oneLeft, Token), Token);
            Assert.Equal(secondId, Assert.Single(workspace.MaterialBindings).Key);
            return true;
        }, Token);

    [Fact]
    public async Task SavingWithMissingTextureEmptyReopensInWorkspaceWithMissingImageFallback()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            string modelDir = files.Path("missing-tex-model");
            Directory.CreateDirectory(modelDir);
            byte[] bmpA = EditorClassicToonPackageTests.Bitmap();
            byte[] bmpB = EditorClassicToonPackageTests.Bitmap();
            bmpB[54] = 99;
            string missingTex = System.IO.Path.Combine(modelDir, "missing.bmp");
            string keepTex = System.IO.Path.Combine(modelDir, "keep.bmp");
            File.WriteAllBytes(missingTex, bmpA);
            File.WriteAllBytes(keepTex, bmpB);

            var basis = EditorRecoveryPmaIntegrationTests.Model();
            var m0 = basis.Materials[0];
            var twoMaterialModel = new PmxModel
            {
                Header = basis.Header, Name = "two-mat", EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = basis.Vertices, Faces = [basis.Faces[0], basis.Faces[0]],
                Textures = ["missing.bmp", "keep.bmp"],
                Materials =
                [
                    new() { Name = "mat-missing", EnglishName = "", Diffuse = m0.Diffuse, Specular = m0.Specular,
                        SpecularPower = m0.SpecularPower, Ambient = m0.Ambient, DrawMode = m0.DrawMode,
                        EdgeColor = m0.EdgeColor, EdgeSize = m0.EdgeSize, TextureIndex = 0, SphereTextureIndex = -1,
                        SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3 },
                    new() { Name = "mat-keep", EnglishName = "", Diffuse = m0.Diffuse, Specular = m0.Specular,
                        SpecularPower = m0.SpecularPower, Ambient = m0.Ambient, DrawMode = m0.DrawMode,
                        EdgeColor = m0.EdgeColor, EdgeSize = m0.EdgeSize, TextureIndex = 1, SphereTextureIndex = -1,
                        SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3 }
                ],
                Bones = basis.Bones, Morphs = basis.Morphs, DisplayFrames = basis.DisplayFrames,
                RigidBodies = basis.RigidBodies, Joints = basis.Joints, SoftBodies = basis.SoftBodies
            };
            string modelPath = System.IO.Path.Combine(modelDir, "model.pmx");
            File.WriteAllBytes(modelPath, PmxWriter.ToBytes(twoMaterialModel));

            using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("missing-modern-cache") };
            var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(modelPath, modern.Preferences.PmxMaxBytes, Token);
            modern.AddModel(modelPath, asset, ModelRole.Character);
            Assert.True(modern.Session!.Objects.Single().Source.Surface.Snapshot.Materials[0].DiffuseTexture >= 0);
            Assert.True(modern.Session.Objects.Single().Source.Surface.Snapshot.Materials[1].DiffuseTexture >= 0);

            string pmaPath = files.Path("missing-empty.pma");
            modern.Save(pmaPath, Token);
            byte[] originalBytes = File.ReadAllBytes(pmaPath);

            File.Delete(missingTex);
            var strictError = Assert.ThrowsAny<IOException>(() => modern.Save(pmaPath, Token));
            var missing = MissingModelDependencyException.Find(strictError);
            Assert.NotNull(missing);
            Assert.Equal("missing.bmp", missing.TextureReference);
            Assert.Equal(originalBytes, File.ReadAllBytes(pmaPath));

            modern.Save(pmaPath, leaveMissingModelDependenciesEmpty: true, Token);
            await Task.Run(() => modern.Open(pmaPath, Token), Token);
            var reopenedModel = Assert.Single(modern.Motions).Model;
            Assert.Equal("", reopenedModel.Textures[0]);
            Assert.NotEqual("", reopenedModel.Textures[1]);
            Assert.Equal(0, reopenedModel.Materials[0].TextureIndex);
            var reopenedSurface = Assert.Single(modern.Session!.Objects).Source.Surface.Snapshot;
            Assert.Equal(-1, reopenedSurface.Materials[0].DiffuseTexture);
            Assert.True(reopenedSurface.Materials[1].DiffuseTexture >= 0);
            Assert.Equal(EditorTextureLoader.Decode(bmpB, "keep.bmp", Token).Rgba.ToArray(),
                reopenedSurface.Textures[reopenedSurface.Materials[1].DiffuseTexture].Rgba.ToArray());

            // Also verify Classic .pmc save/reopen when an empty diffuse slot is present.
            File.WriteAllBytes(missingTex, bmpA);
            using var classic = files.Workspace();
            classic.AddModel(modelPath, EditorProjectWorkspace.LoadModelAssetWithLimits(modelPath, classic.Preferences.PmxMaxBytes, Token), ModelRole.Character);
            File.Delete(missingTex);
            string pmcPath = files.Path("missing-empty.pmc");
            classic.Save(pmcPath, leaveMissingModelDependenciesEmpty: true, Token);
            await Task.Run(() => classic.Open(pmcPath, Token), Token);
            var classicSurface = Assert.Single(classic.Session!.Objects).Source.Surface.Snapshot;
            Assert.Equal(-1, classicSurface.Materials[0].DiffuseTexture);
            Assert.True(classicSurface.Materials[1].DiffuseTexture >= 0);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopenedPackageWithDeletedExtractedTextureSavesEmptyOnOptInAndReopensDegraded(bool classic)
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            string modelDir = files.Path(classic ? "reopen-missing-classic" : "reopen-missing-modern");
            Directory.CreateDirectory(modelDir);
            byte[] bmpA = EditorClassicToonPackageTests.Bitmap();
            byte[] bmpB = EditorClassicToonPackageTests.Bitmap();
            bmpB[54] = 77;
            File.WriteAllBytes(System.IO.Path.Combine(modelDir, "missing.bmp"), bmpA);
            File.WriteAllBytes(System.IO.Path.Combine(modelDir, "keep.bmp"), bmpB);

            var basis = EditorRecoveryPmaIntegrationTests.Model();
            var m0 = basis.Materials[0];
            var twoMaterialModel = new PmxModel
            {
                Header = basis.Header, Name = "reopen-two-mat", EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = basis.Vertices, Faces = [basis.Faces[0], basis.Faces[0]],
                Textures = ["missing.bmp", "keep.bmp"],
                Materials =
                [
                    new() { Name = "mat-missing", EnglishName = "", Diffuse = m0.Diffuse, Specular = m0.Specular,
                        SpecularPower = m0.SpecularPower, Ambient = m0.Ambient, DrawMode = m0.DrawMode,
                        EdgeColor = m0.EdgeColor, EdgeSize = m0.EdgeSize, TextureIndex = 0, SphereTextureIndex = -1,
                        SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3 },
                    new() { Name = "mat-keep", EnglishName = "", Diffuse = m0.Diffuse, Specular = m0.Specular,
                        SpecularPower = m0.SpecularPower, Ambient = m0.Ambient, DrawMode = m0.DrawMode,
                        EdgeColor = m0.EdgeColor, EdgeSize = m0.EdgeSize, TextureIndex = 1, SphereTextureIndex = -1,
                        SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3 }
                ],
                Bones = basis.Bones, Morphs = basis.Morphs, DisplayFrames = basis.DisplayFrames,
                RigidBodies = basis.RigidBodies, Joints = basis.Joints, SoftBodies = basis.SoftBodies
            };
            string modelPath = System.IO.Path.Combine(modelDir, "model.pmx");
            File.WriteAllBytes(modelPath, PmxWriter.ToBytes(twoMaterialModel));

            using var workspace = classic
                ? files.Workspace()
                : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("reopen-modern-cache") };
            workspace.AddModel(modelPath, EditorProjectWorkspace.LoadModelAssetWithLimits(modelPath, workspace.Preferences.PmxMaxBytes, Token), ModelRole.Character);
            string packagePath = files.Path(classic ? "reopen-missing.pmc" : "reopen-missing.pma");
            workspace.Save(packagePath, Token);
            byte[] originalBytes = File.ReadAllBytes(packagePath);

            // Reopen the package so the unedited model's original and edited bundles share one extracted directory.
            await Task.Run(() => workspace.Open(packagePath, Token), Token);
            string extractedModelPath = Assert.Single(workspace.Session!.Objects).SourcePath;
            var extractedModel = PmxReader.Read(extractedModelPath);
            string extractedMissing = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(extractedModelPath)!, extractedModel.Textures[0]);
            Assert.True(File.Exists(extractedMissing));
            File.Delete(extractedMissing);

            var strictError = Assert.ThrowsAny<IOException>(() => workspace.Save(packagePath, Token));
            var missing = MissingModelDependencyException.Find(strictError);
            Assert.NotNull(missing);
            Assert.Equal(extractedModel.Textures[0], missing.TextureReference);
            Assert.Equal(originalBytes, File.ReadAllBytes(packagePath));

            workspace.Save(packagePath, leaveMissingModelDependenciesEmpty: true, Token);
            await Task.Run(() => workspace.Open(packagePath, Token), Token);
            var reopenedModel = Assert.Single(workspace.Motions).Model;
            Assert.Equal("", reopenedModel.Textures[0]);
            Assert.NotEqual("", reopenedModel.Textures[1]);
            var reopenedSurface = Assert.Single(workspace.Session!.Objects).Source.Surface.Snapshot;
            Assert.Equal(-1, reopenedSurface.Materials[0].DiffuseTexture);
            Assert.True(reopenedSurface.Materials[1].DiffuseTexture >= 0);
            Assert.Equal(EditorTextureLoader.Decode(bmpB, "keep.bmp", Token).Rgba.ToArray(),
                reopenedSurface.Textures[reopenedSurface.Materials[1].DiffuseTexture].Rgba.ToArray());
            return true;
        }, Token);

    [Theory]
    [InlineData(SceneMediaKind.Audio, "secret.txt")]
    [InlineData(SceneMediaKind.Video, "secrets.json")]
    [InlineData(SceneMediaKind.BackgroundImage, "private.key")]
    public async Task CreatePmmCandidateRejectsDisallowedMediaFilesEndToEnd(SceneMediaKind kind, string fileName)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("pmm-media-cache") };
            files.AddModel(workspace);
            workspace.Session!.Edit(edit =>
            {
                edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { Backend = ProjectPhysicsBackend.Bullet } };
            }, Token);
            string pmmPath = files.Path("media.pmm");
            EditorProjectInterchange.ExportPmm(pmmPath, workspace.Session, token: Token);
            File.WriteAllText(files.Path(fileName), "not a media file");

            PmmDocument original;
            using (var input = File.OpenRead(pmmPath))
                original = PmmReader.Read(input);
            var s = original.Settings;
            var updatedSettings = new PmmSettings
            {
                Offset = s.Offset, HorizontalScroll = s.HorizontalScroll, HorizontalScrollThumb = s.HorizontalScrollThumb,
                EditingMode = s.EditingMode, CameraLookMode = s.CameraLookMode, LoopEnabled = s.LoopEnabled,
                BeginFrameEnabled = s.BeginFrameEnabled, EndFrameEnabled = s.EndFrameEnabled,
                BeginFrame = s.BeginFrame, EndFrame = s.EndFrame,
                AudioEnabled = kind == SceneMediaKind.Audio || s.AudioEnabled,
                AudioPath = kind == SceneMediaKind.Audio ? new PmmString(0, fileName, []) : s.AudioPath,
                VideoOffsetX = s.VideoOffsetX, VideoOffsetY = s.VideoOffsetY, VideoScale = s.VideoScale,
                VideoPath = kind == SceneMediaKind.Video ? new PmmString(0, fileName, []) : s.VideoPath,
                VideoEnabledRaw = kind == SceneMediaKind.Video ? 1 : s.VideoEnabledRaw,
                ImageOffsetX = s.ImageOffsetX, ImageOffsetY = s.ImageOffsetY, ImageScale = s.ImageScale,
                ImagePath = kind == SceneMediaKind.BackgroundImage ? new PmmString(0, fileName, []) : s.ImagePath,
                ImageEnabled = kind == SceneMediaKind.BackgroundImage || s.ImageEnabled,
                InformationShown = s.InformationShown, GridAndAxisShown = s.GridAndAxisShown,
                GroundShadowShown = s.GroundShadowShown, PreferredFps = s.PreferredFps,
                ScreenCaptureMode = s.ScreenCaptureMode, AccessoryIndexAfterModels = s.AccessoryIndexAfterModels,
                GroundShadowBrightness = s.GroundShadowBrightness,
                TranslucentGroundShadowEnabled = s.TranslucentGroundShadowEnabled,
                PhysicsSimulationMode = s.PhysicsSimulationMode,
                EdgeColorRgb = s.EdgeColorRgb, BlackBackgroundEnabled = s.BlackBackgroundEnabled,
                CameraLookAtModelIndex = s.CameraLookAtModelIndex, CameraLookAtBoneIndex = s.CameraLookAtBoneIndex,
                UnknownMatrix = s.UnknownMatrix, FollowingLookAtRaw = s.FollowingLookAtRaw,
                UnknownBooleanRaw = s.UnknownBooleanRaw, PhysicsGroundEnabled = s.PhysicsGroundEnabled,
                CurrentFrameText = s.CurrentFrameText, SelectionTrailerFlag = s.SelectionTrailerFlag,
                ModelSelections = s.ModelSelections
            };
            var modified = new PmmDocument
            {
                Version = original.Version, AnsiCodePage = original.AnsiCodePage, HeaderBytes = original.HeaderBytes,
                OutputWidth = original.OutputWidth, OutputHeight = original.OutputHeight, TimelineWidth = original.TimelineWidth,
                CameraFov = original.CameraFov, PanelStates = original.PanelStates, SelectedModelIndex = original.SelectedModelIndex,
                Models = original.Models, Camera = original.Camera, Light = original.Light,
                SelectedAccessoryIndex = original.SelectedAccessoryIndex, AccessoryHorizontalScroll = original.AccessoryHorizontalScroll,
                AccessoryNames = original.AccessoryNames, Accessories = original.Accessories, CurrentFrame = original.CurrentFrame,
                Settings = updatedSettings, Gravity = original.Gravity, SelfShadow = original.SelfShadow, UnknownTail = original.UnknownTail
            };
            File.WriteAllBytes(pmmPath, PmmWriter.ToBytes(modified));

            var plan = EditorProjectInterchange.PreparePmm(pmmPath, token: Token)
                .ConfirmRoles(new Dictionary<int, ModelPurpose> { [0] = new(ModelRole.Prop) });
            var error = Assert.Throws<InvalidDataException>(() => EditorProjectInterchange.CreatePmmCandidate(
                plan,
                (prepared, token) => EditorProjectWorkspace.CreateModelAsset(prepared.Model, prepared.Path, token),
                workspace.PhysicsProviderFactory(),
                token: Token));
            Assert.Equal(EditorLocalization.Format("Mda.Text.Pmm.UnsupportedMediaType", fileName), error.Message);
            return true;
        }, Token);

    private static string[] ReadPackageFiles(string packagePath)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        using var stream = zip.GetEntry("manifest.json")!.Open();
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty("files").EnumerateArray()
            .Select(entry => entry.GetProperty("path").GetString()!)
            .ToArray();
    }

    private static string[] ReadPackageExtensions(string packagePath)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        using var stream = zip.GetEntry("manifest.json")!.Open();
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty("optionalExtensions").EnumerateObject()
            .Select(prop => prop.Name)
            .ToArray();
    }

    [Theory]
    [InlineData(SceneMediaKind.Audio, "bgm.wav", true)]
    [InlineData(SceneMediaKind.Audio, "BGM.WAV", true)]
    [InlineData(SceneMediaKind.Audio, "secret.txt", false)]
    [InlineData(SceneMediaKind.Audio, "id_rsa", false)]
    [InlineData(SceneMediaKind.Audio, "clip.mp4", false)]
    [InlineData(SceneMediaKind.Video, "bg.mp4", true)]
    [InlineData(SceneMediaKind.Video, "bg.avi", true)]
    [InlineData(SceneMediaKind.Video, "secrets.json", false)]
    [InlineData(SceneMediaKind.BackgroundImage, "bg.png", true)]
    [InlineData(SceneMediaKind.BackgroundImage, "bg.bmp", true)]
    [InlineData(SceneMediaKind.BackgroundImage, "bg.wav", false)]
    [InlineData(SceneMediaKind.BackgroundImage, "private.key", false)]
    public void PmmMediaAllowlistAcceptsOnlyMatchingMediaExtensions(SceneMediaKind kind, string fileName, bool expected)
    {
        Assert.Equal(expected, EditorProjectInterchange.IsAllowedMedia(kind, fileName));
    }

    [Fact]
    public async Task ConversionMenuTargetsTheOtherFormatAndRequiresAnOpenDocument()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var modern = new EditorShellViewModel();
            using var classic = new EditorShellViewModel(new PmmCameraPose(new(0, 10, 0), default, -45, 30, true), files.ProductionEngine());
            var window = new EditorWindow(false);
            try
            {
                var item = window.FindControl<MenuItem>("ConvertProjectMenuItem")!;
                window.DataContext = modern;
                Assert.Contains(".pmc", Assert.IsType<string>(item.Header));
                Assert.Same(modern.ConvertProjectCommand, item.Command);
                Assert.False(item.Command!.CanExecute(null));
                files.AddModel(modern.Workspace);
                Assert.True(item.Command.CanExecute(null));
                window.DataContext = classic;
                Assert.Contains(".pma", Assert.IsType<string>(item.Header));
                Assert.Same(classic.ConvertProjectCommand, item.Command);
                Assert.False(item.Command!.CanExecute(null));
            }
            finally
            {
                window.DataContext = null;
                window.FindControl<EditorViewportHost>("SceneViewport")!.Dispose();
                window.Close();
            }
            return true;
        }, Token);

    [Fact]
    public async Task ConvertedCopiesBindInProductionClassicAndRestoreModernAuthoringAfterOrdinarySave()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
            byte[] bitmap = EditorClassicToonPackageTests.Bitmap();
            File.WriteAllBytes(files.Path("authored.bmp"), bitmap);
            var id = files.AddModel(modern, EditorClassicToonPackageTests.Model());
            var mapping = new D3D12MaterialBindingProfile("conversion.mapping", "Authored",
                D3D12MaterialBindingLayout.Capture(modern.Session!.Objects.Single().Source).Fingerprint, []);
            modern.MaterialBindings.Add(id, mapping);
            string original = files.Path("original.pma"), copy = files.Path("copy.pmc"), restored = files.Path("back.pma");
            modern.Save(original, Token);
            var originalBytes = File.ReadAllBytes(original);
            var light = EditorRecoveryNativeLightingTests.Light("unsaved light");
            modern.EditLighting(new(new([light]), light.Id));
            Guid document = modern.DocumentId;
            await Assert.ThrowsAsync<InvalidOperationException>(() => modern.ExportConvertedCopyAsync(copy, Token));
            Assert.False(File.Exists(copy));
            int requests = 0;
            var report = await modern.ExportConvertedCopyAsync(copy, Token, cancellation =>
            {
                requests++;
                return Enumerable.Range(0, 11).Select(slot =>
                {
                    byte[] encoded = bitmap.ToArray();
                    encoded[54] = (byte)(slot + 10);
                    string name = $"toon{slot:00}.bmp";
                    return new EditorClassicToonResources.Resource(slot, name, name, encoded,
                        EditorTextureLoader.Decode(encoded, name, cancellation));
                }).ToArray();
            });
            Assert.Equal(1, requests);
            File.Delete(files.Path("authored.bmp"));
            Assert.Equal(1, report.OmittedLights);
            Assert.Equal(original, modern.ProjectPath);
            Assert.True(modern.IsDirty); Assert.Equal(document, modern.DocumentId);
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            Assert.True(modern.Undo()); Assert.Empty(modern.Session.Lighting.Lights);
            var copyBytes = File.ReadAllBytes(copy);
            await Assert.ThrowsAsync<IOException>(() => modern.ExportConvertedCopyAsync(copy, Token));
            Assert.Equal(copyBytes, File.ReadAllBytes(copy));

            using var classic = new EditorProjectWorkspace(files.ProductionEngine()) { PackageCacheDirectory = files.Path("classic-cache") };
            classic.Open(copy, Token);
            Assert.Empty(classic.Session!.Lighting.Lights);
            Assert.Empty(classic.MaterialBindings);
            Assert.Same(classic.RenderEngine, classic.CaptureRenderBinding().Engine);
            var state = Assert.IsType<EditorClassicDocumentState>(classic.ProjectMetadata);
            Assert.True(state.HasFrozenEffects);
            var nativeEffects = D3D9ClassicCompatRuntimeFactory.UnwrapEffectsPreparation(state.Effects!);
            Assert.NotNull(nativeEffects.FrozenEffects);
            Assert.Null(Assert.Single(nativeEffects.FrozenEffects.RootSeeds).OriginAbsoluteFxPath);
            var surface = classic.Session.Objects.Single().Source.Surface.Snapshot;
            Assert.Equal(new byte[] { 10, 15, 51 }, surface.Materials
                .Select(material => surface.Textures[material.ToonTexture].Rgba[2]).ToArray());
            var motion = new VmdMotion { ModelName = classic.Motions.Single().Model.Name,
                BoneKeyframes = [new VmdBoneKeyframe { BoneName = "root", Frame = 12 }] };
            classic.CommitMotion(id, motion);
            string working = files.Path("edited.pmc");
            classic.Save(working, Token);
            classic.Open(working, Token);
            var back = await classic.ExportConvertedCopyAsync(restored, Token);
            Assert.True(back.RestoredArchive);
            Assert.Equal(working, classic.ProjectPath); Assert.False(classic.IsDirty);
            using var result = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("roundtrip-cache") };
            result.Open(restored, Token);
            Assert.Equal(id, Assert.Single(result.Session!.Objects).Id);
            Assert.Equal(light, Assert.Single(result.Session.Lighting.Lights));
            Assert.Equal(D3D12MaterialBindingProfileJson.Encode(mapping), D3D12MaterialBindingProfileJson.Encode(result.MaterialBindings[id]));
            Assert.Equal(12u, Assert.Single(result.Motions.Single().Motion.BoneKeyframes).Frame);
            return true;
        }, Token);

    [Theory]
    [InlineData("toon01.bmp")]
    [InlineData("TOON01.BMP")]
    [InlineData(null)]
    public async Task ClassicConversionUsesCanonicalPmdToonFromThePackageBeforeOriginalMmd(string? packagedName)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            string source = files.Path("source.pma"), copy = files.Path("copy.pmc");
            byte[] bitmap = EditorClassicToonPackageTests.Bitmap();
            bool modelCanReadToon = WriteCanonicalPmdPackage(files, source, packagedName, bitmap);
            if (!modelCanReadToon)
            {
                var error = Assert.Throws<NotSupportedException>(() => PmaProjectStore.ConvertPackage(source, copy, files.DirectoryPath, Token));
                Assert.Contains("requires original MMD", error.Message);
                Assert.False(File.Exists(copy));
                return true;
            }

            PmaProjectStore.ConvertPackage(source, copy, files.DirectoryPath, Token);
            using var classic = new EditorProjectWorkspace(files.ProductionEngine()) { PackageCacheDirectory = files.Path("classic-cache") };
            classic.Open(copy, Token);
            var model = Assert.Single(classic.Motions).Model;
            var material = Assert.Single(model.Materials);
            Assert.Equal(PmxToonMode.Separate, material.ToonMode);
            Assert.Equal("toon01.bmp", model.Textures[material.ToonTextureIndex]);
            var surface = Assert.Single(classic.Session!.Objects).Source.Surface.Snapshot;
            var bound = surface.Textures[Assert.Single(surface.Materials).ToonTexture];
            Assert.Equal(SceneTextureKind.Image, bound.Kind);
            Assert.Equal(EditorTextureLoader.Decode(bitmap, "toon01.bmp", Token).Rgba.ToArray(), bound.Rgba.ToArray());
            return true;
        }, Token);

    private static byte[] CanonicalPmd(string texture = "")
    {
        var pmd = new PmdModel("model", [new(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, 0, 0, 1),
            new(Vector3.UnitX, Vector3.UnitZ, Vector2.Zero, 0, 0, 1), new(Vector3.UnitY, Vector3.UnitZ, Vector2.Zero, 0, 0, 1)],
            [0, 1, 2], [new ModelMaterial(Vector4.One, Vector3.Zero, new(.3f), 4, texture, 0, 3) { ToonIndex = 0 }],
            [new("root", -1, Vector3.Zero)], 0);
        return PmdWriter.ToBytes(pmd);
    }

    // Author a valid package with the original PMD basename. A regular PMA save rewrites
    // portable texture names and stores the animated actor as PMX, so it cannot exercise this case.
    private static bool WriteCanonicalPmdPackage(Fixture files, string destination, string? packagedName, byte[] toon)
    {
        string directory = files.Path("loose"), actor = Path.Combine(directory, "actor");
        Directory.CreateDirectory(actor);
        const string modelPath = "actor/model.pmd", projectPath = "project.mmdscene";
        string modelFile = Path.Combine(directory, modelPath);
        File.WriteAllBytes(modelFile, CanonicalPmd());
        if (packagedName is not null) File.WriteAllBytes(Path.Combine(actor, packagedName), toon);
        // The conversion stage is on this same volume. Probe its actual behavior, including
        // case-sensitive directories on Windows or case-insensitive volumes on other platforms.
        bool modelCanReadToon = File.Exists(Path.Combine(actor, "toon01.bmp"));
        using var modern = new EditorProjectWorkspace();
        Guid id = modern.AddModel(modelFile, EditorProjectWorkspace.LoadModelAsset(modelFile, Token), ModelRole.Prop);
        modern.Session!.Save(Path.Combine(directory, projectPath), new() { CopyModelAssets = false }, Token);
        var resources = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Select(file =>
        {
            byte[] bytes = File.ReadAllBytes(file);
            return new { path = Path.GetRelativePath(directory, file).Replace('\\', '/'), bytes, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        }).ToArray();
        using var project = JsonDocument.Parse(resources.Single(item => item.path == projectPath).bytes);
        int projectSchema = project.RootElement.GetProperty("version").GetInt32();
        using var zip = ZipFile.Open(destination, ZipArchiveMode.Create);
        using (var stream = zip.CreateEntry("manifest.json").Open())
            JsonSerializer.Serialize(stream, new
            {
                format = PmaProjectStore.Format, version = 1, minimumReaderVersion = 1, producer = "fixture",
                projectId = Guid.NewGuid(), projectPath, projectSchema,
                files = resources.Select(item => new { item.path, length = item.bytes.Length, item.sha256 }),
                models = new[] { new { objectId = id, originalSourcePath = modelPath, originalModelPath = modelPath, editedModelPath = modelPath } },
                requiredExtensions = Array.Empty<string>(), optionalExtensions = new { }
            });
        foreach (var item in resources.DistinctBy(item => item.sha256))
        {
            using var blob = zip.CreateEntry("blobs/" + item.sha256).Open();
            blob.Write(item.bytes);
        }
        Directory.Delete(directory, recursive: true);
        return modelCanReadToon;
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public async Task ConvertedModernProjectExportsVisibleGeometryThroughNativeClassic()
        => await dispatcher.Dispatch(async () =>
        {
            string? runtimeDirectory = Environment.GetEnvironmentVariable("MMD_CLASSIC_RUNTIME_DIRECTORY");
            Assert.SkipWhen(string.IsNullOrWhiteSpace(runtimeDirectory), "Set MMD_CLASSIC_RUNTIME_DIRECTORY to a portable Classic runtime.");
            using var files = new Fixture();
            using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
            files.AddModel(modern, EditorExportPaletteGpuIntegrationTests.Model());
            string copy = files.Path("converted.pmc");
            var bitmap = EditorClassicToonPackageTests.Bitmap();
            await modern.ExportConvertedCopyAsync(copy, Token, cancellation =>
                [new(0, "fixture", "default.bmp", bitmap, EditorTextureLoader.Decode(bitmap, "default.bmp", cancellation))]);
            File.Delete(files.Path("model.pmx"));

            var runtime = new EditorCompatibilityRuntimeSource(Path.Combine(runtimeDirectory, "Mda.D3D9.Compatibility.dll"),
                Path.Combine(runtimeDirectory, "d3dx9_43.dll"), Path.Combine(runtimeDirectory, "d3dcompiler_43.dll"));
            string cache = files.Path("classic-cache");
            Directory.CreateDirectory(cache);
            var engine = new EditorClassicRenderEngine(runtime, cache);
            using var classic = new EditorProjectWorkspace(engine) { PackageCacheDirectory = cache };
            classic.Open(copy, Token);
            const int size = 96;
            var quality = EditorRenderEngineOptions.DefaultExportQuality(engine);
            var plan = new OfflineFramePlan(size, size, new(30), 0, 0);
            var preset = new ViewOutputPresetDefinition("test.classic.converted", "Converted PMC",
                new(size, size, quality), new(size, size, new(30), quality));
            string output = files.Path("frame.png");
            var draft = new OutputSettingsDraft(preset, new(plan, quality), OutputMediaKind.PngImage, output, false, Vector4.One, null);
            using var diagnostics = ExportDiagnosticSession.Start(classic, draft, files.Path("export-log"));
            var result = await EditorExportService.ExportWithResourcesAsync(classic, draft, null, null, null, null, Token, diagnostics);

            Assert.Equal(1, result.CompletedFrames);
            var image = EditorTextureLoader.Decode(File.ReadAllBytes(output), "frame.png", Token);
            Assert.Equal(size, image.Width); Assert.Equal(size, image.Height);
            byte[] pixels = image.Rgba.ToArray();
            Assert.Contains(Enumerable.Range(0, size * size), i => pixels[i * 4] == 255 && pixels[i * 4 + 2] == 255);
            Assert.Contains(Enumerable.Range(0, size * size), i => pixels[i * 4 + 2] > pixels[i * 4]);
            return true;
        }, Token);

    [Fact]
    public async Task ClassicCaptureProjectsModernLightsWithoutChangingLiveContentAndLoadsOnAWorker()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var classic = files.Workspace();
            string source = files.Path("model.pmx");
            var model = EditorRecoveryPmaIntegrationTests.Model();
            File.WriteAllBytes(source, PmxWriter.ToBytes(model));
            classic.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), ModelRole.Prop);
            var light = EditorRecoveryNativeLightingTests.Light("modern light");
            classic.EditLighting(new(new SceneLightingSnapshot([light])));
            var live = classic.Session;
            string destination = files.Path("classic.pmc");
            using var snapshot = classic.CaptureRecoverySnapshot(Token);
            Assert.Equal(PmcProjectStore.Format, snapshot.Format);
            Assert.Equal(".pmc", snapshot.FileExtension);
            Assert.Equal(light, Assert.Single(classic.Session!.Lighting.Lights));
            Assert.Same(live, classic.Session);
            classic.New();
            await Task.Run(() => snapshot.Save(destination, Token), Token);
            Assert.Null(classic.Session);
            await Task.Run(() => classic.Open(destination, Token), Token);
            Assert.Empty(classic.Session!.Lighting.Lights);
            Assert.Equal(destination, classic.ProjectPath);
            Assert.False(classic.IsDirty);
            Assert.NotSame(live, classic.Session);
            return true;
        }, Token);

    [Fact]
    public async Task ModernMaterialMappingRoundTripKeepsItsObjectIdentityAndFingerprint()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
            Guid id = files.AddModel(workspace);
            var profile = new D3D12MaterialBindingProfile("route.mapping", "Route mapping",
                D3D12MaterialBindingLayout.Capture(workspace.Session!.Objects.Single().Source).Fingerprint, []);
            workspace.MaterialBindings.Add(id, profile);
            string path = files.Path("mapping.pma");
            workspace.Save(path, Token);
            await Task.Run(() => workspace.Open(path, Token), Token);
            var restored = Assert.Single(workspace.MaterialBindings);
            Assert.Equal(id, restored.Key);
            Assert.Equal(D3D12MaterialBindingProfileJson.Encode(profile), D3D12MaterialBindingProfileJson.Encode(restored.Value));
            Assert.Equal(path, workspace.ProjectPath); Assert.False(workspace.IsDirty);
            return true;
        }, Token);

    [Theory]
    [InlineData(D3D9EmmPma.ExtensionName)]
    [InlineData(D3D9EffectResourceTree.ExtensionName)]
    public async Task MalformedTraditionalSchemaIsRejectedBeforeReplacingActiveContent(string extension)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var workspace = files.Workspace();
            files.AddModel(workspace);
            string original = files.Path("active.pmc");
            workspace.Save(original, Token); workspace.MarkChanged();
            string malformed = files.Path("malformed.pmc");
            D3D9ClassicProjectStore.Save(malformed, workspace.Session!, new()
            {
                CacheDirectory = files.Path("stage"),
                OptionalExtensions = new Dictionary<string, JsonElement>
                { [extension] = JsonSerializer.SerializeToElement(new { schemaVersion = 999 }) }
            }, Token);
            var active = workspace.Session; var document = workspace.DocumentId;
            bool undo = workspace.CanUndo, redo = workspace.CanRedo;
            Assert.Throws<InvalidDataException>(() => workspace.Open(malformed, Token));
            Assert.Same(active, workspace.Session); Assert.Equal(document, workspace.DocumentId);
            Assert.Equal(original, workspace.ProjectPath); Assert.True(workspace.IsDirty);
            Assert.Equal(undo, workspace.CanUndo); Assert.Equal(redo, workspace.CanRedo);
            Assert.Single(workspace.Session!.Objects);
            return true;
        }, Token);

    [Fact]
    public async Task ClassicUnknownOpaqueDataSurvivesDetachedSaveAfterClosingLoadedDocument()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var workspace = files.Workspace();
            files.AddModel(workspace);
            const string extension = "plugin.example.neutral.data";
            const string resource = "render-resources/plugins/example.neutral/data.bin";
            const string blockedExtension = "org.example.future";
            const string blockedResource = "render-resources/unknown/data.bin";
            string source = files.Path("opaque.pmc"), copy = files.Path("copy.pmc");
            D3D9ClassicProjectStore.Save(source, workspace.Session!, new()
            {
                CacheDirectory = files.Path("stage"),
                OptionalExtensions = new Dictionary<string, JsonElement>
                {
                    [extension] = JsonSerializer.SerializeToElement(new { retained = true }),
                    [blockedExtension] = JsonSerializer.SerializeToElement(new { retained = false })
                },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
                {
                    [resource] = new byte[] { 0, 127, 255 },
                    [blockedResource] = new byte[] { 1, 2, 3 }
                }
            }, Token);
            await Task.Run(() => workspace.Open(source, Token), Token);
            using var snapshot = workspace.CaptureRecoverySnapshot(Token);
            workspace.New();
            await Task.Run(() => snapshot.Save(copy, Token), Token);
            using var loaded = PmcProjectStore.Load(copy, files.Path("readback"), EditorProjectWorkspace.LoadModelAsset,
                EditorProjectWorkspace.CreatePhysicsProvider(), cancellationToken: Token);
            Assert.True(loaded.OptionalExtensions[extension].GetProperty("retained").GetBoolean());
            Assert.Equal(new byte[] { 0, 127, 255 }, loaded.ReadResource(resource));
            Assert.DoesNotContain(blockedExtension, loaded.OptionalExtensions.Keys);
            Assert.DoesNotContain(blockedResource, loaded.ResourcePaths);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredTraditionalDataLoadsOnWorkerButOrdinarySurfaceBindingRejectsIt(bool tree)
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var workspace = files.Workspace();
            Guid id = files.AddModel(workspace);
            var options = new PmaSaveOptions { CacheDirectory = files.Path("stage") };
            if (tree)
            {
                string root = files.Path("effects"); Directory.CreateDirectory(root);
                File.WriteAllText(System.IO.Path.Combine(root, "fixture.fx"), "// own fixture bytes");
                options = D3D9EffectResourceTree.CreateSaveOptions(workspace.Session!,
                    D3D9EffectResourceTree.Capture(root, ["fixture.fx"], cancellationToken: Token), options);
            }
            else
            {
                var document = EmmReader.Read(Encoding.ASCII.GetBytes(
                    "[Info]\r\nVersion=3\r\n[Object]\r\nPmd0=model.pmx\r\n[Effect]\r\nDefault=main_default\r\nPmd0=fixture.fx\r\n"),
                    new() { AnsiCodePage = 936 });
                var plan = EmmImportPlan.Create(document, files.Path("fixture.emm"),
                    [new(id, true, files.Path("model.pmx"), 0)], files.DirectoryPath);
                var state = D3D9EmmPma.Capture(plan, [new(files.Path("fixture.fx"), Encoding.ASCII.GetBytes("// own fixture bytes"))]);
                options = D3D9EmmPma.CreateSaveOptions(workspace.Session!, state, options);
            }
            string path = files.Path("effects.pmc");
            D3D9ClassicProjectStore.Save(path, workspace.Session!, options, Token);
            await Task.Run(() => workspace.Open(path, Token), Token);
            var error = Assert.Throws<NotSupportedException>(() => workspace.CaptureRenderBinding());
            Assert.Contains("MME/EMM", error.Message, StringComparison.Ordinal);
            Assert.Equal(path, workspace.ProjectPath); Assert.False(workspace.IsDirty);
            return true;
        }, Token);

    [Fact]
    public async Task ClassicRecoveryProjectionPreservesOriginalLightCameraAndNumericDrafts()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var workspace = files.Workspace();
            Guid actor = files.AddModel(workspace);
            var motion = Assert.Single(workspace.Motions);
            var animation = new EditorAnimationViewModel(); animation.SetActor(actor, motion.Model, motion.Motion);
            var scene = new EditorSceneInspectorViewModel { LightDirectionX = 12.5m, CameraCenterX = 3.25m };
            var light = EditorRecoveryNativeLightingTests.Light("modern draft");
            workspace.EditLighting(new(new SceneLightingSnapshot([light])));
            var lights = new EditorLightInspector(); lights.SetLighting(workspace.Session!.Lighting, light.Id, workspace.DocumentId);
            var original = EditorRecoverySessionState.Capture(animation, scene, workspace.Motions) with
            {
                NumericInputText = ImmutableSortedDictionary<string, string>.Empty.Add("LightIntensity", "unfinished light"),
                NativeLighting = lights.CaptureRecoveryState(workspace.Session.Lighting, EditorInspectorPage.Lighting, workspace.DocumentId)
            };
            var projected = workspace.ProjectRecoveryState(original);
            Assert.Null(projected.NativeLighting); Assert.NotNull(original.NativeLighting);
            Assert.Same(original.Scene, projected.Scene); Assert.Same(original.Animation, projected.Animation);
            Assert.Same(original.NumericInputText, projected.NumericInputText);
            Assert.Equal(12.5m, projected.Scene.DirectionX); Assert.Equal(3.25m, projected.Scene.CenterX);
            Assert.Equal(light, Assert.Single(workspace.Session.Lighting.Lights));
            return true;
        }, Token);

    [Fact]
    public async Task CanceledOpenPreservesCurrentDocumentAndHistory()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var workspace = files.Workspace(); files.AddModel(workspace);
            string path = files.Path("valid.pmc"); workspace.Save(path, Token); workspace.MarkChanged();
            var active = workspace.Session; var document = workspace.DocumentId;
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => workspace.Open(path, canceled.Token));
            Assert.Same(active, workspace.Session); Assert.Equal(document, workspace.DocumentId);
            Assert.Equal(path, workspace.ProjectPath); Assert.True(workspace.IsDirty); Assert.True(workspace.CanUndo);
            return true;
        }, Token);

    [Fact]
    public async Task MotionDigestFailurePreservesDocumentUntilNextOpenPublishesTargetFrame()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();

            (Guid Actor, string Digest) SaveProject(string path, int frame, float offset)
            {
                using var source = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("writer-cache") };
                var id = files.AddModel(source, role: ModelRole.Character);
                var motion = SceneMotionAsset.FromMotion(new VmdMotion
                {
                    ModelName = "dancer",
                    BoneKeyframes = new uint[] { 0, 1, 15, 16 }.Select(f => new VmdBoneKeyframe
                    {
                        BoneName = "root", Frame = f, Translation = new(offset + f, 0, 0)
                    }).ToArray()
                });
                source.BindMotion(id, motion);
                source.Session!.Seek(frame, Token);
                source.Save(path, Token);
                return (id, motion.Sha256);
            }

            static void CheckFrame(SceneProjectRenderSnapshot frame, Guid actor, int number, float x)
            {
                Assert.Equal(number, frame.SourceFrame);
                var input = Assert.Single(frame.SceneInputs).Value;
                Assert.Equal(actor, input.ObjectId);
                Assert.Equal(Matrix4x4.CreateTranslation(x, 0, 0), input.BoneWorldMatrices[0]);
                var points = frame.Scene.Surface.Snapshot.Vertices;
                Assert.Equal(3, points.Length);
                Assert.Equal(new Vector3(x, 0, 0), points[0].Position);
                Assert.Equal(new Vector3(x + 1, 0, 0), points[1].Position);
                Assert.Equal(new Vector3(x, 1, 0), points[2].Position);
            }

            string a = files.Path("a.pma"), b = files.Path("b.pma"), bad = files.Path("bad.pma");
            var original = SaveProject(a, 0, -4);
            var target = SaveProject(b, 15, 8);
            Assert.NotEqual(original.Actor, target.Actor);
            File.Copy(b, bad);
            using (var zip = ZipFile.Open(bad, ZipArchiveMode.Update))
            {
                // Change one ASCII byte of the VMD model name without breaking the format or length.
                using var blob = zip.GetEntry("blobs/" + target.Digest)!.Open();
                using var bytes = new MemoryStream();
                blob.CopyTo(bytes);
                int name = bytes.ToArray().AsSpan().IndexOf("dancer"u8);
                Assert.True(name >= 0);
                blob.Position = name;
                blob.WriteByte((byte)'D');
            }

            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("reader-cache") };
            workspace.Open(a, Token);
            workspace.Edit(e => e.Settings = e.Settings with { Width = 1600 });
            workspace.Edit(e => e.Settings = e.Settings with { Width = 1280 });
            Assert.True(workspace.Undo());
            var old = workspace.Session!;
            var document = workspace.DocumentId;
            var before = old.CaptureRenderSnapshot([new(original.Actor, [0])]);
            CheckFrame(before, original.Actor, 0, -4);

            Assert.Contains("SHA256", Assert.Throws<InvalidDataException>(() => workspace.Open(bad, Token)).Message);
            Assert.Same(old, workspace.Session);
            Assert.Equal(document, workspace.DocumentId);
            Assert.Equal(a, workspace.ProjectPath);
            Assert.Same(before.Scene, old.Frame);
            Assert.True(workspace.IsDirty);
            Assert.Equal(1600, old.Settings.Width);
            Assert.True(workspace.CanUndo);
            Assert.True(workspace.CanRedo);
            Assert.True(workspace.Redo());
            Assert.Equal(1280, old.Settings.Width);
            Assert.True(workspace.Undo());
            Assert.Equal(1600, old.Settings.Width);
            Assert.Same(old, workspace.Session);
            Assert.Equal(document, workspace.DocumentId);
            old.Advance(1d / 30, Token);
            var last = old.CaptureRenderSnapshot([new(original.Actor, [0])]);
            CheckFrame(last, original.Actor, 1, -3);

            // Inspect the first notification synchronously, before any corrective seek or advance.
            SceneProjectSession? announced = null;
            Guid opened = Guid.Empty;
            void OnChanged(object? sender, EventArgs args)
            {
                workspace.Changed -= OnChanged;
                announced = workspace.Session!;
                opened = workspace.DocumentId;
                Assert.Equal(b, workspace.ProjectPath);
                Assert.NotEqual(document, opened);
                Assert.True(old.IsDisposed);
                CheckFrame(announced.CaptureRenderSnapshot([new(target.Actor, [0])]), target.Actor, 15, 23);
            }
            workspace.Changed += OnChanged;
            workspace.Open(b, Token);
            Assert.NotNull(announced);
            Assert.Same(announced, workspace.Session);
            Assert.Equal(opened, workspace.DocumentId);
            Assert.False(workspace.CanUndo);
            Assert.False(workspace.CanRedo);
            announced.Advance(1d / 30, Token);
            CheckFrame(announced.CaptureRenderSnapshot([new(target.Actor, [0])]), target.Actor, 16, 24);
            CheckFrame(last, original.Actor, 1, -3);
            CheckFrame(before, original.Actor, 0, -4);
            return true;
        }, Token);

    [Fact]
    public async Task ForeignPackageOrWrongSuffixLeavesTheCurrentDocumentUntouched()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            string source = files.Path("model.pmx");
            var model = EditorRecoveryPmaIntegrationTests.Model();
            File.WriteAllBytes(source, PmxWriter.ToBytes(model));
            using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("modern-cache") };
            modern.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), ModelRole.Prop);
            modern.Save(files.Path("modern.pma"), Token);
            using var classic = files.Workspace();
            classic.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), ModelRole.Prop);
            var current = classic.Session; var document = classic.DocumentId;
            Assert.Throws<ArgumentException>(() => classic.Save(files.Path("wrong.pma"), Token));
            Assert.Throws<ArgumentException>(() => classic.Open(files.Path("modern.pma"), Token));
            File.Copy(files.Path("modern.pma"), files.Path("renamed.pmc"));
            Assert.Throws<NotSupportedException>(() => classic.Open(files.Path("renamed.pmc"), Token));
            Assert.Same(current, classic.Session); Assert.Equal(document, classic.DocumentId);
            Assert.True(classic.IsDirty); Assert.Null(classic.ProjectPath); Assert.True(classic.CanUndo);
            return true;
        }, Token);

    [Fact]
    public async Task ClassicRecoveryRoundTripKeepsOriginalDraftsAndRejectsAModernWorkspace()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var workspace = files.Workspace();
            Guid actorId = files.AddModel(workspace);
            var nativeLight = EditorRecoveryNativeLightingTests.Light("modern light excluded");
            workspace.EditLighting(new(new SceneLightingSnapshot([nativeLight])));
            var actor = Assert.Single(workspace.Motions);
            var animation = new EditorAnimationViewModel { CurrentFrame = 7 };
            var scene = new EditorSceneInspectorViewModel { CurrentFrame = 7, LightDirectionX = 12.5m, CameraCenterX = 3.25m };
            animation.SetActor(actorId, actor.Model, actor.Motion); animation.SelectBone(0);
            animation.PositionX = 8.5m;
            workspace.Session!.Seek(7, Token);
            var lightInspector = new EditorLightInspector();
            lightInspector.SetLighting(workspace.Session.Lighting, nativeLight.Id, workspace.DocumentId);
            var captured = EditorRecoverySessionState.Capture(animation, scene, workspace.Motions) with
            {
                NativeLighting = lightInspector.CaptureRecoveryState(workspace.Session.Lighting,
                    EditorInspectorPage.Lighting, workspace.DocumentId)
            };
            var projected = workspace.ProjectRecoveryState(captured);
            Assert.NotNull(captured.NativeLighting); Assert.Null(projected.NativeLighting);
            using var json = JsonDocument.Parse(projected.ToJsonBytes());
            using var snapshot = workspace.CaptureRecoverySnapshot(Token);
            var store = new EditorRecoveryStore(files.Path("recovery"));
            using var recoverySession = await store.CreateSessionAsync(null, "Classic recovery", Token);
            var metadata = new EditorRecoveryCheckpointMetadata(null, "Classic recovery", 1,
                json.RootElement, projectFormat: workspace.ProjectFormat);
            workspace.New();
            var checkpoint = await store.WriteCheckpointAsync(recoverySession, metadata,
                (path, token) => Task.Run(() => snapshot.Save(path, token), token), Token);
            recoverySession.Dispose();
            var rediscovered = Assert.Single(Assert.Single(await store.ListRecoverableAsync(Token)).Checkpoints);
            Assert.Equal(checkpoint.CheckpointId, rediscovered.CheckpointId);
            using var restored = files.Workspace();
            var state = await Task.Run(() => restored.OpenRecovery(rediscovered, Token), Token);
            Assert.True(restored.IsDirty); Assert.Null(restored.ProjectPath);
            Assert.Empty(restored.Session!.Lighting.Lights); Assert.Null(state.NativeLighting);
            Assert.Equal(12.5m, state.Scene.DirectionX); Assert.Equal(3.25m, state.Scene.CenterX);
            var restoredAnimation = new EditorAnimationViewModel();
            state.Restore(restoredAnimation, new EditorSceneInspectorViewModel(), restored.Motions);
            Assert.Equal(8.5m, restoredAnimation.PositionX);
            using var modern = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("other-cache") };
            files.AddModel(modern);
            var active = modern.Session; var document = modern.DocumentId;
            Assert.Throws<InvalidDataException>(() => modern.OpenRecovery(rediscovered, Token));
            Assert.Same(active, modern.Session); Assert.Equal(document, modern.DocumentId);
            return true;
        }, Token);

    [Fact]
    public async Task ConvertedCopyCarriesUnregisteredDraftsAndUsesLatestClassicEditOnReturn()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            var camera = new PmmCameraPose(new(0, 10, 0), default, -45, 30, true);
            using var modern = new EditorShellViewModel(camera, EditorModernRenderEngine.Instance);
            using var classic = new EditorShellViewModel(camera, files.ProductionEngine());
            modern.Workspace.PackageCacheDirectory = files.Path("source-cache");
            classic.Workspace.PackageCacheDirectory = files.Path("converted-cache");
            var actor = files.AddModel(modern.Workspace);
            modern.Browser.SelectedBoneIndex = 0;
            modern.CurrentFrame = 8; modern.Animation.PositionX = 3m;
            modern.CurrentFrame = 19; modern.Animation.PositionX = 5m;
            string converted = files.Path("drafts.pmc");
            var bitmap = EditorClassicToonPackageTests.Bitmap();
            await modern.Workspace.ExportConvertedCopyAsync(converted, Token, cancellation =>
                [new(0, "fixture", "default.bmp", bitmap, EditorTextureLoader.Decode(bitmap, "default.bmp", cancellation))]);
            Assert.True(modern.Workspace.IsDirty);
            Assert.Null(modern.Workspace.ProjectPath);
            classic.Workspace.Open(converted, Token);
            classic.CurrentFrame = 8; classic.Browser.SelectedBoneIndex = 0;
            Assert.Equal(actor, classic.Animation.ObjectId);
            Assert.Equal(new[] { 8, 19 }, classic.Animation.DraftFrames);
            Assert.Equal(3m, classic.Animation.PositionX);
            Assert.Empty(Assert.Single(classic.Workspace.Motions).Motion.BoneKeyframes);
            await classic.Animation.RegisterKeyframeAsync();
            classic.CurrentFrame = 19;
            Assert.Equal(5m, classic.Animation.PositionX);
            classic.Animation.PositionX = 7m;
            string restored = files.Path("edited-back.pma");
            await classic.Workspace.ExportConvertedCopyAsync(restored, Token);
            Assert.Equal(converted, classic.Workspace.ProjectPath);
            Assert.True(classic.Workspace.IsDirty);
            modern.Workspace.Open(restored, Token);
            modern.CurrentFrame = 19; modern.Browser.SelectedBoneIndex = 0;
            Assert.Equal(actor, modern.Animation.ObjectId);
            Assert.Equal(new[] { 19 }, modern.Animation.DraftFrames);
            Assert.Equal(7m, modern.Animation.PositionX);
            var registered = Assert.Single(Assert.Single(modern.Workspace.Motions).Motion.BoneKeyframes);
            Assert.Equal(8u, registered.Frame);
            Assert.Equal(3f, registered.Translation.X);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingMainLightSurvivesPlaybackAndProjectSave(bool playBeforeSave)
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            shell.Workspace.PackageCacheDirectory = files.Path("cache");
            files.AddModel(shell.Workspace);
            shell.Workspace.CommitSceneMotion(new VmdMotion { CameraKeyframes = [
                new() { Frame = 60, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30, Perspective = true }] });
            string path = files.Path("light.pma");
            shell.Workspace.Save(path, Token);
            var window = new EditorWindow(false) { DataContext = shell };
            try
            {
                shell.CurrentFrame = 12;
                shell.SceneInspector.AimLight("left");
                var light = shell.SceneInspector.LightPose;
                Assert.NotEqual(Vector3.Zero, light.Color);
                if (playBeforeSave)
                {
                    long now = 0;
                    shell.PlaybackClock = () => now;
                    shell.PlayCommand.Execute(null);
                    Assert.True(shell.IsPlaying);
                    now += System.Diagnostics.Stopwatch.Frequency;
                    shell.AdvancePlaybackForFrame();
                    Assert.Equal(42, shell.CurrentFrame);
                    Assert.Equal(light, shell.Workspace.Session!.CaptureRenderSnapshot().Light);
                    shell.StopPlayback();
                }
                await shell.SaveProjectRequested!();
                Assert.False(shell.Workspace.IsDirty);
                Assert.False(shell.SceneInspector.HasLightDraft);
                shell.Workspace.New();
                shell.Workspace.Open(path, Token);
                var project = shell.Workspace.Session!;
                var sceneMotion = project.CaptureAuthoredContent().SceneMotion!.Motion;
                Assert.Equal(60u, Assert.Single(sceneMotion.CameraKeyframes).Frame);
                Assert.Equal(12u, Assert.Single(sceneMotion.LightKeyframes).Frame);
                project.Seek(42);
                Assert.Equal(light, project.CaptureRenderSnapshot().Light);
            }
            finally
            {
                window.DataContext = null;
                window.FindControl<EditorViewportHost>("SceneViewport")!.Dispose();
                window.Close();
            }
            return true;
        }, Token);

    [Fact]
    public async Task EnvironmentFillAimsAtSelectedWorldSurfacePastForegroundObjectsAndRejectsHiddenTargets()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var workspace = new EditorProjectWorkspace();
            var actor = files.AddModel(workspace, role: ModelRole.Character);
            var near = files.AddModel(workspace, role: ModelRole.Environment);
            var far = files.AddModel(workspace, role: ModelRole.Environment);
            var project = workspace.Session!;
            project.Edit(edit =>
            {
                // The fixture's single-sided triangle faces +Z. Turn all three instances toward the camera.
                var faceCamera = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
                edit.Composition.SetTransform(actor, new(.75f, 0, 0), faceCamera, 1);
                edit.Composition.SetTransform(near, new(.75f, 0, 10), faceCamera, 1);
                edit.Composition.SetTransform(far, new(.75f, 0, 30), faceCamera, 2);
            }, Token);
            workspace.CommitMotion(far, new VmdMotion
            {
                IkKeyframes = [new() { Frame = 0, Visible = true }, new() { Frame = 5, Visible = false }]
            });
            var lights = new EditorLightingViewModel(project.Lighting);
            lights.SetCreationCamera(new(new(.25f, .25f, 0), Vector3.Zero, -20, 30, true));
            Assert.False(lights.AddEnvironmentFill(project, actor));
            Assert.False(lights.AddEnvironmentFill(project, Guid.Empty));
            Assert.Empty(lights.Lights);
            CheckSurface(near, 10);
            CheckSurface(far, 30);
            project.Seek(5);
            Assert.False(lights.AddEnvironmentFill(project, far));
            Assert.Equal(2, lights.Lights.Count);
            return true;

            void CheckSurface(Guid id, float z)
            {
                Assert.True(lights.AddEnvironmentFill(project, id));
                var fill = lights.SelectedLight!.Build();
                Assert.Equal(id, Assert.Single(fill.Receivers!.ObjectIds));
                Assert.True(fill.Position.Z < z);
                Assert.InRange(Vector3.Distance(new(.25f, .25f, z), fill.Target), 0, .001f);
            }
        }, Token);

    [Fact]
    public async Task EnvironmentFillPreservesAuthoredSceneTracksDuringPlaybackAndProjectReopen()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            workspace.PackageCacheDirectory = files.Path("cache");
            var actor = files.AddModel(workspace, role: ModelRole.Character);
            var room = files.AddModel(workspace, role: ModelRole.Environment);
            workspace.CommitSceneMotion(new VmdMotion
            {
                LightKeyframes = [new() { Frame = 0, Color = new(.5f, .25f, .125f), Direction = new(1, -1, .5f) }],
                SelfShadowKeyframes = [new() { Frame = 0, Mode = 2, Distance = .002f }, new() { Frame = 60, Mode = 1, Distance = .004f }]
            });
            var project = workspace.Session!;
            var expectedTracks = project.CaptureAuthoredContent().SceneMotion!.Sha256;
            var expectedRoomPurpose = project.GetModelPurpose(room);
            project.Seek(30);
            var expected = project.CaptureRenderSnapshot();
            Assert.NotNull(expected.Light);
            Assert.NotNull(expected.SelfShadow);
            project.Seek(0);
            var window = new EditorWindow(false);
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true; viewport.IsVisible = false;
            window.DataContext = shell;
            try
            {
                window.Show();
                var button = window.FindControl<Button>("AddViewportLightButton")!;
                var menu = Assert.IsType<MenuFlyout>(button.Flyout);
                var add = menu.Items.OfType<MenuItem>().Single(item => item.Name == "AddViewportEnvironmentFill");
                shell.RefreshWorkspace(actor);
                menu.ShowAt(button); Dispatcher.UIThread.RunJobs();
                Assert.False(add.IsEnabled);
                menu.Hide();
                shell.RefreshWorkspace(room);
                menu.ShowAt(button); Dispatcher.UIThread.RunJobs();
                Assert.True(add.IsEnabled);
                add.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Hide();
                var fill = Assert.Single(project.Lighting.Lights);
                Assert.Equal(room, Assert.Single(fill.Receivers!.ObjectIds));
                long now = 0;
                shell.PlaybackClock = () => now;
                shell.PlayCommand.Execute(null);
                Assert.True(shell.IsPlaying);
                now += System.Diagnostics.Stopwatch.Frequency;
                shell.AdvancePlaybackForFrame();
                Assert.Equal(30, shell.CurrentFrame);
                AssertFrame(project);
                shell.StopPlayback();
                string path = files.Path("environment-fill.pma");
                workspace.Save(path, Token);
                workspace.New();
                workspace.Open(path, Token);
                var restored = workspace.Session!;
                restored.Seek(30);
                AssertFrame(restored);
                return true;

                void AssertFrame(SceneProjectSession session)
                {
                    Assert.Equal(expectedTracks, session.CaptureAuthoredContent().SceneMotion!.Sha256);
                    Assert.Equal(expectedRoomPurpose, session.GetModelPurpose(room));
                    var snapshot = session.CaptureRenderSnapshot();
                    Assert.Equal(expected.Light, snapshot.Light);
                    Assert.Equal(expected.SelfShadow, snapshot.SelfShadow);
                    var lighting = snapshot.Scene.Lighting!;
                    Assert.Equal(fill, Assert.Single(lighting.Lights));
                    Assert.Equal(1u, lighting.ReceiverMask(room));
                    Assert.Equal(0u, lighting.ReceiverMask(actor));
                }
            }
            finally { window.DataContext = null; viewport.Dispose(); window.Close(); }
        }, Token);

    [Fact]
    public async Task ClassicEnvironmentFillIsHiddenAndCannotEditEvenAnEnvironmentSelection()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var source = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("source-cache") };
            var room = files.AddModel(source, role: ModelRole.Environment);
            var bitmap = EditorClassicToonPackageTests.Bitmap();
            string path = files.Path("room.pmc");
            await source.ExportConvertedCopyAsync(path, Token, cancellation =>
                [new(0, "fixture", "default.bmp", bitmap, EditorTextureLoader.Decode(bitmap, "default.bmp", cancellation))]);
            using var shell = new EditorShellViewModel(EditorLightPlacement.DefaultCamera, files.ProductionEngine());
            shell.Workspace.PackageCacheDirectory = files.Path("classic-cache");
            shell.Workspace.Open(path, Token);
            var project = shell.Workspace.Session!;
            // Converted PMC documents omit Modern purpose metadata. Exercise the guards with a qualifying live selection.
            string roomKey = project.Objects.Single(item => item.Id == room).Key;
            shell.Workspace.Edit(edit => edit.Lighting.SetModelRole(roomKey, ModelRole.Environment));
            Assert.Equal(ModelRole.Environment, project.GetModelPurpose(room).Role);
            Assert.True(EditorLightingViewModel.IsEnvironmentFillTarget(project, room));
            var before = project.Lighting;
            var window = new EditorWindow(false);
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true; viewport.IsVisible = false;
            window.DataContext = shell;
            try
            {
                shell.RefreshWorkspace(room);
                window.Show(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(room, shell.Browser.SelectedModel!.ObjectId);
                foreach (var (buttonName, itemName) in new[]
                {
                    ("AddViewportLightButton", "AddViewportEnvironmentFill"),
                    ("AddBrowserLightButton", "AddBrowserEnvironmentFill")
                })
                {
                    var button = window.FindControl<Button>(buttonName)!;
                    Assert.False(button.IsEffectivelyVisible);
                    var menu = Assert.IsType<MenuFlyout>(button.Flyout);
                    menu.Items.OfType<MenuItem>().Single(item => item.Name == itemName)
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                Assert.Same(before, project.Lighting);
                return true;
            }
            finally { window.DataContext = null; viewport.Dispose(); window.Close(); }
        }, Token);

    [Fact]
    public async Task SwitchingProjectCanCancelOrSavePendingMainLightWithoutAnotherDraftPrompt()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            shell.Workspace.PackageCacheDirectory = files.Path("cache");
            files.AddModel(shell.Workspace);
            string path = files.Path("scene.pma");
            shell.Workspace.Save(path, Token);
            var window = new EditorWindow(false);
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true; viewport.IsVisible = false;
            window.DataContext = shell;
            try
            {
                window.Show();
                var originalMotion = shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion!;
                Assert.Empty(originalMotion.Motion.LightKeyframes);
                shell.SceneInspector.AimLight("right");
                var expected = shell.SceneInspector.LightPose;
                var cancelSwitch = shell.NewProjectRequested!();
                var prompt = Assert.Single(window.OwnedWindows);
                Assert.Equal(EditorLocalization.Text("保存更改"), prompt.Title);
                prompt.Close(0);
                await cancelSwitch;
                Assert.True(shell.SceneInspector.HasLightDraft);
                Assert.Same(originalMotion, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);

                var saveAndSwitch = shell.NewProjectRequested!();
                Assert.Single(window.OwnedWindows).Close(2);
                await saveAndSwitch;
                Assert.False(shell.HasProject);
                shell.Workspace.Open(path, Token);
                Assert.Equal(expected, shell.Workspace.Session!.CaptureRenderSnapshot().Light);
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close(0);
                window.DataContext = null;
                viewport.Dispose();
                window.Close();
            }
            return true;
        }, Token);

    [Fact]
    public async Task PlaybackKeepsEditedLightWhenExistingKeyOverwriteIsDeclined()
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            files.AddModel(shell.Workspace);
            var original = shell.SceneInspector.LightPose;
            shell.Workspace.CommitSceneMotion(new VmdMotion { LightKeyframes = [
                new() { Frame = 12, Direction = original.Direction, Color = original.Color }] });
            shell.CurrentFrame = 12;
            shell.SceneInspector.AimLight("back");
            var draft = shell.SceneInspector.LightPose;
            shell.SceneInspector.ConfirmSceneOverwriteAsync = _ => Task.FromResult(false);
            shell.PlayCommand.Execute(null);
            Assert.False(shell.IsPlaying);
            Assert.Equal(12, shell.CurrentFrame);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.Equal(draft, shell.SceneInspector.LightPose);
            Assert.Equal(original, shell.Workspace.Session!.CaptureRenderSnapshot().Light);
            shell.SceneInspector.ConfirmSceneOverwriteAsync = _ => Task.FromResult(true);
            shell.PlayCommand.Execute(null);
            Assert.True(shell.IsPlaying);
            Assert.False(shell.SceneInspector.HasLightDraft);
            Assert.Equal(0, shell.CurrentFrame); // Starting from the last frame rewinds after registration.
            Assert.Equal(draft, shell.Workspace.Session.CaptureRenderSnapshot().Light);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeSaveKeepsMultiFramePoseDraftsSeparateFromKeysAndSupportsRegisterUndo(bool classic)
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var compatible = files.Workspace();
            var engine = classic ? compatible.RenderEngine : EditorModernRenderEngine.Instance;
            using var shell = new EditorShellViewModel(new PmmCameraPose(new(0, 10, 0), default, -45, 30, true), engine);
            shell.Workspace.PackageCacheDirectory = files.Path("pose-cache");
            var actor = files.AddModel(shell.Workspace);
            shell.CurrentFrame = 10;
            shell.Animation.SelectBone(0); shell.Animation.PositionX = 3;
            shell.CurrentFrame = 20; shell.Animation.PositionX = 5;
            string path = files.Path(classic ? "poses.pmc" : "poses.pma");
            shell.Workspace.Save(path, Token);
            Assert.False(shell.Workspace.IsDirty);
            shell.Workspace.New();
            Assert.False(shell.Animation.HasAnyDraft);
            shell.Workspace.Open(path, Token);
            shell.CurrentFrame = 10; shell.Animation.SelectBone(0);
            Assert.Equal(actor, shell.Animation.ObjectId);
            Assert.Equal(3m, shell.Animation.PositionX); Assert.Equal(new[] { 10, 20 }, shell.Animation.DraftFrames);
            Assert.Empty(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes);
            await shell.Animation.RegisterKeyframeAsync();
            Assert.Equal(10u, Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes).Frame);
            Assert.Equal(new[] { 20 }, shell.Animation.DraftFrames);
            Assert.True(shell.Workspace.Undo());
            Assert.Empty(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes);
            Assert.Equal(new[] { 10, 20 }, shell.Animation.DraftFrames);
            Assert.True(shell.Workspace.Redo());
            Assert.Equal(new[] { 20 }, shell.Animation.DraftFrames);
            shell.Workspace.Save(path, Token);
            shell.Workspace.Open(path, Token);
            Assert.Equal(new[] { 20 }, shell.Animation.DraftFrames);
            Assert.Single(Assert.Single(shell.Workspace.Motions).Motion.BoneKeyframes);
            return true;
        }, Token);

    [Fact]
    public void SavePreflightReportsMissingVmdHeaderAndCanRetryAfterCorrection()
    {
        using var files = new Fixture();
        using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("header-cache") };
        var id = files.AddModel(workspace);
        // A PMM import can retain a motion whose model name exceeds the VMD header width.
        workspace.Edit(edit => edit.Motions[0] = edit.Motions[0] with
        {
            Motion = new VmdMotion { ModelName = new string('x', 21) }, Asset = null
        });

        Assert.Equal(id, Assert.Single(workspace.GetMotionHeaderRequirements()).ObjectId);
        Assert.Empty(workspace.GetMotionPersistenceErrors());
        string path = files.Path("header.pma");
        var error = Assert.Throws<InvalidOperationException>(() => workspace.Save(path, Token));
        Assert.Contains(workspace.Session!.Objects.Single().Name, error.Message);
        Assert.False(File.Exists(path));
        Assert.True(workspace.IsDirty);

        workspace.SetMotionHeader(id, "short");
        workspace.Save(path, Token);
        workspace.Open(path, Token);
        Assert.Equal("short", Assert.Single(workspace.Motions).Motion.ModelName);
    }

    [Fact]
    public void SaveCapturedKeepsWorkspaceDirtyWhenEditedAfterCapture()
    {
        using var files = new Fixture();
        using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("dirty-race-cache") };
        files.AddModel(workspace);
        string path = files.Path("dirty-race.pma");
        workspace.Save(path, Token);
        Assert.False(workspace.IsDirty);

        workspace.MarkPoseDraftEdited();
        Assert.True(workspace.IsDirty);
        using var staleSnapshot = workspace.CaptureRecoverySnapshot(Token);
        workspace.MarkPoseDraftEdited();
        workspace.SaveCaptured(path, staleSnapshot, Token);
        Assert.True(workspace.IsDirty);

        using var freshSnapshot = workspace.CaptureRecoverySnapshot(Token);
        workspace.SaveCaptured(path, freshSnapshot, Token);
        Assert.False(workspace.IsDirty);

        workspace.SaveCaptured(path, staleSnapshot, Token);
        Assert.True(workspace.IsDirty);
    }

    [Fact]
    public void SavingPreviousDocumentSnapshotPreservesActiveDocumentAndWritesOriginalPackage()
    {
        using var files = new Fixture();
        using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("switch-cache") };
        var originalActor = files.AddModel(workspace);
        using var snapshot = workspace.CaptureRecoverySnapshot(Token);
        workspace.New();
        files.AddModel(workspace);
        string currentPath = files.Path("current.pma");
        workspace.Save(currentPath, Token);
        workspace.MarkPoseDraftEdited();
        int changed = 0;
        workspace.Changed += (_, _) => changed++;

        string previousPath = files.Path("previous.pma");
        workspace.SaveCaptured(previousPath, snapshot, Token);
        Assert.Equal(currentPath, workspace.ProjectPath);
        Assert.True(workspace.IsDirty);
        Assert.Equal(0, changed);
        workspace.Open(previousPath, Token);
        Assert.Equal(originalActor, Assert.Single(workspace.Motions).ObjectId);
    }

    [Fact]
    public async Task HostBusyBlocksAnimationDraftMutationsAndBoneSelectNarrowsAndMorphShortcutRegisters()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            var basis = EditorRecoveryPmaIntegrationTests.Model();
            var rigModel = new PmxModel
            {
                Header = basis.Header, Name = "rig", EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = basis.Vertices, Faces = basis.Faces, Textures = [], Materials = basis.Materials,
                Bones =
                [
                    new() { Name = "b0", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate },
                    new() { Name = "b1", EnglishName = "", Position = new(0, 1, 0), ParentIndex = 0, DeformDepth = 1, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate }
                ],
                Morphs = [new() { Name = "blink", EnglishName = "", Type = PmxMorphType.Position, ControlPanel = 0 }],
                DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
            };
            using var shell = new EditorShellViewModel();
            shell.Workspace.PackageCacheDirectory = files.Path("host-busy-cache");
            var actor = files.AddModel(shell.Workspace, rigModel);

            bool hostBusy = true;
            var guarded = new EditorAnimationViewModel { IsHostBusy = () => hostBusy };
            guarded.SetActor(actor, rigModel, new(), "rig");
            guarded.SelectBone(0);
            Assert.False(guarded.CanTranslate);
            Assert.False(guarded.CanRotate);
            guarded.PositionX = 4m;
            Assert.Equal(0m, guarded.PositionX);
            guarded.SelectMorph(0);
            Assert.False(guarded.CanEditMorph);
            guarded.MorphWeight = 0.5m;
            Assert.Equal(0m, guarded.MorphWeight);

            hostBusy = false;
            guarded.RefreshInputValidation();
            Assert.True(guarded.CanEditMorph);
            guarded.MorphWeight = 0.5m;
            Assert.Equal(0.5m, guarded.MorphWeight);
            guarded.SelectBone(0);
            Assert.True(guarded.CanTranslate);
            Assert.True(guarded.CanRotate);
            guarded.PositionX = 4m;
            Assert.Equal(4m, guarded.PositionX);

            shell.RefreshWorkspace(actor);
            shell.Animation.SelectBones([0, 1]);
            Assert.Equal(new[] { 0, 1 }, shell.Animation.SelectedBoneIndices);
            shell.Animation.SelectBone(1);
            Assert.Equal(new[] { 1 }, shell.Animation.SelectedBoneIndices);

            var window = new EditorWindow(false) { DataContext = shell };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                shell.SceneSelectionIndex = -1;
                shell.CurrentFrame = 12;
                shell.Animation.SelectMorph(0);
                shell.Animation.MorphWeight = 0.6m;
                var timeline = window.FindControl<EditorTimeline>("FrameTimeline")!;
                timeline.Focus();
                Dispatcher.UIThread.RunJobs();
                var shortcut = typeof(EditorWindow).GetMethod("ExecuteEditorKey", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert.True((bool)shortcut.Invoke(window, [Key.K, KeyModifiers.None, true])!);
                Dispatcher.UIThread.RunJobs();
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();

                var motion = Assert.Single(shell.Workspace.Motions).Motion;
                Assert.Empty(motion.BoneKeyframes);
                var firstMorph = Assert.Single(motion.MorphKeyframes);
                Assert.Equal(12u, firstMorph.Frame);
                Assert.Equal(0.6f, firstMorph.Weight, 3);

                shell.CurrentFrame = 15;
                shell.Animation.MorphWeight = 0.8m;
                Dispatcher.UIThread.RunJobs();
                Assert.True((bool)shortcut.Invoke(window, [Key.Enter, KeyModifiers.None, true])!);
                Dispatcher.UIThread.RunJobs();
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();

                motion = Assert.Single(shell.Workspace.Motions).Motion;
                Assert.Empty(motion.BoneKeyframes);
                Assert.Equal(new uint[] { 12u, 15u }, motion.MorphKeyframes.Select(k => k.Frame).Order().ToArray());
                return true;
            }
            finally
            {
                window.DataContext = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mda-project-route-" + Guid.NewGuid().ToString("N"));
        internal Fixture() => Directory.CreateDirectory(directory);
        internal string DirectoryPath => directory;
        internal string Path(string name) => System.IO.Path.Combine(directory, name);
        internal Guid AddModel(EditorProjectWorkspace workspace, PmxModel? model = null, ModelRole role = ModelRole.Prop)
        {
            string source = Path("model.pmx"); model ??= EditorRecoveryPmaIntegrationTests.Model();
            File.WriteAllBytes(source, PmxWriter.ToBytes(model));
            return workspace.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), role);
        }
        internal EditorClassicRenderEngine ProductionEngine()
        {
            string native = Path("Mda.D3D9.Compatibility.dll"), d3dx = Path("d3dx9_43.dll"), compiler = Path("d3dcompiler_43.dll");
            foreach (string file in new[] { native, d3dx, compiler }) File.WriteAllBytes(file, [1]);
            return new(new(native, d3dx, compiler), directory);
        }

        internal EditorProjectWorkspace Workspace()
        {
            string native = Path("Mda.D3D9.Compatibility.dll"), d3dx = Path("d3dx9_43.dll"), compiler = Path("d3dcompiler_43.dll");
            File.WriteAllText(native, "fixture"); File.WriteAllText(d3dx, "fixture"); File.WriteAllText(compiler, "fixture");
            var engine = new EditorCompatibilityRenderEngine(new(native, d3dx, compiler), Yukiori.ViewOutput.ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm);
            return new(engine) { PackageCacheDirectory = Path("classic-cache") };
        }
        public void Dispose() => Directory.Delete(directory, recursive: true);
    }

    public async ValueTask DisposeAsync() => await Task.Run(dispatcher.Dispose).ConfigureAwait(false);
}
