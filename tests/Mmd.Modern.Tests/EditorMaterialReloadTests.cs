using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mmd.Modern.App;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Mmd.Modern.Physics;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.Rendering.D3D9.Compatibility;
using Mmd.Modern.ViewOutput.D3D12;
using Mmd.Modern.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mmd.Modern.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorMaterialReloadTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ModernReloadRefreshesDiskTexturesAndPmxMaterialsWithUndoRedo()
    {
        string directory = CreateTempDirectory("modern-reload");
        try
        {
            string texPath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(texPath, Bmp24(10, 20, 30));

            string pmxPath = Path.Combine(directory, "actor.pmx");
            var model = ModelWithDiffuseAndToon(diffuseColor: new Vector4(1, 0.5f, 0.25f, 1), edgeSize: 1.0f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));

            using var workspace = new EditorProjectWorkspace();
            bool? observedPreservePose = null;
            bool? observedPreserveBinding = null;
            workspace.Changed += (_, args) =>
            {
                if (args is EditorWorkspaceChangedEventArgs changed)
                {
                    observedPreservePose = changed.PreservePoseDrafts;
                    observedPreserveBinding = changed.PreserveRenderBinding;
                }
            };

            var initialAsset = EditorProjectWorkspace.LoadModelAsset(pmxPath, Token);
            Guid id = workspace.AddModel(pmxPath, initialAsset, ModelRole.Character);
            var beforeSource = workspace.Session!.Objects[0].Source;
            Assert.Equal((byte)30, DiffuseRed(beforeSource, 0));

            // Edit texture pixels AND PMX material properties on disk
            File.WriteAllBytes(texPath, Bmp24(110, 120, 210));
            var updatedModel = ModelWithDiffuseAndToon(diffuseColor: new Vector4(0.2f, 0.4f, 0.8f, 1), edgeSize: 2.5f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(updatedModel));

            observedPreservePose = null;
            observedPreserveBinding = null;
            var result = await workspace.ReloadModelMaterialsAsync(id, Token);

            Assert.Equal(1, result.ReloadedModelCount);
            Assert.Equal(0, result.ReloadedAccessoryCount);
            Assert.Equal(true, observedPreservePose);
            Assert.Equal(false, observedPreserveBinding);

            var afterSource = workspace.Session.Objects[0].Source;
            Assert.NotSame(beforeSource, afterSource);
            Assert.Equal((byte)210, DiffuseRed(afterSource, 0));
            Assert.Equal(new Vector4(0.2f, 0.4f, 0.8f, 1), afterSource.Surface.Snapshot.Materials[0].Diffuse);
            Assert.Equal(2.5f, afterSource.Outline!.Materials[0].Width);

            // Modern Bind succeeds cleanly
            _ = workspace.CaptureRenderBinding();

            // Undo restores previous source & Redo re-applies reloaded materials
            Assert.True(workspace.Undo());
            Assert.Same(beforeSource, workspace.Session.Objects[0].Source);
            Assert.Equal((byte)30, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            _ = workspace.CaptureRenderBinding();

            Assert.True(workspace.Redo());
            Assert.Equal((byte)210, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            Assert.Equal(2.5f, workspace.Session.Objects[0].Source.Outline!.Materials[0].Width);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ModernReloadRefreshesMaterialBindingProfileGuardsAndPreservesSuffixTextures()
    {
        string directory = CreateTempDirectory("modern-profile");
        try
        {
            string texPath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(texPath, Bmp24(10, 20, 40));

            string pmxPath = Path.Combine(directory, "actor.pmx");
            var model = ModelWithDiffuseAndToon(diffuseColor: Vector4.One, edgeSize: 1.0f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));

            using var workspace = new EditorProjectWorkspace();
            var asset = EditorProjectWorkspace.LoadModelAsset(pmxPath, Token);
            Guid id = workspace.AddModel(pmxPath, asset, ModelRole.Character);

            var currentSource = workspace.Session!.Objects[0].Source;
            var layout = D3D12MaterialBindingLayout.Capture(currentSource);
            var guard = layout.CaptureTexture(0);
            var profile = new D3D12MaterialBindingProfile(
                "custom-reload-test",
                "Reload Test",
                layout.Fingerprint,
                [
                    new D3D12MaterialBindingProfileRow(
                        0,
                        D3D12CharacterMaterialRole.Hair,
                        pmxMaterialTreatment: new D3D12PmxMaterialTreatment(1.0f, 1.0f, 0.25f, 1.0f),
                        textureGuards: [guard])
                ],
                layout.Version);
            workspace.MaterialBindings[id] = profile;
            _ = workspace.CaptureRenderBinding();

            File.WriteAllBytes(texPath, Bmp24(15, 25, 222));
            var diskModel = ModelWithDiffuseAndToon(diffuseColor: new Vector4(0.8f, 0.9f, 1f, 1), edgeSize: 1.5f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(diskModel));

            await workspace.ReloadModelMaterialsAsync(id, Token);

            var refreshed = workspace.MaterialBindings[id];
            Assert.NotEqual(profile.LayoutFingerprint, refreshed.LayoutFingerprint);
            Assert.NotEqual(guard.RgbaSha256, refreshed.Materials[0].TextureGuards[0].RgbaSha256);
            Assert.Equal((byte)222, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            _ = workspace.CaptureRenderBinding();

            Assert.True(workspace.Undo());
            Assert.Same(profile, workspace.MaterialBindings[id]);
            Assert.Equal((byte)40, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            _ = workspace.CaptureRenderBinding();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ClassicReloadUpdatesDiskTexturesAndRetainsFrozenEffectsAndToonsWithoutNativeInspector()
    {
        string directory = CreateTempDirectory("classic-reload");
        try
        {
            string sourcePath = Path.Combine(directory, "actor.pmx");
            var baseModel = ClassicModel();
            File.WriteAllBytes(sourcePath, PmxWriter.ToBytes(baseModel));

            string diffusePath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(diffusePath, Bmp24(11, 22, 33));
            string authoredToonPath = Path.Combine(directory, "authored.bmp");
            File.WriteAllBytes(authoredToonPath, Bmp24(17, 34, 51));

            var composition = new SceneCompositionEditor();
            var asset = LoadClassicAsset(sourcePath, Token);
            Guid id = composition.Add("actor", sourcePath, ModelRole.Character, asset.Source).Id;
            var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(id, Bmp24(17, 34, 51)), Token)!;
            asset = seed.Apply(id, asset, sourcePath, Token);
            composition.ReplaceMaterialSource(id, asset.Source);

            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = asset.Model.Name }, "motion.vmd");
            using var project = new SceneProjectSession(composition, new(),
                [new(id, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)], new NoPhysics());

            string fxPath = Path.Combine(directory, "frozen.fx");
            File.WriteAllBytes(fxPath, Encoding.ASCII.GetBytes("fixture frozen FX bytes"));
            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\nPmd0=actor.pmx\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(directory, "project.emm"),
                [new EmmObjectBinding(id, true, sourcePath, 0)], directory);
            var inspector = new FixtureInspector();
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => fxPath, inspector, cancellationToken: Token).Preparation!;

            string[] runtimePaths = ["Mmd.Modern.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(directory, name), [1]);
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(directory, runtimePaths[0]), Path.Combine(directory, runtimePaths[1]), Path.Combine(directory, runtimePaths[2])),
                directory);
            // Delete native dummy binaries & .fx to prove material reload does NOT invoke native inspector.
            foreach (string name in runtimePaths)
                File.Delete(Path.Combine(directory, name));
            File.Delete(fxPath);

            using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "cache") };
            // Save & open a temporary PMC with live path restored onto disk source path via AddModel?
            // Instead save initial PMC, open it, then test disk reload on direct Classic workspace created from PMC + updated source path,
            // OR verify with a PMC first and also direct Classic session with disk SourcePath.
            // Here we adopt a Classic session directly via Reflection/metadata or save initial & test both:
            string initialPmc = Path.Combine(directory, "initial.pmc");
            var options = effects.CreateSaveOptions(project, cancellationToken: Token);
            options = seed.CreateSaveOptions(project, options with { CacheDirectory = Path.Combine(directory, "init-save") }, Token);
            D3D9ClassicProjectStore.Save(initialPmc, project, options, Token);

            workspace.Open(initialPmc, Token);
            var openedSession = workspace.Session!;
            var openedState = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            // Simulate direct PMM/PMX session whose SourcePath points to the disk PMX by editing the copied source path on disk too,
            // AND verify editing the session's active SourcePath file (whether extracted cache or original disk PMX) reloads!
            string activePmxPath = openedSession.Objects[0].SourcePath;
            string activeDir = Path.GetDirectoryName(activePmxPath)!;
            var activeModel = openedSession.CaptureAuthoredContent().Motions[0].Model;
            File.WriteAllBytes(Path.Combine(activeDir, activeModel.Textures[0]), Bmp24(44, 55, 199));
            File.WriteAllBytes(Path.Combine(activeDir, activeModel.Textures[1]), Bmp24(66, 77, 188));

            // Apply a user Common Toon override on material 1 first
            string overridePath = Path.Combine(directory, "override.bmp");
            File.WriteAllBytes(overridePath, Bmp24(10, 10, 230));
            await workspace.ApplyClassicToonAsync(id, [1], overridePath, Token);
            var beforeReloadState = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            int callsBefore = inspector.Calls;

            var reloadResult = await workspace.ReloadAllMaterialsAsync(Token);
            Assert.Equal(1, reloadResult.ReloadedModelCount);
            Assert.Equal(callsBefore, inspector.Calls);

            var afterReloadState = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            Assert.Same(beforeReloadState.Effects, afterReloadState.Effects);
            Assert.Same(beforeReloadState.FrozenEffects, afterReloadState.FrozenEffects);
            Assert.Same(beforeReloadState.Tree, afterReloadState.Tree);
            Assert.Same(beforeReloadState.Emm, afterReloadState.Emm);
            afterReloadState.ValidateSession(openedSession);
            afterReloadState.Toons!.Validate(openedSession);

            var reloadedSource = openedSession.Objects[0].Source;
            Assert.Equal((byte)199, DiffuseRed(reloadedSource, 0));
            Assert.Equal((byte)230, ToonRed(reloadedSource, 1)); // User override preserved
            Assert.Equal((byte)188, ToonRed(reloadedSource, 2)); // Separate authored toon reloaded from disk

            Assert.True(workspace.Undo());
            Assert.Equal((byte)33, DiffuseRed(openedSession.Objects[0].Source, 0));
            Assert.Equal((byte)51, ToonRed(openedSession.Objects[0].Source, 2));
            Assert.True(workspace.Redo());
            Assert.Equal((byte)199, DiffuseRed(openedSession.Objects[0].Source, 0));
            Assert.Equal((byte)188, ToonRed(openedSession.Objects[0].Source, 2));

            string savedPmc = Path.Combine(directory, "saved.pmc");
            workspace.Save(savedPmc, Token);
            using var reopened = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "reopen-cache") };
            reopened.Open(savedPmc, Token);
            Assert.Equal((byte)199, DiffuseRed(reopened.Session!.Objects[0].Source, 0));
            Assert.Equal((byte)230, ToonRed(reopened.Session.Objects[0].Source, 1));
            Assert.Equal((byte)188, ToonRed(reopened.Session.Objects[0].Source, 2));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MissingSourceOrTopologyChangeRejectsReloadWithoutMutatingSession()
    {
        string directory = CreateTempDirectory("reload-errors");
        try
        {
            string texPath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(texPath, Bmp24(1, 2, 3));
            string pmxPath = Path.Combine(directory, "actor.pmx");
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f)));

            using var workspace = new EditorProjectWorkspace();
            Guid id = workspace.AddModel(pmxPath, EditorProjectWorkspace.LoadModelAsset(pmxPath, Token), ModelRole.Character);
            var originalSource = workspace.Session!.Objects[0].Source;

            // 1. Topology change on disk (extra material) -> throws InvalidOperationException, leaves session intact
            var modified = ModelWithTwoMaterials();
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(modified));
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadModelMaterialsAsync(id, Token));
            Assert.Same(originalSource, workspace.Session.Objects[0].Source);

            // 2. Missing PMX file -> throws FileNotFoundException, leaves session intact
            File.Delete(pmxPath);
            await Assert.ThrowsAsync<FileNotFoundException>(() => workspace.ReloadModelMaterialsAsync(id, Token));
            Assert.Same(originalSource, workspace.Session.Objects[0].Source);
            // Only the initial AddModel undo step exists; failed reloads did not push any history entry.
            Assert.True(workspace.Undo());
            Assert.Null(workspace.Session);
            Assert.False(workspace.CanUndo);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    [InlineData("ja")]
    public async Task TopMenuExposesMaterialReloadInBothEnginesAndReloadsOnClick(string language)
        => await session.Dispatch(async () =>
        {
            string previousLanguage = EditorLocalization.CurrentLanguage;
            string directory = CreateTempDirectory("menu-reload-" + language);
            EditorLocalization.SetLanguage(language);
            try
            {
                string texPath = Path.Combine(directory, "diffuse.bmp");
                File.WriteAllBytes(texPath, Bmp24(10, 20, 50));
                string pmxPath = Path.Combine(directory, "actor.pmx");
                File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f)));

                string[] runtimeNames = ["Mmd.Modern.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
                foreach (string name in runtimeNames)
                    File.WriteAllBytes(Path.Combine(directory, name), [1]);
                var classicEngine = new EditorClassicRenderEngine(
                    new(Path.Combine(directory, runtimeNames[0]), Path.Combine(directory, runtimeNames[1]), Path.Combine(directory, runtimeNames[2])),
                    directory);

                using var modernShell = new EditorShellViewModel();
                using var classicShell = new EditorShellViewModel(new PmmCameraPose(new(0, 10, 0), default, -45, 30, true), classicEngine);
                var window = new EditorWindow(false, new EditorPreferences { Language = language });
                try
                {
                    window.DataContext = modernShell;
                    var reloadSelected = window.FindControl<MenuItem>("ReloadModelMaterialsMenuItem")!;
                    var reloadAll = window.FindControl<MenuItem>("ReloadAllMaterialsMenuItem")!;

                    Assert.True(reloadSelected.IsVisible);
                    Assert.True(reloadAll.IsVisible);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.Materials.ReloadSelected"), reloadSelected.Header as string);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.Materials.ReloadAll"), reloadAll.Header as string);
                    Assert.DoesNotContain("Mda.Text.", reloadSelected.Header as string);
                    Assert.DoesNotContain("Mda.Text.", reloadAll.Header as string);
                    Assert.False(reloadSelected.IsEnabled);
                    Assert.False(reloadAll.IsEnabled);

                    // Modern engine with loaded model
                    var modernAsset = EditorProjectWorkspace.LoadModelAsset(pmxPath, Token);
                    modernShell.Workspace.AddModel(pmxPath, modernAsset, ModelRole.Character);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(reloadSelected.IsEnabled);
                    Assert.True(reloadAll.IsEnabled);

                    File.WriteAllBytes(texPath, Bmp24(10, 20, 240));
                    reloadSelected.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitUntilIdleAsync(modernShell);
                    Assert.Equal((byte)240, DiffuseRed(modernShell.Workspace.Session!.Objects[0].Source, 0));
                    Assert.Equal(EditorLocalization.Format("Mda.Text.Materials.ReloadCompleteSingle", modernShell.Browser.SelectedModel!.Name),
                        modernShell.OperationStatus);

                    // Classic engine with loaded model: both items remain visible and clickable
                    window.DataContext = classicShell;
                    Assert.True(reloadSelected.IsVisible);
                    Assert.True(reloadAll.IsVisible);
                    Assert.False(reloadSelected.IsEnabled);
                    Assert.False(reloadAll.IsEnabled);

                    var classicModel = ClassicModel();
                    string classicPmxPath = Path.Combine(directory, "classic.pmx");
                    File.WriteAllBytes(classicPmxPath, PmxWriter.ToBytes(classicModel));
                    File.WriteAllBytes(Path.Combine(directory, "authored.bmp"), Bmp24(1, 2, 3));
                    var classicComposition = new SceneCompositionEditor();
                    var classicAsset = LoadClassicAsset(classicPmxPath, Token);
                    Guid classicId = classicComposition.Add("classic", classicPmxPath, ModelRole.Character, classicAsset.Source).Id;
                    var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(classicId, Bmp24(1, 2, 3)), Token)!;
                    classicAsset = seed.Apply(classicId, classicAsset, classicPmxPath, Token);
                    classicComposition.ReplaceMaterialSource(classicId, classicAsset.Source);
                    var classicMotion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = classicModel.Name }, "motion.vmd");
                    var classicSession = new SceneProjectSession(classicComposition, new(),
                        [new(classicId, classicAsset.Model, classicMotion.Motion, PhysicsEnabled: false, Asset: classicMotion)], new NoPhysics());
                    var ctor = typeof(EditorClassicDocumentState).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                        .Single(c => c.GetParameters()[0].ParameterType == typeof(SceneProjectSession));
                    var classicMeta = ctor.Invoke([classicSession, null, null, null, null, seed, false]);
                    typeof(EditorProjectWorkspace).GetProperty("Session")!.SetValue(classicShell.Workspace, classicSession);
                    typeof(EditorProjectWorkspace).GetProperty("ProjectMetadata", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .SetValue(classicShell.Workspace, classicMeta);
                    classicShell.RefreshWorkspace(classicId);
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(reloadSelected.IsVisible);
                    Assert.True(reloadAll.IsVisible);
                    Assert.True(reloadSelected.IsEnabled);
                    Assert.True(reloadAll.IsEnabled);

                    File.WriteAllBytes(texPath, Bmp24(10, 20, 175));
                    reloadAll.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitUntilIdleAsync(classicShell);
                    Assert.Equal((byte)175, DiffuseRed(classicShell.Workspace.Session!.Objects[0].Source, 0));
                }
                finally
                {
                    window.DataContext = null;
                    window.Close();
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(previousLanguage);
                Directory.Delete(directory, true);
            }
        }, Token);

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);

    private static async Task WaitUntilIdleAsync(EditorShellViewModel shell)
    {
        for (int i = 0; i < 200; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (!shell.IsBusy)
                return;
            await Task.Delay(15, Token);
        }
        throw new TimeoutException("Timed out waiting for EditorShellViewModel operation to finish.");
    }

    private static string CreateTempDirectory(string suffix)
    {
        string path = Path.Combine(Path.GetTempPath(), "mda-material-reload", suffix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte DiffuseRed(OriginalFrameScene source, int materialIndex)
        => source.Surface.Snapshot.Textures[source.Surface.Snapshot.Materials[materialIndex].DiffuseTexture].Rgba[0];

    private static byte ToonRed(OriginalFrameScene source, int materialIndex)
        => source.Surface.Snapshot.Textures[source.Surface.Snapshot.Materials[materialIndex].ToonTexture].Rgba[0];

    private static byte[] Bmp24(byte b, byte g, byte r)
    {
        byte[] bytes = new byte[58];
        using var stream = new MemoryStream(bytes, writable: true);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'B'); writer.Write((byte)'M'); writer.Write(58); writer.Write(0); writer.Write(54);
        writer.Write(40); writer.Write(1); writer.Write(1); writer.Write((short)1); writer.Write((short)24);
        writer.Write(0); writer.Write(4); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
        writer.Write(new byte[] { b, g, r, 0 });
        return bytes;
    }

    private static SceneAnimationModelAsset LoadClassicAsset(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        return EditorProjectWorkspace.CreateModelAsset(PmxReader.Read(stream), path, token);
    }

    private static PmxModel ModelWithDiffuseAndToon(Vector4 diffuseColor, float edgeSize)
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        return new()
        {
            Header = template.Header,
            Name = "reload actor",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = [new(0, 1, 2)],
            Textures = ["diffuse.bmp"],
            Materials =
            [
                new()
                {
                    Name = "mat0",
                    EnglishName = "",
                    Diffuse = diffuseColor,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.DrawEdge,
                    EdgeColor = Vector4.One,
                    EdgeSize = edgeSize,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static PmxModel ModelWithTwoMaterials()
    {
        var single = ModelWithDiffuseAndToon(Vector4.One, 1.0f);
        return new()
        {
            Header = single.Header,
            Name = single.Name,
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = single.Vertices,
            Faces = [new(0, 1, 2), new(0, 1, 2)],
            Textures = single.Textures,
            Materials =
            [
                single.Materials[0],
                new()
                {
                    Name = "mat1",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = 0,
                    EdgeColor = Vector4.One,
                    EdgeSize = 1,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = single.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static PmxModel ClassicModel()
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        return new()
        {
            Header = template.Header,
            Name = "classic reload",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = [new(0, 1, 2), new(0, 1, 2), new(0, 1, 2)],
            Textures = ["diffuse.bmp", "authored.bmp"],
            Materials =
            [
                new()
                {
                    Name = "m0", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0,
                    TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
                },
                new()
                {
                    Name = "m1", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0,
                    TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common, ToonTextureIndex = 4, Memo = "", FaceVertexCount = 3
                },
                new()
                {
                    Name = "m2", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0,
                    TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate, ToonTextureIndex = 1, Memo = "", FaceVertexCount = 3
                }
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private sealed class ClassicSeedResources : IPmaPackageResources
    {
        private readonly byte[] bytes;
        public ClassicSeedResources(Guid id, byte[] bytes)
        {
            this.bytes = bytes;
            string sha = Convert.ToHexString(SHA256.HashData(bytes));
            string path = EditorClassicToonPackage.ResourcePrefix + sha.ToLowerInvariant() + ".bin";
            ResourcePaths = [path];
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [EditorClassicToonPackage.ExtensionName] = JsonSerializer.SerializeToElement(new
                {
                    schemaVersion = 2,
                    models = new[]
                    {
                        new
                        {
                            objectId = id,
                            materials = new[]
                            {
                                new { materialIndex = 0, slot = 0, imageSha256 = sha },
                                new { materialIndex = 1, slot = 5, imageSha256 = sha }
                            }
                        }
                    },
                    images = new[] { new { sha256 = sha, authoredToken = "toon00.bmp", resourcePath = path } }
                })
            };
        }
        public string Format => PmcProjectStore.Format;
        public Guid ProjectId => Guid.Empty;
        public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; }
        public IReadOnlyList<string> ResourcePaths { get; }
        public byte[] ReadResource(string path, long maxBytes = long.MaxValue) => bytes.ToArray();
    }

    private sealed class FixtureInspector : ID3D9EffectDependencyInspector
    {
        internal int Calls { get; private set; }
        public D3D9EffectDependencyInspection Inspect(D3D9EffectDependencySnapshot topFx,
            Func<D3D9EffectDependencyIncludeRequest, D3D9EffectDependencySnapshot> captureInclude, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            var identity = new D3D9EffectDependencyCompilerIdentity("fixture", new string('a', 64), 64, 936, new string('b', 64));
            D3D9EffectDependencyProfile[] profiles =
            [
                new("effect-mip-off", 0x1000, [new("_INDEX", "PSIZE15")]),
                new("effect-mip-on", 0x1000, [new("_INDEX", "PSIZE15"), new("MME_MIPMAP", "")])
            ];
            return new(D3D9EffectDependencyStatus.Complete, identity, profiles, []);
        }
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor)
            => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException();
    }
}
