// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Physics;

namespace Yukiori.Application;

/// <summary>
/// Explicit MDA editor-to-runtime mapping helpers. Keeps editor types out of runtime/realtime core entries.
/// </summary>
public static class EditableSceneObjectRuntimeMapping
{
    internal static RuntimeSceneObject ToRuntimeObject(this EditableSceneObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new RuntimeSceneObject(item.Id, item.Name, item.Role, item.Source, item.Position, item.Rotation, item.Scale);
    }

    /// <summary>
    /// Maps an MDA <see cref="EditableSceneObject"/> and its bound <see cref="SceneActorMotion"/> into
    /// a runtime-neutral <see cref="RealtimeRosterActor"/>, reusing the original immutable source frame.
    /// </summary>
    public static RealtimeRosterActor ToRealtimeActor(this EditableSceneObject item, SceneActorMotion motion)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(motion);
        if (item.Role != ModelRole.Character || motion.ObjectId != item.Id || !motion.PhysicsEnabled
            || motion.Motion is null || motion.Model is null
            || motion.Model.RigidBodies.Count == 0 || motion.Model.SoftBodies.Count != 0)
            throw new ArgumentException("Expected a motion-bound rigid character with a matching object ID.");
        if (item.Source?.Outline is null)
            throw new ArgumentException("An editable character requires a source frame with outline geometry.", nameof(item));
        PhysicsMath.ValidateRigid(item.World, nameof(item));
        return new RealtimeRosterActor(
            id: item.Id,
            model: motion.Model,
            motion: motion.Motion,
            source: item.Source,
            position: item.Position,
            rotation: item.Rotation,
            scale: item.Scale,
            name: item.Name,
            ikEnabled: motion.IkEnabled,
            morphsEnabled: motion.MorphsEnabled,
            detachment: motion.Detachment);
    }
}
