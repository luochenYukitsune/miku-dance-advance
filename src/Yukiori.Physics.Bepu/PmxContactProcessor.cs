// Adapted from BEPUphysics 2.4.0 (https://github.com/bepu/bepuphysics2/tree/v2.4.0),
// Copyright Bepu Entertainment LLC, licensed under the Apache License, Version 2.0.
// Full license text: src/Yukiori.Physics.Bepu/LICENSE.Bepu.txt (upstream v2.4.0 carries no NOTICE file).
//
// Apache-2.0 §4(b) prominent notice of modifications:
// Modified by luochen Yukitsune (2026) for MDA/Yukiori:
// - Added CachedConvexContact<TPrestep, TImpulses, TFunctions> and CachedContacts substep geometry
//   caching processors with AVX single-lane gather, fallback routing, and solve call counters.
// - Added optional per-contact restitution rebound-speed bias injection for PMX physics contacts.
// - Retained upstream BEPUphysics 2.4.0 contact inequalities, impulse updates, and inverse-mass order.
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;
using BepuPhysics.Constraints.Contact;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Yukiori.Physics.Bepu;

internal interface IContactSolveCounters
{
    int CachedSolveCalls { get; }
    int FallbackSolveCalls { get; }
}

// The scalar definitions and SIMD helpers refer to BEPUphysics 2.4.0's Apache-2.0 contact solver.
// Preserve the order of the original inequalities, impulse updates, and inverse-mass additions.
internal sealed class CachedConvexContact<TPrestep, TImpulses, TFunctions> : TwoBodyContactTypeProcessor<TPrestep, TImpulses, TFunctions>, IContactSolveCounters, IDisposable
    where TPrestep : unmanaged, ITwoBodyConvexContactPrestep<TPrestep>
    where TImpulses : unmanaged, IConvexContactAccumulatedImpulses<TImpulses>
    where TFunctions : unmanaged, ITwoBodyConstraintFunctions<TPrestep, TImpulses>
{
    private struct Point
    {
        public Vector3Wide AngularA, AngularB;
        public Vector<float> Mass, Bias, Radius;
    }
    private struct Bundle
    {
        public Vector3Wide Normal;
        public Vector<float> Softness, TwistMass, Friction;
        public TangentFriction.Jacobians Tangents;
        public Symmetric2x2Wide TangentMass;
    }

    private readonly SubstepGeometry<Bundle> geometry;
    private readonly TypeProcessor original;
    private readonly Solver solver;
    private readonly MmdBepuPhysicsBackend.RestitutionContacts? restitution;
    private Buffer<Point> points;
    private static int ContactCount => default(TPrestep).ContactCount;
    private int cachedSolveCalls, fallbackSolveCalls;

    public int CachedSolveCalls => Volatile.Read(ref cachedSolveCalls);
    public int FallbackSolveCalls => Volatile.Read(ref fallbackSolveCalls);

    private CachedConvexContact(Simulation simulation, TypeProcessor original, MmdBepuPhysicsBackend.RestitutionContacts? restitution)
    {
        solver = simulation.Solver;
        geometry = new(simulation);
        this.original = original;
        this.restitution = restitution;
    }

    private void BeginSubstep(int substep)
    {
        int used = geometry.BeginSubstep(TypeId);
        geometry.Reserve(ref points, checked(used * ContactCount));
    }

    internal static CachedConvexContact<TPrestep, TImpulses, TFunctions>? Install(Simulation simulation, int typeId, Type expectedProcessor,
        MmdBepuPhysicsBackend.RestitutionContacts? restitution = null)
    {
        var solver = simulation.Solver;
        var original = solver.TypeProcessors[typeId];
        if (original.GetType() != expectedProcessor) return null;
        var cached = new CachedConvexContact<TPrestep, TImpulses, TFunctions>(simulation, original, restitution);
        cached.Initialize(typeId);
        solver.SubstepStarted += cached.BeginSubstep;
        solver.TypeProcessors[typeId] = cached;
        return cached;
    }

    public void Dispose()
    {
        solver.SubstepStarted -= BeginSubstep;
        if (ReferenceEquals(solver.TypeProcessors[TypeId], this)) solver.TypeProcessors[TypeId] = original;
        geometry.Reserve(ref points, 0);
        geometry.Dispose();
    }

    public override void Solve(ref TypeBatch batch, Bodies bodies, float dt, float inverseDt, int first, int end)
    {
        if (!geometry.TryGetRange(ref batch, first, end, out int offset, out bool prepare))
        {
            // A fallback batch, split dispatch, or unexpected enumeration avoids the cached geometry buffers.
            // When restitution impacts are active this step, run the inline path so rebound bias stays separated from depth.
            Interlocked.Increment(ref fallbackSolveCalls);
            if (restitution is { HasImpacts: true })
                SolveUncached(ref batch, bodies, dt, inverseDt, first, end);
            else
                base.Solve(ref batch, bodies, dt, inverseDt, first, end);
            return;
        }
        Interlocked.Increment(ref cachedSolveCalls);
        var presteps = batch.PrestepData.As<TPrestep>();
        var impulses = batch.AccumulatedImpulses.As<TImpulses>();
        var indices = batch.BodyReferences.As<TwoBodyReferences>();
        for (int i = first; i < end; i++)
        {
            ref var bundle = ref geometry.Bundles[offset + i];
            var manifold = ((Span<Point>)points).Slice((offset + i) * ContactCount, ContactCount);
            ref var prestep = ref presteps[i];
            ref var velocityIndices = ref indices[i];
            BodyVelocityWide a, b;
            BodyInertiaWide inertiaA, inertiaB;
            // AVX gather zeroes the empty trailing lanes of a packed synchronized batch.
            if (System.Runtime.Intrinsics.X86.Avx.IsSupported && Vector<float>.Count == 8 && batch.ConstraintCount - i * Vector<float>.Count == 1)
            {
                GatherSingle(bodies, velocityIndices.IndexA[0], out a, out inertiaA);
                GatherSingle(bodies, velocityIndices.IndexB[0], out b, out inertiaB);
            }
            else
            {
                bodies.GatherState<AccessNoPose>(velocityIndices.IndexA, true, out _, out _, out a, out inertiaA);
                bodies.GatherState<AccessNoPose>(velocityIndices.IndexB, true, out _, out _, out b, out inertiaB);
            }
            if (prepare)
            {
                int laneCount = Math.Min(Vector<float>.Count, batch.ConstraintCount - i * Vector<float>.Count);
                Prepare(ref bundle, manifold, ref prestep, inertiaA, inertiaB, dt, inverseDt, bodies, in velocityIndices, laneCount, restitution);
            }
            Iterate(bundle, manifold, inertiaA, inertiaB, ref impulses[i], ref a, ref b);
            bodies.ScatterVelocities<AccessNoPose>(ref a, ref velocityIndices.IndexA);
            bodies.ScatterVelocities<AccessNoPose>(ref b, ref velocityIndices.IndexB);
        }
    }

    private static void GatherSingle(Bodies bodies, int encoded, out BodyVelocityWide velocity, out BodyInertiaWide inertia)
    {
        ref var state = ref bodies.ActiveSet.SolverStates[encoded & Bodies.BodyReferenceMask];
        velocity = default;
        inertia = default;
        Vector3Wide.WriteFirst(state.Motion.Velocity.Linear, ref velocity.Linear);
        Vector3Wide.WriteFirst(state.Motion.Velocity.Angular, ref velocity.Angular);
        Symmetric3x3Wide.WriteFirst(state.Inertia.World.InverseInertiaTensor, ref inertia.InverseInertiaTensor);
        GatherScatter.GetFirst(ref inertia.InverseMass) = state.Inertia.World.InverseMass;
    }


    private void SolveUncached(ref TypeBatch batch, Bodies bodies, float dt, float inverseDt, int first, int end)
    {
        var presteps = batch.PrestepData.As<TPrestep>();
        var impulses = batch.AccumulatedImpulses.As<TImpulses>();
        var indices = batch.BodyReferences.As<TwoBodyReferences>();
        Span<Point> manifold = stackalloc Point[ContactCount];
        for (int i = first; i < end; i++)
        {
            Bundle geometry = default;
            ref var velocityIndices = ref indices[i];
            bodies.GatherState<AccessNoPose>(velocityIndices.IndexA, true, out _, out _, out var a, out var inertiaA);
            bodies.GatherState<AccessNoPose>(velocityIndices.IndexB, true, out _, out _, out var b, out var inertiaB);
            int laneCount = Vector<float>.Count;
            Prepare(ref geometry, manifold, ref presteps[i], inertiaA, inertiaB, dt, inverseDt, bodies, in velocityIndices, laneCount, restitution);
            Iterate(geometry, manifold, inertiaA, inertiaB, ref impulses[i], ref a, ref b);
            bodies.ScatterVelocities<AccessNoPose>(ref a, ref velocityIndices.IndexA);
            bodies.ScatterVelocities<AccessNoPose>(ref b, ref velocityIndices.IndexB);
        }
    }

    private static void PreparePoint(ref Point point, in ConvexContactWide contact, in Vector3Wide centerB, in Vector3Wide normal,
        in BodyInertiaWide a, in BodyInertiaWide b, Vector<float> massScale, Vector<float> recovery, Vector<float> maxRecovery, float inverseDt)
    {
        Vector3Wide.CrossWithoutOverlap(contact.OffsetA, normal, out point.AngularA);
        Vector3Wide.CrossWithoutOverlap(normal, contact.OffsetA - centerB, out point.AngularB);
        Symmetric3x3Wide.VectorSandwich(point.AngularA, a.InverseInertiaTensor, out var angularA);
        Symmetric3x3Wide.VectorSandwich(point.AngularB, b.InverseInertiaTensor, out var angularB);
        point.Mass = massScale / (a.InverseMass + b.InverseMass + angularA + angularB);
        point.Bias = Vector.Min(contact.Depth * inverseDt, Vector.Min(contact.Depth * recovery, maxRecovery));
    }

    private static void Prepare(ref Bundle g, Span<Point> points, ref TPrestep p, in BodyInertiaWide a, in BodyInertiaWide b,
        float dt, float inverseDt, Bodies bodies, in TwoBodyReferences velocityIndices, int laneCount,
        MmdBepuPhysicsBackend.RestitutionContacts? restitution)
    {
        ref var material = ref p.GetMaterialProperties(ref p);
        ref var normal = ref p.GetNormal(ref p);
        ref var centerB = ref p.GetOffsetB(ref p);
        g.Normal = normal;
        SpringSettingsWide.ComputeSpringiness(material.SpringSettings, dt, out var recovery, out var massScale, out g.Softness);
        int reboundMask = 0;
        Span<MmdBepuPhysicsBackend.RestitutionContacts.ReboundSpeeds> laneRebounds =
            stackalloc MmdBepuPhysicsBackend.RestitutionContacts.ReboundSpeeds[Vector<float>.Count];
        if (restitution is { HasImpacts: true })
        {
            for (int lane = 0; lane < laneCount; lane++)
            {
                int rawA = velocityIndices.IndexA[lane];
                int rawB = velocityIndices.IndexB[lane];
                if (rawA < 0 || rawB < 0) continue;
                int indexA = rawA & Bodies.BodyReferenceMask;
                int indexB = rawB & Bodies.BodyReferenceMask;
                if ((uint)indexA >= (uint)bodies.ActiveSet.Count || (uint)indexB >= (uint)bodies.ActiveSet.Count) continue;
                int handleA = bodies.ActiveSet.IndexToHandle[indexA].Value;
                int handleB = bodies.ActiveSet.IndexToHandle[indexB].Value;
                if (!restitution.TryGetImpact(handleA, handleB, out var speeds)) continue;
                laneRebounds[lane] = speeds;
                reboundMask |= 1 << lane;
                GatherScatter.Get(ref massScale, lane) = 1f;
                GatherScatter.Get(ref g.Softness, lane) = 0f;
            }
        }
        for (int index = 0; index < ContactCount; index++)
            PreparePoint(ref points[index], p.GetContact(ref p, index), centerB, normal, a, b, massScale, recovery, material.MaximumRecoveryVelocity, inverseDt);
        if (reboundMask != 0)
        {
            for (int lane = 0; lane < laneCount; lane++)
            {
                if ((reboundMask & (1 << lane)) == 0) continue;
                var speeds = laneRebounds[lane];
                for (int index = 0; index < ContactCount; index++)
                {
                    float speed = speeds[index];
                    if (speed <= 0 || p.GetContact(ref p, index).Depth[lane] < 0) continue;
                    ref float bias = ref GatherScatter.Get(ref points[index].Bias, lane);
                    if (speed > bias) bias = speed;
                }
            }
        }
        ref var first = ref p.GetContact(ref p, 0);
        var frictionCenter = first.OffsetA;
        if (ContactCount == 1)
        {
            points[0].Radius = Vector.Max(Vector<float>.Zero, first.Depth);
            g.Friction = material.FrictionCoefficient;
        }
        else
        {
            Span<Vector<float>> weights = stackalloc Vector<float>[ContactCount];
            Span<Vector3Wide> offsets = stackalloc Vector3Wide[ContactCount];
            var sum = Vector<float>.Zero;
            for (int index = 0; index < ContactCount; index++)
            {
                weights[index] = Vector.ConditionalSelect(Vector.LessThan(p.GetContact(ref p,index).Depth, Vector<float>.Zero), Vector<float>.Zero, Vector<float>.One);
                sum += weights[index];
            }
            var empty = Vector.Equals(sum, Vector<float>.Zero);
            var inverse = Vector<float>.One / Vector.ConditionalSelect(empty, new Vector<float>(ContactCount), sum);
            for (int index = 0; index < ContactCount; index++)
            {
                var weight = Vector.ConditionalSelect(empty, inverse, weights[index] * inverse);
                offsets[index] = p.GetContact(ref p,index).OffsetA * weight;
            }
            // Four-point contact centroids combine pairs; the upstream friction bound sums normal impulses left to right.
            frictionCenter = offsets[0] + offsets[1];
            if (ContactCount == 3) frictionCenter += offsets[2];
            if (ContactCount == 4) frictionCenter += offsets[2] + offsets[3];
            for (int index = 0; index < ContactCount; index++)
                points[index].Radius = Vector3Wide.Distance(frictionCenter, p.GetContact(ref p,index).OffsetA);
            g.Friction = new Vector<float>(1f / ContactCount) * material.FrictionCoefficient;
        }
        Helpers.BuildOrthonormalBasis(normal, out var x, out var z);
        TangentFriction.ComputeJacobians(x, z, frictionCenter, frictionCenter - centerB, out g.Tangents);
        Symmetric2x2Wide.SandwichScale(g.Tangents.LinearA, a.InverseMass, out var linearA);
        Symmetric2x2Wide.SandwichScale(g.Tangents.LinearA, b.InverseMass, out var linearB);
        Symmetric3x3Wide.MatrixSandwich(g.Tangents.AngularA, a.InverseInertiaTensor, out var tangentA);
        Symmetric3x3Wide.MatrixSandwich(g.Tangents.AngularB, b.InverseInertiaTensor, out var tangentB);
        Symmetric2x2Wide.Add(linearA, linearB, out var linear);
        Symmetric2x2Wide.Add(tangentA, tangentB, out var angular);
        Symmetric2x2Wide.Add(linear, angular, out var inverseTangentMass);
        Symmetric2x2Wide.InvertWithoutOverlap(inverseTangentMass, out g.TangentMass);

        Symmetric3x3Wide.VectorSandwich(normal, a.InverseInertiaTensor, out var twistA);
        Symmetric3x3Wide.VectorSandwich(normal, b.InverseInertiaTensor, out var twistB);
        var inverseTwistMass = twistA + twistB;
        g.TwistMass = Vector.ConditionalSelect(Vector.Equals(Vector<float>.Zero, inverseTwistMass), Vector<float>.Zero, Vector<float>.One / inverseTwistMass);
    }

    private static void SolvePoint(in Point point, in Vector3Wide normal, in BodyInertiaWide a, in BodyInertiaWide b,
        Vector<float> softness, ref Vector<float> accumulated, ref BodyVelocityWide va, ref BodyVelocityWide vb)
    {
        PenetrationLimit.ComputeCorrectiveImpulse(va, vb, normal, point.AngularA, point.AngularB, point.Bias, softness, point.Mass, ref accumulated, out var reaction);
        PenetrationLimit.ApplyImpulse(a, b, normal, point.AngularA, point.AngularB, reaction, ref va, ref vb);
    }

    private static void Iterate(in Bundle g, ReadOnlySpan<Point> points, in BodyInertiaWide a, in BodyInertiaWide b,
        ref TImpulses impulses, ref BodyVelocityWide va, ref BodyVelocityWide vb)
    {
        ref readonly var normal = ref g.Normal;
        ref var first = ref impulses.GetPenetrationImpulseForContact(ref impulses, 0);
        SolvePoint(points[0], normal, a, b, g.Softness, ref first, ref va, ref vb);
        var total = first;
        var moment = first * points[0].Radius;
        for (int index = 1; index < ContactCount; index++)
        {
            ref readonly var point = ref points[index];
            ref var impulse = ref impulses.GetPenetrationImpulseForContact(ref impulses, index);
            SolvePoint(point, normal, a, b, g.Softness, ref impulse, ref va, ref vb);
            total += impulse;
            moment += impulse * point.Radius;
        }
        var friction = g.Friction * total;
        var twistLimit = ContactCount == 1 ? friction * points[0].Radius : g.Friction * moment;
        TangentFriction.ComputeCorrectiveImpulse(va, vb, g.TangentMass, g.Tangents, friction, ref impulses.GetTangentFriction(ref impulses), out var tangent);
        TangentFriction.ApplyImpulse(g.Tangents, a, b, tangent, ref va, ref vb);
        TwistFriction.ComputeCorrectiveImpulse(normal, g.TwistMass, va, vb, twistLimit, ref impulses.GetTwistFriction(ref impulses), out var twist);
        TwistFriction.ApplyImpulse(normal, a, b, twist, ref va, ref vb);
    }
}

internal sealed class CachedContacts : IDisposable
{
    private readonly IDisposable?[] processors = new IDisposable?[4];

    internal int CachedSolveCalls => processors.Sum(processor => (processor as IContactSolveCounters)?.CachedSolveCalls ?? 0);
    internal int FallbackSolveCalls => processors.Sum(processor => (processor as IContactSolveCounters)?.FallbackSolveCalls ?? 0);

    internal static CachedContacts Install(Simulation simulation, MmdBepuPhysicsBackend.RestitutionContacts? restitution = null)
    {
        var owned = new CachedContacts();
        try
        {
            owned.processors[0] = CachedConvexContact<Contact1PrestepData, Contact1AccumulatedImpulses, Contact1Functions>.Install(simulation, Contact1TypeProcessor.BatchTypeId, typeof(Contact1TypeProcessor), restitution);
            owned.processors[1] = CachedConvexContact<Contact2PrestepData, Contact2AccumulatedImpulses, Contact2Functions>.Install(simulation, Contact2TypeProcessor.BatchTypeId, typeof(Contact2TypeProcessor), restitution);
            owned.processors[2] = CachedConvexContact<Contact3PrestepData, Contact3AccumulatedImpulses, Contact3Functions>.Install(simulation, Contact3TypeProcessor.BatchTypeId, typeof(Contact3TypeProcessor), restitution);
            owned.processors[3] = CachedConvexContact<Contact4PrestepData, Contact4AccumulatedImpulses, Contact4Functions>.Install(simulation, Contact4TypeProcessor.BatchTypeId, typeof(Contact4TypeProcessor), restitution);
            return owned;
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var processor in processors) processor?.Dispose();
        Array.Clear(processors);
    }
}
