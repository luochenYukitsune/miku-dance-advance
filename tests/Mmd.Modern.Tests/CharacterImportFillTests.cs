using System.Numerics;
using Avalonia.Headless;
using Mmd.Modern.App;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Mmd.Modern.Rendering.D3D9.Compatibility;
using Xunit;

namespace Mmd.Modern.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class CharacterImportFillTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession dispatcher = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mda-character-fill-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EachCharacterInstanceKeepsItsOwnEditableFillThroughUndoRedoAndPma()
        => await dispatcher.Dispatch(() =>
        {
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory.FullName, "cache") };
            var firstId = Import(workspace, ModelRole.Character);
            var first = Assert.Single(workspace.Session!.Lighting.Lights);
            AssertCharacterFill(first, firstId, enabled: true);
            var edited = first with { Intensity = .47f, Rotation = new Quaternion(0, 1, 0, 0) };
            workspace.EditLighting(new(new SceneLightingSnapshot([edited]), first.Id));

            var secondId = Import(workspace, ModelRole.Character);
            var lights = workspace.Session.Lighting.Lights;
            Assert.Equal(2, lights.Count);
            Assert.Contains(edited, lights);
            var second = Assert.Single(lights, light => light.Id != first.Id);
            AssertCharacterFill(second, secondId, enabled: true);
            Assert.NotEqual(firstId, secondId);

            Assert.True(workspace.Undo());
            Assert.Equal(firstId, Assert.Single(workspace.Session!.Objects).Id);
            Assert.Equal(edited, Assert.Single(workspace.Session.Lighting.Lights));
            Assert.True(workspace.Redo());
            Assert.Contains(workspace.Session!.Objects, item => item.Id == secondId);
            Assert.Contains(second, workspace.Session.Lighting.Lights);

            string project = Path.Combine(directory.FullName, "characters.pma");
            workspace.Save(project, Token);
            workspace.New();
            workspace.Open(project, Token);
            var restored = workspace.Session!.Lighting.Lights;
            Assert.Equal(2, restored.Count);
            Assert.Contains(edited, restored);
            Assert.Contains(second, restored);
            return true;
        }, Token);

    [Fact]
    public async Task CharacterImportedAtActiveLimitGetsDisabledFillAndPreservesExistingLights()
        => await dispatcher.Dispatch(() =>
        {
            using var workspace = new EditorProjectWorkspace();
            Import(workspace, ModelRole.Prop);
            var existing = Enumerable.Range(0, SceneLightingSnapshot.MaxActiveLights)
                .Select(index => EditorRecoveryNativeLightingTests.Light($"existing {index}")).ToArray();
            workspace.EditLighting(new(new SceneLightingSnapshot(existing)));

            var actor = Import(workspace, ModelRole.Character);
            var lighting = workspace.Session!.Lighting;
            Assert.Equal(existing.Length + 1, lighting.Lights.Count);
            Assert.All(existing, light => Assert.Contains(light, lighting.Lights));
            AssertCharacterFill(Assert.Single(lighting.Lights, light => !light.Enabled), actor, enabled: false);
            Assert.Equal(SceneLightingSnapshot.MaxActiveLights, lighting.EffectiveLights.Count(light => light.Enabled));
            return true;
        }, Token);

    [Fact]
    public async Task ClassicCharacterImportLeavesNativeLightingEmpty()
        => await dispatcher.Dispatch(() =>
        {
            string RuntimeFile(string name)
            {
                string path = Path.Combine(directory.FullName, name);
                File.WriteAllBytes(path, [1]);
                return path;
            }
            var runtime = new EditorCompatibilityRuntimeSource(RuntimeFile("Mmd.Modern.D3D9.Compatibility.dll"),
                RuntimeFile("d3dx9_43.dll"), RuntimeFile("d3dcompiler_43.dll"));
            using var workspace = new EditorProjectWorkspace(new EditorCompatibilityRenderEngine(runtime, D3D9SurfaceIsolation.NoConfiguredMmeOrEmm));
            var actor = Import(workspace, ModelRole.Character);
            Assert.Same(EditorProjectFormat.Classic, workspace.ProjectFormat);
            Assert.Equal(actor, Assert.Single(workspace.Session!.Objects).Id);
            Assert.Empty(workspace.Session.Lighting.Lights);
            return true;
        }, Token);

    private Guid Import(EditorProjectWorkspace workspace, ModelRole role)
    {
        var model = EditorRecoveryPmaIntegrationTests.Model();
        string path = Path.Combine(directory.FullName, "model.pmx");
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, path, Token);
        return workspace.AddModel(path, asset, new EditorModelImportOptions(new ModelPurpose(role)));
    }

    private static void AssertCharacterFill(NativeSceneLight light, Guid actor, bool enabled)
    {
        Assert.Equal(SceneLightKind.Directional, light.Kind);
        Assert.Equal(.12f, light.Intensity);
        Assert.Equal(enabled, light.Enabled);
        Assert.False(light.CastShadows);
        Assert.Null(light.Parent);
        var direction = light.Direction;
        float azimuth = MathF.Atan2(MathF.Abs(direction.X), MathF.Abs(direction.Z));
        Assert.Equal(25f, azimuth * 180f / MathF.PI, 3);
        Assert.Equal(18f, MathF.Asin(-direction.Y) * 180f / MathF.PI, 3);
        var receivers = Assert.IsType<SceneLightReceivers>(light.Receivers);
        Assert.Equal(SceneLightReceiverMode.Include, receivers.Mode);
        Assert.Equal(actor, Assert.Single(receivers.ObjectIds));
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Run(dispatcher.Dispose).ConfigureAwait(false);
        directory.Delete(recursive: true);
    }
}
