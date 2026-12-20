// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>
/// Single-owner validator for PMM parented camera provenance during recovery.
/// Shared by workspace recovery and inspector camera-parent validation without
/// introducing a workspace-to-ViewModel dependency.
/// </summary>
internal static class EditorSceneRecoveryValidator
{
    internal static void ValidateCameraParent(
        EditorRecoverySceneState saved,
        ScenePmmControlState? pmmControls,
        IReadOnlyList<SceneActorMotion> actors,
        Func<Guid, PmxModel?> tryGetCameraTargetModel)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(actors);
        ArgumentNullException.ThrowIfNull(tryGetCameraTargetModel);

        if (saved.CameraPose.ParentModelIndex < 0)
            return;

        var parent = pmmControls?.ResolveCameraParent(saved.CameraPose)
            ?? throw EditorRecoverySessionState.Invalid("A recovered parented camera requires its PMM actor and bone provenance.");
        var actor = actors.SingleOrDefault(item => item.ObjectId == parent.ObjectId);
        if (actor is null
            || (uint)parent.BoneIndex >= (uint)actor.Model.Bones.Count
            || tryGetCameraTargetModel(parent.ObjectId) is not { } targetModel
            || (uint)parent.BoneIndex >= (uint)targetModel.Bones.Count)
        {
            throw EditorRecoverySessionState.Invalid("The recovered camera parent is absent from the project.");
        }
    }

    internal static void ValidateRecoveryCameraParent(
        EditorRecoverySceneState saved,
        SceneProjectSession candidate,
        IReadOnlyList<SceneActorMotion> actors)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(actors);

        // Preserve SetPmmCameraContext's unconditional Objects.Single integrity check
        // for every authored motion before inspecting CameraPose.ParentModelIndex.
        var targets = candidate.CaptureAuthoredContent().Motions.ToDictionary(
            actor => actor.ObjectId,
            actor =>
            {
                _ = candidate.Objects.Single(item => item.Id == actor.ObjectId);
                return actor.Model;
            });

        ValidateCameraParent(
            saved,
            candidate.PmmControls,
            actors,
            objectId => targets.TryGetValue(objectId, out var model) ? model : null);
    }
}
