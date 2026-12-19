// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    /// <summary>Current discrete target, mapped by native bone name rather than source skeleton position.</summary>
    public ScenePmmCameraParent? CameraParent
    {
        get { RequireAlive(); return controlTracks?.CameraParentAt(CurrentFrame); }
    }

    /// <summary>Latest solved camera-parent bone transform including object placement. Does not advance time or
    /// step physics; throws if <see cref="IsFaulted"/> is true. If <see cref="HasPendingPreviewLeaves"/> is true,
    /// completes pending preview leaves and publishes the updated snapshot, which may throw deferred sampling
    /// exceptions and set <see cref="IsFaulted"/>. Call <see cref="FlushPendingPreviewLeaves"/> first for explicit
    /// completion timing or cancellation.</summary>
    public Matrix4x4? CameraParentTransform
    {
        get
        {
            RequireHealthy();
            return ResolveCurrentCameraPoseData() is { } pose
                ? ResolveCameraParentTransform(pose.ParentModelIndex, pose.ParentBoneIndex)
                : null;
        }
    }

    /// <summary>Resolves an explicit saved/draft camera parent against the latest solved actor poses. Does not
    /// advance time or step physics; throws if <see cref="IsFaulted"/> is true. If
    /// <see cref="HasPendingPreviewLeaves"/> is true, completes pending preview leaves and publishes the updated
    /// snapshot, which may throw deferred sampling exceptions and set <see cref="IsFaulted"/>. Call
    /// <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or cancellation.</summary>
    public Matrix4x4? ResolveCameraParentTransform(PmmCameraPose pose)
        => ResolveCameraParentTransform(pose.ParentModelIndex, pose.ParentBoneIndex);

    private Matrix4x4? ResolveCameraParentTransform(int parentModelIndex, int parentBoneIndex)
    {
        RequireHealthy();
        if (parentModelIndex < 0) return null;
        var parent = controlTracks?.ResolveCameraParent(parentModelIndex, parentBoneIndex)
            ?? throw new InvalidDataException("A parented camera requires explicit PMM actor and skeleton provenance.");
        var entry = entries.SingleOrDefault(e => e.Object.Id == parent.ObjectId)
            ?? throw new InvalidDataException($"PMM camera parent model #{parent.PmmModelIndex} is missing from the scene.");
        var worlds = entry.Controller?.BoneWorldMatrices;
        if (worlds is null || (uint)parent.BoneIndex >= (uint)worlds.Count)
            throw new InvalidDataException($"PMM camera parent model #{parent.PmmModelIndex} bone #{parent.PmmBoneIndex} has no solved pose.");
        return AffineProduct(worlds[parent.BoneIndex] * entry.Object.World);
    }

    /// <summary>Effective world camera; authored <see cref="CameraPose"/> remains parent-local for editing and
    /// persistence. Does not advance time. Short-circuits to <c>null</c> without completing preview leaves when
    /// <see cref="CameraPose"/> is <c>null</c>; otherwise queries <see cref="CameraParentTransform"/>, which throws
    /// if <see cref="IsFaulted"/> is true and completes pending preview leaves (publishing the updated snapshot and
    /// possibly throwing deferred sampling exceptions that set <see cref="IsFaulted"/>) when
    /// <see cref="HasPendingPreviewLeaves"/> is true. Call <see cref="FlushPendingPreviewLeaves"/> first for explicit
    /// completion timing or cancellation.</summary>
    public SceneCamera? Camera
    {
        get
        {
            RequireAlive();
            return ResolveCurrentCameraPoseData() is { } data
                ? new PmmCameraPose(data.LookAt, data.Angle, data.Distance, data.Fov, data.Perspective,
                    data.ParentModelIndex, data.ParentBoneIndex, data.IgnoreParentRotation, data.ViewOffset)
                    .CreateCamera(CameraParentTransform)
                : null;
        }
    }
}
