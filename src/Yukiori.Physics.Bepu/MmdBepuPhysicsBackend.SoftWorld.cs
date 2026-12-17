// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> rigidBodySlots)
    {
        var current = RequireWorld();
        ArgumentNullException.ThrowIfNull(rigidBodySlots);
        if (!SupportsCoupledSoftBodies)
            throw new NotSupportedException("Enable coupled soft bodies when creating the managed owner.");
        var slots = rigidBodySlots.ToArray();
        var unique = new HashSet<int>();
        foreach (int slot in slots)
        {
            if (!unique.Add(slot)) throw new ArgumentException("Soft binding slots must be distinct.", nameof(rigidBodySlots));
            _ = current.BodyAt(slot);
        }
        var binding = new SoftBinding(this, current, slots);
        softBindings.Add(binding);
        return binding;
    }

    private void InvalidateBindings()
    {
        while (softBindings.Count != 0) softBindings[^1].Dispose();
    }

    private void StepCoupled(World current, float seconds)
    {
        int count = (int)MathF.Ceiling(seconds / (float)CharacterPhysicsSession.FixedStepSeconds);
        float dt = seconds / count;
        try
        {
            for (int substep = 0; substep < count; substep++)
            {
                current.CaptureSoftPoses();
                foreach (var binding in softBindings)
                    if (binding.Initialized && !binding.Frozen) binding.MarkDynamicNearBodies();
                current.Step(dt, gravity);
                foreach (var binding in softBindings)
                    if (binding.Initialized) binding.Advance(dt, gravity);
                CollideSoftComponents(dt);
                foreach (var binding in softBindings)
                {
                    if (!binding.Initialized) continue;
                    binding.ApplyNear();
                    foreach (var mesh in binding.Meshes) mesh.ValidateCurrentState();
                }
            }
        }
        catch
        {
            // A BEPU solve can have advanced its contact caches before an invalid soft result.
            // A fresh Initialize atomically installs a consistent replacement world.
            coupledStepFailed = true;
            throw;
        }
    }

    private void CollideSoftComponents(float dt)
    {
        for (int i = 0; i < softBindings.Count; i++)
        {
            var first = softBindings[i];
            if (!first.Initialized) continue;
            for (int j = 0; j <= i; j++)
            {
                var second = softBindings[j];
                if (!second.Initialized || (first.Frozen && second.Frozen)) continue;
                for (int a = 0; a < first.Meshes.Length; a++)
                {
                    int previous = i == j ? a : second.Meshes.Length;
                    for (int b = 0; b < previous; b++)
                        SoftBodySurface.Collide(first.Meshes[a], second.Meshes[b], dt);
                }
            }
        }
    }
}
