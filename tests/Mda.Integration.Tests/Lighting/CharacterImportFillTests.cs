// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Headless;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Mda.Rendering.D3D9.Compatibility;
using Xunit;

namespace Mda.Integration.Tests;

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
    public async Task RemovingCharactersReleasesTheirFillButKeepsManualAndRepurposedLights()
        => await dispatcher.Dispatch(() =>
        {
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory.FullName, "cache") };
            var prop = Import(workspace, ModelRole.Prop);
            var first = Import(workspace, ModelRole.Character);
            var second = Import(workspace, ModelRole.Character);
            var fills = workspace.Session!.Lighting.Lights;
            var edited = fills[0] with { Name = "Edited fill", Intensity = .47f };
            var manual = edited with { Id = Guid.NewGuid() };
            var shared = fills[1] with { Receivers = new(SceneLightReceiverMode.Include, [second, prop]) };
            workspace.EditLighting(new(new SceneLightingSnapshot([edited, manual, shared]), edited.Id));

            string path = Path.Combine(directory.FullName, "lights.pma");
            workspace.Save(path, Token);
            workspace.New();
            workspace.Open(path, Token);
            workspace.RemoveModel(first);
            var remaining = workspace.Session!.Lighting.Lights;
            Assert.Equal(2, remaining.Count);
            Assert.Contains(shared, remaining);
            Assert.Equal(manual with { Receivers = new(SceneLightReceiverMode.Include, []) },
                Assert.Single(remaining, light => light.Id == manual.Id));

            Assert.True(workspace.Undo());
            Assert.Equal(new[] { edited, manual, shared }, workspace.Session!.Lighting.Lights);
            Assert.True(workspace.Redo());
            Assert.Equal(remaining, workspace.Session!.Lighting.Lights);
            workspace.RemoveModel(second);
            Assert.Equal(shared with { Receivers = new(SceneLightReceiverMode.Include, [prop]) },
                Assert.Single(workspace.Session!.Lighting.Lights, light => light.Id == shared.Id));

            workspace.Save(path, Token);
            workspace.New();
            workspace.Open(path, Token);
            Assert.Equal(2, workspace.Session!.Lighting.Lights.Count);
            Assert.DoesNotContain(workspace.Session.Lighting.Lights, light => light.Id == edited.Id);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginCanReuseReleasedLightSlotInSameTransaction(bool removeSoleObject)
        => await dispatcher.Dispatch(async () =>
        {
            using var workspace = new EditorProjectWorkspace();
            if (!removeSoleObject) Import(workspace, ModelRole.Prop);
            var actor = Import(workspace, ModelRole.Character);
            var oldFill = Assert.Single(workspace.Session!.Lighting.Lights);
            var existing = Enumerable.Range(1, SceneLightingSnapshot.MaxActiveLights - 1)
                .Select(index => EditorRecoveryNativeLightingTests.Light($"existing {index}")).ToArray();
            workspace.EditLighting(new(new SceneLightingSnapshot(existing.Append(oldFill))));

            var scope = new PluginServiceScope("com.example.character-light", new PluginHostInfo(new Version(0, 2), 3, "en"),
                new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal));
            var api = workspace.CreateScopedWorkspaceService(scope);
            string path = Path.Combine(directory.FullName, "model.pmx");
            var result = await api.EditAsync("Replace character", async tx =>
            {
                tx.RemoveModel(actor);
                var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(path), Token);
                var lights = tx.Snapshot.Scene.NativeLights;
                Assert.DoesNotContain(lights, light => light.Id == oldFill.Id);
                Assert.True(Assert.Single(lights, light => light.ReceiverObjectIds?.Contains(added.ObjectId) == true).Enabled);
            }, Token);
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(SceneLightingSnapshot.MaxActiveLights, workspace.Session!.Lighting.Lights.Count);
            Assert.All(existing, light => Assert.Contains(light, workspace.Session.Lighting.Lights));
            Assert.True(workspace.Undo());
            Assert.Contains(oldFill, workspace.Session!.Lighting.Lights);
            Assert.True(workspace.Redo());
            Assert.DoesNotContain(oldFill, workspace.Session!.Lighting.Lights);
            return true;
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SceneOnlyRemovalCleansOwnedFillAndPreservesUserLights(bool removeSoleObject)
        => await dispatcher.Dispatch(async () =>
        {
            using var workspace = new EditorProjectWorkspace();
            if (!removeSoleObject) Import(workspace, ModelRole.Prop);
            var actor = Import(workspace, ModelRole.Character);
            var fill = Assert.Single(workspace.Session!.Lighting.Lights);
            var manual = EditorRecoveryNativeLightingTests.Light("user light");
            workspace.EditLighting(new(new SceneLightingSnapshot([fill, manual])));

            var scope = new PluginServiceScope("com.example.scene-only", new PluginHostInfo(new Version(0, 2), 3, "en"),
                new HashSet<string> { PluginCapabilities.WorkspaceScene });
            var api = workspace.CreateScopedWorkspaceService(scope);
            var result = await api.EditAsync("Replace character", async tx =>
            {
                Assert.Throws<UnauthorizedAccessException>(() => tx.RemoveNativeLight(fill.Id));
                tx.RemoveModel(actor);
                await tx.AddModelAsync(new WorkspaceAddModelRequest(Path.Combine(directory.FullName, "model.pmx")), Token);
            }, Token);
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(manual, Assert.Single(workspace.Session!.Lighting.Lights));
            Assert.True(workspace.Undo());
            Assert.Contains(fill, workspace.Session!.Lighting.Lights);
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
            var runtime = new EditorCompatibilityRuntimeSource(RuntimeFile("Mda.D3D9.Compatibility.dll"),
                RuntimeFile("d3dx9_43.dll"), RuntimeFile("d3dcompiler_43.dll"));
            using var workspace = new EditorProjectWorkspace(new EditorCompatibilityRenderEngine(runtime, Yukiori.ViewOutput.ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm));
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
