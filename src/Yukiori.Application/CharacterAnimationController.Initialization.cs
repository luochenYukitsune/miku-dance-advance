// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    /// <summary>Initializes a fixed independent rigid pose without rebuilding its skin at every solver boundary.</summary>
    internal (OriginalStyleScene Surface, OriginalOutlineData Outline) StabilizeRigidPhysicsAtCurrentFrame(
        int substeps, bool enableIk, bool enableMorphs, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (physics is null || SoftBodiesEnabled || sharedPhysicsStatus is not null)
            throw new InvalidOperationException("Fixed rigid initialization requires an independent solver without soft bodies.");
        if (outsideParents?.Count > 0 || frozenReprojector.HasFrozenAnchor)
            throw new InvalidOperationException("Fixed rigid initialization requires an unattached, unfrozen actor.");
        if (physics.CurrentFrame is not { } sourceFrame)
            throw new InvalidOperationException("Sample or reset the actor before pose initialization.");
        cancellationToken.ThrowIfCancellationRequested();
        double local = Math.Min(sourceFrame, DurationFrames);
        var prepared = PrepareMorphs(local, enableMorphs);
        var evaluation = Evaluation(local, enableIk, enableMorphs);
        var pose = physics.StabilizeAt(sourceFrame, local, substeps, evaluation, cancellationToken);
        var scene = Store(pose, local, enableIk, enableMorphs, prepared);
        markerTracker.SetCursor(sourceFrame);
        return scene;
    }
}
