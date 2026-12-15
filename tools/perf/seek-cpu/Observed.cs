using System;
using System.Collections.Generic;
using System.Numerics;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;

// Only used during correctness checks. Forward both rigid interfaces to the real backend.
internal sealed class Observed(MmdBepuPhysicsBackend real)
    : ICharacterPhysicsMutableBackend, ICharacterPhysicsJointPullBackend
{
    private int slot;
    private int initializations, adds, resets, steps, releases;
    public readonly record struct Counts(int Initialize, int AddBody, int ResetBody, int Step, int Dispose);
    public Counts Calls => new(initializations, adds, resets, steps, releases);
    public Action? AtRelease { get; set; }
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

    public int AddJoint(PhysicsJointDefinition j, Matrix4x4 a, Matrix4x4 b) => real.AddJoint(j, a, b);
    public void RemoveJoint(int i) => real.RemoveJoint(i);
    public void RemoveBody(int i) => real.RemoveBody(i);
    public void SetBodyKinematic(int i, bool active) => real.SetBodyKinematic(i, active);
    public void SetKinematicTarget(int i, Matrix4x4 m, float h) => real.SetKinematicTarget(i, m, h);
    public Matrix4x4 GetBodyWorldTransform(int i) => real.GetBodyWorldTransform(i);
    public void SetGravity(Vector3 gravity) => real.SetGravity(gravity);
    public void ApplyImpulse(int i, Vector3 v, Vector3 w) => real.ApplyImpulse(i, v, w);
    public void ValidateJointPullSupport() => real.ValidateJointPullSupport();
    public void CorrectJointOverextension(int a, int b, float d) => real.CorrectJointOverextension(a, b, d);
}
