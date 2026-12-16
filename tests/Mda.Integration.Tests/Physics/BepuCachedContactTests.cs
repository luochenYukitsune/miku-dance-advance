// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuPhysics.Constraints.Contact;
using BepuUtilities;
using BepuUtilities.Memory;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuCachedContactTests
{
    [Theory]
    [InlineData(SolveDescription.DefaultFallbackBatchThreshold)]
    [InlineData(2)]
    public void ChangedContactBatchesMatchStockBepuBitForBit(int fallbackThreshold)
    {
        using var stock = new ContactScene(fallbackThreshold, cached: false);
        using var cached = new ContactScene(fallbackThreshold, cached: true);
        bool usedFallback = false;
        for (int step = 0; step < 120; step++)
        {
            stock.Edit(step);
            cached.Edit(step);
            float dt = step % 17 == 0 ? 1f / 90 : 1f / 120;
            stock.Simulation.Timestep(dt);
            cached.Simulation.Timestep(dt);
            usedFallback |= stock.Simulation.Solver.ActiveSet.Batches.Count > fallbackThreshold;
            Assert.Equal(stock.Handles.Count, cached.Handles.Count);
            for (int i = 0; i < stock.Handles.Count; i++)
            {
                var expected = stock.Simulation.Bodies.GetBodyReference(stock.Handles[i]);
                var actual = cached.Simulation.Bodies.GetBodyReference(cached.Handles[i]);
                Assert.True(SameBits(Matrix(expected.Pose), Matrix(actual.Pose)), $"Transform at step {step}, body {i}");
                Assert.True(SameBits(expected.Velocity, actual.Velocity), $"Velocity at step {step}, body {i}");
            }
        }
        Assert.All(stock.ContactCounts.Skip(1), count => Assert.True(count > 0));
        Assert.Equal(stock.ContactCounts, cached.ContactCounts);
        Assert.True(cached.Cache!.CachedSolveCalls > 0);
        if (fallbackThreshold == 2)
        {
            Assert.True(usedFallback);
            Assert.True(cached.Cache.FallbackSolveCalls > 0);
        }
    }

    [Theory]
    [InlineData(SolveDescription.DefaultFallbackBatchThreshold)]
    [InlineData(2)]
    public void BallSocketGeometryMatchesStockAcrossChangingBatches(int fallbackThreshold)
    {
        using var stock = new ContactScene(fallbackThreshold, cached: false);
        using var candidate = new ContactScene(fallbackThreshold, cached: false);
        var paths = new HashSet<CachedBallSocket.SolvePath>();
        using var cache = CachedBallSocket.Install(candidate.Simulation, path => paths.Add(path));
        Assert.NotNull(cache);
        for (int step = 0; step < 120; step++)
        {
            stock.Edit(step);
            candidate.Edit(step);
            if (step == 0 || step == 42)
            {
                foreach (var scene in new[] { stock, candidate })
                {
                    // Disjoint pairs share a SIMD bundle. The dynamic hub forces additional batches.
                    for (int i = 2; i + 1 < scene.Handles.Count; i += 2)
                    {
                        var joint = new BallSocket
                        {
                            LocalOffsetA = new Vector3(.15f, -.05f, -.02f),
                            LocalOffsetB = new Vector3(-.12f, .04f, .03f),
                            SpringSettings = new SpringSettings(45, .85f)
                        };
                        scene.Simulation.Solver.Add(scene.Handles[i], scene.Handles[i + 1], joint);
                        scene.Simulation.Solver.Add(scene.Handles[1], scene.Handles[i], joint);
                    }
                }
            }
            float dt = step % 17 == 0 ? 1f / 90 : 1f / 120;
            stock.Simulation.Timestep(dt);
            candidate.Simulation.Timestep(dt);
            for (int i = 0; i < stock.Handles.Count; i++)
            {
                var expected = stock.Simulation.Bodies.GetBodyReference(stock.Handles[i]);
                var actual = candidate.Simulation.Bodies.GetBodyReference(candidate.Handles[i]);
                Assert.True(SameBits(Matrix(expected.Pose), Matrix(actual.Pose)), $"Transform at step {step}, body {i}");
                Assert.True(SameBits(expected.Velocity, actual.Velocity), $"Velocity at step {step}, body {i}");
            }
        }
        Assert.Contains(CachedBallSocket.SolvePath.Prepare, paths);
        Assert.Contains(CachedBallSocket.SolvePath.Reuse, paths);
        if (fallbackThreshold == 2) Assert.Contains(CachedBallSocket.SolvePath.Fallback, paths);
        cache.Dispose();
        Assert.IsType<BallSocketTypeProcessor>(candidate.Simulation.Solver.TypeProcessors[BallSocketTypeProcessor.BatchTypeId]);
    }

    [Fact]
    public void FallbackBatchRestitutionSeparatesReboundBiasFromTwistFriction()
    {
        const float dt = 1f / 120f;
        var sphere = new PhysicsBodyDefinition("ball", -1, PhysicsShapeKind.Sphere, new(.5f),
            Vector3.Zero, Vector3.Zero, 1, 0, 0, 1, 1, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);
        var floor = new PhysicsBodyDefinition("slab", -1, PhysicsShapeKind.Box, new(8, 1, 1),
            new(0, -1f, 0), Vector3.Zero, 1_000_000f, 0, 0, 1, 1, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);
        var pool = new BufferPool();
        try
        {
            var handles = new List<MmdBepuPhysicsBackend.HandleSlot>();
            var restitution = new MmdBepuPhysicsBackend.RestitutionContacts();
            using var simulation = BepuPhysics.Simulation.Create(pool, new RestitutionProbeCallbacks(handles, restitution),
                new InertialPose(), new SolveDescription(10, 1, fallbackBatchThreshold: 1));
            using var cached = CachedContacts.Install(simulation, restitution);
            var ballShape = simulation.Shapes.Add(new Sphere(.5f));
            var floorShape = simulation.Shapes.Add(new Box(16, 2, 2));
            var ballInertia = new Sphere(.5f).ComputeInertia(1);
            var floorInertia = new Box(16, 2, 2).ComputeInertia(1_000_000f);
            var ballMaterial = new MmdBepuPhysicsBackend.ContactMaterial(sphere);
            var floorMaterial = new MmdBepuPhysicsBackend.ContactMaterial(floor);
            // Three symmetric spinning balls sharing one dynamic slab force two fallback contacts across separate SIMD bundles.
            var floorHandle = simulation.Bodies.Add(BodyDescription.CreateDynamic(new Vector3(0, -1f, 0),
                floorInertia, floorShape, -1f));
            var bodyHandles = new List<BodyHandle>();
            foreach (float x in new[] { -4f, 0f, 4f })
            {
                var ballHandle = simulation.Bodies.Add(BodyDescription.CreateDynamic(new Vector3(x, .5f, 0),
                    new BodyVelocity(new(0, -10, 0), new(0, 10, 0)), ballInertia, ballShape, -1f));
                while (handles.Count <= Math.Max(floorHandle.Value, ballHandle.Value)) handles.Add(default);
                handles[ballHandle.Value] = new(null, ballMaterial);
                bodyHandles.Add(ballHandle);
            }
            handles[floorHandle.Value] = new(null, floorMaterial);
            restitution.BeginStep(dt, Vector3.Zero);
            simulation.Timestep(dt);
            Assert.True(cached.CachedSolveCalls > 0);
            Assert.True(cached.FallbackSolveCalls > 0);
            Assert.True(simulation.Solver.ActiveSet.Batches.Count > 1);
            Assert.True(simulation.Solver.ActiveSet.Batches[1].TypeBatches[0].BundleCount >= 2);
            foreach (var handle in bodyHandles)
            {
                var body = simulation.Bodies.GetBodyReference(handle);
                Assert.InRange((body.Pose.Position.Y - .5f) / dt, 9.95f, 10.05f);
                Assert.InRange(body.Velocity.Angular.Y, 9.95f, 10.05f);
            }
        }
        finally { pool.Clear(); }
    }

    private struct RestitutionProbeCallbacks(List<MmdBepuPhysicsBackend.HandleSlot> handles, MmdBepuPhysicsBackend.RestitutionContacts restitution) : INarrowPhaseCallbacks
    {
        private Simulation owner = null!;
        public void Initialize(Simulation simulation) => owner = simulation;
        public void Dispose() { }
        public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float margin)
            => a.Mobility == CollidableMobility.Dynamic || b.Mobility == CollidableMobility.Dynamic;
        public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childA, int childB) => true;
        public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold, out PairMaterialProperties material)
            where TManifold : unmanaged, IContactManifold<TManifold>
        {
            var a = handles[pair.A.BodyHandle.Value].Material;
            var b = handles[pair.B.BodyHandle.Value].Material;
            material = new PairMaterialProperties(a.Friction * b.Friction, 10, new SpringSettings(60, 1));
            float coeff = a.Restitution * b.Restitution;
            if (coeff > 0) restitution.Configure(owner, handles, pair, ref manifold, coeff);
            return true;
        }
        public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childA, int childB, ref ConvexContactManifold manifold) => true;
    }

    private struct InertialPose : IPoseIntegratorCallbacks
    {
        public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
        public bool AllowSubstepsForUnconstrainedBodies => false;
        public bool IntegrateVelocityForKinematics => false;
        public void Initialize(Simulation simulation) { }
        public void PrepareForIntegration(float dt) { }
        public void IntegrateVelocity(Vector<int> indices, Vector3Wide position, QuaternionWide orientation, BodyInertiaWide inertia,
            Vector<int> mask, int worker, Vector<float> dt, ref BodyVelocityWide velocity) { }
    }

    [Fact]
    public void DisposingCachesAfterAnInterruptedStepRestoresBuiltInProcessors()
    {
        using var scene = new ContactScene(SolveDescription.DefaultFallbackBatchThreshold, cached: true);
        for (int i = 0; i < 5; i++) scene.Simulation.Timestep(1f / 120);
        static void Interrupt(int substep) => throw new OperationCanceledException();
        scene.Simulation.Solver.SubstepStarted += Interrupt;
        Assert.Throws<OperationCanceledException>(() => scene.Simulation.Timestep(1f / 120));
        scene.Simulation.Solver.SubstepStarted -= Interrupt;

        var processors = ReleaseProcessors(scene);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.All(processors, processor => Assert.False(processor.IsAlive));
        GC.KeepAlive(scene.Simulation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ReleaseProcessors(ContactScene scene)
    {
        var solver = scene.Simulation.Solver;
        int[] ids = [Contact1TypeProcessor.BatchTypeId, Contact2TypeProcessor.BatchTypeId,
            Contact3TypeProcessor.BatchTypeId, Contact4TypeProcessor.BatchTypeId];
        var processors = ids.Select(id => new WeakReference(solver.TypeProcessors[id])).ToArray();
        scene.Cache!.Dispose();
        scene.Cache.Dispose();
        Assert.IsType<Contact1TypeProcessor>(solver.TypeProcessors[ids[0]]);
        Assert.IsType<Contact2TypeProcessor>(solver.TypeProcessors[ids[1]]);
        Assert.IsType<Contact3TypeProcessor>(solver.TypeProcessors[ids[2]]);
        Assert.IsType<Contact4TypeProcessor>(solver.TypeProcessors[ids[3]]);
        return processors;
    }

    private static Matrix4x4 Matrix(RigidPose pose) =>
        Matrix4x4.CreateFromQuaternion(pose.Orientation) * Matrix4x4.CreateTranslation(pose.Position);

    private static bool SameBits<T>(T expected, T actual) where T : unmanaged =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref expected, 1))
            .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref actual, 1)));

    private sealed class ContactScene : IDisposable
    {
        private readonly BufferPool pool;
        private readonly bool ownsPool;
        public readonly CachedContacts? Cache;
        private readonly (TypedIndex Shape, BodyInertia Inertia)[] shapes;
        public readonly int[] ContactCounts = new int[5];
        public readonly List<BodyHandle> Handles = [];
        public readonly Simulation Simulation;

        public ContactScene(int threshold, bool cached, BufferPool? sharedPool = null)
        {
            pool = sharedPool ?? new BufferPool();
            ownsPool = sharedPool is null;
            Simulation = BepuPhysics.Simulation.Create(pool, new ContactCallbacks(ContactCounts), new Gravity(), new SolveDescription(10, 2, threshold));
            if (cached)
            {
                Cache = CachedContacts.Install(Simulation);
                Assert.IsNotType<Contact1TypeProcessor>(Simulation.Solver.TypeProcessors[Contact1TypeProcessor.BatchTypeId]);
                Assert.IsNotType<Contact2TypeProcessor>(Simulation.Solver.TypeProcessors[Contact2TypeProcessor.BatchTypeId]);
                Assert.IsNotType<Contact3TypeProcessor>(Simulation.Solver.TypeProcessors[Contact3TypeProcessor.BatchTypeId]);
                Assert.IsNotType<Contact4TypeProcessor>(Simulation.Solver.TypeProcessors[Contact4TypeProcessor.BatchTypeId]);
            }
            var sphere = new Sphere(.35f);
            var capsule = new Capsule(.25f, .7f);
            var box = new Box(.65f, .7f, .7f);
            shapes = [
                (Simulation.Shapes.Add(sphere), sphere.ComputeInertia(1)),
                (Simulation.Shapes.Add(capsule), capsule.ComputeInertia(.8f)),
                (Simulation.Shapes.Add(box), box.ComputeInertia(1.2f))
            ];
            var floor = Simulation.Shapes.Add(new Box(24, 1, 18));
            Handles.Add(Simulation.Bodies.Add(BodyDescription.CreateKinematic(new Vector3(0, -.5f, 0), floor, -1f)));
            for (int i = 0; i < 30; i++) Add(i);
        }

        private void Add(int ordinal)
        {
            int type = ordinal % shapes.Length;
            var (shape, inertia) = shapes[type];
            var position = new Vector3((ordinal % 6 - 2.5f) * .51f, .19f + ordinal / 6 * .53f, (ordinal % 3) * .075f);
            var rotation = type == 1 ? Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * .5f) : Quaternion.Identity;
            Handles.Add(Simulation.Bodies.Add(BodyDescription.CreateDynamic(new RigidPose(position, rotation), inertia, shape, -1f)));
        }

        public void Edit(int step)
        {
            if (step is 17 or 39 or 65)
            {
                for (int j = 0; j < 3; j++)
                {
                    int index = 1 + (j * 7 + step) % (Handles.Count - 1);
                    Simulation.Bodies.Remove(Handles[index]);
                    Handles.RemoveAt(index);
                }
            }
            if (step is 20 or 42 or 87)
                for (int j = 0; j < 4; j++) Add(step + j);
            if (step == 52)
            {
                for (int j = 2; j < Handles.Count; j += 5)
                {
                    var body = Simulation.Bodies.GetBodyReference(Handles[j]);
                    body.Pose.Position += new Vector3(.02f, .6f, -.13f);
                    body.Velocity = default;
                    body.UpdateBounds();
                }
            }
        }

        public void Dispose()
        {
            Cache?.Dispose();
            Simulation.Dispose();
            if (ownsPool) pool.Clear();
        }
    }

    private struct ContactCallbacks(int[] counts) : INarrowPhaseCallbacks
    {
        public void Initialize(Simulation simulation) { }
        public void Dispose() { }
        public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float margin) =>
            a.Mobility == CollidableMobility.Dynamic || b.Mobility == CollidableMobility.Dynamic;
        public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childA, int childB) => true;
        public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold, out PairMaterialProperties material)
            where TManifold : unmanaged, IContactManifold<TManifold>
        {
            material = new PairMaterialProperties(.55f, 10, new SpringSettings(60, 1));
            if (pair.A.Mobility != CollidableMobility.Static && pair.B.Mobility != CollidableMobility.Static) counts[manifold.Count]++;
            return true;
        }
        public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childA, int childB, ref ConvexContactManifold manifold) => true;
    }

    private struct Gravity : IPoseIntegratorCallbacks
    {
        public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
        public bool AllowSubstepsForUnconstrainedBodies => false;
        public bool IntegrateVelocityForKinematics => false;
        public void Initialize(Simulation simulation) { }
        public void PrepareForIntegration(float dt) { }
        public void IntegrateVelocity(Vector<int> indices, Vector3Wide position, QuaternionWide orientation, BodyInertiaWide inertia,
            Vector<int> mask, int worker, Vector<float> dt, ref BodyVelocityWide velocity) => velocity.Linear.Y -= dt * 9.8f;
    }
}
