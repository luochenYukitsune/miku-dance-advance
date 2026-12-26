// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;

using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

/// <summary>
/// Loads the real compiled rendering style plugins from <c>plugins/</c> and <c>ExampleStylePlugins/</c>
/// through <see cref="PluginManager"/> for integration, shader, ViewOutput, UI, and GPU tests.
/// </summary>
internal static class TestStylePlugins
{
    public static readonly string[] OfficialPluginIds =
    [
        "mda.style.star-rail",
        "mda.style.wuthering-waves",
        "mda.style.endfield",
    ];

    public static readonly string[] OfficialStyleIds =
    [
        "star-rail",
        "wuthering-waves",
        "endfield",
    ];

    public static string BundledPluginsRoot => Path.Combine(AppContext.BaseDirectory, "plugins");
    public static string ExamplePluginsRoot => Path.Combine(AppContext.BaseDirectory, "ExampleStylePlugins");

    private static readonly Lazy<LoadedStyleSuite> SharedOfficial = new(LoadOfficialSuite, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<LoadedStyleSuite> SharedWithExample = new(LoadOfficialPlusExampleSuite, LazyThreadSafetyMode.ExecutionAndPublication);

    public static D3D12ViewStyleCatalog AllViewCatalog => SharedOfficial.Value.ViewCatalog;
    public static D3D12StylePresetCatalog AllPresetCatalog => SharedOfficial.Value.PresetCatalog;
    public static IReadOnlyList<IRenderingStyleDefinition> OfficialStyles => SharedOfficial.Value.Styles;

    public static IRenderingStyleDefinition StarRail => GetStyle("star-rail");
    public static IRenderingStyleDefinition WutheringWaves => GetStyle("wuthering-waves");
    public static IRenderingStyleDefinition Endfield => GetStyle("endfield");

    public static D3D12ViewStyleCatalog ViewCatalogWithExample => SharedWithExample.Value.ViewCatalog;
    public static D3D12StylePresetCatalog PresetCatalogWithExample => SharedWithExample.Value.PresetCatalog;
    public static IRenderingStyleDefinition CustomInkCel => SharedWithExample.Value.Styles.Single(s => s.StyleId == "custom-ink-cel");

    public static IRenderingStyleDefinition GetStyle(string styleId) =>
        SharedOfficial.Value.Styles.FirstOrDefault(s => string.Equals(s.StyleId, styleId, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Official style plugin '{styleId}' is not loaded from '{BundledPluginsRoot}'.");

    internal static StyleV2DrawData? BuildSurfaceDraw(this IRenderingStyleDefinition style, StyleDrawContext context)
        => ((IModernV2RenderingStyleDefinition)style).BuildV2MaterialDrawData(context, context.ResolvedRole switch
        {
            StyleMaterialRole.Hair => StyleV2SemanticRole.Hair,
            StyleMaterialRole.Face => StyleV2SemanticRole.Face,
            StyleMaterialRole.Eye => StyleV2SemanticRole.Eye,
            _ => StyleV2SemanticRole.Body,
        });

    public static D3D12ViewStyleCatalog CreateViewCatalog(params string[] styleIds)
    {
        if (styleIds is null || styleIds.Length == 0)
            return D3D12ViewStyleCatalog.Empty;
        var selected = new List<IRenderingStyleDefinition>(styleIds.Length);
        foreach (string id in styleIds)
        {
            if (string.Equals(id, "mmd", StringComparison.Ordinal))
                continue;
            var found = SharedWithExample.Value.Styles.FirstOrDefault(s => string.Equals(s.StyleId, id, StringComparison.Ordinal))
                ?? throw new ArgumentException($"Unknown style '{id}'.", nameof(styleIds));
            selected.Add(found);
        }
        return new D3D12ViewStyleCatalog(selected);
    }

    public static D3D12StylePresetCatalog CreatePresetCatalog(params string[] styleIds)
        => CreateViewCatalog(styleIds).ToD3D12PresetCatalog();

    public static PluginManager CreateLoadedPluginManager(bool includeExampleCustom = false, string language = "zh-CN")
        => LoadSuitePluginManager(includeExampleCustom ? [BundledPluginsRoot, ExamplePluginsRoot] : [BundledPluginsRoot], language);

    /// <summary>
    /// Resolves a single-model <see cref="D3D12SurfaceStyleMap"/> using the real loaded style plugins
    /// and <see cref="D3D12ViewRenderingStyles.Resolve"/>.
    /// </summary>
    public static D3D12SurfaceStyleMap CreateSurfaceStyleMap(
        OriginalFrameScene scene,
        string styleId,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        IEnumerable<D3D12ViewOutlineWidthBinding>? outlineWidths = null,
        IReadOnlyDictionary<Guid, SceneObjectRenderInputs>? sceneInputs = null,
        D3D12ViewStyleCatalog? catalog = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters = null,
        bool guessMaterialRoles = true,
        Guid? objectId = null,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        Guid targetId = objectId ?? Guid.NewGuid();
        var activeCatalog = catalog ?? AllViewCatalog;
        var presets = activeCatalog.ToD3D12PresetCatalog();
        int matCount = scene.Surface.Snapshot.Materials.Count;
        var binding = new SceneRenderingStyleBinding(
            targetId,
            new RenderingPresetReference(styleId),
            ModelRole.Character,
            0,
            matCount,
            true);

        var resolvedInputs = sceneInputs ?? new Dictionary<Guid, SceneObjectRenderInputs>
        {
            [targetId] = CreateSceneInputs(targetId, scene.Surface.Snapshot.Textures.Count)
        };

        var result = D3D12ViewRenderingStyles.Resolve(
            scene,
            presets,
            [binding],
            characterMaterials,
            pluginBindings,
            resolvedInputs,
            outlineWidths,
            activeCatalog,
            styleGlobalParameters,
            guessMaterialRoles,
            boneIndicesByObject);
        return result.SurfaceStyles;
    }

    public static SceneObjectRenderInputs CreateSceneInputs(
        Guid objectId,
        int textureCount,
        IReadOnlyDictionary<int, Matrix4x4>? bones = null,
        bool hasRawRadialSeeds = false,
        SceneSnapshot? sourceGeometry = null)
    {
        var boneDict = bones is null
            ? new Dictionary<int, Matrix4x4>()
            : new Dictionary<int, Matrix4x4>(bones);
        var texDict = new Dictionary<int, int>(textureCount);
        for (int i = 0; i < textureCount; i++)
            texDict[i] = i;
        var ctor = typeof(SceneObjectRenderInputs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)[0];
        return (SceneObjectRenderInputs)ctor.Invoke([objectId, true, boneDict, texDict, hasRawRadialSeeds, sourceGeometry, null, null]);
    }

    public static SceneSnapshot WithTextures(SceneSnapshot snapshot, IEnumerable<SceneTexture> textures)
        => new(snapshot.Vertices, snapshot.Indices, snapshot.Materials, textures,
            snapshot.World, snapshot.Camera, snapshot.LightDirection, snapshot.AdditionalUvs, snapshot.RawRadialSeeds);

    public static D3D12ViewPluginMaterialBinding Bind(Guid objectId, int localMaterialIndex, StyleMaterialBindingData data)
        => new(objectId, localMaterialIndex, data);

    public static StyleMaterialBindingData FaceSdf(
        string styleId,
        int primaryTextureSlot,
        int secondaryTextureSlot = -1,
        string? encoding = null,
        float transition = 0.01f,
        float offset = 0.5f,
        StyleBoneTrackingMode trackingMode = StyleBoneTrackingMode.FixedWorld,
        string? boneName = null,
        Vector3? localForward = null,
        Vector3? localUp = null,
        Vector3? worldForward = null,
        Vector3? worldRight = null)
    {
        var slots = new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = primaryTextureSlot };
        if (secondaryTextureSlot >= 0)
            slots["secondary"] = secondaryTextureSlot;

        string resolvedEncoding = encoding ?? styleId switch
        {
            "endfield" => "EndfieldRgbCmM",
            _ => "GrayRed",
        };

        var numbers = Dict(("transition", transition), ("offset", offset));

        var strings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["encoding"] = resolvedEncoding
        };

        var fwd = worldForward ?? new Vector3(0f, 0f, -1f);
        var right = worldRight ?? new Vector3(1f, 0f, 0f);
        var boneBinding = trackingMode == StyleBoneTrackingMode.SelectedBone
            ? new StyleBoneAxisBinding(StyleBoneTrackingMode.SelectedBone, boneName, localForward ?? new Vector3(0f, 0f, -1f), localUp ?? Vector3.UnitY, fwd, right)
            : new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: fwd, FixedWorldRight: right);

        return new StyleMaterialBindingData(
            styleId,
            "face-sdf",
            new ReadOnlyDictionary<string, int>(slots),
            numbers,
            StringValues: new ReadOnlyDictionary<string, string>(strings),
            BoneBinding: boneBinding);
    }

    public static StyleMaterialBindingData StarMcHair(
        string styleId,
        int highlightSlot,
        int shadowSlot,
        string highlightChannel = "Blue",
        float highlightCoefficient = 0.1f,
        float highlightBrightness = 2f,
        float shadowCoefficient = 0.5f,
        float shadowSoftness = 0.5f,
        float intensity = 0.1f) =>
        new(styleId, "hair",
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["highlight"] = highlightSlot,
                ["shadow"] = shadowSlot,
            }),
            Dict(
                ("highlightCoefficient", highlightCoefficient),
                ("highlightBrightness", highlightBrightness),
                ("shadowCoefficient", shadowCoefficient),
                ("shadowSoftness", shadowSoftness),
                ("intensity", intensity)),
            StringValues: SingleString("highlightChannel", highlightChannel));

    private static LoadedStyleSuite LoadOfficialSuite()
    {
        var manager = LoadSuitePluginManager([BundledPluginsRoot], "en");
        var styles = ExtractStyles(manager);
        var viewCatalog = new D3D12ViewStyleCatalog(styles);
        var presetCatalog = viewCatalog.ToD3D12PresetCatalog();
        return new LoadedStyleSuite(manager, styles, viewCatalog, presetCatalog);
    }

    private static LoadedStyleSuite LoadOfficialPlusExampleSuite()
    {
        var manager = LoadSuitePluginManager([BundledPluginsRoot, ExamplePluginsRoot], "en");
        var styles = ExtractStyles(manager);
        var viewCatalog = new D3D12ViewStyleCatalog(styles);
        var presetCatalog = viewCatalog.ToD3D12PresetCatalog();
        return new LoadedStyleSuite(manager, styles, viewCatalog, presetCatalog);
    }

    private static PluginManager LoadSuitePluginManager(string[] roots, string language)
    {
        foreach (string root in roots)
        {
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException($"Plugin staging directory '{root}' does not exist; ensure Mda.Integration.Tests staged plugins on build.");
        }

        var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 1, 22), 3, language),
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider)),
            ]);
        var refresh = manager.RefreshAsync(roots).GetAwaiter().GetResult();
        if (!refresh.Succeeded)
            throw new InvalidOperationException($"Test plugin RefreshAsync failed: {refresh.Diagnostic}");
        foreach (var plugin in manager.Plugins.ToArray())
        {
            var enable = manager.EnableAsync(plugin.Id).GetAwaiter().GetResult();
            if (!enable.Succeeded)
                throw new InvalidOperationException($"Test plugin EnableAsync('{plugin.Id}') failed: {enable.Diagnostic}");
        }
        return manager;
    }

    private static IReadOnlyList<IRenderingStyleDefinition> ExtractStyles(PluginManager manager)
        => Array.AsReadOnly(manager.Extensions
            .GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles)
            .SelectMany(ext => ext.Value.GetStyles())
            .OrderBy(s =>
            {
                int idx = Array.IndexOf(OfficialStyleIds, s.StyleId);
                return idx >= 0 ? idx : int.MaxValue;
            })
            .ThenBy(s => s.StyleId, StringComparer.Ordinal)
            .ToArray());

    private sealed record LoadedStyleSuite(
        PluginManager Manager,
        IReadOnlyList<IRenderingStyleDefinition> Styles,
        D3D12ViewStyleCatalog ViewCatalog,
        D3D12StylePresetCatalog PresetCatalog);

    private static float[] Vec(Vector3 v) => [v.X, v.Y, v.Z];

    private static IReadOnlyDictionary<string, int> SingleSlot(string key, int slot)
        => new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal) { [key] = slot });

    private static IReadOnlyDictionary<string, string> SingleString(string key, string value)
        => new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value });

    private static IReadOnlyDictionary<string, double> Dict(params (string Key, double Value)[] entries)
    {
        var dict = new Dictionary<string, double>(entries.Length, StringComparer.Ordinal);
        foreach (var (key, value) in entries)
            dict.Add(key, value);
        return new ReadOnlyDictionary<string, double>(dict);
    }
}
