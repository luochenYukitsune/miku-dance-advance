using System.Numerics;

namespace Mmd.Modern.Physics.Bepu;

/// <summary>Vertex/face contacts between separate PMX soft components. Barycentric weights
/// distribute the correction and friction impulse onto the contacted face.</summary>
internal static class SoftBodySurface
{
    internal static Vector3 ClosestPoint(Vector3 point, Vector3 a, Vector3 b, Vector3 c, out Vector3 weights)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = point - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) { weights = Vector3.UnitX; return a; }

        var bp = point - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) { weights = Vector3.UnitY; return b; }
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            float v = d1 / (d1 - d3);
            weights = new(1 - v, v, 0);
            return a + ab * v;
        }
        var cp = point - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) { weights = Vector3.UnitZ; return c; }
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            float w = d2 / (d2 - d6);
            weights = new(1 - w, 0, w);
            return a + ac * w;
        }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            weights = new(0, 1 - w, w);
            return b + (c - b) * w;
        }
        float sum = va + vb + vc;
        if (!(sum > 0) || !float.IsFinite(sum)) { weights = Vector3.UnitX; return a; }
        weights = new(va / sum, vb / sum, vc / sum);
        return a + ab * weights.Y + ac * weights.Z;
    }

    internal static void Collide(SoftBodyMesh first, SoftBodyMesh second, float dt)
    {
        var a = first.Settings;
        var b = second.Settings;
        if ((a.CollisionMask & (1 << b.Group)) == 0 || (b.CollisionMask & (1 << a.Group)) == 0) return;
        bool clustered = (a.Flags & 2) != 0;
        if (clustered != ((b.Flags & 2) != 0)) return;
        float margin = a.Margin + b.Margin;
        Bounds(first, out var firstMin, out var firstMax);
        Bounds(second, out var secondMin, out var secondMax);
        var padding = new Vector3(margin);
        if (!Overlaps(firstMin - padding, firstMax + padding, secondMin, secondMax)) return;
        float friction = Math.Clamp(clustered ? Math.Min(a.Config[6], b.Config[6]) : Math.Max(a.Config[6], b.Config[6]), 0, 1);
        float split = clustered ? (Math.Clamp(a.ClusterConfig[5], 0, 1) + Math.Clamp(b.ClusterConfig[5], 0, 1)) * .5f : 1;
        float clusterHardness = Math.Clamp(Math.Max(a.ClusterConfig[2], b.ClusterConfig[2]), 0, 1);
        float hardnessA = clustered ? clusterHardness : Math.Clamp(a.Config[10], 0, 1);
        float hardnessB = clustered ? clusterHardness : Math.Clamp(b.Config[10], 0, 1);
        VertexFaces(first, second, margin, friction, hardnessA, hardnessB, split, dt);
        VertexFaces(second, first, margin, friction, hardnessB, hardnessA, split, dt);
    }

    private static void Bounds(SoftBodyMesh mesh, out Vector3 lower, out Vector3 upper)
    {
        lower = new Vector3(float.MaxValue);
        upper = new Vector3(float.MinValue);
        for (int i = 0; i < mesh.Positions.Length; i++)
        {
            lower = Vector3.Min(lower, Vector3.Min(mesh.Previous[i], mesh.Positions[i]));
            upper = Vector3.Max(upper, Vector3.Max(mesh.Previous[i], mesh.Positions[i]));
        }
    }

    private static bool Overlaps(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax)
        => aMin.X <= bMax.X && bMin.X <= aMax.X && aMin.Y <= bMax.Y && bMin.Y <= aMax.Y
            && aMin.Z <= bMax.Z && bMin.Z <= aMax.Z;

    private static void VertexFaces(SoftBodyMesh points, SoftBodyMesh surface, float margin, float friction,
        float pointHardness, float faceHardness, float split, float dt)
    {
        for (int f = 0; f < surface.Triangles.Length; f += 3)
        {
            int a = surface.Triangles[f], b = surface.Triangles[f + 1], c = surface.Triangles[f + 2];
            for (int n = 0; n < points.Positions.Length; n++)
            {
                var pa = surface.Positions[a]; var pb = surface.Positions[b]; var pc = surface.Positions[c];
                var point = points.Positions[n];
                var previous = points.Previous[n];
                var oldA = surface.Previous[a]; var oldB = surface.Previous[b]; var oldC = surface.Previous[c];
                var lower = Vector3.Min(Vector3.Min(pa, Vector3.Min(pb, pc)), Vector3.Min(oldA, Vector3.Min(oldB, oldC)));
                var upper = Vector3.Max(Vector3.Max(pa, Vector3.Max(pb, pc)), Vector3.Max(oldA, Vector3.Max(oldB, oldC)));
                var padding = new Vector3(margin);
                if (!Overlaps(lower - padding, upper + padding, Vector3.Min(previous, point), Vector3.Max(previous, point))) continue;
                var axis = Vector3.Cross(pb - pa, pc - pa);
                float length = axis.Length();
                if (!(length > 0) || !float.IsFinite(length)) continue;
                var closest = ClosestPoint(point, pa, pb, pc, out var bary);
                var offset = point - closest;
                float distance = offset.Length();
                var normal = distance > 0 ? offset / distance : axis / length;
                if (distance >= margin)
                {
                    // A fast vertex can traverse the whole thickness in one substep. Intersect the
                    // swept segment with the moving face and check the finite triangle at the hit.
                    var oldAxis = Vector3.Cross(oldB - oldA, oldC - oldA);
                    float oldLength = oldAxis.Length();
                    if (!(oldLength > 0)) continue;
                    var faceNormal = axis / length;
                    float start = Vector3.Dot(previous - oldA, oldAxis / oldLength);
                    float end = Vector3.Dot(point - pa, faceNormal);
                    if (start * end >= 0) continue;
                    float fraction = start / (start - end);
                    var hit = Vector3.Lerp(previous, point, fraction);
                    var ha = Vector3.Lerp(oldA, pa, fraction);
                    var hb = Vector3.Lerp(oldB, pb, fraction);
                    var hc = Vector3.Lerp(oldC, pc, fraction);
                    var onFace = ClosestPoint(hit, ha, hb, hc, out bary);
                    if (Vector3.DistanceSquared(hit, onFace) > margin * margin) continue;
                    normal = start > 0 ? faceNormal : -faceNormal;
                    distance = Vector3.Dot(point - (pa * bary.X + pb * bary.Y + pc * bary.Z), normal);
                }
                else
                {
                    var prev = oldA * bary.X + oldB * bary.Y + oldC * bary.Z;
                    if (Vector3.Dot(normal, previous - prev) < 0) { normal = -normal; distance = -distance; }
                }

                float wn = points.InverseMass[n];
                float wa = surface.InverseMass[a] * bary.X, wb = surface.InverseMass[b] * bary.Y, wc = surface.InverseMass[c] * bary.Z;
                float inverseMass = wn + wa * bary.X + wb * bary.Y + wc * bary.Z;
                if (!(inverseMass > 0) || !float.IsFinite(inverseMass)) continue;
                float depth = margin - distance;
                var correction = normal * (depth * split / inverseMass);
                points.Positions[n] += correction * (wn * pointHardness);
                surface.Positions[a] -= correction * (wa * faceHardness);
                surface.Positions[b] -= correction * (wb * faceHardness);
                surface.Positions[c] -= correction * (wc * faceHardness);
                var relative = points.Velocities[n] - (surface.Velocities[a] * bary.X + surface.Velocities[b] * bary.Y + surface.Velocities[c] * bary.Z);
                float approach = Vector3.Dot(relative, normal);
                float bias = depth * (1 - split) * pointHardness / dt;
                if (approach >= bias) continue;
                var tangent = relative - normal * approach;
                float speed = tangent.Length();
                var impulse = normal * (bias - approach);
                if (speed > 0) impulse -= tangent * MathF.Min(1, friction * (bias - approach) / speed);
                impulse /= inverseMass;
                points.Velocities[n] += impulse * wn;
                surface.Velocities[a] -= impulse * wa;
                surface.Velocities[b] -= impulse * wb;
                surface.Velocities[c] -= impulse * wc;
            }
        }
    }
}
