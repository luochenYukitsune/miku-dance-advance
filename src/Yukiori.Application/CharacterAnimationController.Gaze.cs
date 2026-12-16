// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    private LocalRotationLayer? gazeLayer;

    /// <summary>Experimental. Sets absolute parent-space local rotations for one eye control
    /// or two independent eye bones, returning diagnostics for missing names.</summary>
    /// <remarks>
    /// Names are exact. An unmatched bone receives no override. Use null, an empty map or zero
    /// weight to clear. The finite weight in [0, 1] blends from the current raw bone animation,
    /// including the bone layer. Translation is preserved. Two targets must not inherit rotation
    /// from one another through the rig's parents or rotation grants.
    /// Interactive overrides take precedence. Bone morphs, grants, IK and physics can change
    /// the resulting directions. This does not solve for a world-space target.
    /// Setting a layer neither advances physics nor replaces the last published display.
    /// </remarks>
    public IReadOnlyList<string> SetGazeLayer(IReadOnlyDictionary<string, Quaternion>? rotations, float weight = 1)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateLayerWeight(weight);
        if (rotations is { Count: > 2 })
            throw new ArgumentException("Choose one eye control or a pair of independent eye bones.", nameof(rotations));

        List<string>? diagnostics = null;
        LocalRotationLayer? next = null;
        if (rotations is { Count: > 0 })
        {
            var targets = new Dictionary<int, Quaternion>(rotations.Count);
            foreach (var (name, rotation) in rotations)
            {
                var normalized = CharacterAnimator.NormalizeLocalRotation(rotation, nameof(rotations));
                if (!animator.TryGetBoneIndex(name, out int index))
                {
                    (diagnostics ??= []).Add($"Gaze bone '{name}' has no matching rig bone.");
                    continue;
                }
                targets.Add(index, normalized);
            }
            if (targets.Count == 2)
            {
                int first = targets.Keys.First(), second = targets.Keys.Last();
                if (animator.InheritsRotation(first, second) || animator.InheritsRotation(second, first))
                    throw new ArgumentException("Gaze bones must not inherit rotation from each other.", nameof(rotations));
            }
            if (targets.Count != 0 && weight > 0) next = new(targets, weight);
        }
        if (next is not null || gazeLayer is not null)
        {
            gazeLayer = next;
            InvalidateBoneInputs();
        }
        return diagnostics is null ? Array.Empty<string>() : diagnostics.AsReadOnly();
    }
}
