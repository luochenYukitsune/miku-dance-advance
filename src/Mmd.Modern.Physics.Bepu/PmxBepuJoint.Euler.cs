using System.Numerics;
using BepuPhysics;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Mmd.Modern.Physics.Bepu;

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
    public Vector3Wide Angles, RateScale;
}

internal struct PmxEulerImpulses
{
    public Vector3Wide Stops, Springs;
}

internal sealed class PmxEulerProcessor : TwoBodyTypeProcessor<PmxEulerData, PmxEulerImpulses, PmxEulerFunctions,
    AccessOnlyAngular, AccessOnlyAngular, AccessOnlyAngularWithoutPose, AccessOnlyAngularWithoutPose>;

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
        data.RateScale.X = Vector.ConditionalSelect(pole, Vector<float>.One, cosY);
        data.RateScale.Y = Vector<float>.One;
        data.RateScale.Z = Vector.ConditionalSelect(pole, Vector<float>.Zero, cosY);
    }

    public void WarmStart(in Vector3Wide positionA, in QuaternionWide orientationA, in BodyInertiaWide inertiaA,
        in Vector3Wide positionB, in QuaternionWide orientationB, in BodyInertiaWide inertiaB,
        ref PmxEulerData data, ref PmxEulerImpulses impulses, ref BodyVelocityWide velocityA, ref BodyVelocityWide velocityB)
    {
        Measure(orientationA, orientationB, ref data);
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

    public void Solve(in Vector3Wide positionA, in QuaternionWide orientationA, in BodyInertiaWide inertiaA,
        in Vector3Wide positionB, in QuaternionWide orientationB, in BodyInertiaWide inertiaB, float dt, float inverseDt,
        ref PmxEulerData data, ref PmxEulerImpulses impulses, ref BodyVelocityWide velocityA, ref BodyVelocityWide velocityB)
    {
        SolveAxis(data.Axes.X, data.Angles.X, data.RateScale.X, data.Lower.X, data.Upper.X, data.Spring.X,
            ref impulses.Stops.X, ref impulses.Springs.X, inertiaA, inertiaB, dt, inverseDt, ref velocityA.Angular, ref velocityB.Angular);
        SolveAxis(data.Axes.Y, data.Angles.Y, data.RateScale.Y, data.Lower.Y, data.Upper.Y, data.Spring.Y,
            ref impulses.Stops.Y, ref impulses.Springs.Y, inertiaA, inertiaB, dt, inverseDt, ref velocityA.Angular, ref velocityB.Angular);
        SolveAxis(data.Axes.Z, data.Angles.Z, data.RateScale.Z, data.Lower.Z, data.Upper.Z, data.Spring.Z,
            ref impulses.Stops.Z, ref impulses.Springs.Z, inertiaA, inertiaB, dt, inverseDt, ref velocityA.Angular, ref velocityB.Angular);
    }

    private static void SolveAxis(in Vector3Wide axis, Vector<float> angle, Vector<float> scale,
        Vector<float> lower, Vector<float> upper, Vector<float> stiffness, ref Vector<float> stopImpulse,
        ref Vector<float> springImpulse, in BodyInertiaWide inertiaA, in BodyInertiaWide inertiaB,
        float dt, float inverseDt, ref Vector3Wide velocityA, ref Vector3Wide velocityB)
    {
        TwistServoFunctions.ComputeEffectiveMassContributions(inertiaA.InverseInertiaTensor, inertiaB.InverseInertiaTensor,
            axis, out var responseA, out var responseB, out var inverseMass);
        var active = Vector.GreaterThan(inverseMass, Vector<float>.Zero);
        var mass = Vector.ConditionalSelect(active, Vector<float>.One / inverseMass, Vector<float>.Zero);
        var speed = Vector3Wide.Dot(axis, velocityA - velocityB);
        var change = Vector<float>.Zero;

        if (Vector.GreaterThanAny(stiffness, Vector<float>.Zero))
        {
            // Convert authored torque/radian to angular frequency with the current generalized inertia.
            var frequency = Vector.SquareRoot(stiffness * inverseMass) / Vector.Max(scale, new Vector<float>(1e-5f));
            var spring = new SpringSettingsWide
            {
                AngularFrequency = Vector.Clamp(frequency, new Vector<float>(.01f * MathF.Tau), new Vector<float>(PmxBepuJoint.Stop.AngularFrequency)),
                TwiceDampingRatio = new Vector<float>(2)
            };
            SpringSettingsWide.ComputeSpringiness(spring, dt, out var recovery, out var massScale, out var softness);
            var next = springImpulse * (Vector<float>.One - softness) + massScale * mass * (-angle * scale * recovery - speed);
            next = Vector.ConditionalSelect(active & Vector.GreaterThan(stiffness, Vector<float>.Zero), next, Vector<float>.Zero);
            change = next - springImpulse;
            springImpulse = next;
            speed += inverseMass * change;
        }

        var limited = Vector.LessThanOrEqual(lower, upper);
        if (!Vector.EqualsAll(limited, Vector<int>.Zero))
        {
            var stop = new SpringSettingsWide
            {
                AngularFrequency = new Vector<float>(PmxBepuJoint.Stop.AngularFrequency),
                TwiceDampingRatio = new Vector<float>(PmxBepuJoint.Stop.TwiceDampingRatio)
            };
            SpringSettingsWide.ComputeSpringiness(stop, dt, out var recovery, out var massScale, out var softness);
            // Pick the equivalent angle nearest the interval's midpoint before testing both sides.
            var midpoint = (lower + upper) * .5f;
            angle += Vector.Round((midpoint - angle) / MathF.Tau) * MathF.Tau;
            var toLower = (lower - angle) * scale;
            var toUpper = (upper - angle) * scale;
            var lowerSpeed = toLower * Vector.ConditionalSelect(Vector.GreaterThan(toLower, Vector<float>.Zero), recovery, new Vector<float>(inverseDt));
            var upperSpeed = toUpper * Vector.ConditionalSelect(Vector.LessThan(toUpper, Vector<float>.Zero), recovery, new Vector<float>(inverseDt));
            // Predictive unilateral stops permit motion away from either boundary.
            var baseImpulse = stopImpulse * (Vector<float>.One - softness) - massScale * mass * speed;
            var next = Vector.Max(Vector<float>.Zero, baseImpulse + massScale * mass * lowerSpeed)
                + Vector.Min(Vector<float>.Zero, baseImpulse + massScale * mass * upperSpeed);
            next = Vector.ConditionalSelect(active & limited, next, Vector<float>.Zero);
            // Bullet 2.75 emits a bilateral row only when the locked coordinate has drifted.
            // Its angular ERP is one half per step and the row targets the projected angular speed.
            var lockError = lower - angle;
            var lockImpulse = stopImpulse + mass * (lockError * (.5f * inverseDt) - speed);
            lockImpulse = Vector.ConditionalSelect(active & ~Vector.Equals(lockError, Vector<float>.Zero), lockImpulse, Vector<float>.Zero);
            next = Vector.ConditionalSelect(Vector.Equals(lower, upper), lockImpulse, next);
            change += next - stopImpulse;
            stopImpulse = next;
        }
        TwistServoFunctions.ApplyImpulse(ref velocityA, ref velocityB, responseA, responseB, change);
    }
}
