// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    /// <summary>Resolves an explicit saved/draft camera parent against the latest solved actor poses. Does not
    /// advance time or step physics; throws if <see cref="IsFaulted"/> is true. If
    /// <see cref="HasPendingPreviewLeaves"/> is true, completes pending preview leaves and publishes the updated
    /// snapshot, which may throw deferred sampling exceptions and set <see cref="IsFaulted"/>. Call
    /// <see cref="FlushPendingPreviewLeaves"/> first for explicit completion timing or cancellation.</summary>
    public Matrix4x4? ResolveCameraParentTransform(PmmCameraPose pose)
        => ResolveCameraParentByIndex(pose.ParentModelIndex, pose.ParentBoneIndex);

    /// <summary>Captured scene VMD bytes. Retained character records do not extend the scene clock.</summary>
    public SceneMotionAsset? SceneMotion { get { RequireAlive(); return sceneMotion; } }
    /// <summary>Authored parent-local pose at the shared clock. Resolved world camera is exposed separately.</summary>
    public PmmCameraPose? CameraPose
    {
        get
        {
            RequireAlive();
            return ResolveCurrentCameraPoseData() is { } pose
                ? new PmmCameraPose(pose.LookAt, pose.Angle, pose.Distance, pose.Fov, pose.Perspective,
                    pose.ParentModelIndex, pose.ParentBoneIndex, pose.IgnoreParentRotation, pose.ViewOffset)
                : null;
        }
    }
    public PmmLightPose? LightPose
    {
        get
        {
            RequireAlive();
            return sceneTrackSampler?.LightAt(CurrentFrame) is { } light
                ? new PmmLightPose(light.Color, light.Direction)
                : null;
        }
    }
    public VmdSelfShadowPose? SelfShadowPose
    {
        get
        {
            RequireAlive();
            return sceneTrackSampler?.SelfShadowAt(CurrentFrame) is { } shadow
                ? new VmdSelfShadowPose(shadow.Mode, shadow.Distance)
                : null;
        }
    }

    /// <summary>Validates a candidate scene VMD track before publishing it. Does not advance time, modify actor solvers,
    /// or change render settings; if <see cref="HasPendingPreviewLeaves"/> is true, completes pending preview leaves
    /// (with cancellation support) before committing the new scene tracks and <see cref="DurationFrames"/>.</summary>
    public void BindSceneMotion(SceneMotionAsset? asset, CancellationToken cancellationToken = default)
    {
        RequireHealthyWithoutPreviewCompletion(); cancellationToken.ThrowIfCancellationRequested();
        var candidate = RuntimeSceneTrackSampler.Prepare(asset, CurrentFrame);
        cancellationToken.ThrowIfCancellationRequested();
        CompletePreviewLeaves(cancellationToken);
        sceneMotion = asset; sceneTrackSampler = candidate; DurationFrames = Duration(entries);
    }

    internal static VmdSceneTracks? PrepareSceneMotion(SceneMotionAsset? asset, double frame)
    {
        if (asset is null) return null;
        _ = RuntimeSceneTrackSampler.Prepare(asset, frame);
        return new VmdSceneTracks(asset.Motion);
    }
}
