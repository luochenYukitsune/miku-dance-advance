// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Harness;

public static class D3D12GpuHarness
{
    public static D3D12ViewRenderer CreateHardwareRenderer(
        int width = 128,
        int height = 96,
        D3D12StylePresetCatalog? stylePresets = null,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        IEnumerable<D3D12ViewOutlineWidthBinding>? outlineWidths = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters = null,
        D3D12ViewPostProcessCatalog? postProcessCatalog = null,
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack = null,
        D3D12ViewSkyCatalog? skyCatalog = null,
        SkyEnvironmentStateSnapshot? skyEnvironment = null,
        bool enableStylizedPolish = false,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject = null)
    {
        var request = new ViewRenderRequest(width, height);
        var renderer = new D3D12ViewRenderer(
            request,
            stylePresets: stylePresets,
            characterMaterials: characterMaterials,
            pluginBindings: pluginBindings,
            outlineWidths: outlineWidths,
            styleCatalog: styleCatalog,
            styleGlobalParameters: styleGlobalParameters,
            boneIndicesByObject: boneIndicesByObject,
            enableStylizedPolish: enableStylizedPolish,
            postProcessCatalog: postProcessCatalog,
            postProcessStack: postProcessStack,
            skyCatalog: skyCatalog,
            skyEnvironment: skyEnvironment);
        Assert.False(renderer.IsWarp, $"Expected hardware D3D12 adapter, got WARP ('{renderer.AdapterName}').");
        return renderer;
    }

    public static OriginalFrameScene CreateSphereScene(
        Vector4? diffuse = null,
        Vector3? lightDirection = null,
        OriginalFrameOptions? options = null,
        bool includeOutline = false,
        float outlineWidth = 0.25f,
        Vector4? outlineColor = null,
        bool useSceneLighting = false,
        CharacterOutlineStyle? characterOutlineStyle = null,
        float outlineWidthScale = 1f,
        SceneCamera? camera = null)
    {
        const int rings = 20, segments = 28;
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();
        for (int r = 0; r <= rings; r++)
        {
            for (int s = 0; s <= segments; s++)
            {
                float theta = MathF.PI * r / rings;
                float phi = 2f * MathF.PI * s / segments;
                var normal = new Vector3(
                    MathF.Sin(theta) * MathF.Cos(phi),
                    MathF.Cos(theta),
                    MathF.Sin(theta) * MathF.Sin(phi));
                vertices.Add(new(normal * 0.95f, normal, new((float)s / segments, (float)r / rings)));
            }
        }
        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segments; s++)
            {
                uint a = (uint)(r * (segments + 1) + s);
                uint b = a + (uint)(segments + 1);
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        }

        var snapshot = new Yukiori.Core.SceneSnapshot(
            vertices.ToArray(),
            indices.ToArray(),
            [new SceneMaterial("sphere", 0, indices.Count, diffuse ?? new(0.82f, 0.56f, 0.60f, 1f), new(0.3f), Vector3.Zero, 16f)],
            camera: camera ?? new(new(0f, 0f, -4.5f), Vector3.Zero, Vector3.UnitY, 2.2f, 0.1f, 20f),
            lightDirection: lightDirection ?? Vector3.Normalize(new(-0.6f, 0.4f, -0.65f)));

        var surface = new OriginalStyleScene(
            snapshot,
            [new OriginalStyleMaterialBinding(new(0.7f))],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));

        OriginalOutlineData? outline = null;
        OriginalOutlineOptions? outlineOptions = null;
        if (includeOutline)
        {
            var outlineVertices = vertices
                .Select(static v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0))
                .ToArray();
            outline = new OriginalOutlineData(
                outlineVertices,
                [new OriginalOutlineMaterial(outlineWidth, outlineColor ?? new Vector4(0f, 0f, 0f, 1f), DrawEnabled: true)]);
            outlineOptions = new OriginalOutlineOptions(
                new Vector4(0f, 0f, 0f, 1f),
                Matrix4x4.Identity,
                snapshot.Camera.Eye,
                30f,
                5f,
                Eligible: true);
        }

        OriginalFrameMaterialFlags[]? materials =
            includeOutline || useSceneLighting || characterOutlineStyle is not null || outlineWidthScale != 1f
                ? [new OriginalFrameMaterialFlags(true, true, true)
                    {
                        UseSceneLighting = useSceneLighting,
                        CharacterOutlineStyle = characterOutlineStyle,
                        OutlineWidthScale = outlineWidthScale
                    }]
                : null;

        return new OriginalFrameScene(
            surface,
            outline: outline,
            outlineOptions: outlineOptions,
            options: options ?? new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false),
            materials: materials);
    }

    public static OriginalFrameScene WithOutline(
        OriginalFrameScene scene,
        float outlineWidth = 0.25f,
        Vector4? outlineColor = null,
        CharacterOutlineStyle? characterOutlineStyle = null,
        float outlineWidthScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var snapshot = scene.Surface.Snapshot;
        var outlineVertices = snapshot.Vertices.ToArray()
            .Select(static v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0))
            .ToArray();
        var outlineMaterials = Enumerable.Range(0, snapshot.Materials.Count)
            .Select(_ => new OriginalOutlineMaterial(outlineWidth, outlineColor ?? new Vector4(0f, 0f, 0f, 1f), DrawEnabled: true))
            .ToArray();
        var outline = new OriginalOutlineData(outlineVertices, outlineMaterials);
        var outlineOptions = scene.OutlineOptions ?? new OriginalOutlineOptions(
            new Vector4(0f, 0f, 0f, 1f),
            Matrix4x4.Identity,
            snapshot.Camera.Eye,
            30f,
            5f,
            Eligible: true);
        var materials = scene.Materials
            .Select(m => m with
            {
                CharacterOutlineStyle = characterOutlineStyle ?? m.CharacterOutlineStyle,
                OutlineWidthScale = outlineWidthScale
            })
            .ToArray();

        return new OriginalFrameScene(
            scene.Surface,
            outline: outline,
            outlineOptions: outlineOptions,
            options: scene.Options,
            materials: materials,
            lighting: scene.Lighting,
            editorOverlay: scene.EditorOverlay);
    }

    public static OriginalFrameScene WithUseSceneLighting(OriginalFrameScene scene, bool useSceneLighting = true)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var materials = scene.Materials
            .Select(m => m with { UseSceneLighting = useSceneLighting })
            .ToArray();
        return new OriginalFrameScene(
            scene.Surface,
            outline: scene.Outline,
            outlineOptions: scene.OutlineOptions,
            options: scene.Options,
            materials: materials,
            lighting: scene.Lighting,
            editorOverlay: scene.EditorOverlay);
    }

    public static IReadOnlyList<SceneRenderingStyleBinding> CreateStyleBindings(
        OriginalFrameScene scene,
        string styleId,
        ModelRole role = ModelRole.Character,
        Guid? objectId = null,
        bool visible = true)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        return
        [
            new SceneRenderingStyleBinding(
                objectId is { } id && id != Guid.Empty ? id : new Guid("11111111-1111-1111-1111-111111111111"),
                new RenderingPresetReference(styleId),
                role,
                MaterialStart: 0,
                MaterialCount: scene.Surface.Snapshot.Materials.Count,
                Visible: visible)
        ];
    }

    public static OfflineFrame CreateOfflineFrame(
        int width,
        int height,
        OriginalFrameScene scene,
        string? styleId = null,
        ModelRole role = ModelRole.Character,
        Guid? objectId = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var plan = new OfflineFramePlan(width, height, new(30), 0, 1);
        return new OfflineFrame(plan.GetSample(0), width, height, scene, null, null, null)
        {
            RenderingStyles = string.IsNullOrWhiteSpace(styleId)
                ? Array.Empty<SceneRenderingStyleBinding>()
                : CreateStyleBindings(scene, styleId, role, objectId)
        };
    }

    public static double ComputeMeanAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i + 3] == 0 && b[i + 3] == 0)
                continue;
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            count++;
        }
        return count == 0 ? 0.0 : sum / (3.0 * count);
    }

    public static int ComputeMaxAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        Assert.Equal(a.Length, b.Length);
        int maxDiff = 0;
        for (int i = 0; i < a.Length; i++)
            maxDiff = Math.Max(maxDiff, Math.Abs(a[i] - b[i]));
        return maxDiff;
    }

    public static int CountDifferingPixels(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int channelTolerance = 1)
    {
        Assert.Equal(a.Length, b.Length);
        int differing = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > channelTolerance
                || Math.Abs(a[i + 1] - b[i + 1]) > channelTolerance
                || Math.Abs(a[i + 2] - b[i + 2]) > channelTolerance
                || Math.Abs(a[i + 3] - b[i + 3]) > channelTolerance)
            {
                differing++;
            }
        }
        return differing;
    }

    public static void AssertPixelsMatch(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, int maxChannelTolerance = 1)
    {
        int differing = CountDifferingPixels(expected, actual, maxChannelTolerance);
        Assert.True(differing == 0, $"Expected pixel match within tolerance {maxChannelTolerance}, found {differing} differing pixels.");
    }

    public static void AssertPixelsDiffer(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, double minMeanAbsDiff = 0.5)
    {
        double diff = ComputeMeanAbsDiff(a, b);
        Assert.True(diff >= minMeanAbsDiff, $"Expected mean RGB difference >= {minMeanAbsDiff:F2}, actual {diff:F4}.");
    }

    public static OriginalFrameScene CreateTexturedQuadScene(
        Vector3? normal = null,
        Vector3? lightDirection = null,
        Vector4? diffuse = null,
        float uvMin = 0f,
        float uvMax = 1f,
        bool doubleSided = true,
        IReadOnlyList<SceneTexture>? textures = null,
        int diffuseTextureIndex = -1,
        string materialName = "quad",
        SceneCamera? camera = null,
        OriginalFrameOptions? options = null)
    {
        Vector3 n = Vector3.Normalize(normal ?? -Vector3.UnitZ);
        SceneVertex[] vertices =
        [
            new(new(-0.8f, -0.5f, 0f), n, new(uvMin, uvMin)),
            new(new(0.8f, -0.5f, 0f), n, new(uvMax, uvMin)),
            new(new(0.8f, 0.5f, 0f), n, new(uvMax, uvMax)),
            new(new(-0.8f, 0.5f, 0f), n, new(uvMin, uvMax))
        ];
        uint[] indices = [0, 2, 1, 0, 3, 2];
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [new SceneMaterial(materialName, 0, 6, diffuse ?? new(0.8f, 0.8f, 0.8f, 1f), Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: diffuseTextureIndex)],
            textures: textures,
            camera: camera ?? new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 2.2f, 0.1f, 20f),
            lightDirection: Vector3.Normalize(lightDirection ?? -Vector3.UnitZ));

        var surface = new OriginalStyleScene(
            snapshot,
            [new OriginalStyleMaterialBinding(new(0.2f), DoubleSided: doubleSided)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));

        return new OriginalFrameScene(
            surface,
            options: options ?? new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
    }

    public static SceneTexture CreateChannelIsolatedSdfTexture(
        string name = "sdf-grad",
        int width = 16,
        int height = 2,
        bool encodeInAlpha = true)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte val = width <= 1 ? (byte)255 : (byte)Math.Clamp((int)Math.Round(255.0 * x / (width - 1)), 0, 255);
                int idx = (y * width + x) * 4;
                if (encodeInAlpha)
                {
                    rgba[idx] = 0;
                    rgba[idx + 1] = 0;
                    rgba[idx + 2] = 0;
                    rgba[idx + 3] = val;
                }
                else
                {
                    rgba[idx] = val;
                    rgba[idx + 1] = 0;
                    rgba[idx + 2] = 0;
                    rgba[idx + 3] = 0;
                }
            }
        }
        return new SceneTexture(name, width, height, rgba);
    }

    public static SceneTexture CreateDualChannelSdfProbeTexture(string name = "face-r-vs-a")
        => new(name, 4, 1,
        [
            0, 0, 0, 0,
            30, 0, 0, 200,
            200, 0, 0, 30,
            255, 0, 0, 255
        ]);

    public static OriginalFrameScene CreateDoubleSidedLightScene(
        Vector4? diffuse = null,
        Vector3? lightDirection = null)
    {
        Vector4 color = diffuse ?? new(0.7f, 0.7f, 0.7f, 1f);
        SceneVertex[] vertices =
        [
            // Upper quad: front-facing winding
            new(new(-0.8f, 0.2f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, 0.2f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, 0.9f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, 0.9f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            // Lower quad: back-facing winding
            new(new(-0.8f, -0.9f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, -0.9f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, -0.2f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, -0.2f, 0f), -Vector3.UnitZ, new(0.5f, 0.5f))
        ];
        uint[] indices = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7];
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [
                new("front", 0, 6, color, Vector3.Zero, Vector3.Zero, 1f),
                new("back", 6, 6, color, Vector3.Zero, Vector3.Zero, 1f)
            ],
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 2.4f, 0.1f, 20f),
            lightDirection: Vector3.Normalize(lightDirection ?? -Vector3.UnitZ));

        return new OriginalFrameScene(
            new OriginalStyleScene(
                snapshot,
                [new(Vector3.One, DoubleSided: true), new(Vector3.One, DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
    }

    public static OriginalFrameScene CreateSelfShadowScene(
        string receiverMaterialName = "body",
        Vector4? diffuse = null,
        int shadowMapSize = 128)
    {
        Vector4 color = diffuse ?? Vector4.One;
        static SceneVertex[] MakeBox(float left, float right, float z) =>
        [
            new(new(left, -0.8f, z), -Vector3.UnitZ, Vector2.Zero),
            new(new(right, -0.8f, z), -Vector3.UnitZ, Vector2.Zero),
            new(new(right, 0.8f, z), -Vector3.UnitZ, Vector2.Zero),
            new(new(left, 0.8f, z), -Vector3.UnitZ, Vector2.Zero)
        ];

        // Material 0: shadow caster at z = -1 covering x in [-1.5, 0.0] (SurfaceEnabled=false), between light (-Z) and receiver.
        // Material 1: receiver at z = 0 spanning x in [-1.5, 1.5], leaving x in [-1.5, 0.0] shadowed and [0.0, 1.5] sunlit.
        SceneVertex[] vertices = [.. MakeBox(-1.5f, 0.0f, -1f), .. MakeBox(-1.5f, 1.5f, 0f)];
        uint[] indices = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            [
                new("caster", 0, 6, color, Vector3.Zero, Vector3.Zero, 1f),
                new(receiverMaterialName, 6, 6, color, Vector3.Zero, Vector3.Zero, 1f)
            ],
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 3.6f, 0.1f, 20f),
            lightDirection: -Vector3.UnitZ);

        var projection = Matrix4x4.CreateLookAt(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY)
            * Matrix4x4.CreateOrthographic(4f, 4f, 0.1f, 20f);
        var selfShadow = new OriginalSelfShadowOptions(
            projection,
            shadowMapSize,
            shadowMapSize,
            Generate: true,
            PartialFar: false,
            OriginalTextureSampling.PointClamp,
            OriginalDepthComparison.LessEqual);

        return new OriginalFrameScene(
            new OriginalStyleScene(
                snapshot,
                [new(new(0.2f), DoubleSided: true), new(new(0.2f), DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, SelfShadow: selfShadow, BackgroundColor: Vector4.Zero),
            materials:
            [
                new OriginalFrameMaterialFlags(CastSelfShadow: true, ReceiveSelfShadow: false, CastGroundShadow: false, SurfaceEnabled: false, ShadowDoubleSided: true),
                new OriginalFrameMaterialFlags(CastSelfShadow: false, ReceiveSelfShadow: true, CastGroundShadow: false)
            ]);
    }

    public static OriginalFrameScene CreateMultiRoleCharacterScene(
        bool includeOutline = true,
        bool includeSelfShadow = true,
        IReadOnlyList<SceneTexture>? extraTextures = null)
    {
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();

        void AddQuad(float x0, float y0, float x1, float y1, float z, Vector3 normal, bool invertWinding = false)
        {
            uint start = (uint)vertices.Count;
            vertices.Add(new(new(x0, y0, z), normal, new(0f, 0f)));
            vertices.Add(new(new(x1, y0, z), normal, new(1f, 0f)));
            vertices.Add(new(new(x1, y1, z), normal, new(1f, 1f)));
            vertices.Add(new(new(x0, y1, z), normal, new(0f, 1f)));
            if (!invertWinding)
                indices.AddRange([start, start + 2, start + 1, start, start + 3, start + 2]);
            else
                indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
        }

        // 0: face (world x in [0.1, 0.9], y in [0.1, 0.9] -> screen left-top; receives shadow on left portion if hair overlaps)
        AddQuad(0.1f, 0.1f, 0.9f, 0.9f, 0f, -Vector3.UnitZ);
        // 1: hair (world x in [-0.9, -0.1] front + back sub-quad, plus small caster bar at z=1 over x in [0.1, 0.45])
        AddQuad(-0.9f, 0.45f, -0.1f, 0.9f, 0f, -Vector3.UnitZ, invertWinding: false);
        AddQuad(-0.9f, 0.05f, -0.1f, 0.40f, 0f, -Vector3.UnitZ, invertWinding: true);
        // 2: body (world x in [0.1, 0.9], y in [-0.9, -0.1] -> screen left-bottom)
        AddQuad(0.1f, -0.9f, 0.9f, -0.1f, 0f, Vector3.Normalize(new(0.25f, 0f, -0.96f)));
        // 3: eye (world x in [-0.9, -0.1], y in [-0.9, -0.1] -> screen right-bottom)
        AddQuad(-0.9f, -0.9f, -0.1f, -0.1f, 0f, -Vector3.UnitZ);

        var snapshot = new SceneSnapshot(
            vertices.ToArray(),
            indices.ToArray(),
            [
                new("face", 0, 6, new(0.95f, 0.84f, 0.78f, 1f), Vector3.Zero, Vector3.Zero, 1f),
                new("hair", 6, 12, new(0.45f, 0.55f, 0.75f, 1f), Vector3.Zero, Vector3.Zero, 1f),
                new("body", 18, 6, new(0.75f, 0.50f, 0.42f, 1f), Vector3.Zero, Vector3.Zero, 1f),
                new("eye", 24, 6, new(0.35f, 0.65f, 0.90f, 1f), Vector3.Zero, Vector3.Zero, 1f)
            ],
            textures: extraTextures,
            camera: new(new(0f, 0f, -5f), Vector3.Zero, Vector3.UnitY, 2.4f, 0.1f, 20f),
            lightDirection: Vector3.Normalize(new(-0.25f, 0.1f, -0.96f)));

        var surfaceBindings = Enumerable.Repeat(new OriginalStyleMaterialBinding(new(0.2f), DoubleSided: true), 4).ToArray();
        var surface = new OriginalStyleScene(
            snapshot,
            surfaceBindings,
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));

        OriginalOutlineData? outline = null;
        OriginalOutlineOptions? outlineOptions = null;
        if (includeOutline)
        {
            var outlineVertices = vertices
                .Select(static v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0))
                .ToArray();
            var outlineMaterials = Enumerable.Range(0, 4)
                .Select(static _ => new OriginalOutlineMaterial(0.2f, new Vector4(0f, 0f, 0f, 1f), DrawEnabled: true))
                .ToArray();
            outline = new OriginalOutlineData(outlineVertices, outlineMaterials);
            outlineOptions = new OriginalOutlineOptions(
                new Vector4(0f, 0f, 0f, 1f),
                Matrix4x4.Identity,
                snapshot.Camera.Eye,
                30f,
                5f,
                Eligible: true);
        }

        OriginalSelfShadowOptions? selfShadow = null;
        if (includeSelfShadow)
        {
            var proj = Matrix4x4.CreateLookAt(new(0f, 0f, 5f), Vector3.Zero, Vector3.UnitY)
                * Matrix4x4.CreateOrthographic(3f, 3f, 0.1f, 20f);
            selfShadow = new OriginalSelfShadowOptions(
                proj, 128, 128, Generate: true, PartialFar: false,
                OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual);
        }

        OriginalFrameMaterialFlags[] matFlags =
        [
            new(CastSelfShadow: false, ReceiveSelfShadow: true, CastGroundShadow: false),
            new(CastSelfShadow: true, ReceiveSelfShadow: true, CastGroundShadow: false),
            new(CastSelfShadow: false, ReceiveSelfShadow: true, CastGroundShadow: false),
            new(CastSelfShadow: false, ReceiveSelfShadow: false, CastGroundShadow: false)
        ];

        return new OriginalFrameScene(
            surface,
            outline: outline,
            outlineOptions: outlineOptions,
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, SelfShadow: selfShadow, BackgroundColor: Vector4.Zero),
            materials: matFlags);
    }

    public static async Task<byte[]> RenderSceneWithSessionAsync(
        int width,
        int height,
        OriginalFrameScene restScene,
        PmxModel pmxModel,
        string styleId,
        VmdMotion? motion = null,
        long frameIndex = 0,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters = null,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject = null,
        bool enableStylizedPolish = false,
        Guid? objectId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(restScene);
        ArgumentNullException.ThrowIfNull(pmxModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        OriginalFrameScene addableScene = restScene;
        if (restScene.Outline is null)
        {
            var outlineVertices = restScene.Surface.Snapshot.Vertices.ToArray()
                .Select(static v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 0f, 0))
                .ToArray();
            var outlineMaterials = Enumerable.Range(0, restScene.Surface.Snapshot.Materials.Count)
                .Select(static _ => new OriginalOutlineMaterial(0f, Vector4.Zero, DrawEnabled: false))
                .ToArray();
            addableScene = new OriginalFrameScene(
                restScene.Surface,
                outline: new OriginalOutlineData(outlineVertices, outlineMaterials),
                outlineOptions: new OriginalOutlineOptions(Vector4.Zero, Matrix4x4.Identity, restScene.Surface.Snapshot.Camera.Eye, 30f, 5f, Eligible: false),
                options: restScene.Options,
                materials: restScene.Materials.ToArray(),
                lighting: restScene.Lighting,
                editorOverlay: restScene.EditorOverlay);
        }

        var alignedModel = AlignPmxTopologyToScene(pmxModel, restScene.Surface.Snapshot);
        var composition = new SceneCompositionEditor();
        var actor = composition.Add("synthetic-actor", "synthetic-actor.pmx", ModelRole.Character, addableScene);
        var lighting = new SceneLightingEditor();
        var motionAsset = SceneMotionAsset.FromMotion(motion ?? SyntheticAssetBuilders.CreateMinimalVmdMotion());
        using var session = new SceneProjectSession(
            composition,
            lighting,
            [new(actor.Id, alignedModel, motionAsset.Motion, PhysicsEnabled: false, Asset: motionAsset)],
            new NoPhysicsProvider(),
            new ProjectSettings { Width = width, Height = height },
            initialFrame: 0,
            cancellationToken: cancellationToken);

        session.SetDefaultRenderingStyle(new RenderingPresetReference(styleId), cancellationToken);
        if (motion is not null && frameIndex > 0)
            session.Seek(frameIndex, cancellationToken);

        D3D12ViewCharacterMaterial[]? mappedMaterials = characterMaterials?
            .Select(m => (objectId is null || m.ObjectId == objectId.Value) ? m with { ObjectId = actor.Id } : m)
            .ToArray();
        D3D12ViewPluginMaterialBinding[]? mappedBindings = pluginBindings?
            .Select(b => (objectId is null || b.ObjectId == objectId.Value) ? b with { ObjectId = actor.Id } : b)
            .ToArray();
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? mappedBones = null;
        if (boneIndicesByObject is not null && boneIndicesByObject.Count > 0)
        {
            var dict = new Dictionary<Guid, IReadOnlyDictionary<string, int>>();
            foreach (var (key, val) in boneIndicesByObject)
            {
                Guid mappedKey = (objectId is null || key == objectId.Value) ? actor.Id : key;
                dict[mappedKey] = val;
            }
            mappedBones = dict;
        }

        await using var renderer = CreateHardwareRenderer(
            width,
            height,
            styleCatalog: styleCatalog,
            characterMaterials: mappedMaterials,
            pluginBindings: mappedBindings,
            styleGlobalParameters: styleGlobalParameters,
            enableStylizedPolish: enableStylizedPolish,
            boneIndicesByObject: mappedBones);

        var snap = session.CaptureRenderSnapshot(renderer.SceneInputRequests);
        var plan = new OfflineFramePlan(width, height, new(30), 0, 1);
        var frame = new OfflineFrame(plan.GetSample(0), width, height, snap.Scene, snap.Camera, snap.Light, snap.SelfShadow)
        {
            ResolvedCamera = snap.ResolvedCamera ?? restScene.Surface.Snapshot.Camera,
            RenderingStyles = CreateStyleBindings(snap.Scene, styleId, objectId: actor.Id),
            SceneInputs = snap.SceneInputs
        };
        using var lease = await renderer.CaptureAsync(frame, cancellationToken).ConfigureAwait(false);
        return lease.Pixels.ToArray();
    }

    private static PmxModel AlignPmxTopologyToScene(PmxModel pmxModel, SceneSnapshot snapshot)
    {
        bool matches = pmxModel.Vertices.Count == snapshot.Vertices.Length
            && pmxModel.Faces.Count * 3 == snapshot.Indices.Length
            && pmxModel.Materials.Count == snapshot.Materials.Count;
        if (matches)
        {
            for (int i = 0; i < pmxModel.Vertices.Count; i++)
            {
                if (pmxModel.Vertices[i].Position != snapshot.Vertices[i].Position)
                {
                    matches = false;
                    break;
                }
            }
        }
        if (matches)
            return pmxModel;

        int defaultBone = pmxModel.Bones.Count > 1 ? 1 : 0;
        var vertices = new PmxVertex[snapshot.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var v = snapshot.Vertices[i];
            vertices[i] = new PmxVertex
            {
                Position = v.Position,
                Normal = v.Normal,
                Uv = v.Uv,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [defaultBone, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            };
        }

        var faces = new PmxTriangle[snapshot.Indices.Length / 3];
        for (int i = 0; i < faces.Length; i++)
            faces[i] = new PmxTriangle((int)snapshot.Indices[i * 3], (int)snapshot.Indices[i * 3 + 1], (int)snapshot.Indices[i * 3 + 2]);

        var materials = snapshot.Materials.ToArray()
            .Select(m => new PmxMaterial
            {
                Name = m.Name,
                EnglishName = m.Name,
                Diffuse = m.Diffuse,
                Specular = m.Specular,
                SpecularPower = m.Shininess,
                Ambient = m.Ambient,
                EdgeColor = Vector4.UnitW,
                EdgeSize = 1f,
                DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge,
                TextureIndex = m.DiffuseTexture >= 0 && m.DiffuseTexture < pmxModel.Textures.Count ? m.DiffuseTexture : -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1,
                Memo = "",
                FaceVertexCount = m.IndexCount
            })
            .ToArray();

        return new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 4,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1
            },
            Name = pmxModel.Name,
            EnglishName = pmxModel.EnglishName,
            Comment = pmxModel.Comment,
            EnglishComment = pmxModel.EnglishComment,
            Vertices = vertices,
            Faces = faces,
            Textures = pmxModel.Textures.ToArray(),
            Materials = materials,
            Bones = pmxModel.Bones.ToArray(),
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    public static (byte R, byte G, byte B, byte A) SamplePixel(ReadOnlySpan<byte> rgba, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return (rgba[idx], rgba[idx + 1], rgba[idx + 2], rgba[idx + 3]);
    }

    public static double SrgbByteToLinear(byte value)
    {
        double s = value / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    public static double ComputeRegionMeanLinearLuma(ReadOnlySpan<byte> rgba, int width, int x0, int y0, int x1, int y1, bool skipTransparent = true)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * width + x) * 4;
                if (skipTransparent && rgba[idx + 3] == 0)
                    continue;
                sum += 0.2126 * SrgbByteToLinear(rgba[idx])
                    + 0.7152 * SrgbByteToLinear(rgba[idx + 1])
                    + 0.0722 * SrgbByteToLinear(rgba[idx + 2]);
                count++;
            }
        }
        return count == 0 ? 0.0 : sum / count;
    }

    public static double ComputeRegionMeanLuma(ReadOnlySpan<byte> rgba, int width, int x0, int y0, int x1, int y1, bool skipTransparent = true)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * width + x) * 4;
                if (skipTransparent && rgba[idx + 3] == 0)
                    continue;
                sum += 0.2126 * rgba[idx] + 0.7152 * rgba[idx + 1] + 0.0722 * rgba[idx + 2];
                count++;
            }
        }
        return count == 0 ? 0.0 : sum / count;
    }

    public static double ComputeRegionMeanWarmth(ReadOnlySpan<byte> rgba, int width, int x0, int y0, int x1, int y1, bool skipTransparent = true)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * width + x) * 4;
                if (skipTransparent && rgba[idx + 3] == 0)
                    continue;
                sum += rgba[idx] - rgba[idx + 2];
                count++;
            }
        }
        return count == 0 ? 0.0 : sum / count;
    }

    public static double ComputeRegionMeanChromaPurity(ReadOnlySpan<byte> rgba, int width, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * width + x) * 4;
                if (rgba[idx + 3] == 0)
                    continue;
                byte max = Math.Max(rgba[idx], Math.Max(rgba[idx + 1], rgba[idx + 2]));
                byte min = Math.Min(rgba[idx], Math.Min(rgba[idx + 1], rgba[idx + 2]));
                if (max == 0)
                    continue;
                sum += (double)(max - min) / max;
                count++;
            }
        }
        return count == 0 ? 0.0 : sum / count;
    }

    public static double ComputeHorizontalAdjacentLumaDiff(ReadOnlySpan<byte> rgba, int width, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1 - 1; x++)
            {
                int i0 = (y * width + x) * 4;
                int i1 = i0 + 4;
                if (rgba[i0 + 3] == 0 || rgba[i1 + 3] == 0)
                    continue;
                double l0 = 0.2126 * rgba[i0] + 0.7152 * rgba[i0 + 1] + 0.0722 * rgba[i0 + 2];
                double l1 = 0.2126 * rgba[i1] + 0.7152 * rgba[i1 + 1] + 0.0722 * rgba[i1 + 2];
                sum += Math.Abs(l1 - l0);
                count++;
            }
        }
        return count == 0 ? 0.0 : sum / count;
    }

    public static int CountTransitionBandPixels(ReadOnlySpan<byte> rgba, int width, int y, double shadowLuma, double litLuma, double margin = 5.0)
    {
        double low = Math.Min(shadowLuma, litLuma) + margin;
        double high = Math.Max(shadowLuma, litLuma) - margin;
        if (high <= low)
            return 0;
        int count = 0;
        for (int x = 0; x < width; x++)
        {
            int idx = (y * width + x) * 4;
            if (rgba[idx + 3] == 0)
                continue;
            double luma = 0.2126 * rgba[idx] + 0.7152 * rgba[idx + 1] + 0.0722 * rgba[idx + 2];
            if (luma >= low && luma <= high)
                count++;
        }
        return count;
    }
}
