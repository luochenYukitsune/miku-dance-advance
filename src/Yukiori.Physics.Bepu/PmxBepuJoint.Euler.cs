// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Yukiori.Physics.Bepu;

internal readonly record struct PmxEulerConstraint(Quaternion FrameA, Quaternion FrameB,
    Vector3 Lower, Vector3 Upper, Vector3 Spring) : ITwoBodyConstraintDescription<PmxEulerConstraint>
{
    // Reserved by this backend, above BEPU 2.4's built-in constraint type IDs.
    public int ConstraintTypeId => 64;
    public Type TypeProcessorType => typeof(PmxEulerProcessor);

    public void ApplyDescription(ref TypeBatch batch, int bundleIndex, int innerIndex)
    {
        ref var lane = ref GatherScatter.GetOffsetInstance(ref Buffer<PmxEulerData>.Get(ref batch.PrestepData, bundleIndex), innerIndex);
        QuaternionWide.WriteFirst(FrameA, ref lane.FrameA);
        QuaternionWide.WriteFirst(FrameB, ref lane.FrameB);
        Vector3Wide.WriteFirst(Lower, ref lane.Lower);
        Vector3Wide.WriteFirst(Upper, ref lane.Upper);
        Vector3Wide.WriteFirst(Spring, ref lane.Spring);
    }

    public void BuildDescription(ref TypeBatch batch, int bundleIndex, int innerIndex, out PmxEulerConstraint description)
    {
        ref var lane = ref GatherScatter.GetOffsetInstance(ref Buffer<PmxEulerData>.Get(ref batch.PrestepData, bundleIndex), innerIndex);
        QuaternionWide.ReadFirst(lane.FrameA, out var a);
        QuaternionWide.ReadFirst(lane.FrameB, out var b);
        Vector3Wide.ReadFirst(lane.Lower, out var lower);
        Vector3Wide.ReadFirst(lane.Upper, out var upper);
        Vector3Wide.ReadFirst(lane.Spring, out var spring);
        description = new(a, b, lower, upper, spring);
    }
}

internal struct PmxEulerData
{
    public QuaternionWide FrameA, FrameB;
    public Vector3Wide Lower, Upper, Spring;
    // The solver integrates poses before warm starting each substep. Its velocity iterations share this geometry.
    public Matrix3x3Wide Axes;
    public Vector3Wide Angles;
    public Vector<float> ScaleX, ScaleZ; // The middle Euler axis always has unit rate scale.
    // WarmStart writes distances here. The first Solve converts them to this substep's velocity biases.
    // A locked lane reuses the upper slot as a 0/1 active flag.
    public Vector3Wide LowerBias, UpperBias;
    public Vector<float> StopMassScale, StopRetention;
    public EulerAxisResponse ResponseX, ResponseY, ResponseZ;
}

internal struct EulerAxisResponse
{
    public Vector3Wide A, B;
    public Vector<float> InverseMass, Mass;
    public Vector<float> SpringTarget, SpringMass, SpringRetention;
}

internal struct PmxEulerImpulses
{
    public Vector3Wide Stops, Springs;
}

internal readonly struct EulerVelocityAccess : IBodyAccessFilter
{
    public bool GatherPosition => false;
    public bool GatherOrientation => false;
    public bool GatherMass => false;
    public bool GatherInertiaTensor => false;
    public bool AccessLinearVelocity => false;
    public bool AccessAngularVelocity => true;
}

internal sealed class PmxEulerProcessor : TwoBodyTypeProcessor<PmxEulerData, PmxEulerImpulses, PmxEulerFunctions,
    AccessOnlyAngular, AccessOnlyAngular, EulerVelocityAccess, EulerVelocityAccess>;

internal struct PmxEulerFunctions : ITwoBodyConstraintFunctions<PmxEulerData, PmxEulerImpulses>
{
    public bool RequiresIncrementalSubstepUpdates => false;
    public void IncrementallyUpdateForSubstep(in Vector<float> dt, in BodyVelocityWide a, in BodyVelocityWide b, ref PmxEulerData data) { }

    private static Vector<float> Atan2(Vector<float> y, Vector<float> x)
    {
        var result = Vector<float>.Zero;
        for (int lane = 0; lane < Vector<float>.Count; lane++)
            GatherScatter.Get(ref result, lane) = MathF.Atan2(y[lane], x[lane]);
        return result;
    }

    private static void Measure(in QuaternionWide orientationA, in QuaternionWide orientationB, ref PmxEulerData data)
    {
        QuaternionWide.ConcatenateWithoutOverlap(data.FrameA, orientationA, out var worldA);
        QuaternionWide.ConcatenateWithoutOverlap(data.FrameB, orientationB, out var worldB);
        Matrix3x3Wide.CreateFromQuaternion(worldA, out var a);
        Matrix3x3Wide.CreateFromQuaternion(worldB, out var b);

        // Bullet 2.75 Generic6Dof reads the transpose of inverse(A) * B. In row-vector form
        // the relative rotation is Rx(-x) * Ry(-y) * Rz(-z), for authored angles (x,y,z).
        var middle = Vector3Wide.Cross(a.Z, b.X);
        var cosY = Vector3Wide.Length(middle);
        var sinY = Vector3Wide.Dot(b.X, a.Z);
        var pole = Vector.LessThan(cosY, new Vector<float>(1e-5f));
        var yAxis = Vector3Wide.ConditionalSelect(pole, a.Y, middle / Vector.Max(cosY, new Vector<float>(1e-5f)));
        data.Axes.X = Vector3Wide.ConditionalSelect(pole, b.X, Vector3Wide.Cross(yAxis, a.Z));
        data.Axes.Y = yAxis;
        data.Axes.Z = Vector3Wide.ConditionalSelect(pole, default, Vector3Wide.Cross(b.X, yAxis));

        var sinX = -Vector3Wide.Dot(b.Y, a.Z);
        var cosX = Vector3Wide.Dot(b.Z, a.Z);
        // At gimbal lock only roll +/- yaw is observable. Assign it to X and choose Z = 0.
        var coupled = Vector3Wide.Dot(b.Y, a.X);
        sinX = Vector.ConditionalSelect(pole, Vector.ConditionalSelect(Vector.LessThan(sinY, Vector<float>.Zero), -coupled, coupled), sinX);
        cosX = Vector.ConditionalSelect(pole, Vector3Wide.Dot(b.Y, a.Y), cosX);
        data.Angles.X = Atan2(sinX, cosX);
        data.Angles.Y = Atan2(sinY, cosY);
        data.Angles.Z = Vector.ConditionalSelect(pole, Vector<float>.Zero, Atan2(-Vector3Wide.Dot(b.X, a.Y), Vector3Wide.Dot(b.X, a.X)));
        // Projected relative angular speed equals cos(y) times the X/Z Euler rate.
        data.ScaleX = Vector.ConditionalSelect(pole, Vector<float>.One, cosY);
        data.ScaleZ = Vector.ConditionalSelect(pole, Vector<float>.Zero, cosY);
    }

    private static float NormalizeAngle(float value)
    {
        value %= MathF.Tau;
        if (value < -MathF.PI) return value + MathF.Tau;
        if (value > MathF.PI) return value - MathF.Tau;
        return value;
    }

    private static Vector<float> AdjustToLimits(Vector<float> angle, Vector<float> lower, Vector<float> upper)
    {
        var outOfRange = Vector.BitwiseAnd(Vector.LessThan(lower, upper),
            Vector.BitwiseOr(Vector.LessThan(angle, lower), Vector.GreaterThan(angle, upper)));
        if (Vector.EqualsAll(outOfRange, Vector<int>.Zero)) return angle;
        var result = angle;
        for (int lane = 0; lane < Vector<float>.Count; lane++)
        {
            if (outOfRange[lane] == 0) continue;
            float a = angle[lane], lo = lower[lane], hi = upper[lane];
            if (a < lo)
            {
                if (NormalizeAngle(lo - a) >= Math.Abs(NormalizeAngle(hi - a)))
                    GatherScatter.Get(ref result, lane) = a + MathF.Tau;
            }
            else if (Math.Abs(NormalizeAngle(a - lo)) < NormalizeAngle(a - hi))
            {
                GatherScatter.Get(ref result, lane) = a - MathF.Tau;
            }
        }
        return result;
    }

    private static void MeasureLimits(Vector<float> angle, Vector<float> scale, Vector<float> lower, Vector<float> upper,
        out Vector<float> lowerOffset, out Vector<float> upperOffset)
    {
        // Pose and axes stay fixed across all velocity iterations in one substep.
        // Match Bullet 2.75's btAdjustAngleToLimits without changing the spring's unwrapped input.
        angle = AdjustToLimits(angle, lower, upper);
        var lowerError = lower - angle;
        lowerOffset = Vector.ConditionalSelect(Vector.Equals(lower, upper), lowerError, lowerError * scale);
        upperOffset = (upper - angle) * scale;
    }

    public void WarmStart(in Vector3Wide positionA, in QuaternionWide orientationA, in BodyInertiaWide inertiaA,
        in Vector3Wide positionB, in QuaternionWide orientationB, in BodyInertiaWide inertiaB,
        ref PmxEulerData data, ref PmxEulerImpulses impulses, ref BodyVelocityWide velocityA, ref BodyVelocityWide velocityB)
    {
        Measure(orientationA, orientationB, ref data);
        PrepareResponse(data.Axes.X, inertiaA, inertiaB, out data.ResponseX);
        PrepareResponse(data.Axes.Y, inertiaA, inertiaB, out data.ResponseY);
        PrepareResponse(data.Axes.Z, inertiaA, inertiaB, out data.ResponseZ);
        // dt is first available in Solve. A computed mass scale is nonnegative, even for a tiny step.
        data.StopMassScale = new Vector<float>(-1f);
        MeasureLimits(data.Angles.X, data.ScaleX, data.Lower.X, data.Upper.X, out data.LowerBias.X, out data.UpperBias.X);
        MeasureLimits(data.Angles.Y, Vector<float>.One, data.Lower.Y, data.Upper.Y, out data.LowerBias.Y, out data.UpperBias.Y);
        MeasureLimits(data.Angles.Z, data.ScaleZ, data.Lower.Z, data.Upper.Z, out data.LowerBias.Z, out data.UpperBias.Z);
        // Generic6Dof builds an equal-bound angular row from the current error each tick.
        // A cached reaction from a previous contact can twist a light, locked link in the opposite direction.
        impulses.Stops.X = Vector.ConditionalSelect(Vector.Equals(data.Lower.X, data.Upper.X), Vector<float>.Zero, impulses.Stops.X);
        impulses.Stops.Y = Vector.ConditionalSelect(Vector.Equals(data.Lower.Y, data.Upper.Y), Vector<float>.Zero, impulses.Stops.Y);
        impulses.Stops.Z = Vector.ConditionalSelect(Vector.Equals(data.Lower.Z, data.Upper.Z), Vector<float>.Zero, impulses.Stops.Z);
        var total = impulses.Stops + impulses.Springs;
        var torque = data.Axes.X * total.X + data.Axes.Y * total.Y + data.Axes.Z * total.Z;
        Symmetric3x3Wide.TransformWithoutOverlap(torque, inertiaA.InverseInertiaTensor, out var changeA);
        Symmetric3x3Wide.TransformWithoutOverlap(torque, inertiaB.InverseInertiaTensor, out var changeB);
        velocityA.Angular += changeA;
        velocityB.Angular -= changeB;
    }

    private static void ComputeSpringiness(in SpringSettingsWide spring, float dt,
        out Vector<float> recovery, out Vector<float> massScale, out Vector<float> softness)
    {
        if (dt >= 1e-6f)
        {
            SpringSettingsWide.ComputeSpringiness(spring, dt, out recovery, out massScale, out softness);
            return;
        }
        // Closed-form equivalent without 1 / (angularFrequency * dt) so tiny steps avoid Infinity * 0 = NaN.
        var h = spring.AngularFrequency * dt;
        var denominator = h + spring.TwiceDampingRatio;
        var p = h * denominator;
        recovery = spring.AngularFrequency / denominator;
        massScale = p / (Vector<float>.One + p);
        softness = Vector<float>.One / (Vector<float>.One + p);
    }

    private static void PrepareBiases(ref PmxEulerData data, float dt, float inverseDt)
    {
        var stop = new SpringSettingsWide
        {
            AngularFrequency = new Vector<float>(PmxBepuJoint.Stop.AngularFrequency),
            TwiceDampingRatio = new Vector<float>(PmxBepuJoint.Stop.TwiceDampingRatio)
        };
        ComputeSpringiness(stop, dt, out var recovery, out data.StopMassScale, out var softness);
        data.StopRetention = Vector<float>.One - softness;
        PrepareSpring(data.Spring.X, data.Angles.X, data.ScaleX, dt, ref data.ResponseX);
        PrepareSpring(data.Spring.Y, data.Angles.Y, Vector<float>.One, dt, ref data.ResponseY);
        PrepareSpring(data.Spring.Z, data.Angles.Z, data.ScaleZ, dt, ref data.ResponseZ);
        PrepareAxisBias(data.Lower.X, data.Upper.X, recovery, inverseDt, ref data.LowerBias.X, ref data.UpperBias.X);
        PrepareAxisBias(data.Lower.Y, data.Upper.Y, recovery, inverseDt, ref data.LowerBias.Y, ref data.UpperBias.Y);
        PrepareAxisBias(data.Lower.Z, data.Upper.Z, recovery, inverseDt, ref data.LowerBias.Z, ref data.UpperBias.Z);
    }

    private static void PrepareAxisBias(Vector<float> lower, Vector<float> upper, Vector<float> recovery, float inverseDt,
        ref Vector<float> lowerBias, ref Vector<float> upperBias)
    {
        var locked = Vector.Equals(lower, upper);
        var lowerSpeed = lowerBias * Vector.ConditionalSelect(Vector.GreaterThan(lowerBias, Vector<float>.Zero), recovery, new Vector<float>(inverseDt));
        var upperSpeed = upperBias * Vector.ConditionalSelect(Vector.LessThan(upperBias, Vector<float>.Zero), recovery, new Vector<float>(inverseDt));
        // Test the original Euler error before its ERP multiply, as in the uncached bilateral row.
        var lockActive = Vector.ConditionalSelect(Vector.Equals(lowerBias, Vector<float>.Zero), Vector<float>.Zero, Vector<float>.One);
        lowerBias = Vector.ConditionalSelect(locked, lowerBias * (.5f * inverseDt), lowerSpeed);
        upperBias = Vector.ConditionalSelect(locked, lockActive, upperSpeed);
    }

    public void Solve(in Vector3Wide positionA, in QuaternionWide orientationA, in BodyInertiaWide inertiaA,
        in Vector3Wide positionB, in QuaternionWide orientationB, in BodyInertiaWide inertiaB, float dt, float inverseDt,
        ref PmxEulerData data, ref PmxEulerImpulses impulses, ref BodyVelocityWide velocityA, ref BodyVelocityWide velocityB)
    {
        if (data.StopMassScale[0] < 0) PrepareBiases(ref data, dt, inverseDt);
        SolveAxis(data.Axes.X, data.Lower.X, data.Upper.X, data.Spring.X,
            data.LowerBias.X, data.UpperBias.X, data.StopMassScale, data.StopRetention,
            ref impulses.Stops.X, ref impulses.Springs.X, data.ResponseX, ref velocityA.Angular, ref velocityB.Angular);
        SolveAxis(data.Axes.Y, data.Lower.Y, data.Upper.Y, data.Spring.Y,
            data.LowerBias.Y, data.UpperBias.Y, data.StopMassScale, data.StopRetention,
            ref impulses.Stops.Y, ref impulses.Springs.Y, data.ResponseY, ref velocityA.Angular, ref velocityB.Angular);
        SolveAxis(data.Axes.Z, data.Lower.Z, data.Upper.Z, data.Spring.Z,
            data.LowerBias.Z, data.UpperBias.Z, data.StopMassScale, data.StopRetention,
            ref impulses.Stops.Z, ref impulses.Springs.Z, data.ResponseZ, ref velocityA.Angular, ref velocityB.Angular);
    }

    private static void PrepareSpring(Vector<float> stiffness, Vector<float> angle, Vector<float> scale, float dt, ref EulerAxisResponse response)
    {
        if (!Vector.GreaterThanAny(stiffness, Vector<float>.Zero)) return;
        // Convert authored torque/radian to angular frequency with the current generalized inertia.
        var frequency = Vector.SquareRoot(stiffness * response.InverseMass) / Vector.Max(scale, new Vector<float>(1e-5f));
        var spring = new SpringSettingsWide
        {
            AngularFrequency = Vector.Clamp(frequency, new Vector<float>(.01f * MathF.Tau), new Vector<float>(PmxBepuJoint.Stop.AngularFrequency)),
            TwiceDampingRatio = new Vector<float>(2)
        };
        ComputeSpringiness(spring, dt, out var recovery, out var massScale, out var softness);
        response.SpringTarget = -angle * scale * recovery;
        response.SpringMass = massScale * response.Mass;
        response.SpringRetention = Vector<float>.One - softness;
    }

    private static void PrepareResponse(in Vector3Wide axis, in BodyInertiaWide inertiaA, in BodyInertiaWide inertiaB, out EulerAxisResponse response)
    {
        response = default;
        TwistServoFunctions.ComputeEffectiveMassContributions(inertiaA.InverseInertiaTensor, inertiaB.InverseInertiaTensor,
            axis, out response.A, out response.B, out response.InverseMass);
        var active = Vector.GreaterThan(response.InverseMass, Vector<float>.Zero);
        response.Mass = Vector.ConditionalSelect(active, Vector<float>.One / response.InverseMass, Vector<float>.Zero);
    }

    private static void SolveAxis(in Vector3Wide axis,
        Vector<float> lower, Vector<float> upper, Vector<float> stiffness, Vector<float> lowerBias, Vector<float> upperBias,
        Vector<float> stopMassScale, Vector<float> stopRetention,
        ref Vector<float> stopImpulse,
        ref Vector<float> springImpulse, in EulerAxisResponse response,
        ref Vector3Wide velocityA, ref Vector3Wide velocityB)
    {
        var inverseMass = response.InverseMass;
        var active = Vector.GreaterThan(inverseMass, Vector<float>.Zero);
        var mass = response.Mass;
        var speed = Vector3Wide.Dot(axis, velocityA - velocityB);
        var change = Vector<float>.Zero;

        if (Vector.GreaterThanAny(stiffness, Vector<float>.Zero))
        {
            var next = springImpulse * response.SpringRetention + response.SpringMass * (response.SpringTarget - speed);
            next = Vector.ConditionalSelect(active & Vector.GreaterThan(stiffness, Vector<float>.Zero), next, Vector<float>.Zero);
            change = next - springImpulse;
            springImpulse = next;
            speed += inverseMass * change;
        }

        var limited = Vector.LessThanOrEqual(lower, upper);
        if (!Vector.EqualsAll(limited, Vector<int>.Zero))
        {
            var locked = Vector.Equals(lower, upper);
            var next = Vector<float>.Zero;
            // A uniform lock bundle needs only the bilateral solve; a range-only bundle needs only the stops.
            if (!Vector.EqualsAll(locked, new Vector<int>(-1)))
            {
                var scaledMass = stopMassScale * mass;
                var baseImpulse = stopImpulse * stopRetention - scaledMass * speed;
                next = Vector.Max(Vector<float>.Zero, baseImpulse + scaledMass * lowerBias)
                    + Vector.Min(Vector<float>.Zero, baseImpulse + scaledMass * upperBias);
                next = Vector.ConditionalSelect(active & limited, next, Vector<float>.Zero);
            }
            if (!Vector.EqualsAll(locked, Vector<int>.Zero))
            {
                var lockImpulse = stopImpulse + mass * (lowerBias - speed);
                lockImpulse = Vector.ConditionalSelect(active & Vector.Equals(upperBias, Vector<float>.One), lockImpulse, Vector<float>.Zero);
                next = Vector.ConditionalSelect(locked, lockImpulse, next);
            }
            change += next - stopImpulse;
            stopImpulse = next;
        }
        TwistServoFunctions.ApplyImpulse(ref velocityA, ref velocityB, response.A, response.B, change);
    }
}
