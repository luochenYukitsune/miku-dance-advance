// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class RealtimeRosterSession
{
    public RealtimeRosterSession(EditableSceneObject resident, SceneActorMotion motion,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame = 0,
        CancellationToken cancellationToken = default)
        : this(MapEditableBeforeStart(resident, motion, sharedPhysicsFactory, cancellationToken),
            sharedPhysicsFactory, gravity, initialFrame, cancellationToken)
    { }

    private static RealtimeRosterActor MapEditableBeforeStart(EditableSceneObject resident, SceneActorMotion motion,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sharedPhysicsFactory);
        return resident.ToRealtimeActor(motion);
    }
}

/// <summary>Editor-compatibility extension methods for <see cref="RealtimeRosterSession"/>.</summary>
public static class RealtimeRosterSessionEditableCompatExtensions
{
    /// <summary>Editor-compatibility overload that maps an <see cref="EditableSceneObject"/> and its motion
    /// into a runtime-neutral <see cref="RealtimeRosterActor"/> before joining.</summary>
    public static RealtimeRosterSession.Member Join(
        this RealtimeRosterSession session,
        RealtimeRosterSession.Revision source,
        EditableSceneObject item,
        SceneActorMotion motion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.JoinCore(source, () => item.ToRealtimeActor(motion), cancellationToken);
    }
}
