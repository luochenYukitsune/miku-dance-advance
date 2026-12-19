// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Yukiori.Formats.Interchange;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class InterchangeRetargetingTests
{
    private const float Tolerance = 1e-6f;

    [Fact]
    public void GltfToMmdQuaternionMatchesIndependentHandCalculatedExpectations()
    {
        var transform = CoordinateSystemTransform.CreateGltfToMmd();
        float halfSqrt2 = MathF.Sqrt(2f) * 0.5f;

        // 1) +90 deg around +X in RH: (sqrt(2)/2, 0, 0, sqrt(2)/2)
        //    Under C = diag(+1, +1, -1), q' = (-x, -y, +z, +w) = (-sqrt(2)/2, 0, 0, sqrt(2)/2).
        var rotX90Gltf = new Quaternion(halfSqrt2, 0f, 0f, halfSqrt2);
        var rotX90ExpectedMmd = new Quaternion(-halfSqrt2, 0f, 0f, halfSqrt2);
        Quaternion rotX90Actual = transform.TransformRotation(rotX90Gltf);
        AssertQuaternionExactSignClose(rotX90ExpectedMmd, rotX90Actual, Tolerance);
        // Independent vector check: RH rotates +Y to +Z; mirrored to MMD, +Y must rotate to -Z.
        AssertVectorClose(new Vector3(0f, 0f, -1f), Vector3.Transform(Vector3.UnitY, rotX90Actual), Tolerance);

        // 2) +90 deg around +Y in RH: (0, sqrt(2)/2, 0, sqrt(2)/2) -> (0, -sqrt(2)/2, 0, sqrt(2)/2).
        var rotY90Gltf = new Quaternion(0f, halfSqrt2, 0f, halfSqrt2);
        var rotY90ExpectedMmd = new Quaternion(0f, -halfSqrt2, 0f, halfSqrt2);
        Quaternion rotY90Actual = transform.TransformRotation(rotY90Gltf);
        AssertQuaternionExactSignClose(rotY90ExpectedMmd, rotY90Actual, Tolerance);
        // RH rotates +Z to +X; mirrored to MMD, -Z must rotate to +X.
        AssertVectorClose(Vector3.UnitX, Vector3.Transform(-Vector3.UnitZ, rotY90Actual), Tolerance);

        // 3) +90 deg around +Z in RH: (0, 0, sqrt(2)/2, sqrt(2)/2) -> unchanged (0, 0, sqrt(2)/2, sqrt(2)/2).
        var rotZ90Gltf = new Quaternion(0f, 0f, halfSqrt2, halfSqrt2);
        var rotZ90ExpectedMmd = new Quaternion(0f, 0f, halfSqrt2, halfSqrt2);
        Quaternion rotZ90Actual = transform.TransformRotation(rotZ90Gltf);
        AssertQuaternionExactSignClose(rotZ90ExpectedMmd, rotZ90Actual, Tolerance);
        AssertVectorClose(Vector3.UnitY, Vector3.Transform(Vector3.UnitX, rotZ90Actual), Tolerance);

        // 4) Non-axial +60 deg around unit axis (1/3, 2/3, 2/3):
        //    sin(30 deg) = 0.5, cos(30 deg) = sqrt(3)/2 => (1/6, 2/6, 2/6, sqrt(3)/2).
        //    Independent hand-calculated Mirror-Z result: (-1/6, -2/6, +2/6, sqrt(3)/2).
        float cos30 = MathF.Sqrt(3f) * 0.5f;
        var obliqueGltf = new Quaternion(1f / 6f, 2f / 6f, 2f / 6f, cos30);
        var obliqueExpectedMmd = new Quaternion(-1f / 6f, -2f / 6f, 2f / 6f, cos30);
        Quaternion obliqueActual = transform.TransformRotation(obliqueGltf);
        AssertQuaternionExactSignClose(obliqueExpectedMmd, obliqueActual, Tolerance);

        // Independent similarity verification: C * R_gltf(v) == R_mmd(C * v) for arbitrary vector v.
        var probe = new Vector3(1.5f, -2.25f, 3.75f);
        Vector3 rotatedInGltf = Vector3.Transform(probe, obliqueGltf);
        Vector3 expectedInMmd = new(rotatedInGltf.X, rotatedInGltf.Y, -rotatedInGltf.Z);
        Vector3 actualInMmd = Vector3.Transform(new Vector3(probe.X, probe.Y, -probe.Z), obliqueActual);
        AssertVectorClose(expectedInMmd, actualInMmd, Tolerance);
    }

    [Fact]
    public void Vrm0ToMmdAndGltfToVrm0QuaternionsMatchHandCalculatedExpectations()
    {
        float cos30 = MathF.Sqrt(3f) * 0.5f;
        var qSource = new Quaternion(1f / 6f, 2f / 6f, 2f / 6f, cos30);

        // VRM 0.x -> MMD is Mirror-X: C = diag(-1, +1, +1) => q' = (+x, -y, -z, +w).
        var vrm0ToMmd = CoordinateSystemTransform.CreateVrm0ToMmd();
        Assert.True(vrm0ToMmd.FlipsHandedness);
        Assert.True(vrm0ToMmd.FlipsTriangleWinding);
        Quaternion actualMmd = vrm0ToMmd.TransformRotation(qSource);
        AssertQuaternionExactSignClose(new Quaternion(1f / 6f, -2f / 6f, -2f / 6f, cos30), actualMmd, Tolerance);

        var probe = new Vector3(-0.75f, 1.25f, 2.5f);
        Vector3 rotatedVrm0 = Vector3.Transform(probe, qSource);
        AssertVectorClose(
            new Vector3(-rotatedVrm0.X, rotatedVrm0.Y, rotatedVrm0.Z),
            Vector3.Transform(new Vector3(-probe.X, probe.Y, probe.Z), actualMmd),
            Tolerance);

        // glTF 2.0 -> VRM 0.x is a proper 180 deg Y rotation: C = diag(-1, +1, -1), det = +1, no winding flip.
        // q' = (-x, +y, -z, +w).
        var gltfToVrm0 = CoordinateSystemTransform.Create(
            CoordinateSystemConvention.GltfRightHandedYUp,
            CoordinateSystemConvention.Vrm0RightHandedYUp,
            unitScale: 1f);
        Assert.False(gltfToVrm0.FlipsHandedness);
        Assert.False(gltfToVrm0.FlipsTriangleWinding);
        Quaternion actualVrm0 = gltfToVrm0.TransformRotation(qSource);
        AssertQuaternionExactSignClose(new Quaternion(-1f / 6f, 2f / 6f, -2f / 6f, cos30), actualVrm0, Tolerance);
        Assert.Equal((0, 1, 2), gltfToVrm0.TransformTriangleIndices(0, 1, 2));
    }

    [Fact]
    public void CoordinateTransformIsGroupHomomorphismForQuaternionComposition()
    {
        var transform = CoordinateSystemTransform.CreateGltfToMmd();
        Quaternion q1 = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1f, -2f, 0.5f)), 0.85f);
        Quaternion q2 = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(-0.3f, 0.7f, 1.4f)), -1.15f);

        Quaternion transformedProduct = transform.TransformRotation(q2 * q1);
        Quaternion productOfTransformed = transform.TransformRotation(q2) * transform.TransformRotation(q1);
        AssertQuaternionExactSignClose(transformedProduct, productOfTransformed, Tolerance);
    }

    [Theory]
    [InlineData(CoordinateSystemConvention.GltfRightHandedYUp, CoordinateSystemConvention.MmdLeftHandedYUp, 12.5f)]
    [InlineData(CoordinateSystemConvention.Vrm0RightHandedYUp, CoordinateSystemConvention.MmdLeftHandedYUp, 12.5f)]
    [InlineData(CoordinateSystemConvention.GltfRightHandedYUp, CoordinateSystemConvention.MmdLeftHandedYUp, 3.7f)]
    [InlineData(CoordinateSystemConvention.GltfRightHandedYUp, CoordinateSystemConvention.Vrm0RightHandedYUp, 1.0f)]
    [InlineData(CoordinateSystemConvention.UnityLeftHandedYUp, CoordinateSystemConvention.MmdLeftHandedYUp, 10.0f)]
    [InlineData(CoordinateSystemConvention.GltfRightHandedYUp, CoordinateSystemConvention.UnityLeftHandedYUp, 1.0f)]
    public void DoubleRoundTripPreservesPositionsNormalsTangentsRotationsMatricesAndWindingWithin1e6(
        CoordinateSystemConvention source,
        CoordinateSystemConvention target,
        float scale)
    {
        var forward = CoordinateSystemTransform.Create(source, target, scale);
        var backward = forward.Inverse();

        Vector3 position = new(1.2345f, -2.5678f, 3.8912f);
        Vector3 normal = Vector3.Normalize(new Vector3(0.3f, -0.7f, 0.65f));
        Vector4 tangent = new(Vector3.Normalize(new Vector3(-0.65f, 0.2f, 0.5f)), -1f);
        Quaternion rotation = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(0.4f, -0.8f, 0.5f)), 1.234f);
        Matrix4x4 matrix = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);
        int[] indices = [0, 1, 2, 2, 3, 0];

        Vector3 p = position;
        Vector3 n = normal;
        Vector4 t = tangent;
        Quaternion q = rotation;
        Matrix4x4 m = matrix;
        int[] idx = (int[])indices.Clone();

        // Execute TWO full round-trips (src -> tgt -> src -> tgt -> src).
        for (int cycle = 0; cycle < 2; cycle++)
        {
            p = backward.TransformPosition(forward.TransformPosition(p));
            n = backward.TransformNormal(forward.TransformNormal(n));
            t = backward.TransformTangent(forward.TransformTangent(t));
            q = backward.TransformRotation(forward.TransformRotation(q));
            m = backward.TransformMatrix(forward.TransformMatrix(m));
            forward.TransformTriangleIndicesInPlace(idx);
            backward.TransformTriangleIndicesInPlace(idx);
        }

        AssertFinite(p);
        AssertFinite(n);
        AssertFinite(t);
        AssertFinite(q);
        AssertFinite(m);

        AssertVectorClose(position, p, Tolerance);
        AssertVectorClose(normal, n, Tolerance);
        AssertVectorClose(new Vector3(tangent.X, tangent.Y, tangent.Z), new Vector3(t.X, t.Y, t.Z), Tolerance);
        Assert.Equal(tangent.W, t.W);
        AssertQuaternionExactSignClose(rotation, q, Tolerance);
        AssertMatrixClose(matrix, m, Tolerance);
        Assert.Equal(indices, idx);
    }

    [Fact]
    public void TriangleWindingFlipPreservesOutwardGeometricNormalAcrossHandednessChange()
    {
        var gltfToMmd = CoordinateSystemTransform.CreateGltfToMmd();
        Vector3 v0 = new(0f, 0f, 0f);
        Vector3 v1 = new(1f, 0f, 0f);
        Vector3 v2 = new(0f, 1f, 0.5f);

        // In RH glTF, CCW (0, 1, 2) outward normal is normalize((v1 - v0) x (v2 - v0)).
        Vector3 rhOutwardNormal = Vector3.Normalize(Vector3.Cross(v1 - v0, v2 - v0));

        Vector3[] mmdVerts =
        [
            gltfToMmd.TransformPosition(v0),
            gltfToMmd.TransformPosition(v1),
            gltfToMmd.TransformPosition(v2),
        ];
        Vector3 expectedMmdNormal = gltfToMmd.TransformNormal(rhOutwardNormal);

        int[] flipped = new int[3];
        gltfToMmd.TransformTriangleIndices([0, 1, 2], flipped);
        Assert.Equal([0, 2, 1], flipped);

        // After flipping (0, 1, 2) -> (0, 2, 1), algebraic cross product in target space matches transformed outward normal.
        Vector3 a = mmdVerts[flipped[0]];
        Vector3 b = mmdVerts[flipped[1]];
        Vector3 c = mmdVerts[flipped[2]];
        Vector3 recomputedOutward = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        Assert.True(Vector3.Dot(recomputedOutward, expectedMmdNormal) > 0.999999f);
        AssertVectorClose(expectedMmdNormal, recomputedOutward, Tolerance);
    }

    [Fact]
    public void BindPoseRetargetingTPoseToAPoseMatchesIndependentHandCalculatedQuaternions()
    {
        const float dropDeg = 35f;
        float dropRad = dropDeg * (MathF.PI / 180f);
        float halfDrop = dropRad * 0.5f;

        SkeletonBindPose vrmTPose = SkeletonBindPose.CreateTPose();
        SkeletonBindPose mmdAPose = SkeletonBindPose.CreateAPose(armDropDegrees: dropDeg);

        // 1) Holding T-Pose on VRM (Identity rotations) must lift MMD A-Pose arms UP by +35 deg (left) / -35 deg (right)
        //    while keeping the straight elbow at Identity (no double-lift).
        var holdTPose = new Dictionary<HumanoidBoneId, Quaternion>
        {
            [HumanoidBoneId.LeftShoulder] = Quaternion.Identity,
            [HumanoidBoneId.LeftUpperArm] = Quaternion.Identity,
            [HumanoidBoneId.LeftLowerArm] = Quaternion.Identity,
            [HumanoidBoneId.RightUpperArm] = Quaternion.Identity,
            [HumanoidBoneId.RightLowerArm] = Quaternion.Identity,
        };
        var toMmdHold = BindPoseNormalizer.RetargetPose(holdTPose, vrmTPose, mmdAPose);

        var expectedLeftLift = new Quaternion(0f, 0f, MathF.Sin(halfDrop), MathF.Cos(halfDrop));
        var expectedRightLift = new Quaternion(0f, 0f, -MathF.Sin(halfDrop), MathF.Cos(halfDrop));
        AssertQuaternionRotationClose(expectedLeftLift, toMmdHold[HumanoidBoneId.LeftUpperArm], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, toMmdHold[HumanoidBoneId.LeftLowerArm], Tolerance);
        AssertQuaternionRotationClose(expectedRightLift, toMmdHold[HumanoidBoneId.RightUpperArm], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, toMmdHold[HumanoidBoneId.RightLowerArm], Tolerance);

        // 2) VRM lowering arms into the exact same 35 deg A-Pose must produce Identity on MMD A-Pose arms.
        var vrmMatchingAPose = new Dictionary<HumanoidBoneId, Quaternion>
        {
            [HumanoidBoneId.LeftUpperArm] = new Quaternion(0f, 0f, -MathF.Sin(halfDrop), MathF.Cos(halfDrop)),
            [HumanoidBoneId.LeftLowerArm] = Quaternion.Identity,
            [HumanoidBoneId.RightUpperArm] = new Quaternion(0f, 0f, MathF.Sin(halfDrop), MathF.Cos(halfDrop)),
            [HumanoidBoneId.RightLowerArm] = Quaternion.Identity,
        };
        var toMmdRest = BindPoseNormalizer.RetargetPose(vrmMatchingAPose, vrmTPose, mmdAPose);
        AssertQuaternionRotationClose(Quaternion.Identity, toMmdRest[HumanoidBoneId.LeftUpperArm], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, toMmdRest[HumanoidBoneId.LeftLowerArm], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, toMmdRest[HumanoidBoneId.RightUpperArm], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, toMmdRest[HumanoidBoneId.RightLowerArm], Tolerance);

        // 3) VRM holds left upper arm horizontal (Identity) and bends left elbow +90 deg around +Y.
        //    Independent analytical result:
        //    RotZ(-35 deg) * RotY(+90 deg) * RotZ(+35 deg) = Rot(axis = (+sin 35 deg, +cos 35 deg, 0), +90 deg)
        //    = (sin 45 deg * sin 35 deg, sin 45 deg * cos 35 deg, 0, cos 45 deg).
        float sin45 = MathF.Sqrt(2f) * 0.5f;
        var expectedElbow = new Quaternion(
            sin45 * MathF.Sin(dropRad),
            sin45 * MathF.Cos(dropRad),
            0f,
            sin45);

        var elbowBendVrm = new Dictionary<HumanoidBoneId, Quaternion>
        {
            [HumanoidBoneId.LeftUpperArm] = Quaternion.Identity,
            [HumanoidBoneId.LeftLowerArm] = new Quaternion(0f, sin45, 0f, sin45),
        };
        var elbowBendMmd = BindPoseNormalizer.RetargetPose(elbowBendVrm, vrmTPose, mmdAPose);
        AssertQuaternionRotationClose(expectedElbow, elbowBendMmd[HumanoidBoneId.LeftLowerArm], Tolerance);

        // Independent physical verification: transform MMD A-Pose forearm basis vectors by parent * local.
        Quaternion mmdForearmWorldDelta = elbowBendMmd[HumanoidBoneId.LeftUpperArm] * elbowBendMmd[HumanoidBoneId.LeftLowerArm];
        Vector3 aPoseForearmDir = new(MathF.Cos(-dropRad), MathF.Sin(-dropRad), 0f);
        Vector3 aPoseForearmUp = new(MathF.Sin(dropRad), MathF.Cos(dropRad), 0f);
        AssertVectorClose(new Vector3(0f, 0f, -1f), Vector3.Transform(aPoseForearmDir, mmdForearmWorldDelta), Tolerance);
        AssertVectorClose(Vector3.UnitY, Vector3.Transform(aPoseForearmUp, mmdForearmWorldDelta), Tolerance);

        // 4) Direct ComputeToCanonicalPoseLocalRotation, ComputeBindPoseDelta, and includeBindPoseDifferences checks.
        Quaternion leftUpperToT = BindPoseNormalizer.ComputeToCanonicalPoseLocalRotation(
            mmdAPose.GetBoneOrDefault(HumanoidBoneId.LeftUpperArm).AnatomicalBindWorldRotation,
            mmdAPose.GetParentAnatomicalBindWorldRotation(HumanoidBoneId.LeftUpperArm));
        Quaternion leftLowerToT = BindPoseNormalizer.ComputeToCanonicalPoseLocalRotation(
            mmdAPose.GetBoneOrDefault(HumanoidBoneId.LeftLowerArm).AnatomicalBindWorldRotation,
            mmdAPose.GetParentAnatomicalBindWorldRotation(HumanoidBoneId.LeftLowerArm));
        AssertQuaternionRotationClose(expectedLeftLift, leftUpperToT, Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, leftLowerToT, Tolerance);

        Quaternion delta = BindPoseNormalizer.ComputeBindPoseDelta(
            Quaternion.Identity,
            mmdAPose.GetBoneOrDefault(HumanoidBoneId.LeftUpperArm).AnatomicalBindWorldRotation);
        AssertQuaternionRotationClose(expectedLeftLift, delta, Tolerance);

        // Sparse input with includeBindPoseDifferences=true must still emit arm lift rotations for unkeyed arms.
        var sparseRetargeted = BindPoseNormalizer.RetargetPose(
            new Dictionary<HumanoidBoneId, Quaternion> { [HumanoidBoneId.Head] = Quaternion.Identity },
            vrmTPose,
            mmdAPose,
            includeBindPoseDifferences: true);
        AssertQuaternionRotationClose(expectedLeftLift, sparseRetargeted[HumanoidBoneId.LeftUpperArm], Tolerance);
        AssertQuaternionRotationClose(expectedRightLift, sparseRetargeted[HumanoidBoneId.RightUpperArm], Tolerance);
    }

    [Fact]
    public void BindPoseDoubleRoundTripWithCoordinateTransformAndLocalFramesStaysWithin1e6()
    {
        var gltfToMmd = CoordinateSystemTransform.CreateGltfToMmd();
        var mmdToGltf = gltfToMmd.Inverse();

        // Source skeleton in glTF space with non-identity local joint rest frames and slight A-Pose (15 deg).
        var customSource = SkeletonBindPose.CreateCustom([
            new BoneBindPose(
                HumanoidBoneId.Hips,
                null,
                Quaternion.Identity,
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.25f)),
            new BoneBindPose(
                HumanoidBoneId.Spine,
                HumanoidBoneId.Hips,
                Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.1f),
                Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1f, 2f, 0f)), 0.35f)),
            new BoneBindPose(
                HumanoidBoneId.LeftUpperArm,
                HumanoidBoneId.Spine,
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -15f * MathF.PI / 180f),
                Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(0.2f, 1f, -0.3f)), -0.5f)),
            new BoneBindPose(
                HumanoidBoneId.LeftLowerArm,
                HumanoidBoneId.LeftUpperArm,
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -15f * MathF.PI / 180f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.4f)),
        ]);

        // Target MMD skeleton with 40 deg A-Pose and world-aligned rest frames.
        var mmdTarget = SkeletonBindPose.CreateAPose(armDropDegrees: 40f, legSpreadDegrees: 4f);

        IReadOnlyDictionary<HumanoidBoneId, Quaternion> originalPose = new Dictionary<HumanoidBoneId, Quaternion>
        {
            [HumanoidBoneId.Hips] = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(0.1f, 1f, 0.2f)), 0.45f),
            [HumanoidBoneId.Spine] = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1f, -0.3f, 0.4f)), -0.32f),
            [HumanoidBoneId.LeftUpperArm] = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(0.5f, 0.8f, -0.3f)), 1.05f),
            [HumanoidBoneId.LeftLowerArm] = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(-0.2f, 0.9f, 0.4f)), 1.35f),
        };

        IReadOnlyDictionary<HumanoidBoneId, Quaternion> current = originalPose;
        for (int cycle = 0; cycle < 2; cycle++)
        {
            var inMmd = BindPoseNormalizer.RetargetPose(current, customSource, mmdTarget, gltfToMmd);
            current = BindPoseNormalizer.RetargetPose(inMmd, mmdTarget, customSource, mmdToGltf);
        }

        foreach (var (boneId, expected) in originalPose)
        {
            Quaternion actual = current[boneId];
            AssertFinite(actual);
            AssertQuaternionRotationClose(expected, actual, Tolerance);
        }

        // Verify root translation round-trip across differing character heights and units (0.90 m <-> 13.5 MMD units).
        Vector3 rootDelta = new(0.18f, -0.04f, 0.32f);
        Vector3 t = rootDelta;
        for (int cycle = 0; cycle < 2; cycle++)
        {
            Vector3 inMmdRoot = BindPoseNormalizer.RetargetRootTranslation(t, sourceHipsHeight: 0.90f, targetHipsHeight: 13.5f, gltfToMmd);
            t = BindPoseNormalizer.RetargetRootTranslation(inMmdRoot, sourceHipsHeight: 13.5f, targetHipsHeight: 0.90f, mmdToGltf);
        }

        AssertFinite(t);
        AssertVectorClose(rootDelta, t, Tolerance);
    }

    [Fact]
    public void CreateFromBonePositionsRecoversAPoseOrientationsAndShortestArcHandles180Degrees()
    {
        const float dropDeg = 35f;
        const float spreadDeg = 5f;
        float dropRad = dropDeg * (MathF.PI / 180f);
        float spreadRad = spreadDeg * (MathF.PI / 180f);

        Vector3 leftArmDir = new(MathF.Cos(-dropRad), MathF.Sin(-dropRad), 0f);
        Vector3 rightArmDir = new(-MathF.Cos(dropRad), -MathF.Sin(dropRad), 0f);
        Vector3 leftLegDir = new(MathF.Sin(spreadRad), -MathF.Cos(spreadRad), 0f);
        Vector3 rightLegDir = new(-MathF.Sin(spreadRad), -MathF.Cos(spreadRad), 0f);

        var positions = new Dictionary<HumanoidBoneId, Vector3>
        {
            [HumanoidBoneId.Hips] = new(0f, 10f, 0f),
            [HumanoidBoneId.Spine] = new(0f, 11f, 0f),
            [HumanoidBoneId.Chest] = new(0f, 13f, 0f),
            [HumanoidBoneId.Neck] = new(0f, 15f, 0f),
            [HumanoidBoneId.Head] = new(0f, 16.5f, 0f),

            [HumanoidBoneId.LeftUpperArm] = new(1.5f, 14.5f, 0f),
            [HumanoidBoneId.LeftLowerArm] = new Vector3(1.5f, 14.5f, 0f) + leftArmDir * 2.5f,
            [HumanoidBoneId.LeftHand] = new Vector3(1.5f, 14.5f, 0f) + leftArmDir * 5.0f,

            [HumanoidBoneId.RightUpperArm] = new(-1.5f, 14.5f, 0f),
            [HumanoidBoneId.RightLowerArm] = new Vector3(-1.5f, 14.5f, 0f) + rightArmDir * 2.5f,
            [HumanoidBoneId.RightHand] = new Vector3(-1.5f, 14.5f, 0f) + rightArmDir * 5.0f,

            [HumanoidBoneId.LeftUpperLeg] = new(1.0f, 9.5f, 0f),
            [HumanoidBoneId.LeftLowerLeg] = new Vector3(1.0f, 9.5f, 0f) + leftLegDir * 4.5f,
            [HumanoidBoneId.LeftFoot] = new Vector3(1.0f, 9.5f, 0f) + leftLegDir * 9.0f,

            [HumanoidBoneId.RightUpperLeg] = new(-1.0f, 9.5f, 0f),
            [HumanoidBoneId.RightLowerLeg] = new Vector3(-1.0f, 9.5f, 0f) + rightLegDir * 4.5f,
            [HumanoidBoneId.RightFoot] = new Vector3(-1.0f, 9.5f, 0f) + rightLegDir * 9.0f,
        };

        var estimated = SkeletonBindPose.CreateFromBonePositions(positions);
        var preset = SkeletonBindPose.CreateAPose(dropDeg, spreadDeg);

        foreach (HumanoidBoneId id in new[]
        {
            HumanoidBoneId.Spine, HumanoidBoneId.LeftUpperArm, HumanoidBoneId.LeftLowerArm, HumanoidBoneId.LeftHand,
            HumanoidBoneId.RightUpperArm, HumanoidBoneId.RightLowerArm, HumanoidBoneId.RightHand,
            HumanoidBoneId.LeftUpperLeg, HumanoidBoneId.LeftLowerLeg, HumanoidBoneId.RightUpperLeg, HumanoidBoneId.RightLowerLeg,
        })
        {
            AssertQuaternionRotationClose(
                preset.GetBoneOrDefault(id).AnatomicalBindWorldRotation,
                estimated.GetBoneOrDefault(id).AnatomicalBindWorldRotation,
                Tolerance);
        }

        // Verify shortest-arc on parallel (0 deg) and antiparallel (180 deg) vectors emits finite unit quaternions.
        Quaternion parallel = BindPoseNormalizer.CreateShortestArcRotation(Vector3.UnitX, new Vector3(3f, 0f, 0f));
        AssertQuaternionExactSignClose(Quaternion.Identity, parallel, Tolerance);

        foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new Vector3(1f, 2f, -3f)) })
        {
            Quaternion flip180 = BindPoseNormalizer.CreateShortestArcRotation(axis, -axis);
            AssertFinite(flip180);
            Assert.True(MathF.Abs(flip180.Length() - 1f) < Tolerance);
            AssertVectorClose(-axis, Vector3.Transform(axis, flip180), Tolerance);
        }
    }

    [Fact]
    public void HumanoidBoneRetargetMapCoversAll55StandardBonesBidirectionallyAndHandlesVrmVersions()
    {
        var map = HumanoidBoneRetargetMap.Default;
        var allIds = Enum.GetValues<HumanoidBoneId>();
        Assert.Equal(55, allIds.Length);
        Assert.Equal(55, map.Descriptors.Count);

        foreach (HumanoidBoneId id in allIds)
        {
            string vrm1 = map.ToVrmName(id, HumanoidNamingStandard.Vrm1);
            string vrm0 = map.ToVrmName(id, HumanoidNamingStandard.Vrm0);
            string mmdJp = map.ToMmdJapaneseName(id);
            string mmdEn = map.ToMmdEnglishName(id);

            Assert.True(map.TryFromVrmName(vrm1, out var fromVrm1, HumanoidNamingStandard.Vrm1));
            Assert.Equal(id, fromVrm1);

            Assert.True(map.TryFromVrmName(vrm0, out var fromVrm0, HumanoidNamingStandard.Vrm0));
            Assert.Equal(id, fromVrm0);

            Assert.True(map.TryFromMmdName(mmdJp, out var fromMmdJp));
            Assert.Equal(id, fromMmdJp);

            Assert.True(map.TryFromMmdName(mmdEn, out var fromMmdEn));
            Assert.Equal(id, fromMmdEn);
        }

        // Verify VRM 0.x vs VRM 1.0 thumb distinction.
        Assert.True(map.TryFromVrmName("leftThumbProximal", out var vrm1Thumb, HumanoidNamingStandard.Vrm1));
        Assert.Equal(HumanoidBoneId.LeftThumbProximal, vrm1Thumb);
        Assert.True(map.TryFromVrmName("leftThumbProximal", out var vrm0Thumb, HumanoidNamingStandard.Vrm0));
        Assert.Equal(HumanoidBoneId.LeftThumbMetacarpal, vrm0Thumb);
        Assert.True(map.TryFromVrmName("leftThumbIntermediate", out var vrm0ThumbMid, HumanoidNamingStandard.Vrm0));
        Assert.Equal(HumanoidBoneId.LeftThumbProximal, vrm0ThumbMid);

        // Verify fullwidth/halfwidth and ASCII case normalization.
        Assert.True(map.TryFromMmdName("左人指1", out var halfwidthIndex));
        Assert.Equal(HumanoidBoneId.LeftIndexProximal, halfwidthIndex);
        Assert.True(map.TryFromMmdName("  UPPER   BODY2  ", out var spacedChest));
        Assert.Equal(HumanoidBoneId.Chest, spacedChest);
    }

    [Fact]
    public void MultiCharacterRetargetMappingSucceedsAcrossVrm1Vrm0MmdJapaneseAndMmdEnglish()
    {
        var map = HumanoidBoneRetargetMap.Default;

        // Character A: Full 55-bone VRM 1.0 skeleton.
        var vrm1Bones = map.Descriptors
            .Select((d, i) => new SkeletonBoneEntry(i, d.Vrm1Name))
            .ToArray();

        // Character B: Full 55-bone Japanese PMX model with extra semi-standard bones (腰, センター, 全ての親).
        var pmxBonesList = new List<PmxBone>
        {
            CreatePmxBone("全ての親", "mother"),
            CreatePmxBone("センター", "center"),
            CreatePmxBone("腰", "waist"),
        };
        pmxBonesList.AddRange(map.Descriptors.Select(d => CreatePmxBone(d.MmdJapaneseName, d.MmdEnglishName)));

        // Character C: English-only MMD skeleton (Japanese Name empty, EnglishName populated).
        var mmdEnBones = map.Descriptors
            .Select((d, i) => new SkeletonBoneEntry(i, d.MmdEnglishName))
            .ToArray();

        // Character D: VRM 0.x skeleton.
        var vrm0Bones = map.Descriptors
            .Select((d, i) => new SkeletonBoneEntry(i, d.Vrm0Name))
            .ToArray();

        var vrm1Mapped = map.MapVrmSkeleton(vrm1Bones, HumanoidNamingStandard.Vrm1);
        var pmxMapped = map.MapMmdSkeleton(pmxBonesList);
        var mmdEnMapped = map.MapMmdSkeleton(mmdEnBones);
        var vrm0Mapped = map.MapVrmSkeleton(vrm0Bones, HumanoidNamingStandard.Vrm0);

        Assert.True(vrm1Mapped.IsCompleteForRequiredBones);
        Assert.True(pmxMapped.IsCompleteForRequiredBones);
        Assert.True(mmdEnMapped.IsCompleteForRequiredBones);
        Assert.True(vrm0Mapped.IsCompleteForRequiredBones);
        Assert.Equal(55, vrm1Mapped.MappedBones.Count);
        Assert.Equal(55, pmxMapped.MappedBones.Count);
        Assert.Equal(55, mmdEnMapped.MappedBones.Count);
        Assert.Equal(55, vrm0Mapped.MappedBones.Count);

        // Priority check: canonical 下半身 beats aliases 腰 / センター with zero ambiguity.
        Assert.Equal("下半身", pmxMapped.MappedBones[HumanoidBoneId.Hips].MatchedName);
        Assert.False(pmxMapped.MappedBones[HumanoidBoneId.Hips].MatchedViaAlias);
        Assert.Empty(pmxMapped.AmbiguousBones);

        // Build cross-character plans across all pairings.
        var planVrm1ToPmx = HumanoidBoneRetargetMap.BuildRetargetPlan(vrm1Mapped, pmxMapped);
        var planPmxToMmdEn = HumanoidBoneRetargetMap.BuildRetargetPlan(pmxMapped, mmdEnMapped);
        var planVrm0ToPmx = HumanoidBoneRetargetMap.BuildRetargetPlan(vrm0Mapped, pmxMapped);

        Assert.False(planVrm1ToPmx.HasBlockingDiagnostics);
        Assert.False(planPmxToMmdEn.HasBlockingDiagnostics);
        Assert.False(planVrm0ToPmx.HasBlockingDiagnostics);
        Assert.Equal(55, planVrm1ToPmx.Pairs.Count);
        Assert.Equal(55, planPmxToMmdEn.Pairs.Count);
        Assert.Equal(55, planVrm0ToPmx.Pairs.Count);
    }

    [Fact]
    public void SkeletonMappingReportsExplicitMissingAmbiguousDuplicateAndContradictoryDiagnostics()
    {
        var map = HumanoidBoneRetargetMap.Default;

        // Skeleton intentionally omits required Head and LeftHand, duplicates LeftUpperArm (both JP and EN on distinct bones),
        // includes contradictory JP/EN names on RightHand, includes an empty bone name, and relies on alias 腰 for Hips.
        var brokenMmd = new SkeletonBoneEntry[]
        {
            new(0, "腰", "waist"),               // Alias fallback for Hips
            new(1, "上半身", "upper body"),
            new(2, "左腕", ""),                  // Canonical LeftUpperArm #1
            new(3, "arm_L", ""),                 // Canonical LeftUpperArm #2 -> Ambiguous!
            new(4, "左ひじ", "elbow_L"),
            new(5, "右腕", "arm_R"),
            new(6, "右腕", "arm_R"),             // Duplicate exact name -> Duplicate + Ambiguous!
            new(7, "右ひじ", "elbow_R"),
            new(8, "右手首", "wrist_L"),         // Contradictory JP (RightHand) vs EN (LeftHand)
            new(9, "左足", "leg_L"),
            new(10, "左ひざ", "knee_L"),
            new(11, "左足首", "ankle_L"),
            new(12, "右足", "leg_R"),
            new(13, "右ひざ", "knee_R"),
            new(14, "右足首", "ankle_R"),
            new(15, "   ", null),                // Invalid empty bone name
        };

        var result = map.MapMmdSkeleton(brokenMmd);

        Assert.False(result.IsCompleteForRequiredBones);
        Assert.True(result.HasBlockingDiagnostics);

        // Hips resolved via alias 腰.
        Assert.True(result.MappedBones.TryGetValue(HumanoidBoneId.Hips, out var hips));
        Assert.Equal(0, hips.BoneIndex);
        Assert.True(hips.MatchedViaAlias);

        // Head, LeftHand, RightHand missing (RightHand skipped due to contradictory names).
        Assert.Contains(HumanoidBoneId.Head, result.MissingRequiredBones);
        Assert.Contains(HumanoidBoneId.LeftHand, result.MissingRequiredBones);
        Assert.Contains(HumanoidBoneId.RightHand, result.MissingRequiredBones);

        // LeftUpperArm and RightUpperArm explicitly flagged as ambiguous and NOT silently mapped.
        Assert.Contains(HumanoidBoneId.LeftUpperArm, result.AmbiguousBones);
        Assert.Contains(HumanoidBoneId.RightUpperArm, result.AmbiguousBones);
        Assert.False(result.MappedBones.ContainsKey(HumanoidBoneId.LeftUpperArm));
        Assert.False(result.MappedBones.ContainsKey(HumanoidBoneId.RightUpperArm));

        Assert.Contains(result.Diagnostics, d => d.Kind == RetargetDiagnosticKind.MissingRequiredBone && d.BoneId == HumanoidBoneId.Head && d.Severity == RetargetDiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Kind == RetargetDiagnosticKind.AmbiguousBoneMatch && d.BoneId == HumanoidBoneId.LeftUpperArm && d.InvolvedBoneIndices.SequenceEqual([2, 3]));
        Assert.Contains(result.Diagnostics, d => d.Kind == RetargetDiagnosticKind.DuplicateBoneName && d.InvolvedBoneIndices.SequenceEqual([5, 6]));
        Assert.Contains(result.Diagnostics, d => d.Kind == RetargetDiagnosticKind.ContradictoryBoneNames && d.InvolvedBoneIndices.SequenceEqual([8]));
        Assert.Contains(result.Diagnostics, d => d.Kind == RetargetDiagnosticKind.InvalidBoneName && d.InvolvedBoneIndices.SequenceEqual([15]));

        // Verify partial target (15 required bones only) vs full 55-bone source emits UnmappedSourceBone warnings, not errors.
        var minimalMmd = map.Descriptors
            .Where(d => d.IsRequired)
            .Select((d, i) => new SkeletonBoneEntry(i, d.MmdJapaneseName))
            .ToArray();
        var fullVrm = map.Descriptors
            .Select((d, i) => new SkeletonBoneEntry(i, d.Vrm1Name))
            .ToArray();

        var minimalResult = map.MapMmdSkeleton(minimalMmd);
        Assert.True(minimalResult.IsCompleteForRequiredBones);
        Assert.False(minimalResult.HasBlockingDiagnostics);
        Assert.Equal(40, minimalResult.MissingOptionalBones.Count);

        var partialPlan = HumanoidBoneRetargetMap.BuildRetargetPlan(map.MapVrmSkeleton(fullVrm), minimalResult);
        Assert.False(partialPlan.HasBlockingDiagnostics);
        Assert.Equal(15, partialPlan.Pairs.Count);
        Assert.Equal(40, partialPlan.MissingInTarget.Count);
        Assert.Contains(partialPlan.Diagnostics, d => d.Kind == RetargetDiagnosticKind.UnmappedSourceBone && d.Severity == RetargetDiagnosticSeverity.Warning);
    }

    [Fact]
    public void CustomMmdAliasesExtendMappingWithoutMutatingDefaultAndRejectCollisions()
    {
        var extended = HumanoidBoneRetargetMap.Default.WithAdditionalMmdAliases(
            new Dictionary<HumanoidBoneId, IReadOnlyList<string>>
            {
                [HumanoidBoneId.LeftUpperArm] = ["Custom_Arm_L"],
            });

        Assert.True(extended.TryFromMmdName("custom_arm_l", out var resolved));
        Assert.Equal(HumanoidBoneId.LeftUpperArm, resolved);
        Assert.False(HumanoidBoneRetargetMap.Default.TryFromMmdName("custom_arm_l", out _));

        // Alias colliding with another bone's canonical name must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            HumanoidBoneRetargetMap.Default.WithAdditionalMmdAliases(
                new Dictionary<HumanoidBoneId, IReadOnlyList<string>>
                {
                    [HumanoidBoneId.LeftUpperArm] = ["右腕"],
                }));
    }

    [Fact]
    public void NonFiniteDegenerateAndOutOfRangeInputsAreRejectedWithZeroNanOrInfLeaks()
    {
        var transform = CoordinateSystemTransform.CreateGltfToMmd();

        // Scale validation.
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateGltfToMmd(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateGltfToMmd(-12.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateGltfToMmd(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateGltfToMmd(float.PositiveInfinity));

        // Vector / Normal / Tangent / Quaternion / Matrix NaN, Inf, zero, and overflow guards.
        Assert.Throws<ArgumentException>(() => transform.TransformPosition(new Vector3(float.NaN, 0f, 0f)));
        Assert.Throws<ArgumentException>(() => transform.TransformPosition(new Vector3(0f, float.PositiveInfinity, 0f)));
        Assert.Throws<OverflowException>(() => transform.TransformPosition(new Vector3(float.MaxValue, 0f, 0f)));
        Assert.Throws<ArgumentException>(() => transform.TransformNormal(Vector3.Zero));
        Assert.Throws<ArgumentException>(() => transform.TransformNormal(new Vector3(1e-20f, 0f, 0f)));
        Assert.Throws<ArgumentException>(() => transform.TransformNormal(new Vector3(float.NegativeInfinity, 1f, 0f)));
        Assert.Throws<ArgumentException>(() => transform.TransformTangent(new Vector4(1f, 0f, 0f, float.NaN)));
        Assert.Throws<ArgumentException>(() => transform.TransformRotation(new Quaternion(0f, 0f, 0f, 0f)));
        Assert.Throws<ArgumentException>(() => transform.TransformRotation(new Quaternion(float.NaN, 0f, 0f, 1f)));
        Assert.Throws<ArgumentException>(() => transform.TransformMatrix(new Matrix4x4 { M11 = float.PositiveInfinity }));
        Assert.Throws<OverflowException>(() => transform.TransformMatrix(Matrix4x4.CreateTranslation(float.MaxValue, 0f, 0f)));

        // Triangle index validation.
        Assert.Throws<ArgumentOutOfRangeException>(() => transform.TransformTriangleIndices(-1, 0, 1));
        Assert.Throws<ArgumentException>(() => transform.TransformTriangleIndicesInPlace(new int[4]));

        // BindPoseNormalizer validation.
        Assert.Throws<ArgumentOutOfRangeException>(() => SkeletonBindPose.CreateAPose(armDropDegrees: 90f));
        Assert.Throws<ArgumentOutOfRangeException>(() => SkeletonBindPose.CreateAPose(armDropDegrees: float.NaN));
        Assert.Throws<ArgumentException>(() => BindPoseNormalizer.CreateShortestArcRotation(Vector3.Zero, Vector3.UnitX));
        Assert.Throws<ArgumentException>(() => BindPoseNormalizer.CreateShortestArcRotation(Vector3.UnitX, new Vector3(float.NaN, 1f, 0f)));
        Assert.Throws<ArgumentException>(() => BindPoseNormalizer.ComputeBindPoseDelta(new Quaternion(0f, 0f, 0f, 0f), Quaternion.Identity));
        Assert.Throws<ArgumentOutOfRangeException>(() => BindPoseNormalizer.RetargetRootTranslation(Vector3.UnitX, 0f, 10f));
        Assert.Throws<ArgumentOutOfRangeException>(() => BindPoseNormalizer.RetargetRootTranslation(Vector3.UnitX, 1f, float.PositiveInfinity));

        // Extreme subnormal and very large finite quaternions must normalize cleanly with 0 NaN/Inf.
        Quaternion tiny = transform.TransformRotation(new Quaternion(1e-30f, 0f, 0f, 1e-30f));
        Quaternion huge = transform.TransformRotation(new Quaternion(1e20f, 0f, 0f, 1e20f));
        AssertFinite(tiny);
        AssertFinite(huge);
        float halfSqrt2 = MathF.Sqrt(2f) * 0.5f;
        AssertQuaternionExactSignClose(new Quaternion(-halfSqrt2, 0f, 0f, halfSqrt2), tiny, Tolerance);
        AssertQuaternionExactSignClose(new Quaternion(-halfSqrt2, 0f, 0f, halfSqrt2), huge, Tolerance);
    }

    [Fact]
    public void SkeletonMappingRejectsNegativeBoneIndicesAndInterceptsDuplicatePhysicalIndices()
    {
        var map = HumanoidBoneRetargetMap.Default;

        // B1.1: Negative physical bone indices must be rejected in both VRM and MMD entry points.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            map.MapVrmSkeleton([new SkeletonBoneEntry(-1, "hips")], HumanoidNamingStandard.Vrm1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            map.MapVrmSkeleton([new SkeletonBoneEntry(-3, "hips")], HumanoidNamingStandard.Vrm0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            map.MapMmdSkeleton([new SkeletonBoneEntry(-1, "下半身", "lower body")]));

        // B1.2: Duplicate physical index on VRM skeleton (e.g. index 5 claimed by both hips and spine)
        // must emit blocking DuplicateBoneIndex Error, forbid many-to-one mapping, and fail completeness.
        var vrmWithDupIndex = map.Descriptors
            .Where(d => d.IsRequired)
            .Select((d, i) => new SkeletonBoneEntry(d.BoneId == HumanoidBoneId.Spine ? 0 : i, d.Vrm1Name))
            .ToArray();
        var vrmDupResult = map.MapVrmSkeleton(vrmWithDupIndex, HumanoidNamingStandard.Vrm1);

        Assert.True(vrmDupResult.HasBlockingDiagnostics);
        Assert.False(vrmDupResult.IsCompleteForRequiredBones);
        Assert.Contains(vrmDupResult.Diagnostics, d =>
            d.Kind == RetargetDiagnosticKind.DuplicateBoneIndex
            && d.Severity == RetargetDiagnosticSeverity.Error
            && d.InvolvedBoneIndices.SequenceEqual([0]));
        Assert.False(vrmDupResult.MappedBones.ContainsKey(HumanoidBoneId.Hips));
        Assert.False(vrmDupResult.MappedBones.ContainsKey(HumanoidBoneId.Spine));
        Assert.Equal(
            vrmDupResult.MappedBones.Count,
            vrmDupResult.MappedBones.Values.Select(v => v.BoneIndex).Distinct().Count());

        // B1.3: Duplicate physical index on MMD skeleton (even alongside all other required bones)
        // must be blocked and propagated through BuildRetargetPlan.
        var mmdWithDupIndex = map.Descriptors
            .Where(d => d.IsRequired)
            .Select((d, i) => new SkeletonBoneEntry(d.BoneId == HumanoidBoneId.Spine ? 0 : i, d.MmdJapaneseName, d.MmdEnglishName))
            .ToArray();
        var mmdDupResult = map.MapMmdSkeleton(mmdWithDupIndex);

        Assert.True(mmdDupResult.HasBlockingDiagnostics);
        Assert.False(mmdDupResult.IsCompleteForRequiredBones);
        Assert.Contains(mmdDupResult.Diagnostics, d =>
            d.Kind == RetargetDiagnosticKind.DuplicateBoneIndex
            && d.Severity == RetargetDiagnosticSeverity.Error
            && d.InvolvedBoneIndices.SequenceEqual([0]));
        Assert.False(mmdDupResult.MappedBones.ContainsKey(HumanoidBoneId.Hips));
        Assert.False(mmdDupResult.MappedBones.ContainsKey(HumanoidBoneId.Spine));
        Assert.Equal(
            mmdDupResult.MappedBones.Count,
            mmdDupResult.MappedBones.Values.Select(v => v.BoneIndex).Distinct().Count());

        var validVrm = map.MapVrmSkeleton(
            map.Descriptors.Where(d => d.IsRequired).Select((d, i) => new SkeletonBoneEntry(i, d.Vrm1Name)).ToArray());
        var plan = HumanoidBoneRetargetMap.BuildRetargetPlan(validVrm, mmdDupResult);
        Assert.True(plan.HasBlockingDiagnostics);
        Assert.Contains(plan.Diagnostics, d => d.Kind == RetargetDiagnosticKind.DuplicateBoneIndex && d.Severity == RetargetDiagnosticSeverity.Error);

        // B1.4: Duplicate physical index on non-humanoid / optional bones must still block.
        var mmdDupAux = map.Descriptors
            .Where(d => d.IsRequired)
            .Select((d, i) => new SkeletonBoneEntry(i, d.MmdJapaneseName))
            .Concat([new SkeletonBoneEntry(99, "補助A"), new SkeletonBoneEntry(99, "補助B")])
            .ToArray();
        var auxResult = map.MapMmdSkeleton(mmdDupAux);
        Assert.True(auxResult.HasBlockingDiagnostics);
        Assert.False(auxResult.IsCompleteForRequiredBones);
        Assert.Contains(auxResult.Diagnostics, d =>
            d.Kind == RetargetDiagnosticKind.DuplicateBoneIndex
            && d.Severity == RetargetDiagnosticSeverity.Error
            && d.InvolvedBoneIndices.SequenceEqual([99]));
    }

    [Fact]
    public void BindPoseValidatesBoneIdsRejectsSelfParentAndDetectsMultiHopAndMixedCycles()
    {
        Quaternion rot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f);

        // B2.1: Invalid HumanoidBoneId enum values rejected in BoneBindPose and CreateFromBonePositions.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BoneBindPose((HumanoidBoneId)999, null, rot));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BoneBindPose(HumanoidBoneId.Spine, (HumanoidBoneId)(-1), rot));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SkeletonBindPose.CreateFromBonePositions(new Dictionary<HumanoidBoneId, Vector3>
            {
                [(HumanoidBoneId)999] = Vector3.Zero,
            }));

        // B2.2: Self-parent rejected directly in BoneBindPose constructor.
        Assert.Throws<ArgumentException>(() =>
            new BoneBindPose(HumanoidBoneId.LeftUpperArm, HumanoidBoneId.LeftUpperArm, rot));

        // B2.3: Multi-hop custom cycle (2-hop and 3-hop) rejected in SkeletonBindPose.CreateCustom.
        Assert.Throws<ArgumentException>(() =>
            SkeletonBindPose.CreateCustom([
                new BoneBindPose(HumanoidBoneId.Spine, HumanoidBoneId.Head, rot),
                new BoneBindPose(HumanoidBoneId.Head, HumanoidBoneId.Spine, rot),
            ]));
        Assert.Throws<ArgumentException>(() =>
            SkeletonBindPose.CreateCustom([
                new BoneBindPose(HumanoidBoneId.Spine, HumanoidBoneId.Head, rot),
                new BoneBindPose(HumanoidBoneId.Head, HumanoidBoneId.LeftHand, rot),
                new BoneBindPose(HumanoidBoneId.LeftHand, HumanoidBoneId.Spine, rot),
            ]));

        // B2.4: Mixed custom + canonical cycles rejected (Chest is omitted and canonically parents to Spine;
        // Hips -> Head follows canonical Head -> Neck -> UpperChest -> Chest -> Spine -> Hips).
        Assert.Throws<ArgumentException>(() =>
            SkeletonBindPose.CreateCustom([
                new BoneBindPose(HumanoidBoneId.Spine, HumanoidBoneId.Chest, rot),
            ]));
        Assert.Throws<ArgumentException>(() =>
            SkeletonBindPose.CreateCustom([
                new BoneBindPose(HumanoidBoneId.Hips, HumanoidBoneId.Head, rot),
            ]));

        // Valid acyclic custom override skipping intermediate canonical bones still succeeds.
        var acyclic = SkeletonBindPose.CreateCustom([
            new BoneBindPose(HumanoidBoneId.Hips, null, Quaternion.Identity),
            new BoneBindPose(HumanoidBoneId.Head, HumanoidBoneId.Hips, rot),
        ]);
        AssertQuaternionRotationClose(Quaternion.Identity, acyclic.GetParentAnatomicalBindWorldRotation(HumanoidBoneId.Head), Tolerance);
    }

    [Fact]
    public void CoordinateTransformRejectsSubnormalScalesWhoseInverseOverflowsFloatUnitScale()
    {
        // B3: Tiny subnormal positive scales whose reciprocal overflows float.MaxValue must be rejected
        // rather than silently leaking float.PositiveInfinity via UnitScale or Inverse().
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateMmdToGltf(1e-40f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateMmdToVrm0(1e-40f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateGltfToMmd(1e-40f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateVrm0ToMmd(1e-40f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.Create(
            CoordinateSystemConvention.GltfRightHandedYUp,
            CoordinateSystemConvention.MmdLeftHandedYUp,
            1e-40f));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.CreateMmdToGltf(float.Epsilon));
        Assert.Throws<ArgumentOutOfRangeException>(() => CoordinateSystemTransform.Create(
            CoordinateSystemConvention.GltfRightHandedYUp,
            CoordinateSystemConvention.MmdLeftHandedYUp,
            float.Epsilon));

        // Valid extreme normal scales whose scale and reciprocal are both finite positive floats still work and invert cleanly.
        var tinyValid = CoordinateSystemTransform.Create(
            CoordinateSystemConvention.GltfRightHandedYUp,
            CoordinateSystemConvention.MmdLeftHandedYUp,
            1e-38f);
        Assert.True(float.IsFinite(tinyValid.UnitScale) && tinyValid.UnitScale > 0f);
        var tinyValidInv = tinyValid.Inverse();
        Assert.True(float.IsFinite(tinyValidInv.UnitScale) && tinyValidInv.UnitScale > 0f);

        var largeValid = CoordinateSystemTransform.CreateGltfToMmd(1e38f);
        Assert.True(float.IsFinite(largeValid.UnitScale) && largeValid.UnitScale > 0f);
        var largeValidInv = largeValid.Inverse();
        Assert.True(float.IsFinite(largeValidInv.UnitScale) && largeValidInv.UnitScale > 0f);
    }

    [Fact]
    public void CreateFromBonePositionsPropagatesHandAndFootOrientationsToDigitsAndToes()
    {
        const float dropDeg = 35f;
        const float spreadDeg = 5f;
        float dropRad = dropDeg * (MathF.PI / 180f);
        float spreadRad = spreadDeg * (MathF.PI / 180f);

        Vector3 leftArmDir = new(MathF.Cos(-dropRad), MathF.Sin(-dropRad), 0f);
        Vector3 rightArmDir = new(-MathF.Cos(dropRad), -MathF.Sin(dropRad), 0f);
        Vector3 leftLegDir = new(MathF.Sin(spreadRad), -MathF.Cos(spreadRad), 0f);
        Vector3 rightLegDir = new(-MathF.Sin(spreadRad), -MathF.Cos(spreadRad), 0f);

        // 17-bone skeleton omitting all fingers and toes.
        var positions = new Dictionary<HumanoidBoneId, Vector3>
        {
            [HumanoidBoneId.Hips] = new(0f, 10f, 0f),
            [HumanoidBoneId.Spine] = new(0f, 11f, 0f),
            [HumanoidBoneId.Chest] = new(0f, 13f, 0f),
            [HumanoidBoneId.Neck] = new(0f, 15f, 0f),
            [HumanoidBoneId.Head] = new(0f, 16.5f, 0f),
            [HumanoidBoneId.LeftUpperArm] = new(1.5f, 14.5f, 0f),
            [HumanoidBoneId.LeftLowerArm] = new Vector3(1.5f, 14.5f, 0f) + leftArmDir * 2.5f,
            [HumanoidBoneId.LeftHand] = new Vector3(1.5f, 14.5f, 0f) + leftArmDir * 5.0f,
            [HumanoidBoneId.RightUpperArm] = new(-1.5f, 14.5f, 0f),
            [HumanoidBoneId.RightLowerArm] = new Vector3(-1.5f, 14.5f, 0f) + rightArmDir * 2.5f,
            [HumanoidBoneId.RightHand] = new Vector3(-1.5f, 14.5f, 0f) + rightArmDir * 5.0f,
            [HumanoidBoneId.LeftUpperLeg] = new(1.0f, 9.5f, 0f),
            [HumanoidBoneId.LeftLowerLeg] = new Vector3(1.0f, 9.5f, 0f) + leftLegDir * 4.5f,
            [HumanoidBoneId.LeftFoot] = new Vector3(1.0f, 9.5f, 0f) + leftLegDir * 9.0f,
            [HumanoidBoneId.RightUpperLeg] = new(-1.0f, 9.5f, 0f),
            [HumanoidBoneId.RightLowerLeg] = new Vector3(-1.0f, 9.5f, 0f) + rightLegDir * 4.5f,
            [HumanoidBoneId.RightFoot] = new Vector3(-1.0f, 9.5f, 0f) + rightLegDir * 9.0f,
        };

        var estimated = SkeletonBindPose.CreateFromBonePositions(positions);
        var preset = SkeletonBindPose.CreateAPose(dropDeg, spreadDeg);

        // Fingers and toes absent from bindPositions must inherit hand/foot bind orientations along the hierarchy.
        foreach (HumanoidBoneId id in new[]
        {
            HumanoidBoneId.LeftThumbMetacarpal, HumanoidBoneId.LeftIndexProximal, HumanoidBoneId.LeftMiddleIntermediate, HumanoidBoneId.LeftLittleDistal,
            HumanoidBoneId.RightThumbMetacarpal, HumanoidBoneId.RightIndexProximal, HumanoidBoneId.RightRingDistal,
            HumanoidBoneId.LeftToes, HumanoidBoneId.RightToes,
        })
        {
            AssertQuaternionRotationClose(
                preset.GetBoneOrDefault(id).AnatomicalBindWorldRotation,
                estimated.GetBoneOrDefault(id).AnatomicalBindWorldRotation,
                Tolerance);
        }

        // Retargeting straight (Identity) T-Pose finger rotations onto the estimated A-Pose must remain Identity (no spurious knuckle bend).
        var retargetedFingers = BindPoseNormalizer.RetargetPose(
            new Dictionary<HumanoidBoneId, Quaternion>
            {
                [HumanoidBoneId.LeftHand] = Quaternion.Identity,
                [HumanoidBoneId.LeftIndexProximal] = Quaternion.Identity,
                [HumanoidBoneId.LeftMiddleDistal] = Quaternion.Identity,
                [HumanoidBoneId.LeftToes] = Quaternion.Identity,
            },
            SkeletonBindPose.CreateTPose(),
            estimated);

        AssertQuaternionRotationClose(Quaternion.Identity, retargetedFingers[HumanoidBoneId.LeftIndexProximal], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, retargetedFingers[HumanoidBoneId.LeftMiddleDistal], Tolerance);
        AssertQuaternionRotationClose(Quaternion.Identity, retargetedFingers[HumanoidBoneId.LeftToes], Tolerance);

        // Even when LeftMiddleProximal is explicitly supplied to orient LeftHand at a distinct wrist angle,
        // LeftMiddleProximal and its child phalanges must inherit LeftHand's derived orientation rather than Identity.
        float handDropRad = 20f * (MathF.PI / 180f);
        Vector3 handDir = new(MathF.Cos(-handDropRad), MathF.Sin(-handDropRad), 0f);
        positions[HumanoidBoneId.LeftMiddleProximal] = positions[HumanoidBoneId.LeftHand] + handDir * 0.8f;
        var estimatedWithMid = SkeletonBindPose.CreateFromBonePositions(positions);
        Quaternion expectedHandRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -handDropRad);

        AssertQuaternionRotationClose(expectedHandRot, estimatedWithMid.GetBoneOrDefault(HumanoidBoneId.LeftHand).AnatomicalBindWorldRotation, Tolerance);
        AssertQuaternionRotationClose(expectedHandRot, estimatedWithMid.GetBoneOrDefault(HumanoidBoneId.LeftMiddleProximal).AnatomicalBindWorldRotation, Tolerance);
        AssertQuaternionRotationClose(expectedHandRot, estimatedWithMid.GetBoneOrDefault(HumanoidBoneId.LeftMiddleDistal).AnatomicalBindWorldRotation, Tolerance);
    }

    [Fact]
    public void TransformTriangleIndicesPreservesDestinationOnErrorAndHandlesOverlappingSpans()
    {
        var flipTransform = CoordinateSystemTransform.CreateGltfToMmd();
        var keepTransform = CoordinateSystemTransform.Create(
            CoordinateSystemConvention.GltfRightHandedYUp,
            CoordinateSystemConvention.Vrm0RightHandedYUp);

        // P2.1: Strong exception safety — negative index in second triangle must leave destination untouched.
        int[] badSource = [0, 1, 2, 3, -1, 5];
        int[] destination = [90, 91, 92, 93, 94, 95];
        Assert.Throws<ArgumentOutOfRangeException>(() => flipTransform.TransformTriangleIndices(badSource, destination));
        Assert.Equal([90, 91, 92, 93, 94, 95], destination);

        int[] badInPlace = [0, 1, 2, 3, -1, 5];
        Assert.Throws<ArgumentOutOfRangeException>(() => flipTransform.TransformTriangleIndicesInPlace(badInPlace));
        Assert.Equal([0, 1, 2, 3, -1, 5], badInPlace);

        // P2.2: Overlapping spans with positive/negative/zero offsets (both winding-flipping and non-flipping).
        int[] bufShiftRight1 = [0, 1, 2, 3, 4, 5, 99];
        flipTransform.TransformTriangleIndices(bufShiftRight1.AsSpan(0, 6), bufShiftRight1.AsSpan(1, 6));
        Assert.Equal([0, 0, 2, 1, 3, 5, 4], bufShiftRight1);

        int[] bufShiftRight2 = [0, 1, 2, 3, 4, 5, 98, 99];
        flipTransform.TransformTriangleIndices(bufShiftRight2.AsSpan(0, 6), bufShiftRight2.AsSpan(2, 6));
        Assert.Equal([0, 1, 0, 2, 1, 3, 5, 4], bufShiftRight2);

        int[] bufShiftLeft1 = [99, 0, 1, 2, 3, 4, 5];
        flipTransform.TransformTriangleIndices(bufShiftLeft1.AsSpan(1, 6), bufShiftLeft1.AsSpan(0, 6));
        Assert.Equal([0, 2, 1, 3, 5, 4, 5], bufShiftLeft1);

        int[] bufShiftRightKeep = [0, 1, 2, 3, 4, 5, 99];
        keepTransform.TransformTriangleIndices(bufShiftRightKeep.AsSpan(0, 6), bufShiftRightKeep.AsSpan(1, 6));
        Assert.Equal([0, 0, 1, 2, 3, 4, 5], bufShiftRightKeep);

        int[] bufSameStart = [0, 1, 2, 3, 4, 5];
        flipTransform.TransformTriangleIndices(bufSameStart.AsSpan(), bufSameStart.AsSpan());
        Assert.Equal([0, 2, 1, 3, 5, 4], bufSameStart);
    }

    [Fact]
    public void AdditionalAliasesNfdNormalizationAndTangentHandednessSignAreValidated()
    {
        // P3.1: WithAdditionalMmdAliases rejects invalid enum keys and null alias lists.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            HumanoidBoneRetargetMap.Default.WithAdditionalMmdAliases(
                new Dictionary<HumanoidBoneId, IReadOnlyList<string>>
                {
                    [(HumanoidBoneId)999] = ["CustomBone"],
                }));
        Assert.Throws<ArgumentException>(() =>
            HumanoidBoneRetargetMap.Default.WithAdditionalMmdAliases(
                new Dictionary<HumanoidBoneId, IReadOnlyList<string>>
                {
                    [HumanoidBoneId.Head] = null!,
                }));

        // P3.2: NFD decomposed Japanese kana normalizes to NFC and matches canonical MMD bones.
        Assert.True(HumanoidBoneRetargetMap.Default.TryFromMmdName("左ひさ\u3099", out var nfdKnee));
        Assert.Equal(HumanoidBoneId.LeftLowerLeg, nfdKnee);
        Assert.True(HumanoidBoneRetargetMap.Default.TryFromMmdName("右ひし\u3099", out var nfdElbow));
        Assert.Equal(HumanoidBoneId.RightLowerArm, nfdElbow);

        // P3.3: TransformTangent enforces glTF W handedness sign in {-1, +1}.
        var gltfToMmd = CoordinateSystemTransform.CreateGltfToMmd();
        Assert.Throws<ArgumentException>(() => gltfToMmd.TransformTangent(new Vector4(1f, 0f, 0f, 0f)));
        Assert.Throws<ArgumentException>(() => gltfToMmd.TransformTangent(new Vector4(1f, 0f, 0f, 0.5f)));
        Assert.Throws<ArgumentException>(() => gltfToMmd.TransformTangent(new Vector4(1f, 0f, 0f, 2f)));
        Assert.Throws<ArgumentException>(() => gltfToMmd.TransformTangent(new Vector4(1f, 0f, 0f, -2f)));

        Vector4 validPos = gltfToMmd.TransformTangent(new Vector4(1f, 0f, 0f, 1f));
        Vector4 validNeg = gltfToMmd.TransformTangent(new Vector4(1f, 0f, 0f, -1f));
        Assert.Equal(-1f, validPos.W);
        Assert.Equal(1f, validNeg.W);
    }

    private static PmxBone CreatePmxBone(string name, string englishName) =>
        new()
        {
            Name = name,
            EnglishName = englishName,
            Position = Vector3.Zero,
            ParentIndex = -1,
            DeformDepth = 0,
            Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
        };

    private static void AssertFinite(Vector3 v)
    {
        Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z), $"Non-finite Vector3: {v}");
    }

    private static void AssertFinite(Vector4 v)
    {
        Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W), $"Non-finite Vector4: {v}");
    }

    private static void AssertFinite(Quaternion q)
    {
        Assert.True(float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W), $"Non-finite Quaternion: {q}");
    }

    private static void AssertFinite(Matrix4x4 m)
    {
        Assert.True(
            float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
            && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
            && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
            && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44),
            $"Non-finite Matrix4x4: {m}");
    }

    private static void AssertVectorClose(Vector3 expected, Vector3 actual, float tolerance)
    {
        AssertFinite(actual);
        Assert.True(
            MathF.Abs(expected.X - actual.X) < tolerance
            && MathF.Abs(expected.Y - actual.Y) < tolerance
            && MathF.Abs(expected.Z - actual.Z) < tolerance,
            $"Expected Vector3 {expected}, actual {actual} (tol {tolerance}).");
    }

    private static void AssertQuaternionExactSignClose(Quaternion expected, Quaternion actual, float tolerance)
    {
        AssertFinite(actual);
        Assert.True(
            MathF.Abs(expected.X - actual.X) < tolerance
            && MathF.Abs(expected.Y - actual.Y) < tolerance
            && MathF.Abs(expected.Z - actual.Z) < tolerance
            && MathF.Abs(expected.W - actual.W) < tolerance,
            $"Expected Quaternion {expected}, actual {actual} (tol {tolerance}).");
    }

    private static void AssertQuaternionRotationClose(Quaternion expected, Quaternion actual, float tolerance)
    {
        AssertFinite(actual);
        if (Quaternion.Dot(expected, actual) < 0f)
            actual = -actual;
        AssertQuaternionExactSignClose(expected, actual, tolerance);
    }

    private static void AssertMatrixClose(Matrix4x4 expected, Matrix4x4 actual, float tolerance)
    {
        AssertFinite(actual);
        float[] e =
        [
            expected.M11, expected.M12, expected.M13, expected.M14,
            expected.M21, expected.M22, expected.M23, expected.M24,
            expected.M31, expected.M32, expected.M33, expected.M34,
            expected.M41, expected.M42, expected.M43, expected.M44,
        ];
        float[] a =
        [
            actual.M11, actual.M12, actual.M13, actual.M14,
            actual.M21, actual.M22, actual.M23, actual.M24,
            actual.M31, actual.M32, actual.M33, actual.M34,
            actual.M41, actual.M42, actual.M43, actual.M44,
        ];

        for (int i = 0; i < 16; i++)
        {
            Assert.True(MathF.Abs(e[i] - a[i]) < tolerance, $"Matrix element {i}: expected {e[i]}, actual {a[i]} (tol {tolerance}).");
        }
    }
}
