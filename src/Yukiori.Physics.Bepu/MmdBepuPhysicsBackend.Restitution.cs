// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    internal sealed class RestitutionContacts
    {
        // BEPU sorts the pair consistently across frames. A contact feature can leave and strike again.
        private readonly record struct ContactKey(int A, int B, int Feature);
        private readonly record struct ContactState(bool Touching, Vector3 Incoming);
        private readonly record struct PairKey(int A, int B);
        internal readonly record struct ReboundSpeeds(float C0, float C1, float C2, float C3)
        {
            public float this[int index] => index switch
            {
                0 => C0,
                1 => C1,
                2 => C2,
                3 => C3,
                _ => 0f
            };
        }

        private Dictionary<ContactKey, ContactState> previous = [];
        private Dictionary<ContactKey, ContactState> current = [];
        private readonly Dictionary<PairKey, ReboundSpeeds> impacts = [];
        private float dt;
        private Vector3 gravityVelocity;

        internal bool HasImpacts => impacts.Count > 0;

        internal bool TryGetImpact(int handleA, int handleB, out ReboundSpeeds speeds)
            => impacts.TryGetValue(new PairKey(handleA, handleB), out speeds)
            || impacts.TryGetValue(new PairKey(handleB, handleA), out speeds);

        public void BeginStep(float seconds, Vector3 gravity)
        {
            dt = seconds;
            gravityVelocity = gravity * seconds;
            (previous, current) = (current, previous);
            current.Clear();
            impacts.Clear();
        }

        public void Forget(BodyHandle body)
        {
            // Only current can become the previous frame at the next BeginStep.
            foreach (var key in current.Keys)
                if (key.A == body.Value || key.B == body.Value) current.Remove(key);
            foreach (var key in impacts.Keys)
                if (key.A == body.Value || key.B == body.Value) impacts.Remove(key);
        }

        internal void Configure<TManifold>(Simulation simulation, IReadOnlyList<HandleSlot> handles, CollidablePair pair,
            ref TManifold manifold, float coefficient) where TManifold : unmanaged, IContactManifold<TManifold>
        {
            var a = simulation.Bodies.GetBodyReference(pair.A.BodyHandle);
            var b = simulation.Bodies.GetBodyReference(pair.B.BodyHandle);
            var offsetBetweenBodies = b.Pose.Position - a.Pose.Position;
            float decayA = pair.A.Mobility == CollidableMobility.Dynamic ? handles[pair.A.BodyHandle.Value].Body?.LinearDecay ?? 1f : 0f;
            float decayB = pair.B.Mobility == CollidableMobility.Dynamic ? handles[pair.B.BodyHandle.Value].Body?.LinearDecay ?? 1f : 0f;
            var relativeGravity = gravityVelocity * (decayA - decayB);
            Span<float> reboundSpeeds = stackalloc float[4];
            int count = Math.Min(manifold.Count, 4);
            bool hasImpact = false;
            for (int i = 0; i < count; i++)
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
                    // clear touching so an inward velocity change during the gap still rebounds next impact.
                    if (closing > 0 && closing * dt >= -depth)
                    {
                        var incoming = -Vector3.Dot(last.Incoming, normal) > closing ? last.Incoming : relativeVelocity;
                        current[key] = new ContactState(false, incoming);
                    }
                }
                else
                {
                    current[key] = new ContactState(true, default);
                    if (!last.Touching && closing >= 0)
                    {
                        float incoming = Math.Max(closing, -Vector3.Dot(last.Incoming, normal));
                        // Gravity was integrated before narrow phase. Its damped one-step change alone must
                        // not launch a resting pair each time it leaves BEPU's speculative margin.
                        if (incoming > -Vector3.Dot(relativeGravity, normal)) speed = coefficient * incoming;
                        if (!float.IsFinite(speed)) speed = 0;
                    }
                }
                reboundSpeeds[i] = speed;
                hasImpact |= speed > 0;
            }
            if (!hasImpact) return;

            // Keep manifold depths untouched so twist friction uses geometric penetration rather than rebound bias.
            // CachedConvexContact applies the stored per-contact rebound speeds directly to Point.Bias with zero CFM.
            impacts[new PairKey(a.Handle.Value, b.Handle.Value)] =
                new ReboundSpeeds(reboundSpeeds[0], reboundSpeeds[1], reboundSpeeds[2], reboundSpeeds[3]);
        }
    }
}
