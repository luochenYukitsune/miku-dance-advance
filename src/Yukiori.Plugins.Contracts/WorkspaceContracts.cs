// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Plugins.Contracts;

/// <summary>Semantic purpose of a model inside a modern scene.</summary>
public enum WorkspaceModelRole
{
    Unspecified = 0,
    Character = 1,
    Environment = 2,
    Prop = 3
}

/// <summary>Modern native light emitter type.</summary>
public enum NativeLightKind
{
    Directional = 0,
    Point = 1,
    Spot = 2,
    Area = 3
}

/// <summary>Model receiver filtering mode for modern native lights.</summary>
public enum NativeLightReceiverMode
{
    All = 0,
    Include = 1,
    Exclude = 2,
    /// <summary>Directly lights the selected models and provides subdued lighting on Modern stylized characters.</summary>
    StageAndCharacters = 3
}

/// <summary>Physics solver backend selected in project settings.</summary>
public enum WorkspacePhysicsBackend
{
    HostDefault = 0,
    Bullet = 1,
    Bepu = 2,
    BepuMmd = 3
}

/// <summary>Thread-safe immutable snapshot of the active editor workspace.</summary>
public sealed record WorkspaceSnapshot(
    Guid DocumentId,
    string? ProjectPath,
    bool IsDirty,
    bool HasProject,
    string EngineMode,
    SceneSnapshot Scene,
    ProjectSettingsSnapshot Settings,
    SelectionSnapshot Selection,
    PlaybackSnapshot Playback);

/// <summary>Immutable snapshot of all scene models, lighting, styles, post-processing, and sky state.</summary>
public sealed record SceneSnapshot(
    IReadOnlyList<ModelSnapshot> Models,
    CameraSnapshot Camera,
    LightSnapshot MainLight,
    SelfShadowSnapshot SelfShadow,
    IReadOnlyList<NativeLightSnapshot> NativeLights,
    IReadOnlyList<LightGroupSnapshot> LightGroups,
    LightingSettingsSnapshot LightingSettings,
    StyleStateSnapshot Styles,
    IReadOnlyList<PostProcessEntrySnapshot> PostProcessStack,
    SkyEnvironmentStateSnapshot SkyEnvironment);

/// <summary>Immutable snapshot of one model actor in the scene.</summary>
public sealed record ModelSnapshot(
    Guid ObjectId,
    string Name,
    string SourcePath,
    WorkspaceModelRole Role,
    bool? EnvironmentIndoor,
    Vector3 Position,
    Quaternion Rotation,
    float Scale,
    bool Visible,
    bool IkEnabled,
    bool MorphsEnabled,
    bool PhysicsEnabled,
    string? StyleOverrideId,
    IReadOnlyList<MaterialSnapshot> Materials,
    IReadOnlyList<BoneSnapshot> Bones,
    IReadOnlyList<MorphSnapshot> Morphs,
    IReadOnlyList<PoseDraftSnapshot> PoseDrafts);

/// <summary>Immutable snapshot of one PMX material and its modern style bindings.</summary>
public sealed record MaterialSnapshot(
    int MaterialIndex,
    string Name,
    string EnglishName,
    Vector4 Diffuse,
    Vector3 Specular,
    float SpecularPower,
    Vector3 Ambient,
    Vector4 EdgeColor,
    float EdgeSize,
    bool EdgeEnabled,
    bool BothFaces,
    int TextureIndex,
    int SphereTextureIndex,
    int SphereMode,
    int ToonTextureIndex,
    StyleMaterialRole ResolvedRole,
    bool ExplicitRole,
    IReadOnlyList<StyleMaterialBindingData> PluginBindings,
    StyleMaterialTreatmentParameters? TreatmentOverride = null,
    StyleFaceEyeDefaults? FaceEyeOverride = null,
    float? OutlineWidthOverride = null);

/// <summary>Immutable snapshot of one model bone and its current evaluated/draft state.</summary>
public sealed record BoneSnapshot(
    int Index,
    string Name,
    string EnglishName,
    int ParentIndex,
    Vector3 RestPosition,
    bool CanRotate,
    bool CanTranslate,
    bool IsIk,
    bool Visible,
    Vector3 CurrentTranslation,
    Quaternion CurrentRotation,
    bool? IkEnabledOverride,
    int KeyframeCount);

/// <summary>Immutable snapshot of one model morph and its current weight.</summary>
public sealed record MorphSnapshot(
    int Index,
    string Name,
    string EnglishName,
    byte ControlPanel,
    byte MorphType,
    float CurrentWeight,
    int KeyframeCount);

/// <summary>Immutable snapshot of unregistered pose edits for an actor at a specific frame.</summary>
public sealed record PoseDraftSnapshot(
    Guid ObjectId,
    int Frame,
    IReadOnlyList<BonePoseDraft> Bones,
    IReadOnlyList<MorphPoseDraft> Morphs);

public sealed record BonePoseDraft(
    int BoneIndex,
    string BoneName,
    Vector3 Translation,
    Quaternion Rotation);

public sealed record MorphPoseDraft(
    int MorphIndex,
    string MorphName,
    float Weight);

/// <summary>Immutable snapshot of the MMD scene camera.</summary>
public sealed record CameraSnapshot(
    Vector3 LookAt,
    Vector3 AngleRadians,
    float Distance,
    float FovDegrees,
    bool Perspective,
    Guid? ParentObjectId = null,
    int? ParentBoneIndex = null,
    bool IgnoreParentRotation = false,
    Vector2 ViewOffset = default);

/// <summary>Immutable snapshot of the classic/MMD main directional light.</summary>
public sealed record LightSnapshot(
    Vector3 Color,
    Vector3 Direction);

/// <summary>Immutable snapshot of the MMD self-shadow setting.</summary>
public sealed record SelfShadowSnapshot(
    byte Mode,
    float Distance);

/// <summary>Immutable snapshot of one modern native light.</summary>
public sealed record NativeLightSnapshot(
    Guid Id,
    string Name,
    NativeLightKind Kind,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Color,
    float Intensity = 1f,
    float Range = 10f,
    float InnerConeRadians = 0.35f,
    float OuterConeRadians = 0.7f,
    bool Enabled = true,
    bool CastShadows = true,
    Guid? GroupId = null,
    Guid? ParentObjectId = null,
    int? ParentBoneIndex = null,
    NativeLightReceiverMode ReceiverMode = NativeLightReceiverMode.All,
    IReadOnlyList<Guid>? ReceiverObjectIds = null,
    Vector2? AreaSize = null,
    float? AimDistance = null);

/// <summary>Immutable snapshot of a modern light group.</summary>
public sealed record LightGroupSnapshot(
    Guid Id,
    string Name,
    bool Enabled = true,
    float Intensity = 1f);

/// <summary>Immutable snapshot of project-level modern lighting settings.</summary>
public sealed record LightingSettingsSnapshot(
    float EnvironmentStrength = 0f,
    float ExposureEv = 0f);

/// <summary>Immutable snapshot of project rendering style state and global style parameters.</summary>
public sealed record StyleStateSnapshot(
    string DefaultStyleId,
    bool GuessMaterialRoles,
    IReadOnlyDictionary<Guid, string> ModelOverrides,
    IReadOnlyDictionary<string, StyleMaterialBindingData> StyleGlobalParameters);

/// <summary>Immutable snapshot of one entry in the screen-space post-process stack.</summary>
public sealed record PostProcessEntrySnapshot(
    string EffectId,
    bool Enabled,
    StyleMaterialBindingData? Parameters = null,
    bool IsPluginMissing = false);

/// <summary>Immutable snapshot of the project sky/IBL environment configuration.</summary>
public sealed record SkyEnvironmentStateSnapshot(
    bool Enabled,
    string? EnvironmentId,
    StyleMaterialBindingData? Parameters = null,
    bool IsPluginMissing = false);

/// <summary>Immutable snapshot of project-wide simulation and output settings.</summary>
public sealed record ProjectSettingsSnapshot(
    int Width,
    int Height,
    int FpsNumerator,
    int FpsDenominator,
    WorkspacePhysicsBackend PhysicsBackend,
    bool SharedPhysicsWorld,
    bool CoupledSoftBodies,
    Vector3 Gravity,
    bool GroundEnabled,
    bool SelfShadowEnabled,
    bool GroundShadowEnabled,
    bool OutlineEnabled,
    Vector4 BackgroundColor);

/// <summary>Immutable snapshot of the current editor selection.</summary>
public sealed record SelectionSnapshot(
    Guid? SelectedObjectId,
    IReadOnlyList<int> SelectedBoneIndices,
    int? SelectedMorphIndex,
    int? SelectedMaterialIndex,
    IReadOnlyList<Guid> SelectedLightIds,
    IReadOnlyList<Guid> SelectedLightGroupIds,
    string ActiveInspectorPage);

/// <summary>Immutable snapshot of timeline playback state.</summary>
public sealed record PlaybackSnapshot(
    double CurrentFrame,
    uint DurationFrames,
    bool IsPlaying,
    int FpsNumerator,
    int FpsDenominator);

/// <summary>Neutral bone keyframe DTO (with optional 64-byte VMD cubic bezier interpolation).</summary>
public sealed record BoneKeyframeData(
    string BoneName,
    uint Frame,
    Vector3 Translation,
    Quaternion Rotation,
    ReadOnlyMemory<byte> Interpolation = default);

/// <summary>Neutral morph keyframe DTO.</summary>
public sealed record MorphKeyframeData(
    string MorphName,
    uint Frame,
    float Weight);

/// <summary>Neutral IK visibility/switch keyframe DTO.</summary>
public sealed record IkKeyframeData(
    uint Frame,
    bool Visible,
    IReadOnlyDictionary<string, bool>? Switches = null);

/// <summary>Neutral camera keyframe DTO (with optional 24-byte VMD cubic bezier interpolation).</summary>
public sealed record CameraKeyframeData(
    uint Frame,
    Vector3 LookAt,
    Vector3 AngleRadians,
    float Distance,
    float FovDegrees,
    bool Perspective,
    Guid? ParentObjectId = null,
    int? ParentBoneIndex = null,
    bool IgnoreParentRotation = false,
    Vector2 ViewOffset = default,
    ReadOnlyMemory<byte> Interpolation = default);

/// <summary>Neutral MMD main directional light keyframe DTO.</summary>
public sealed record LightKeyframeData(
    uint Frame,
    Vector3 Color,
    Vector3 Direction);

/// <summary>Neutral self-shadow keyframe DTO.</summary>
public sealed record SelfShadowKeyframeData(
    uint Frame,
    byte Mode,
    float Distance);

/// <summary>On-demand immutable motion track snapshot for a single model actor.</summary>
public sealed record ActorMotionSnapshot(
    Guid ObjectId,
    string ModelName,
    IReadOnlyList<BoneKeyframeData> BoneKeyframes,
    IReadOnlyList<MorphKeyframeData> MorphKeyframes,
    IReadOnlyList<IkKeyframeData> IkKeyframes);

/// <summary>On-demand immutable scene track snapshot for camera, main light, and self-shadow.</summary>
public sealed record SceneTracksSnapshot(
    IReadOnlyList<CameraKeyframeData> CameraKeyframes,
    IReadOnlyList<LightKeyframeData> LightKeyframes,
    IReadOnlyList<SelfShadowKeyframeData> SelfShadowKeyframes);

/// <summary>Request payload for adding a model into the scene inside a workspace transaction.</summary>
public sealed record WorkspaceAddModelRequest(
    string SourcePath,
    string? Name = null,
    WorkspaceModelRole Role = WorkspaceModelRole.Unspecified,
    bool? EnvironmentIndoor = null,
    Vector3? Position = null,
    Quaternion? Rotation = null,
    float Scale = 1f);

/// <summary>Desired configuration for an entry in the ordered post-process stack.</summary>
public sealed record PostProcessEntryConfig(
    string EffectId,
    bool Enabled = true,
    StyleMaterialBindingData? Parameters = null);

/// <summary>Desired configuration for the project sky/IBL environment.</summary>
public sealed record SkyEnvironmentConfig(
    bool Enabled,
    string? EnvironmentId = null,
    StyleMaterialBindingData? Parameters = null);

/// <summary>Partial update applied to project settings; <c>null</c> properties retain existing values.</summary>
public sealed record ProjectSettingsUpdate(
    int? Width = null,
    int? Height = null,
    int? FpsNumerator = null,
    int? FpsDenominator = null,
    WorkspacePhysicsBackend? PhysicsBackend = null,
    bool? SharedPhysicsWorld = null,
    bool? CoupledSoftBodies = null,
    Vector3? Gravity = null,
    bool? GroundEnabled = null,
    bool? SelfShadowEnabled = null,
    bool? GroundShadowEnabled = null,
    bool? OutlineEnabled = null,
    Vector4? BackgroundColor = null);

/// <summary>Partial update applied to the active editor selection.</summary>
public sealed record SelectionUpdate(
    Guid? SelectedObjectId = null,
    bool ClearSelectedObject = false,
    IReadOnlyList<int>? SelectedBoneIndices = null,
    int? SelectedMorphIndex = null,
    bool ClearSelectedMorph = false,
    int? SelectedMaterialIndex = null,
    bool ClearSelectedMaterial = false,
    IReadOnlyList<Guid>? SelectedLightIds = null,
    IReadOnlyList<Guid>? SelectedLightGroupIds = null,
    string? ActiveInspectorPage = null);

/// <summary>Outcome of an atomic workspace edit transaction.</summary>
public sealed record WorkspaceEditResult(
    bool Succeeded,
    string? ErrorMessage = null,
    int Revision = 0);

/// <summary>
/// Thread-safe host service for reading immutable workspace snapshots and executing
/// UI-thread-marshaled atomic undo transactions.
/// </summary>
public interface IWorkspaceService
{
    /// <summary>Requires <see cref="PluginCapabilities.WorkspaceRead"/>.</summary>
    Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Requires <see cref="PluginCapabilities.WorkspaceRead"/>.</summary>
    Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default);

    /// <summary>Requires <see cref="PluginCapabilities.WorkspaceRead"/>.</summary>
    Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Marshals <paramref name="action"/> to the UI thread and executes it inside one atomic undo step.
    /// Individual mutations inside <see cref="IWorkspaceTransaction"/> require their corresponding capability.
    /// </summary>
    Task<WorkspaceEditResult> EditAsync(
        string undoDescription,
        Func<IWorkspaceTransaction, ValueTask> action,
        CancellationToken cancellationToken = default);

    /// <summary>Requires <see cref="PluginCapabilities.WorkspaceAnimation"/>.</summary>
    Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken cancellationToken = default);
}

/// <summary>
/// Scoped mutation surface active only during an <see cref="IWorkspaceService.EditAsync"/> callback.
/// Every method enforces its fine-grained <c>workspace.*</c> capability gate.
/// </summary>
public interface IWorkspaceTransaction
{
    /// <summary>Current immutable snapshot visible inside the transaction. Requires <see cref="PluginCapabilities.WorkspaceRead"/>.</summary>
    WorkspaceSnapshot Snapshot { get; }

    // --- workspace.scene ---
    /// <summary>Adds a model with WorkspaceScene. Modern character imports also create a dedicated fill when the plugin has WorkspaceLighting and a light slot is available.</summary>
    ValueTask<ModelSnapshot> AddModelAsync(WorkspaceAddModelRequest request, CancellationToken cancellationToken = default);
    void RemoveModel(Guid objectId);
    void SetModelTransform(Guid objectId, Vector3 position, Quaternion rotation, float scale);
    void RenameModel(Guid objectId, string name);
    void SetModelPurpose(Guid objectId, WorkspaceModelRole role, bool? environmentIndoor = null);
    void SetModelVisibility(Guid objectId, bool visible);

    // --- workspace.materials ---
    void SetDefaultStyle(string styleId);
    void SetModelStyleOverride(Guid objectId, string? styleId);
    void SetGuessMaterialRoles(bool enabled);
    void SetStyleGlobalParameters(string styleId, StyleMaterialBindingData parameters);
    void SetMaterialRole(Guid objectId, int materialIndex, StyleMaterialRole? role);
    void SetMaterialBindings(Guid objectId, int materialIndex, IReadOnlyList<StyleMaterialBindingData> bindings);
    void SetMaterialTreatment(
        Guid objectId,
        int materialIndex,
        StyleMaterialTreatmentParameters? treatmentOverride,
        StyleFaceEyeDefaults? faceEyeOverride = null,
        float? outlineWidthOverride = null);
    void SetPostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries);

    // --- workspace.animation ---
    void SetModelAnimationFlags(Guid objectId, bool? ikEnabled = null, bool? morphsEnabled = null, bool? physicsEnabled = null);
    void SetBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation);
    void ClearBonePoseDraft(Guid objectId, int boneIndex);
    void SetMorphPoseDraft(Guid objectId, int morphIndex, float weight);
    void ClearMorphPoseDraft(Guid objectId, int morphIndex);
    void RegisterBoneKeyframes(Guid objectId, IReadOnlyList<BoneKeyframeData> keyframes);
    void RemoveBoneKeyframes(Guid objectId, string boneName, IReadOnlyList<uint> frames);
    void RegisterMorphKeyframes(Guid objectId, IReadOnlyList<MorphKeyframeData> keyframes);
    void RemoveMorphKeyframes(Guid objectId, string morphName, IReadOnlyList<uint> frames);
    void RegisterIkKeyframe(Guid objectId, IkKeyframeData keyframe);
    void SetCameraPose(CameraSnapshot pose, bool registerKeyframe = false, uint? frame = null, ReadOnlyMemory<byte> interpolation = default);
    void SetMainLightPose(LightSnapshot pose, bool registerKeyframe = false, uint? frame = null);
    void SetSelfShadowPose(SelfShadowSnapshot pose, bool registerKeyframe = false, uint? frame = null);

    // --- workspace.lighting ---
    Guid AddNativeLight(NativeLightSnapshot light);
    void UpdateNativeLight(NativeLightSnapshot light);
    void RemoveNativeLight(Guid lightId);
    Guid AddLightGroup(string name, bool enabled = true, float intensity = 1f);
    void UpdateLightGroup(LightGroupSnapshot group);
    void RemoveLightGroup(Guid groupId);
    void AssignLightsToGroup(IReadOnlyList<Guid> lightIds, Guid? groupId);
    void SetLightingSettings(float environmentStrength, float exposureEv);
    void SetSkyEnvironment(SkyEnvironmentConfig config);

    // --- workspace.settings ---
    void UpdateProjectSettings(ProjectSettingsUpdate update);
    void SetSelection(SelectionUpdate update);
}
