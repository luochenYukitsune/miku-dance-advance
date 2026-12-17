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
    /// <summary>Resolves a light parent transform from the latest solved pose without advancing time or stepping
    /// physics. Throws if <see cref="IsFaulted"/> is true. If <see cref="HasPendingPreviewLeaves"/> is true,
    /// completes pending preview leaves and publishes the updated snapshot, which may throw deferred sampling
    /// exceptions and set <see cref="IsFaulted"/>. Call <see cref="FlushPendingPreviewLeaves"/> first for explicit
    /// completion timing or cancellation.</summary>
    public Matrix4x4 ResolveLightParentTransform(SceneLightParent parent)
    {
        RequireHealthy();
        return ResolveLightParentTransform(entries, parent);
    }

    private static void ValidateLightParents(Entry[] input, SceneLightingSnapshot lights)
    {
        var ids = input.Select(entry => entry.Object.Id).ToHashSet();
        if (lights.Lights.Any(light => light.Receivers?.ObjectIds.Any(id => !ids.Contains(id)) == true))
            throw new ArgumentException("Light receivers must reference models in the same scene.", nameof(lights));
        foreach (var parent in lights.Lights.Select(light => light.Parent).OfType<SceneLightParent>().Distinct())
        {
            var entry = input.SingleOrDefault(entry => entry.Object.Id == parent.ObjectId)
                ?? throw new ArgumentException("A light parent must reference a model in the same scene.", nameof(lights));
            if (parent.BoneIndex is { } bone && (uint)bone >= (uint)(entry.Motion?.Model.Bones.Count ?? 0))
                throw new ArgumentException("A light's parent bone must exist in a model with an owned pose.", nameof(lights));
        }
    }

    private static Matrix4x4 ResolveLightParentTransform(Entry[] input, SceneLightParent parent)
    {
        var entry = input.SingleOrDefault(entry => entry.Object.Id == parent.ObjectId)
            ?? throw new ArgumentException("A light parent must reference a model in the same scene.", nameof(parent));
        if (parent.BoneIndex is not { } bone) return entry.Object.World;
        var worlds = entry.Controller?.BoneWorldMatrices;
        if (worlds is null || (uint)bone >= (uint)worlds.Count)
            throw new ArgumentException("A light's parent bone has no solved pose.", nameof(parent));
        return AffineProduct(worlds[bone] * entry.Object.World);
    }

    private static SceneLightingSnapshot ResolveLighting(Entry[] input, SceneLightingSnapshot lights)
    {
        ValidateLightParents(input, lights);
        return lights.ResolveParents(parent => ResolveLightParentTransform(input, parent));
    }
}
