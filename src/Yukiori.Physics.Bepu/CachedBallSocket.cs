// Adapted from BEPUphysics 2.4.0 (https://github.com/bepu/bepuphysics2/tree/v2.4.0),
// Copyright Bepu Entertainment LLC, licensed under the Apache License, Version 2.0.
// Full license text: src/Yukiori.Physics.Bepu/LICENSE.Bepu.txt (upstream v2.4.0 carries no NOTICE file).
//
// Apache-2.0 §4(b) prominent notice of modifications:
// Modified by luochen Yukitsune (2026) for MDA/Yukiori:
// - Added CachedBallSocket subclass of BallSocketTypeProcessor to cache per-substep ball-socket
//   offsets, effective mass, softness, and bias velocity across synchronized velocity iterations.
// - Added fallback delegation to BallSocketTypeProcessor.Solve and optional solve-path observation.
// - Retained upstream BEPUphysics 2.4.0 BallSocket description, batch ordering, and warm start.
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;
using BepuUtilities;

namespace Yukiori.Physics.Bepu;

// Keep BEPU 2.4.0's BallSocket description, batch ordering, and warm start.
// A synchronized batch needs the same projection in all of its velocity iterations.
internal sealed class CachedBallSocket : BallSocketTypeProcessor, IDisposable
{
    internal enum SolvePath { Prepare, Reuse, Fallback }

    private struct Projection
    {
        public Vector3Wide OffsetA, OffsetB, BiasVelocity;
        public Symmetric3x3Wide EffectiveMass;
        public Vector<float> Softness;
    }

    private readonly Solver solver;
    private readonly TypeProcessor original;
    private readonly SubstepGeometry<Projection> geometry;

    private readonly Action<SolvePath>? observeSolve;

    private CachedBallSocket(Simulation simulation, TypeProcessor original, Action<SolvePath>? observeSolve)
    {
        solver = simulation.Solver;
        this.original = original;
        this.observeSolve = observeSolve;
        geometry = new(simulation);
    }

    internal static CachedBallSocket? Install(Simulation simulation, Action<SolvePath>? observeSolve = null)
    {
        var solver = simulation.Solver;
        var original = solver.TypeProcessors[BatchTypeId];
        if (original.GetType() != typeof(BallSocketTypeProcessor)) return null;
        var cached = new CachedBallSocket(simulation, original, observeSolve);
        cached.Initialize(BatchTypeId);
        solver.SubstepStarted += cached.BeginSubstep;
        solver.TypeProcessors[BatchTypeId] = cached;
        return cached;
    }

    private void BeginSubstep(int substep) => geometry.BeginSubstep(BatchTypeId);

    public override void Solve(ref TypeBatch batch, Bodies bodies, float dt, float inverseDt, int first, int end)
    {
        if (!geometry.TryGetRange(ref batch, first, end, out int offset, out bool prepare))
        {
            base.Solve(ref batch, bodies, dt, inverseDt, first, end);
            observeSolve?.Invoke(SolvePath.Fallback);
            return;
        }

        var presteps = batch.PrestepData.As<BallSocketPrestepData>();
        var impulses = batch.AccumulatedImpulses.As<Vector3Wide>();
        var indices = batch.BodyReferences.As<TwoBodyReferences>();
        for (int i = first; i < end; i++)
        {
            ref var p = ref geometry.Bundles[offset + i];
            ref var bodiesInBundle = ref indices[i];
            BodyVelocityWide velocityA, velocityB;
            BodyInertiaWide inertiaA, inertiaB;
            if (prepare)
            {
                bodies.GatherState<AccessAll>(bodiesInBundle.IndexA, true, out var positionA, out var orientationA, out velocityA, out inertiaA);
                bodies.GatherState<AccessAll>(bodiesInBundle.IndexB, true, out var positionB, out var orientationB, out velocityB, out inertiaB);
                ref var prestep = ref presteps[i];
                QuaternionWide.TransformWithoutOverlap(prestep.LocalOffsetA, orientationA, out p.OffsetA);
                QuaternionWide.TransformWithoutOverlap(prestep.LocalOffsetB, orientationB, out p.OffsetB);
                SpringSettingsWide.ComputeSpringiness(prestep.SpringSettings, dt, out var recovery, out var massScale, out p.Softness);
                BallSocketShared.ComputeEffectiveMass(inertiaA, inertiaB, p.OffsetA, p.OffsetB, massScale, out p.EffectiveMass);
                p.BiasVelocity = ((positionB - positionA) + p.OffsetB - p.OffsetA) * recovery;
            }
            else
            {
                bodies.GatherState<AccessNoPose>(bodiesInBundle.IndexA, true, out _, out _, out velocityA, out inertiaA);
                bodies.GatherState<AccessNoPose>(bodiesInBundle.IndexB, true, out _, out _, out velocityB, out inertiaB);
            }
            BallSocketShared.Solve(ref velocityA, ref velocityB, p.OffsetA, p.OffsetB, p.BiasVelocity,
                p.EffectiveMass, p.Softness, ref impulses[i], inertiaA, inertiaB);
            bodies.ScatterVelocities<AccessNoPose>(ref velocityA, ref bodiesInBundle.IndexA);
            bodies.ScatterVelocities<AccessNoPose>(ref velocityB, ref bodiesInBundle.IndexB);
        }
        observeSolve?.Invoke(prepare ? SolvePath.Prepare : SolvePath.Reuse);
    }

    public void Dispose()
    {
        solver.SubstepStarted -= BeginSubstep;
        if (ReferenceEquals(solver.TypeProcessors[BatchTypeId], this)) solver.TypeProcessors[BatchTypeId] = original;
        geometry.Dispose();
    }
}
