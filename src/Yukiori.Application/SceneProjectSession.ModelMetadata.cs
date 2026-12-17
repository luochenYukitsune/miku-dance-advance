// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

public sealed partial class SceneCompositionEditor
{
    public void SetObjectMetadata(Guid id, string name, ModelRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
        int index = Index(id);
        var previous = objects[index];
        var updated = previous with { Name = name, Role = role,
            NameFollowsSource = name == previous.Name ? previous.NameFollowsSource : false };
        if (updated == objects[index]) return;
        Save(); objects[index] = updated; cached = null;
    }
}

public sealed partial class SceneProjectEdit
{
    public bool HasSupportedRenderingStyles => RenderingStyleState.IsSupported;
    public SceneRenderingStyles RenderingStyles => RenderingStyleState.Known;

    public void SetRenderingStyles(SceneRenderingStyles styles)
    {
        ArgumentNullException.ThrowIfNull(styles);
        var edit = new SceneRenderingStylesEdit(styles);
        RenderingStyleState = new(edit.Freeze(Composition.Objects.Select(item => item.Id).ToHashSet()));
    }

    /// <summary>Combines a default style selection with an ordinary project edit in one Undo transaction.</summary>
    public void SetDefaultRenderingStyle(RenderingPresetReference style)
    {
        style.Validate();
        var edit = new SceneRenderingStylesEdit(RenderingStyleState.Known)
        {
            DefaultStyle = style
        };
        RenderingStyleState = new(edit.Freeze(Composition.Objects.Select(item => item.Id).ToHashSet()));
    }

    /// <summary>Combines a style selection with an ordinary project edit in one Undo transaction.</summary>
    public void SetModelRenderingStyle(Guid objectId, RenderingPresetReference? style)
    {
        if (!Composition.Objects.Any(item => item.Id == objectId)) throw new ArgumentException("Unknown scene object.", nameof(objectId));
        var edit = new SceneRenderingStylesEdit(RenderingStyleState.Known);
        if (style.HasValue) edit.ModelOverrides[objectId] = style.Value;
        else edit.ModelOverrides.Remove(objectId);
        RenderingStyleState = new(edit.Freeze(Composition.Objects.Select(item => item.Id).ToHashSet()));
    }
}
