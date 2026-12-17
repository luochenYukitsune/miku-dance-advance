// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection.CollisionTasks;
using BepuUtilities;

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed partial class CoupledSoftBoundary
    {
        private static bool TriangleContact(PhysicsBodyDefinition body, RigidPose pose, Vector3 previousPosition,
            Vector3 a, Vector3 b, Vector3 c, float margin, out Patch patch)
        {
            patch = default;
            var ab = b - a; var ac = c - a;
            if (Vector3.Cross(ab, ac).LengthSquared() <= 1e-16f) return false;
            Vector3Wide.Broadcast(a - pose.Position, out var offset);
            QuaternionWide.Broadcast(pose.Orientation, out var rotation);
            QuaternionWide.Broadcast(Quaternion.Identity, out var identity);
            var padding = new Vector<float>(margin);
            // BEPU triangle contact is one-sided. PMX cloth exposes either face to a rigid shape.
            for (int side = 0; side < 2; ++side)
            {
                TriangleWide triangle = default;
                triangle.Broadcast(new(Vector3.Zero, side == 0 ? ab : ac, side == 0 ? ac : ab));
                Vector3Wide normal;
                Vector3 sum = default;
                float deepest = float.MinValue; int count = 0;
                void Add(Vector<int> exists, Vector3Wide location, Vector<float> depth)
                {
                    if (exists[0] == 0) return;
                    Vector3Wide.ReadFirst(location, out var point);
                    sum += point; deepest = Math.Max(deepest, depth[0]); ++count;
                }
                switch (body.Shape)
                {
                    case PhysicsShapeKind.Sphere:
                    case PhysicsShapeKind.Capsule when body.Size.Y == 0:
                    {
                        SphereWide sphere = default; sphere.Broadcast(new(body.Size.X));
                        new SphereTriangleTester().Test(ref sphere, ref triangle, ref padding, ref offset, ref identity, 1, out var contacts);
                        normal = contacts.Normal; Add(contacts.ContactExists, contacts.OffsetA, contacts.Depth);
                        break;
                    }
                    case PhysicsShapeKind.Capsule:
                    {
                        CapsuleWide capsule = default; capsule.Broadcast(new(body.Size.X, body.Size.Y));
                        new CapsuleTriangleTester().Test(ref capsule, ref triangle, ref padding, ref offset, ref rotation, ref identity, 1, out var contacts);
                        normal = contacts.Normal; Add(contacts.Contact0Exists, contacts.OffsetA0, contacts.Depth0);
                        Add(contacts.Contact1Exists, contacts.OffsetA1, contacts.Depth1);
                        break;
                    }
                    case PhysicsShapeKind.Box:
                    {
                        BoxWide box = default; box.Broadcast(new(body.Size.X * 2, body.Size.Y * 2, body.Size.Z * 2));
                        new BoxTriangleTester().Test(ref box, ref triangle, ref padding, ref offset, ref rotation, ref identity, 1, out var contacts);
                        normal = contacts.Normal; Add(contacts.Contact0Exists, contacts.OffsetA0, contacts.Depth0);
                        Add(contacts.Contact1Exists, contacts.OffsetA1, contacts.Depth1); Add(contacts.Contact2Exists, contacts.OffsetA2, contacts.Depth2);
                        Add(contacts.Contact3Exists, contacts.OffsetA3, contacts.Depth3);
                        break;
                    }
                    default: throw new ArgumentOutOfRangeException(nameof(body));
                }
                if (count == 0) continue;
                Vector3Wide.ReadFirst(normal, out var triangleToRigid);
                var contact = pose.Position + sum / count;
                var point = SoftBodySurface.ClosestPoint(contact, a, b, c, out var weights);
                patch = new(-triangleToRigid, point - pose.Position, weights, deepest + margin);
                return true;
            }
            if (body.Shape == PhysicsShapeKind.Sphere || (body.Shape == PhysicsShapeKind.Capsule && body.Size.Y == 0))
            {
                var point = SoftBodySurface.ClosestPoint(pose.Position, a, b, c, out var weights);
                if (Vector3.DistanceSquared(pose.Position, point) <= 1e-12f)
                {
                    var faceNormal = Vector3.Normalize(Vector3.Cross(ab, ac));
                    float previousSide = Vector3.Dot(previousPosition - a, faceNormal);
                    var outwards = MathF.Abs(previousSide) > 1e-7f ? MathF.Sign(previousSide) * faceNormal : faceNormal;
                    patch = new(-outwards, point - pose.Position, weights, body.Size.X + margin);
                    return true;
                }
            }
            return false;
        }

        private static bool SweptFace(SoftBodyMesh m, bool frozen, float dt, BodySlot slot, BodyReference body, RigidPose pose,
            int iaNode, int ibNode, int icNode, Vector3 a, Vector3 b, Vector3 c,
            Vector3 oldA, Vector3 oldB, Vector3 oldC, float margin, out Patch patch)
        {
            patch = default;
            var oldNormal = Vector3.Cross(oldB - oldA, oldC - oldA);
            var normal = Vector3.Cross(b - a, c - a);
            float oldLength = oldNormal.Length(), length = normal.Length();
            if (!(oldLength > 0) || !(length > 0)) return false;
            normal /= length;

            var oldCenter = slot.PreviousSoftPose.Position;
            var endCenter = pose.Position;
            (double X, double Y, double Z) Vec(Vector3 v) => (v.X, v.Y, v.Z);
            (double X, double Y, double Z) Sub((double X, double Y, double Z) p, (double X, double Y, double Z) q) => (p.X - q.X, p.Y - q.Y, p.Z - q.Z);
            (double X, double Y, double Z) Add((double X, double Y, double Z) p, (double X, double Y, double Z) q) => (p.X + q.X, p.Y + q.Y, p.Z + q.Z);
            (double X, double Y, double Z) Cross((double X, double Y, double Z) p, (double X, double Y, double Z) q)
                => (p.Y * q.Z - p.Z * q.Y, p.Z * q.X - p.X * q.Z, p.X * q.Y - p.Y * q.X);
            double Dot((double X, double Y, double Z) p, (double X, double Y, double Z) q) => p.X * q.X + p.Y * q.Y + p.Z * q.Z;

            var da = Sub(Vec(a), Vec(oldA));
            var r0 = Sub(Vec(oldCenter), Vec(oldA));
            var r1 = Sub(Sub(Vec(endCenter), Vec(oldCenter)), da);
            var u0 = Sub(Vec(oldB), Vec(oldA));
            var u1 = Sub(Sub(Vec(b), Vec(oldB)), da);
            var v0 = Sub(Vec(oldC), Vec(oldA));
            var v1 = Sub(Sub(Vec(c), Vec(oldC)), da);
            var n0 = Cross(u0, v0);
            var n1 = Add(Cross(u0, v1), Cross(u1, v0));
            var n2 = Cross(u1, v1);
            double c0 = Dot(r0, n0);
            double c1 = Dot(r0, n1) + Dot(r1, n0);
            double c2 = Dot(r0, n2) + Dot(r1, n1);
            double c3 = Dot(r1, n2);
            double Eval(double t) => ((c3 * t + c2) * t + c1) * t + c0;

            bool TryHit(double t, int sideSign, out Patch candidate)
            {
                candidate = default;
                float ft = (float)t;
                var center = Vector3.Lerp(oldCenter, endCenter, ft);
                var ia = Vector3.Lerp(oldA, a, ft); var ib = Vector3.Lerp(oldB, b, ft); var ic = Vector3.Lerp(oldC, c, ft);
                var hitCross = Vector3.Cross(ib - ia, ic - ia);
                float hitLength = hitCross.Length();
                if (!(hitLength > 1e-8f)) return false;
                var hit = SoftBodySurface.ClosestPoint(center, ia, ib, ic, out var weights);
                if (Vector3.DistanceSquared(hit, center) > 1e-8f * Math.Max(1, Math.Max((ib - ia).LengthSquared(), (ic - ia).LengthSquared()))) return false;
                var outwards = sideSign * (hitCross / hitLength);
                var orientation = Quaternion.Slerp(slot.PreviousSoftPose.Orientation, pose.Orientation, ft);
                var shape = slot.Definition;
                var localOutwards = Vector3.Transform(outwards, Quaternion.Conjugate(orientation));
                var axis = Vector3.Abs(localOutwards);
                float radius = shape.Shape switch
                {
                    PhysicsShapeKind.Sphere => shape.Size.X,
                    PhysicsShapeKind.Capsule => shape.Size.X + .5f * shape.Size.Y * axis.Y,
                    _ => Vector3.Dot(axis, shape.Size)
                };
                float endSigned = Vector3.Dot(endCenter - (a * weights.X + b * weights.Y + c * weights.Z), outwards);
                // At crossing time t the center lies on the interpolated face (penetration = radius + margin).
                // Retain any post-crossing excursion on the far side (exact for stationary triangles) without
                // letting a rotating face clamp a genuine crossing to zero response.
                float depth = radius + margin + Math.Max(0, -endSigned);
                var snapped = SnapWeights(weights);
                var rigidOffset = shape.Shape switch
                {
                    PhysicsShapeKind.Sphere => -outwards * shape.Size.X,
                    PhysicsShapeKind.Capsule when shape.Size.Y <= 0 => -outwards * shape.Size.X,
                    PhysicsShapeKind.Capsule => Vector3.Transform(
                        -localOutwards * shape.Size.X + new Vector3(0, axis.Y > 1e-6f ? (localOutwards.Y > 0 ? -.5f * shape.Size.Y : .5f * shape.Size.Y) : 0, 0),
                        pose.Orientation),
                    _ => Vector3.Transform(
                        new Vector3(
                            axis.X > 1e-6f ? (localOutwards.X > 0 ? -shape.Size.X : shape.Size.X) : 0,
                            axis.Y > 1e-6f ? (localOutwards.Y > 0 ? -shape.Size.Y : shape.Size.Y) : 0,
                            axis.Z > 1e-6f ? (localOutwards.Z > 0 ? -shape.Size.Z : shape.Size.Z) : 0),
                        pose.Orientation)
                };
                candidate = new(-outwards, rigidOffset, snapped, depth);
                return HasEffectiveInverseMass(m, frozen, dt, slot, body, new(iaNode, ibNode, icNode, snapped), candidate);
            }

            double scale = Math.Abs(c0) + Math.Abs(c1) + Math.Abs(c2) + Math.Abs(c3);
            if (scale == 0.0) return false;
            if (Math.Abs(c2) <= 1e-12 * scale && Math.Abs(c3) <= 1e-12 * scale)
            {
                double endVal = c0 + c1;
                if (c0 == 0 || (c0 > 0 && endVal > 0) || (c0 < 0 && endVal < 0)) return false;
                return TryHit(Math.Clamp(-c0 / c1, 0.0, 1.0), Math.Sign(c0), out patch);
            }

            Span<double> splits = stackalloc double[4];
            int count = 0;
            splits[count++] = 0.0;
            double da2 = 3.0 * c3, da1 = 2.0 * c2, da0 = c1;
            if (Math.Abs(da2) <= 1e-12 * scale)
            {
                if (Math.Abs(da1) > 1e-12 * scale)
                {
                    double r = -da0 / da1;
                    if (r > 0.0 && r < 1.0) splits[count++] = r;
                }
            }
            else
            {
                double disc = da1 * da1 - 4.0 * da2 * da0;
                if (disc >= 0.0)
                {
                    double rootDisc = Math.Sqrt(disc);
                    double rA = (-da1 - rootDisc) / (2.0 * da2);
                    double rB = (-da1 + rootDisc) / (2.0 * da2);
                    if (rA > rB) (rA, rB) = (rB, rA);
                    if (rA > 0.0 && rA < 1.0) splits[count++] = rA;
                    if (rB > 0.0 && rB < 1.0 && rB - (count > 1 ? splits[count - 1] : 0.0) > 1e-9) splits[count++] = rB;
                }
            }
            splits[count++] = 1.0;

            for (int k = 0; k < count - 1; ++k)
            {
                double lo = splits[k], hi = splits[k + 1];
                double flo = Eval(lo), fhi = Eval(hi);
                if (flo == 0.0) continue;
                int sideSign = Math.Sign(flo);
                double hitT;
                if (fhi == 0.0) hitT = hi;
                else if ((flo > 0.0) != (fhi > 0.0))
                {
                    for (int iter = 0; iter < 32; ++iter)
                    {
                        double mid = 0.5 * (lo + hi);
                        double fmid = Eval(mid);
                        if (fmid == 0.0) { lo = hi = mid; break; }
                        if ((fmid > 0.0) == (flo > 0.0)) lo = mid; else hi = mid;
                    }
                    hitT = 0.5 * (lo + hi);
                }
                else continue;

                if (TryHit(hitT, sideSign, out patch)) return true;
            }
            return false;
        }
    }
}
