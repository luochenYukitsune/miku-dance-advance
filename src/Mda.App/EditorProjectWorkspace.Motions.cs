// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    public void CommitMotion(Guid objectId, VmdMotion motion) => CommitMotion(objectId, motion, null);
    internal void CommitMotion(Guid objectId, VmdMotion motion, Action<bool>? poseDraftHistory)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var old = Motions.Single(actor => actor.ObjectId == objectId);
        var captured = CaptureActorMotion(old, motion);
        Edit(edit =>
        {
            int index = edit.Motions.FindIndex(actor => actor.ObjectId == objectId);
            if (index < 0) throw new InvalidOperationException(EditorLocalization.Text("选中的模型已被移除。"));
            edit.Motions[index] = edit.Motions[index] with
            {
                Motion = captured.Motion,
                Asset = captured.Asset,
                BindingMetadata = captured.BindingMetadata
            };
        }, null, poseDraftHistory: poseDraftHistory);
        PluginService?.EventBus.Publish(new AnimationChangedEvent(DateTimeOffset.UtcNow, DocumentId, objectId, "commit-motion"));
    }

    internal SceneActorMotion CaptureActorMotion(SceneActorMotion actor, VmdMotion motion, string defaultName = "motion.vmd")
    {
        var fallback = actor.Asset is { } previous
            ? new SceneMotionBindingMetadata(
                previous.AnsiCodePage,
                previous.Name,
                previous.Motion.ModelName,
                previous.Motion.OriginalModelName)
            : actor.BindingMetadata;
        int codePage = fallback?.AnsiCodePage ?? importedMotionCodePages.GetValueOrDefault(actor.ObjectId, 932);
        string assetName = fallback?.AssetName ?? defaultName;
        var candidateMotion = fallback is { ConfirmedModelName: { } confirmedName }
            && (!string.Equals(motion.ModelName, confirmedName, StringComparison.Ordinal)
                || !ReferenceEquals(motion.OriginalModelName, fallback.ConfirmedOriginalModelName))
            ? WithModelHeader(motion, confirmedName, fallback.ConfirmedOriginalModelName)
            : motion;
        var asset = CaptureMotion(candidateMotion, assetName, new VmdWriteOptions { AnsiCodePage = codePage });
        return actor with
        {
            Motion = asset?.Motion ?? candidateMotion,
            Asset = asset,
            BindingMetadata = asset is null ? fallback : null
        };
    }

    internal static VmdMotion WithModelHeader(VmdMotion motion, string modelName, VmdEncodedName? originalModelName) => new()
    {
        ModelName = modelName,
        OriginalModelName = originalModelName,
        BoneKeyframes = motion.BoneKeyframes,
        MorphKeyframes = motion.MorphKeyframes,
        CameraKeyframes = motion.CameraKeyframes,
        LightKeyframes = motion.LightKeyframes,
        SelfShadowKeyframes = motion.SelfShadowKeyframes,
        IkKeyframes = motion.IkKeyframes,
        Diagnostics = motion.Diagnostics
    };

    internal static SceneMotionAsset? CaptureMotion(VmdMotion motion, string name, VmdWriteOptions options)
    {
        try { return SceneMotionAsset.FromMotion(motion, name, options); }
        catch (ArgumentException error) when (error.ParamName == "header.modelName" && options.ModelNameOverride is null)
        {
            // PMX/PMM display names have no VMD's twenty-byte header restriction. Keep all authored
            // tracks intact; the save/export host must ask for an explicit encodable header.
            return null;
        }
        catch (ArgumentException error) when (error.ParamName?.EndsWith(".name", StringComparison.Ordinal) == true)
        {
            // Keep PMM's full channel names editable. PMA/VMD serialization reports its own
            // format restriction before writing; ordinary pose edits must not truncate them.
            return null;
        }
    }

    /// <summary>Registers all prepared actor/scene drafts as one undoable project transaction.</summary>
    public void CommitDraftMotions(IReadOnlyDictionary<Guid, VmdMotion> motions, VmdMotion? sceneMotion,
        uint cameraFrame = 0, PmmCameraPose? cameraPose = null)
        => CommitDraftMotions(motions, sceneMotion, cameraFrame, cameraPose, registerSelfShadowDraft: false);

    internal void CommitDraftMotions(IReadOnlyDictionary<Guid, VmdMotion> motions, VmdMotion? sceneMotion,
        uint cameraFrame, PmmCameraPose? cameraPose, bool registerSelfShadowDraft)
    {
        RequireNoActivePluginTransaction();
        var source = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var authored = source.CaptureAuthoredContent();
        var actors = authored.Motions.ToDictionary(actor => actor.ObjectId);
        var replacements = motions.ToDictionary(pair => pair.Key, pair => CaptureActorMotion(actors[pair.Key], pair.Value));
        var oldScene = authored.SceneMotion;
        var sceneAsset = sceneMotion is null ? null : SceneMotionAsset.FromMotion(sceneMotion, oldScene?.Name ?? "scene.vmd",
            new() { AnsiCodePage = oldScene?.AnsiCodePage ?? 932 });
        if (replacements.Count == 0 && sceneAsset is null) return;
        bool clearCamera = sceneAsset is not null
            && (cameraPose is not null || !SceneTrackEquality.CameraTracksEqual(oldScene?.Motion.CameraKeyframes ?? [], sceneAsset.Motion.CameraKeyframes));
        bool clearLight = sceneAsset is not null
            && (!SceneTrackEquality.LightTracksEqual(oldScene?.Motion.LightKeyframes ?? [], sceneAsset.Motion.LightKeyframes)
                || (HostBridge?.CaptureMainLightDraft() is { } ld
                    && sceneAsset.Motion.LightKeyframes.Any(k => k.Color == ld.Color && k.Direction == ld.Direction)));
        var applyClearSceneDrafts = (clearCamera || clearLight) && HostBridge is not null
            ? HostBridge.PrepareClearSceneDrafts(clearCamera, clearLight)
            : null;
        var applyClearShadow = registerSelfShadowDraft && HostBridge?.CaptureSelfShadowDraft() is { } shadow
            ? HostBridge.PrepareSelfShadowDraft(shadow, clearDraft: true)
            : null;
        Action<bool>? postRefresh = null;
        bool hasPostRefresh = applyClearSceneDrafts is not null || applyClearShadow is not null;
        Edit(edit =>
        {
            for (int index = 0; index < edit.Motions.Count; index++)
                if (replacements.TryGetValue(edit.Motions[index].ObjectId, out var actor)) edit.Motions[index] = actor;
            if (sceneAsset is not null) edit.SceneMotion = sceneAsset;
            if (cameraPose is { } camera && edit.PmmControls is { } controls)
                edit.PmmControls = controls.WithCameraParent(cameraFrame,
                    RegisteredCamera(sceneAsset?.Motion, cameraFrame, camera));
        },
        commitMappings: hasPostRefresh
            ? () =>
            {
                postRefresh = applyClearSceneDrafts?.Invoke();
                postRefresh += applyClearShadow?.Invoke();
            }
            : null,
        postRefreshDraftHistory: hasPostRefresh
            ? undoing => postRefresh?.Invoke(undoing)
            : null);
    }

    /// <summary>Bindings whose complete authored motion needs an explicit VMD model header before
    /// PMA save/export. This read has no edit or Undo side effect.</summary>
    public IReadOnlyList<SceneActorMotion> GetMotionHeaderRequirements()
        => InspectUncapturedMotions(Motions).MissingHeaders;

    /// <summary>Checks whether a single target actor needs an explicit VMD model header before single-actor export.</summary>
    public IReadOnlyList<SceneActorMotion> GetMotionHeaderRequirements(Guid objectId)
        => InspectUncapturedMotions(Motions.Where(actor => actor.ObjectId == objectId).ToArray()).MissingHeaders;

    internal IReadOnlyDictionary<Guid, SceneMotionAsset> CaptureTemporaryRecoveryMotionAssets(
        IReadOnlyList<SceneActorMotion> missingHeaderActors,
        CancellationToken token = default)
    {
        var result = new Dictionary<Guid, SceneMotionAsset>(missingHeaderActors.Count);
        foreach (var actor in missingHeaderActors)
        {
            token.ThrowIfCancellationRequested();
            // Use an empty temporary VMD header only inside the detached recovery archive;
            // OpenRecovery restores the original unconfirmed state without truncating or rewriting the model name.
            result[actor.ObjectId] = SceneMotionAsset.FromMotion(
                actor.Motion,
                MotionAssetName(actor),
                new VmdWriteOptions { AnsiCodePage = MotionCodePage(actor), ModelNameOverride = "" });
        }
        return result;
    }

    public IReadOnlyList<string> GetMotionPersistenceErrors() => InspectUncapturedMotions(Motions).Errors;

    private (IReadOnlyList<SceneActorMotion> MissingHeaders, IReadOnlyList<string> Errors) InspectUncapturedMotions(
        IReadOnlyList<SceneActorMotion> actors, CancellationToken token = default)
    {
        var missingHeaders = new List<SceneActorMotion>();
        var errors = new List<string>();
        foreach (var actor in actors)
        {
            token.ThrowIfCancellationRequested();
            if (actor.Asset is not null) continue;
            var inspectedMotion = actor.BindingMetadata is { ConfirmedModelName: { } confirmedName }
                ? WithModelHeader(actor.Motion, confirmedName, actor.BindingMetadata.ConfirmedOriginalModelName)
                : actor.Motion;
            try { _ = VmdWriter.ToBytes(inspectedMotion, new() { AnsiCodePage = MotionCodePage(actor) }); }
            catch (ArgumentException error) when (error.ParamName == "header.modelName") { missingHeaders.Add(actor); }
            catch (ArgumentException error) { errors.Add(actor.Model.Name + ": " + error.Message); }
        }
        return (missingHeaders.AsReadOnly(), errors.AsReadOnly());
    }

    private int MotionCodePage(SceneActorMotion actor)
        => actor.Asset?.AnsiCodePage ?? actor.BindingMetadata?.AnsiCodePage ?? importedMotionCodePages.GetValueOrDefault(actor.ObjectId, 932);

    private static string MotionAssetName(SceneActorMotion actor, string defaultName = "motion.vmd")
        => actor.Asset?.Name ?? actor.BindingMetadata?.AssetName ?? defaultName;

    /// <summary>Captures a user-supplied header as one undoable motion edit. Model display names and
    /// source files are unchanged; an invalid header fails before publication.</summary>
    public void SetMotionHeader(Guid objectId, string modelNameOverride)
    {
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(modelNameOverride);
        var old = Motions.Single(actor => actor.ObjectId == objectId);
        var asset = SceneMotionAsset.FromMotion(old.Motion, MotionAssetName(old), new()
        { AnsiCodePage = MotionCodePage(old), ModelNameOverride = modelNameOverride });
        Edit(edit =>
        {
            int index = edit.Motions.FindIndex(actor => actor.ObjectId == objectId);
            if (index < 0) throw new InvalidOperationException(EditorLocalization.Text("选中的模型已被移除。"));
            edit.Motions[index] = edit.Motions[index] with { Motion = asset.Motion, Asset = asset, BindingMetadata = null };
        });
    }

    public void BindMotion(Guid objectId, SceneMotionAsset asset)
    {
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(asset);
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        Edit(edit =>
        {
            int index = edit.Motions.FindIndex(actor => actor.ObjectId == objectId);
            if (index < 0) throw new InvalidOperationException(EditorLocalization.Text("请选择动作所属的模型。"));
            edit.Motions[index] = edit.Motions[index] with { Motion = asset.Motion, Asset = asset, BindingMetadata = null };
        });
    }

    private static readonly PmmCameraPose UnparentedCameraPose = new(Vector3.Zero, Vector3.Zero, 0, 30, true, ParentModelIndex: -1, ParentBoneIndex: -1);

    public void CommitSceneMotion(VmdMotion motion) => CommitSceneMotion(motion, 0, null, clearCameraParent: false);

    public void CommitSceneMotion(VmdMotion motion, uint cameraFrame, PmmCameraPose? cameraPose)
        => CommitSceneMotion(motion, cameraFrame, cameraPose, clearCameraParent: false);

    internal void CommitSceneMotion(VmdMotion motion, uint cameraFrame, PmmCameraPose? cameraPose, bool clearCameraParent)
    {
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(motion);
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var old = session.CaptureAuthoredContent().SceneMotion;
        var asset = EditorProjectInterchange.HasSceneKeys(motion)
            ? SceneMotionAsset.FromMotion(motion, old?.Name ?? "scene.vmd",
                new VmdWriteOptions { AnsiCodePage = old?.AnsiCodePage ?? 932 })
            : null;
        bool clearedCameraTrack = old?.Motion.CameraKeyframes.Count > 0 && motion.CameraKeyframes.Count == 0;
        bool clearedLightTrack = old?.Motion.LightKeyframes.Count > 0 && motion.LightKeyframes.Count == 0;
        Edit(edit =>
        {
            edit.SceneMotion = asset;
            if (edit.PmmControls is not { } controls) return;
            if (cameraPose is { } camera)
                controls = controls.WithCameraParent(cameraFrame,
                    RegisteredCamera(asset?.Motion, cameraFrame, camera));
            else if (clearedCameraTrack)
                controls = controls.WithoutCameraTrack();
            else if (clearCameraParent)
            {
                controls = asset?.Motion.CameraKeyframes.Any(key => key.Frame == cameraFrame) == true
                    ? controls.WithCameraParent(cameraFrame, RegisteredCamera(asset.Motion, cameraFrame, UnparentedCameraPose))
                    : controls.WithoutCameraParent(cameraFrame);
            }
            if (clearedLightTrack)
                controls = controls.WithoutLightTrack();
            edit.PmmControls = controls;
        });
        PluginService?.EventBus.Publish(new AnimationChangedEvent(DateTimeOffset.UtcNow, DocumentId, null, "commit-scene-motion"));
    }

    private static PmmCameraPose RegisteredCamera(VmdMotion? motion, uint frame, PmmCameraPose parent)
    {
        var key = motion?.CameraKeyframes.LastOrDefault(value => value.Frame == frame)
            ?? throw new InvalidOperationException("A registered camera parent requires its matching authored camera key.");
        // The numeric editor accepts fractional FOV; VMD registration rounds it to its integer
        // field. Retained PMM local values must use that same actual key, including this rounding.
        return parent with { LookAt = key.Interest, Angle = key.Rotation, Distance = key.Distance,
            Fov = key.ViewAngle, Perspective = key.Perspective, ViewOffset = Vector2.Zero };
    }
}
