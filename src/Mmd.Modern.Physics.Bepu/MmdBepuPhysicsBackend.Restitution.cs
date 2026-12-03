using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;

namespace Mmd.Modern.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed class RestitutionContacts
    {
        // BEPU sorts the pair consistently across frames. A contact feature can leave and strike again.
        private readonly record struct ContactKey(int A, int B, int Feature);
        private readonly record struct ContactState(bool Touching, Vector3 Incoming);
        private Dictionary<ContactKey, ContactState> previous = [];
        private Dictionary<ContactKey, ContactState> current = [];
        private float dt;
        private Vector3 gravityVelocity;

        public void BeginStep(float seconds, Vector3 gravity)
        {
            dt = seconds;
            gravityVelocity = gravity * seconds;
            (previous, current) = (current, previous);
            current.Clear();
        }

        public void Forget(BodyHandle body)
        {
            // Only current can become the previous frame at the next BeginStep.
            foreach (var key in current.Keys)
                if (key.A == body.Value || key.B == body.Value) current.Remove(key);
        }

        public void Configure<TManifold>(Simulation simulation, CollidablePair pair, ref TManifold manifold,
            float coefficient, ref PairMaterialProperties material) where TManifold : unmanaged, IContactManifold<TManifold>
        {
            var a = simulation.Bodies.GetBodyReference(pair.A.BodyHandle);
            var b = simulation.Bodies.GetBodyReference(pair.B.BodyHandle);
            var offsetBetweenBodies = b.Pose.Position - a.Pose.Position;
            var relativeGravity = (pair.A.Mobility == CollidableMobility.Dynamic ? gravityVelocity : Vector3.Zero)
                - (pair.B.Mobility == CollidableMobility.Dynamic ? gravityVelocity : Vector3.Zero);
            Span<float> reboundSpeeds = stackalloc float[manifold.Count];
            bool hasImpact = false;
            for (int i = 0; i < manifold.Count; i++)
            {
                manifold.GetContact(i, out var offsetA, out var normal, out float depth, out int feature);
                var offsetB = offsetA - offsetBetweenBodies;
                var relativeVelocity = a.Velocity.Linear - b.Velocity.Linear
                    + Vector3.Cross(a.Velocity.Angular, offsetA) - Vector3.Cross(b.Velocity.Angular, offsetB);
                float closing = -Vector3.Dot(relativeVelocity, normal);
                var key = new ContactKey(a.Handle.Value, b.Handle.Value, feature);
                previous.TryGetValue(key, out var last);
                float speed = 0;
                if (depth < 0)
                {
                    // The speculative row can slow the pair this frame. Save what it would hit with;
                    // leave its real gap and native constraint intact until the shapes actually touch.
                    if (closing > 0 && closing * dt >= -depth)
                    {
                        var incoming = -Vector3.Dot(last.Incoming, normal) > closing ? last.Incoming : relativeVelocity;
                        current[key] = new ContactState(last.Touching, incoming);
                    }
                }
                else
                {
                    current[key] = new ContactState(true, default);
                    if (!last.Touching && closing >= 0)
                    {
                        float incoming = Math.Max(closing, -Vector3.Dot(last.Incoming, normal));
                        // Gravity was integrated before narrow phase. Its one-step change alone must
                        // not launch a resting pair each time it leaves BEPU's speculative margin.
                        if (incoming > -Vector3.Dot(relativeGravity, normal)) speed = coefficient * incoming;
                        if (!float.IsFinite(speed)) speed = 0;
                    }
                }
                reboundSpeeds[i] = speed;
                hasImpact |= speed > 0;
            }
            if (!hasImpact) return;

            // BEPU 2.4's unilateral penetration row takes a depth bias instead of a velocity bias.
            // With zero damping and angularFrequency * dt = 8192, ERP is 1 and inverse(1 + CFM)
            // rounds to 1 in float. Encode the measured impact velocity as bias * dt. BEPU then
            // solves the normal impulse with both inverse inertias alongside friction and the joints.
            float w = material.SpringSettings.AngularFrequency;
            float recoveryPerDepth = w / (w * dt + material.SpringSettings.TwiceDampingRatio);
            for (int i = 0; i < manifold.Count; i++)
            {
                ref float depth = ref manifold.GetDepth(ref manifold, i);
                if (depth < 0) continue;
                float recovery = Math.Min(depth * recoveryPerDepth, material.MaximumRecoveryVelocity);
                depth = Math.Max(recovery, reboundSpeeds[i]) * dt;
            }
            material.SpringSettings = new SpringSettings { AngularFrequency = Math.Min(8192f / dt, float.MaxValue) };
            material.MaximumRecoveryVelocity = float.MaxValue;
        }
    }
}
