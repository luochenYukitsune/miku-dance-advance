// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    // Only the realtime roster owner calls these operations. It never exposes the mutable
    // scene, binds project tracks, starts preview work or installs outside parents.
    internal void JoinGuest(RuntimeSceneObject item, SceneActorMotion motion, CancellationToken token)
    {
        RequireMutableSceneStructure();
        RequireHealthy();
        _ = ValidatedSceneLayout.CreateRuntime([entries[0].Object, item]);
        var guest = PrepareEntry(item, motion, CurrentFrame, token);
        try
        {
            var controller = guest.Controller!;
            // Return the borrowed sample before touching any live slots.
            Matrix4x4[] bones;
            using (var initial = controller.BeginSharedPhysicsSample(guest.MotionFrame(CurrentFrame),
                motion.IkEnabled, motion.MorphsEnabled))
            {
                bones = initial.BeforePhysicsBoneWorlds.ToArray();
                guest = guest with { LocalFrame = SharedLocalFrame(guest, initial.Complete(bones)) };
            }
            controller.CommitSharedSolve();
            controller.AttachSharedPhysics(sharedStatus!);
            var definition = PmxCharacterPhysicsAdapter.Convert(motion.Model).Definition;
            CommitRoster([entries[0], guest], token, world => world.AddActor(item.Id, definition, item.World, bones));
        }
        catch
        {
            Release(guest);
            throw;
        }
    }

    internal void LeaveGuest(CancellationToken token)
    {
        RequireMutableSceneStructure();
        RequireHealthy();
        var guest = entries[1];
        CommitRoster([entries[0]], token, world => world.RemoveActor(guest.Object.Id));
        Release(guest);
    }

    private void CommitRoster(Entry[] next, CancellationToken token, Action<SharedCharacterPhysicsSession> change)
    {
        var world = sharedWorld!;
        try
        {
            var frame = Compose(next, null);
            var nextStates = CaptureStates(next, CurrentFrame);
            uint duration = Duration(next);
            // No cancellation or fallible sampling between the live slot edit and publication.
            token.ThrowIfCancellationRequested();
            change(world);
            entries = next;
            published = frame;
            states = nextStates;
            DurationFrames = duration;
            previewLeaves.Clear();
            cachedBoundaryTopology = null;
            placedFrames.Clear();
        }
        catch (Exception error)
        {
            compositionCache.Clear();
            placedFrames.Clear();
            if (world.IsFaulted)
            {
                MarkFault(error);
                sharedStatus!.IsFaulted = true;
            }
            throw;
        }
    }
}
