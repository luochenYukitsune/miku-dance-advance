// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.Application;

/// <summary>Proof that an ordered set of immutable source frames and placements passed composition
/// validation. It deliberately says nothing about the externally owned, mutable PMX motion models.</summary>
internal sealed class ValidatedSceneLayout
{
    internal readonly record struct Entry(RuntimeSceneObject Runtime, EditableSceneObject? Editor);

    private readonly Entry[] items;
    internal ReadOnlySpan<Entry> Items => items;

    private ValidatedSceneLayout(Entry[] items) => this.items = items;

    internal static ValidatedSceneLayout CreateRuntime(IEnumerable<RuntimeSceneObject> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var candidate = objects.ToArray();
        if (candidate.Length == 0 || candidate.Any(item => item is null || item.Id == Guid.Empty)
            || candidate.Select(item => item.Id).Distinct().Count() != candidate.Length)
            throw new ArgumentException("A scene requires non-empty, unique object identities.");
        foreach (var item in candidate) RuntimeSceneObject.ValidateCommon(item);
        using (PoseEvaluationMetrics.Measure("session.constructor.layout-frame"))
            ValidateRuntimeComposition(candidate);
        return new(Array.ConvertAll(candidate, item => new Entry(item, null)));
    }

    private static void ValidateRuntimeComposition(RuntimeSceneObject[] objects)
    {
        if (objects.Length == 1 && objects[0].World == Matrix4x4.Identity)
        {
            _ = SceneModelShadingPolicy.Apply(objects[0].Source, objects[0].Role);
            return;
        }
        var placed = new OriginalFrameScene[objects.Length];
        for (int i = 0; i < objects.Length; i++)
        {
            var item = objects[i];
            var input = SceneModelShadingPolicy.Apply(item.Source, item.Role);
            var snapshot = input.Surface.Snapshot;
            var transformed = snapshot.WithWorld(snapshot.World * item.World);
            placed[i] = new OriginalFrameScene(new(transformed, input.Surface.Materials, input.Surface.Profile),
                input.Outline, input.OutlineOptions, materials: input.Materials);
        }
        var first = objects[0].Source.Surface;
        _ = ProjectSceneAssembler.Combine(placed, first.Profile.LightAmbient, first.Snapshot.LightDirection);
    }

    internal static ValidatedSceneLayout Create(IEnumerable<EditableSceneObject> objects)
        => Create(SceneCompositionEditor.FromObjects(objects, null));

    // Callers pass a detached editor. Capture the records only after the same full placement/geometry
    // validation used by the public animation entry point succeeds; the mutable editor never escapes.
    internal static ValidatedSceneLayout Create(SceneCompositionEditor layout)
    {
        if (layout.Objects.Any(item => item.Source.Surface.Snapshot.HasDynamicVertices))
            throw new ArgumentException("Animation requires static source assets, not a previously sampled pose.", "objects");
        using (PoseEvaluationMetrics.Measure("session.constructor.layout-frame"))
            _ = layout.Frame;
        return new(layout.Objects.Select(item => new Entry(item.ToRuntimeObject(), item)).ToArray());
    }
}
