// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

internal static class SoftBodyBoundaryGeometry
{
    internal static Vector3 ToLocal(Vector3 worldPoint, in Matrix4x4 pose)
        => Vector3.TransformNormal(worldPoint - pose.Translation, Matrix4x4.Transpose(pose));

    internal static float StageDistance(Vector3 point, float height, out Vector3 normal)
    {
        const float half = MmdBepuPhysicsBackend.FloorWidth * .5f;
        var edge = new Vector3(point.X - Math.Clamp(point.X, -half, half), point.Y - height,
            point.Z - Math.Clamp(point.Z, -half, half));
        if (edge.X == 0 && edge.Z == 0)
        {
            normal = Vector3.UnitY;
            return edge.Y;
        }
        // Outside the footprint the authored margin wraps the finite perimeter.
        return Radial(edge, out normal);
    }

    // Raw PMX dimensions and a rigid-local point. The closest surface point is point - normal * distance.
    internal static float SignedDistance(PhysicsShapeKind shape, Vector3 size, Vector3 localPoint, out Vector3 localNormal)
    {
        if (shape == PhysicsShapeKind.Box)
        {
            var delta = localPoint - Vector3.Clamp(localPoint, -size, size);
            if (delta != Vector3.Zero)
                return Radial(delta, out localNormal);

            var gaps = size - Vector3.Abs(localPoint);
            if (gaps.X <= gaps.Y && gaps.X <= gaps.Z)
            {
                localNormal = localPoint.X < 0 ? -Vector3.UnitX : Vector3.UnitX;
                return -gaps.X;
            }
            if (gaps.Y <= gaps.Z)
            {
                localNormal = localPoint.Y < 0 ? -Vector3.UnitY : Vector3.UnitY;
                return -gaps.Y;
            }
            localNormal = localPoint.Z < 0 ? -Vector3.UnitZ : Vector3.UnitZ;
            return -gaps.Z;
        }

        if (shape == PhysicsShapeKind.Capsule)
        {
            float halfHeight = size.Y * .5f;
            localPoint.Y -= Math.Clamp(localPoint.Y, -halfHeight, halfHeight);
        }
        else if (shape != PhysicsShapeKind.Sphere)
            throw new ArgumentOutOfRangeException(nameof(shape));
        return Radial(localPoint, out localNormal) - size.X;
    }

    private static float Radial(Vector3 offset, out Vector3 normal)
    {
        float length = offset.Length();
        if (!float.IsFinite(length) || (length == 0 && offset != Vector3.Zero))
        {
            // Scale extreme finite coordinates before squaring them.
            var abs = Vector3.Abs(offset);
            float scale = Math.Max(abs.X, Math.Max(abs.Y, abs.Z));
            if (float.IsInfinity(scale))
            {
                normal = Vector3.Zero;
                return float.PositiveInfinity;
            }
            var scaled = offset / scale;
            float magnitude = scaled.Length();
            normal = scaled / magnitude;
            return magnitude * scale;
        }
        normal = length > 0 ? offset / length : Vector3.UnitX;
        return length;
    }
}
