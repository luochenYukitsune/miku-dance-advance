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
    internal void JoinRosterActor(RuntimeSceneObject item, SceneActorMotion motion, CancellationToken token)
    {
        RequireMutableSceneStructure();
        RequireHealthy();
        var objects = new RuntimeSceneObject[entries.Length + 1];
        for (int i = 0; i < entries.Length; i++) objects[i] = entries[i].Object;
        objects[^1] = item;
        _ = ValidatedSceneLayout.CreateRuntime(objects);
        var actor = PrepareEntry(item, motion, CurrentFrame, token);
        try
        {
            var controller = actor.Controller!;
            // Return the borrowed sample before touching any live slots.
            Matrix4x4[] bones;
            using (var initial = controller.BeginSharedPhysicsSample(actor.MotionFrame(CurrentFrame),
                motion.IkEnabled, motion.MorphsEnabled))
            {
                bones = initial.BeforePhysicsBoneWorlds.ToArray();
                actor = actor with { LocalFrame = SharedLocalFrame(actor, initial.Complete(bones)) };
            }
            controller.CommitSharedSolve();
            controller.AttachSharedPhysics(sharedStatus!);
            var definition = PmxCharacterPhysicsAdapter.Convert(motion.Model).Definition;
            var next = new Entry[entries.Length + 1];
            Array.Copy(entries, next, entries.Length);
            next[^1] = actor;
            CommitRoster(next, token, world => world.AddActor(item.Id, definition, item.World, bones));
        }
        catch
        {
            Release(actor);
            throw;
        }
    }

    internal void LeaveRosterActor(Guid objectId, CancellationToken token)
    {
        RequireMutableSceneStructure();
        RequireHealthy();
        int index = Index(objectId);
        if (index == 0)
            throw new InvalidOperationException("The resident member cannot leave the roster.");
        var departing = entries[index];
        var next = new Entry[entries.Length - 1];
        Array.Copy(entries, 0, next, 0, index);
        if (index < entries.Length - 1)
            Array.Copy(entries, index + 1, next, index, entries.Length - index - 1);
        CommitRoster(next, token, world => world.RemoveActor(departing.Object.Id));
        Release(departing);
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
