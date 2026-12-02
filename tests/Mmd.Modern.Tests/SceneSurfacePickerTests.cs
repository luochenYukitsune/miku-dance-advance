using System.Numerics;
using Mmd.Modern.Core;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class SceneSurfacePickerTests
{
    [Theory]
    [InlineData(false, OriginalTextureSampling.PointClamp)]
    [InlineData(true, OriginalTextureSampling.LinearWrap)]
    public void RepeatedWorldRaysMatchCameraPicksAcrossBlocksAndMaterials(bool mirror, OriginalTextureSampling sampling)
    {
        const int columns = 71;
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();
        foreach (int z in new[] { 1, 2, 4 })
        {
            for (int column = 0; column < columns; column++)
            {
                uint start = (uint)vertices.Count;
                int x = column * 4;
                vertices.Add(new(new(x - 1, -1, z), Vector3.UnitZ, Vector2.Zero));
                vertices.Add(new(new(x + 1, -1, z), Vector3.UnitZ, Vector2.UnitX));
                vertices.Add(new(new(x, 1, z), Vector3.UnitZ, new(.5f, 1)));
                if (column % 2 == 0) indices.AddRange([start, start + 1, start + 2]);
                else indices.AddRange([start, start + 2, start + 1]);
            }
        }
        var material = new SceneMaterial("hidden", 0, columns * 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1);
        var world = Matrix4x4.CreateScale(mirror ? -2 : 2, .5f, 2) * Matrix4x4.CreateTranslation(3, 1, 7);
        var scene = new SceneSnapshot(vertices.ToArray(), indices.ToArray(),
            [material, material with { Name = "cutout", StartIndex = columns * 3, DiffuseTexture = 0, AlphaCutoff = .5f },
             material with { Name = "wall", StartIndex = columns * 6 }],
            [new SceneTexture("mask", 2, 1, [255, 255, 255, 0, 255, 255, 255, 255])], world);
        var binding = new OriginalStyleMaterialBinding(Vector3.One);
        var shown = new OriginalFrameMaterialFlags(false, false, false);
        var frame = new OriginalFrameScene(new(scene, [binding, binding, binding with { DoubleSided = true }],
            OriginalStyleProfile.SelectedReference with { TextureSampling = sampling }),
            materials: [shown with { SurfaceEnabled = false }, shown, shown]);
        var picker = new SceneSurfacePicker(frame);
        var seen = new HashSet<float>();
        foreach (int column in new[] { 0, 1, 31, 32, 33, 63, 64, columns - 1 })
        {
            foreach (float offset in new[] { -.25f, .25f, 2f })
            {
                var origin = Vector3.Transform(new(column * 4 + offset, 0, 0), world);
                foreach (var step in new[] { Vector3.UnitZ, new Vector3(.125f, 0, 1), Vector3.UnitY })
                {
                    var camera = new SceneCamera(origin, origin + step, Vector3.UnitX, 2, .25f, 8f);
                    bool expected = scene.TryPickSurfaceDepth(camera, frame.Materials, frame.Surface.Materials, sampling, out var depth);
                    Assert.Equal(expected, picker.TryPickSurfaceDepth(origin, Vector3.Normalize(camera.Target - camera.Eye),
                        camera.Near, camera.Far, out var indexedDepth));
                    Assert.Equal(depth, indexedDepth);
                    if (step == Vector3.UnitZ) seen.Add(indexedDepth);
                }
            }
        }
        Assert.True(seen.SetEquals([0f, 4f, 8f]));
        var firstColumn = Vector3.Transform(Vector3.Zero, world);
        Assert.True(picker.TryPickSurfaceDepth(firstColumn, Vector3.UnitZ, 8, 8, out float atEndpoint));
        Assert.Equal(8f, atEndpoint);
        Assert.False(picker.TryPickSurfaceDepth(firstColumn, Vector3.UnitZ, 8.25f, 9, out _));
    }
}
