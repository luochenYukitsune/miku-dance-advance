using System.Numerics;

namespace Mmd.Modern.Core;

/// <summary>Reusable world-space surface queries for one immutable frame. Construction indexes
/// visible material ranges in mesh order and retains the frame's existing vertex and texture storage.</summary>
public sealed class SceneSurfacePicker
{
    private const int IndicesPerBlock = 32 * 3;
    private readonly record struct Block(Vector3 Minimum, Vector3 Maximum, int Start, int Count, SurfacePickMaterial Surface);
    private readonly List<Block> blocks = [];
    private readonly SceneSnapshot scene;
    private readonly Matrix4x4 inverse;
    private readonly uint visibleFront;
    private readonly OriginalTextureSampling sampling;

    public SceneSurfacePicker(OriginalFrameScene frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        scene = frame.Surface.Snapshot;
        sampling = frame.Surface.Profile.TextureSampling;
        if (scene.IsEmpty || !Matrix4x4.Invert(scene.World, out inverse)) return;
        visibleFront = scene.World.GetDeterminant() < 0 ? 0u : 1u;
        for (int m = 0; m < scene.Materials.Count; m++)
        {
            var material = scene.Materials[m];
            if (SurfacePickMaterial.From(material, frame.Materials[m], frame.Surface.Materials[m]) is not { } surface) continue;
            int start = material.StartIndex, end = start + material.IndexCount;
            while (start < end)
            {
                int count = Math.Min(IndicesPerBlock, end - start);
                var minimum = new Vector3(float.PositiveInfinity);
                var maximum = new Vector3(float.NegativeInfinity);
                foreach (uint index in scene.Indices.Slice(start, count))
                {
                    var position = scene.GetVertex((int)index).Position;
                    minimum = Vector3.Min(minimum, position);
                    maximum = Vector3.Max(maximum, position);
                }
                blocks.Add(new(minimum, maximum, start, count, surface));
                start += count;
            }
        }
    }

    /// <summary>Returns the closest visible surface on a world-space unit ray in the inclusive distance interval.</summary>
    public bool TryPickSurfaceDepth(Vector3 origin, Vector3 unitDirection, float near, float far, out float depth)
    {
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            throw new ArgumentException("Ray origin must be finite.", nameof(origin));
        float lengthSquared = unitDirection.LengthSquared();
        if (!float.IsFinite(lengthSquared) || MathF.Abs(lengthSquared - 1) > 1e-5f)
            throw new ArgumentException("Ray direction must have unit length.", nameof(unitDirection));
        if (!float.IsFinite(near) || near < 0) throw new ArgumentOutOfRangeException(nameof(near));
        if (!float.IsFinite(far) || far < near) throw new ArgumentOutOfRangeException(nameof(far));
        var ray = new RayGiRay(origin, unitDirection, near, far).ToLocal(inverse);
        float closest = far;
        bool found = false;
        foreach (var block in blocks)
        {
            if (!RayGiBvh.IntersectsBounds(block.Minimum, block.Maximum, ray, closest)) continue;
            found |= block.Surface.PickTriangles(scene, scene.Indices.Slice(block.Start, block.Count),
                ray, visibleFront, sampling, ref closest);
        }
        depth = found ? closest : 0;
        return found;
    }
}

internal readonly record struct SurfacePickMaterial(SceneMaterial Material, float Opacity, bool BothSides)
{
    internal static SurfacePickMaterial? From(SceneMaterial material, OriginalFrameMaterialFlags flags, OriginalStyleMaterialBinding binding)
    {
        float opacity = MathF.Min(material.Diffuse.W, 1);
        if (!flags.SurfaceEnabled || opacity <= 0 || opacity < material.AlphaCutoff) return null;
        return new SurfacePickMaterial(material, opacity, binding.DrawsBothSides(flags, opacity));
    }

    internal bool PickTriangles(SceneSnapshot scene, ReadOnlySpan<uint> triangles, RayGiRay ray,
        uint visibleFront, OriginalTextureSampling sampling, ref float closest)
    {
        bool found = false;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            var a = scene.GetVertex((int)triangles[i]);
            var b = scene.GetVertex((int)triangles[i + 1]);
            var c = scene.GetVertex((int)triangles[i + 2]);
            if (!RayGiBvh.IntersectTriangle(a.Position, b.Position, c.Position, ray, closest, out float hit, out var bary, out uint front)
                || (!BothSides && front != visibleFront))
                continue;
            if (Material.DiffuseTexture >= 0)
            {
                var uv = a.Uv * (1 - bary.X - bary.Y) + b.Uv * bary.X + c.Uv * bary.Y;
                float alpha = Opacity * scene.Textures[Material.DiffuseTexture].SampleAlpha(uv, sampling);
                if (alpha <= 0 || alpha < Material.AlphaCutoff) continue;
            }
            closest = hit;
            found = true;
        }
        return found;
    }
}
