// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class SharedReplaySession
{
    /// <summary>Editor-compatibility overload that maps <see cref="EditableSceneObject"/> inputs
    /// into runtime-neutral descriptors before starting replay.</summary>
    public SharedReplaySession(IEnumerable<EditableSceneObject> objects, IEnumerable<SceneActorMotion> motions,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame = 0,
        CancellationToken cancellationToken = default)
        : this(MapEditableInputs(objects, motions, sharedPhysicsFactory, cancellationToken),
            sharedPhysicsFactory, gravity, initialFrame, cancellationToken)
    { }

    private static (RuntimeSceneObject[] Objects, SceneActorMotion[] Motions) MapEditableInputs(
        IEnumerable<EditableSceneObject> objects, IEnumerable<SceneActorMotion> motions,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(motions);
        ArgumentNullException.ThrowIfNull(sharedPhysicsFactory);
        var mappedObjects = objects.Select(item =>
        {
            if (item is null) return null!;
            ArgumentException.ThrowIfNullOrWhiteSpace(item.SourcePath);
            return item.ToRuntimeObject();
        }).ToArray();
        var mappedMotions = motions.ToArray();
        return (mappedObjects, mappedMotions);
    }
}
