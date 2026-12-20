// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>Lightweight read-only status indicator flags for a model browser bone or morph node.</summary>
[Flags]
public enum EditorElementStatusFlags : byte
{
    None = 0,
    HasDraft = 1 << 0,
    HasKeyframeAtCurrentFrame = 1 << 1,
    IsIkBone = 1 << 2,
    IkDisabledAtCurrentFrame = 1 << 3
}

/// <summary>Read-only status projection for one bone/morph leaf or rolled-up group node.</summary>
public readonly record struct EditorElementStatus(
    bool HasDraft,
    bool HasKeyframeAtCurrentFrame,
    bool IsIkBone,
    bool? IsIkEnabledAtCurrentFrame)
{
    public static EditorElementStatus Empty => default;
    public bool HasAnyIndicator => HasDraft || HasKeyframeAtCurrentFrame || IsIkBone;

    public EditorElementStatusFlags Flags
    {
        get
        {
            var flags = EditorElementStatusFlags.None;
            if (HasDraft) flags |= EditorElementStatusFlags.HasDraft;
            if (HasKeyframeAtCurrentFrame) flags |= EditorElementStatusFlags.HasKeyframeAtCurrentFrame;
            if (IsIkBone)
            {
                flags |= EditorElementStatusFlags.IsIkBone;
                if (IsIkEnabledAtCurrentFrame == false) flags |= EditorElementStatusFlags.IkDisabledAtCurrentFrame;
            }
            return flags;
        }
    }
}

/// <summary>Immutable read-only snapshot of bone and morph indicators for one model at one frame.</summary>
public sealed record EditorModelBrowserStatusSnapshot(
    Guid? ObjectId,
    int Frame,
    IReadOnlyDictionary<int, EditorElementStatus> BoneStatuses,
    IReadOnlyDictionary<int, EditorElementStatus> MorphStatuses)
{
    private static readonly IReadOnlyDictionary<int, EditorElementStatus> EmptyMap =
        new ReadOnlyDictionary<int, EditorElementStatus>(new Dictionary<int, EditorElementStatus>());

    public static EditorModelBrowserStatusSnapshot Empty { get; } = new(null, 0, EmptyMap, EmptyMap);

    public EditorElementStatus GetBoneStatus(int index)
        => BoneStatuses.TryGetValue(index, out var status) ? status : EditorElementStatus.Empty;

    public EditorElementStatus GetMorphStatus(int index)
        => MorphStatuses.TryGetValue(index, out var status) ? status : EditorElementStatus.Empty;
}

/// <summary>Result of locating and expanding a target node inside <see cref="EditorModelBrowserViewModel"/>.</summary>
public sealed record EditorBrowserLocateResult(
    bool Found,
    int HierarchyTab,
    EditorElementNode? Group,
    EditorElementNode? Target,
    bool ClearedSearch);

/// <summary>
/// Pure read-only projector computing draft, current-frame keyframe, and IK status indicators
/// without mutating authored motion, drafts, or workspace state.
/// </summary>
public static class EditorModelBrowserStatusProjector
{
    public static EditorModelBrowserStatusSnapshot Project(
        PmxModel? model,
        VmdMotion? effectiveMotion,
        int currentFrame,
        IReadOnlySet<int>? boneDraftIndices = null,
        IReadOnlySet<int>? morphDraftIndices = null,
        Guid? objectId = null)
    {
        if (model is null) return EditorModelBrowserStatusSnapshot.Empty;

        int safeFrame = Math.Max(0, currentFrame);
        uint frame = (uint)safeFrame;

        var keyedBoneNames = new HashSet<string>(StringComparer.Ordinal);
        var keyedMorphNames = new HashSet<string>(StringComparer.Ordinal);
        if (effectiveMotion is not null)
        {
            foreach (var key in effectiveMotion.BoneKeyframes)
            {
                if (key.Frame == frame) keyedBoneNames.Add(key.BoneName);
            }
            foreach (var key in effectiveMotion.MorphKeyframes)
            {
                if (key.Frame == frame) keyedMorphNames.Add(key.MorphName);
            }
        }

        var ikNameToFirstIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < model.Bones.Count; index++)
        {
            var bone = model.Bones[index];
            if (bone.Flags.HasFlag(PmxBoneFlags.Ik))
                ikNameToFirstIndex.TryAdd(bone.Name, index);
        }

        IReadOnlyDictionary<int, bool>? evaluatedIk = effectiveMotion is not null && ikNameToFirstIndex.Count > 0
            ? new MmdIkMotionAdapter(ikNameToFirstIndex, effectiveMotion).Evaluate(frame)
            : null;

        var boneStatuses = new Dictionary<int, EditorElementStatus>();
        for (int index = 0; index < model.Bones.Count; index++)
        {
            var bone = model.Bones[index];
            bool hasDraft = boneDraftIndices?.Contains(index) == true;
            bool hasKeyframe = keyedBoneNames.Contains(bone.Name);
            bool isIk = bone.Flags.HasFlag(PmxBoneFlags.Ik);
            bool? ikEnabled = isIk
                ? evaluatedIk is not null && ikNameToFirstIndex.TryGetValue(bone.Name, out int firstIndex)
                    ? evaluatedIk.GetValueOrDefault(firstIndex, true)
                    : true
                : null;

            var status = new EditorElementStatus(hasDraft, hasKeyframe, isIk, ikEnabled);
            if (status.HasAnyIndicator) boneStatuses.Add(index, status);
        }

        var morphStatuses = new Dictionary<int, EditorElementStatus>();
        for (int index = 0; index < model.Morphs.Count; index++)
        {
            var morph = model.Morphs[index];
            bool hasDraft = morphDraftIndices?.Contains(index) == true;
            bool hasKeyframe = keyedMorphNames.Contains(morph.Name);
            if (hasDraft || hasKeyframe)
                morphStatuses.Add(index, new EditorElementStatus(hasDraft, hasKeyframe, false, null));
        }

        return new EditorModelBrowserStatusSnapshot(
            objectId,
            safeFrame,
            new ReadOnlyDictionary<int, EditorElementStatus>(boneStatuses),
            new ReadOnlyDictionary<int, EditorElementStatus>(morphStatuses));
    }

    public static EditorModelBrowserStatusSnapshot Project(
        EditorAnimationViewModel animation,
        PmxModel? model = null,
        Guid? objectId = null)
    {
        ArgumentNullException.ThrowIfNull(animation);
        var targetModel = model ?? animation.CurrentModel;
        if (targetModel is null) return EditorModelBrowserStatusSnapshot.Empty;

        bool sameActor = ReferenceEquals(targetModel, animation.CurrentModel)
            && (!objectId.HasValue || objectId == animation.ObjectId);
        // If the browser's inspected model or actor identity differs from the animation actor,
        // project only static PMX flags so drafts or keyframes from another actor never bleed across characters.
        if (!sameActor)
            return Project(targetModel, effectiveMotion: null, animation.CurrentFrame, objectId: objectId);

        return Project(
            targetModel,
            animation.CurrentEffectiveMotion,
            animation.CurrentFrame,
            animation.SnapshotCurrentFrameBoneDraftIndices(),
            animation.SnapshotCurrentFrameMorphDraftIndices(),
            objectId ?? animation.ObjectId);
    }
}
