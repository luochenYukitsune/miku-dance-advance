using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

namespace Mmd.Modern.PluginApi2.E2E.Tests.Harness;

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
        bool enableStylizedPolish = false)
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

        var snapshot = new Mmd.Modern.Core.SceneSnapshot(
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
}
