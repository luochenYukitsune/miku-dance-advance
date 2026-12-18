// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;
using ContractSceneSnapshot = Yukiori.Plugins.Contracts.SceneSnapshot;

namespace Mda.App;

/// <summary>
/// Explicit scene draft override for camera, main light, or self-shadow evaluation.
/// Distinguishes "no override" (<see cref="HasOverride"/> == false) from "explicitly cleared"
/// (<see cref="HasOverride"/> == true and <see cref="Value"/> == null).
/// </summary>
internal readonly record struct WorkspaceDraftOverride<T>(bool HasOverride, T? Value)
    where T : class
{
    internal static WorkspaceDraftOverride<T> None => default;

    internal static WorkspaceDraftOverride<T> From(T? value) => new(true, value);
}

/// <summary>
/// Staged host-bridge bone and morph draft overlays captured during an active plugin transaction.
/// </summary>
internal sealed record WorkspaceStagedHostDrafts(
    IReadOnlyDictionary<(Guid ObjectId, int BoneIndex), (bool Clear, Vector3 Translation, Quaternion Rotation)>? Bones = null,
    IReadOnlyDictionary<(Guid ObjectId, int MorphIndex), (bool Clear, float Weight)>? Morphs = null);

/// <summary>
/// Immutable, named input bundle for constructing a plugin <see cref="WorkspaceSnapshot"/>
/// from live session state, staged transaction state, or headless fallback drafts.
/// </summary>
internal sealed record WorkspaceSnapshotInput(
    Guid DocumentId,
    string? ProjectPath,
    bool IsDirty,
    SceneProjectSession? Session,
    string EngineMode,
    IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings,
    bool GuessMaterialRoles,
    IReadOnlyDictionary<string, StyleMaterialBindingData> StyleGlobals,
    IReadOnlyList<PostProcessEntryConfig> PostProcessStack,
    SkyEnvironmentConfig SkyEnvironment,
    SelectionSnapshot Selection,
    double CurrentFrame,
    bool IsPlaying,
    EditorPoseDraftPackage HeadlessDrafts,
    IWorkspaceHostBridge? HostBridge,
    EditorPluginService? PluginService,
    SceneProjectEdit? StagedEdit = null,
    WorkspaceDraftOverride<CameraSnapshot> CameraDraft = default,
    WorkspaceDraftOverride<LightSnapshot> MainLightDraft = default,
    WorkspaceDraftOverride<SelfShadowSnapshot> SelfShadowDraft = default,
    WorkspaceStagedHostDrafts? StagedHostDrafts = null);

/// <summary>
/// Pure, stateless builder that materializes plugin-facing immutable snapshots
/// (<see cref="WorkspaceSnapshot"/>, <see cref="ActorMotionSnapshot"/>, <see cref="SceneTracksSnapshot"/>)
/// and detached rendering-config copies.
/// </summary>
internal static class WorkspaceSnapshotBuilder
{
    private static readonly IReadOnlyDictionary<int, float> EmptyPluginMorphWeights = new Dictionary<int, float>();
    private static readonly IReadOnlyDictionary<int, bool> EmptyPluginIkOverrides = new Dictionary<int, bool>();

    internal static WorkspaceSnapshot Build(WorkspaceSnapshotInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var stagedEdit = input.StagedEdit;
        var session = input.Session;
        var mappings = input.MaterialBindings;
        var currentFrame = input.CurrentFrame;
        var isPlaying = input.IsPlaying;
        var hostBridge = input.HostBridge;
        var pluginService = input.PluginService;
        var stagedHostBoneDrafts = input.StagedHostDrafts?.Bones;
        var stagedHostMorphDrafts = input.StagedHostDrafts?.Morphs;

        IReadOnlyList<EditableSceneObject> objects;
        IReadOnlyList<SceneActorMotion> motions;
        SceneLightingSnapshot lighting;
        SceneMotionAsset? sceneMotion;
        ScenePmmControlState? pmmControls;
        IReadOnlyList<SceneOutsideParentBinding> staticOutsideParents;
        ProjectSettings settings;
        SceneRenderingStyles styles;
        uint durationFrames;
        IReadOnlyList<SceneActorPlaybackState>? playbackActors = null;

        if (stagedEdit is not null)
        {
            objects = stagedEdit.Composition.Objects;
            motions = stagedEdit.Motions;
            lighting = stagedEdit.Lighting.Snapshot;
            sceneMotion = stagedEdit.SceneMotion;
            pmmControls = stagedEdit.PmmControls;
            staticOutsideParents = stagedEdit.OutsideParents;
            settings = stagedEdit.Settings;
            styles = stagedEdit.HasSupportedRenderingStyles
                ? stagedEdit.RenderingStyles
                : SceneRenderingStyles.Default;
            durationFrames = ComputeDurationFrames(motions, sceneMotion?.Motion, pmmControls);
        }
        else if (session is not null)
        {
            var authored = session.CaptureAuthoredContent();
            objects = session.Objects;
            motions = authored.Motions;
            lighting = session.Lighting;
            sceneMotion = authored.SceneMotion;
            pmmControls = session.PmmControls;
            staticOutsideParents = session.OutsideParents;
            settings = session.Settings;
            styles = session.HasSupportedRenderingStyles
                ? session.RenderingStyles
                : SceneRenderingStyles.Default;
            durationFrames = session.DurationFrames;
            playbackActors = session.Actors;
        }
        else
        {
            objects = Array.Empty<EditableSceneObject>();
            motions = Array.Empty<SceneActorMotion>();
            lighting = SceneLightingSnapshot.Empty;
            sceneMotion = null;
            pmmControls = null;
            staticOutsideParents = Array.Empty<SceneOutsideParentBinding>();
            settings = new ProjectSettings();
            styles = SceneRenderingStyles.Default;
            durationFrames = 0;
        }

        var objectMap = objects.ToDictionary(static o => o.Id);
        var motionMap = motions.ToDictionary(static m => m.ObjectId);
        var actorStateMap = playbackActors?.ToDictionary(static a => a.ObjectId);
        int activeDraftFrame = (int)Math.Max(0, (long)Math.Floor(currentFrame));
        var hostDrafts = hostBridge is not null
            ? hostBridge.CapturePoseDrafts(motions, activeDraftFrame)
            : null;
        var headlessDraftMap = input.HeadlessDrafts.Actors.ToDictionary(static a => a.ObjectId);
        bool canUseLiveEvaluation = stagedEdit is null && session is not null && Math.Abs(session.CurrentFrame - currentFrame) < 1e-6;

        ScenePmmControlSample? pmmSample = null;
        bool pmmSampled = false;
        Dictionary<Guid, List<SceneOutsideParentBinding>>? bindingsByChild = null;
        Dictionary<Guid, List<ScenePmmGroundOutsideParent>>? groundByChild = null;

        void EnsureOutsideParentTables()
        {
            if (pmmSampled)
                return;
            pmmSampled = true;

            if (pmmControls is not null)
            {
                double clampedFrame = double.IsFinite(currentFrame) ? Math.Clamp(currentFrame, 0, uint.MaxValue) : 0;
                try
                {
                    pmmSample = pmmControls.Sample(clampedFrame);
                }
                catch (ArgumentOutOfRangeException)
                {
                    pmmSample = null;
                }
            }

            int cap = staticOutsideParents.Count + (pmmSample?.OutsideParents.Count ?? 0);
            if (cap > 0)
            {
                bindingsByChild = new Dictionary<Guid, List<SceneOutsideParentBinding>>();
                foreach (var b in staticOutsideParents)
                {
                    if (!bindingsByChild.TryGetValue(b.ObjectId, out var list))
                        bindingsByChild[b.ObjectId] = list = [];
                    list.Add(b);
                }

                if (pmmSample?.OutsideParents is { Count: > 0 } dyn)
                {
                    foreach (var b in dyn)
                    {
                        if (!bindingsByChild.TryGetValue(b.ObjectId, out var list))
                            bindingsByChild[b.ObjectId] = list = [];
                        list.Add(b);
                    }
                }
            }

            if (pmmSample?.GroundOutsideParents is { Count: > 0 } gpList)
            {
                groundByChild = new Dictionary<Guid, List<ScenePmmGroundOutsideParent>>();
                foreach (var gp in gpList)
                {
                    if (!groundByChild.TryGetValue(gp.ObjectId, out var list))
                        groundByChild[gp.ObjectId] = list = [];
                    list.Add(gp);
                }
            }
        }

        static bool IsFiniteAffineInvertible(Matrix4x4 value)
            => float.IsFinite(value.M11) && float.IsFinite(value.M12) && float.IsFinite(value.M13)
            && float.IsFinite(value.M21) && float.IsFinite(value.M22) && float.IsFinite(value.M23)
            && float.IsFinite(value.M31) && float.IsFinite(value.M32) && float.IsFinite(value.M33)
            && float.IsFinite(value.M41) && float.IsFinite(value.M42) && float.IsFinite(value.M43)
            && value.M14 == 0f && value.M24 == 0f && value.M34 == 0f && value.M44 == 1f
            && Matrix4x4.Invert(value, out _);

        var evalCache = new Dictionary<Guid, (
            IReadOnlyList<Matrix4x4>? BoneWorlds,
            IReadOnlyDictionary<int, Matrix4x4>? OutsideParents,
            IReadOnlyDictionary<int, float> MorphWeights,
            IReadOnlyDictionary<int, bool> IkOverrides)>();
        var visiting = new HashSet<Guid>();

        (IReadOnlyList<Matrix4x4>? BoneWorlds,
         IReadOnlyDictionary<int, Matrix4x4>? OutsideParents,
         IReadOnlyDictionary<int, float> MorphWeights,
         IReadOnlyDictionary<int, bool> IkOverrides) ResolveActorEvaluation(Guid objectId)
        {
            if (evalCache.TryGetValue(objectId, out var cached))
                return cached;

            if (!objectMap.TryGetValue(objectId, out var targetObj)
                || !motionMap.TryGetValue(objectId, out var targetActor)
                || targetActor.Model is not { } targetPmx)
            {
                var empty = ((IReadOnlyList<Matrix4x4>?)null, (IReadOnlyDictionary<int, Matrix4x4>?)null, EmptyPluginMorphWeights, EmptyPluginIkOverrides);
                evalCache[objectId] = empty;
                return empty;
            }

            if (canUseLiveEvaluation && session!.TryCaptureActorPluginEvaluation(objectId, out var liveEval))
            {
                var live = (liveEval.BoneWorlds, liveEval.OutsideParents, liveEval.MorphWeights, liveEval.IkOverrides);
                evalCache[objectId] = live;
                return live;
            }

            if (!visiting.Add(objectId))
            {
                var cycleFallback = EvaluateActorPluginFallback(targetPmx, targetActor, currentFrame);
                return (cycleFallback.BoneWorlds, null, cycleFallback.MorphWeights, cycleFallback.IkOverrides);
            }

            try
            {
                EnsureOutsideParentTables();

                Dictionary<int, Matrix4x4>? resolvedOutsideParents = null;
                bool hasBindings = bindingsByChild is not null && bindingsByChild.TryGetValue(objectId, out var childBindings) && childBindings.Count > 0;
                bool hasGround = groundByChild is not null && groundByChild.TryGetValue(objectId, out var childGround) && childGround.Count > 0;
                if ((hasBindings || hasGround) && Matrix4x4.Invert(targetObj.World, out var inverseWorld))
                {
                    if (hasBindings)
                    {
                        foreach (var binding in bindingsByChild![objectId])
                        {
                            if (binding.ParentObjectId == objectId || visiting.Contains(binding.ParentObjectId))
                                continue;
                            if (binding.BoneIndex < -1 || binding.BoneIndex >= targetPmx.Bones.Count)
                                continue;
                            if (!objectMap.TryGetValue(binding.ParentObjectId, out var parentObj))
                                continue;
                            var parentEval = ResolveActorEvaluation(binding.ParentObjectId);
                            var parentWorlds = parentEval.BoneWorlds;
                            if (parentWorlds is null || (uint)binding.ParentBoneIndex >= (uint)parentWorlds.Count)
                                continue;
                            var m = binding.Offset * parentWorlds[binding.ParentBoneIndex] * parentObj.World * inverseWorld;
                            m.M14 = 0f;
                            m.M24 = 0f;
                            m.M34 = 0f;
                            m.M44 = 1f;
                            if (IsFiniteAffineInvertible(m))
                            {
                                resolvedOutsideParents ??= new Dictionary<int, Matrix4x4>();
                                resolvedOutsideParents[binding.BoneIndex] = m;
                            }
                        }
                    }

                    if (hasGround)
                    {
                        foreach (var gp in groundByChild![objectId])
                        {
                            if ((uint)gp.BoneIndex >= (uint)targetPmx.Bones.Count)
                                continue;
                            var g = Matrix4x4.CreateTranslation(targetPmx.Bones[gp.BoneIndex].Position) * inverseWorld;
                            g.M14 = 0f;
                            g.M24 = 0f;
                            g.M34 = 0f;
                            g.M44 = 1f;
                            if (IsFiniteAffineInvertible(g))
                            {
                                resolvedOutsideParents ??= new Dictionary<int, Matrix4x4>();
                                resolvedOutsideParents[gp.BoneIndex] = g;
                            }
                        }
                    }
                }

                IReadOnlyDictionary<int, Yukiori.Animation.OutsideParentTrackWindow>? trackWindows = null;
                if (pmmSample?.OutsideParentTrackWindows is { Count: > 0 } allTrackWindows
                    && allTrackWindows.TryGetValue(objectId, out var actorWindows)
                    && actorWindows.Count > 0)
                {
                    trackWindows = actorWindows.Keys.All(k => (uint)k < (uint)targetPmx.Bones.Count)
                        ? actorWindows
                        : actorWindows.Where(kv => (uint)kv.Key < (uint)targetPmx.Bones.Count)
                            .ToDictionary(static kv => kv.Key, static kv => kv.Value);
                }

                var eval = EvaluateActorPluginFallback(targetPmx, targetActor, currentFrame, resolvedOutsideParents, trackWindows);
                var result = (eval.BoneWorlds, (IReadOnlyDictionary<int, Matrix4x4>?)resolvedOutsideParents, eval.MorphWeights, eval.IkOverrides);
                evalCache[objectId] = result;
                return result;
            }
            finally
            {
                visiting.Remove(objectId);
            }
        }

        var modelSnapshots = new ModelSnapshot[objects.Count];
        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            motionMap.TryGetValue(obj.Id, out var actor);
            var purpose = stagedEdit is not null
                ? SceneModelShadingPolicy.ResolvePurpose(obj, stagedEdit.Lighting.ModelRoles)
                : session!.GetModelPurpose(obj.Id);
            bool visible = actorStateMap is not null && actorStateMap.TryGetValue(obj.Id, out var pb)
                ? pb.Visible
                : EvaluateActorVisibility(actor, currentFrame);
            string? styleOverride = styles.ModelOverrides.TryGetValue(obj.Id, out var ov) ? ov.StableId : null;
            mappings.TryGetValue(obj.Id, out var profile);

            var pmx = actor?.Model;
            IReadOnlyList<PoseDraftSnapshot> drafts;
            if (hostDrafts is not null)
            {
                drafts = MergeStagedHostDrafts(
                    hostDrafts.Where(d => d.ObjectId == obj.Id).ToArray(),
                    obj.Id,
                    pmx,
                    activeDraftFrame,
                    stagedHostBoneDrafts,
                    stagedHostMorphDrafts);
            }
            else if (headlessDraftMap.TryGetValue(obj.Id, out var rec))
            {
                drafts = ConvertRecoveryActorDrafts(rec, pmx);
            }
            else
            {
                drafts = Array.Empty<PoseDraftSnapshot>();
            }

            Dictionary<int, BonePoseDraft>? activeBoneDrafts = null;
            Dictionary<int, float>? activeMorphDrafts = null;
            if (!isPlaying && drafts.Count > 0)
            {
                foreach (var draftSnap in drafts)
                {
                    if (draftSnap.Frame != activeDraftFrame)
                        continue;
                    if (draftSnap.Bones.Count > 0)
                    {
                        activeBoneDrafts ??= new Dictionary<int, BonePoseDraft>(draftSnap.Bones.Count);
                        foreach (var bd in draftSnap.Bones)
                            activeBoneDrafts[bd.BoneIndex] = bd;
                    }

                    if (draftSnap.Morphs.Count > 0)
                    {
                        activeMorphDrafts ??= new Dictionary<int, float>(draftSnap.Morphs.Count);
                        foreach (var md in draftSnap.Morphs)
                            activeMorphDrafts[md.MorphIndex] = md.Weight;
                    }
                }
            }

            IReadOnlyList<Matrix4x4>? boneWorlds = null;
            IReadOnlyDictionary<int, Matrix4x4>? outsideParents = null;
            IReadOnlyDictionary<int, float> morphWeights = EmptyPluginMorphWeights;
            IReadOnlyDictionary<int, bool> ikOverrides = EmptyPluginIkOverrides;

            if (pmx is not null && actor is not null)
            {
                (boneWorlds, outsideParents, morphWeights, ikOverrides) = ResolveActorEvaluation(obj.Id);
            }

            var matSnapshots = BuildMaterialSnapshots(obj, pmx, profile, input.GuessMaterialRoles);
            var boneSnapshots = BuildBoneSnapshots(pmx, actor, boneWorlds, outsideParents, ikOverrides, activeBoneDrafts);
            var morphSnapshots = BuildMorphSnapshots(pmx, actor, morphWeights, activeMorphDrafts);

            modelSnapshots[i] = new ModelSnapshot(
                obj.Id,
                obj.Name,
                obj.SourcePath,
                (WorkspaceModelRole)purpose.Role,
                purpose.EnvironmentIndoor,
                obj.Position,
                obj.Rotation,
                obj.Scale,
                visible,
                actor?.IkEnabled ?? true,
                actor?.MorphsEnabled ?? true,
                actor?.PhysicsEnabled ?? true,
                styleOverride,
                matSnapshots,
                boneSnapshots,
                morphSnapshots,
                drafts);
        }

        CameraSnapshot? activeCamDraft = !isPlaying && input.CameraDraft.HasOverride
            ? input.CameraDraft.Value
            : (!isPlaying && hostBridge is not null ? hostBridge.CaptureCameraDraft() : null);
        LightSnapshot? activeLightDraft = !isPlaying && input.MainLightDraft.HasOverride
            ? input.MainLightDraft.Value
            : (!isPlaying && hostBridge is not null ? hostBridge.CaptureMainLightDraft() : null);
        SelfShadowSnapshot? activeShadowDraft = !isPlaying && input.SelfShadowDraft.HasOverride
            ? input.SelfShadowDraft.Value
            : (!isPlaying && hostBridge is not null ? hostBridge.CaptureSelfShadowDraft() : null);

        var (cameraSnap, mainLightSnap, shadowSnap) = EvaluateScenePoses(
            sceneMotion?.Motion,
            pmmControls,
            currentFrame,
            activeCamDraft,
            activeLightDraft,
            activeShadowDraft);

        var nativeLights = lighting.Lights.Select(static l => new NativeLightSnapshot(
            l.Id,
            l.Name,
            (NativeLightKind)l.Kind,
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
            l.Parent?.ObjectId,
            l.Parent?.BoneIndex,
            l.Receivers is null ? NativeLightReceiverMode.All : (NativeLightReceiverMode)l.Receivers.Mode,
            l.Receivers?.ObjectIds is null ? null : Array.AsReadOnly(l.Receivers.ObjectIds.ToArray()),
            l.AreaSize,
            l.AimDistance)).ToArray();

        var lightGroups = lighting.Groups.Select(static g => new LightGroupSnapshot(
            g.Id,
            g.Name,
            g.Enabled,
            g.Intensity)).ToArray();

        var lightingSettings = new LightingSettingsSnapshot(
            lighting.Settings.EnvironmentStrength,
            lighting.Settings.ExposureEv);

        var styleOverridesDict = new ReadOnlyDictionary<Guid, string>(
            styles.ModelOverrides.ToDictionary(static p => p.Key, static p => p.Value.StableId));
        var styleGlobalsDict = new ReadOnlyDictionary<string, StyleMaterialBindingData>(
            input.StyleGlobals.ToDictionary(
                static p => p.Key,
                static p => D3D12ViewRendererHost.DetachBindingData(p.Value),
                StringComparer.Ordinal));
        var styleState = new StyleStateSnapshot(
            styles.DefaultStyle.StableId,
            input.GuessMaterialRoles,
            styleOverridesDict,
            styleGlobalsDict);

        var postEntries = input.PostProcessStack.Select(entry =>
        {
            bool missing = !string.IsNullOrWhiteSpace(entry.EffectId)
                && (pluginService is null || !pluginService.HasPostProcessEffect(entry.EffectId));
            return new PostProcessEntrySnapshot(
                entry.EffectId,
                entry.Enabled,
                entry.Parameters is null ? null : D3D12ViewRendererHost.DetachBindingData(entry.Parameters),
                missing);
        }).ToArray();

        var sky = input.SkyEnvironment;
        bool skyMissing = sky.Enabled && !string.IsNullOrWhiteSpace(sky.EnvironmentId)
            && (pluginService is null || !pluginService.HasSkyEnvironment(sky.EnvironmentId));
        var skySnap = new SkyEnvironmentStateSnapshot(
            sky.Enabled,
            sky.EnvironmentId,
            sky.Parameters is null ? null : D3D12ViewRendererHost.DetachBindingData(sky.Parameters),
            skyMissing);

        var sceneSnap = new ContractSceneSnapshot(
            Array.AsReadOnly(modelSnapshots),
            cameraSnap,
            mainLightSnap,
            shadowSnap,
            Array.AsReadOnly(nativeLights),
            Array.AsReadOnly(lightGroups),
            lightingSettings,
            styleState,
            Array.AsReadOnly(postEntries),
            skySnap);

        var settingsSnap = new ProjectSettingsSnapshot(
            settings.Width,
            settings.Height,
            settings.FpsNumerator,
            settings.FpsDenominator,
            (WorkspacePhysicsBackend)settings.Physics.Backend,
            settings.Physics.SharedWorld,
            settings.Physics.CoupledSoftBodies,
            settings.Physics.Gravity,
            settings.Physics.GroundEnabled,
            settings.SelfShadowEnabled,
            settings.GroundShadowEnabled,
            settings.OutlineEnabled,
            settings.Background);

        var playbackSnap = new PlaybackSnapshot(
            currentFrame,
            durationFrames,
            isPlaying,
            settings.FpsNumerator,
            settings.FpsDenominator);

        return new WorkspaceSnapshot(
            input.DocumentId,
            input.ProjectPath,
            input.IsDirty,
            session is not null || stagedEdit is not null,
            input.EngineMode,
            sceneSnap,
            settingsSnap,
            input.Selection,
            playbackSnap);
    }

    internal static ActorMotionSnapshot BuildActorMotionSnapshot(SceneActorMotion actor)
    {
        var bones = actor.Motion.BoneKeyframes.Select(static k => new BoneKeyframeData(
            k.BoneName,
            k.Frame,
            k.Translation,
            k.Rotation,
            k.Interpolation.ToArray())).ToArray();

        var morphs = actor.Motion.MorphKeyframes.Select(static k => new MorphKeyframeData(
            k.MorphName,
            k.Frame,
            k.Weight)).ToArray();

        var iks = actor.Motion.IkKeyframes.Select(static k => new IkKeyframeData(
            k.Frame,
            k.Visible,
            k.Switches.Count == 0
                ? null
                : new ReadOnlyDictionary<string, bool>(k.Switches.ToDictionary(static s => s.BoneName, static s => s.Enabled, StringComparer.Ordinal)))).ToArray();

        return new ActorMotionSnapshot(
            actor.ObjectId,
            actor.Model.Name,
            Array.AsReadOnly(bones),
            Array.AsReadOnly(morphs),
            Array.AsReadOnly(iks));
    }

    internal static SceneTracksSnapshot BuildSceneTracksSnapshot(VmdMotion? sceneMotion, ScenePmmControlState? pmmControls)
    {
        if (sceneMotion is null)
        {
            return new SceneTracksSnapshot(
                Array.Empty<CameraKeyframeData>(),
                Array.Empty<LightKeyframeData>(),
                Array.Empty<SelfShadowKeyframeData>());
        }

        var cams = sceneMotion.CameraKeyframes.Select(k =>
        {
            var parent = pmmControls?.CameraParentAt(k.Frame);
            return new CameraKeyframeData(
                k.Frame,
                k.Interest,
                k.Rotation,
                k.Distance,
                k.ViewAngle,
                k.Perspective,
                parent?.ObjectId,
                parent?.BoneIndex,
                false,
                Vector2.Zero,
                k.Interpolation.ToArray());
        }).ToArray();

        var lights = sceneMotion.LightKeyframes.Select(static k => new LightKeyframeData(
            k.Frame,
            k.Color,
            k.Direction)).ToArray();

        var shadows = sceneMotion.SelfShadowKeyframes.Select(static k => new SelfShadowKeyframeData(
            k.Frame,
            k.Mode,
            k.Distance)).ToArray();

        return new SceneTracksSnapshot(
            Array.AsReadOnly(cams),
            Array.AsReadOnly(lights),
            Array.AsReadOnly(shadows));
    }

    internal static PostProcessEntryConfig DetachPostProcessEntry(PostProcessEntryConfig entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.EffectId);
        return new PostProcessEntryConfig(
            entry.EffectId,
            entry.Enabled,
            entry.Parameters is null ? null : D3D12ViewRendererHost.DetachBindingData(entry.Parameters));
    }

    internal static SkyEnvironmentConfig DetachSkyEnvironment(SkyEnvironmentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new SkyEnvironmentConfig(
            config.Enabled,
            config.EnvironmentId,
            config.Parameters is null ? null : D3D12ViewRendererHost.DetachBindingData(config.Parameters));
    }

    private static uint ComputeDurationFrames(IReadOnlyList<SceneActorMotion> motions, VmdMotion? sceneMotion, ScenePmmControlState? pmm)
    {
        uint max = pmm?.DurationFrames ?? 0;
        if (sceneMotion is not null)
        {
            foreach (var k in sceneMotion.CameraKeyframes)
                max = Math.Max(max, k.Frame);
            foreach (var k in sceneMotion.LightKeyframes)
                max = Math.Max(max, k.Frame);
            foreach (var k in sceneMotion.SelfShadowKeyframes)
                max = Math.Max(max, k.Frame);
        }

        foreach (var actor in motions)
        {
            foreach (var k in actor.Motion.BoneKeyframes)
                max = Math.Max(max, k.Frame);
            foreach (var k in actor.Motion.MorphKeyframes)
                max = Math.Max(max, k.Frame);
            foreach (var k in actor.Motion.IkKeyframes)
                max = Math.Max(max, k.Frame);
        }

        return max;
    }

    private static bool EvaluateActorVisibility(SceneActorMotion? actor, double frame)
    {
        if (actor is null)
            return true;
        var motion = actor.Detachment?.Filter(actor.Motion) ?? actor.Motion;
        if (motion.IkKeyframes.Count == 0)
            return true;
        bool visible = true;
        uint bestFrame = 0;
        bool found = false;
        foreach (var key in motion.IkKeyframes)
        {
            if (key.Frame <= frame && (!found || key.Frame >= bestFrame))
            {
                bestFrame = key.Frame;
                visible = key.Visible;
                found = true;
            }
        }

        return visible;
    }

    private static IReadOnlyList<MaterialSnapshot> BuildMaterialSnapshots(
        EditableSceneObject obj,
        PmxModel? pmx,
        D3D12MaterialBindingProfile? profile,
        bool guessMaterialRoles)
    {
        var rowMap = profile?.Materials.ToDictionary(static r => r.LocalMaterialIndex);
        var outlineMap = profile?.OutlineWidths.ToDictionary(static o => o.LocalMaterialIndex, static o => o.Scale);

        if (pmx is not null)
        {
            var result = new MaterialSnapshot[pmx.Materials.Count];
            for (int i = 0; i < pmx.Materials.Count; i++)
            {
                var mat = pmx.Materials[i];
                D3D12MaterialBindingProfileRow? row = null;
                rowMap?.TryGetValue(i, out row);
                bool explicitRole = row?.ExplicitRole ?? false;
                StyleMaterialRole resolvedRole = explicitRole
                    ? D3D12ViewRendererHost.ToContractRole(row!.ViewRole)
                    : (guessMaterialRoles ? RenderingStyleDefinitionBase.GuessMaterialRole(mat.Name) : StyleMaterialRole.Body);
                IReadOnlyList<StyleMaterialBindingData> bindings = row?.PluginBindings is { Count: > 0 }
                    ? Array.AsReadOnly(row.PluginBindings.Select(D3D12ViewRendererHost.DetachBindingData).ToArray())
                    : Array.Empty<StyleMaterialBindingData>();
                StyleMaterialTreatmentParameters? treatment = row?.ViewPmxMaterialTreatment is { } t
                    ? new StyleMaterialTreatmentParameters(t.Saturation, t.TransitionWidthScale, t.ValueContrast, t.ShadeGamma, t.HairHighlightStrength, t.HairHighlightWidth)
                    : null;
                StyleFaceEyeDefaults? faceEye = row is not null
                    ? new StyleFaceEyeDefaults(row.FaceNormalShadeStrength, row.FaceGeometricShadowStrength, row.EyeGeometricShadowStrength)
                    : null;
                float? outlineOverride = outlineMap is not null && outlineMap.TryGetValue(i, out float scale) ? scale : null;

                result[i] = new MaterialSnapshot(
                    i,
                    mat.Name,
                    mat.EnglishName,
                    mat.Diffuse,
                    mat.Specular,
                    mat.SpecularPower,
                    mat.Ambient,
                    mat.EdgeColor,
                    mat.EdgeSize,
                    mat.DrawMode.HasFlag(PmxDrawModeFlags.DrawEdge),
                    mat.DrawMode.HasFlag(PmxDrawModeFlags.BothFaces),
                    mat.TextureIndex,
                    mat.SphereTextureIndex,
                    (int)mat.SphereMode,
                    mat.ToonTextureIndex,
                    resolvedRole,
                    explicitRole,
                    bindings,
                    treatment,
                    faceEye,
                    outlineOverride);
            }

            return Array.AsReadOnly(result);
        }

        var surfaceMats = obj.Source.Surface.Snapshot.Materials;
        var surfaceBindings = obj.Source.Surface.Materials;
        var flagMats = obj.Source.Materials;
        var fallback = new MaterialSnapshot[surfaceMats.Count];
        for (int i = 0; i < surfaceMats.Count; i++)
        {
            var m = surfaceMats[i];
            var b = surfaceBindings[i];
            var f = flagMats[i];
            D3D12MaterialBindingProfileRow? row = null;
            rowMap?.TryGetValue(i, out row);
            bool explicitRole = row?.ExplicitRole ?? false;
            StyleMaterialRole resolvedRole = explicitRole
                ? D3D12ViewRendererHost.ToContractRole(row!.ViewRole)
                : StyleMaterialRole.Body;
            fallback[i] = new MaterialSnapshot(
                i,
                m.Name,
                string.Empty,
                m.Diffuse,
                m.Specular,
                m.Shininess,
                m.Ambient,
                Vector4.One,
                1f,
                b.DoubleSided,
                !f.SurfaceEnabled,
                m.DiffuseTexture,
                b.SphereTexture,
                (int)b.SphereMode,
                m.ToonTexture,
                resolvedRole,
                explicitRole,
                Array.Empty<StyleMaterialBindingData>());
        }

        return Array.AsReadOnly(fallback);
    }

    private static IReadOnlyList<PoseDraftSnapshot> MergeStagedHostDrafts(
        PoseDraftSnapshot[] baseDrafts,
        Guid objectId,
        PmxModel? pmx,
        int activeFrame,
        IReadOnlyDictionary<(Guid ObjectId, int BoneIndex), (bool Clear, Vector3 Translation, Quaternion Rotation)>? stagedBones,
        IReadOnlyDictionary<(Guid ObjectId, int MorphIndex), (bool Clear, float Weight)>? stagedMorphs)
    {
        bool hasBones = stagedBones is { Count: > 0 } && stagedBones.Keys.Any(k => k.ObjectId == objectId);
        bool hasMorphs = stagedMorphs is { Count: > 0 } && stagedMorphs.Keys.Any(k => k.ObjectId == objectId);
        if (!hasBones && !hasMorphs)
            return baseDrafts;

        var byFrame = new Dictionary<int, (Dictionary<int, BonePoseDraft> Bones, Dictionary<int, MorphPoseDraft> Morphs)>();
        foreach (var snap in baseDrafts)
        {
            var bMap = snap.Bones.ToDictionary(static b => b.BoneIndex);
            var mMap = snap.Morphs.ToDictionary(static m => m.MorphIndex);
            byFrame[snap.Frame] = (bMap, mMap);
        }

        if (!byFrame.TryGetValue(activeFrame, out var activeBucket))
        {
            activeBucket = (new Dictionary<int, BonePoseDraft>(), new Dictionary<int, MorphPoseDraft>());
            byFrame[activeFrame] = activeBucket;
        }

        if (hasBones)
        {
            foreach (var (key, entry) in stagedBones!)
            {
                if (key.ObjectId != objectId)
                    continue;
                if (entry.Clear)
                {
                    activeBucket.Bones.Remove(key.BoneIndex);
                }
                else
                {
                    string name = pmx is not null && (uint)key.BoneIndex < (uint)pmx.Bones.Count
                        ? pmx.Bones[key.BoneIndex].Name
                        : $"Bone_{key.BoneIndex}";
                    activeBucket.Bones[key.BoneIndex] = new BonePoseDraft(key.BoneIndex, name, entry.Translation, Quaternion.Normalize(entry.Rotation));
                }
            }
        }

        if (hasMorphs)
        {
            foreach (var (key, entry) in stagedMorphs!)
            {
                if (key.ObjectId != objectId)
                    continue;
                if (entry.Clear)
                {
                    activeBucket.Morphs.Remove(key.MorphIndex);
                }
                else
                {
                    string name = pmx is not null && (uint)key.MorphIndex < (uint)pmx.Morphs.Count
                        ? pmx.Morphs[key.MorphIndex].Name
                        : $"Morph_{key.MorphIndex}";
                    activeBucket.Morphs[key.MorphIndex] = new MorphPoseDraft(key.MorphIndex, name, entry.Weight);
                }
            }
        }

        var result = new List<PoseDraftSnapshot>(byFrame.Count);
        foreach (var (frame, bucket) in byFrame.OrderBy(static p => p.Key))
        {
            if (bucket.Bones.Count == 0 && bucket.Morphs.Count == 0)
                continue;
            result.Add(new PoseDraftSnapshot(
                objectId,
                frame,
                Array.AsReadOnly(bucket.Bones.Values.OrderBy(static b => b.BoneIndex).ToArray()),
                Array.AsReadOnly(bucket.Morphs.Values.OrderBy(static m => m.MorphIndex).ToArray())));
        }

        return Array.AsReadOnly(result.ToArray());
    }

    private static (
        IReadOnlyList<Matrix4x4>? BoneWorlds,
        IReadOnlyDictionary<int, float> MorphWeights,
        IReadOnlyDictionary<int, bool> IkOverrides)
        EvaluateActorPluginFallback(
            PmxModel pmx,
            SceneActorMotion actor,
            double currentFrame,
            IReadOnlyDictionary<int, Matrix4x4>? outsideParents = null,
            IReadOnlyDictionary<int, Yukiori.Animation.OutsideParentTrackWindow>? outsideParentTrackWindows = null)
    {
        var motion = actor.Detachment?.Filter(actor.Motion) ?? actor.Motion;
        var ikMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int b = 0; b < pmx.Bones.Count; b++)
        {
            if (pmx.Bones[b].Flags.HasFlag(PmxBoneFlags.Ik))
                ikMap.TryAdd(pmx.Bones[b].Name, b);
        }

        var ikAdapter = new MmdIkMotionAdapter(ikMap, motion);
        var morphs = new PmxMorphAdapter(pmx);
        var materialMorphs = new PmxMaterialMorphAdapter(pmx);
        var extendedMorphs = new PmxExtendedMorphAdapter(pmx);
        var impulseMorphs = new PmxImpulseMorphAdapter(pmx);
        var morphNames = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var pair in morphs.SupportedMorphIndices)
            morphNames.TryAdd(pair.Key, pair.Value);
        foreach (var pair in materialMorphs.SupportedMorphIndices)
            morphNames.TryAdd(pair.Key, pair.Value);
        foreach (var pair in extendedMorphs.SupportedMorphIndices)
            morphNames.TryAdd(pair.Key, pair.Value);
        foreach (var pair in impulseMorphs.SupportedMorphIndices)
            morphNames.TryAdd(pair.Key, pair.Value);

        var morphMotion = new MmdMorphMotionAdapter(morphNames, motion);
        var clip = MmdBoneMotionAdapter.Convert(motion);
        uint duration = Math.Max(Math.Max(clip.DurationFrames, ikAdapter.DurationFrames), morphMotion.DurationFrames);
        double localFrame = Math.Clamp(currentFrame, 0, duration);

        var ikOverrides = ikAdapter.HasMatchedSwitches
            ? ikAdapter.Evaluate((uint)Math.Floor(localFrame))
            : EmptyPluginIkOverrides;
        var morphWeights = actor.MorphsEnabled && morphMotion.HasMatchedTracks
            ? morphMotion.Evaluate(localFrame)
            : EmptyPluginMorphWeights;

        IReadOnlyList<Matrix4x4>? boneWorlds = null;
        if (pmx.Bones.Count > 0)
        {
            try
            {
                var rigBones = new Yukiori.Animation.RigBone[pmx.Bones.Count];
                for (int b = 0; b < pmx.Bones.Count; b++)
                {
                    var bone = pmx.Bones[b];
                    bool rotate = bone.Flags.HasFlag(PmxBoneFlags.AppendRotate);
                    bool translate = bone.Flags.HasFlag(PmxBoneFlags.AppendTranslate);
                    Yukiori.Animation.AppendTransform? append = rotate || translate
                        ? new Yukiori.Animation.AppendTransform(bone.AppendBoneIndex, bone.AppendWeight, bone.Flags.HasFlag(PmxBoneFlags.AppendLocal), rotate, translate)
                        : null;
                    Yukiori.Animation.IkDefinition? ik = bone.Flags.HasFlag(PmxBoneFlags.Ik)
                        ? CreateIkDefinitionForSnapshot(bone)
                        : null;
                    rigBones[b] = new Yukiori.Animation.RigBone(
                        bone.Name,
                        bone.Position,
                        bone.ParentIndex,
                        bone.DeformDepth,
                        bone.Flags.HasFlag(PmxBoneFlags.DeformAfterPhysics),
                        append,
                        ik,
                        bone.Flags.HasFlag(PmxBoneFlags.FixedAxis) ? bone.FixedAxis : null);
                }

                var rig = new Yukiori.Animation.CharacterRig(
                    rigBones,
                    Array.Empty<SceneVertex>(),
                    Array.Empty<Yukiori.Animation.SkinBinding>(),
                    Yukiori.Animation.UnsupportedRigFeatures.None,
                    Yukiori.Animation.BoneEvaluationSchedule.Mmd);
                var morphPose = actor.MorphsEnabled && morphMotion.HasMatchedTracks
                    ? morphs.Evaluate(morphWeights)
                    : null;
                var evalOptions = new Yukiori.Animation.CharacterEvaluationOptions(
                    actor.IkEnabled,
                    ikOverrides.Count > 0 ? ikOverrides : null,
                    morphPose,
                    OutsideParents: outsideParents,
                    OutsideParentTrackWindows: outsideParentTrackWindows);
                boneWorlds = new Yukiori.Animation.CharacterAnimator(rig, clip).SampleBoneWorldMatrices(localFrame, evalOptions);
            }
            catch (ArgumentException)
            {
                boneWorlds = null;
            }
        }

        return (boneWorlds, morphWeights, ikOverrides);
    }

    private static Yukiori.Animation.IkDefinition CreateIkDefinitionForSnapshot(PmxBone bone)
    {
        float angle = bone.IkLimit * 0.25f;
        int iterations = bone.IkIterationCount;
        if (angle != 0f)
            iterations = Math.Max(iterations, (int)MathF.Min(360f, 3.141592025756836f / angle));
        var links = bone.IkLinks.Select(static link => new Yukiori.Animation.IkLinkDefinition(
            link.BoneIndex,
            link.EnableLimit ? link.LimitMin : null,
            link.EnableLimit ? link.LimitMax : null)).ToArray();
        return new Yukiori.Animation.IkDefinition(bone.IkTargetBoneIndex, iterations, angle, links);
    }

    private static Quaternion SafeQuaternionFromMatrix(Matrix4x4 matrix)
    {
        var q = Quaternion.CreateFromRotationMatrix(matrix);
        float lenSq = q.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    private static IReadOnlyList<BoneSnapshot> BuildBoneSnapshots(
        PmxModel? pmx,
        SceneActorMotion? actor,
        IReadOnlyList<Matrix4x4>? boneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? outsideParents,
        IReadOnlyDictionary<int, bool>? ikOverrides,
        IReadOnlyDictionary<int, BonePoseDraft>? activeBoneDrafts)
    {
        if (pmx is null)
            return Array.Empty<BoneSnapshot>();

        var keyCounts = actor?.Motion.BoneKeyframes
            .GroupBy(static k => k.BoneName, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);
        bool hasWorlds = boneWorlds is not null && boneWorlds.Count == pmx.Bones.Count;
        var result = new BoneSnapshot[pmx.Bones.Count];
        for (int i = 0; i < pmx.Bones.Count; i++)
        {
            var b = pmx.Bones[i];
            int count = keyCounts is not null && keyCounts.TryGetValue(b.Name, out int c) ? c : 0;

            Vector3 currentTranslation = Vector3.Zero;
            Quaternion currentRotation = Quaternion.Identity;
            if (hasWorlds)
            {
                int parent = b.ParentIndex;
                Vector3 localRest = (uint)parent < (uint)pmx.Bones.Count
                    ? b.Position - pmx.Bones[parent].Position
                    : b.Position;
                Matrix4x4 localMatrix;
                bool hasLocal = false;
                if (outsideParents is not null && outsideParents.TryGetValue(i, out var external) && Matrix4x4.Invert(external, out var invExternal))
                {
                    localMatrix = boneWorlds![i] * invExternal;
                    localMatrix.Translation += localRest;
                    hasLocal = true;
                }
                else if (parent < 0)
                {
                    if (outsideParents is not null && outsideParents.TryGetValue(-1, out var modelParent) && Matrix4x4.Invert(modelParent, out var invModelParent))
                        localMatrix = boneWorlds![i] * invModelParent;
                    else
                        localMatrix = boneWorlds![i];
                    hasLocal = true;
                }
                else if ((uint)parent < (uint)boneWorlds!.Count && Matrix4x4.Invert(boneWorlds[parent], out var invParent))
                {
                    localMatrix = boneWorlds[i] * invParent;
                    hasLocal = true;
                }
                else
                {
                    localMatrix = Matrix4x4.Identity;
                }

                if (hasLocal)
                {
                    var delta = localMatrix.Translation - localRest;
                    if (float.IsFinite(delta.X) && float.IsFinite(delta.Y) && float.IsFinite(delta.Z))
                        currentTranslation = delta;
                    currentRotation = SafeQuaternionFromMatrix(localMatrix);
                }
            }

            if (activeBoneDrafts is not null && activeBoneDrafts.TryGetValue(i, out var boneDraft))
            {
                currentTranslation = boneDraft.Translation;
                currentRotation = boneDraft.Rotation;
            }

            bool? ikOverride = b.Flags.HasFlag(PmxBoneFlags.Ik) && ikOverrides is not null && ikOverrides.TryGetValue(i, out bool ov)
                ? ov
                : null;

            result[i] = new BoneSnapshot(
                i,
                b.Name,
                b.EnglishName,
                b.ParentIndex,
                b.Position,
                b.Flags.HasFlag(PmxBoneFlags.AllowRotate),
                b.Flags.HasFlag(PmxBoneFlags.AllowTranslate),
                b.Flags.HasFlag(PmxBoneFlags.Ik),
                b.Flags.HasFlag(PmxBoneFlags.Visible),
                currentTranslation,
                currentRotation,
                ikOverride,
                count);
        }

        return Array.AsReadOnly(result);
    }

    private static IReadOnlyList<MorphSnapshot> BuildMorphSnapshots(
        PmxModel? pmx,
        SceneActorMotion? actor,
        IReadOnlyDictionary<int, float>? morphWeights,
        IReadOnlyDictionary<int, float>? activeMorphDrafts)
    {
        if (pmx is null)
            return Array.Empty<MorphSnapshot>();

        var keyCounts = actor?.Motion.MorphKeyframes
            .GroupBy(static k => k.MorphName, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);
        var result = new MorphSnapshot[pmx.Morphs.Count];
        for (int i = 0; i < pmx.Morphs.Count; i++)
        {
            var m = pmx.Morphs[i];
            int count = keyCounts is not null && keyCounts.TryGetValue(m.Name, out int c) ? c : 0;
            float weight = morphWeights is not null && morphWeights.TryGetValue(i, out float w) ? w : 0f;
            if (activeMorphDrafts is not null && activeMorphDrafts.TryGetValue(i, out float draftWeight))
                weight = draftWeight;
            result[i] = new MorphSnapshot(
                i,
                m.Name,
                m.EnglishName,
                m.ControlPanel,
                (byte)m.Type,
                weight,
                count);
        }

        return Array.AsReadOnly(result);
    }

    private static IReadOnlyList<PoseDraftSnapshot> ConvertRecoveryActorDrafts(EditorRecoveryActorState state, PmxModel? pmx)
    {
        var byFrame = new Dictionary<int, (List<BonePoseDraft> Bones, List<MorphPoseDraft> Morphs)>();
        foreach (var bone in state.Bones)
        {
            int frame = bone.Frame ?? 0;
            if (!byFrame.TryGetValue(frame, out var bucket))
                byFrame[frame] = bucket = ([], []);
            string name = pmx is not null && (uint)bone.Index < (uint)pmx.Bones.Count ? pmx.Bones[bone.Index].Name : $"Bone_{bone.Index}";
            var trans = new Vector3((float)(bone.X ?? 0m), (float)(bone.Y ?? 0m), (float)(bone.Z ?? 0m));
            var rot = bone.RotationEdited
                ? Quaternion.CreateFromYawPitchRoll(
                    (float)((bone.Yaw ?? 0m) * (decimal)MathF.PI / 180m),
                    (float)((bone.Pitch ?? 0m) * (decimal)MathF.PI / 180m),
                    (float)((bone.Roll ?? 0m) * (decimal)MathF.PI / 180m))
                : bone.SampledRotation;
            bucket.Bones.Add(new BonePoseDraft(bone.Index, name, trans, rot));
        }

        foreach (var morph in state.Morphs)
        {
            int frame = morph.Frame ?? 0;
            if (!byFrame.TryGetValue(frame, out var bucket))
                byFrame[frame] = bucket = ([], []);
            string name = pmx is not null && (uint)morph.Index < (uint)pmx.Morphs.Count ? pmx.Morphs[morph.Index].Name : $"Morph_{morph.Index}";
            bucket.Morphs.Add(new MorphPoseDraft(morph.Index, name, (float)(morph.Weight ?? 0m)));
        }

        return byFrame.OrderBy(static p => p.Key)
            .Select(p => new PoseDraftSnapshot(state.ObjectId, p.Key, Array.AsReadOnly(p.Value.Bones.ToArray()), Array.AsReadOnly(p.Value.Morphs.ToArray())))
            .ToArray();
    }

    private static (CameraSnapshot Camera, LightSnapshot Light, SelfShadowSnapshot SelfShadow) EvaluateScenePoses(
        VmdMotion? sceneMotion,
        ScenePmmControlState? pmmControls,
        double frame,
        CameraSnapshot? cameraDraft = null,
        LightSnapshot? lightDraft = null,
        SelfShadowSnapshot? shadowDraft = null)
    {
        CameraSnapshot camSnap;
        LightSnapshot lightSnap;
        SelfShadowSnapshot shadowSnap;

        if (sceneMotion is null && pmmControls is null)
        {
            camSnap = new CameraSnapshot(new Vector3(0f, 10f, 0f), Vector3.Zero, -45f, 30f, true);
            lightSnap = new LightSnapshot(new Vector3(0.6f, 0.6f, 0.6f), new Vector3(-0.5f, -1f, 0.5f));
            shadowSnap = new SelfShadowSnapshot(0, 0f);
        }
        else
        {
            var tracks = sceneMotion is not null ? new VmdSceneTracks(sceneMotion) : null;
            var camOpt = tracks?.CameraAt(frame) ?? pmmControls?.CameraAt(frame);
            var lightOpt = tracks?.LightAt(frame);
            var shadow = tracks?.SelfShadowAt(frame);
            var parent = pmmControls?.CameraParentAt(frame);

            camSnap = camOpt is { } cam
                ? new CameraSnapshot(
                    cam.LookAt,
                    cam.Angle,
                    cam.Distance,
                    cam.Fov,
                    cam.Perspective,
                    parent?.ObjectId,
                    parent?.BoneIndex ?? (cam.ParentModelIndex >= 0 ? cam.ParentBoneIndex : null),
                    cam.IgnoreParentRotation,
                    cam.ViewOffset)
                : new CameraSnapshot(new Vector3(0f, 10f, 0f), Vector3.Zero, -45f, 30f, true);

            lightSnap = lightOpt is { } light
                ? new LightSnapshot(light.Color, light.Direction)
                : new LightSnapshot(new Vector3(0.6f, 0.6f, 0.6f), new Vector3(-0.5f, -1f, 0.5f));
            shadowSnap = shadow is { } s ? new SelfShadowSnapshot(s.Mode, s.Distance) : new SelfShadowSnapshot(0, 0f);
        }

        if (cameraDraft is not null)
            camSnap = cameraDraft;
        if (lightDraft is not null)
            lightSnap = lightDraft;
        if (shadowDraft is not null)
            shadowSnap = shadowDraft;
        return (camSnap, lightSnap, shadowSnap);
    }
}
