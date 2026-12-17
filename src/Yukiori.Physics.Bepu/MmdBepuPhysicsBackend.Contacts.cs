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
using BepuUtilities;

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    internal readonly record struct ContactMaterial(ushort GroupBit, ushort Mask, float Friction, float Restitution)
    {
        // Bullet's stage uses static group 1, a mask excluding that group, friction 0.5 and no bounce.
        internal static readonly ContactMaterial Ground = new(1 << 1, ushort.MaxValue ^ (1 << 1), .5f, 0);

        internal bool CollidesWith(ContactMaterial other) => (Mask & other.GroupBit) != 0 && (other.Mask & GroupBit) != 0;

        internal ContactMaterial(PhysicsBodyDefinition body) : this((ushort)(1 << body.CollisionGroup),
            body.CollisionMask, Math.Max(0, body.Friction), body.Restitution) { }
    }

    private struct Contacts(List<HandleSlot> handles, RestitutionContacts restitution) : INarrowPhaseCallbacks
    {
        private Simulation owner = null!;
        public void Initialize(Simulation simulation) => owner = simulation;
        public void Dispose() { }

        public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
        {
            if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic) return false;
            var materialA = Material(a);
            var materialB = Material(b);
            return materialA.CollidesWith(materialB);
        }

        public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold,
            out PairMaterialProperties pairMaterial) where TManifold : unmanaged, IContactManifold<TManifold>
        {
            var a = Material(pair.A);
            var b = Material(pair.B);
            pairMaterial = new PairMaterialProperties
            {
                FrictionCoefficient = Math.Min(10, a.Friction * b.Friction),
                MaximumRecoveryVelocity = 10,
                SpringSettings = new SpringSettings(60, 1)
            };
            // Bullet's stage uses the default static material with restitution zero.
            float coefficient = a.Restitution * b.Restitution;
            if (coefficient > 0) restitution.Configure(owner, handles, pair, ref manifold, coefficient);
            return true;
        }

        private ContactMaterial Material(CollidableReference collidable) => collidable.Mobility == CollidableMobility.Static
            ? ContactMaterial.Ground : handles[collidable.BodyHandle.Value].Material;

        public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB) => true;
        public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB,
            ref ConvexContactManifold manifold) => true;
    }

    // Gravity and authored per-body damping were applied once before broadphase prediction in World.Step.
    private struct PoseIntegration : IPoseIntegratorCallbacks
    {
        public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
        public bool AllowSubstepsForUnconstrainedBodies => false;
        public bool IntegrateVelocityForKinematics => false;
        public void Initialize(Simulation simulation) { }
        public void PrepareForIntegration(float dt) { }
        public void IntegrateVelocity(Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation,
            BodyInertiaWide localInertia, Vector<int> integrationMask, int workerIndex, Vector<float> dt, ref BodyVelocityWide velocity) { }
    }
}
