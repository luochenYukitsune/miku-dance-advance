// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class NativeShadowCacheContractTests
{
    [Fact]
    public void AtlasAllocationUsesOnlyRemainingLocalMemoryAndAllowsAnExactFit()
    {
        var budget = new D3D12SsaaGiMemoryBudget.Budget(1024, 768, true);
        D3D12ShadowTargets.RequireNativeAtlasBudget(256, budget);
        var error = Assert.Throws<D3D12ShadowAtlasMemoryException>(() => D3D12ShadowTargets.RequireNativeAtlasBudget(257, budget));
        Assert.Equal(257UL, error.RequiredBytes);
        Assert.Equal(256UL, error.AvailableBytes);
        var overBudget = budget with { CurrentUsageBytes = 1025 };
        Assert.Equal(0UL, Assert.Throws<D3D12ShadowAtlasMemoryException>(
            () => D3D12ShadowTargets.RequireNativeAtlasBudget(1, overBudget)).AvailableBytes);
    }
}

/// <summary>Persistent session across camera, character, light, material, atlas and abort transitions must match fresh session bit for bit.</summary>
[Trait("Category", "Gpu")]
public sealed class D3D12NativeShadowCacheTests
{
    private const int Width = 160, Height = 120, CharacterStart = 4096;

    [Fact]
    public void ReusedSessionMatchesFreshSessionAcrossCameraCharacterLightMaterialAndAtlasChanges()
    {
        using var optimized = new D3D12FrameSession();
        int index = 0;
        foreach (var (step, frame) in Sequence())
        {
            AssertStepMatch(optimized, frame, index, step);
            index++;
        }
        Assert.Empty(optimized.LastDebugMessages);
    }

    [Fact]
    public void SubTextureSamplingTopologySwappedLightTypesEmptyFaceAndAbortMatchFreshOutput()
    {
        using var optimized = new D3D12FrameSession();
        var (baseScene, baseMaterials, baseFlags) = Scene();
        var subUvs = Enumerable.Range(0, baseScene.VertexCount)
            .Select(i => new SceneAdditionalUvVertex(new(.25f, .25f, 0, 0), default, default, default)).ToArray();
        var subScene = baseScene.WithAdditionalUvs(new(1, subUvs));
        var subMaterials = baseMaterials.ToArray();
        subMaterials[5] = subMaterials[5] with { SphereMode = OriginalSphereMode.SubTexture, SphereTexture = 0 };
        var area = new NativeSceneLight(Guid.NewGuid(), "area", SceneLightKind.Area, new(3, 5, 3), Aim(new(3, 5, 3), new(3, 0, 3.01f)), new(1, .5f, .4f), 5, 15, AreaSize: new Vector2(2, 1.5f));
        var spot = new NativeSceneLight(Guid.NewGuid(), "spot", SceneLightKind.Spot, new(-3, 6, -3), Aim(new(-3, 6, -3), Vector3.Zero), new(.6f, .8f, 1), 6, 18);
        var point = new NativeSceneLight(Guid.NewGuid(), "point", SceneLightKind.Point, new(0, 3, 0), Quaternion.Identity, new(1, .9f, .8f), 4, 15);
        var directional = new NativeSceneLight(Guid.NewGuid(), "sun", SceneLightKind.Directional, new(0, 10, 0), Aim(new(5, 10, -4), Vector3.Zero), new(.5f, .5f, .45f), .8f);
        OriginalFrameScene MakeFrame(SceneSnapshot snapshot, OriginalStyleMaterialBinding[] mats, OriginalFrameMaterialFlags[] flags,
            NativeSceneLight[] lights, OriginalTextureSampling sampling = OriginalTextureSampling.PointClamp)
            => new(new(snapshot, mats, new(new(.3f), Vector3.Zero, Matrix4x4.Identity, sampling)),
                options: new(OriginalAlphaBlendMode.Normal, true, false), materials: flags, lighting: new(lights));

        int index = 0;
        for (int i = 0; i < 4; i++)
            AssertStepMatch(optimized, MakeFrame(subScene, subMaterials, baseFlags, [area, spot]), index++, "subtex-warm");
        var uvAnimated = subScene.WithAdditionalUvs(new(1, subUvs.Select(v => v with { Uv1 = new(.75f, .25f, 0, 0) }).ToArray()));
        AssertStepMatch(optimized, MakeFrame(uvAnimated, subMaterials, baseFlags, [area, spot]), index++, "subtex-uv1");
        AssertStepMatch(optimized, MakeFrame(uvAnimated, subMaterials, baseFlags, [area, spot], OriginalTextureSampling.LinearWrap), index++, "subtex-sampling");

        for (int i = 0; i < 4; i++)
            AssertStepMatch(optimized, MakeFrame(subScene, subMaterials, baseFlags, [point, directional]), index++, "swap-to-point");
        for (int i = 0; i < 4; i++)
            AssertStepMatch(optimized, MakeFrame(subScene, subMaterials, baseFlags, [area, spot]), index++, "swap-to-area");

        var (stageOnly, stageMats, stageFlags) = StageHalfScene();
        var zPoint = new NativeSceneLight(Guid.NewGuid(), "z-point", SceneLightKind.Point, new(0, 2, 0), Quaternion.Identity, Vector3.One, 4, 15);
        int warmCasterDraws = 0;
        for (int i = 0; i < 4; i++)
        {
            AssertStepMatch(optimized, MakeFrame(stageOnly, stageMats, stageFlags, [zPoint]), index++, "topo-empty-warm");
            warmCasterDraws = optimized.NativeLightStatistics!.ShadowCasterDraws;
        }
        var (withBox, withBoxMats, withBoxFlags) = AppendBox(stageOnly, stageMats, stageFlags, new(-.5f, 1, 3), new(1, 2, 1));
        for (int i = 0; i < 4; i++)
        {
            AssertStepMatch(optimized, MakeFrame(withBox, withBoxMats, withBoxFlags, [zPoint]), index++, "topo-add");
            Assert.True(optimized.NativeLightStatistics!.ShadowCasterDraws > warmCasterDraws,
                $"Expected adding box to increase ShadowCasterDraws ({optimized.NativeLightStatistics.ShadowCasterDraws} vs {warmCasterDraws}).");
        }
        for (int i = 0; i < 4; i++)
            AssertStepMatch(optimized, MakeFrame(stageOnly, stageMats, stageFlags, [zPoint]), index++, "topo-remove-clear");

        // An aborted recording recovers cleanly on the next frame.
        Assert.Throws<OperationCanceledException>(() => optimized.RenderForPresent(
            MakeFrame(withBox, withBoxMats, withBoxFlags, [zPoint]), Width, Height, null, (_, _) => throw new OperationCanceledException("abort")));
        for (int i = 0; i < 4; i++)
            AssertStepMatch(optimized, MakeFrame(withBox, withBoxMats, withBoxFlags, [zPoint]), index++, "post-abort");

        using var resetSession = new D3D12FrameSession();
        AssertStepMatch(resetSession, MakeFrame(withBox, withBoxMats, withBoxFlags, [zPoint]), index, "device-reset");
    }

    private static void AssertStepMatch(D3D12FrameSession optimized, OriginalFrameScene frame, int index, string step)
    {
        using var reference = new D3D12FrameSession();
        var expected = reference.Capture(frame, Width, Height);
        var actual = optimized.Capture(frame, Width, Height);
        Assert.True(expected.Rgba.AsSpan().SequenceEqual(actual.Rgba), $"{index} {step}: final frame differs");
        Assert.True(optimized.ModernV2Statistics!.Active);
        Assert.NotNull(optimized.NativeLightStatistics);
        Assert.True(optimized.NativeLightStatistics!.EnabledLights >= 1, $"{index} {step}: expected EnabledLights >= 1");
        bool hasShadowLight = frame.Lighting?.EffectiveLights.Any(l => l.Enabled && l.CastShadows) == true;
        if (hasShadowLight)
        {
            Assert.True(optimized.NativeLightStatistics.ShadowFaces > 0, $"{index} {step}: expected ShadowFaces > 0");
            Assert.True(optimized.NativeLightStatistics.ShadowCasterDraws > 0, $"{index} {step}: expected ShadowCasterDraws > 0");
        }
    }

    private static IEnumerable<(string Step, OriginalFrameScene Frame)> Sequence()
    {
        var (scene, materials, flags) = Scene();
        var point = new NativeSceneLight(Guid.NewGuid(), "point", SceneLightKind.Point, new(1, 3, 1), Quaternion.Identity, new(1, .9f, .8f), 4, 15);
        var spot = new NativeSceneLight(Guid.NewGuid(), "spot", SceneLightKind.Spot, new(-3, 6, -3), Aim(new(-3, 6, -3), Vector3.Zero), new(.6f, .8f, 1), 6, 18);
        var area = new NativeSceneLight(Guid.NewGuid(), "area", SceneLightKind.Area, new(3, 5, 3), Aim(new(3, 5, 3), new(3, 0, 3.01f)), new(1, .5f, .4f), 5, 15,
            AreaSize: new Vector2(2, 1.5f));
        var directional = new NativeSceneLight(Guid.NewGuid(), "sun", SceneLightKind.Directional, new(0, 10, 0), Aim(new(5, 10, -4), Vector3.Zero), new(.5f, .5f, .45f), .8f);
        NativeSceneLight[] lights = [point, spot, area, directional];
        SceneCamera Camera(float angle) => new(new(14 * MathF.Sin(angle), 7, -14 * MathF.Cos(angle)), new(0, 1.5f, 0), Vector3.UnitY, 10, .1f, 60, 50);
        OriginalFrameScene Frame(SceneSnapshot snapshot, NativeSceneLight[] active, OriginalFrameMaterialFlags[]? frameFlags = null, float angle = 0, Matrix4x4? sphere = null)
            => new(new(snapshot.WithCamera(Camera(angle)), materials, new(new(.3f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, SphereRotationOverride: sphere), materials: frameFlags ?? flags, lighting: new(active));
        for (int i = 0; i < 4; i++) yield return ("static", Frame(scene, lights));
        for (int i = 1; i <= 6; i++) yield return ("camera", Frame(scene, lights, angle: i * .15f));
        var moving = scene;
        for (int i = 1; i <= 6; i++) yield return ("character", Frame(moving = Patch(moving, i % 2 == 0 ? -.35f : .5f), lights, angle: .9f));
        var edited = lights.Select(light => light == point ? light with { Position = new(-1, 2.5f, 2) } : light).ToArray();
        for (int i = 0; i < 4; i++) yield return ("light-edit", Frame(moving, edited, angle: .9f));
        edited = edited.Select(light => light.Kind == SceneLightKind.Spot ? light with { Rotation = Aim(light.Position, new(2, 1, 2)), Range = 12, OuterConeRadians = .5f } : light).ToArray();
        for (int i = 0; i < 4; i++) yield return ("spot-edit", Frame(moving, edited, angle: .9f));
        edited = edited.Select(light => light.Kind == SceneLightKind.Directional ? light with { Rotation = Aim(new(-4, 9, 5), Vector3.Zero) } : light).ToArray();
        for (int i = 0; i < 4; i++) yield return ("directional-edit", Frame(moving, edited, angle: .9f));
        edited = edited.Select(light => light.Kind == SceneLightKind.Area ? light with { Position = new(2, 4.5f, 2), AreaSize = new(3, 1) } : light).ToArray();
        for (int i = 0; i < 4; i++) yield return ("area-edit", Frame(moving, edited, angle: .9f));
        var hidden = flags.Select((value, material) => material == 3 ? value with { CastSelfShadow = false } : value).ToArray();
        for (int i = 0; i < 3; i++) yield return ("hide-caster", Frame(moving, edited, hidden, .9f));
        for (int i = 0; i < 3; i++) yield return ("restore-caster", Frame(moving, edited, angle: .9f));
        var lowAlpha = moving.WithMaterials(moving.Materials.Select((m, idx) => idx == 4 ? m with { Diffuse = new(.7f, .7f, .7f, .4f) } : m));
        for (int i = 0; i < 3; i++) yield return ("material-alpha", Frame(lowAlpha, edited, angle: .9f));
        var highCutoff = moving.WithMaterials(moving.Materials.Select((m, idx) => idx == 4 ? m with { Diffuse = new(.7f, .7f, .7f, .75f), AlphaCutoff = .8f } : m));
        for (int i = 0; i < 4; i++) yield return ("material-alpha", Frame(highCutoff, edited, angle: .9f));
        var flippedDouble = flags.Select((value, idx) => idx == 2 ? value with { ShadowDoubleSided = !value.ShadowDoubleSided } : value).ToArray();
        for (int i = 0; i < 4; i++) yield return ("shadow-double-sided", Frame(moving, edited, flippedDouble, .9f));
        for (int i = 0; i < 3; i++) yield return ("sphere-rotation", Frame(moving, edited, angle: .9f, sphere: Matrix4x4.CreateRotationX(.8f * i)));
        for (int i = 0; i < 3; i++) yield return ("sphere-rotation", Frame(moving, edited, angle: .9f, sphere: Matrix4x4.CreateRotationX(1.6f)));
        var transformed = moving.WithWorld(Matrix4x4.CreateTranslation(1.2f, 0, -.6f));
        for (int i = 0; i < 4; i++) yield return ("world-transform", Frame(transformed, edited, angle: .9f));
        var noSpotShadow = edited.Select(light => light.Kind == SceneLightKind.Spot ? light with { CastShadows = false } : light).ToArray();
        for (int i = 0; i < 3; i++) yield return ("shadow-toggle", Frame(moving, noSpotShadow, angle: .9f));
        var noArea = edited.Where(light => light.Kind != SceneLightKind.Area).ToArray();
        for (int i = 0; i < 4; i++) yield return ("atlas-shrink", Frame(moving, noArea, angle: .9f));
        for (int i = 0; i < 4; i++) yield return ("atlas-grow", Frame(Patch(moving, .2f * i), edited, angle: .9f));
    }

    private static Quaternion Aim(Vector3 from, Vector3 to)
    {
        var up = MathF.Abs(Vector3.Normalize(to - from).Y) > .99f ? Vector3.UnitZ : Vector3.UnitY;
        Matrix4x4.Invert(Matrix4x4.CreateLookAt(from, to, up), out var world);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(world));
    }

    private static (SceneSnapshot Scene, OriginalStyleMaterialBinding[] Materials, OriginalFrameMaterialFlags[] Flags) StageHalfScene()
    {
        var vertices = new List<SceneVertex>(); var indices = new List<uint>();
        void Quad(Vector3 origin, Vector3 u, Vector3 v)
        {
            uint first = (uint)vertices.Count; var normal = Vector3.Normalize(Vector3.Cross(u, v));
            vertices.AddRange([new(origin, normal, new(0, 0)), new(origin + u, normal, new(1, 0)), new(origin + u + v, normal, new(1, 1)), new(origin + v, normal, new(0, 1))]);
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
        Quad(new(-8, 0, -8), new(0, 10, 0), new(16, 0, 0));
        var scene = new SceneSnapshot(vertices.ToArray(), indices.ToArray(),
            [new("back-wall", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1)],
            camera: new(new(0, 4, -14), new(0, 2, 0), Vector3.UnitY, 10, .1f, 60, 50));
        return (scene, [new(new(.5f))], [new(true, true, false)]);
    }

    private static (SceneSnapshot Scene, OriginalStyleMaterialBinding[] Materials, OriginalFrameMaterialFlags[] Flags) AppendBox(
        SceneSnapshot source, OriginalStyleMaterialBinding[] mats, OriginalFrameMaterialFlags[] flags, Vector3 min, Vector3 size)
    {
        var vertices = source.Vertices.ToArray().ToList(); var indices = source.Indices.ToArray().ToList(); var ranges = source.Materials.ToList();
        int start = indices.Count;
        void Quad(Vector3 origin, Vector3 u, Vector3 v)
        {
            uint first = (uint)vertices.Count; var normal = Vector3.Normalize(Vector3.Cross(u, v));
            vertices.AddRange([new(origin, normal, new(0, 0)), new(origin + u, normal, new(1, 0)), new(origin + u + v, normal, new(1, 1)), new(origin + v, normal, new(0, 1))]);
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
        var (x, y, z) = (new Vector3(size.X, 0, 0), new Vector3(0, size.Y, 0), new Vector3(0, 0, size.Z));
        Quad(min, y, x); Quad(min + z, x, y); Quad(min, z, y); Quad(min + x, y, z); Quad(min, x, z); Quad(min + y, z, x);
        ranges.Add(new("added-box", start, indices.Count - start, Vector4.One, Vector3.Zero, Vector3.Zero, 1));
        var next = new SceneSnapshot(vertices.ToArray(), indices.ToArray(), ranges, source.Textures, source.World, source.Camera, source.LightDirection);
        return (next, [..mats, new(new(.5f))], [..flags, new(true, true, false)]);
    }

    private static (SceneSnapshot Scene, OriginalStyleMaterialBinding[] Materials, OriginalFrameMaterialFlags[] Flags) Scene()
    {
        var vertices = new List<SceneVertex>(); var indices = new List<uint>(); var ranges = new List<SceneMaterial>();
        void Material(string name, int texture = -1) => ranges.Add(new(name, ranges.Sum(range => range.IndexCount), indices.Count - ranges.Sum(range => range.IndexCount),
            new(.7f, .7f, .7f, 1), Vector3.Zero, Vector3.Zero, 1, texture, AlphaCutoff: .5f));
        void Quad(Vector3 origin, Vector3 u, Vector3 v)
        {
            uint first = (uint)vertices.Count; var normal = Vector3.Normalize(Vector3.Cross(u, v));
            vertices.AddRange([new(origin, normal, new(0, 0)), new(origin + u, normal, new(1, 0)), new(origin + u + v, normal, new(1, 1)), new(origin + v, normal, new(0, 1))]);
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
        void Box(Vector3 minimum, Vector3 size)
        {
            var (x, y, z) = (new Vector3(size.X, 0, 0), new Vector3(0, size.Y, 0), new Vector3(0, 0, size.Z));
            Quad(minimum, y, x); Quad(minimum + z, x, y); Quad(minimum, z, y); Quad(minimum + x, y, z); Quad(minimum, x, z); Quad(minimum + y, z, x);
        }
        Quad(new(-10, 0, -10), new(0, 0, 20), new(20, 0, 0)); Material("floor");
        Quad(new(-10, 0, 8), new(0, 10, 0), new(20, 0, 0)); Material("wall");
        Box(new(-4.5f, 0, 1.5f), new(1, 4, 1)); Material("pillar a");
        Box(new(3.5f, 0, -3.5f), new(1, 4, 1)); Material("pillar b");
        Box(new(-.5f, 0, -6.5f), new(1, 5, 1)); Material("pillar c", 0);
        Box(new(5.5f, 0, 4.5f), new(1.5f, 3, 1.5f)); Material("crate", 1);
        while (vertices.Count < CharacterStart) vertices.Add(vertices[0]);
        Box(new(-.4f, 0, -.3f), new(.8f, 2.6f, .6f)); Material("body");
        Box(new(-.3f, 2.8f, -.3f), new(.6f, .6f, .6f)); Material("head", 0);
        var cutout = new SceneTexture("cutout", 2, 1, [255, 255, 255, 255, 255, 255, 255, 0]);
        var sphere = new SceneTexture("sphere alpha", 1, 2, [255, 255, 255, 255, 255, 255, 255, 40]);
        var scene = new SceneSnapshot(vertices.ToArray(), indices.ToArray(), ranges, [cutout, sphere], lightDirection: Vector3.Normalize(new Vector3(-.3f, -.7f, .6f)));
        var materials = ranges.Select((_, material) => material == 5 ? new OriginalStyleMaterialBinding(new(.6f), 1, OriginalSphereMode.Multiply) :
            new OriginalStyleMaterialBinding(new(.6f), DoubleSided: material < 2)).ToArray();
        var flags = ranges.Select((_, material) => new OriginalFrameMaterialFlags(true, true, false, ShadowDoubleSided: material % 2 == 0)).ToArray();
        return (Patch(scene, 0), materials, flags);
    }

    // Core composition (as used by the scene assembler) changes only the character's own vertex chunk.
    private static SceneSnapshot Patch(SceneSnapshot baseline, float offset)
    {
        var method = typeof(SceneSnapshot).GetMethod("WithComposedVertices", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var writer = new Writer(offset);
        var callback = Delegate.CreateDelegate(method.GetParameters()[1].ParameterType, writer, typeof(Writer).GetMethod(nameof(Writer.Write))!);
        return (SceneSnapshot)method.Invoke(baseline, [new[] { (CharacterStart, baseline.VertexCount - CharacterStart) }, callback])!;
    }
    private sealed class Writer(float offset)
    {
        public void Write(int _, Span<SceneVertex> destination)
        { for (int i = 0; i < destination.Length; i++) destination[i] = destination[i] with { Position = destination[i].Position + new Vector3(offset, 0, offset * .5f) }; }
    }
}
