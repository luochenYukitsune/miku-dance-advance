// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    internal void RequireReplayActors(int expectedCount)
    {
        RequireActorClockSupport(0, paired: false);
        if (entries.Length != expectedCount)
            throw new InvalidOperationException(expectedCount == 2
                ? "Shared replay requires exactly two active rigid characters."
                : "The active rigid character count does not match the replay group.");
    }

    internal void ApplyReplayImpulse(Guid actorId, int localBodyIndex, Vector3 linear, Vector3 angular)
    {
        RequireHealthy();
        var world = sharedWorld ?? throw new InvalidOperationException("Replay requires a shared world.");
        try { world.ApplyWorldImpulse(actorId, localBodyIndex, linear, angular); }
        catch (Exception error) when (world.IsFaulted)
        {
            MarkFault(error);
            sharedStatus!.IsFaulted = true;
            throw;
        }
    }
}
