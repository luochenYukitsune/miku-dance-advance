// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;

namespace Mda.Integration.Tests.Commands;

public sealed class HostCommandSixDomainsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "mda-p5c-6dom-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HostCommandSixDomainsTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    // ==================== Domain 1: Character ====================

    [Fact]
    public async Task Character_AddAndList_ReturnsHandComputedModelStateAndAdvancesRevision()
    {
        using var harness = CreateHarness();
        string pmxPath = WriteRiggedPmx("hero.pmx");
        float halfSqrt2 = MathF.Sqrt(0.5f);

        CommandResultEnvelope addRes = await harness.SubmitAsync(
            "cmd-char-add",
            CharacterCommandHandler.AddCommand,
            JsonSerializer.Serialize(new
            {
                sourcePath = pmxPath,
                name = "HeroUnit",
                role = "Character",
                position = new[] { 1.5f, 2.25f, -3.5f },
                rotation = new[] { 0f, halfSqrt2, 0f, halfSqrt2 },
                scale = 2.5f
            }));

        Assert.True(addRes.Succeeded, addRes.Error?.ToString());
        Assert.Equal(1, addRes.Revision!.Value.Revision);
        Assert.Equal(1, harness.Coordinator.EventStream.LatestSequence);

        using JsonDocument addDoc = JsonDocument.Parse(addRes.ResultJson!);
        Guid addedId = addDoc.RootElement.GetProperty("objectId").GetGuid();
        Assert.NotEqual(Guid.Empty, addedId);
        Assert.Equal("HeroUnit", addDoc.RootElement.GetProperty("name").GetString());
        Assert.Equal(0f, addDoc.RootElement.GetProperty("rotation")[0].GetSingle(), 1e-5f);
        Assert.Equal(halfSqrt2, addDoc.RootElement.GetProperty("rotation")[1].GetSingle(), 1e-5f);
        Assert.Equal(0f, addDoc.RootElement.GetProperty("rotation")[2].GetSingle(), 1e-5f);
        Assert.Equal(halfSqrt2, addDoc.RootElement.GetProperty("rotation")[3].GetSingle(), 1e-5f);
        Assert.Equal(2.5f, addDoc.RootElement.GetProperty("scale").GetSingle(), 1e-5f);

        CommandResultEnvelope listRes = await harness.SubmitAsync(
            "cmd-char-list",
            CharacterCommandHandler.ListCommand,
            "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.CharacterRead));

        Assert.True(listRes.Succeeded, listRes.Error?.ToString());
        // Read-only query must not advance revision or emit event.
        Assert.Equal(1, listRes.Revision!.Value.Revision);
        Assert.Equal(1, harness.Coordinator.EventStream.LatestSequence);

        using JsonDocument listDoc = JsonDocument.Parse(listRes.ResultJson!);
        JsonElement models = listDoc.RootElement.GetProperty("models");
        Assert.Equal(1, models.GetArrayLength());
        JsonElement m = models[0];
        Assert.Equal(addedId, m.GetProperty("objectId").GetGuid());
        Assert.Equal("HeroUnit", m.GetProperty("name").GetString());
        Assert.Equal("Character", m.GetProperty("role").GetString());
        Assert.Equal(4, m.GetProperty("boneCount").GetInt32());
        Assert.Equal(1, m.GetProperty("morphCount").GetInt32());
        Assert.Equal(1, m.GetProperty("materialCount").GetInt32());
        Assert.Equal(1.5f, m.GetProperty("position")[0].GetSingle(), 1e-5f);
        Assert.Equal(2.25f, m.GetProperty("position")[1].GetSingle(), 1e-5f);
        Assert.Equal(-3.5f, m.GetProperty("position")[2].GetSingle(), 1e-5f);
        Assert.Equal(0f, m.GetProperty("rotation")[0].GetSingle(), 1e-5f);
        Assert.Equal(halfSqrt2, m.GetProperty("rotation")[1].GetSingle(), 1e-5f);
        Assert.Equal(0f, m.GetProperty("rotation")[2].GetSingle(), 1e-5f);
        Assert.Equal(halfSqrt2, m.GetProperty("rotation")[3].GetSingle(), 1e-5f);
        Assert.Equal(2.5f, m.GetProperty("scale").GetSingle(), 1e-5f);

        // Final observable check on live workspace session + Undo restoration.
        EditableSceneObject liveObj = Assert.Single(harness.Workspace.Session!.Objects);
        Assert.Equal(addedId, liveObj.Id);
        Assert.Equal(new Vector3(1.5f, 2.25f, -3.5f), liveObj.Position);
        Assert.Equal(2.5f, liveObj.Scale, 1e-5f);
        Assert.True(harness.Workspace.Undo());
        Assert.Null(harness.Workspace.Session);
        Assert.True(harness.Workspace.Redo());
        Assert.Equal(addedId, Assert.Single(harness.Workspace.Session!.Objects).Id);
    }

    [Fact]
    public async Task Character_Transform_NormalizesQuaternionAndAppliesExactValues()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("transform.pmx"));

        // Unnormalized quaternion (0, 3, 0, 4) has norm 5 -> exact normalized (0, 0.6, 0, 0.8).
        CommandResultEnvelope res = await harness.SubmitAsync(
            "cmd-char-xform",
            CharacterCommandHandler.TransformCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                position = new[] { 4f, -2f, 6f },
                rotation = new[] { 0f, 3f, 0f, 4f },
                scale = 0.75f
            }));

        Assert.True(res.Succeeded, res.Error?.ToString());
        WorkspaceSnapshot snap = await harness.CaptureSnapshotAsync();
        ModelSnapshot model = Assert.Single(snap.Scene.Models);
        Assert.Equal(new Vector3(4f, -2f, 6f), model.Position);
        Assert.Equal(0f, model.Rotation.X, 1e-5f);
        Assert.Equal(0.6f, model.Rotation.Y, 1e-5f);
        Assert.Equal(0f, model.Rotation.Z, 1e-5f);
        Assert.Equal(0.8f, model.Rotation.W, 1e-5f);
        Assert.Equal(0.75f, model.Scale, 1e-5f);

        // Partial transform update omitting rotation and scale must preserve stored rotation/scale
        // and return exact persisted values in ResultJson.
        CommandResultEnvelope posOnlyRes = await harness.SubmitAsync(
            "cmd-char-xform-pos-only",
            CharacterCommandHandler.TransformCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                position = new[] { -1f, 3.5f, 2f }
            }));
        Assert.True(posOnlyRes.Succeeded, posOnlyRes.Error?.ToString());
        using (JsonDocument posOnlyDoc = JsonDocument.Parse(posOnlyRes.ResultJson!))
        {
            Assert.Equal(-1f, posOnlyDoc.RootElement.GetProperty("position")[0].GetSingle(), 1e-5f);
            Assert.Equal(3.5f, posOnlyDoc.RootElement.GetProperty("position")[1].GetSingle(), 1e-5f);
            Assert.Equal(2f, posOnlyDoc.RootElement.GetProperty("position")[2].GetSingle(), 1e-5f);
            Assert.Equal(0.6f, posOnlyDoc.RootElement.GetProperty("rotation")[1].GetSingle(), 1e-5f);
            Assert.Equal(0.8f, posOnlyDoc.RootElement.GetProperty("rotation")[3].GetSingle(), 1e-5f);
            Assert.Equal(0.75f, posOnlyDoc.RootElement.GetProperty("scale").GetSingle(), 1e-5f);
        }

        ModelSnapshot afterPosOnly = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models);
        Assert.Equal(new Vector3(-1f, 3.5f, 2f), afterPosOnly.Position);
        Assert.Equal(0f, afterPosOnly.Rotation.X, 1e-5f);
        Assert.Equal(0.6f, afterPosOnly.Rotation.Y, 1e-5f);
        Assert.Equal(0f, afterPosOnly.Rotation.Z, 1e-5f);
        Assert.Equal(0.8f, afterPosOnly.Rotation.W, 1e-5f);
        Assert.Equal(0.75f, afterPosOnly.Scale, 1e-5f);
    }

    [Fact]
    public async Task Character_Rename_UpdatesModelNameInWorkspace()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("orig.pmx"));

        CommandResultEnvelope res = await harness.SubmitAsync(
            "cmd-char-rename",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "YukioriLead" }));

        Assert.True(res.Succeeded, res.Error?.ToString());
        WorkspaceSnapshot snap = await harness.CaptureSnapshotAsync();
        Assert.Equal("YukioriLead", Assert.Single(snap.Scene.Models).Name);
    }

    [Fact]
    public async Task Character_Visibility_TogglesModelVisibility()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("vis.pmx"));

        CommandResultEnvelope hideRes = await harness.SubmitAsync(
            "cmd-char-hide",
            CharacterCommandHandler.VisibilityCommand,
            JsonSerializer.Serialize(new { objectId = modelId, visible = false }));
        Assert.True(hideRes.Succeeded, hideRes.Error?.ToString());
        Assert.False(Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Visible);

        CommandResultEnvelope showRes = await harness.SubmitAsync(
            "cmd-char-show",
            CharacterCommandHandler.VisibilityCommand,
            JsonSerializer.Serialize(new { objectId = modelId, visible = true }));
        Assert.True(showRes.Succeeded, showRes.Error?.ToString());
        Assert.True(Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Visible);
    }

    [Fact]
    public async Task Character_Purpose_UpdatesRoleAndIndoorFlag()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("stage.pmx"));

        CommandResultEnvelope res = await harness.SubmitAsync(
            "cmd-char-purpose",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                role = "Environment",
                environmentIndoor = true
            }));

        Assert.True(res.Succeeded, res.Error?.ToString());
        using (JsonDocument resDoc = JsonDocument.Parse(res.ResultJson!))
        {
            Assert.Equal("Environment", resDoc.RootElement.GetProperty("role").GetString());
            Assert.True(resDoc.RootElement.GetProperty("environmentIndoor").GetBoolean());
        }

        ModelSnapshot model = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models);
        Assert.Equal(WorkspaceModelRole.Environment, model.Role);
        Assert.True(model.EnvironmentIndoor);

        // Omitting environmentIndoor while keeping role == Environment MUST preserve the stored
        // environmentIndoor value in both staged workspace state and command receipt.
        CommandResultEnvelope envKeepRes = await harness.SubmitAsync(
            "cmd-char-purpose-env-keep-true",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                role = "Environment"
            }));
        Assert.True(envKeepRes.Succeeded, envKeepRes.Error?.ToString());
        using (JsonDocument envKeepDoc = JsonDocument.Parse(envKeepRes.ResultJson!))
        {
            Assert.Equal("Environment", envKeepDoc.RootElement.GetProperty("role").GetString());
            Assert.True(envKeepDoc.RootElement.GetProperty("environmentIndoor").GetBoolean());
        }

        ModelSnapshot afterEnvKeep = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models);
        Assert.Equal(WorkspaceModelRole.Environment, afterEnvKeep.Role);
        Assert.True(afterEnvKeep.EnvironmentIndoor);

        // Explicitly overriding environmentIndoor to false updates storage and subsequent omitted Environment updates preserve false.
        CommandResultEnvelope envFalseRes = await harness.SubmitAsync(
            "cmd-char-purpose-env-false",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                role = "Environment",
                environmentIndoor = false
            }));
        Assert.True(envFalseRes.Succeeded, envFalseRes.Error?.ToString());
        using (JsonDocument envFalseDoc = JsonDocument.Parse(envFalseRes.ResultJson!))
            Assert.False(envFalseDoc.RootElement.GetProperty("environmentIndoor").GetBoolean());

        CommandResultEnvelope envKeepFalseRes = await harness.SubmitAsync(
            "cmd-char-purpose-env-keep-false",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                role = "Environment"
            }));
        Assert.True(envKeepFalseRes.Succeeded, envKeepFalseRes.Error?.ToString());
        using (JsonDocument envKeepFalseDoc = JsonDocument.Parse(envKeepFalseRes.ResultJson!))
            Assert.False(envKeepFalseDoc.RootElement.GetProperty("environmentIndoor").GetBoolean());
        Assert.False(Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).EnvironmentIndoor);

        // Reject explicit environmentIndoor on non-Environment roles as InvalidPayload.
        CommandResultEnvelope invalidPropIndoor = await harness.SubmitAsync(
            "cmd-char-purpose-invalid-indoor",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                role = "Prop",
                environmentIndoor = true
            }));
        Assert.False(invalidPropIndoor.Succeeded);
        Assert.Equal(CommandErrorCode.InvalidPayload, invalidPropIndoor.Error!.Code);

        // Switching to a non-Environment role clears environmentIndoor in storage and reports null (omitted) in receipt.
        CommandResultEnvelope roleOnlyRes = await harness.SubmitAsync(
            "cmd-char-purpose-role-only",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                role = "Prop"
            }));
        Assert.True(roleOnlyRes.Succeeded, roleOnlyRes.Error?.ToString());
        using (JsonDocument roleOnlyDoc = JsonDocument.Parse(roleOnlyRes.ResultJson!))
        {
            Assert.Equal("Prop", roleOnlyDoc.RootElement.GetProperty("role").GetString());
            Assert.False(roleOnlyDoc.RootElement.TryGetProperty("environmentIndoor", out _));
        }

        ModelSnapshot afterProp = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models);
        Assert.Equal(WorkspaceModelRole.Prop, afterProp.Role);
        Assert.Null(afterProp.EnvironmentIndoor);
    }

    [Fact]
    public async Task Character_Purpose_PreservesPhysicalStageAndAutomaticExportAaWithAtomicUndoRedo()
    {
        using var harness = CreateHarness();
        Guid heroId = await harness.AddModelAsync(WriteRiggedPmx("hero.pmx"));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        string stagePath = WriteRiggedPmx("physical-stage.pmx");
        var stageAsset = EditorProjectWorkspace.LoadModelAssetWithLimits(stagePath, harness.Workspace.Preferences.PmxMaxBytes, Ct);
        Guid stageId = harness.Workspace.AddModel(
            stagePath,
            stageAsset,
            new EditorModelImportOptions(new ModelPurpose(ModelRole.Environment, PhysicalStage: true)));

        // Baseline: PhysicalStage is active and forces 3F automatic export AA off to avoid MSAA/path-tracing conflict.
        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session!.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));
        EditableSceneObject stageObj = harness.Workspace.Session.Objects.Single(o => o.Id == stageId);
        Assert.All(SceneModelShadingPolicy.Apply(stageObj.Source, harness.Workspace.Session.GetModelPurpose(stageId)).Materials,
            flags => Assert.True(flags.PhysicalStage));

        // Re-applying role == Environment without environmentIndoor MUST preserve PhysicalStage and 3F AutomaticExportAa.
        CommandResultEnvelope keepStageRes = await harness.SubmitAsync(
            "cmd-purpose-keep-physical-stage",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = stageId,
                role = "Environment"
            }));
        Assert.True(keepStageRes.Succeeded, keepStageRes.Error?.ToString());
        using (JsonDocument keepDoc = JsonDocument.Parse(keepStageRes.ResultJson!))
        {
            Assert.Equal("Environment", keepDoc.RootElement.GetProperty("role").GetString());
            Assert.False(keepDoc.RootElement.TryGetProperty("environmentIndoor", out _));
        }

        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));
        Assert.All(SceneModelShadingPolicy.Apply(stageObj.Source, harness.Workspace.Session.GetModelPurpose(stageId)).Materials,
            flags => Assert.True(flags.PhysicalStage));

        // Explicit legacy indoor choice replaces PhysicalStage per policy, and single-step Undo/Redo restores/reapplies it atomically.
        CommandResultEnvelope indoorRes = await harness.SubmitAsync(
            "cmd-purpose-explicit-indoor",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = stageId,
                role = "Environment",
                environmentIndoor = true
            }));
        Assert.True(indoorRes.Succeeded, indoorRes.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Environment, true, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        CommandResultEnvelope undoIndoorRes = await harness.SubmitAsync("cmd-purpose-undo-indoor", SceneCommandHandler.UndoCommand, "{}");
        Assert.True(undoIndoorRes.Succeeded, undoIndoorRes.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        CommandResultEnvelope redoIndoorRes = await harness.SubmitAsync("cmd-purpose-redo-indoor", SceneCommandHandler.RedoCommand, "{}");
        Assert.True(redoIndoorRes.Succeeded, redoIndoorRes.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Environment, true, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        // Restore PhysicalStage, then switch to Prop and verify atomic Undo/Redo restores PhysicalStage and AutomaticExportAa.
        CommandResultEnvelope undoBackToStage = await harness.SubmitAsync("cmd-purpose-undo-back", SceneCommandHandler.UndoCommand, "{}");
        Assert.True(undoBackToStage.Succeeded, undoBackToStage.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        CommandResultEnvelope propRes = await harness.SubmitAsync(
            "cmd-purpose-to-prop",
            CharacterCommandHandler.PurposeCommand,
            JsonSerializer.Serialize(new
            {
                objectId = stageId,
                role = "Prop"
            }));
        Assert.True(propRes.Succeeded, propRes.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Prop, null, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        CommandResultEnvelope undoPropRes = await harness.SubmitAsync("cmd-purpose-undo-prop", SceneCommandHandler.UndoCommand, "{}");
        Assert.True(undoPropRes.Succeeded, undoPropRes.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        CommandResultEnvelope redoPropRes = await harness.SubmitAsync("cmd-purpose-redo-prop", SceneCommandHandler.RedoCommand, "{}");
        Assert.True(redoPropRes.Succeeded, redoPropRes.Error?.ToString());
        Assert.Equal(new ModelPurpose(ModelRole.Prop, null, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        // Hero role remains untouched throughout.
        Assert.Equal(new ModelPurpose(ModelRole.Character, null, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(heroId));
    }

    [Fact]
    public async Task DirectWorkspaceTransaction_SetModelPurpose_PreservesPhysicalStageUnlessExplicitlyReplaced()
    {
        using var harness = CreateHarness();
        _ = await harness.AddModelAsync(WriteRiggedPmx("tx-hero.pmx"));
        string stagePath = WriteRiggedPmx("tx-stage.pmx");
        var stageAsset = EditorProjectWorkspace.LoadModelAssetWithLimits(stagePath, harness.Workspace.Preferences.PmxMaxBytes, Ct);
        Guid stageId = harness.Workspace.AddModel(
            stagePath,
            stageAsset,
            new EditorModelImportOptions(new ModelPurpose(ModelRole.Environment, PhysicalStage: true)));

        IWorkspaceService ws = harness.Host.CreateScopedWorkspaceService(
            "direct-plugin",
            new HashSet<string>(StringComparer.Ordinal)
            {
                PluginCapabilities.WorkspaceRead,
                PluginCapabilities.WorkspaceScene
            });

        WorkspaceEditResult keepResult = await ws.EditAsync(
            "Keep physical stage",
            tx =>
            {
                tx.SetModelPurpose(stageId, WorkspaceModelRole.Environment, environmentIndoor: null);
                return ValueTask.CompletedTask;
            },
            Ct);
        Assert.True(keepResult.Succeeded, keepResult.ErrorMessage);
        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session!.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        WorkspaceEditResult propResult = await ws.EditAsync(
            "Switch physical stage to prop",
            tx =>
            {
                tx.SetModelPurpose(stageId, WorkspaceModelRole.Prop, environmentIndoor: null);
                return ValueTask.CompletedTask;
            },
            Ct);
        Assert.True(propResult.Succeeded, propResult.ErrorMessage);
        Assert.Equal(new ModelPurpose(ModelRole.Prop, null, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));

        Assert.True(harness.Workspace.Undo());
        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));
        Assert.True(harness.Workspace.Redo());
        Assert.Equal(new ModelPurpose(ModelRole.Prop, null, PhysicalStage: false), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Msaa4X, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));
    }

    [Fact]
    public async Task SixDomains_PartialUpdates_PreservePhysicalStageAndAutoGeneratedLightMetadata()
    {
        using var harness = CreateHarness();
        Guid heroId = await harness.AddModelAsync(WriteRiggedPmx("sweep-hero.pmx"));
        string stagePath = WriteRiggedPmx("sweep-stage.pmx");
        var stageAsset = EditorProjectWorkspace.LoadModelAssetWithLimits(stagePath, harness.Workspace.Preferences.PmxMaxBytes, Ct);
        Guid stageId = harness.Workspace.AddModel(
            stagePath,
            stageAsset,
            new EditorModelImportOptions(new ModelPurpose(ModelRole.Environment, PhysicalStage: true)));

        Guid stageLightId = Guid.NewGuid();
        var autoLight = new NativeSceneLight(
            stageLightId,
            "AutoOverhead",
            SceneLightKind.Area,
            new Vector3(0f, 12f, 0f),
            Quaternion.Identity,
            new Vector3(1f, 0.95f, 0.9f),
            Intensity: 2.0f,
            Range: 25f,
            Enabled: true,
            CastShadows: true,
            Parent: new SceneLightParent(heroId, 0),
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]),
            AreaSize: new Vector2(3f, 2f),
            AimDistance: 6f,
            IsAutoGeneratedPhysicalStage: true);
        harness.Workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot([autoLight]), stageLightId));

        // 1. lighting.native.update must preserve IsAutoGeneratedPhysicalStage, AreaSize, AimDistance, Parent, and Receivers.
        CommandResultEnvelope lightUpd = await harness.SubmitAsync(
            "cmd-sweep-light-upd",
            LightingCommandHandler.NativeUpdateCommand,
            JsonSerializer.Serialize(new { lightId = stageLightId, intensity = 3.5f }));
        Assert.True(lightUpd.Succeeded, lightUpd.Error?.ToString());

        NativeSceneLight updatedLight = harness.Workspace.Session!.Lighting.Lights.Single(l => l.Id == stageLightId);
        Assert.Equal(3.5f, updatedLight.Intensity, 1e-5f);
        Assert.True(updatedLight.IsAutoGeneratedPhysicalStage);
        Assert.Equal(SceneLightKind.Area, updatedLight.Kind);
        Assert.Equal(new Vector2(3f, 2f), updatedLight.AreaSize);
        Assert.Equal(6f, updatedLight.AimDistance);
        Assert.Equal(new SceneLightParent(heroId, 0), updatedLight.Parent);
        Assert.NotNull(updatedLight.Receivers);
        Assert.Equal(SceneLightReceiverMode.StageAndCharacters, updatedLight.Receivers!.Mode);
        Assert.Equal([stageId], updatedLight.Receivers.ObjectIds);

        CommandResultEnvelope undoLight = await harness.SubmitAsync("cmd-sweep-light-undo", SceneCommandHandler.UndoCommand, "{}");
        Assert.True(undoLight.Succeeded, undoLight.Error?.ToString());
        NativeSceneLight undoneLight = harness.Workspace.Session.Lighting.Lights.Single(l => l.Id == stageLightId);
        Assert.Equal(2.0f, undoneLight.Intensity, 1e-5f);
        Assert.True(undoneLight.IsAutoGeneratedPhysicalStage);

        CommandResultEnvelope redoLight = await harness.SubmitAsync("cmd-sweep-light-redo", SceneCommandHandler.RedoCommand, "{}");
        Assert.True(redoLight.Succeeded, redoLight.Error?.ToString());
        Assert.Equal(3.5f, harness.Workspace.Session.Lighting.Lights.Single(l => l.Id == stageLightId).Intensity, 1e-5f);

        // 2. character.rename / character.transform / character.visibility on the PhysicalStage preserve PhysicalStage & AutomaticExportAa.
        Assert.True((await harness.SubmitAsync("cmd-sweep-rename", CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = stageId, name = "HallStage" }))).Succeeded);
        Assert.True((await harness.SubmitAsync("cmd-sweep-xform", CharacterCommandHandler.TransformCommand,
            JsonSerializer.Serialize(new { objectId = stageId, position = new[] { 1f, 0f, -2f } }))).Succeeded);
        Assert.True((await harness.SubmitAsync("cmd-sweep-vis", CharacterCommandHandler.VisibilityCommand,
            JsonSerializer.Serialize(new { objectId = stageId, visible = false }))).Succeeded);

        // 3. motion.flags.set and scene.settings.update preserve unrelated flags and PhysicalStage / AutomaticExportAa.
        ProjectPhysicsBackend? initialDefaultRigid = harness.Workspace.Session.Settings.Physics.DefaultRigidBackend;
        Assert.True((await harness.SubmitAsync("cmd-sweep-flags", MotionCommandHandler.FlagsSetCommand,
            JsonSerializer.Serialize(new { objectId = heroId, physicsEnabled = false }))).Succeeded);
        Assert.True((await harness.SubmitAsync("cmd-sweep-settings", SceneCommandHandler.SettingsUpdateCommand,
            JsonSerializer.Serialize(new { outlineEnabled = false }))).Succeeded);

        Assert.Equal(new ModelPurpose(ModelRole.Environment, null, PhysicalStage: true), harness.Workspace.Session.GetModelPurpose(stageId));
        Assert.Equal(FrameAntialiasing.Off, EditorRenderEngineOptions.AutomaticExportAa(harness.Workspace));
        Assert.Equal(initialDefaultRigid, harness.Workspace.Session.Settings.Physics.DefaultRigidBackend);
        ModelSnapshot heroSnap = (await harness.CaptureSnapshotAsync()).Scene.Models.Single(m => m.ObjectId == heroId);
        Assert.True(heroSnap.IkEnabled);
        Assert.True(heroSnap.MorphsEnabled);
        Assert.False(heroSnap.PhysicsEnabled);
    }

    [Fact]
    public async Task Character_Remove_RemovesModelFromWorkspace()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("rm.pmx"));

        CommandResultEnvelope res = await harness.SubmitAsync(
            "cmd-char-remove",
            CharacterCommandHandler.RemoveCommand,
            JsonSerializer.Serialize(new { objectId = modelId }));

        Assert.True(res.Succeeded, res.Error?.ToString());
        WorkspaceSnapshot snap = await harness.CaptureSnapshotAsync();
        Assert.False(snap.HasProject);
        Assert.Empty(snap.Scene.Models);
    }

    // ==================== Domain 2: Motion ====================

    [Fact]
    public async Task Motion_BoneSetGetAndRemove_PersistsAndDeletesExactKeyframes()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("motion.pmx"));

        CommandResultEnvelope setRes = await harness.SubmitAsync(
            "cmd-motion-bone-set",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new object[]
                {
                    new { boneName = "root", frame = 0u, translation = new[] { 0f, 0f, 0f } },
                    new { boneName = "root", frame = 30u, translation = new[] { 1.25f, 2.5f, -0.75f }, rotation = new[] { 0f, 3f, 0f, 4f } }
                }
            }));

        Assert.True(setRes.Succeeded, setRes.Error?.ToString());
        long revAfterSet = setRes.Revision!.Value.Revision;

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-motion-get-1",
            MotionCommandHandler.GetCommand,
            JsonSerializer.Serialize(new { objectId = modelId }),
            scopes: CommandScopeSet.Of(CommandDomainScopes.MotionRead));

        Assert.True(getRes.Succeeded, getRes.Error?.ToString());
        Assert.Equal(revAfterSet, getRes.Revision!.Value.Revision);
        using (JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("boneKeyframeCount").GetInt32());
            JsonElement kf30 = doc.RootElement.GetProperty("boneKeyframes")[1];
            Assert.Equal(30u, kf30.GetProperty("frame").GetUInt32());
            Assert.Equal(1.25f, kf30.GetProperty("translation")[0].GetSingle(), 1e-5f);
            Assert.Equal(2.5f, kf30.GetProperty("translation")[1].GetSingle(), 1e-5f);
            Assert.Equal(-0.75f, kf30.GetProperty("translation")[2].GetSingle(), 1e-5f);
            Assert.Equal(0.6f, kf30.GetProperty("rotation")[1].GetSingle(), 1e-5f);
            Assert.Equal(0.8f, kf30.GetProperty("rotation")[3].GetSingle(), 1e-5f);
        }

        CommandResultEnvelope rmRes = await harness.SubmitAsync(
            "cmd-motion-bone-rm",
            MotionCommandHandler.BoneRemoveCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                boneName = "root",
                frames = new[] { 30u }
            }));
        Assert.True(rmRes.Succeeded, rmRes.Error?.ToString());
        using (JsonDocument rmDoc = JsonDocument.Parse(rmRes.ResultJson!))
            Assert.Equal(1, rmDoc.RootElement.GetProperty("removedCount").GetInt32());

        // Final observable check: seek to frame 30 and verify evaluated bone pose returned to frame-0 pose,
        // then Undo restores frame 30 and re-seeking evaluates the exact translation (1.25, 2.5, -0.75).
        await harness.SubmitAsync("cmd-motion-seek-30-after-rm", MotionCommandHandler.SeekCommand,
            JsonSerializer.Serialize(new { frame = 30d, runPhysicsPreRoll = false }));
        BoneSnapshot rootAfterRm = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Bones.Single(b => b.Name == "root");
        Assert.Equal(0f, rootAfterRm.CurrentTranslation.X, 1e-4f);
        Assert.Equal(0f, rootAfterRm.CurrentTranslation.Y, 1e-4f);
        Assert.Equal(0f, rootAfterRm.CurrentTranslation.Z, 1e-4f);

        CommandResultEnvelope getAfterRm = await harness.SubmitAsync(
            "cmd-motion-get-2",
            MotionCommandHandler.GetCommand,
            JsonSerializer.Serialize(new { objectId = modelId }),
            scopes: CommandScopeSet.Of(CommandDomainScopes.MotionRead));
        using (JsonDocument doc = JsonDocument.Parse(getAfterRm.ResultJson!))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("boneKeyframeCount").GetInt32());
            Assert.Equal(0u, doc.RootElement.GetProperty("boneKeyframes")[0].GetProperty("frame").GetUInt32());
        }

        Assert.True(harness.Workspace.Undo());
        await harness.SubmitAsync("cmd-motion-seek-30-after-undo", MotionCommandHandler.SeekCommand,
            JsonSerializer.Serialize(new { frame = 30d, runPhysicsPreRoll = false }));
        BoneSnapshot rootAfterUndo = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Bones.Single(b => b.Name == "root");
        Assert.Equal(1.25f, rootAfterUndo.CurrentTranslation.X, 1e-4f);
        Assert.Equal(2.5f, rootAfterUndo.CurrentTranslation.Y, 1e-4f);
        Assert.Equal(-0.75f, rootAfterUndo.CurrentTranslation.Z, 1e-4f);
    }

    [Fact]
    public async Task Motion_MorphSetAndRemove_UpdatesExactWeight()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("morph.pmx"));

        CommandResultEnvelope setRes = await harness.SubmitAsync(
            "cmd-morph-set",
            MotionCommandHandler.MorphSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new[] { new { morphName = "smile", frame = 15u, weight = 0.625f } }
            }));
        Assert.True(setRes.Succeeded, setRes.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-morph-get",
            MotionCommandHandler.GetCommand,
            JsonSerializer.Serialize(new { objectId = modelId }));
        using (JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("morphKeyframeCount").GetInt32());
            JsonElement mk = doc.RootElement.GetProperty("morphKeyframes")[0];
            Assert.Equal("smile", mk.GetProperty("morphName").GetString());
            Assert.Equal(15u, mk.GetProperty("frame").GetUInt32());
            Assert.Equal(0.625f, mk.GetProperty("weight").GetSingle(), 1e-5f);
        }

        // Final observable check: seeking to frame 15 evaluates exact morph weight 0.625.
        await harness.SubmitAsync("cmd-morph-seek-15", MotionCommandHandler.SeekCommand,
            JsonSerializer.Serialize(new { frame = 15d, runPhysicsPreRoll = false }));
        MorphSnapshot morphAt15 = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Morphs.Single(m => m.Name == "smile");
        Assert.Equal(0.625f, morphAt15.CurrentWeight, 1e-4f);

        CommandResultEnvelope rmRes = await harness.SubmitAsync(
            "cmd-morph-rm",
            MotionCommandHandler.MorphRemoveCommand,
            JsonSerializer.Serialize(new { objectId = modelId, morphName = "smile", frames = new[] { 15u } }));
        Assert.True(rmRes.Succeeded, rmRes.Error?.ToString());
        using (JsonDocument rmDoc = JsonDocument.Parse(rmRes.ResultJson!))
            Assert.Equal(1, rmDoc.RootElement.GetProperty("removedCount").GetInt32());

        CommandResultEnvelope getAfter = await harness.SubmitAsync(
            "cmd-morph-get-2",
            MotionCommandHandler.GetCommand,
            JsonSerializer.Serialize(new { objectId = modelId }));
        using (JsonDocument doc = JsonDocument.Parse(getAfter.ResultJson!))
            Assert.Equal(0, doc.RootElement.GetProperty("morphKeyframeCount").GetInt32());
        Assert.Equal(0f, Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Morphs.Single(m => m.Name == "smile").CurrentWeight, 1e-4f);
    }

    [Fact]
    public async Task Motion_BoneAndMorphRemove_WithDuplicateFrames_ReportsActualRemovedCountAndUndoRestores()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("dup-rm.pmx"));

        await harness.SubmitAsync(
            "cmd-dup-bone-set",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new object[]
                {
                    new { boneName = "root", frame = 0u, translation = new[] { 0f, 0f, 0f } },
                    new { boneName = "root", frame = 30u, translation = new[] { 3f, 0f, 0f } }
                }
            }));

        CommandResultEnvelope boneRm = await harness.SubmitAsync(
            "cmd-dup-bone-rm",
            MotionCommandHandler.BoneRemoveCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                boneName = "root",
                frames = new[] { 30u, 30u, 30u }
            }));
        Assert.True(boneRm.Succeeded, boneRm.Error?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(boneRm.ResultJson!))
            Assert.Equal(1, doc.RootElement.GetProperty("removedCount").GetInt32());

        WorkspaceSnapshot snapAfterBoneRm = await harness.CaptureSnapshotAsync();
        Assert.Equal(1, Assert.Single(snapAfterBoneRm.Scene.Models).Bones.Single(b => b.Name == "root").KeyframeCount);
        Assert.True(harness.Workspace.Undo());
        WorkspaceSnapshot snapAfterBoneUndo = await harness.CaptureSnapshotAsync();
        Assert.Equal(2, Assert.Single(snapAfterBoneUndo.Scene.Models).Bones.Single(b => b.Name == "root").KeyframeCount);

        await harness.SubmitAsync(
            "cmd-dup-morph-set",
            MotionCommandHandler.MorphSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new object[]
                {
                    new { morphName = "smile", frame = 10u, weight = 0.25f },
                    new { morphName = "smile", frame = 20u, weight = 0.75f }
                }
            }));

        CommandResultEnvelope morphRm = await harness.SubmitAsync(
            "cmd-dup-morph-rm",
            MotionCommandHandler.MorphRemoveCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                morphName = "smile",
                frames = new[] { 10u, 20u, 10u, 20u }
            }));
        Assert.True(morphRm.Succeeded, morphRm.Error?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(morphRm.ResultJson!))
            Assert.Equal(2, doc.RootElement.GetProperty("removedCount").GetInt32());

        WorkspaceSnapshot snapAfterMorphRm = await harness.CaptureSnapshotAsync();
        Assert.Equal(0, Assert.Single(snapAfterMorphRm.Scene.Models).Morphs.Single(m => m.Name == "smile").KeyframeCount);
        Assert.True(harness.Workspace.Undo());
        WorkspaceSnapshot snapAfterMorphUndo = await harness.CaptureSnapshotAsync();
        Assert.Equal(2, Assert.Single(snapAfterMorphUndo.Scene.Models).Morphs.Single(m => m.Name == "smile").KeyframeCount);
    }

    [Fact]
    public async Task Motion_IkSet_RegistersVisibilityAndSwitches()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("ik.pmx"));

        CommandResultEnvelope res = await harness.SubmitAsync(
            "cmd-ik-set",
            MotionCommandHandler.IkSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                frame = 12u,
                visible = true,
                switches = new Dictionary<string, bool> { ["ik_leg"] = false }
            }));
        Assert.True(res.Succeeded, res.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-ik-get",
            MotionCommandHandler.GetCommand,
            JsonSerializer.Serialize(new { objectId = modelId }));
        using JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!);
        Assert.Equal(1, doc.RootElement.GetProperty("ikKeyframeCount").GetInt32());
        JsonElement ik = doc.RootElement.GetProperty("ikKeyframes")[0];
        Assert.Equal(12u, ik.GetProperty("frame").GetUInt32());
        Assert.True(ik.GetProperty("visible").GetBoolean());
        Assert.False(ik.GetProperty("switches").GetProperty("ik_leg").GetBoolean());
    }

    [Fact]
    public async Task Motion_FlagsSet_UpdatesIkMorphAndPhysicsFlags()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("flags.pmx"));

        CommandResultEnvelope res = await harness.SubmitAsync(
            "cmd-flags-set",
            MotionCommandHandler.FlagsSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                ikEnabled = false,
                morphsEnabled = false,
                physicsEnabled = false
            }));

        Assert.True(res.Succeeded, res.Error?.ToString());
        using (JsonDocument resDoc = JsonDocument.Parse(res.ResultJson!))
        {
            Assert.False(resDoc.RootElement.GetProperty("ikEnabled").GetBoolean());
            Assert.False(resDoc.RootElement.GetProperty("morphsEnabled").GetBoolean());
            Assert.False(resDoc.RootElement.GetProperty("physicsEnabled").GetBoolean());
        }

        ModelSnapshot model = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models);
        Assert.False(model.IkEnabled);
        Assert.False(model.MorphsEnabled);
        Assert.False(model.PhysicsEnabled);

        // Partial single-flag update must return accurate merged values in ResultJson and workspace.
        CommandResultEnvelope partialRes = await harness.SubmitAsync(
            "cmd-flags-partial",
            MotionCommandHandler.FlagsSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                physicsEnabled = true
            }));
        Assert.True(partialRes.Succeeded, partialRes.Error?.ToString());
        using (JsonDocument partialDoc = JsonDocument.Parse(partialRes.ResultJson!))
        {
            Assert.False(partialDoc.RootElement.GetProperty("ikEnabled").GetBoolean());
            Assert.False(partialDoc.RootElement.GetProperty("morphsEnabled").GetBoolean());
            Assert.True(partialDoc.RootElement.GetProperty("physicsEnabled").GetBoolean());
        }

        ModelSnapshot partialModel = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models);
        Assert.False(partialModel.IkEnabled);
        Assert.False(partialModel.MorphsEnabled);
        Assert.True(partialModel.PhysicsEnabled);
    }

    [Fact]
    public async Task Motion_Seek_UpdatesPlaybackFrameToExactFlooredFrame()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("seek.pmx"));

        CommandResultEnvelope boneRes = await harness.SubmitAsync(
            "cmd-seek-bone",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new[] { new { boneName = "root", frame = 60u, translation = new[] { 1f, 0f, 0f } } }
            }));
        Assert.True(boneRes.Succeeded, boneRes.Error?.ToString());

        CommandResultEnvelope seekRes = await harness.SubmitAsync(
            "cmd-seek-24",
            MotionCommandHandler.SeekCommand,
            JsonSerializer.Serialize(new { frame = 24.75, runPhysicsPreRoll = false }));
        Assert.True(seekRes.Succeeded, seekRes.Error?.ToString());

        using JsonDocument doc = JsonDocument.Parse(seekRes.ResultJson!);
        Assert.Equal(24d, doc.RootElement.GetProperty("currentFrame").GetDouble(), 1e-6);
        Assert.Equal(60u, doc.RootElement.GetProperty("durationFrames").GetUInt32());

        WorkspaceSnapshot afterSeek = await harness.CaptureSnapshotAsync();
        Assert.Equal(24d, afterSeek.Playback.CurrentFrame, 1e-6);
        Assert.Equal(60u, afterSeek.Playback.DurationFrames);
    }

    // ==================== Domain 3: Camera ====================

    [Fact]
    public async Task Camera_SetWithKeyframeAndGet_PersistsExactPoseAndKeyframeCount()
    {
        using var harness = CreateHarness();
        _ = await harness.AddModelAsync(WriteRiggedPmx("cam.pmx"));

        CameraSnapshot initialCamera = (await harness.CaptureSnapshotAsync()).Scene.Camera;
        var requestedLookAt = new Vector3(0f, 12.5f, 0f);
        var requestedAngle = new Vector3(0.1f, -0.25f, 0f);
        const float requestedDistance = -38.5f;
        const float requestedFov = 42f;
        var requestedViewOffset = new Vector2(0.25f, -0.5f);
        var requestedPmm = new PmmCameraPose(
            requestedLookAt,
            requestedAngle,
            requestedDistance,
            requestedFov,
            Perspective: true,
            ViewOffset: requestedViewOffset);
        var expectedFolded = requestedPmm.ToKeyframePose();
        var expectedSceneCam = requestedPmm.CreateCamera();
        Matrix4x4 expectedVp = expectedSceneCam.ViewProjection(1920, 1080);

        CommandResultEnvelope setRes = await harness.SubmitAsync(
            "cmd-cam-set",
            CameraCommandHandler.SetCommand,
            JsonSerializer.Serialize(new
            {
                lookAt = new[] { requestedLookAt.X, requestedLookAt.Y, requestedLookAt.Z },
                angleRadians = new[] { requestedAngle.X, requestedAngle.Y, requestedAngle.Z },
                distance = requestedDistance,
                fovDegrees = requestedFov,
                perspective = true,
                viewOffset = new[] { requestedViewOffset.X, requestedViewOffset.Y },
                registerKeyframe = true,
                frame = 10u
            }));
        Assert.True(setRes.Succeeded, setRes.Error?.ToString());
        long revAfterSet = setRes.Revision!.Value.Revision;
        using (JsonDocument setDoc = JsonDocument.Parse(setRes.ResultJson!))
        {
            Assert.Equal(expectedFolded.LookAt.X, setDoc.RootElement.GetProperty("lookAt")[0].GetSingle(), 1e-4f);
            Assert.Equal(expectedFolded.LookAt.Y, setDoc.RootElement.GetProperty("lookAt")[1].GetSingle(), 1e-4f);
            Assert.Equal(expectedFolded.LookAt.Z, setDoc.RootElement.GetProperty("lookAt")[2].GetSingle(), 1e-4f);
            Assert.Equal(0f, setDoc.RootElement.GetProperty("viewOffset")[0].GetSingle(), 1e-5f);
            Assert.Equal(0f, setDoc.RootElement.GetProperty("viewOffset")[1].GetSingle(), 1e-5f);
        }

        CommandResultEnvelope seekRes = await harness.SubmitAsync(
            "cmd-cam-seek",
            MotionCommandHandler.SeekCommand,
            JsonSerializer.Serialize(new { frame = 10d, runPhysicsPreRoll = false }));
        Assert.True(seekRes.Succeeded, seekRes.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-cam-get",
            CameraCommandHandler.GetCommand,
            "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.CameraRead));
        Assert.True(getRes.Succeeded, getRes.Error?.ToString());
        Assert.Equal(revAfterSet + 1, getRes.Revision!.Value.Revision);

        using JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!);
        Assert.Equal(expectedFolded.LookAt.X, doc.RootElement.GetProperty("lookAt")[0].GetSingle(), 1e-4f);
        Assert.Equal(expectedFolded.LookAt.Y, doc.RootElement.GetProperty("lookAt")[1].GetSingle(), 1e-4f);
        Assert.Equal(expectedFolded.LookAt.Z, doc.RootElement.GetProperty("lookAt")[2].GetSingle(), 1e-4f);
        Assert.Equal(0.1f, doc.RootElement.GetProperty("angleRadians")[0].GetSingle(), 1e-4f);
        Assert.Equal(-0.25f, doc.RootElement.GetProperty("angleRadians")[1].GetSingle(), 1e-4f);
        Assert.Equal(-38.5f, doc.RootElement.GetProperty("distance").GetSingle(), 1e-4f);
        Assert.Equal(42f, doc.RootElement.GetProperty("fovDegrees").GetSingle(), 1e-4f);
        Assert.True(doc.RootElement.GetProperty("perspective").GetBoolean());
        Assert.Equal(0f, doc.RootElement.GetProperty("viewOffset")[0].GetSingle(), 1e-5f);
        Assert.Equal(0f, doc.RootElement.GetProperty("viewOffset")[1].GetSingle(), 1e-5f);
        Assert.Equal(2, doc.RootElement.GetProperty("keyframeCount").GetInt32());

        // Final observable framing check: live evaluated SceneCamera Eye/Target/Up/ViewProjection matches requested ViewOffset pose.
        CameraSnapshot evaluatedCam = (await harness.CaptureSnapshotAsync()).Scene.Camera;
        var actualSceneCam = new PmmCameraPose(
            evaluatedCam.LookAt,
            evaluatedCam.AngleRadians,
            evaluatedCam.Distance,
            evaluatedCam.FovDegrees,
            evaluatedCam.Perspective,
            ViewOffset: evaluatedCam.ViewOffset).CreateCamera();
        Matrix4x4 actualVp = actualSceneCam.ViewProjection(1920, 1080);
        Assert.Equal(expectedSceneCam.Eye.X, actualSceneCam.Eye.X, 1e-4f);
        Assert.Equal(expectedSceneCam.Eye.Y, actualSceneCam.Eye.Y, 1e-4f);
        Assert.Equal(expectedSceneCam.Eye.Z, actualSceneCam.Eye.Z, 1e-4f);
        Assert.Equal(expectedSceneCam.Target.X, actualSceneCam.Target.X, 1e-4f);
        Assert.Equal(expectedSceneCam.Target.Y, actualSceneCam.Target.Y, 1e-4f);
        Assert.Equal(expectedSceneCam.Target.Z, actualSceneCam.Target.Z, 1e-4f);
        Assert.Equal(expectedVp.M11, actualVp.M11, 1e-4f);
        Assert.Equal(expectedVp.M41, actualVp.M41, 1e-4f);
        Assert.Equal(expectedVp.M42, actualVp.M42, 1e-4f);
        Assert.Equal(expectedVp.M43, actualVp.M43, 1e-4f);

        // Undo removes the registered camera keyframe and restores the initial framing.
        Assert.True(harness.Workspace.Undo());
        CameraSnapshot afterUndo = (await harness.CaptureSnapshotAsync()).Scene.Camera;
        Assert.Equal(initialCamera.LookAt.X, afterUndo.LookAt.X, 1e-4f);
        Assert.Equal(initialCamera.LookAt.Y, afterUndo.LookAt.Y, 1e-4f);
        Assert.Equal(initialCamera.LookAt.Z, afterUndo.LookAt.Z, 1e-4f);
        Assert.Single((await harness.Workspace.CaptureSceneTracksAsync(Ct)).CameraKeyframes);
    }

    [Fact]
    public async Task Camera_SetWithoutKeyframe_UpdatesDraftPoseWithoutAddingKeyframe()
    {
        using var harness = CreateHarness();
        _ = await harness.AddModelAsync(WriteRiggedPmx("cam-draft.pmx"));

        CommandResultEnvelope setRes = await harness.SubmitAsync(
            "cmd-cam-draft",
            CameraCommandHandler.SetCommand,
            JsonSerializer.Serialize(new
            {
                lookAt = new[] { 2f, 10f, -1f },
                angleRadians = new[] { 0f, 0.5f, 0f },
                distance = -30f,
                fovDegrees = 35f,
                perspective = false,
                viewOffset = new[] { 0.25f, -0.5f },
                registerKeyframe = false
            }));
        Assert.True(setRes.Succeeded, setRes.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-cam-draft-get",
            CameraCommandHandler.GetCommand,
            "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.CameraRead));
        Assert.True(getRes.Succeeded, getRes.Error?.ToString());

        using JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!);
        Assert.Equal(2f, doc.RootElement.GetProperty("lookAt")[0].GetSingle(), 1e-4f);
        Assert.Equal(35f, doc.RootElement.GetProperty("fovDegrees").GetSingle(), 1e-4f);
        Assert.False(doc.RootElement.GetProperty("perspective").GetBoolean());
        Assert.Equal(0.25f, doc.RootElement.GetProperty("viewOffset")[0].GetSingle(), 1e-4f);
        Assert.Equal(-0.5f, doc.RootElement.GetProperty("viewOffset")[1].GetSingle(), 1e-4f);
        Assert.Equal(1, doc.RootElement.GetProperty("keyframeCount").GetInt32());
    }

    [Fact]
    public async Task CameraAndLighting_RegisterKeyframeWithoutExplicitFrame_ReportsEffectiveCurrentFrame()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("kf-frame-receipt.pmx"));

        CommandResultEnvelope boneRes = await harness.SubmitAsync(
            "cmd-kf-dur",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new[] { new { boneName = "root", frame = 30u, translation = new[] { 0f, 0f, 0f } } }
            }));
        Assert.True(boneRes.Succeeded, boneRes.Error?.ToString());

        CommandResultEnvelope seekRes = await harness.SubmitAsync(
            "cmd-kf-seek-12",
            MotionCommandHandler.SeekCommand,
            JsonSerializer.Serialize(new { frame = 12d, runPhysicsPreRoll = false }));
        Assert.True(seekRes.Succeeded, seekRes.Error?.ToString());

        CommandResultEnvelope camRes = await harness.SubmitAsync(
            "cmd-kf-cam",
            CameraCommandHandler.SetCommand,
            JsonSerializer.Serialize(new
            {
                lookAt = new[] { 0f, 10f, 0f },
                angleRadians = new[] { 0f, 0f, 0f },
                distance = -35f,
                fovDegrees = 35f,
                registerKeyframe = true
            }));
        Assert.True(camRes.Succeeded, camRes.Error?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(camRes.ResultJson!))
        {
            Assert.True(doc.RootElement.GetProperty("registeredKeyframe").GetBoolean());
            Assert.Equal(12u, doc.RootElement.GetProperty("frame").GetUInt32());
        }

        CommandResultEnvelope mainLightRes = await harness.SubmitAsync(
            "cmd-kf-light",
            LightingCommandHandler.MainSetCommand,
            JsonSerializer.Serialize(new
            {
                color = new[] { 0.8f, 0.8f, 0.8f },
                direction = new[] { -0.5f, -1f, 0.5f },
                registerKeyframe = true
            }));
        Assert.True(mainLightRes.Succeeded, mainLightRes.Error?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(mainLightRes.ResultJson!))
        {
            Assert.True(doc.RootElement.GetProperty("registeredKeyframe").GetBoolean());
            Assert.Equal(12u, doc.RootElement.GetProperty("frame").GetUInt32());
        }

        CommandResultEnvelope shadowRes = await harness.SubmitAsync(
            "cmd-kf-shadow",
            LightingCommandHandler.SelfShadowSetCommand,
            JsonSerializer.Serialize(new
            {
                mode = (byte)1,
                distance = 0.01f,
                registerKeyframe = true
            }));
        Assert.True(shadowRes.Succeeded, shadowRes.Error?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(shadowRes.ResultJson!))
        {
            Assert.True(doc.RootElement.GetProperty("registeredKeyframe").GetBoolean());
            Assert.Equal(12u, doc.RootElement.GetProperty("frame").GetUInt32());
        }

        SceneTracksSnapshot tracks = await harness.Workspace.CaptureSceneTracksAsync(Ct);
        Assert.Contains(tracks.CameraKeyframes, k => k.Frame == 12u);
        Assert.Contains(tracks.LightKeyframes, k => k.Frame == 12u);
        Assert.Contains(tracks.SelfShadowKeyframes, k => k.Frame == 12u);
    }

    // ==================== Domain 4: Lighting ====================

    [Fact]
    public async Task Lighting_MainAndSelfShadow_UpdateExactColorDirectionAndShadowState()
    {
        using var harness = CreateHarness();
        _ = await harness.AddModelAsync(WriteRiggedPmx("light-main.pmx"));

        CommandResultEnvelope mainRes = await harness.SubmitAsync(
            "cmd-light-main",
            LightingCommandHandler.MainSetCommand,
            JsonSerializer.Serialize(new
            {
                color = new[] { 0.9f, 0.85f, 0.8f },
                direction = new[] { -0.5f, -1.0f, 0.5f },
                registerKeyframe = true,
                frame = 0u
            }));
        Assert.True(mainRes.Succeeded, mainRes.Error?.ToString());

        CommandResultEnvelope shadowRes = await harness.SubmitAsync(
            "cmd-light-shadow",
            LightingCommandHandler.SelfShadowSetCommand,
            JsonSerializer.Serialize(new
            {
                mode = (byte)2,
                distance = 0.015f,
                registerKeyframe = true,
                frame = 0u
            }));
        Assert.True(shadowRes.Succeeded, shadowRes.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-light-get",
            LightingCommandHandler.GetCommand,
            "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.LightingRead));
        Assert.True(getRes.Succeeded, getRes.Error?.ToString());

        using JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!);
        JsonElement main = doc.RootElement.GetProperty("mainLight");
        Assert.Equal(0.9f, main.GetProperty("color")[0].GetSingle(), 1e-4f);
        Assert.Equal(0.85f, main.GetProperty("color")[1].GetSingle(), 1e-4f);
        Assert.Equal(0.8f, main.GetProperty("color")[2].GetSingle(), 1e-4f);
        Assert.Equal(-0.5f, main.GetProperty("direction")[0].GetSingle(), 1e-4f);
        Assert.Equal(-1.0f, main.GetProperty("direction")[1].GetSingle(), 1e-4f);
        Assert.Equal(0.5f, main.GetProperty("direction")[2].GetSingle(), 1e-4f);

        JsonElement selfShadow = doc.RootElement.GetProperty("selfShadow");
        Assert.Equal(2, selfShadow.GetProperty("mode").GetInt32());
        Assert.Equal(0.015f, selfShadow.GetProperty("distance").GetSingle(), 1e-5f);
    }

    [Fact]
    public async Task Lighting_NativeAddUpdateAndRemove_ManagesModernLightLifecycle()
    {
        using var harness = CreateHarness();
        _ = await harness.AddModelAsync(WriteRiggedPmx("light-native.pmx"));

        CommandResultEnvelope grpRes = await harness.SubmitAsync(
            "cmd-light-nat-grp",
            LightingCommandHandler.GroupAddCommand,
            JsonSerializer.Serialize(new { name = "SpotGroup" }));
        Assert.True(grpRes.Succeeded, grpRes.Error?.ToString());
        Guid groupId;
        using (JsonDocument doc = JsonDocument.Parse(grpRes.ResultJson!))
            groupId = doc.RootElement.GetProperty("groupId").GetGuid();

        CommandResultEnvelope addRes = await harness.SubmitAsync(
            "cmd-light-add",
            LightingCommandHandler.NativeAddCommand,
            JsonSerializer.Serialize(new
            {
                name = "RimSpot",
                kind = "Spot",
                position = new[] { 3f, 8f, -4f },
                color = new[] { 1f, 0.75f, 0.5f },
                intensity = 2.5f,
                range = 16f,
                innerConeRadians = 0.2f,
                outerConeRadians = 0.6f,
                groupId
            }));
        Assert.True(addRes.Succeeded, addRes.Error?.ToString());

        Guid lightId;
        using (JsonDocument doc = JsonDocument.Parse(addRes.ResultJson!))
            lightId = doc.RootElement.GetProperty("lightId").GetGuid();
        Assert.NotEqual(Guid.Empty, lightId);

        CommandResultEnvelope updRes = await harness.SubmitAsync(
            "cmd-light-upd",
            LightingCommandHandler.NativeUpdateCommand,
            JsonSerializer.Serialize(new
            {
                lightId,
                intensity = 4.25f,
                enabled = false,
                clearGroup = true
            }));
        Assert.True(updRes.Succeeded, updRes.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-light-get-upd",
            LightingCommandHandler.GetCommand,
            "{}");
        using (JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!))
        {
            JsonElement light = doc.RootElement.GetProperty("nativeLights")
                .EnumerateArray()
                .Single(e => e.GetProperty("lightId").GetGuid() == lightId);
            Assert.Equal("RimSpot", light.GetProperty("name").GetString());
            Assert.Equal("Spot", light.GetProperty("kind").GetString());
            Assert.Equal(3f, light.GetProperty("position")[0].GetSingle(), 1e-5f);
            Assert.Equal(8f, light.GetProperty("position")[1].GetSingle(), 1e-5f);
            Assert.Equal(-4f, light.GetProperty("position")[2].GetSingle(), 1e-5f);
            Assert.Equal(1f, light.GetProperty("color")[0].GetSingle(), 1e-5f);
            Assert.Equal(0.75f, light.GetProperty("color")[1].GetSingle(), 1e-5f);
            Assert.Equal(0.5f, light.GetProperty("color")[2].GetSingle(), 1e-5f);
            Assert.Equal(0.2f, light.GetProperty("innerConeRadians").GetSingle(), 1e-5f);
            Assert.Equal(0.6f, light.GetProperty("outerConeRadians").GetSingle(), 1e-5f);
            Assert.Equal(4.25f, light.GetProperty("intensity").GetSingle(), 1e-5f);
            Assert.Equal(16f, light.GetProperty("range").GetSingle(), 1e-5f);
            Assert.False(light.GetProperty("enabled").GetBoolean());
            Assert.False(light.TryGetProperty("groupId", out _));
        }

        CommandResultEnvelope rmRes = await harness.SubmitAsync(
            "cmd-light-rm",
            LightingCommandHandler.NativeRemoveCommand,
            JsonSerializer.Serialize(new { lightId }));
        Assert.True(rmRes.Succeeded, rmRes.Error?.ToString());

        WorkspaceSnapshot snap = await harness.CaptureSnapshotAsync();
        Assert.DoesNotContain(snap.Scene.NativeLights, l => l.Id == lightId);
        Assert.DoesNotContain(harness.Workspace.Session!.Lighting.Lights, l => l.Id == lightId);

        // Undo restores the removed light with its updated intensity=4.25 and disabled state.
        Assert.True(harness.Workspace.Undo());
        NativeLightSnapshot restored = Assert.Single((await harness.CaptureSnapshotAsync()).Scene.NativeLights, l => l.Id == lightId);
        Assert.Equal(4.25f, restored.Intensity, 1e-5f);
        Assert.False(restored.Enabled);
    }

    [Fact]
    public async Task Lighting_GroupAndSettings_UpdateGroupAndExposureValues()
    {
        using var harness = CreateHarness();
        _ = await harness.AddModelAsync(WriteRiggedPmx("light-group.pmx"));

        CommandResultEnvelope grpRes = await harness.SubmitAsync(
            "cmd-grp-add",
            LightingCommandHandler.GroupAddCommand,
            JsonSerializer.Serialize(new { name = "StageKey", enabled = true, intensity = 1.75f }));
        Assert.True(grpRes.Succeeded, grpRes.Error?.ToString());
        Guid groupId;
        using (JsonDocument doc = JsonDocument.Parse(grpRes.ResultJson!))
            groupId = doc.RootElement.GetProperty("groupId").GetGuid();

        CommandResultEnvelope setRes = await harness.SubmitAsync(
            "cmd-light-settings",
            LightingCommandHandler.SettingsSetCommand,
            JsonSerializer.Serialize(new { environmentStrength = 0.65f, exposureEv = -0.5f }));
        Assert.True(setRes.Succeeded, setRes.Error?.ToString());

        CommandResultEnvelope getRes = await harness.SubmitAsync(
            "cmd-light-get-grp",
            LightingCommandHandler.GetCommand,
            "{}");
        using (JsonDocument doc = JsonDocument.Parse(getRes.ResultJson!))
        {
            JsonElement settings = doc.RootElement.GetProperty("settings");
            Assert.Equal(0.65f, settings.GetProperty("environmentStrength").GetSingle(), 1e-5f);
            Assert.Equal(-0.5f, settings.GetProperty("exposureEv").GetSingle(), 1e-5f);

            JsonElement group = Assert.Single(doc.RootElement.GetProperty("lightGroups").EnumerateArray());
            Assert.Equal(groupId, group.GetProperty("groupId").GetGuid());
            Assert.Equal("StageKey", group.GetProperty("name").GetString());
            Assert.Equal(1.75f, group.GetProperty("intensity").GetSingle(), 1e-5f);
        }

        CommandResultEnvelope rmRes = await harness.SubmitAsync(
            "cmd-grp-rm",
            LightingCommandHandler.GroupRemoveCommand,
            JsonSerializer.Serialize(new { groupId }));
        Assert.True(rmRes.Succeeded, rmRes.Error?.ToString());
        Assert.Empty((await harness.CaptureSnapshotAsync()).Scene.LightGroups);
    }

    // ==================== Domain 5: Scene ====================

    [Fact]
    public async Task Scene_SettingsSelectionAndSnapshot_ReturnExactHandComputedState()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("scene-cfg.pmx"));

        CommandResultEnvelope settingsRes = await harness.SubmitAsync(
            "cmd-scene-settings",
            SceneCommandHandler.SettingsUpdateCommand,
            JsonSerializer.Serialize(new
            {
                width = 1920,
                height = 1080,
                fpsNumerator = 60,
                fpsDenominator = 1,
                gravity = new[] { 0f, -9.8f, 0f },
                outlineEnabled = false,
                backgroundColor = new[] { 0.1f, 0.2f, 0.3f, 1f }
            }));
        Assert.True(settingsRes.Succeeded, settingsRes.Error?.ToString());

        CommandResultEnvelope selRes = await harness.SubmitAsync(
            "cmd-scene-sel",
            SceneCommandHandler.SelectionSetCommand,
            JsonSerializer.Serialize(new
            {
                selectedObjectId = modelId,
                selectedBoneIndices = new[] { 0, 1 },
                activeInspectorPage = "Motion"
            }));
        Assert.True(selRes.Succeeded, selRes.Error?.ToString());
        long revBeforeSnap = selRes.Revision!.Value.Revision;
        long seqBeforeSnap = harness.Coordinator.EventStream.LatestSequence;

        CommandResultEnvelope snapRes = await harness.SubmitAsync(
            "cmd-scene-snap",
            SceneCommandHandler.SnapshotCommand,
            "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.SceneRead));
        Assert.True(snapRes.Succeeded, snapRes.Error?.ToString());
        Assert.Equal(revBeforeSnap, snapRes.Revision!.Value.Revision);
        Assert.Equal(seqBeforeSnap, harness.Coordinator.EventStream.LatestSequence);

        using JsonDocument doc = JsonDocument.Parse(snapRes.ResultJson!);
        Assert.True(doc.RootElement.GetProperty("hasProject").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("modelCount").GetInt32());
        JsonElement settings = doc.RootElement.GetProperty("settings");
        Assert.Equal(1920, settings.GetProperty("width").GetInt32());
        Assert.Equal(1080, settings.GetProperty("height").GetInt32());
        Assert.Equal(60, settings.GetProperty("fpsNumerator").GetInt32());
        Assert.Equal(1, settings.GetProperty("fpsDenominator").GetInt32());
        Assert.Equal(-9.8f, settings.GetProperty("gravity")[1].GetSingle(), 1e-4f);
        Assert.False(settings.GetProperty("outlineEnabled").GetBoolean());
        Assert.Equal(0.1f, settings.GetProperty("backgroundColor")[0].GetSingle(), 1e-5f);
        Assert.Equal(0.2f, settings.GetProperty("backgroundColor")[1].GetSingle(), 1e-5f);
        Assert.Equal(0.3f, settings.GetProperty("backgroundColor")[2].GetSingle(), 1e-5f);
        Assert.Equal(1.0f, settings.GetProperty("backgroundColor")[3].GetSingle(), 1e-5f);

        JsonElement sel = doc.RootElement.GetProperty("selection");
        Assert.Equal(modelId, sel.GetProperty("selectedObjectId").GetGuid());
        Assert.Equal("Motion", sel.GetProperty("activeInspectorPage").GetString());
        int[] boneIndices = sel.GetProperty("selectedBoneIndices").EnumerateArray().Select(static e => e.GetInt32()).ToArray();
        Assert.Equal([0, 1], boneIndices);
        Assert.True(sel.TryGetProperty("selectedLightIds", out _));
        Assert.True(sel.TryGetProperty("selectedLightGroupIds", out _));

        // Final observable check on live session settings + Undo restoration.
        ProjectSettings liveSettings = harness.Workspace.Session!.Settings;
        Assert.Equal(1920, liveSettings.Width);
        Assert.Equal(1080, liveSettings.Height);
        Assert.Equal(60, liveSettings.FpsNumerator);
        Assert.False(liveSettings.OutlineEnabled);
        Assert.True(harness.Workspace.Undo()); // Undo selection
        Assert.True(harness.Workspace.Undo()); // Undo settings
        Assert.True(harness.Workspace.Session!.Settings.OutlineEnabled);
    }

    [Fact]
    public async Task Scene_UndoAndRedo_MonotonicallyAdvanceRevisionAndRestoreWorkspace()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("undo-redo.pmx"));
        Assert.Equal(1, harness.Coordinator.RevisionState.Revision);

        CommandResultEnvelope renameRes = await harness.SubmitAsync(
            "cmd-rename-1",
            CharacterCommandHandler.RenameCommand,
            JsonSerializer.Serialize(new { objectId = modelId, name = "RenamedHero" }));
        Assert.True(renameRes.Succeeded, renameRes.Error?.ToString());
        Assert.Equal(2, renameRes.Revision!.Value.Revision);
        Assert.Equal("RenamedHero", Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Name);

        CommandResultEnvelope undoRes = await harness.SubmitAsync("cmd-undo-1", SceneCommandHandler.UndoCommand, "{}");
        Assert.True(undoRes.Succeeded, undoRes.Error?.ToString());
        Assert.Equal(3, undoRes.Revision!.Value.Revision);
        Assert.Equal(RevisionMutationKind.Undo, harness.Coordinator.RevisionState.LastMutationKind);
        Assert.Equal("undo-redo", Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Name);

        CommandResultEnvelope redoRes = await harness.SubmitAsync("cmd-redo-1", SceneCommandHandler.RedoCommand, "{}");
        Assert.True(redoRes.Succeeded, redoRes.Error?.ToString());
        Assert.Equal(4, redoRes.Revision!.Value.Revision);
        Assert.Equal(RevisionMutationKind.Redo, harness.Coordinator.RevisionState.LastMutationKind);
        Assert.Equal("RenamedHero", Assert.Single((await harness.CaptureSnapshotAsync()).Scene.Models).Name);

        // Redo with empty redo stack succeeds as no-op without advancing revision or emitting an event.
        long seqBeforeNoop = harness.Coordinator.EventStream.LatestSequence;
        CommandResultEnvelope noopRedo = await harness.SubmitAsync("cmd-redo-noop", SceneCommandHandler.RedoCommand, "{}");
        Assert.True(noopRedo.Succeeded, noopRedo.Error?.ToString());
        Assert.Equal(4, noopRedo.Revision!.Value.Revision);
        Assert.Equal(seqBeforeNoop, harness.Coordinator.EventStream.LatestSequence);
        using JsonDocument noopDoc = JsonDocument.Parse(noopRedo.ResultJson!);
        Assert.False(noopDoc.RootElement.GetProperty("applied").GetBoolean());
    }

    [Fact]
    public async Task Scene_New_SwitchesDocumentIdAndResetsRevisionToZero()
    {
        using var harness = CreateHarness();
        string initialDocId = harness.Coordinator.RevisionState.DocumentId;
        _ = await harness.AddModelAsync(WriteRiggedPmx("before-new.pmx"));
        Assert.Equal(1, harness.Coordinator.RevisionState.Revision);

        CommandResultEnvelope newRes = await harness.SubmitAsync("cmd-scene-new", SceneCommandHandler.NewCommand, "{}");
        Assert.True(newRes.Succeeded, newRes.Error?.ToString());
        Assert.NotEqual(initialDocId, newRes.Revision!.Value.DocumentId);
        Assert.Equal(0, newRes.Revision!.Value.Revision);
        Assert.Equal(RevisionMutationKind.SwitchDocument, harness.Coordinator.RevisionState.LastMutationKind);
        Assert.Equal(harness.Workspace.DocumentId.ToString("D"), newRes.Revision!.Value.DocumentId);

        WorkspaceSnapshot snap = await harness.CaptureSnapshotAsync();
        Assert.False(snap.HasProject);
        Assert.Empty(snap.Scene.Models);
        Assert.False(harness.Workspace.CanUndo);
        Assert.False(harness.Workspace.CanRedo);
    }

    // ==================== Domain 6: Export ====================

    [Fact]
    public async Task Export_ValidateAndRun_UsesInjectedRunnerWithoutAdvancingDocumentRevision()
    {
        var stubRunner = new StubExportRunner();
        using var harness = CreateHarness(stubRunner);
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("export.pmx"));

        CommandResultEnvelope boneRes = await harness.SubmitAsync(
            "cmd-exp-bone",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new[] { new { boneName = "root", frame = 10u, translation = new[] { 0f, 1f, 0f } } }
            }));
        Assert.True(boneRes.Succeeded, boneRes.Error?.ToString());
        long revBeforeExport = boneRes.Revision!.Value.Revision;
        long seqBeforeExport = harness.Coordinator.EventStream.LatestSequence;

        WorkspaceSnapshot snapBeforeExport = await harness.CaptureSnapshotAsync();
        string pngPath = Path.Combine(_tempDir, "frame5.png");
        CommandResultEnvelope validateRes = await harness.SubmitAsync(
            "cmd-exp-validate",
            ExportCommandHandler.ValidateCommand,
            JsonSerializer.Serialize(new
            {
                mediaKind = "PngImage",
                destination = pngPath,
                width = 640,
                height = 360,
                startFrame = 5u
            }),
            scopes: CommandScopeSet.Of(CommandDomainScopes.ExportRun));
        Assert.True(validateRes.Succeeded, validateRes.Error?.ToString());
        Assert.Equal(0, stubRunner.CallCount);
        Assert.Equal(revBeforeExport, validateRes.Revision!.Value.Revision);
        Assert.Equal(seqBeforeExport, harness.Coordinator.EventStream.LatestSequence);
        using (JsonDocument valDoc = JsonDocument.Parse(validateRes.ResultJson!))
        {
            Assert.True(valDoc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("PngImage", valDoc.RootElement.GetProperty("mediaKind").GetString());
            Assert.Equal(pngPath, valDoc.RootElement.GetProperty("destination").GetString());
            Assert.Equal(640, valDoc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(360, valDoc.RootElement.GetProperty("height").GetInt32());
            Assert.Equal(5u, valDoc.RootElement.GetProperty("startFrame").GetUInt32());
            Assert.Equal(5u, valDoc.RootElement.GetProperty("endFrame").GetUInt32());
            Assert.Equal(1L, valDoc.RootElement.GetProperty("frameCount").GetInt64());
        }

        string seqDir = Path.Combine(_tempDir, "seq-out");
        CommandResultEnvelope runRes = await harness.SubmitAsync(
            "cmd-exp-run",
            ExportCommandHandler.RunCommand,
            JsonSerializer.Serialize(new
            {
                mediaKind = "PngSequence",
                destination = seqDir,
                width = 640,
                height = 360,
                fpsNumerator = 30,
                fpsDenominator = 1,
                startFrame = 0u,
                endFrame = 10u
            }),
            scopes: CommandScopeSet.Of(CommandDomainScopes.ExportRun));
        Assert.True(runRes.Succeeded, runRes.Error?.ToString());
        Assert.Equal(1, stubRunner.CallCount);
        Assert.NotNull(stubRunner.LastDraft);
        Assert.Equal(OutputMediaKind.PngSequence, stubRunner.LastDraft!.MediaKind);
        Assert.Equal(11, stubRunner.LastDraft.Request.Plan.FrameCount);
        Assert.Equal(640, stubRunner.LastDraft.Request.Plan.Width);
        Assert.Equal(360, stubRunner.LastDraft.Request.Plan.Height);

        // Export never mutates live workspace revision or session state, while still publishing completion event.
        Assert.Equal(revBeforeExport, runRes.Revision!.Value.Revision);
        Assert.Equal(seqBeforeExport + 1, harness.Coordinator.EventStream.LatestSequence);
        WorkspaceSnapshot snapAfterExport = await harness.CaptureSnapshotAsync();
        Assert.Equal(snapBeforeExport.DocumentId, snapAfterExport.DocumentId);
        Assert.Equal(snapBeforeExport.Playback.CurrentFrame, snapAfterExport.Playback.CurrentFrame);
        Assert.Equal(snapBeforeExport.Playback.DurationFrames, snapAfterExport.Playback.DurationFrames);
        Assert.Equal(snapBeforeExport.Scene.Models.Count, snapAfterExport.Scene.Models.Count);

        using JsonDocument runDoc = JsonDocument.Parse(runRes.ResultJson!);
        Assert.Equal(11, runDoc.RootElement.GetProperty("completedFrames").GetInt64());
        Assert.Equal(41, runDoc.RootElement.GetProperty("simulationTicks").GetInt64());
        Assert.Equal("cpu-stub", runDoc.RootElement.GetProperty("backendId").GetString());
        Assert.True(runDoc.RootElement.GetProperty("outputPublished").GetBoolean());
        Assert.False(runDoc.RootElement.GetProperty("cleanupFailed").GetBoolean());

        // Final observable check: actual PNG sequence files exist on disk with valid PNG magic bytes.
        Assert.True(Directory.Exists(seqDir));
        string[] writtenFrames = Directory.GetFiles(seqDir, "*.png").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(11, writtenFrames.Length);
        byte[] pngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        foreach (string frameFile in writtenFrames)
        {
            byte[] bytes = File.ReadAllBytes(frameFile);
            Assert.True(bytes.Length >= pngMagic.Length);
            Assert.Equal(pngMagic, bytes[..pngMagic.Length]);
        }
    }

    [Fact]
    public async Task Export_Validate_RejectsInvalidExportSettingsWithInvalidPayload()
    {
        var stubRunner = new StubExportRunner();
        using var harness = CreateHarness(stubRunner);
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("export-invalid.pmx"));
        _ = await harness.SubmitAsync(
            "cmd-exp-inv-bone",
            MotionCommandHandler.BoneSetCommand,
            JsonSerializer.Serialize(new
            {
                objectId = modelId,
                keyframes = new[] { new { boneName = "root", frame = 10u, translation = new[] { 0f, 0f, 0f } } }
            }));

        long revBefore = harness.Coordinator.RevisionState.Revision;
        long seqBefore = harness.Coordinator.EventStream.LatestSequence;

        string[] invalidPayloads =
        [
            JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "wrong.jpg"), startFrame = 0u }),
            JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "multi.png"), startFrame = 0u, endFrame = 5u }),
            JsonSerializer.Serialize(new { mediaKind = "PngSequence", destination = Path.Combine(_tempDir, "over"), startFrame = 0u, endFrame = 999u }),
            JsonSerializer.Serialize(new { mediaKind = "Video", destination = Path.Combine(_tempDir, "vid.mp4"), transparentBackground = true })
        ];

        for (int i = 0; i < invalidPayloads.Length; i++)
        {
            CommandResultEnvelope res = await harness.SubmitAsync(
                $"cmd-exp-invalid-{i}",
                ExportCommandHandler.ValidateCommand,
                invalidPayloads[i]);
            Assert.False(res.Succeeded);
            Assert.NotNull(res.Error);
            Assert.Equal(CommandErrorCode.InvalidPayload, res.Error.Code);
        }

        Assert.Equal(0, stubRunner.CallCount);
        Assert.Equal(revBefore, harness.Coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, harness.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task CleanWorkspace_ReadOnlyQueriesAndEmptyUndo_NeverDirtyWorkspaceOrAdvanceRevision()
    {
        using var harness = CreateHarness();
        Assert.False(harness.Workspace.IsDirty);

        CommandResultEnvelope snapRes = await harness.SubmitAsync(
            "cmd-clean-snap", SceneCommandHandler.SnapshotCommand, "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.SceneRead));
        Assert.True(snapRes.Succeeded, snapRes.Error?.ToString());

        CommandResultEnvelope listRes = await harness.SubmitAsync(
            "cmd-clean-list", CharacterCommandHandler.ListCommand, "{}",
            scopes: CommandScopeSet.Of(CommandDomainScopes.CharacterRead));
        Assert.True(listRes.Succeeded, listRes.Error?.ToString());

        CommandResultEnvelope undoNoop = await harness.SubmitAsync(
            "cmd-clean-undo-noop", SceneCommandHandler.UndoCommand, "{}");
        Assert.True(undoNoop.Succeeded, undoNoop.Error?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(undoNoop.ResultJson!))
            Assert.False(doc.RootElement.GetProperty("applied").GetBoolean());

        Assert.False(harness.Workspace.IsDirty);
        Assert.Equal(0, harness.Coordinator.RevisionState.Revision);
        Assert.Equal(0, harness.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task SixDomains_DomainSpecificNegativeValidationAndMissingEntity_ReturnExpectedErrorCodes()
    {
        using var harness = CreateHarness();
        Guid modelId = await harness.AddModelAsync(WriteRiggedPmx("neg.pmx"));
        long revBefore = harness.Coordinator.RevisionState.Revision;
        long seqBefore = harness.Coordinator.EventStream.LatestSequence;

        (string Id, string Command, string Payload, CommandErrorCode ExpectedCode)[] cases =
        [
            ("neg-cam-fov", CameraCommandHandler.SetCommand,
                JsonSerializer.Serialize(new { lookAt = new[] { 0f, 10f, 0f }, angleRadians = new[] { 0f, 0f, 0f }, distance = -30f, fovDegrees = 180f }),
                CommandErrorCode.InvalidPayload),
            ("neg-cam-bone", CameraCommandHandler.SetCommand,
                JsonSerializer.Serialize(new { lookAt = new[] { 0f, 10f, 0f }, angleRadians = new[] { 0f, 0f, 0f }, distance = -30f, fovDegrees = 30f, parentBoneIndex = 0 }),
                CommandErrorCode.InvalidPayload),
            ("neg-light-dir", LightingCommandHandler.MainSetCommand,
                JsonSerializer.Serialize(new { color = new[] { 1f, 1f, 1f }, direction = new[] { 0f, 0f, 0f } }),
                CommandErrorCode.InvalidPayload),
            ("neg-shadow-mode", LightingCommandHandler.SelfShadowSetCommand,
                JsonSerializer.Serialize(new { mode = (byte)3, distance = 0.01f }),
                CommandErrorCode.InvalidPayload),
            ("neg-cone-order-add", LightingCommandHandler.NativeAddCommand,
                JsonSerializer.Serialize(new { name = "BadCone", kind = "Spot", position = new[] { 0f, 1f, 0f }, color = new[] { 1f, 1f, 1f }, innerConeRadians = 0.8f, outerConeRadians = 0.4f }),
                CommandErrorCode.InvalidPayload),
            ("neg-cone-bound-add", LightingCommandHandler.NativeAddCommand,
                JsonSerializer.Serialize(new { name = "HugeCone", kind = "Spot", position = new[] { 0f, 1f, 0f }, color = new[] { 1f, 1f, 1f }, innerConeRadians = 0.2f, outerConeRadians = 4.0f }),
                CommandErrorCode.InvalidPayload),
            // Pre-validation rejects invalid cone order BEFORE looking up missing lightId.
            ("neg-cone-order-upd-missing", LightingCommandHandler.NativeUpdateCommand,
                JsonSerializer.Serialize(new { lightId = Guid.NewGuid(), innerConeRadians = 0.9f, outerConeRadians = 0.2f }),
                CommandErrorCode.InvalidPayload),
            ("neg-group-conflict", LightingCommandHandler.NativeUpdateCommand,
                JsonSerializer.Serialize(new { lightId = Guid.NewGuid(), groupId = Guid.NewGuid(), clearGroup = true }),
                CommandErrorCode.InvalidPayload),
            ("neg-missing-light", LightingCommandHandler.NativeUpdateCommand,
                JsonSerializer.Serialize(new { lightId = Guid.NewGuid(), intensity = 2.0f }),
                CommandErrorCode.ExecutionFailed),
            ("neg-flags-empty", MotionCommandHandler.FlagsSetCommand,
                JsonSerializer.Serialize(new { objectId = modelId }),
                CommandErrorCode.InvalidPayload),
            ("neg-sel-conflict", SceneCommandHandler.SelectionSetCommand,
                JsonSerializer.Serialize(new { selectedObjectId = modelId, clearSelectedObject = true }),
                CommandErrorCode.InvalidPayload),
            ("neg-exp-bgcolor", ExportCommandHandler.ValidateCommand,
                JsonSerializer.Serialize(new { mediaKind = "PngImage", destination = Path.Combine(_tempDir, "bg.png"), startFrame = 0u, backgroundColor = new[] { 1.5f, 0f, 0f, 1f } }),
                CommandErrorCode.InvalidPayload)
        ];

        foreach ((string id, string command, string payload, CommandErrorCode expectedCode) in cases)
        {
            CommandResultEnvelope res = await harness.SubmitAsync(id, command, payload);
            Assert.False(res.Succeeded, $"Expected '{id}' to fail.");
            Assert.NotNull(res.Error);
            Assert.Equal(expectedCode, res.Error.Code);
        }

        Assert.Equal(revBefore, harness.Coordinator.RevisionState.Revision);
        Assert.Equal(seqBefore, harness.Coordinator.EventStream.LatestSequence);
    }

    // ==================== Helpers ====================

    private HostTestHarness CreateHarness(IExportCommandRunner? exportRunner = null)
    {
        var workspace = new EditorProjectWorkspace(EditorModernRenderEngine.Instance)
        {
            PackageCacheDirectory = Path.Combine(_tempDir, "cache-" + Guid.NewGuid().ToString("N")),
            PhysicsProviderFactory = () => new NoPhysicsProvider()
        };
        var host = new EditorWorkspaceCommandHostAdapter(workspace, exportRunner: exportRunner ?? new StubExportRunner());
        UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(host);
        return new HostTestHarness(workspace, host, coordinator);
    }

    private string WriteRiggedPmx(string fileName)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = Path.GetFileNameWithoutExtension(fileName), EnglishName = "", Comment = "", EnglishComment = "",
            Textures = [], Faces = [new(0, 1, 2)],
            Materials =
            [
                new()
                {
                    Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 1,
                    TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
                }
            ],
            Bones =
            [
                new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible },
                new() { Name = "leg", EnglishName = "", Position = new Vector3(0, 1, 0), ParentIndex = 0, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible },
                new() { Name = "ankle", EnglishName = "", Position = new Vector3(0, 2, 0), ParentIndex = 1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible },
                new()
                {
                    Name = "ik_leg", EnglishName = "", Position = new Vector3(0, 2, 0), ParentIndex = 0, DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Ik | PmxBoneFlags.Visible,
                    IkTargetBoneIndex = 2, IkIterationCount = 10, IkLimit = 1f,
                    IkLinks = [new PmxIkLink { BoneIndex = 1, EnableLimit = false }]
                }
            ],
            Morphs =
            [
                new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position, PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))] }
            ],
            DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private sealed class HostTestHarness(
        EditorProjectWorkspace workspace,
        EditorWorkspaceCommandHostAdapter host,
        UnifiedCommandCoordinator coordinator) : IDisposable
    {
        public EditorProjectWorkspace Workspace { get; } = workspace;
        public EditorWorkspaceCommandHostAdapter Host { get; } = host;
        public UnifiedCommandCoordinator Coordinator { get; } = coordinator;

        public Task<CommandResultEnvelope> SubmitAsync(
            string commandId,
            string commandName,
            string payloadJson,
            CommandScopeSet? scopes = null,
            string? documentId = null,
            long? expectedRevision = null,
            CancellationToken? cancellationToken = null)
        {
            var envelope = new CommandEnvelope(
                CommandProtocolVersion.V1,
                commandId,
                commandName,
                "test-caller",
                scopes ?? CommandDomainScopes.All,
                documentId: documentId ?? Coordinator.RevisionState.DocumentId,
                expectedRevision: expectedRevision,
                payloadJson: payloadJson);
            return Coordinator.SubmitAsync(envelope, cancellationToken ?? Ct);
        }

        public async Task<Guid> AddModelAsync(string pmxPath)
        {
            CommandResultEnvelope res = await SubmitAsync(
                "add-" + Guid.NewGuid().ToString("N"),
                CharacterCommandHandler.AddCommand,
                JsonSerializer.Serialize(new { sourcePath = pmxPath }));
            Assert.True(res.Succeeded, res.Error?.ToString());
            using JsonDocument doc = JsonDocument.Parse(res.ResultJson!);
            return doc.RootElement.GetProperty("objectId").GetGuid();
        }

        public Task<WorkspaceSnapshot> CaptureSnapshotAsync()
        {
            IWorkspaceService ws = Host.CreateScopedWorkspaceService("test-reader", new HashSet<string>(StringComparer.Ordinal)
            {
                PluginCapabilities.WorkspaceRead
            });
            return ws.GetSnapshotAsync(Ct);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            Workspace.Dispose();
        }
    }

    private sealed class StubExportRunner : IExportCommandRunner
    {
        public int CallCount { get; private set; }
        public Guid LastExpectedDocumentId { get; private set; }
        public OutputSettingsDraft? LastDraft { get; private set; }

        public Task<ExportResult> ExportAsync(
            Guid expectedDocumentId,
            OutputSettingsDraft draft,
            string? ffmpegPath,
            string? ffprobePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastExpectedDocumentId = expectedDocumentId;
            LastDraft = draft;
            long frames = draft.Request.Plan.FrameCount;
            long ticks = (draft.Request.Plan.EndFrame - draft.Request.Plan.StartFrame) * 4 + 1;
            byte[] pngStubBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
            if (draft.MediaKind == OutputMediaKind.PngSequence)
            {
                Directory.CreateDirectory(draft.Destination);
                for (long i = 0; i < frames; i++)
                    File.WriteAllBytes(Path.Combine(draft.Destination, $"{i:D5}.png"), pngStubBytes);
            }
            else if (!string.IsNullOrWhiteSpace(draft.Destination))
            {
                string? dir = Path.GetDirectoryName(draft.Destination);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(draft.Destination, pngStubBytes);
            }

            return Task.FromResult(new ExportResult(frames, ticks, "cpu-stub"));
        }
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }
}
