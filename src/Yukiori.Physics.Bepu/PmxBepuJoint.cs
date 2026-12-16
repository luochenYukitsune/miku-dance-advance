// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;

namespace Yukiori.Physics.Bepu;

internal static class PmxBepuJoint
{
    // Frequency in Hz and critical damping for hard stops in the compliant BEPU solver.
    internal static readonly SpringSettings Stop = new(60, 1);

    public static void Register(Simulation simulation) => simulation.Solver.Register<PmxEulerConstraint>();

    public static void Build(Simulation simulation, BodyHandle a, BodyHandle b, PhysicsJointDefinition joint,
        Matrix4x4 frameA, Matrix4x4 frameB, List<ConstraintHandle> handles)
    {
        var bodyA = simulation.Bodies.GetBodyReference(a);
        var bodyB = simulation.Bodies.GetBodyReference(b);
        if (bodyA.Kinematic && bodyB.Kinematic) return;

        bool useSpringMotors = UsesSpringMotors(joint);
        if (useSpringMotors)
            PmxBepuExtendedConstraint.Build(simulation, a, b, joint, frameA, frameB, handles);

        if (joint.LinearLower == joint.LinearUpper)
        {
            handles.Add(simulation.Solver.Add(a, b, new BallSocket
            {
                LocalOffsetA = Vector3.Transform(joint.LinearLower, frameA),
                LocalOffsetB = frameB.Translation,
                SpringSettings = Stop
            }));
        }
        else
        {
            float inverseMass = bodyA.LocalInertia.InverseMass + bodyB.LocalInertia.InverseMass;
            for (int axis = 0; axis < 3; axis++)
            {
                float lower = joint.LinearLower[axis], upper = joint.LinearUpper[axis];
                if (useSpringMotors && joint.LinearSpring[axis] != 0 && lower != upper) continue;
                var normal = Vector3.TransformNormal(axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ, frameA);
                var servo = new LinearAxisServo
                {
                    LocalOffsetA = frameA.Translation, LocalOffsetB = frameB.Translation,
                    LocalPlaneNormal = normal, ServoSettings = ServoSettings.Default, SpringSettings = Stop
                };
                if (lower == upper)
                {
                    servo.TargetOffset = lower;
                    handles.Add(simulation.Solver.Add(a, b, servo));
                    continue;
                }
                if (lower < upper)
                {
                    handles.Add(simulation.Solver.Add(a, b, new LinearAxisLimit
                    {
                        LocalOffsetA = frameA.Translation, LocalOffsetB = frameB.Translation, LocalAxis = normal,
                        MinimumOffset = lower, MaximumOffset = upper, SpringSettings = Stop
                    }));
                }
                if (joint.Type == 0 && joint.LinearSpring[axis] > 0)
                {
                    float frequency = MathF.Sqrt(joint.LinearSpring[axis] * inverseMass) / MathF.Tau;
                    servo.SpringSettings = new SpringSettings(Math.Clamp(frequency, .01f, Stop.Frequency), 1);
                    handles.Add(simulation.Solver.Add(a, b, servo));
                }
            }
        }

        var lowerAngle = joint.AngularLower;
        var upperAngle = joint.AngularUpper;
        var spring = joint.Type == 0 ? Vector3.Max(joint.AngularSpring, Vector3.Zero) : Vector3.Zero;
        bool active = false;
        for (int i = 0; i < 3; i++)
        {
            // Generic6Dof normalizes both endpoints before comparing them. A wrapped
            // lower endpoint greater than the upper endpoint disables that axis.
            lowerAngle[i] = NormalizeAngle(lowerAngle[i]);
            upperAngle[i] = NormalizeAngle(upperAngle[i]);
            if (useSpringMotors && joint.AngularSpring[i] != 0 && lowerAngle[i] != upperAngle[i])
            {
                lowerAngle[i] = 1;
                upperAngle[i] = -1;
                spring[i] = 0;
            }
            if (lowerAngle[i] == upperAngle[i]) spring[i] = 0;
            if (lowerAngle[i] == -MathF.PI && upperAngle[i] == MathF.PI)
            {
                // Every Euler angle is legal, including motion across the branch cut.
                lowerAngle[i] = 1;
                upperAngle[i] = -1;
            }
            active |= lowerAngle[i] <= upperAngle[i] || spring[i] > 0;
        }
        if (active)
        {
            handles.Add(simulation.Solver.Add(a, b, new PmxEulerConstraint(
                Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(frameA)),
                Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(frameB)), lowerAngle, upperAngle, spring)));
        }
    }

    private static bool UsesSpringMotors(PhysicsJointDefinition joint)
    {
        if (joint.Type != 0) return false;
        for (int axis = 0; axis < 3; axis++)
        {
            float stiffness = joint.LinearSpring[axis];
            float lower = joint.LinearLower[axis], upper = joint.LinearUpper[axis];
            if ((stiffness < 0 && lower != upper) || (stiffness > 0 && lower < upper)) return true;

            stiffness = joint.AngularSpring[axis];
            if (stiffness == 0) continue;
            lower = NormalizeAngle(joint.AngularLower[axis]);
            upper = NormalizeAngle(joint.AngularUpper[axis]);
            // Generic6Dof tests the principal Euler angle against these endpoints. No
            // measured angle can violate a full turn. Keep its positive-only drive free.
            bool finiteArc = lower < upper && (lower != -MathF.PI || upper != MathF.PI);
            if ((stiffness < 0 && lower != upper) || (stiffness > 0 && finiteArc)) return true;
        }
        return false;
    }

    private static float NormalizeAngle(float value)
    {
        float wrapped = value % MathF.Tau;
        if (wrapped < -MathF.PI) return wrapped + MathF.Tau;
        if (wrapped > MathF.PI) return wrapped - MathF.Tau;
        return wrapped;
    }
}
