// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Animation;
using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    /// <summary>Updates a fixed editing pose while preserving the active solver's body history.</summary>
    internal (OriginalStyleScene Surface, OriginalOutlineData Outline) PreviewInteractiveBones(double frame, double elapsed,
        IReadOnlyDictionary<int, BoneLocalTransform> overrides, bool ikEnabled, bool morphsEnabled)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(overrides);
        ValidateFrame(frame);
        if (!double.IsFinite(elapsed) || elapsed < 0 || elapsed > (softBodies is null ? 86400 : 10))
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (frozenReprojector.HasFrozenAnchor)
            throw new InvalidOperationException("Seek or reset the actor before editing after a frozen attachment refresh.");
        double local = Math.Min(frame, DurationFrames);
        var prepared = PrepareMorphs(local, morphsEnabled);
        var evaluation = Evaluation(local, ikEnabled, morphsEnabled) with { LocalBoneOverrides = overrides };
        var pose = physics is null ? animator.Sample(local, evaluation) : physics.Advance(frame, local, elapsed, evaluation, []);
        var scene = Store(pose, local, ikEnabled, morphsEnabled, prepared, elapsed);
        markerTracker.SetCursor(frame);
        return scene;
    }
}
