// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class SceneCompositionEditor
{
    /// <summary>Replace immutable surface bindings while preserving object, skeleton and geometry identities.</summary>
    public void ReplaceMaterialSource(Guid objectId, OriginalFrameScene source)
    {
        ArgumentNullException.ThrowIfNull(source);
        int index = Index(objectId);
        var previous = objects[index];
        if (!ReferenceEquals(previous.Source.Outline, source.Outline)
            || !previous.Source.Materials.SequenceEqual(source.Materials))
            throw new ArgumentException("A material source edit must preserve geometry, outline and view state.", nameof(source));
        ValidateGeometryAndViewPreserved(previous.Source, source);
        Save(); objects[index] = previous with { Source = source }; cached = null;
    }

    /// <summary>Reload material, texture, outline material and flag state while preserving object, skeleton and geometry identities.</summary>
    public void ReloadMaterialSource(Guid objectId, OriginalFrameScene source)
    {
        ArgumentNullException.ThrowIfNull(source);
        int index = Index(objectId);
        var previous = objects[index];
        ValidateGeometryAndViewPreserved(previous.Source, source);
        if (source.Materials.Count != previous.Source.Materials.Count)
            throw new ArgumentException("A material reload must preserve material count.", nameof(source));
        if ((previous.Source.Outline is null) != (source.Outline is null))
            throw new ArgumentException("A material reload must preserve outline presence.", nameof(source));
        if (previous.Source.Outline is { } beforeOutline && source.Outline is { } afterOutline
            && !ReferenceEquals(beforeOutline, afterOutline))
        {
            if (beforeOutline.Vertices.Count != afterOutline.Vertices.Count
                || beforeOutline.Materials.Count != afterOutline.Materials.Count)
                throw new ArgumentException("A material reload must preserve outline geometry counts.", nameof(source));
            for (int v = 0; v < beforeOutline.Vertices.Count; v++)
            {
                var bv = beforeOutline.Vertices[v];
                var av = afterOutline.Vertices[v];
                if (bv.Position != av.Position || bv.Normal != av.Normal
                    || bv.Mode != av.Mode || bv.VertexScale != av.VertexScale)
                    throw new ArgumentException("A material reload must preserve outline vertex geometry.", nameof(source));
            }
        }
        Save(); objects[index] = previous with { Source = source }; cached = null;
    }

    private static void ValidateGeometryAndViewPreserved(OriginalFrameScene previous, OriginalFrameScene source)
    {
        var before = previous.Surface.Snapshot;
        var after = source.Surface.Snapshot;
        if (!before.Vertices.SequenceEqual(after.Vertices) || !before.Indices.SequenceEqual(after.Indices)
            || before.Materials.Count != after.Materials.Count || before.HasDynamicVertices != after.HasDynamicVertices
            || !ReferenceEquals(before.AdditionalUvs, after.AdditionalUvs) || !ReferenceEquals(before.RawRadialSeeds, after.RawRadialSeeds)
            || previous.OutlineOptions != source.OutlineOptions || previous.Options != source.Options
            || !ReferenceEquals(previous.Lighting, source.Lighting) || !ReferenceEquals(previous.EditorOverlay, source.EditorOverlay)
            || previous.Surface.Profile != source.Surface.Profile
            || before.World != after.World || before.Camera != after.Camera || before.LightDirection != after.LightDirection)
            throw new ArgumentException("A material source edit must preserve geometry, outline and view state.", nameof(source));
        for (int material = 0; material < before.Materials.Count; material++)
            if (before.Materials[material].IndexCount != after.Materials[material].IndexCount
                || before.Materials[material].StartIndex != after.Materials[material].StartIndex)
                throw new ArgumentException("A material source edit must preserve material geometry ranges.", nameof(source));
    }
}
