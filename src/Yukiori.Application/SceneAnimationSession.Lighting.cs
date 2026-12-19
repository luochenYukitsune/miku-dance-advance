// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    /// <summary>Replaces only the published <see cref="OriginalFrameScene.Lighting"/> envelope without advancing
    /// time, sampling animation, resetting a solver, or consuming its fractional fixed-step accumulator. Explicitly
    /// skips pending preview leaf completion and remains callable when <see cref="IsFaulted"/> is true without
    /// clearing <see cref="IsFaulted"/>.</summary>
    internal void UpdateLighting(SceneLightingSnapshot next, CancellationToken cancellationToken)
    {
        // History restoration may also change metadata on a faulted owner. Retain that fault,
        // matching style-only Undo/Redo; this update never repairs or samples the broken graph.
        RequireAlive(); ArgumentNullException.ThrowIfNull(next);
        cancellationToken.ThrowIfCancellationRequested();
        if (ReferenceEquals(lighting, next)) return;
        // Compose may retain its baseline when geometry has not changed. Update the published
        // envelope now so Frame, render capture and later unchanged-geometry samples agree.
        var frame = new OriginalFrameScene(published.Surface, published.Outline, published.OutlineOptions,
            published.Options, published.Materials, ResolveLighting(entries, next), published.EditorOverlay);
        cancellationToken.ThrowIfCancellationRequested();
        lighting = next; published = frame;
    }
}
