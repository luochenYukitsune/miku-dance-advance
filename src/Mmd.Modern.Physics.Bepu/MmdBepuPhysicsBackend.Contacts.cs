using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;

namespace Mmd.Modern.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private struct Contacts(Dictionary<int, PhysicsBodyDefinition> materials) : INarrowPhaseCallbacks
    {
        public void Initialize(Simulation simulation) { }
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
            pairMaterial = new PairMaterialProperties
            {
                FrictionCoefficient = Math.Min(10, Friction(pair.A) * Friction(pair.B)),
                MaximumRecoveryVelocity = 10,
                SpringSettings = new SpringSettings(60, 1)
            };
            return true;
        }

        private float Friction(CollidableReference collidable) => collidable.Mobility == CollidableMobility.Static
            ? .5f : Math.Max(0, materials[collidable.BodyHandle.Value].Friction);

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
