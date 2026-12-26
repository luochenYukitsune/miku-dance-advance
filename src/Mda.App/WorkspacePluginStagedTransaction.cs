// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Immutable;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>
/// Isolated staging buffer for a single plugin <c>EditAsync</c> transaction.
/// Captures capability-checked scene, material, animation, lighting, settings, draft, and selection
/// mutations before <see cref="WorkspacePluginTransactionCoordinator"/> validates and commits them atomically.
/// </summary>
internal sealed class WorkspacePluginStagedTransaction : IWorkspaceTransaction
{
    private readonly WorkspacePluginTransactionCoordinator coordinator;
    private readonly IEditorWorkspacePluginHost host;
    private readonly PluginServiceScope scope;
    private readonly CancellationToken cancellationToken;

    private SceneProjectEdit? stagedEdit;
    private bool sceneProjectEdited;
    private bool nonLightingSessionMutated;
    private bool snapshotDirty = true;
    private WorkspaceSnapshot? txSnapshot;

    internal enum DraftChannelKind
    {
        Bone,
        Morph,
        Camera,
        MainLight,
        SelfShadow
    }

    internal readonly record struct DraftChannelKey(DraftChannelKind Kind, Guid ObjectId, int Index);

    internal Dictionary<Guid, D3D12MaterialBindingProfile> StagedMappings { get; }
    internal bool StagedGuessMaterialRoles { get; private set; }
    internal Dictionary<string, StyleMaterialBindingData> StagedStyleGlobals { get; }
    internal List<PostProcessEntryConfig> StagedPostProcess { get; }
    internal SkyEnvironmentConfig StagedSky { get; private set; }
    internal SelectionSnapshot StagedSelection { get; private set; }
    internal SelectionUpdate? PendingSelectionUpdate { get; private set; }
    internal EditorPoseDraftPackage StagedHeadlessDrafts { get; private set; }

    internal List<(Guid? ObjectId, DraftChannelKey Channel, Func<Func<Action<bool>>> Prepare)> HostDraftActions { get; } = [];
    internal Dictionary<(Guid ObjectId, int BoneIndex), (bool Clear, Vector3 Translation, Quaternion Rotation)> StagedHostBoneDrafts { get; } = [];
    internal Dictionary<(Guid ObjectId, int MorphIndex), (bool Clear, float Weight)> StagedHostMorphDrafts { get; } = [];
    internal CameraSnapshot? StagedCameraDraftOverride { get; private set; }
    internal bool CameraDraftOverrideSet { get; private set; }
    internal LightSnapshot? StagedMainLightDraftOverride { get; private set; }
    internal bool MainLightDraftOverrideSet { get; private set; }
    internal SelfShadowSnapshot? StagedSelfShadowDraftOverride { get; private set; }
    internal bool SelfShadowDraftOverrideSet { get; private set; }

    internal bool RemoveAllModels { get; private set; }
    internal bool MappingsMutated { get; private set; }
    internal bool StyleChanged { get; private set; }
    internal bool HeadlessDraftsMutated { get; private set; }
    internal bool SceneMutated { get; private set; }
    internal Guid? LastSceneObjectId { get; private set; }
    internal string LastSceneChangeKind { get; private set; } = "update";
    internal bool MaterialMutated { get; private set; }
    internal Guid? LastMaterialObjectId { get; private set; }
    internal int? LastMaterialIndex { get; private set; }
    internal string? LastStyleId { get; private set; }
    internal bool LightingMutated { get; private set; }
    internal Guid? LastLightId { get; private set; }
    internal Guid? LastGroupId { get; private set; }
    internal bool AnimationMutated { get; private set; }
    internal Guid? LastAnimationObjectId { get; private set; }
    internal string LastAnimationChangeKind { get; private set; } = "update";

    internal bool HasSceneProjectEdits => sceneProjectEdited;

    internal bool IsPureLightingSessionEdit => sceneProjectEdited && !nonLightingSessionMutated && !RemoveAllModels;

    internal bool HasNonLightingSessionOrAnimationEdits =>
        nonLightingSessionMutated
        || HeadlessDraftsMutated
        || CameraDraftOverrideSet
        || MainLightDraftOverrideSet
        || SelfShadowDraftOverrideSet
        || HostDraftActions.Count > 0;

    internal bool HasAnyMutation =>
        sceneProjectEdited
        || RemoveAllModels
        || MappingsMutated
        || StyleChanged
        || MaterialMutated
        || LightingMutated
        || AnimationMutated
        || HeadlessDraftsMutated
        || CameraDraftOverrideSet
        || MainLightDraftOverrideSet
        || SelfShadowDraftOverrideSet
        || HostDraftActions.Count > 0
        || PendingSelectionUpdate is not null;

    internal WorkspacePluginStagedTransaction(
        WorkspacePluginTransactionCoordinator coordinator,
        IEditorWorkspacePluginHost host,
        PluginServiceScope scope,
        CancellationToken cancellationToken)
    {
        this.coordinator = coordinator;
        this.host = host;
        this.scope = scope;
        this.cancellationToken = cancellationToken;

        StagedMappings = host.SnapshotMappings();
        StagedGuessMaterialRoles = host.GuessMaterialRoles;
        StagedStyleGlobals = host.SnapshotStyleGlobals();
        StagedPostProcess = host.PostProcessStack.Select(WorkspaceSnapshotBuilder.DetachPostProcessEntry).ToList();
        StagedSky = WorkspaceSnapshotBuilder.DetachSkyEnvironment(host.SkyEnvironment);
        StagedSelection = host.HostBridge?.CaptureSelection() ?? coordinator.HeadlessSelection;
        StagedHeadlessDrafts = host.OpenedPoseDrafts;

        if (host.Session is { } session)
            stagedEdit = session.CreateDetachedEdit();
    }

    private void RequireCapability(string capabilityId)
    {
        if (!scope.GrantedCapabilities.Contains(capabilityId))
            throw new UnauthorizedAccessException($"Plugin '{scope.PluginId}' does not declare capability '{capabilityId}'.");
    }

    private void RequireModernEngine(string operationName)
    {
        if (host.ProjectFormat != EditorProjectFormat.Modern)
            throw new NotSupportedException($"{operationName} is only supported in Modern engine projects.");
    }

    internal SceneProjectEdit GetOrCreateStagedEdit()
    {
        stagedEdit ??= SceneProjectEdit.CreateEmpty(new ProjectSettings { BackgroundRed = 1, BackgroundGreen = 1, BackgroundBlue = 1 });
        return stagedEdit;
    }

    public WorkspaceSnapshot Snapshot
    {
        get
        {
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return StagedSnapshot;
        }
    }

    private WorkspaceSnapshot StagedSnapshot
    {
        get
        {
            if (!snapshotDirty && txSnapshot is not null)
                return txSnapshot;

            var (docId, hostDirty) = host.CaptureDocumentState();
            var bridge = host.HostBridge;
            double frame = coordinator.ResolveCurrentFrame();
            bool playing = bridge?.IsPlaying ?? coordinator.HeadlessIsPlaying;
            string engineMode = host.ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic";
            var headlessDrafts = coordinator.CaptureHeadlessSceneDrafts();

            CameraSnapshot? effectiveCamDraft = CameraDraftOverrideSet
                ? StagedCameraDraftOverride
                : (bridge is not null ? bridge.CaptureCameraDraft() : headlessDrafts.Camera);
            LightSnapshot? effectiveLightDraft = MainLightDraftOverrideSet
                ? StagedMainLightDraftOverride
                : (bridge is not null ? bridge.CaptureMainLightDraft() : headlessDrafts.MainLight);
            SelfShadowSnapshot? effectiveShadowDraft = SelfShadowDraftOverrideSet
                ? StagedSelfShadowDraftOverride
                : (bridge is not null ? bridge.CaptureSelfShadowDraft() : headlessDrafts.SelfShadow);

            SceneProjectEdit? snapshotEdit = RemoveAllModels
                ? stagedEdit
                : (sceneProjectEdited ? GetOrCreateStagedEdit() : null);

            var input = new WorkspaceSnapshotInput(
                DocumentId: docId,
                ProjectPath: host.ProjectPath,
                IsDirty: HasAnyMutation || hostDirty,
                Session: host.Session,
                EngineMode: engineMode,
                MaterialBindings: StagedMappings,
                GuessMaterialRoles: StagedGuessMaterialRoles,
                StyleGlobals: StagedStyleGlobals,
                PostProcessStack: StagedPostProcess,
                SkyEnvironment: StagedSky,
                Selection: StagedSelection,
                CurrentFrame: frame,
                IsPlaying: playing,
                HeadlessDrafts: StagedHeadlessDrafts,
                HostBridge: bridge,
                PluginService: host.PluginService,
                StagedEdit: snapshotEdit,
                CameraDraft: WorkspaceDraftOverride<CameraSnapshot>.From(effectiveCamDraft),
                MainLightDraft: WorkspaceDraftOverride<LightSnapshot>.From(effectiveLightDraft),
                SelfShadowDraft: WorkspaceDraftOverride<SelfShadowSnapshot>.From(effectiveShadowDraft),
                StagedHostDrafts: new WorkspaceStagedHostDrafts(StagedHostBoneDrafts, StagedHostMorphDrafts));

            txSnapshot = WorkspaceSnapshotBuilder.Build(input);
            snapshotDirty = false;
            return txSnapshot;
        }
    }

    internal void ApplyToLiveEdit(SceneProjectEdit liveEdit)
    {
        if (stagedEdit is null)
            return;

        if (!IsPureLightingSessionEdit)
        {
            // Reconcile composition objects: add new objects BEFORE removing deleted objects
            // so SceneCompositionEditor.Remove never encounters a transient 0-object scene.
            var liveIds = liveEdit.Composition.Objects.Select(o => o.Id).ToHashSet();
            var stagedIds = stagedEdit.Composition.Objects.Select(o => o.Id).ToHashSet();
            foreach (var obj in stagedEdit.Composition.Objects)
            {
                if (!liveIds.Contains(obj.Id))
                {
                    var added = liveEdit.Composition.Add(obj.Name, obj.SourcePath, obj.Role, obj.Source, obj.NameFollowsSource);
                    if (added.Id != obj.Id)
                        RebindObjectId(liveEdit, added.Id, obj);
                    liveEdit.Composition.SetTransform(obj.Id, obj.Position, obj.Rotation, obj.Scale);
                }
                else
                {
                    liveEdit.Composition.SetObjectMetadata(obj.Id, obj.Name, obj.Role);
                    liveEdit.Composition.SetTransform(obj.Id, obj.Position, obj.Rotation, obj.Scale);
                }
            }

            foreach (var id in liveIds.Where(id => !stagedIds.Contains(id)).ToArray())
                liveEdit.RemoveObject(id);
            liveEdit.Composition.Select(stagedEdit.Composition.SelectedId);

            // Reconcile motions, outside parents, accessories & scene tracks
            liveEdit.Motions.Clear();
            liveEdit.Motions.AddRange(stagedEdit.Motions);
            liveEdit.OutsideParents.Clear();
            liveEdit.OutsideParents.AddRange(stagedEdit.OutsideParents);
            liveEdit.Accessories.Clear();
            liveEdit.Accessories.AddRange(stagedEdit.Accessories);

            // Reconcile scene motion & settings & controls & styles
            liveEdit.SceneMotion = stagedEdit.SceneMotion;
            liveEdit.Settings = stagedEdit.Settings;
            liveEdit.PmmControls = stagedEdit.PmmControls;
            if (stagedEdit.HasSupportedRenderingStyles)
            {
                var known = stagedEdit.RenderingStyles;
                liveEdit.SetDefaultRenderingStyle(known.DefaultStyle);
                var currentOverrides = liveEdit.RenderingStyles.ModelOverrides.Keys.ToArray();
                foreach (var id in currentOverrides)
                {
                    if (!known.ModelOverrides.ContainsKey(id))
                        liveEdit.SetModelRenderingStyle(id, null);
                }

                foreach (var pair in known.ModelOverrides)
                    liveEdit.SetModelRenderingStyle(pair.Key, pair.Value);
            }
        }

        // Always reconcile lighting snapshot + model roles
        liveEdit.Lighting.ReplaceSnapshot(stagedEdit.Lighting.Snapshot, stagedEdit.Lighting.SelectedId);
        foreach (var rolePair in stagedEdit.Lighting.ModelRoles)
        {
            if (!liveEdit.Lighting.ModelRoles.TryGetValue(rolePair.Key, out var existingRole) || existingRole != rolePair.Value)
                liveEdit.Lighting.SetModelRole(rolePair.Key, rolePair.Value.Role, rolePair.Value.EnvironmentIndoor, rolePair.Value.PhysicalStage);
        }
    }

    private static void RebindObjectId(SceneProjectEdit edit, Guid tempId, EditableSceneObject target)
    {
        // Composition.Add generates a fresh Guid; restore the exact staged object identity.
        edit.Composition.ReplaceObjectWithExactIdentity(tempId, target);
    }

    // --- workspace.scene ---

    public async ValueTask<ModelSnapshot> AddModelAsync(WorkspaceAddModelRequest request, CancellationToken ct = default)
    {
        RequireCapability(PluginCapabilities.WorkspaceScene);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourcePath);

        var role = (ModelRole)request.Role;
        if (role == ModelRole.Unspecified)
            role = ModelRole.Character;
        if (role is not (ModelRole.Character or ModelRole.Environment or ModelRole.Prop))
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid model role.");

        var pos = request.Position ?? Vector3.Zero;
        var rot = request.Rotation ?? Quaternion.Identity;
        float scale = request.Scale;
        SceneCompositionEditor.ValidateTransform(pos, rot, scale);

        string fullPath = Path.GetFullPath(request.SourcePath);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ct);
        var asset = await Task.Run(
            () => EditorProjectWorkspace.LoadModelAssetWithLimits(fullPath, host.Preferences.PmxMaxBytes, linked.Token),
            linked.Token);
        await coordinator.EnsureOnUiOwnerThreadAsync();

        if (host.RenderEngine is EditorClassicRenderEngine classic)
            asset = classic.PrepareModelAsset(asset, fullPath, linked.Token);

        var edit = GetOrCreateStagedEdit();
        RemoveAllModels = false;
        string name = !string.IsNullOrWhiteSpace(request.Name)
            ? request.Name
            : (string.IsNullOrWhiteSpace(asset.Model.Name) ? Path.GetFileNameWithoutExtension(fullPath) : asset.Model.Name);
        var item = edit.Composition.Add(name, fullPath, role, asset.Source, nameFollowsSource: string.IsNullOrWhiteSpace(request.Name));
        if (pos != Vector3.Zero || rot != Quaternion.Identity || scale != 1f)
        {
            edit.Composition.SetTransform(item.Id, pos, rot, scale);
            item = edit.Composition.Selected!;
        }

        edit.Lighting.SetModelRole(item.Key, role, role == ModelRole.Environment ? request.EnvironmentIndoor : null);
        if (role == ModelRole.Character && host.RenderEngine is EditorModernRenderEngine
            && scope.GrantedCapabilities.Contains(PluginCapabilities.WorkspaceLighting)
            && EditorLightPlacement.AddImportedCharacterFill(edit.Lighting, item) is Guid fillId)
        {
            LightingMutated = true;
            LastLightId = fillId;
        }

        var motion = new VmdMotion { ModelName = asset.Model.Name };
        var captured = EditorProjectWorkspace.CaptureMotion(motion, "motion.vmd", new());
        edit.Motions.Add(new SceneActorMotion(item.Id, asset.Model, captured?.Motion ?? motion, Asset: captured));

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        SceneMutated = true;
        LastSceneObjectId = item.Id;
        LastSceneChangeKind = "add-model";
        snapshotDirty = true;

        return StagedSnapshot.Scene.Models.Single(m => m.ObjectId == item.Id);
    }

    public void RemoveModel(Guid objectId)
    {
        RequireCapability(PluginCapabilities.WorkspaceScene);
        var edit = RequireExistingEdit();
        if (!edit.Composition.Objects.Any(o => o.Id == objectId))
            throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));

        var removedFillId = SceneLightingEditor.FindImportedCharacterFill(edit.Lighting.Snapshot, objectId);
        if (edit.Composition.Objects.Count == 1)
        {
            RemoveAllModels = true;
            stagedEdit = CreateEmptyCarryoverEdit(edit);
            if (removedFillId is { } id)
                stagedEdit.Lighting.Remove(id);
            StagedMappings.Clear();
            MappingsMutated = true;
        }
        else
        {
            edit.RemoveObject(objectId);
            if (StagedMappings.Remove(objectId))
                MappingsMutated = true;
        }

        PruneStagedDraftsForObject(objectId);
        if (removedFillId.HasValue)
        {
            LightingMutated = true;
            LastLightId = removedFillId;
        }

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        SceneMutated = true;
        LastSceneObjectId = objectId;
        LastSceneChangeKind = "remove-model";
        snapshotDirty = true;
    }

    private static SceneProjectEdit CreateEmptyCarryoverEdit(SceneProjectEdit previous)
    {
        var empty = SceneProjectEdit.CreateEmpty(previous.Settings);
        empty.SceneMotion = previous.SceneMotion;
        empty.Media.AddRange(previous.Media);
        empty.Lighting.ReplaceSnapshot(previous.Lighting.Snapshot, previous.Lighting.SelectedId);
        if (previous.HasSupportedRenderingStyles)
            empty.SetDefaultRenderingStyle(previous.RenderingStyles.DefaultStyle);
        return empty;
    }

    private void PruneStagedDraftsForObject(Guid objectId)
    {
        HostDraftActions.RemoveAll(entry => entry.ObjectId == objectId);
        foreach (var key in StagedHostBoneDrafts.Keys.Where(k => k.ObjectId == objectId).ToArray())
            StagedHostBoneDrafts.Remove(key);
        foreach (var key in StagedHostMorphDrafts.Keys.Where(k => k.ObjectId == objectId).ToArray())
            StagedHostMorphDrafts.Remove(key);

        if (StagedHeadlessDrafts.Actors.Any(a => a.ObjectId == objectId))
        {
            StagedHeadlessDrafts = new EditorPoseDraftPackage(
                StagedHeadlessDrafts.Version,
                StagedHeadlessDrafts.Actors.Where(a => a.ObjectId != objectId).ToImmutableArray());
            HeadlessDraftsMutated = true;
        }
    }

    public void SetModelTransform(Guid objectId, Vector3 position, Quaternion rotation, float scale)
    {
        RequireCapability(PluginCapabilities.WorkspaceScene);
        var edit = RequireExistingEdit();
        edit.Composition.SetTransform(objectId, position, rotation, scale);
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        SceneMutated = true;
        LastSceneObjectId = objectId;
        LastSceneChangeKind = "transform";
        snapshotDirty = true;
    }

    public void RenameModel(Guid objectId, string name)
    {
        RequireCapability(PluginCapabilities.WorkspaceScene);
        var edit = RequireExistingEdit();
        var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
            ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
        if (!EditorModelName.TryNormalize(name, obj.Name, out string normalized))
            throw new ArgumentException("Model name must be nonblank and contain no control characters.", nameof(name));
        if (normalized == obj.Name)
            return;
        edit.Composition.SetObjectMetadata(objectId, normalized, obj.Role);
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        SceneMutated = true;
        LastSceneObjectId = objectId;
        LastSceneChangeKind = "rename";
        snapshotDirty = true;
    }

    public void SetModelPurpose(Guid objectId, WorkspaceModelRole role, bool? environmentIndoor = null)
    {
        RequireCapability(PluginCapabilities.WorkspaceScene);
        var edit = RequireExistingEdit();
        var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
            ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
        var appRole = (ModelRole)role;
        var previousPurpose = SceneModelShadingPolicy.ResolvePurpose(obj, edit.Lighting.ModelRoles);
        bool physicalStage = appRole == ModelRole.Environment
            && !environmentIndoor.HasValue
            && previousPurpose.PhysicalStage;
        // Validate and update lighting role first so invalid role/environmentIndoor combinations
        // never leave Composition.Role partially mutated.
        edit.Lighting.SetModelRole(obj.Key, appRole, environmentIndoor, physicalStage);
        edit.Composition.SetObjectMetadata(objectId, obj.Name, appRole);
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        SceneMutated = true;
        LastSceneObjectId = objectId;
        LastSceneChangeKind = "purpose";
        snapshotDirty = true;
    }

    public void SetModelVisibility(Guid objectId, bool visible)
    {
        RequireCapability(PluginCapabilities.WorkspaceScene);
        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        uint frame = (uint)Math.Max(0, (long)Math.Floor(coordinator.ResolveCurrentFrame()));
        var actor = edit.Motions[idx];
        var existingIk = actor.Motion.IkKeyframes.LastOrDefault(k => k.Frame == frame);
        var record = new VmdIkKeyframe
        {
            Frame = frame,
            Visible = visible,
            Switches = existingIk?.Switches ?? Array.Empty<VmdIkSwitch>()
        };
        var editor = new MotionEditor(actor.Motion);
        var plan = editor.PrepareRegister(new VmdMotion { IkKeyframes = [record] });
        CheckRegistration(plan.Conflicts.Count, plan.InsertsNewAddress, frameBound: false);
        editor.Apply(plan, confirmOverwrite: true);
        edit.Motions[idx] = host.CaptureActorMotion(actor, editor.ExportMotion());

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        SceneMutated = true;
        LastSceneObjectId = objectId;
        LastSceneChangeKind = "visibility";
        snapshotDirty = true;
    }

    // --- workspace.materials ---

    public void SetDefaultStyle(string styleId)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        if (!string.Equals(styleId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal))
            RequireModernEngine(nameof(SetDefaultStyle));
        var edit = RequireExistingEdit();
        var styleRef = new RenderingPresetReference(styleId);
        ValidateStyleCompatibility(styleRef, edit.Composition.Objects.Where(o =>
            !edit.HasSupportedRenderingStyles || !edit.RenderingStyles.ModelOverrides.ContainsKey(o.Id)));
        edit.SetDefaultRenderingStyle(styleRef);
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        StyleChanged = true;
        MaterialMutated = true;
        LastStyleId = styleId;
        snapshotDirty = true;
    }

    public void SetModelStyleOverride(Guid objectId, string? styleId)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        if (styleId is not null && !string.Equals(styleId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal))
            RequireModernEngine(nameof(SetModelStyleOverride));
        var edit = RequireExistingEdit();
        var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
            ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
        RenderingPresetReference? styleRef = styleId is null ? null : new RenderingPresetReference(styleId);
        var effectiveRef = styleRef ?? (edit.HasSupportedRenderingStyles
            ? edit.RenderingStyles.DefaultStyle
            : RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd));
        ValidateStyleCompatibility(effectiveRef, [obj]);
        edit.SetModelRenderingStyle(objectId, styleRef);
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        StyleChanged = true;
        MaterialMutated = true;
        LastMaterialObjectId = objectId;
        LastStyleId = styleId;
        snapshotDirty = true;
    }

    public void SetGuessMaterialRoles(bool enabled)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        if (!enabled)
            RequireModernEngine(nameof(SetGuessMaterialRoles));
        if (StagedGuessMaterialRoles == enabled)
            return;
        var edit = GetOrCreateStagedEdit();
        var targets = edit.Composition.Objects.Select(static item => new D3D12MaterialBindingRoleTarget(
            item.Id,
            item.Name,
            item.Role == ModelRole.Character,
            item.Source));
        var nextMappings = D3D12MaterialBindingProfile.ApplyGuessMaterialRoles(targets, StagedMappings, enabled);

        StagedMappings.Clear();
        foreach (var pair in nextMappings)
            StagedMappings[pair.Key] = pair.Value;

        StagedGuessMaterialRoles = enabled;
        MappingsMutated = true;
        MaterialMutated = true;
        snapshotDirty = true;
    }

    public void SetStyleGlobalParameters(string styleId, StyleMaterialBindingData parameters)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        RequireModernEngine(nameof(SetStyleGlobalParameters));
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentNullException.ThrowIfNull(parameters);
        var detached = D3D12ViewRendererHost.DetachBindingData(parameters);
        StagedStyleGlobals[styleId] = detached;
        MaterialMutated = true;
        LastStyleId = styleId;
        snapshotDirty = true;
    }

    public void SetMaterialRole(Guid objectId, int materialIndex, StyleMaterialRole? role)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        RequireModernEngine(nameof(SetMaterialRole));
        UpdateMaterialRow(objectId, materialIndex, existing => D3D12MaterialBindingProfileRow.Create(
            materialIndex,
            role.HasValue ? D3D12ViewRendererHost.ToViewRole(role.Value) : ViewCharacterMaterialRole.Body,
            existing?.FaceNormalShadeStrength ?? 0.35f,
            existing?.FaceGeometricShadowStrength ?? 1f,
            existing?.EyeGeometricShadowStrength ?? 0.2f,
            existing?.ViewPmxMaterialTreatment,
            existing?.PluginBindings,
            existing?.TextureGuards,
            explicitRole: role.HasValue,
            emissionColor: existing?.EmissionColor));
    }

    public void SetMaterialBindings(Guid objectId, int materialIndex, IReadOnlyList<StyleMaterialBindingData> bindings)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        RequireModernEngine(nameof(SetMaterialBindings));
        ArgumentNullException.ThrowIfNull(bindings);
        var detached = bindings.Select(b =>
        {
            ArgumentNullException.ThrowIfNull(b);
            return D3D12ViewRendererHost.DetachBindingData(b);
        }).ToArray();

        string? pipelineId = detached.FirstOrDefault()?.StyleId;
        UpdateMaterialRow(objectId, materialIndex, existing => D3D12MaterialBindingProfileRow.Create(
            materialIndex,
            existing?.ViewRole ?? ViewCharacterMaterialRole.Body,
            existing?.FaceNormalShadeStrength ?? 0.35f,
            existing?.FaceGeometricShadowStrength ?? 1f,
            existing?.EyeGeometricShadowStrength ?? 0.2f,
            existing?.ViewPmxMaterialTreatment,
            detached,
            existing?.TextureGuards,
            explicitRole: existing?.ExplicitRole ?? false,
            emissionColor: existing?.EmissionColor),
            pipelineIdOverride: pipelineId);
    }

    public void SetMaterialTreatment(
        Guid objectId,
        int materialIndex,
        StyleMaterialTreatmentParameters? treatmentOverride,
        StyleFaceEyeDefaults? faceEyeOverride = null,
        float? outlineWidthOverride = null)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        RequireModernEngine(nameof(SetMaterialTreatment));
        ViewPmxMaterialTreatment? viewTreatment = treatmentOverride is null
            ? null
            : new ViewPmxMaterialTreatment(
                treatmentOverride.Saturation,
                treatmentOverride.TransitionWidthScale,
                treatmentOverride.ValueContrast,
                treatmentOverride.ShadeGamma,
                treatmentOverride.HairHighlightStrength,
                treatmentOverride.HairHighlightWidth);
        viewTreatment?.Validate();

        UpdateMaterialRow(objectId, materialIndex, existing =>
        {
            var role = existing?.ViewRole ?? ViewCharacterMaterialRole.Body;
            bool explicitRole = existing?.ExplicitRole ?? false;
            if (viewTreatment is not null && !explicitRole)
            {
                role = viewTreatment.HairHighlightStrength > 0f ? ViewCharacterMaterialRole.Hair : ViewCharacterMaterialRole.Body;
                explicitRole = true;
            }

            return D3D12MaterialBindingProfileRow.Create(
                materialIndex,
                role,
                faceEyeOverride?.FaceNormalShadeStrength ?? existing?.FaceNormalShadeStrength ?? 0.35f,
                faceEyeOverride?.FaceGeometricShadowStrength ?? existing?.FaceGeometricShadowStrength ?? 1f,
                faceEyeOverride?.EyeGeometricShadowStrength ?? existing?.EyeGeometricShadowStrength ?? 0.2f,
                viewTreatment,
                existing?.PluginBindings,
                existing?.TextureGuards,
                explicitRole: explicitRole,
                emissionColor: existing?.EmissionColor);
        },
        outlineWidthOverride: (materialIndex, outlineWidthOverride));
    }

    public void SetPostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries)
    {
        RequireCapability(PluginCapabilities.WorkspaceMaterials);
        RequireModernEngine(nameof(SetPostProcessStack));
        ArgumentNullException.ThrowIfNull(entries);
        var copy = entries.Select(WorkspaceSnapshotBuilder.DetachPostProcessEntry).ToList();
        StagedPostProcess.Clear();
        StagedPostProcess.AddRange(copy);
        MaterialMutated = true;
        snapshotDirty = true;
    }

    // --- workspace.animation ---

    public void SetModelAnimationFlags(Guid objectId, bool? ikEnabled = null, bool? morphsEnabled = null, bool? physicsEnabled = null)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var actor = edit.Motions[idx];
        edit.Motions[idx] = actor with
        {
            IkEnabled = ikEnabled ?? actor.IkEnabled,
            MorphsEnabled = morphsEnabled ?? actor.MorphsEnabled,
            PhysicsEnabled = physicsEnabled ?? actor.PhysicsEnabled
        };
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "flags";
        snapshotDirty = true;
    }

    public void SetBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var model = edit.Motions[idx].Model;
        if ((uint)boneIndex >= (uint)model.Bones.Count)
            throw new ArgumentOutOfRangeException(nameof(boneIndex));
        ValidateFinite(translation, nameof(translation));
        ValidateNonZeroQuaternion(rotation, nameof(rotation));

        if (host.HostBridge is { } bridge)
        {
            HostDraftActions.Add((objectId, new(DraftChannelKind.Bone, objectId, boneIndex), () => bridge.PrepareBonePoseDraft(objectId, boneIndex, translation, rotation)));
            StagedHostBoneDrafts[(objectId, boneIndex)] = (false, translation, rotation);
        }
        else
        {
            int frame = (int)Math.Max(0, (long)Math.Floor(coordinator.HeadlessCurrentFrame));
            StagedHeadlessDrafts = UpdateHeadlessBoneDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, boneIndex, translation, rotation, clear: false);
            HeadlessDraftsMutated = true;
        }

        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "bone-draft";
        snapshotDirty = true;
    }

    public void ClearBonePoseDraft(Guid objectId, int boneIndex)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var model = edit.Motions[idx].Model;
        if ((uint)boneIndex >= (uint)model.Bones.Count)
            throw new ArgumentOutOfRangeException(nameof(boneIndex));

        if (host.HostBridge is { } bridge)
        {
            HostDraftActions.Add((objectId, new(DraftChannelKind.Bone, objectId, boneIndex), () => bridge.PrepareClearBonePoseDraft(objectId, boneIndex)));
            StagedHostBoneDrafts[(objectId, boneIndex)] = (true, Vector3.Zero, Quaternion.Identity);
        }
        else
        {
            int frame = (int)Math.Max(0, (long)Math.Floor(coordinator.HeadlessCurrentFrame));
            StagedHeadlessDrafts = UpdateHeadlessBoneDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, boneIndex, Vector3.Zero, Quaternion.Identity, clear: true);
            HeadlessDraftsMutated = true;
        }

        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "bone-draft-clear";
        snapshotDirty = true;
    }

    public void SetMorphPoseDraft(Guid objectId, int morphIndex, float weight)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var model = edit.Motions[idx].Model;
        if ((uint)morphIndex >= (uint)model.Morphs.Count)
            throw new ArgumentOutOfRangeException(nameof(morphIndex));
        if (!float.IsFinite(weight))
            throw new ArgumentOutOfRangeException(nameof(weight), "Morph weight must be finite.");

        if (host.HostBridge is { } bridge)
        {
            HostDraftActions.Add((objectId, new(DraftChannelKind.Morph, objectId, morphIndex), () => bridge.PrepareMorphPoseDraft(objectId, morphIndex, weight)));
            StagedHostMorphDrafts[(objectId, morphIndex)] = (false, weight);
        }
        else
        {
            int frame = (int)Math.Max(0, (long)Math.Floor(coordinator.HeadlessCurrentFrame));
            StagedHeadlessDrafts = UpdateHeadlessMorphDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, morphIndex, weight, clear: false);
            HeadlessDraftsMutated = true;
        }

        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "morph-draft";
        snapshotDirty = true;
    }

    public void ClearMorphPoseDraft(Guid objectId, int morphIndex)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var model = edit.Motions[idx].Model;
        if ((uint)morphIndex >= (uint)model.Morphs.Count)
            throw new ArgumentOutOfRangeException(nameof(morphIndex));

        if (host.HostBridge is { } bridge)
        {
            HostDraftActions.Add((objectId, new(DraftChannelKind.Morph, objectId, morphIndex), () => bridge.PrepareClearMorphPoseDraft(objectId, morphIndex)));
            StagedHostMorphDrafts[(objectId, morphIndex)] = (true, 0f);
        }
        else
        {
            int frame = (int)Math.Max(0, (long)Math.Floor(coordinator.HeadlessCurrentFrame));
            StagedHeadlessDrafts = UpdateHeadlessMorphDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, morphIndex, 0f, clear: true);
            HeadlessDraftsMutated = true;
        }

        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "morph-draft-clear";
        snapshotDirty = true;
    }

    public void RegisterBoneKeyframes(Guid objectId, IReadOnlyList<BoneKeyframeData> keyframes)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentNullException.ThrowIfNull(keyframes);
        if (keyframes.Count == 0)
            return;

        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var actor = edit.Motions[idx];
        string actorModelName = string.IsNullOrWhiteSpace(actor.Model.Name) ? "Model" : actor.Model.Name;
        var neutralMotion = new NeutralImportedMotion(
            actorModelName,
            keyframes.Select(k => new NeutralImportedBoneKeyframe(k.BoneName, k.Frame, k.Translation, k.Rotation, k.Interpolation)).ToArray(),
            Array.Empty<NeutralImportedMorphKeyframe>());
        var (vmd, _) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutralMotion, actorModelName);
        var editor = new MotionEditor(actor.Motion);
        var plan = editor.PrepareRegister(vmd!);
        CheckRegistration(plan.Conflicts.Count, plan.InsertsNewAddress);
        editor.Apply(plan, confirmOverwrite: true);
        edit.Motions[idx] = host.CaptureActorMotion(actor, editor.ExportMotion());

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "register-bones";
        snapshotDirty = true;
    }

    public void RemoveBoneKeyframes(Guid objectId, string boneName, IReadOnlyList<uint> frames)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentException.ThrowIfNullOrWhiteSpace(boneName);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            return;

        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var actor = edit.Motions[idx];
        var editor = new MotionEditor(actor.Motion);
        var plan = editor.PrepareDelete(frames.Select(f => KeyframeAddress.Bone(boneName, f)));
        editor.Apply(plan, confirmOverwrite: true);
        edit.Motions[idx] = host.CaptureActorMotion(actor, editor.ExportMotion());

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "remove-bones";
        snapshotDirty = true;
    }

    public void RegisterMorphKeyframes(Guid objectId, IReadOnlyList<MorphKeyframeData> keyframes)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentNullException.ThrowIfNull(keyframes);
        if (keyframes.Count == 0)
            return;

        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var actor = edit.Motions[idx];
        string actorModelName = string.IsNullOrWhiteSpace(actor.Model.Name) ? "Model" : actor.Model.Name;
        var neutralMotion = new NeutralImportedMotion(
            actorModelName,
            Array.Empty<NeutralImportedBoneKeyframe>(),
            keyframes.Select(k => new NeutralImportedMorphKeyframe(k.MorphName, k.Frame, k.Weight)).ToArray());
        var (vmd, _) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutralMotion, actorModelName);
        var editor = new MotionEditor(actor.Motion);
        var plan = editor.PrepareRegister(vmd!);
        CheckRegistration(plan.Conflicts.Count, plan.InsertsNewAddress);
        editor.Apply(plan, confirmOverwrite: true);
        edit.Motions[idx] = host.CaptureActorMotion(actor, editor.ExportMotion());

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "register-morphs";
        snapshotDirty = true;
    }

    public void RemoveMorphKeyframes(Guid objectId, string morphName, IReadOnlyList<uint> frames)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentException.ThrowIfNullOrWhiteSpace(morphName);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            return;

        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var actor = edit.Motions[idx];
        var editor = new MotionEditor(actor.Motion);
        var plan = editor.PrepareDelete(frames.Select(f => KeyframeAddress.Morph(morphName, f)));
        editor.Apply(plan, confirmOverwrite: true);
        edit.Motions[idx] = host.CaptureActorMotion(actor, editor.ExportMotion());

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "remove-morphs";
        snapshotDirty = true;
    }

    public void RegisterIkKeyframe(Guid objectId, IkKeyframeData keyframe)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentNullException.ThrowIfNull(keyframe);

        var edit = RequireExistingEdit();
        int idx = FindActorIndex(edit, objectId);
        var actor = edit.Motions[idx];
        var switches = keyframe.Switches?.Select(s => new VmdIkSwitch(s.Key, s.Value)).ToArray() ?? Array.Empty<VmdIkSwitch>();
        var editor = new MotionEditor(actor.Motion);
        var plan = editor.PrepareRegister(new VmdMotion
        {
            IkKeyframes = [new VmdIkKeyframe { Frame = keyframe.Frame, Visible = keyframe.Visible, Switches = switches }]
        });
        CheckRegistration(plan.Conflicts.Count, plan.InsertsNewAddress);
        editor.Apply(plan, confirmOverwrite: true);
        edit.Motions[idx] = host.CaptureActorMotion(actor, editor.ExportMotion());

        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        AnimationMutated = true;
        LastAnimationObjectId = objectId;
        LastAnimationChangeKind = "register-ik";
        snapshotDirty = true;
    }

    internal Action<bool>? CheckOverwrite { get; set; }
    internal bool ReplacedKey { get; private set; }
    internal bool InsertedKey { get; private set; }

    private void CheckRegistration(int conflictCount, bool insertsKey, bool frameBound = true)
    {
        InsertedKey |= insertsKey;
        if (conflictCount == 0) return;
        CheckOverwrite?.Invoke(frameBound);
        ReplacedKey = true;
    }

    public void SetCameraPose(CameraSnapshot pose, bool registerKeyframe = false, uint? frame = null, ReadOnlyMemory<byte> interpolation = default)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentNullException.ThrowIfNull(pose);
        ValidateFinite(pose.LookAt, nameof(pose.LookAt));
        ValidateFinite(pose.AngleRadians, nameof(pose.AngleRadians));
        if (!float.IsFinite(pose.Distance) || !float.IsFinite(pose.FovDegrees))
            throw new ArgumentOutOfRangeException(nameof(pose), "Camera distance and FOV must be finite.");
        if (!float.IsFinite(pose.ViewOffset.X) || !float.IsFinite(pose.ViewOffset.Y))
            throw new ArgumentOutOfRangeException(nameof(pose), "Camera ViewOffset must be finite.");
        var pmmPose = new PmmCameraPose(
            pose.LookAt,
            pose.AngleRadians,
            pose.Distance,
            pose.FovDegrees,
            pose.Perspective,
            IgnoreParentRotation: pose.IgnoreParentRotation,
            ViewOffset: pose.ViewOffset);
        _ = pmmPose.CreateCamera().ViewProjection(1, 1);

        uint currentIntFrame = (uint)Math.Max(0, (long)Math.Floor(coordinator.ResolveCurrentFrame()));
        if (registerKeyframe)
        {
            var edit = RequireExistingEdit();
            uint targetFrame = frame ?? currentIntFrame;
            // A pose-only replacement must preserve the incoming segment, including earlier edits in this transaction.
            if (interpolation.IsEmpty &&
                edit.SceneMotion?.Motion.CameraKeyframes.LastOrDefault(key => key.Frame == targetFrame) is { } previous)
                interpolation = previous.Interpolation.ToArray();

            // VMD camera keyframes have no separate ViewOffset field; fold ViewOffset into LookAt
            // via PmmCameraPose.ToKeyframePose() so the registered keyframe preserves exact camera framing.
            var keyPose = pmmPose.ToKeyframePose();
            var neutral = new NeutralImportedMotion(
                "カメラ・照明",
                [],
                [],
                CameraKeyframes: [new NeutralImportedCameraKeyframe(
                    targetFrame,
                    keyPose.LookAt,
                    keyPose.Angle,
                    keyPose.Distance,
                    keyPose.Fov,
                    keyPose.Perspective,
                    interpolation)]);
            RegisterSceneTrackKeyframe(edit, neutral, frame.HasValue);
            if (targetFrame == currentIntFrame)
            {
                StagedCameraDraftOverride = null;
                CameraDraftOverrideSet = true;
                if (host.HostBridge is { } bridge)
                    HostDraftActions.Add((null, new(DraftChannelKind.Camera, Guid.Empty, 0), () => bridge.PrepareCameraDraft(pose, clearDraft: true)));
            }
        }
        else
        {
            StagedCameraDraftOverride = pose;
            CameraDraftOverrideSet = true;
            if (host.HostBridge is { } bridge)
                HostDraftActions.Add((null, new(DraftChannelKind.Camera, Guid.Empty, 0), () => bridge.PrepareCameraDraft(pose, clearDraft: false)));
        }

        AnimationMutated = true;
        LastAnimationChangeKind = "camera";
        snapshotDirty = true;
    }

    public void SetMainLightPose(LightSnapshot pose, bool registerKeyframe = false, uint? frame = null)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentNullException.ThrowIfNull(pose);
        ValidateFinite(pose.Color, nameof(pose.Color));
        ValidateFinite(pose.Direction, nameof(pose.Direction));

        uint currentIntFrame = (uint)Math.Max(0, (long)Math.Floor(coordinator.ResolveCurrentFrame()));
        if (registerKeyframe)
        {
            var edit = RequireExistingEdit();
            uint targetFrame = frame ?? currentIntFrame;
            var neutral = new NeutralImportedMotion(
                "カメラ・照明",
                [],
                [],
                LightKeyframes: [new NeutralImportedLightKeyframe(targetFrame, pose.Color, pose.Direction)]);
            RegisterSceneTrackKeyframe(edit, neutral, frame.HasValue);
            if (targetFrame == currentIntFrame)
            {
                StagedMainLightDraftOverride = null;
                MainLightDraftOverrideSet = true;
                if (host.HostBridge is { } bridge)
                    HostDraftActions.Add((null, new(DraftChannelKind.MainLight, Guid.Empty, 0), () => bridge.PrepareMainLightDraft(pose, clearDraft: true)));
            }
        }
        else
        {
            StagedMainLightDraftOverride = pose;
            MainLightDraftOverrideSet = true;
            if (host.HostBridge is { } bridge)
                HostDraftActions.Add((null, new(DraftChannelKind.MainLight, Guid.Empty, 0), () => bridge.PrepareMainLightDraft(pose, clearDraft: false)));
        }

        AnimationMutated = true;
        LastAnimationChangeKind = "main-light";
        snapshotDirty = true;
    }

    public void SetSelfShadowPose(SelfShadowSnapshot pose, bool registerKeyframe = false, uint? frame = null)
    {
        RequireCapability(PluginCapabilities.WorkspaceAnimation);
        ArgumentNullException.ThrowIfNull(pose);
        if (pose.Mode > 2 || !float.IsFinite(pose.Distance))
            throw new ArgumentOutOfRangeException(nameof(pose), "SelfShadow mode must be 0..2 and distance must be finite.");

        uint currentIntFrame = (uint)Math.Max(0, (long)Math.Floor(coordinator.ResolveCurrentFrame()));
        if (registerKeyframe)
        {
            var edit = RequireExistingEdit();
            uint targetFrame = frame ?? currentIntFrame;
            var neutral = new NeutralImportedMotion(
                "カメラ・照明",
                [],
                [],
                SelfShadowKeyframes: [new NeutralImportedSelfShadowKeyframe(targetFrame, pose.Mode, pose.Distance)]);
            RegisterSceneTrackKeyframe(edit, neutral, frame.HasValue);
            if (targetFrame == currentIntFrame)
            {
                StagedSelfShadowDraftOverride = null;
                SelfShadowDraftOverrideSet = true;
                if (host.HostBridge is { } bridge)
                    HostDraftActions.Add((null, new(DraftChannelKind.SelfShadow, Guid.Empty, 0), () => bridge.PrepareSelfShadowDraft(pose, clearDraft: true)));
            }
        }
        else
        {
            StagedSelfShadowDraftOverride = pose;
            SelfShadowDraftOverrideSet = true;
            if (host.HostBridge is { } bridge)
                HostDraftActions.Add((null, new(DraftChannelKind.SelfShadow, Guid.Empty, 0), () => bridge.PrepareSelfShadowDraft(pose, clearDraft: false)));
        }

        AnimationMutated = true;
        LastAnimationChangeKind = "self-shadow";
        snapshotDirty = true;
    }

    private void RegisterSceneTrackKeyframe(SceneProjectEdit edit, NeutralImportedMotion neutral, bool frameBound)
    {
        var (_, sceneVmd) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutral, "カメラ・照明");
        var currentScene = edit.SceneMotion?.Motion ?? new VmdMotion { ModelName = "カメラ・照明" };
        var sceneEditor = new SceneTrackEditor(currentScene);
        var plan = sceneEditor.PrepareRegister(sceneVmd!);
        CheckRegistration(plan.Conflicts.Count, plan.Conflicts.Count == 0, frameBound);
        sceneEditor.Apply(plan, confirmOverwrite: true);
        var nextMotion = sceneEditor.ExportMotion();
        edit.SceneMotion = SceneMotionAsset.FromMotion(
            nextMotion,
            edit.SceneMotion?.Name ?? "scene.vmd",
            new VmdWriteOptions { AnsiCodePage = edit.SceneMotion?.AnsiCodePage ?? 932 });
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
    }

    // --- workspace.lighting ---

    public Guid AddNativeLight(NativeLightSnapshot light)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(AddNativeLight));
        ArgumentNullException.ThrowIfNull(light);
        var edit = RequireExistingEdit();
        Guid id = light.Id == Guid.Empty ? Guid.NewGuid() : light.Id;
        edit.Lighting.Add(ToCoreNativeLight(light with { Id = id }));
        sceneProjectEdited = true;
        LightingMutated = true;
        LastLightId = id;
        snapshotDirty = true;
        return id;
    }

    public void UpdateNativeLight(NativeLightSnapshot light)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(UpdateNativeLight));
        ArgumentNullException.ThrowIfNull(light);
        var edit = RequireExistingEdit();
        bool isAutoGeneratedPhysicalStage = edit.Lighting.Lights
            .FirstOrDefault(existing => existing.Id == light.Id)?.IsAutoGeneratedPhysicalStage ?? false;
        edit.Lighting.Update(ToCoreNativeLight(light, isAutoGeneratedPhysicalStage));
        sceneProjectEdited = true;
        LightingMutated = true;
        LastLightId = light.Id;
        snapshotDirty = true;
    }

    public void RemoveNativeLight(Guid lightId)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(RemoveNativeLight));
        var edit = RequireExistingEdit();
        if (!edit.Lighting.Remove(lightId))
            throw new ArgumentException($"Native light '{lightId:D}' was not found.", nameof(lightId));
        sceneProjectEdited = true;
        LightingMutated = true;
        LastLightId = lightId;
        snapshotDirty = true;
    }

    public Guid AddLightGroup(string name, bool enabled = true, float intensity = 1f)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(AddLightGroup));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var edit = RequireExistingEdit();
        Guid id = Guid.NewGuid();
        edit.Lighting.AddGroup(new SceneLightGroup(id, name, enabled, intensity));
        sceneProjectEdited = true;
        LightingMutated = true;
        LastGroupId = id;
        snapshotDirty = true;
        return id;
    }

    public void UpdateLightGroup(LightGroupSnapshot group)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(UpdateLightGroup));
        ArgumentNullException.ThrowIfNull(group);
        var edit = RequireExistingEdit();
        edit.Lighting.UpdateGroup(new SceneLightGroup(group.Id, group.Name, group.Enabled, group.Intensity));
        sceneProjectEdited = true;
        LightingMutated = true;
        LastGroupId = group.Id;
        snapshotDirty = true;
    }

    public void RemoveLightGroup(Guid groupId)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(RemoveLightGroup));
        var edit = RequireExistingEdit();
        if (!edit.Lighting.RemoveGroup(groupId))
            throw new ArgumentException($"Light group '{groupId:D}' was not found.", nameof(groupId));
        sceneProjectEdited = true;
        LightingMutated = true;
        LastGroupId = groupId;
        snapshotDirty = true;
    }

    public void AssignLightsToGroup(IReadOnlyList<Guid> lightIds, Guid? groupId)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(AssignLightsToGroup));
        ArgumentNullException.ThrowIfNull(lightIds);
        var edit = RequireExistingEdit();
        edit.Lighting.AssignToGroup(lightIds, groupId);
        sceneProjectEdited = true;
        LightingMutated = true;
        LastGroupId = groupId;
        snapshotDirty = true;
    }

    public void SetLightingSettings(float environmentStrength, float exposureEv)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        RequireModernEngine(nameof(SetLightingSettings));
        var edit = RequireExistingEdit();
        edit.Lighting.UpdateSettings(new SceneLightingSettings(environmentStrength, exposureEv));
        sceneProjectEdited = true;
        LightingMutated = true;
        snapshotDirty = true;
    }

    public void SetSkyEnvironment(SkyEnvironmentConfig config)
    {
        RequireCapability(PluginCapabilities.WorkspaceLighting);
        ArgumentNullException.ThrowIfNull(config);
        if (config.Enabled || !string.IsNullOrWhiteSpace(config.EnvironmentId) || config.Parameters is not null)
            RequireModernEngine(nameof(SetSkyEnvironment));
        StagedSky = WorkspaceSnapshotBuilder.DetachSkyEnvironment(config);
        LightingMutated = true;
        snapshotDirty = true;
    }

    // --- workspace.settings ---

    public void UpdateProjectSettings(ProjectSettingsUpdate update)
    {
        RequireCapability(PluginCapabilities.WorkspaceSettings);
        ArgumentNullException.ThrowIfNull(update);
        var edit = RequireExistingEdit();
        var cur = edit.Settings;
        var curPhys = cur.Physics;
        var nextPhys = curPhys with
        {
            Backend = update.PhysicsBackend.HasValue ? (ProjectPhysicsBackend)update.PhysicsBackend.Value : curPhys.Backend,
            SharedWorld = update.SharedPhysicsWorld ?? curPhys.SharedWorld,
            CoupledSoftBodies = update.CoupledSoftBodies ?? curPhys.CoupledSoftBodies,
            GravityX = update.Gravity?.X ?? curPhys.GravityX,
            GravityY = update.Gravity?.Y ?? curPhys.GravityY,
            GravityZ = update.Gravity?.Z ?? curPhys.GravityZ,
            GroundEnabled = update.GroundEnabled ?? curPhys.GroundEnabled
        };
        var bg = update.BackgroundColor;
        var next = cur with
        {
            Width = update.Width ?? cur.Width,
            Height = update.Height ?? cur.Height,
            FpsNumerator = update.FpsNumerator ?? cur.FpsNumerator,
            FpsDenominator = update.FpsDenominator ?? cur.FpsDenominator,
            Physics = nextPhys,
            SelfShadowEnabled = update.SelfShadowEnabled ?? cur.SelfShadowEnabled,
            GroundShadowEnabled = update.GroundShadowEnabled ?? cur.GroundShadowEnabled,
            OutlineEnabled = update.OutlineEnabled ?? cur.OutlineEnabled,
            BackgroundRed = bg?.X ?? cur.BackgroundRed,
            BackgroundGreen = bg?.Y ?? cur.BackgroundGreen,
            BackgroundBlue = bg?.Z ?? cur.BackgroundBlue,
            BackgroundAlpha = bg?.W ?? cur.BackgroundAlpha
        };
        next.Validate();
        edit.Settings = next;
        sceneProjectEdited = true;
        nonLightingSessionMutated = true;
        snapshotDirty = true;
    }

    public void SetSelection(SelectionUpdate update)
    {
        RequireCapability(PluginCapabilities.WorkspaceSettings);
        ArgumentNullException.ThrowIfNull(update);
        PendingSelectionUpdate = update;
        StagedSelection = WorkspacePluginTransactionCoordinator.ApplySelectionUpdate(StagedSelection, update);
        snapshotDirty = true;
    }

    internal List<(bool PrePrepared, Func<Func<Action<bool>>> Prepare, Func<Action<bool>>? Apply)> PrepareHostDraftApplies()
    {
        var seenChannels = new HashSet<DraftChannelKey>();
        var prepared = new List<(bool PrePrepared, Func<Func<Action<bool>>> Prepare, Func<Action<bool>>? Apply)>(HostDraftActions.Count);
        foreach (var (_, channel, prepare) in HostDraftActions)
        {
            if (seenChannels.Add(channel))
                prepared.Add((true, prepare, prepare()));
            else
                prepared.Add((false, prepare, null));
        }

        return prepared;
    }

    internal void CommitPreparedHostDraftActions(
        List<(bool PrePrepared, Func<Func<Action<bool>>> Prepare, Func<Action<bool>>? Apply)> prepared,
        List<Action<bool>> executedUndoRedo)
    {
        foreach (var entry in prepared)
        {
            var apply = entry.PrePrepared ? entry.Apply! : entry.Prepare();
            executedUndoRedo.Add(apply());
        }
    }

    private SceneProjectEdit RequireExistingEdit()
        => RemoveAllModels || stagedEdit is null
            ? throw new InvalidOperationException("No project is currently open.")
            : stagedEdit;

    private static int FindActorIndex(SceneProjectEdit edit, Guid objectId)
    {
        int idx = edit.Motions.FindIndex(m => m.ObjectId == objectId);
        if (idx < 0)
            throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
        return idx;
    }

    private void ValidateStyleCompatibility(RenderingPresetReference style, IEnumerable<EditableSceneObject> models)
    {
        var selected = host.StyleCatalog.FindPreset(style.StableId);
        if (!selected.IsAvailable || selected.Definition is null)
            throw new NotSupportedException($"Rendering style '{style.StableId}' is unavailable: {selected.Diagnostic}");
        foreach (var obj in models)
        {
            if (!StagedMappings.TryGetValue(obj.Id, out var profile))
                continue;
            _ = D3D12MaterialBindingProfileResolver.Resolve(profile, obj.Source, obj.Id, selected.Definition.PipelineId, host.StyleCatalog);
        }
    }

    private void UpdateMaterialRow(
        Guid objectId,
        int materialIndex,
        Func<D3D12MaterialBindingProfileRow?, D3D12MaterialBindingProfileRow> updateRow,
        string? pipelineIdOverride = null,
        (int Index, float? Scale)? outlineWidthOverride = null)
    {
        var edit = RequireExistingEdit();
        var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
            ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
        if (materialIndex < 0 || materialIndex >= obj.Source.Materials.Count)
            throw new ArgumentOutOfRangeException(nameof(materialIndex));

        var layout = D3D12MaterialBindingLayout.Capture(obj.Source);
        StagedMappings.TryGetValue(objectId, out var existing);
        var rows = existing?.Materials.ToList() ?? [];
        int rowIdx = rows.FindIndex(r => r.LocalMaterialIndex == materialIndex);
        var updatedRow = updateRow(rowIdx >= 0 ? rows[rowIdx] : null);
        updatedRow.Validate();
        if (rowIdx >= 0)
            rows[rowIdx] = updatedRow;
        else
            rows.Add(updatedRow);

        var outlines = existing?.OutlineWidths.ToList() ?? [];
        if (outlineWidthOverride is { } ow)
        {
            outlines.RemoveAll(o => o.LocalMaterialIndex == ow.Index);
            if (ow.Scale.HasValue)
                outlines.Add(new D3D12MaterialBindingProfileOutline(ow.Index, ow.Scale.Value));
        }

        string profileName = existing?.Name ?? D3D12MaterialBindingProfile.SanitizeName(obj.Name, "model");

        StagedMappings[objectId] = new D3D12MaterialBindingProfile(
            existing?.StableId ?? $"plugin-edit-{objectId:N}",
            profileName,
            layout.Fingerprint,
            rows,
            layout.Version,
            outlines,
            pipelineIdOverride ?? existing?.PipelineId,
            existing?.GuessMaterialRoles ?? StagedGuessMaterialRoles);

        MappingsMutated = true;
        MaterialMutated = true;
        LastMaterialObjectId = objectId;
        LastMaterialIndex = materialIndex;
        snapshotDirty = true;
    }

    private static NativeSceneLight ToCoreNativeLight(NativeLightSnapshot l, bool isAutoGeneratedPhysicalStage = false)
    {
        SceneLightParent? parent = l.ParentObjectId is { } objId
            ? new SceneLightParent(objId, l.ParentBoneIndex)
            : null;
        SceneLightReceivers? receivers = l.ReceiverMode == NativeLightReceiverMode.All
            ? null
            : new SceneLightReceivers((SceneLightReceiverMode)l.ReceiverMode, l.ReceiverObjectIds ?? Array.Empty<Guid>());
        return new NativeSceneLight(
            l.Id,
            l.Name,
            (SceneLightKind)l.Kind,
            l.Position,
            l.Rotation,
            l.Color,
            l.Intensity,
            l.Range,
            l.InnerConeRadians,
            l.OuterConeRadians,
            l.Enabled,
            l.CastShadows,
            l.GroupId,
            parent,
            receivers,
            l.AreaSize,
            l.AimDistance,
            isAutoGeneratedPhysicalStage);
    }

    private static EditorPoseDraftPackage UpdateHeadlessBoneDraft(
        EditorPoseDraftPackage current,
        SceneActorMotion actor,
        int frame,
        int boneIndex,
        Vector3 translation,
        Quaternion rotation,
        bool clear)
    {
        var actors = current.Actors.ToList();
        int idx = actors.FindIndex(a => a.ObjectId == actor.ObjectId);
        var existing = idx >= 0 ? actors[idx] : new EditorRecoveryActorState
        {
            ObjectId = actor.ObjectId,
            StructureSignature = EditorRecoverySessionState.ModelStructureSignature(actor.Model),
            BoneCount = actor.Model.Bones.Count,
            MorphCount = actor.Model.Morphs.Count,
            Bones = [],
            Morphs = []
        };

        var bones = existing.Bones.Where(b => !(b.Index == boneIndex && (b.Frame ?? 0) == frame)).ToList();
        if (!clear)
        {
            bones.Add(new EditorRecoveryBoneDraft(
                boneIndex,
                (decimal)translation.X,
                (decimal)translation.Y,
                (decimal)translation.Z,
                null,
                null,
                null,
                Quaternion.Normalize(rotation),
                RotationEdited: false) { Frame = frame });
        }

        var updated = existing with { Bones = bones.ToImmutableArray() };
        if (updated.Bones.Length == 0 && updated.Morphs.Length == 0)
        {
            if (idx >= 0)
                actors.RemoveAt(idx);
        }
        else if (idx >= 0)
        {
            actors[idx] = updated;
        }
        else
        {
            actors.Add(updated);
        }

        return new EditorPoseDraftPackage(1, actors.ToImmutableArray());
    }

    private static EditorPoseDraftPackage UpdateHeadlessMorphDraft(
        EditorPoseDraftPackage current,
        SceneActorMotion actor,
        int frame,
        int morphIndex,
        float weight,
        bool clear)
    {
        var actors = current.Actors.ToList();
        int idx = actors.FindIndex(a => a.ObjectId == actor.ObjectId);
        var existing = idx >= 0 ? actors[idx] : new EditorRecoveryActorState
        {
            ObjectId = actor.ObjectId,
            StructureSignature = EditorRecoverySessionState.ModelStructureSignature(actor.Model),
            BoneCount = actor.Model.Bones.Count,
            MorphCount = actor.Model.Morphs.Count,
            Bones = [],
            Morphs = []
        };

        var morphs = existing.Morphs.Where(m => !(m.Index == morphIndex && (m.Frame ?? 0) == frame)).ToList();
        if (!clear)
        {
            morphs.Add(new EditorRecoveryMorphDraft(morphIndex, (decimal)weight) { Frame = frame });
        }

        var updated = existing with { Morphs = morphs.ToImmutableArray() };
        if (updated.Bones.Length == 0 && updated.Morphs.Length == 0)
        {
            if (idx >= 0)
                actors.RemoveAt(idx);
        }
        else if (idx >= 0)
        {
            actors[idx] = updated;
        }
        else
        {
            actors.Add(updated);
        }

        return new EditorPoseDraftPackage(1, actors.ToImmutableArray());
    }

    private static void ValidateFinite(Vector3 v, string name)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            throw new ArgumentOutOfRangeException(name, "Vector components must be finite.");
    }

    private static void ValidateNonZeroQuaternion(Quaternion q, string name)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) || q.LengthSquared() < 1e-12f)
            throw new ArgumentOutOfRangeException(name, "Quaternion must be finite and non-zero.");
    }
}
