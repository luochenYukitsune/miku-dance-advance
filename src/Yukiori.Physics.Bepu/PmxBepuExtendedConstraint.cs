// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Yukiori.Physics.Bepu;

internal readonly record struct PmxBepuExtendedConstraint(int Type, RigidPose FrameA, RigidPose FrameB,
    Vector3 LinearLower, Vector3 LinearUpper, Vector3 AngularLower, Vector3 AngularUpper,
    Vector3 LinearSpring, Vector3 AngularSpring) : ITwoBodyConstraintDescription<PmxBepuExtendedConstraint>
{
    public int ConstraintTypeId => 65;
    public Type TypeProcessorType => typeof(PmxExtendedProcessor);

    internal static void Build(Simulation simulation, BodyHandle a, BodyHandle b, PhysicsJointDefinition joint,
        Matrix4x4 frameA, Matrix4x4 frameB, List<ConstraintHandle> handles)
    {
        static RigidPose Frame(Matrix4x4 matrix) =>
            new(matrix.Translation, Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix)));

        handles.Add(simulation.Solver.Add(a, b, new PmxBepuExtendedConstraint(joint.Type, Frame(frameA), Frame(frameB),
            joint.LinearLower, joint.LinearUpper, joint.AngularLower, joint.AngularUpper, joint.LinearSpring, joint.AngularSpring)));
    }

    internal static void ReportDifferences(PhysicsJointDefinition joint, Action<string> report)
    {
        if (joint.Type == 3)
        {
            if (joint.LinearLower.X != 0 || joint.LinearUpper.Z != 0 || joint.AngularSpring != Vector3.Zero)
                report("PMX cone-twist damping, motor target and impulse cap are inactive in the Bullet 2.75 product solver.");
            if (joint.LinearSpring.Z == 0)
                report("PMX cone-twist angular rows with a zero relaxation Jacobian produce no impulse.");
        }
        if ((joint.Type == 4 && joint.LinearSpring.X > 0 && joint.LinearSpring.Z < 0)
            || (joint.Type is 4 or 5 && joint.AngularSpring.X > 0 && joint.AngularSpring.Z < 0))
            report("Negative impulse caps on enabled PMX slider and hinge motors are clamped to zero.");
    }

    public void ApplyDescription(ref TypeBatch batch, int bundleIndex, int innerIndex)
    {
        ref var data = ref GatherScatter.GetOffsetInstance(ref Buffer<PmxExtendedData>.Get(ref batch.PrestepData, bundleIndex), innerIndex);
        GatherScatter.GetFirst(ref data.Type) = Type;
        QuaternionWide.WriteFirst(FrameA.Orientation, ref data.FrameA);
        QuaternionWide.WriteFirst(FrameB.Orientation, ref data.FrameB);
        Vector3Wide.WriteFirst(FrameA.Position, ref data.OffsetA);
        Vector3Wide.WriteFirst(FrameB.Position, ref data.OffsetB);
        Vector3Wide.WriteFirst(LinearLower, ref data.LinearLower);
        Vector3Wide.WriteFirst(LinearUpper, ref data.LinearUpper);
        Vector3Wide.WriteFirst(AngularLower, ref data.AngularLower);
        Vector3Wide.WriteFirst(AngularUpper, ref data.AngularUpper);
        Vector3Wide.WriteFirst(LinearSpring, ref data.LinearSpring);
        Vector3Wide.WriteFirst(AngularSpring, ref data.AngularSpring);
    }

    public void BuildDescription(ref TypeBatch batch, int bundleIndex, int innerIndex, out PmxBepuExtendedConstraint description)
    {
        ref var data = ref Buffer<PmxExtendedData>.Get(ref batch.PrestepData, bundleIndex);
        description = data.Read(innerIndex);
    }
}

internal struct PmxExtendedData
{
    public Vector<int> Type;
    public QuaternionWide FrameA, FrameB;
    public Vector3Wide OffsetA, OffsetB, LinearLower, LinearUpper, AngularLower, AngularUpper, LinearSpring, AngularSpring;
    public Vector3Wide IncomingAngular;
    public Vector<int> RowCount;
    public PmxExtendedRows Rows;

    internal PmxBepuExtendedConstraint Read(int lane)
    {
        QuaternionWide.ReadSlot(ref FrameA, lane, out var frameA);
        QuaternionWide.ReadSlot(ref FrameB, lane, out var frameB);
        return new(Type[lane], new(Read(OffsetA, lane), frameA), new(Read(OffsetB, lane), frameB),
            Read(LinearLower, lane), Read(LinearUpper, lane), Read(AngularLower, lane), Read(AngularUpper, lane),
            Read(LinearSpring, lane), Read(AngularSpring, lane));
    }

    internal static Vector3 Read(in Vector3Wide v, int lane) => new(v.X[lane], v.Y[lane], v.Z[lane]);
    internal static Quaternion Read(in QuaternionWide q, int lane) => new(q.X[lane], q.Y[lane], q.Z[lane], q.W[lane]);
}

[InlineArray(6)]
internal struct PmxExtendedRows { private PmxExtendedRowWide first; }

[InlineArray(6)]
internal struct PmxExtendedImpulses { private Vector<float> first; }

internal struct PmxExtendedRowWide
{
    public Vector3Wide Linear, AngularA, AngularB, AngularResponseA, AngularResponseB;
    public Vector<float> Target, Minimum, Maximum, EffectiveMass;

    internal void Write(int lane, in PmxExtendedRow row)
    {
        Vector3Wide.WriteSlot(row.Linear, lane, ref Linear);
        Vector3Wide.WriteSlot(row.AngularA, lane, ref AngularA);
        Vector3Wide.WriteSlot(row.AngularB, lane, ref AngularB);
        GatherScatter.Get(ref Target, lane) = row.Target;
        GatherScatter.Get(ref Minimum, lane) = row.Minimum;
        GatherScatter.Get(ref Maximum, lane) = row.Maximum;
    }
}

internal sealed class PmxExtendedProcessor : TwoBodyTypeProcessor<PmxExtendedData, PmxExtendedImpulses, PmxExtendedFunctions,
    AccessAll, AccessAll, AccessAll, AccessAll>;

internal struct PmxExtendedFunctions : ITwoBodyConstraintFunctions<PmxExtendedData, PmxExtendedImpulses>
{
    public bool RequiresIncrementalSubstepUpdates => false;
    public void IncrementallyUpdateForSubstep(in Vector<float> dt, in BodyVelocityWide a, in BodyVelocityWide b, ref PmxExtendedData data) { }

    public void WarmStart(in Vector3Wide positionA, in QuaternionWide orientationA, in BodyInertiaWide inertiaA,
        in Vector3Wide positionB, in QuaternionWide orientationB, in BodyInertiaWide inertiaB,
        ref PmxExtendedData data, ref PmxExtendedImpulses impulses, ref BodyVelocityWide velocityA, ref BodyVelocityWide velocityB)
    {
        // Bullet 2.75 resets its non-contact impulses every step. The first velocity iteration supplies the substep dt.
        // Capture the incoming hinge impact before another constraint can apply its first iteration.
        data.IncomingAngular = velocityA.Angular - velocityB.Angular;
        data.RowCount = new Vector<int>(-1);
        impulses = default;
    }

    public void Solve(in Vector3Wide positionA, in QuaternionWide orientationA, in BodyInertiaWide inertiaA,
        in Vector3Wide positionB, in QuaternionWide orientationB, in BodyInertiaWide inertiaB, float dt, float inverseDt,
        ref PmxExtendedData data, ref PmxExtendedImpulses impulses, ref BodyVelocityWide velocityA, ref BodyVelocityWide velocityB)
    {
        if (data.RowCount[0] < 0)
        {
            Span<PmxExtendedRow> rows = stackalloc PmxExtendedRow[6];
            int maxRows = 0;
            for (int lane = 0; lane < Vector<float>.Count; lane++)
            {
                var a = new RigidPose(PmxExtendedData.Read(positionA, lane), PmxExtendedData.Read(orientationA, lane));
                var b = new RigidPose(PmxExtendedData.Read(positionB, lane), PmxExtendedData.Read(orientationB, lane));
                var relativeOmega = PmxExtendedData.Read(data.IncomingAngular, lane);
                int count = PmxExtendedGeometry.Build(data.Read(lane), a, b, inertiaA.InverseMass[lane], inertiaB.InverseMass[lane],
                    relativeOmega, inverseDt, rows);
                maxRows = Math.Max(maxRows, count);
                for (int i = 0; i < rows.Length; i++)
                    data.Rows[i].Write(lane, i < count ? rows[i] : default);
            }
            data.RowCount = new Vector<int>(maxRows);
            for (int i = 0; i < maxRows; i++)
            {
                ref var row = ref data.Rows[i];
                Symmetric3x3Wide.TransformWithoutOverlap(row.AngularA, inertiaA.InverseInertiaTensor, out row.AngularResponseA);
                Symmetric3x3Wide.TransformWithoutOverlap(row.AngularB, inertiaB.InverseInertiaTensor, out row.AngularResponseB);
                var denominator = Vector3Wide.Dot(row.Linear, row.Linear) * (inertiaA.InverseMass + inertiaB.InverseMass)
                    + Vector3Wide.Dot(row.AngularA, row.AngularResponseA) + Vector3Wide.Dot(row.AngularB, row.AngularResponseB);
                row.EffectiveMass = Vector.ConditionalSelect(Vector.GreaterThan(denominator, Vector<float>.Zero),
                    Vector<float>.One / denominator, Vector<float>.Zero);
            }
        }
        for (int i = 0; i < data.RowCount[0]; i++)
        {
            ref var row = ref data.Rows[i];
            var speed = Vector3Wide.Dot(row.Linear, velocityA.Linear - velocityB.Linear)
                + Vector3Wide.Dot(row.AngularA, velocityA.Angular) + Vector3Wide.Dot(row.AngularB, velocityB.Angular);
            var previous = impulses[i];
            impulses[i] = Vector.Clamp(previous + (row.Target - speed) * row.EffectiveMass, row.Minimum, row.Maximum);
            var delta = impulses[i] - previous;
            velocityA.Linear += row.Linear * (delta * inertiaA.InverseMass);
            velocityB.Linear -= row.Linear * (delta * inertiaB.InverseMass);
            velocityA.Angular += row.AngularResponseA * delta;
            velocityB.Angular += row.AngularResponseB * delta;
        }
    }
}
