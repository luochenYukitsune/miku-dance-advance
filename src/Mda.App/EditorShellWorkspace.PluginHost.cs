// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Immutable;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

public sealed partial class EditorShellViewModel : IWorkspaceHostBridge
{
    private void AttachWorkspaceHostBridge()
    {
        Workspace.HostBridge = this;
        Workspace.UiThreadMarshaler = work =>
        {
            if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(work);
            return work();
        };
    }

    private void PublishPluginFrameChanged()
    {
        Workspace.InvalidateWorkspaceSnapshot();
        var bus = (PluginService ?? Workspace.PluginService)?.EventBus;
        if (bus is null) return;
        uint duration = Workspace.Session?.DurationFrames ?? 0;
        bus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, CurrentFrame, duration, IsPlaying));
    }

    private void PublishPluginPlaybackStateChanged()
    {
        Workspace.InvalidateWorkspaceSnapshot();
        var bus = (PluginService ?? Workspace.PluginService)?.EventBus;
        if (bus is null) return;
        bus.Publish(new PlaybackStateChangedEvent(DateTimeOffset.UtcNow, IsPlaying, CurrentFrame));
    }

    private void PublishPluginSelectionChanged()
    {
        Workspace.InvalidateWorkspaceSnapshot();
        var bus = (PluginService ?? Workspace.PluginService)?.EventBus;
        if (bus is null) return;
        bus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, Workspace.CaptureSelectionSummary()));
    }

    double IWorkspaceHostBridge.CurrentFrame => CurrentFrame;
    bool IWorkspaceHostBridge.IsPlaying => IsPlaying;

    SelectionSnapshot IWorkspaceHostBridge.CaptureSelection()
    {
        Guid? selectedObject = Browser.SelectedModel?.ObjectId;
        IReadOnlyList<int> selectedBones = Animation.SelectedBoneIndices.Count > 0
            ? Animation.SelectedBoneIndices
            : (Browser.SelectedBoneIndex is { } bi ? [bi] : Array.Empty<int>());
        IReadOnlyList<Guid> selectedLights = ViewportPickedLightId is { } lightId ? [lightId] : Array.Empty<Guid>();
        return new SelectionSnapshot(
            selectedObject,
            selectedBones,
            Browser.SelectedMorphIndex,
            MaterialInspector.SelectedMaterialIndex,
            selectedLights,
            Array.Empty<Guid>(),
            InspectorPage.ToString());
    }

    void IWorkspaceHostBridge.ApplySelection(SelectionUpdate update, bool publishEvent)
    {
        bool wasSuppressing = suppressSelectionEventInRefresh;
        suppressSelectionEventInRefresh = true;
        try
        {
            if (update.ClearSelectedObject)
                Browser.SelectedModel = null;
            else if (update.SelectedObjectId is { } objId)
                Browser.SelectedModel = Browser.Models.FirstOrDefault(m => m.ObjectId == objId);

            if (update.SelectedBoneIndices is not null)
            {
                Browser.HierarchyTab = 0;
                Browser.SelectedBoneIndex = update.SelectedBoneIndices.Count > 0 ? update.SelectedBoneIndices[^1] : null;
                Animation.SelectBones(update.SelectedBoneIndices);
            }

            if (update.ClearSelectedMorph)
                Browser.SelectedMorphIndex = null;
            else if (update.SelectedMorphIndex is { } morphIdx)
            {
                Browser.HierarchyTab = 1;
                Browser.SelectedMorphIndex = morphIdx;
            }

            if (update.ClearSelectedMaterial)
                MaterialInspector.SelectedMaterial = null;
            else if (update.SelectedMaterialIndex is { } matIdx && matIdx >= 0 && matIdx < MaterialInspector.Materials.Count)
                MaterialInspector.SelectedMaterial = MaterialInspector.Materials[matIdx];

            if (update.SelectedLightIds is not null)
                ViewportPickedLightId = update.SelectedLightIds.Count > 0 ? update.SelectedLightIds[0] : null;

            if (!string.IsNullOrWhiteSpace(update.ActiveInspectorPage) && Enum.TryParse<EditorInspectorPage>(update.ActiveInspectorPage, ignoreCase: true, out var page))
                ShowInspectorPage(page);
        }
        finally
        {
            suppressSelectionEventInRefresh = wasSuppressing;
        }

        if (publishEvent)
            PublishPluginSelectionChanged();
    }

    IReadOnlyList<PoseDraftSnapshot> IWorkspaceHostBridge.CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame)
    {
        var pkg = Animation.CaptureNativeDrafts(actors);
        var result = new List<PoseDraftSnapshot>();
        foreach (var state in pkg.Actors)
        {
            var actor = actors.FirstOrDefault(a => a.ObjectId == state.ObjectId);
            var pmx = actor?.Model;
            var byFrame = new Dictionary<int, (List<BonePoseDraft> Bones, List<MorphPoseDraft> Morphs)>();
            foreach (var b in state.Bones)
            {
                int f = b.Frame ?? frame;
                if (!byFrame.TryGetValue(f, out var bucket))
                    byFrame[f] = bucket = ([], []);
                string name = pmx is not null && (uint)b.Index < (uint)pmx.Bones.Count ? pmx.Bones[b.Index].Name : $"Bone_{b.Index}";
                var trans = new Vector3((float)(b.X ?? 0m), (float)(b.Y ?? 0m), (float)(b.Z ?? 0m));
                var rot = b.RotationEdited
                    ? Quaternion.CreateFromYawPitchRoll(
                        (float)((b.Yaw ?? 0m) * (decimal)MathF.PI / 180m),
                        (float)((b.Pitch ?? 0m) * (decimal)MathF.PI / 180m),
                        (float)((b.Roll ?? 0m) * (decimal)MathF.PI / 180m))
                    : b.SampledRotation;
                bucket.Bones.Add(new BonePoseDraft(b.Index, name, trans, rot));
            }
            foreach (var m in state.Morphs)
            {
                int f = m.Frame ?? frame;
                if (!byFrame.TryGetValue(f, out var bucket))
                    byFrame[f] = bucket = ([], []);
                string name = pmx is not null && (uint)m.Index < (uint)pmx.Morphs.Count ? pmx.Morphs[m.Index].Name : $"Morph_{m.Index}";
                bucket.Morphs.Add(new MorphPoseDraft(m.Index, name, (float)(m.Weight ?? 0m)));
            }
            foreach (var (f, bucket) in byFrame.OrderBy(static p => p.Key))
                result.Add(new PoseDraftSnapshot(state.ObjectId, f, Array.AsReadOnly(bucket.Bones.ToArray()), Array.AsReadOnly(bucket.Morphs.ToArray())));
        }
        return Array.AsReadOnly(result.ToArray());
    }

    Func<Action<bool>> IWorkspaceHostBridge.PrepareBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        => Animation.PreparePluginBoneDraft(objectId, boneIndex, CurrentFrame, translation, rotation, clear: false, () => Workspace.Motions);

    Func<Action<bool>> IWorkspaceHostBridge.PrepareClearBonePoseDraft(Guid objectId, int boneIndex)
        => Animation.PreparePluginBoneDraft(objectId, boneIndex, CurrentFrame, Vector3.Zero, Quaternion.Identity, clear: true, () => Workspace.Motions);

    Func<Action<bool>> IWorkspaceHostBridge.PrepareMorphPoseDraft(Guid objectId, int morphIndex, float weight)
        => Animation.PreparePluginMorphDraft(objectId, morphIndex, CurrentFrame, weight, clear: false, () => Workspace.Motions);

    Func<Action<bool>> IWorkspaceHostBridge.PrepareClearMorphPoseDraft(Guid objectId, int morphIndex)
        => Animation.PreparePluginMorphDraft(objectId, morphIndex, CurrentFrame, 0f, clear: true, () => Workspace.Motions);

    Action<bool> IWorkspaceHostBridge.ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        => ((IWorkspaceHostBridge)this).PrepareBonePoseDraft(objectId, boneIndex, translation, rotation)();

    Action<bool> IWorkspaceHostBridge.ClearBonePoseDraft(Guid objectId, int boneIndex)
        => ((IWorkspaceHostBridge)this).PrepareClearBonePoseDraft(objectId, boneIndex)();

    Action<bool> IWorkspaceHostBridge.ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight)
        => ((IWorkspaceHostBridge)this).PrepareMorphPoseDraft(objectId, morphIndex, weight)();

    Action<bool> IWorkspaceHostBridge.ClearMorphPoseDraft(Guid objectId, int morphIndex)
        => ((IWorkspaceHostBridge)this).PrepareClearMorphPoseDraft(objectId, morphIndex)();

    CameraSnapshot? IWorkspaceHostBridge.CaptureCameraDraft()
    {
        if (!SceneInspector.HasCameraDraft) return null;
        var cam = SceneInspector.CameraPose;
        ScenePmmCameraParent? parent = null;
        if (cam.ParentModelIndex >= 0 && Workspace.Session?.PmmControls is { } controls)
        {
            try { parent = controls.ResolveCameraParent(cam); }
            catch (InvalidDataException) { parent = null; }
        }
        return new CameraSnapshot(
            cam.LookAt,
            cam.Angle,
            cam.Distance,
            cam.Fov,
            cam.Perspective,
            parent?.ObjectId,
            parent?.BoneIndex ?? (cam.ParentModelIndex >= 0 ? cam.ParentBoneIndex : null),
            cam.IgnoreParentRotation,
            cam.ViewOffset);
    }

    LightSnapshot? IWorkspaceHostBridge.CaptureMainLightDraft()
    {
        if (!SceneInspector.HasLightDraft) return null;
        var light = SceneInspector.LightPose;
        return new LightSnapshot(light.Color, light.Direction);
    }

    SelfShadowSnapshot? IWorkspaceHostBridge.CaptureSelfShadowDraft()
    {
        if (!SceneInspector.HasSelfShadowDraft) return null;
        var shadow = SceneInspector.SelfShadowPose;
        return new SelfShadowSnapshot(shadow.Mode, shadow.Distance);
    }

    Func<Action<bool>> IWorkspaceHostBridge.PrepareCameraDraft(CameraSnapshot pose, bool clearDraft)
    {
        var beforePose = SceneInspector.CameraPose;
        bool beforeHasDraft = SceneInspector.HasCameraDraft;
        return () =>
        {
            var afterPose = ToPmmCameraPose(pose, Workspace.Session?.PmmControls, beforePose, CurrentFrame);
            if (clearDraft)
                SceneInspector.ClearCameraDraftFromPlugin();
            else
                SceneInspector.SetCameraDraftFromPlugin(afterPose);

            return undoing =>
            {
                if (undoing)
                {
                    if (beforeHasDraft) SceneInspector.SetCameraDraftFromPlugin(beforePose);
                    else SceneInspector.RestoreCameraPoseWithoutDraftFromPlugin(beforePose);
                }
                else
                {
                    if (clearDraft) SceneInspector.ClearCameraDraftFromPlugin();
                    else SceneInspector.SetCameraDraftFromPlugin(afterPose);
                }
            };
        };
    }

    Action<bool> IWorkspaceHostBridge.ApplyCameraDraft(CameraSnapshot pose, bool clearDraft)
        => ((IWorkspaceHostBridge)this).PrepareCameraDraft(pose, clearDraft)();

    Func<Action<bool>> IWorkspaceHostBridge.PrepareMainLightDraft(LightSnapshot pose, bool clearDraft)
    {
        var beforePose = SceneInspector.LightPose;
        bool beforeHasDraft = SceneInspector.HasLightDraft;
        var afterPose = new PmmLightPose(pose.Color, pose.Direction);
        return () =>
        {
            if (clearDraft)
                SceneInspector.ClearLightDraftFromPlugin();
            else
                SceneInspector.SetLightDraftFromPlugin(afterPose);

            return undoing =>
            {
                if (undoing)
                {
                    if (beforeHasDraft) SceneInspector.SetLightDraftFromPlugin(beforePose);
                    else SceneInspector.RestoreLightPoseWithoutDraftFromPlugin(beforePose);
                }
                else
                {
                    if (clearDraft) SceneInspector.ClearLightDraftFromPlugin();
                    else SceneInspector.SetLightDraftFromPlugin(afterPose);
                }
            };
        };
    }

    Action<bool> IWorkspaceHostBridge.ApplyMainLightDraft(LightSnapshot pose, bool clearDraft)
        => ((IWorkspaceHostBridge)this).PrepareMainLightDraft(pose, clearDraft)();

    Func<Action<bool>> IWorkspaceHostBridge.PrepareClearSelfShadowDrafts()
    {
        var keys = SceneInspector.CaptureSelfShadowDrafts();
        return () =>
        {
            Apply(undoing: false);
            return Apply;
        };

        void Apply(bool undoing)
        {
            foreach (var key in keys)
                SceneInspector.RestoreRegisteredShadowDraft(checked((int)key.Frame),
                    undoing ? new VmdSelfShadowPose(key.Mode, key.Distance) : null);
        }
    }

    Func<Action<bool>> IWorkspaceHostBridge.PrepareSelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft)
    {
        int draftFrame = CurrentFrame;
        var beforePose = SceneInspector.SelfShadowPose;
        bool beforeHasDraft = SceneInspector.HasSelfShadowDraft;
        var afterPose = new VmdSelfShadowPose(pose.Mode, pose.Distance);
        return () =>
        {
            if (clearDraft)
                SceneInspector.ClearSelfShadowDraftFromPlugin();
            else
                SceneInspector.SetSelfShadowDraft(afterPose);

            return undoing =>
            {
                if (CurrentFrame != draftFrame)
                {
                    if (clearDraft && beforeHasDraft)
                        SceneInspector.RestoreRegisteredShadowDraft(draftFrame, undoing ? beforePose : null);
                    return;
                }
                if (undoing)
                {
                    if (beforeHasDraft) SceneInspector.SetSelfShadowDraft(beforePose);
                    else SceneInspector.RestoreSelfShadowPoseWithoutDraft(beforePose);
                }
                else
                {
                    if (clearDraft) SceneInspector.ClearSelfShadowDraftFromPlugin();
                    else SceneInspector.SetSelfShadowDraft(afterPose);
                }
            };
        };
    }

    Action<bool> IWorkspaceHostBridge.ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft)
        => ((IWorkspaceHostBridge)this).PrepareSelfShadowDraft(pose, clearDraft)();

    Func<Action<bool>> IWorkspaceHostBridge.PrepareClearSceneDrafts(bool clearCamera, bool clearLight)
    {
        var beforeCamPose = SceneInspector.CameraPose;
        bool beforeHasCamDraft = SceneInspector.HasCameraDraft;
        var beforeLightPose = SceneInspector.LightPose;
        bool beforeHasLightDraft = SceneInspector.HasLightDraft;
        return () =>
        {
            if (clearCamera) SceneInspector.ClearCameraDraftFromPlugin();
            if (clearLight) SceneInspector.ClearLightDraftFromPlugin();

            return undoing =>
            {
                if (undoing)
                {
                    if (clearCamera)
                    {
                        if (beforeHasCamDraft) SceneInspector.SetCameraDraftFromPlugin(beforeCamPose);
                        else SceneInspector.RestoreCameraPoseWithoutDraftFromPlugin(beforeCamPose);
                    }
                    if (clearLight)
                    {
                        if (beforeHasLightDraft) SceneInspector.SetLightDraftFromPlugin(beforeLightPose);
                        else SceneInspector.RestoreLightPoseWithoutDraftFromPlugin(beforeLightPose);
                    }
                }
                else
                {
                    if (clearCamera) SceneInspector.ClearCameraDraftFromPlugin();
                    if (clearLight) SceneInspector.ClearLightDraftFromPlugin();
                }
            };
        };
    }

    private static PmmCameraPose ToPmmCameraPose(CameraSnapshot pose, ScenePmmControlState? controls, PmmCameraPose fallbackPose, int frame)
    {
        int parentModelIndex = -1;
        int parentBoneIndex = 0;
        if (pose.ParentObjectId is { } parentObjectId && controls is not null)
        {
            ScenePmmCameraParent? resolved = null;
            if (fallbackPose.ParentModelIndex >= 0)
            {
                try { resolved = controls.ResolveCameraParent(fallbackPose); }
                catch (InvalidDataException) { resolved = null; }
            }
            if (resolved is not null && resolved.ObjectId == parentObjectId)
            {
                parentModelIndex = resolved.PmmModelIndex;
                parentBoneIndex = pose.ParentBoneIndex ?? resolved.PmmBoneIndex;
            }
            else if (controls.CameraParentAt(frame) is { } frameParent && frameParent.ObjectId == parentObjectId)
            {
                parentModelIndex = frameParent.PmmModelIndex;
                parentBoneIndex = pose.ParentBoneIndex ?? frameParent.PmmBoneIndex;
            }
        }

        return new PmmCameraPose(
            pose.LookAt,
            pose.AngleRadians,
            pose.Distance,
            pose.FovDegrees,
            pose.Perspective,
            parentModelIndex,
            parentBoneIndex,
            pose.IgnoreParentRotation,
            pose.ViewOffset);
    }

    Task IWorkspaceHostBridge.SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int target = (int)Math.Clamp(Math.Floor(frame), 0, int.MaxValue);
        if (runPhysicsPreRoll)
        {
            if (target != CurrentFrame)
            {
                if (scrubSeek.IsScrubbing) scrubSeek.Cancel();
                CurrentFrame = target;
            }
            else if (scrubSeek.HasPendingSeek)
            {
                SynchronizePendingScrub();
            }
            else if (Workspace.Session is { } session && session.CurrentFrame != target)
            {
                PlayheadDiscontinuity?.Invoke(this, EventArgs.Empty);
                session.Seek(target, cancellationToken);
                if (IsPlaying) lastPlaybackTimestamp = PlaybackClock();
                SynchronizeAudioPlayback(explicitSeek: true);
                PublishPanelFrame();
                PublishPluginFrameChanged();
                ViewStateChanged?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                PublishPluginFrameChanged();
            }
        }
        else
        {
            scrubSeek.Cancel();
            if (Workspace.Session is { } session)
            {
                PlayheadDiscontinuity?.Invoke(this, EventArgs.Empty);
                if (session.RequiresPhysicsPreRoll)
                    session.SeekWithoutPhysicsPreRoll(target, cancellationToken);
                else
                    session.Seek(target, cancellationToken);
                if (IsPlaying) lastPlaybackTimestamp = PlaybackClock();
                SynchronizeAudioPlayback(explicitSeek: true);
            }
            if (target != CurrentFrame)
            {
                suppressSyncSeekInOnFrameChanged = true;
                try { CurrentFrame = target; }
                finally { suppressSyncSeekInOnFrameChanged = false; }
            }
            else
            {
                PublishPanelFrame();
                PublishPluginFrameChanged();
                ViewStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        return Task.CompletedTask;
    }
}

public sealed partial class EditorAnimationViewModel
{
    internal Func<Action<bool>> PreparePluginBoneDraft(
        Guid actorId,
        int boneIdx,
        int frame,
        Vector3 translation,
        Quaternion rotation,
        bool clear,
        Func<IReadOnlyList<SceneActorMotion>> actorsResolver)
    {
        var key = (actorId, frame);
        actorDrafts.TryGetValue(key, out var existingBucket);
        BoneDraft? beforeDraft = existingBucket is not null && existingBucket.Bones.TryGetValue(boneIdx, out var prev) ? prev : null;

        BoneDraft? afterDraft = clear
            ? null
            : new BoneDraft(
                (decimal)translation.X,
                (decimal)translation.Y,
                (decimal)translation.Z,
                null, null, null,
                Quaternion.Normalize(rotation),
                RotationEdited: false);

        void Apply(BoneDraft? target)
        {
            if (target is null)
            {
                if (actorDrafts.TryGetValue(key, out var bucket))
                {
                    bucket.Bones.Remove(boneIdx);
                    if (bucket.IsEmpty) actorDrafts.Remove(key);
                }
            }
            else
            {
                var actor = actorsResolver().FirstOrDefault(a => a.ObjectId == actorId)
                    ?? throw new ArgumentException($"Actor '{actorId:D}' not found.", nameof(actorId));
                if (!actorDrafts.TryGetValue(key, out var bucket))
                    actorDrafts.Add(key, bucket = new ActorDrafts(actor.Model, actor.Motion));
                else
                    bucket.Source = actor.Motion;
                bucket.Bones[boneIdx] = target;
            }
            NotifyDraftAddresses();
            LoadPose();
            Changed(nameof(HasInvalidDrafts));
            PoseDraftChanged?.Invoke(this, EventArgs.Empty);
        }

        return () =>
        {
            _ = actorsResolver().FirstOrDefault(a => a.ObjectId == actorId)
                ?? throw new ArgumentException($"Actor '{actorId:D}' not found.", nameof(actorId));
            Apply(afterDraft);
            return undoing => Apply(undoing ? beforeDraft : afterDraft);
        };
    }

    internal Func<Action<bool>> PreparePluginMorphDraft(
        Guid actorId,
        int morphIdx,
        int frame,
        float weight,
        bool clear,
        Func<IReadOnlyList<SceneActorMotion>> actorsResolver)
    {
        var key = (actorId, frame);
        actorDrafts.TryGetValue(key, out var existingBucket);
        decimal? prevWeight = null;
        bool hadBefore = existingBucket is not null && existingBucket.Morphs.TryGetValue(morphIdx, out prevWeight);
        decimal? beforeWeight = hadBefore ? prevWeight : null;
        decimal? afterWeight = clear ? null : (decimal)weight;

        void Apply(bool hasValue, decimal? val)
        {
            if (!hasValue)
            {
                if (actorDrafts.TryGetValue(key, out var bucket))
                {
                    bucket.Morphs.Remove(morphIdx);
                    if (bucket.IsEmpty) actorDrafts.Remove(key);
                }
            }
            else
            {
                var actor = actorsResolver().FirstOrDefault(a => a.ObjectId == actorId)
                    ?? throw new ArgumentException($"Actor '{actorId:D}' not found.", nameof(actorId));
                if (!actorDrafts.TryGetValue(key, out var bucket))
                    actorDrafts.Add(key, bucket = new ActorDrafts(actor.Model, actor.Motion));
                else
                    bucket.Source = actor.Motion;
                bucket.Morphs[morphIdx] = val;
            }
            NotifyDraftAddresses();
            LoadPose();
            Changed(nameof(HasInvalidDrafts));
            PoseDraftChanged?.Invoke(this, EventArgs.Empty);
        }

        return () =>
        {
            _ = actorsResolver().FirstOrDefault(a => a.ObjectId == actorId)
                ?? throw new ArgumentException($"Actor '{actorId:D}' not found.", nameof(actorId));
            Apply(!clear, afterWeight);
            return undoing => Apply(undoing ? hadBefore : !clear, undoing ? beforeWeight : afterWeight);
        };
    }
}
