// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;

namespace Yukiori.Physics.Bepu;

internal static partial class PmxExtendedGeometry
{
    // Bullet 2.75's default sequential solver uses ten iterations and its spring damping is one.
    private const int SpringMotorIterations = 10;

    // An unconstrained negative spring can inject energy without bound. Reserve exponent
    // headroom for squared speeds, lever arms and inverse-inertia products in the float solver.
    private static readonly float MaxSpringSpeed = MathF.Sqrt(MathF.Sqrt(float.MaxValue));

    private static int SpringRows(in PmxBepuExtendedConstraint joint, RigidPose a, RigidPose b,
        float inverseDt, Span<PmxExtendedRow> rows)
    {
        int count = 0;
        var frameA = a.Orientation * joint.FrameA.Orientation;
        var basisA = Matrix4x4.CreateFromQuaternion(frameA);
        var ax = new Vector3(basisA.M11, basisA.M12, basisA.M13);
        var ay = new Vector3(basisA.M21, basisA.M22, basisA.M23);
        var az = new Vector3(basisA.M31, basisA.M32, basisA.M33);
        if (joint.LinearSpring != Vector3.Zero)
        {
            var armB = Vector3.Transform(joint.FrameB.Position, b.Orientation);
            var armA = (b.Position - a.Position) + armB;
            var difference = armA - Vector3.Transform(joint.FrameA.Position, a.Orientation);
            for (int i = 0; i < 3; i++)
            {
                float stiffness = joint.LinearSpring[i], lower = joint.LinearLower[i], upper = joint.LinearUpper[i];
                if (stiffness == 0 || lower == upper) continue;
                var axis = i == 0 ? ax : i == 1 ? ay : az;
                float position = Vector3.Dot(difference, axis);
                SpringDrive(position, position, lower, upper, stiffness, inverseDt, angular: false,
                    out var target, out var minimum, out var maximum);
                rows[count++] = new(axis, Vector3.Cross(armA, axis), -Vector3.Cross(armB, axis), target, minimum, maximum);
            }
        }

        if (joint.AngularSpring == Vector3.Zero) return count;
        var basisB = Matrix4x4.CreateFromQuaternion(b.Orientation * joint.FrameB.Orientation);
        var bx = new Vector3(basisB.M11, basisB.M12, basisB.M13);
        var by = new Vector3(basisB.M21, basisB.M22, basisB.M23);
        var bz = new Vector3(basisB.M31, basisB.M32, basisB.M33);
        var middle = Vector3.Cross(az, bx);
        float cosY = middle.Length(), sinY = Vector3.Dot(bx, az);
        // At a pole only the combined roll/yaw is observable. Use the same finite
        // representative as the other PMX Euler rows: roll carries the error, yaw is free.
        bool pole = cosY < 1e-5f;
        var y = pole ? ay : middle / cosY;
        var angles = new Vector3(
            pole ? MathF.Atan2(MathF.CopySign(1, sinY) * Vector3.Dot(by, ax), Vector3.Dot(by, ay))
                 : MathF.Atan2(-Vector3.Dot(by, az), Vector3.Dot(bz, az)),
            MathF.Atan2(sinY, cosY), pole ? 0 : MathF.Atan2(-Vector3.Dot(bx, ay), Vector3.Dot(bx, ax)));
        for (int i = 0; i < 3; i++)
        {
            float stiffness = joint.AngularSpring[i];
            float lower = Normalize(joint.AngularLower[i]), upper = Normalize(joint.AngularUpper[i]);
            if (stiffness == 0 || lower == upper || (pole && i == 2)) continue;
            var axis = i == 0 ? (pole ? bx : Vector3.Cross(y, az)) : i == 1 ? y : Vector3.Cross(bx, y);
            float angle = angles[i];
            SpringDrive(angle, AdjustToLimits(angle, lower, upper), lower, upper, stiffness, inverseDt, angular: true,
                out var target, out var minimum, out var maximum);
            rows[count++] = PmxExtendedRow.Angular(axis, target, minimum, maximum);
        }
        return count;
    }

    private static void SpringDrive(float displacement, float position, float lower, float upper, float stiffness,
        float inverseDt, bool angular, out float target, out float minimum, out float maximum)
    {
        // get_limit_motor_info2 replaces the motor with one unilateral stop once outside a range.
        // Its row sign is opposite for angular and linear coordinates.
        if (lower < upper && (position < lower || position > upper))
        {
            double error = (double)position - (position < lower ? lower : upper);
            target = (float)Math.Clamp((angular ? -error : error) * (.5 * inverseDt), -MaxSpringSpeed, MaxSpringSpeed);
            bool positive = angular ? position < lower : position > upper;
            minimum = positive ? 0 : float.NegativeInfinity;
            maximum = positive ? float.PositiveInfinity : 0;
            return;
        }

        // internalUpdateSprings uses the raw coordinate for force and a zero equilibrium.
        // getMotorFactor uses the adjusted coordinate and the global ERP, even on angular motors.
        double force = (angular ? -(double)displacement : displacement) * stiffness;
        float velocity = (float)Math.Clamp(force * (inverseDt / SpringMotorIterations), -MaxSpringSpeed, MaxSpringSpeed);
        float rate = Erp * inverseDt;
        target = angular ? MotorVelocity(position, lower, upper, velocity, rate)
                         : -MotorVelocity(position, lower, upper, -velocity, rate);
        maximum = (float)Math.Min(Math.Abs(force) / inverseDt, float.MaxValue);
        minimum = -maximum;
    }
}
