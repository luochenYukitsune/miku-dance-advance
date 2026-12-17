// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

public static partial class OfflineFrameRunner
{
    /// <summary>Uses the project's existing animation/physics owner and its current rendering metadata.
    /// The fixed-step scheduling, pre-roll, cancellation and exclusive-clock contract are shared with RunAsync.</summary>
    public static async Task<OfflineFrameRunResult> RunProjectAsync(SceneProjectSession session, OfflineFramePlan plan,
        Func<OfflineFrame, CancellationToken, ValueTask> capture, IProgress<OfflineFrameProgress>? progress = null,
        CancellationToken cancellationToken = default, IEnumerable<SceneObjectRenderRequest>? sceneInputRequests = null,
        bool overlapCapture = false, bool includeExportMetadata = false)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(capture);
        cancellationToken.ThrowIfCancellationRequested();
        if (session.IsFaulted) throw new InvalidOperationException("Recover or reload a faulted project session before offline output.");
        _ = session.RenderingStyles; // Reject opaque future selection metadata before changing the project clock.
        var requests = SceneObjectRenderRequest.Freeze(sceneInputRequests);
        if (requests.Count != 0) _ = session.CaptureRenderSnapshotWithCancellation(requests, cancellationToken); // Invalid requests cannot seek the owner.
        return await RunCoreAsync(plan, session.DurationFrames, (frame, token) => session.Seek(frame, token),
            token => session.Advance(1.0 / OfflineFramePlan.SimulationTicksPerSecond, token),
            () => session.CurrentFrame, () => session.IsFaulted, (sample, width, height, token) =>
            {
                var snapshot = session.CaptureRenderSnapshotWithCancellation(requests, token, includeExportMetadata);
                return new(sample, width, height, snapshot.Scene, snapshot.Camera, snapshot.Light, snapshot.SelfShadow)
                {
                    ResolvedCamera = snapshot.ResolvedCamera, CameraParentTransform = snapshot.CameraParentTransform, MorphChannels = snapshot.MorphChannels,
                    RenderingStyles = snapshot.RenderingStyles, SceneInputs = snapshot.SceneInputs,
                    ObjectMaterialInputs = snapshot.ObjectMaterialInputs,
                    Accessories = snapshot.Accessories, MixedDrawOrder = snapshot.MixedDrawOrder,
                    AccessoryIndexAfterModels = snapshot.AccessoryIndexAfterModels,
                    UnpreparedAccessoryIndices = snapshot.UnpreparedAccessoryIndices,
                    AccessoryParentBoneWorldMatrices = snapshot.AccessoryParentBoneWorldMatrices,
                    ExportModelPoses = snapshot.ExportModelPoses,
                    CameraParentObjectId = snapshot.CameraParentObjectId,
                    CameraParentBoneIndex = snapshot.CameraParentBoneIndex
                };
            }, capture, progress, cancellationToken, overlapCapture).ConfigureAwait(false);
    }
}
