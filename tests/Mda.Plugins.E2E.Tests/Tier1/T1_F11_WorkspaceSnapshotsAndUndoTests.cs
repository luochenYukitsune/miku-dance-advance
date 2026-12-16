// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F11")]
public sealed class T1_F11_WorkspaceSnapshotsAndUndoTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F11_01_GetSnapshotAsyncFromBackgroundThreadIsImmutableAndThreadSafeAcrossEdits()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);

        WorkspaceSnapshot preEditSnapshot = await Task.Run(() => wsService.GetSnapshotAsync(Token), Token);
        string originalName = preEditSnapshot.Scene.Models[0].Name;

        var res = await wsService.EditAsync("RenameModel", tx =>
        {
            tx.RenameModel(preEditSnapshot.Scene.Models[0].ObjectId, "renamed-actor");
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);

        WorkspaceSnapshot postEditSnapshot = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(originalName, preEditSnapshot.Scene.Models[0].Name);
        Assert.Equal("renamed-actor", postEditSnapshot.Scene.Models[0].Name);
    }

    [Fact]
    public async Task T1_F11_02_SceneEditBatchCommitsAndUndoesRedoesAtomicallyInOneStep()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out string pmxPath, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceScene,
            PluginCapabilities.WorkspaceLighting);

        var originalLightIds = (await wsService.GetSnapshotAsync(Token)).Scene.NativeLights.Select(light => light.Id).ToArray();
        Guid addedId = Guid.Empty;
        Guid fillId = Guid.Empty;
        var res = await wsService.EditAsync("SceneBatch", async tx =>
        {
            var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, "PropActor", WorkspaceModelRole.Character), Token);
            addedId = added.ObjectId;
            var fill = Assert.Single(tx.Snapshot.Scene.NativeLights, light => !originalLightIds.Contains(light.Id));
            Assert.Equal(NativeLightReceiverMode.Include, fill.ReceiverMode);
            Assert.Equal(addedId, Assert.Single(fill.ReceiverObjectIds!));
            fillId = fill.Id;
            tx.RenameModel(addedId, "SceneBackdrop");
            tx.SetModelTransform(addedId, new Vector3(1, 2, 3), Quaternion.Identity, 2.5f);
            tx.SetModelPurpose(addedId, WorkspaceModelRole.Environment, environmentIndoor: true);
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);

        var afterCommit = await wsService.GetSnapshotAsync(Token);
        var backdrop = Assert.Single(afterCommit.Scene.Models, m => m.ObjectId == addedId);
        Assert.Equal("SceneBackdrop", backdrop.Name);
        Assert.Equal(WorkspaceModelRole.Environment, backdrop.Role);
        Assert.Equal(2.5f, backdrop.Scale);

        Assert.True(workspace.Undo());
        var afterUndo = await wsService.GetSnapshotAsync(Token);
        Assert.DoesNotContain(afterUndo.Scene.Models, m => m.ObjectId == addedId);
        Assert.Equal(originalLightIds, afterUndo.Scene.NativeLights.Select(light => light.Id));

        Assert.True(workspace.Redo());
        var afterRedo = await wsService.GetSnapshotAsync(Token);
        var restored = Assert.Single(afterRedo.Scene.Models, m => m.ObjectId == addedId);
        Assert.Equal("SceneBackdrop", restored.Name);
        Assert.Contains(afterRedo.Scene.NativeLights, light => light.Id == fillId);
    }

    [Fact]
    public async Task T1_F11_03_MaterialAndStyleGlobalParametersEditUndoesAtomically()
    {
        using var scope = new E2ETempScope();
        string pluginRoot = scope.Subdir("plugins");
        const string stylePluginSource = """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.MatStyles;

            public sealed class StyleDef(string id) : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
            {
                public override string StyleId => id;
                public override LocalizedText DisplayName => LocalizedText.From(id);
                public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
                public override IReadOnlyList<StyleMaterialModeDescriptor> MaterialModes { get; } = new[]
                {
                    new StyleMaterialModeDescriptor("default", LocalizedText.From("Default"), [StyleMaterialRole.Body], [], []),
                    new StyleMaterialModeDescriptor("cel", LocalizedText.From("Cel"), [StyleMaterialRole.Body], [], [])
                };
                public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() => new[]
                {
                    new StyleV2ShaderModule(
                        "default",
                        "MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) { return EvaluateBuiltInModernV2Surface(input); }",
                        StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                        StyleV2SurfaceFeatures.CustomSurfaceEval)
                };
                public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
                    => new("default", new StyleV2MaterialSurfaceContract(semanticRole));
            }

            public sealed class Provider : IRenderingStyleProvider
            {
                public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => new IRenderingStyleDefinition[]
                {
                    new StyleDef("e2e.style"),
                    new StyleDef("e2e.override-style")
                };
            }

            public sealed class MatStylesPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingStyles, "styles", new Provider());
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(pluginRoot, "e2e.mat-styles"),
            new PluginManifestSpec
            {
                Id = "e2e.mat-styles",
                Name = "Mat Styles",
                EntryAssembly = "E2E.MatStyles.dll",
                EntryType = "E2E.MatStyles.MatStylesPlugin",
                Capabilities = [PluginCapabilities.RenderingStyles],
                ProvidesStyles = ["e2e.style", "e2e.override-style"]
            },
            stylePluginSource,
            cancellationToken: Token);

        await using var pluginSvc = new EditorPluginService(
            pluginRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"));
        await pluginSvc.InitializeAsync(Token);
        Assert.True((await pluginSvc.EnablePluginAsync("e2e.mat-styles", Token)).Succeeded);

        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, pluginSvc, token: Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceMaterials);

        var initial = await wsService.GetSnapshotAsync(Token);
        Guid actorId = initial.Scene.Models[0].ObjectId;

        var res = await wsService.EditAsync("MaterialBatch", tx =>
        {
            tx.SetDefaultStyle("e2e.style");
            tx.SetModelStyleOverride(actorId, "e2e.override-style");
            tx.SetStyleGlobalParameters("e2e.style", new StyleMaterialBindingData(
                "e2e.style",
                "default",
                NumberValues: new Dictionary<string, double> { ["rim"] = 0.75 }));
            tx.SetMaterialBindings(actorId, 0, [new StyleMaterialBindingData("e2e.override-style", "cel")]);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);

        var updated = await wsService.GetSnapshotAsync(Token);
        Assert.Equal("e2e.style", updated.Scene.Styles.DefaultStyleId);
        Assert.Equal("e2e.override-style", updated.Scene.Models[0].StyleOverrideId);
        Assert.Single(updated.Scene.Models[0].Materials[0].PluginBindings);

        Assert.True(workspace.Undo());
        var reverted = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(initial.Scene.Styles.DefaultStyleId, reverted.Scene.Styles.DefaultStyleId);
        Assert.Null(reverted.Scene.Models[0].StyleOverrideId);
        Assert.Empty(reverted.Scene.Models[0].Materials[0].PluginBindings);
    }

    [Fact]
    public async Task T1_F11_04_AnimationTracksDraftsIkPhysicsAndSeekExecuteAndUndoCleanly()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceAnimation);

        Guid actorId = (await wsService.GetSnapshotAsync(Token)).Scene.Models[0].ObjectId;

        var res = await wsService.EditAsync("AnimBatch", tx =>
        {
            tx.RegisterBoneKeyframes(actorId, [new BoneKeyframeData("root", 15, new Vector3(0.5f, 0f, 0f), Quaternion.Identity)]);
            tx.SetBonePoseDraft(actorId, 0, new Vector3(0.1f, 0.2f, 0f), Quaternion.Identity);
            tx.SetModelAnimationFlags(actorId, ikEnabled: false, physicsEnabled: false);
            tx.SetCameraPose(new CameraSnapshot(Vector3.UnitY, Vector3.Zero, 10f, 35f, true), registerKeyframe: true, frame: 15);
            tx.SetMainLightPose(new LightSnapshot(new Vector3(0.9f, 0.8f, 0.7f), -Vector3.UnitY), registerKeyframe: true, frame: 15);
            tx.SetSelfShadowPose(new SelfShadowSnapshot(1, 50f), registerKeyframe: true, frame: 15);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);

        await wsService.SeekAsync(15, runPhysicsPreRoll: false, cancellationToken: Token);
        var snap = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(15d, snap.Playback.CurrentFrame);
        Assert.NotEmpty(snap.Scene.Models[0].PoseDrafts);

        Assert.True(workspace.Undo());
        var afterUndo = await wsService.GetSnapshotAsync(Token);
        Assert.Empty(afterUndo.Scene.Models[0].PoseDrafts);
    }

    [Fact]
    public async Task T1_F11_05_LightingAndGroupEditPreservesUnregisteredPoseDraftsWithoutPhysicsReset()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceAnimation,
            PluginCapabilities.WorkspaceLighting);

        var before = await wsService.GetSnapshotAsync(Token);
        Guid actorId = before.Scene.Models[0].ObjectId;
        await wsService.EditAsync("CreateDraft", tx =>
        {
            tx.SetBonePoseDraft(actorId, 0, new Vector3(0.4f, 0f, 0f), Quaternion.Identity);
            return ValueTask.CompletedTask;
        }, Token);

        Guid groupId = Guid.Empty;
        Guid lightId = Guid.Empty;
        var res = await wsService.EditAsync("LightGroupEdit", tx =>
        {
            groupId = tx.AddLightGroup("KeyGroup", enabled: true, intensity: 1.5f);
            lightId = tx.AddNativeLight(new NativeLightSnapshot(
                Guid.Empty, "KeyPoint", NativeLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One, Intensity: 3.0f, GroupId: groupId));
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);

        var snap = await wsService.GetSnapshotAsync(Token);
        Assert.Single(snap.Scene.LightGroups, g => g.Id == groupId);
        Assert.Single(snap.Scene.NativeLights, l => l.Id == lightId);
        Assert.NotEmpty(snap.Scene.Models[0].PoseDrafts);

        Assert.True(workspace.Undo());
        var undone = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(before.Scene.NativeLights.Select(light => light.Id), undone.Scene.NativeLights.Select(light => light.Id));
        Assert.NotEmpty(undone.Scene.Models[0].PoseDrafts);
    }

    [Fact]
    public async Task T1_F11_06_SettingsAndSelectionEditUpdatesAndUndoesAtomically()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out string pmxPath, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceScene,
            PluginCapabilities.WorkspaceSettings);

        Guid secondId = Guid.Empty;
        await wsService.EditAsync("AddSecond", async tx =>
        {
            var m = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, "SecondActor"), Token);
            secondId = m.ObjectId;
        }, Token);

        var before = await wsService.GetSnapshotAsync(Token);
        var res = await wsService.EditAsync("SettingsAndSelection", tx =>
        {
            tx.UpdateProjectSettings(new ProjectSettingsUpdate(Width: 1920, Height: 1080, OutlineEnabled: false));
            tx.SetSelection(new SelectionUpdate(SelectedObjectId: secondId, SelectedBoneIndices: [0]));
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);

        var updated = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(1920, updated.Settings.Width);
        Assert.False(updated.Settings.OutlineEnabled);
        Assert.Equal(secondId, updated.Selection.SelectedObjectId);

        Assert.True(workspace.Undo());
        var reverted = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(before.Settings.Width, reverted.Settings.Width);
        Assert.Equal(before.Selection.SelectedObjectId, reverted.Selection.SelectedObjectId);
    }

    [Fact]
    public async Task InheritedPhysicsPinSurvivesPartialPluginTransactionsAndUndoRedo()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var api = HeadlessUiHarness.CreateScopedWorkspaceService(workspace,
            PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceSettings);
        ProjectPhysicsSettings Physics() => workspace.Session!.Settings.Physics;
        async Task Update(ProjectSettingsUpdate change)
        {
            var result = await api.EditAsync("Edit project physics", tx =>
            {
                tx.UpdateProjectSettings(change);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        Assert.Equal(ProjectPhysicsBackend.BepuMmd, Physics().EffectiveBackend);
        Assert.Contains(EditorProjectInterchange.InspectPmmExport(workspace.Session!).Issues, i => i.Code == "physics-backend");
        workspace.Edit(edit => edit.Settings = edit.Settings with
        {
            Physics = edit.Settings.Physics with { Backend = ProjectPhysicsBackend.HostDefault, DefaultRigidBackend = ProjectPhysicsBackend.Bullet }
        });
        await Update(new ProjectSettingsUpdate(Height: 720));
        await Update(new ProjectSettingsUpdate(PhysicsBackend: WorkspacePhysicsBackend.HostDefault));
        Assert.Equal(WorkspacePhysicsBackend.HostDefault, (await api.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
        Assert.Equal(ProjectPhysicsBackend.Bullet, Physics().DefaultRigidBackend);
        Assert.DoesNotContain(EditorProjectInterchange.InspectPmmExport(workspace.Session!).Issues, i => i.Code == "physics-backend");

        await Update(new ProjectSettingsUpdate(PhysicsBackend: WorkspacePhysicsBackend.BepuMmd));
        Assert.Null(Physics().DefaultRigidBackend);
        Assert.Equal(WorkspacePhysicsBackend.BepuMmd, (await api.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
        await Update(new ProjectSettingsUpdate(PhysicsBackend: WorkspacePhysicsBackend.HostDefault));
        Assert.Equal(ProjectPhysicsBackend.BepuMmd, Physics().DefaultRigidBackend);

        Assert.True(workspace.Undo());
        Assert.Equal(ProjectPhysicsBackend.BepuMmd, Physics().Backend);
        Assert.True(workspace.Undo());
        Assert.Equal(ProjectPhysicsBackend.Bullet, Physics().DefaultRigidBackend);
        Assert.True(workspace.Redo());
        Assert.True(workspace.Redo());
        Assert.Equal(WorkspacePhysicsBackend.HostDefault, (await api.GetSnapshotAsync(Token)).Settings.PhysicsBackend);
        Assert.Equal(ProjectPhysicsBackend.BepuMmd, Physics().DefaultRigidBackend);
    }
}
