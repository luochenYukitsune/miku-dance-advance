// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

internal static partial class PmxExtendedGeometry
{
    private const float BulletEpsilon = 1.1920929e-7f;

    private static int Cone(in PmxBepuExtendedConstraint joint, Quaternion a, Quaternion b, float inverseDt,
        Span<PmxExtendedRow> rows)
    {
        // btConeTwistConstraint splits A relative to B into a swing of +X followed by twist about +X.
        var relative = Quaternion.Normalize(Quaternion.Conjugate(b) * a);
        var end = Vector3.Transform(Vector3.UnitX, relative);
        var swing = end.X < -1 + BulletEpsilon ? new Quaternion(Vector3.UnitY, 0)
            : Quaternion.Normalize(new Quaternion(Vector3.Cross(Vector3.UnitX, end), 1 + end.X));
        var twist = Quaternion.Normalize(Quaternion.Conjugate(swing) * relative);
        if (twist.W < 0) twist = -twist;
        var spans = joint.AngularLower; // x = twist, y = swing about Y, z = swing about Z.
        float fixThreshold = joint.LinearUpper.X;
        float softness = joint.LinearSpring.X, bias = joint.LinearSpring.Y, relaxation = joint.LinearSpring.Z;
        int count = 0;
        if (spans.Y < fixThreshold || spans.Z < fixThreshold)
            count = SmallConeSwing(a, b, spans, fixThreshold, bias, relaxation, inverseDt, rows);
        else if (relaxation != 0)
        {
            var radial = new Vector3(0, swing.Y, swing.Z);
            float radius = radial.Length();
            if (radius > 0)
            {
                radial /= radius;
                // Intersect the radial direction with Bullet's angular ellipse. Zero spans use its limiting radius.
                float limit = EllipseRadius(radial, spans);
                float correction = 2 * MathF.Atan2(radius, swing.W) - limit * softness;
                if (correction > 0)
                {
                    // The 2.75 row scales J by relaxation^2, which is equivalent to dividing the target velocity
                    // by relaxation^2 while keeping the Jacobian unit-length and avoiding relaxation^2 overflow.
                    var normal = new Vector3(0, radial.Y * Math.Abs(spans.Z), radial.Z * Math.Abs(spans.Y));
                    normal = normal.LengthSquared() > 0 ? Vector3.Normalize(normal) : radial;
                    if (TryScaleConeTarget(bias, inverseDt, correction, relaxation, out float target))
                        rows[count++] = PmxExtendedRow.Angular(Vector3.Transform(-normal, b), target, 0);
                }
            }
        }
        if (spans.X >= 0 && relaxation != 0)
        {
            var twistAxis = new Vector3(twist.X, twist.Y, twist.Z);
            float sine = twistAxis.Length();
            float correction = 2 * MathF.Atan2(sine, twist.W) - spans.X * softness;
            if (sine > 0 && correction > 0 && TryScaleConeTarget(bias, inverseDt, correction, relaxation, out float target))
            {
                rows[count++] = PmxExtendedRow.Angular(Vector3.Transform(-twistAxis / sine, b), target,
                    spans.X > 0 ? 0 : float.NegativeInfinity);
            }
        }
        // mmd_bullet sets the target and maximum impulse but leaves the cone motor switched off.
        // Cone damping is used only by btConeTwistConstraint::solveConstraintObsolete.
        return count;
    }

    private static bool TryScaleConeTarget(float bias, float inverseDt, float correction, float relaxation, out float target)
    {
        double r = relaxation;
        double scaled = (double)bias * inverseDt * correction / (r * r);
        if (!double.IsFinite(scaled))
        {
            target = 0;
            return false;
        }
        target = (float)Math.Clamp(scaled, -MaxSpringSpeed, MaxSpringSpeed);
        return true;
    }

    private static float EllipseRadius(Vector3 radial, Vector3 spans)
    {
        if (Math.Abs(radial.Y) <= BulletEpsilon) return spans.Z;
        if (spans.Y == 0 || (spans.Z == 0 && radial.Z != 0)) return 0;
        double y = (double)radial.Y / spans.Y;
        double z = radial.Z == 0 ? 0 : (double)radial.Z / spans.Z;
        return (float)(1 / Math.Sqrt(y * y + z * z));
    }

    private static int SmallConeSwing(Quaternion a, Quaternion b, Vector3 spans, float threshold,
        float bias, float relaxation, float inverseDt, Span<PmxExtendedRow> rows)
    {
        var ax = Vector3.Transform(Vector3.UnitX, a);
        var ay = Vector3.Transform(Vector3.UnitY, a);
        var az = Vector3.Transform(Vector3.UnitZ, a);
        var bx = Vector3.Transform(Vector3.UnitX, b);
        float x = Vector3.Dot(bx, ax), y = Vector3.Dot(bx, ay), z = Vector3.Dot(bx, az);
        bool lockY = spans.Y < threshold, lockZ = spans.Z < threshold;
        if (lockY && lockZ)
        {
            if (Math.Abs(y) < BulletEpsilon && Math.Abs(z) < BulletEpsilon) return 0;
            var error = Vector3.Cross(ax, bx);
            double factor = (double)relaxation * inverseDt;
            rows[0] = PmxExtendedRow.Angular(ay, (float)Math.Clamp(factor * Vector3.Dot(error, ay), -MaxSpringSpeed, MaxSpringSpeed));
            rows[1] = PmxExtendedRow.Angular(az, (float)Math.Clamp(factor * Vector3.Dot(error, az), -MaxSpringSpeed, MaxSpringSpeed));
            return 2;
        }
        // In 2.75 the one-small-span branch only tests the remaining stop once there is off-plane error.
        float offPlane = lockZ ? y : z;
        if (Math.Abs(offPlane) < BulletEpsilon || relaxation == 0) return 0;
        float inPlane = lockZ ? z : y, span = lockZ ? spans.Y : spans.Z;
        float angle = MathF.Atan2(inPlane, x);
        if (angle > span || angle < -span)
        {
            x = MathF.Cos(span);
            inPlane = angle > span ? MathF.Sin(span) : -MathF.Sin(span);
        }
        var target = x * ax + inPlane * (lockZ ? az : ay);
        if (target.LengthSquared() == 0) return 0;
        var correction = Vector3.Cross(Vector3.Normalize(target), bx);
        float magnitude = correction.Length();
        if (magnitude == 0 || !TryScaleConeTarget(bias, inverseDt, magnitude, relaxation, out float scaledTarget)) return 0;
        rows[0] = PmxExtendedRow.Angular(correction / magnitude, scaledTarget, 0);
        return 1;
    }
}
