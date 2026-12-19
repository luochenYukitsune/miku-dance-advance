// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    /// <summary>Captures only material metadata for this owner's accepted <see cref="CurrentFrame"/>. Does not advance
    /// time, explicitly skips pending preview leaf completion (validating pending leaf clock consistency instead), and
    /// does not publish a geometry snapshot; recipe-only preparation reuses the normal morph path. Throws
    /// <see cref="InvalidOperationException"/> if <see cref="IsFaulted"/> is true.</summary>
    internal SceneObjectMaterialInputs CaptureMaterialInputs(Guid objectId, CancellationToken cancellationToken = default)
    {
        RequireHealthyWithoutPreviewCompletion(); cancellationToken.ThrowIfCancellationRequested();
        var entry = entries[Index(objectId)];
        SceneObjectMaterialInputs result;
        if (entry.Controller is not { } controller)
            result = new(objectId, CurrentFrame, 0, true, entry.Object.Source.Surface,
                entry.Object.Source.Outline, entry.Object.Source.Materials);
        else
        {
            var motion = entry.Motion ?? throw new InvalidOperationException("A material controller requires its owned motion.");
            double local = entry.MotionFrame(CurrentFrame);
            bool pending = previewLeaves.TryGetPending(objectId, out double pendingFrame);
            if (pending && pendingFrame != local)
                throw new InvalidOperationException("Material inputs do not match the accepted preview leaf clock.");
            var captured = controller.CaptureMaterialPreparation(local, motion.MorphsEnabled, pending);
            var prepared = captured.Prepared;
            result = new(objectId, CurrentFrame, local, captured.Visible, prepared.Surface, prepared.Outline,
                PmxOriginalFrameAdapter.FromEvaluatedMaterials(motion.Model, prepared.Surface, prepared.Outline),
                independentClock: entry.Clock is not null);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>Reads the current immutable local pose, retaining its World before scene assembly normalizes/bakes
    /// normals. Does not advance time; throws if <see cref="IsFaulted"/> is true. If
    /// <see cref="HasPendingPreviewLeaves"/> is true, completes pending preview leaves and publishes the updated
    /// snapshot, which may throw deferred sampling exceptions and set <see cref="IsFaulted"/>. Call
    /// <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or cancellation.</summary>
    internal (SceneSnapshot Geometry, OriginalOutlineData? Outline, OriginalOutlineOptions? OutlineOptions) CaptureSourceFrame(Guid objectId)
    {
        RequireHealthyWithoutPreviewCompletion(); int index = Index(objectId);
        CompletePreviewLeaves(); var entry = entries[index];
        var source = entry.LocalFrame.Surface.Snapshot;
        return (entry.Object.World == Matrix4x4.Identity ? source : source.WithWorld(source.World * entry.Object.World),
            entry.LocalFrame.Outline, entry.LocalFrame.OutlineOptions);
    }

    /// <summary>Reads only the requested already solved bone matrices without enumerating unrequested bones or
    /// allocating a controller. Does not advance time; throws if <see cref="IsFaulted"/> is true. After validating
    /// indices, completes any pending preview leaves and publishes the updated snapshot (even when
    /// <paramref name="boneIndices"/> is empty), which may throw deferred sampling exceptions and set
    /// <see cref="IsFaulted"/>. Call <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or
    /// cancellation.</summary>
    internal Dictionary<int, Matrix4x4> CaptureSelectedBoneWorldMatrices(Guid objectId, IReadOnlyList<int> boneIndices)
    {
        RequireHealthyWithoutPreviewCompletion(); int entryIndex = Index(objectId); var entry = entries[entryIndex];
        var result = new Dictionary<int, Matrix4x4>(boneIndices.Count);
        var controller = entry.Controller;
        if (boneIndices.Count != 0 && controller is null)
            throw new InvalidOperationException("Selected bone render inputs require an existing motion-backed controller; use explicit fixed world axes for static content.");
        var count = controller?.BoneWorldMatrices.Count ?? 0;
        foreach (int index in boneIndices)
        {
            if ((uint)index >= (uint)count)
                throw new ArgumentOutOfRangeException(nameof(boneIndices), "A selected bone index is outside the bound model.");
        }
        CompletePreviewLeaves(); entry = entries[entryIndex];
        if (boneIndices.Count == 0) return result;
        var worlds = entry.Controller!.BoneWorldMatrices;
        foreach (int index in boneIndices)
        {
            result.Add(index, AffineProduct(worlds[index] * entry.Object.World));
        }
        return result;
    }

    /// <summary>Captures evaluated bone world matrices and morph weights across all scene actors for offline export
    /// frame processors. Does not advance time; throws if <see cref="IsFaulted"/> is true. If
    /// <see cref="HasPendingPreviewLeaves"/> is true, completes pending preview leaves and publishes the updated
    /// snapshot, which may throw deferred sampling exceptions and set <see cref="IsFaulted"/>. Call
    /// <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or cancellation.</summary>
    internal IReadOnlyList<OfflineExportModelPose> CaptureExportModelPoses(IReadOnlyDictionary<string, ModelPurpose>? explicitModelRoles = null)
    {
        RequireHealthy();
        var roles = explicitModelRoles ?? modelRoles;
        var poses = new OfflineExportModelPose[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var role = SceneModelShadingPolicy.ResolveRole(entry.Object, roles);
            var boneDict = new Dictionary<string, Matrix4x4>(StringComparer.Ordinal);
            var morphDict = new Dictionary<string, float>(StringComparer.Ordinal);
            if (entry.Controller is { } controller)
            {
                var model = entry.Motion?.Model;
                var worlds = controller.BoneWorldMatrices;
                for (int b = 0; b < worlds.Count; b++)
                {
                    string boneName = model is not null && b < model.Bones.Count
                        ? model.Bones[b].Name
                        : $"Bone_{b}";
                    boneDict[boneName] = AffineProduct(worlds[b] * entry.Object.World);
                }
                if (model is not null)
                {
                    foreach (var (morphIndex, weight) in controller.EvaluatedMorphWeights)
                    {
                        if ((uint)morphIndex < (uint)model.Morphs.Count)
                            morphDict[model.Morphs[morphIndex].Name] = weight;
                    }
                }
            }
            poses[i] = new OfflineExportModelPose(
                entry.Object.Id,
                entry.Object.Name,
                role,
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, Matrix4x4>(boneDict),
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, float>(morphDict));
        }
        return Array.AsReadOnly(poses);
    }

    /// <summary>Returns extra PMX morph channels from the actor's latest evaluated pose. Does not advance time;
    /// throws if <see cref="IsFaulted"/> is true. If <see cref="HasPendingPreviewLeaves"/> is true, completes pending
    /// preview leaves and publishes the updated snapshot, which may throw deferred sampling exceptions and set
    /// <see cref="IsFaulted"/>. Call <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or
    /// cancellation.</summary>
    public CharacterMorphChannels GetMorphChannels(Guid objectId)
    {
        RequireHealthy();
        return (entries[Index(objectId)].Controller ?? throw new InvalidOperationException("Bind a motion before querying morph channels.")).MorphChannels;
    }

    public readonly record struct ActorPluginEvaluation(
        IReadOnlyList<Matrix4x4> BoneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? OutsideParents,
        IReadOnlyDictionary<int, float> MorphWeights,
        IReadOnlyDictionary<int, bool> IkOverrides);

    /// <summary>Captures evaluated bone, outside-parent, morph, and IK state for plugin snapshot builders. Does not
    /// advance time. Returns <c>false</c> without completing preview leaves when <see cref="IsFaulted"/> is true;
    /// when healthy and <see cref="HasPendingPreviewLeaves"/> is true, completes pending preview leaves and publishes
    /// the updated snapshot, which may throw deferred sampling exceptions and set <see cref="IsFaulted"/>. Call
    /// <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or cancellation.</summary>
    internal bool TryCaptureActorPluginEvaluation(Guid objectId, out ActorPluginEvaluation evaluation)
    {
        RequireAlive();
        if (IsFaulted)
        {
            evaluation = default;
            return false;
        }
        int entryIndex = Index(objectId);
        CompletePreviewLeaves();
        var entry = entries[entryIndex];
        if (entry.Controller is not { } controller)
        {
            evaluation = default;
            return false;
        }
        evaluation = new ActorPluginEvaluation(
            controller.BoneWorldMatrices,
            controller.OutsideParents,
            controller.EvaluatedMorphWeights,
            controller.EvaluateIkOverridesAt(entry.MotionFrame(CurrentFrame)));
        return true;
    }

    /// <summary>Resolves the active camera parent object and bone identity from <see cref="CameraPose"/> and PMM
    /// control metadata only. Does not advance time, explicitly skips pending preview leaf completion, and does not
    /// publish a snapshot. Throws <see cref="InvalidOperationException"/> if <see cref="IsFaulted"/> is true.</summary>
    internal (Guid? ObjectId, int? BoneIndex) ResolveCameraParentIdentity()
    {
        RequireHealthyWithoutPreviewCompletion();
        if (ResolveCurrentCameraPoseData() is { } pose && pose.ParentModelIndex >= 0 && controlTracks is not null)
        {
            var resolved = controlTracks.ResolveCameraParent(pose.ParentModelIndex, pose.ParentBoneIndex);
            if (resolved is not null)
                return (resolved.ObjectId, resolved.BoneIndex);
        }
        if (CameraParent is { } current)
            return (current.ObjectId, current.BoneIndex);
        return (null, null);
    }
}
