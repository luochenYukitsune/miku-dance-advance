using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;

namespace Mmd.Modern.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private struct Contacts(Dictionary<int, PhysicsBodyDefinition> materials, RestitutionContacts restitution) : INarrowPhaseCallbacks
    {
        private Simulation owner = null!;
        public void Initialize(Simulation simulation) => owner = simulation;
        public void Dispose() { }

        public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
        {
            if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic) return false;
            // The native stage uses Bullet's default static filter: group bit 1, mask all except bit 1.
            if (a.Mobility == CollidableMobility.Static || b.Mobility == CollidableMobility.Static)
            {
                var actor = materials[(a.Mobility == CollidableMobility.Static ? b : a).BodyHandle.Value];
                const int staticGroup = 1;
                return actor.CollisionGroup != staticGroup && (actor.CollisionMask & (1 << staticGroup)) != 0;
            }
            return PhysicsMath.ShouldCollide(materials[a.BodyHandle.Value], materials[b.BodyHandle.Value]);
        }

        public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold,
            out PairMaterialProperties pairMaterial) where TManifold : unmanaged, IContactManifold<TManifold>
        {
            var a = Material(pair.A);
            var b = Material(pair.B);
            pairMaterial = new PairMaterialProperties
            {
                FrictionCoefficient = Math.Min(10, Math.Max(0, a?.Friction ?? .5f) * Math.Max(0, b?.Friction ?? .5f)),
                MaximumRecoveryVelocity = 10,
                SpringSettings = new SpringSettings(60, 1)
            };
            // Bullet's stage uses the default static material with restitution zero.
            float coefficient = (a?.Restitution ?? 0) * (b?.Restitution ?? 0);
            if (coefficient > 0) restitution.Configure(owner, pair, ref manifold, coefficient, ref pairMaterial);
            return true;
        }

        private PhysicsBodyDefinition? Material(CollidableReference collidable) => collidable.Mobility == CollidableMobility.Static
            ? null : materials[collidable.BodyHandle.Value];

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
