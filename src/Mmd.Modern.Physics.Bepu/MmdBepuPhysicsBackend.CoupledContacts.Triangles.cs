using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection.CollisionTasks;
using BepuUtilities;

namespace Mmd.Modern.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed partial class CoupledSoftBoundary
    {
        private static bool TriangleContact(PhysicsBodyDefinition body, RigidPose pose, Vector3 a, Vector3 b, Vector3 c,
            float margin, out Patch patch)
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
                patch = new(-triangleToRigid, point, weights, deepest + margin);
                return true;
            }
            return false;
        }

        private static bool SweptFace(BodySlot slot, RigidPose pose, Vector3 a, Vector3 b, Vector3 c,
            Vector3 oldA, Vector3 oldB, Vector3 oldC, float margin, out Patch patch)
        {
            patch = default;
            var oldNormal = Vector3.Cross(oldB - oldA, oldC - oldA);
            var normal = Vector3.Cross(b - a, c - a);
            float oldLength = oldNormal.Length(), length = normal.Length();
            if (!(oldLength > 0) || !(length > 0)) return false;
            oldNormal /= oldLength; normal /= length;
            float start = Vector3.Dot(slot.PreviousSoftPose.Position - oldA, oldNormal);
            float end = Vector3.Dot(pose.Position - a, normal);
            if (start == 0 || Math.Sign(start) * end > 0) return false;
            float t = start / (start - end);
            var center = Vector3.Lerp(slot.PreviousSoftPose.Position, pose.Position, t);
            var ia = Vector3.Lerp(oldA, a, t); var ib = Vector3.Lerp(oldB, b, t); var ic = Vector3.Lerp(oldC, c, t);
            var hit = SoftBodySurface.ClosestPoint(center, ia, ib, ic, out var weights);
            if (Vector3.DistanceSquared(hit, center) > 1e-8f * Math.Max(1, Math.Max((ib - ia).LengthSquared(), (ic - ia).LengthSquared()))) return false;
            var outwards = Math.Sign(start) * normal;
            var shape = slot.Definition;
            var axis = Vector3.Abs(Vector3.Transform(outwards, Quaternion.Conjugate(pose.Orientation)));
            float radius = shape.Shape switch
            {
                PhysicsShapeKind.Sphere => shape.Size.X,
                PhysicsShapeKind.Capsule => shape.Size.X + .5f * shape.Size.Y * axis.Y,
                _ => Vector3.Dot(axis, shape.Size)
            };
            patch = new(-outwards, a * weights.X + b * weights.Y + c * weights.Z, weights,
                Math.Max(0, radius + margin - Math.Sign(start) * end));
            return true;
        }
    }
}
