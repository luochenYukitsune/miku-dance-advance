// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Numerics;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;

// Only used during correctness checks. Forward both rigid interfaces to the real backend.
internal sealed class Observed(MmdBepuPhysicsBackend real)
    : ICharacterPhysicsMutableBackend, ICharacterPhysicsJointPullBackend
{
    private int slot, firstSlot, joint;
    private PhysicsBodyDefinition? firstBody, lastBody;
    private int joints, targets, dynamicSteps, removedBodies, removedJoints;
    private int initializations, adds, resets, steps, releases;
    public readonly record struct Counts(int Initialize, int AddBody, int ResetBody, int Step, int Dispose);
    public Counts Calls => new(initializations, adds, resets, steps, releases);
    public Action? AtRelease { get; set; }
    public Matrix4x4 Anchor => real.GetBodyWorldTransform(firstSlot);
    public Matrix4x4 Body => real.GetBodyWorldTransform(slot);
    public string Name => real.Name;
    public bool SupportsConcurrentIndependentWorlds => real.SupportsConcurrentIndependentWorlds;
    public IReadOnlyList<string> Diagnostics => real.Diagnostics;

    public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> transforms)
    {
        real.Initialize(definition, transforms);
        initializations++;
    }

    public int AddBody(PhysicsBodyDefinition body, Matrix4x4 transform)
    {
        slot = real.AddBody(body, transform);
        if (adds == 0) (firstSlot, firstBody) = (slot, body);
        lastBody = body;
        adds++;
        return slot;
    }

    public void ResetBody(int i, Matrix4x4 transform)
    {
        real.ResetBody(i, transform);
        resets++;
    }

    public void Step(float h)
    {
        if (h != 1f / 120) throw new InvalidOperationException("Unexpected timestep.");
        real.Step(h);
        steps++;
    }

    public void Dispose()
    {
        releases++;
        try { AtRelease?.Invoke(); }
        finally { real.Dispose(); }
    }

    public void CheckReleased()
    {
        if (releases != 1) throw new InvalidOperationException($"Dispose count: {releases}");
        try { _ = Body; }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("Retired backend is still usable.");
    }

    public int AddJoint(PhysicsJointDefinition j, Matrix4x4 a, Matrix4x4 b)
    {
        if (firstBody is not { Name: "root", BoneIndex: 0, Mode: PhysicsBodyMode.Kinematic } ||
            lastBody is not { Name: "tip", BoneIndex: 1, Mode: PhysicsBodyMode.Dynamic } ||
            firstSlot == slot || j.BodyA != firstSlot || j.BodyB != slot || j.Type != (byte)PmxJointType.SpringDof6)
            throw new InvalidOperationException("Unexpected joint binding.");
        joint = real.AddJoint(j, a, b);
        joints++;
        return joint;
    }

    public void RemoveJoint(int i)
    {
        if (i != joint) throw new InvalidOperationException("Unexpected joint removal.");
        real.RemoveJoint(i);
        removedJoints++;
    }

    public void RemoveBody(int i)
    {
        real.RemoveBody(i);
        removedBodies++;
    }

    public void SetBodyKinematic(int i, bool active)
    {
        if (joints != 0 && i != (active ? firstSlot : slot))
            throw new InvalidOperationException("Unexpected body mode.");
        real.SetBodyKinematic(i, active);
        if (!active) dynamicSteps++;
    }

    public void SetKinematicTarget(int i, Matrix4x4 m, float h)
    {
        if (joints != 0 && (i != firstSlot || h != 1f / 120))
            throw new InvalidOperationException("Unexpected anchor target.");
        real.SetKinematicTarget(i, m, h);
        targets++;
    }

    public void CheckJoint(int expectedSteps, bool closed)
    {
        int retired = closed ? 1 : 0;
        if (Calls != new Counts(1, 2, 0, expectedSteps, retired) || joints != 1 ||
            targets != expectedSteps || dynamicSteps != expectedSteps ||
            removedJoints != retired || removedBodies != 2 * retired)
            throw new InvalidOperationException($"Unexpected joint calls at step {expectedSteps}.");
    }

    public Matrix4x4 GetBodyWorldTransform(int i) => real.GetBodyWorldTransform(i);
    public void SetGravity(Vector3 gravity) => real.SetGravity(gravity);
    public void ApplyImpulse(int i, Vector3 v, Vector3 w) => real.ApplyImpulse(i, v, w);
    public void ValidateJointPullSupport() => real.ValidateJointPullSupport();
    public void CorrectJointOverextension(int a, int b, float d) => real.CorrectJointOverextension(a, b, d);
}
