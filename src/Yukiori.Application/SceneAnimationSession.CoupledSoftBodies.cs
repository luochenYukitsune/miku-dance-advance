// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    // A coupled seek replaces rigid bodies and their borrowed soft bindings together. Build a
    // complete target-pose graph while the old world, its clock and its display remain usable.
    private OriginalFrameScene SeekCoupledGraph(double frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ICharacterPhysicsBackend Independent(EditableSceneObject item)
        {
            var backend = physicsFactory(item) ?? throw new InvalidOperationException("Physics factory returned no backend.");
            if (UsesPhysicsBackend(backend))
                throw new InvalidOperationException("A coupled seek requires a newly owned backend; the active world cannot be reused.");
            return backend;
        }
        ICharacterPhysicsMutableBackend Shared()
        {
            var backend = sharedPhysicsFactory!() ?? throw new InvalidOperationException("Shared physics factory returned no backend.");
            if (UsesPhysicsBackend(backend))
                throw new InvalidOperationException("A coupled seek requires a newly owned backend; the active world cannot be reused.");
            return backend;
        }
        using var candidate = new SceneAnimationSession(entries.Select(entry => RequireEditorObject(entry.EditorObject)), null,
            entries.Where(entry => entry.Motion is not null).Select(entry => entry.Motion!), Independent, lighting,
            token, frame, outsideBindings, sceneMotion, sharedPhysicsFactory is null ? null : Shared,
            null, sharedWorldGravity, pmmControls, coupledSoftBodies: true, modelRoles: modelRoles,
            deferInitialComposition: false, initialTextureSource: null, deferVertexSkinning: deferVertexSkinning);
        token.ThrowIfCancellationRequested();

        var oldEntries = entries;
        var oldWorlds = controlledWorlds.Count == 0
            ? sharedWorld is null ? [] : new[] { sharedWorld }
            : controlledWorlds.Values.ToArray();
        entries = candidate.entries; published = candidate.published; states = candidate.states;
        sharedWorld = candidate.sharedWorld; sharedStatus = candidate.sharedStatus;
        sharedAccumulator = candidate.sharedAccumulator; sharedSampleFrame = candidate.sharedSampleFrame;
        controlledWorlds.Clear();
        foreach (var pair in candidate.controlledWorlds) controlledWorlds.Add(pair.Key, pair.Value);
        controlledStatuses.Clear(); controlledStatuses.AddRange(candidate.controlledStatuses);
        controlNoise = candidate.controlNoise;
        Volatile.Write(ref controlSampleCache, Volatile.Read(ref candidate.controlSampleCache));
        currentControlGravity = candidate.currentControlGravity;
        previewLeaves.Clear();
        PublishClock(candidate.CurrentFrame, default); DurationFrames = candidate.DurationFrames; ClearFault();
        // Ownership has moved to this session; the temporary wrapper must not dispose transferred content.
        candidate.disposed = true;
        foreach (var entry in oldEntries) Release(entry);
        foreach (var world in oldWorlds)
        {
            try { world.Dispose(); }
            catch (Exception error) { cleanupDiagnostics.Add("Retired coupled seek world cleanup failed: " + error.Message); }
        }
        return published;
    }
}
