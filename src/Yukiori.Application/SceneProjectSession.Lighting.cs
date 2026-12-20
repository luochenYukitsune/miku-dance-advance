// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class SceneProjectSession
{
    public Matrix4x4 ResolveLightParentTransform(SceneLightParent parent)
    {
        RequireIdle();
        return animation.ResolveLightParentTransform(parent);
    }

    // Model deletion leaves its lights at the displayed world transform. Keeping a dangling
    // bone ID, or interpreting local coordinates as world coordinates, would silently move them.
    internal void DetachLightsFromRemovedParents(SceneProjectEdit edit)
    {
        var remaining = edit.Composition.Objects.Select(item => item.Id).ToHashSet();
        var removed = edit.Lighting.Lights.Select(light => light.Parent).OfType<Yukiori.Core.SceneLightParent>()
            .Where(parent => !remaining.Contains(parent.ObjectId)
                && content.Composition.Objects.Any(item => item.Id == parent.ObjectId)).Distinct().ToArray();
        var deleted = content.Composition.Objects.Select(item => item.Id).Where(id => !remaining.Contains(id)).ToHashSet();
        if (removed.Length == 0 && deleted.Count == 0) return;
        var transforms = removed.ToDictionary(parent => parent, parent => animation.ResolveLightParentTransform(parent));
        var snapshot = new Yukiori.Core.SceneLightingSnapshot(edit.Lighting.Lights.Select(light =>
        {
            var result = light.Parent is { } parent && transforms.TryGetValue(parent, out var matrix)
                ? Yukiori.Core.SceneLightTransform.ToWorld(light, matrix) : light;
            return result.Receivers is { } receivers && receivers.ObjectIds.Any(deleted.Contains)
                ? result with { Receivers = new(receivers.Mode, receivers.ObjectIds.Where(id => !deleted.Contains(id))) } : result;
        }), edit.Lighting.Groups, edit.Lighting.Settings);
        edit.Lighting.ReplaceSnapshot(snapshot);
    }

    // Match the entire detached non-light content, not the caller's intended edit type. A mixed
    // transaction must still validate/prepare a complete graph, as must a faulted owner or an edit
    // with solver-dependent postconditions. Only already validated immutable inputs are reused.
    private bool TryFreezeLightingOnly(SceneProjectEdit edit, out Content next)
    {
        next = content;
        if (animation.IsFaulted
            || edit.Composition.SelectedId != content.Composition.SelectedId
            || !edit.Composition.Objects.SequenceEqual(content.Composition.Objects)
            || !edit.Motions.SequenceEqual(content.Motions)
            || !edit.OutsideParents.SequenceEqual(content.Parents)
            || !ReferenceEquals(edit.SceneMotion, content.SceneMotion)
            || edit.Settings != content.Settings
            || !edit.Media.SequenceEqual(content.Media)
            || !ReferenceEquals(edit.PmmControls, content.PmmControls)
            || !ReferenceEquals(edit.RenderingStyleState, content.RenderingStyles)
            || !edit.Accessories.SequenceEqual(content.Accessories)) return false;

        // Model purpose changes affect composed material flags and require normal preparation.
        // Cloning also validates the sidecar, rejects unfinished gestures and detaches escaped editors.
        var lights = Clone(edit.Lighting);
        var roles = content.Lighting.ModelRoles;
        if ((lights.Snapshot.Lights.SequenceEqual(content.Lighting.Snapshot.Lights)
                && lights.Snapshot.Groups.SequenceEqual(content.Lighting.Snapshot.Groups)
                && lights.Settings == content.Lighting.Settings)
            || lights.ModelRoles.Count != roles.Count
            || lights.ModelRoles.Any(pair => !roles.TryGetValue(pair.Key, out var purpose) || purpose != pair.Value)) return false;
        next = content with { Lighting = lights };
        return true;
    }
}
