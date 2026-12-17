// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;

namespace Yukiori.Physics.Bepu;

internal readonly record struct PmxExtendedRow(Vector3 Linear, Vector3 AngularA, Vector3 AngularB, float Target,
    float Minimum = float.NegativeInfinity, float Maximum = float.PositiveInfinity)
{
    internal static PmxExtendedRow Angular(Vector3 axis, float target,
        float minimum = float.NegativeInfinity, float maximum = float.PositiveInfinity) =>
        new(Vector3.Zero, axis, -axis, target, minimum, maximum);
}

// Rows use Bullet's J*v convention: linear(A-B) and independent angular Jacobians for A and B.
internal static partial class PmxExtendedGeometry
{
    private const float Erp = .2f; // btContactSolverInfo::m_erp

    internal static int Build(in PmxBepuExtendedConstraint joint, RigidPose a, RigidPose b, float inverseMassA, float inverseMassB,
        Vector3 relativeOmega, float inverseDt, Span<PmxExtendedRow> rows)
    {
        if (joint.Type == 0 && (joint.LinearSpring != Vector3.Zero || joint.AngularSpring != Vector3.Zero))
            return SpringRows(joint, a, b, inverseDt, rows);
        if (joint.Type is < 2 or > 5) return 0; // Unused SIMD lanes.
        var armA = Vector3.Transform(joint.FrameA.Position, a.Orientation);
        var armB = Vector3.Transform(joint.FrameB.Position, b.Orientation);
        var centerDelta = b.Position - a.Position;
        var pivotDelta = centerDelta + armB - armA;
        var frameA = a.Orientation * joint.FrameA.Orientation;
        var frameB = b.Orientation * joint.FrameB.Orientation;
        if (joint.Type == 4)
            return Slider(joint, frameA, frameB, centerDelta, pivotDelta, inverseMassA, inverseMassB, inverseDt, rows);

        for (int i = 0; i < 3; i++)
        {
            var axis = i == 0 ? Vector3.UnitX : i == 1 ? Vector3.UnitY : Vector3.UnitZ;
            rows[i] = new(axis, Vector3.Cross(armA, axis), -Vector3.Cross(armB, axis), Erp * inverseDt * pivotDelta[i]);
        }
        return joint.Type switch
        {
            3 => 3 + Cone(joint, frameA, frameB, inverseDt, rows[3..]),
            5 => 3 + Hinge(joint, frameA, frameB, relativeOmega, inverseDt, rows[3..]),
            _ => 3
        };
    }

    private static int Hinge(in PmxBepuExtendedConstraint joint, Quaternion a, Quaternion b, Vector3 relativeOmega,
        float inverseDt, Span<PmxExtendedRow> rows)
    {
        var x = Vector3.Transform(Vector3.UnitX, a);
        var y = Vector3.Transform(Vector3.UnitY, a);
        var z = Vector3.Transform(Vector3.UnitZ, a);
        var by = Vector3.Transform(Vector3.UnitY, b);
        var error = Vector3.Cross(z, Vector3.Transform(Vector3.UnitZ, b));
        var rate = Erp * inverseDt;
        rows[0] = PmxExtendedRow.Angular(x, rate * Vector3.Dot(error, x));
        rows[1] = PmxExtendedRow.Angular(y, rate * Vector3.Dot(error, y));

        var lower = Normalize(joint.AngularLower.X);
        var upper = Normalize(joint.AngularUpper.X);
        var angle = AdjustToLimits(-BulletAtan2(Vector3.Dot(by, x), Vector3.Dot(by, y)), lower, upper);
        bool atStop = lower <= upper && (angle <= lower || angle >= upper);
        var motor = joint.AngularSpring;
        if (!atStop && motor.X <= 0) return 2;
        // true useReferenceFrameA reverses the row velocity. The hinge cap is impulse per step.
        float target = motor.X > 0 ? -MotorVelocity(angle, lower, upper, motor.Y, rate) : 0;
        float maximum = Math.Max(0, motor.Z), minimum = -maximum;
        if (atStop)
        {
            float errorAngle = angle - (angle <= lower ? lower : upper);
            target += rate * errorAngle;
            bool positiveRow = errorAngle > 0;
            minimum = lower == upper || !positiveRow ? float.NegativeInfinity : 0;
            maximum = lower == upper || positiveRow ? float.PositiveInfinity : 0;
            float speed = Vector3.Dot(relativeOmega, z);
            float relaxation = joint.LinearSpring.Z;
            if (relaxation > 0 && positiveRow && speed < 0) target = Math.Max(target, -relaxation * speed);
            if (relaxation > 0 && !positiveRow && speed > 0) target = Math.Min(target, -relaxation * speed);
            // getInfo2Internal multiplies the entire stop RHS by bias. Softness is obsolete in 2.75.
            target *= joint.LinearSpring.Y;
        }
        rows[2] = PmxExtendedRow.Angular(z, target, minimum, maximum);
        return 3;
    }

    private static int Slider(in PmxBepuExtendedConstraint joint, Quaternion a, Quaternion b, Vector3 centerDelta,
        Vector3 pivotDelta, float inverseMassA, float inverseMassB, float inverseDt, Span<PmxExtendedRow> rows)
    {
        var x = Vector3.Transform(Vector3.UnitX, a);
        var y = Vector3.Transform(Vector3.UnitY, a);
        var z = Vector3.Transform(Vector3.UnitZ, a);
        var error = Vector3.Cross(x, Vector3.Transform(Vector3.UnitX, b));
        var rate = Erp * inverseDt;
        rows[0] = PmxExtendedRow.Angular(y, rate * Vector3.Dot(error, y));
        rows[1] = PmxExtendedRow.Angular(z, rate * Vector3.Dot(error, z));
        // btSliderConstraint distributes the torque couple along the center-to-center line.
        float total = inverseMassA + inverseMassB;
        float shareA = total > 0 ? Math.Clamp(inverseMassB / total, .01f, .99f) : .5f;
        rows[2] = SliderLinear(y, centerDelta, shareA, rate * Vector3.Dot(pivotDelta, y));
        rows[3] = SliderLinear(z, centerDelta, shareA, rate * Vector3.Dot(pivotDelta, z));
        int count = 4;
        float offset = Vector3.Dot(pivotDelta, x);
        if (SliderDrive(offset, joint.LinearLower.X, joint.LinearUpper.X, joint.LinearSpring, -1, inverseDt,
            out float target, out float minimum, out float maximum))
            rows[count++] = SliderLinear(x, centerDelta, shareA, target) with { Minimum = minimum, Maximum = maximum };

        var by = Vector3.Transform(Vector3.UnitY, b);
        float lower = Normalize(joint.AngularLower.X), upper = Normalize(joint.AngularUpper.X);
        float angle = AdjustToLimits(BulletAtan2(Vector3.Dot(by, z), Vector3.Dot(by, y)), lower, upper);
        if (SliderDrive(angle, lower, upper, joint.AngularSpring, 1, inverseDt, out target, out minimum, out maximum))
            rows[count++] = PmxExtendedRow.Angular(x, target, minimum, maximum);
        return count;
    }

    private static PmxExtendedRow SliderLinear(Vector3 axis, Vector3 centerDelta, float shareA, float target)
    {
        var torque = Vector3.Cross(centerDelta, axis);
        return new(axis, torque * shareA, torque * (1 - shareA), target);
    }

    private static bool SliderDrive(float position, float lower, float upper, Vector3 motor, float motorSign, float inverseDt,
        out float target, out float minimum, out float maximum)
    {
        // Both slider caps in Bullet 2.75 getInfo2NonVirtual are authored force times fps.
        var rate = Erp * inverseDt;
        target = motor.X > 0 ? motorSign * MotorVelocity(position, lower, upper, motor.Y, rate) : 0;
        maximum = Math.Max(0, motor.Z) * inverseDt;
        minimum = -maximum;
        if (lower > upper || (position >= lower && position <= upper)) return motor.X > 0;

        target += rate * (position - (position < lower ? lower : upper));
        minimum = lower == upper || position < lower ? float.NegativeInfinity : 0;
        maximum = lower == upper || position > upper ? float.PositiveInfinity : 0;
        return true;
    }

    private static float MotorVelocity(float position, float lower, float upper, float velocity, float rate)
    {
        if (lower > upper) return velocity;
        if (lower == upper) return 0;
        return velocity > 0 ? Math.Min(velocity, Math.Max(0, (upper - position) * rate))
            : Math.Max(velocity, Math.Min(0, (lower - position) * rate));
    }

    // btAtan2Fast is also used by the reference solver to detect its angular stops.
    private static float BulletAtan2(float y, float x)
    {
        float ay = Math.Abs(y);
        if (x == 0 && ay == 0) return 0;
        float quarter = MathF.PI / 4;
        float angle = x >= 0 ? quarter - quarter * ((x - ay) / (x + ay))
            : 3 * quarter - quarter * ((x + ay) / (ay - x));
        return y < 0 ? -angle : angle;
    }

    private static float Normalize(float value)
    {
        value %= MathF.Tau;
        if (value < -MathF.PI) return value + MathF.Tau;
        if (value > MathF.PI) return value - MathF.Tau;
        return value;
    }

    private static float AdjustToLimits(float value, float lower, float upper)
    {
        if (lower >= upper) return value;
        if (value < lower && Normalize(lower - value) >= Math.Abs(Normalize(upper - value))) return value + MathF.Tau;
        if (value > upper && Math.Abs(Normalize(value - lower)) < Normalize(value - upper)) return value - MathF.Tau;
        return value;
    }
}
