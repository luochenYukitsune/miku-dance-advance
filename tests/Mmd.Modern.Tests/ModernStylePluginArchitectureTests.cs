using System.Collections.ObjectModel;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Mmd.Modern.App;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Plugins;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

using SceneSnapshot = Mmd.Modern.Core.SceneSnapshot;

namespace Mmd.Modern.Tests;

public sealed class ModernStylePluginArchitectureTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ArchitectureAndPackagingBoundariesKeepRenderingNeutralAndPluginsIsolated()
    {
        // 1. Mmd.Modern.Rendering.D3D12 and its transitive Mmd.Modern.* graph must never reference Plugins or StylePlugin assemblies.
        var pending = new Queue<Assembly>([typeof(D3D12FrameSession).Assembly]);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var assembly = pending.Dequeue();
            string name = assembly.GetName().Name!;
            if (!visited.Add(name))
                continue;

            Assert.False(IsForbiddenPluginOrHostAssembly(name), $"D3D12 graph loaded forbidden assembly '{name}'.");
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                string refName = reference.Name ?? "";
                Assert.False(IsForbiddenPluginOrHostAssembly(refName),
                    $"Rendering assembly '{name}' must not reference '{refName}'.");
                if (refName.StartsWith("Mmd.Modern.", StringComparison.Ordinal))
                    pending.Enqueue(Assembly.Load(reference));
            }
        }
        Assert.Contains("Mmd.Modern.Rendering.D3D12", visited);

        foreach (var type in typeof(D3D12FrameSession).Assembly.GetExportedTypes())
        {
            AssertNoPluginContractTypes(type);
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNoPluginContractTypes(method.ReturnType);
                foreach (var param in method.GetParameters())
                    AssertNoPluginContractTypes(param.ParameterType);
            }
            foreach (var ctor in type.GetConstructors())
            {
                foreach (var param in ctor.GetParameters())
                    AssertNoPluginContractTypes(param.ParameterType);
            }
            foreach (var prop in type.GetProperties())
                AssertNoPluginContractTypes(prop.PropertyType);
            foreach (var field in type.GetFields())
                AssertNoPluginContractTypes(field.FieldType);
        }

        // 2. Mmd.Modern.ViewOutput.D3D12 depends on Contracts (interfaces/DTOs only), never on PluginManager or concrete StylePlugins.
        var viewRefs = typeof(D3D12ViewRenderer).Assembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name!)
            .ToArray();
        Assert.Contains("Mmd.Modern.Plugins.Contracts", viewRefs);
        Assert.DoesNotContain("Mmd.Modern.Plugins", viewRefs);
        Assert.DoesNotContain(viewRefs, static name => IsConcreteStylePlugin(name));

        // 3. Mmd.Modern.Core remains neutral with zero plugin/D3D12/Vortice/Avalonia coupling.
        var coreRefs = typeof(SceneSnapshot).Assembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name!)
            .ToArray();
        Assert.DoesNotContain(coreRefs, static name =>
            name.StartsWith("Mmd.Modern.Plugins", StringComparison.Ordinal)
            || IsConcreteStylePlugin(name)
            || name.StartsWith("Mmd.Modern.Rendering", StringComparison.Ordinal)
            || name.StartsWith("Vortice", StringComparison.Ordinal)
            || name.StartsWith("Avalonia", StringComparison.Ordinal));

        // 4. Mmd.Modern.App.deps.json contains zero static references to concrete style plugin assemblies.
        string appDepsPath = Path.Combine(AppContext.BaseDirectory, "Mmd.Modern.App.deps.json");
        Assert.True(File.Exists(appDepsPath), $"Expected Mmd.Modern.App.deps.json at '{appDepsPath}'.");
        using (var stream = File.OpenRead(appDepsPath))
        using (var deps = JsonDocument.Parse(stream))
        {
            if (deps.RootElement.TryGetProperty("libraries", out var libraries))
            {
                foreach (var lib in libraries.EnumerateObject())
                    Assert.False(IsConcreteStylePlugin(lib.Name), $"App deps.json must not reference plugin library '{lib.Name}'.");
            }
            if (deps.RootElement.TryGetProperty("targets", out var targets))
            {
                foreach (var target in targets.EnumerateObject())
                {
                    foreach (var entry in target.Value.EnumerateObject())
                        Assert.False(IsConcreteStylePlugin(entry.Name), $"App deps.json target '{target.Name}' must not reference '{entry.Name}'.");
                }
            }
        }

        // 5. Staged plugin folders exist and must contain zero stray Contracts DLL or PDB files.
        Assert.True(Directory.Exists(TestStylePlugins.BundledPluginsRoot));
        foreach (string pluginId in TestStylePlugins.OfficialPluginIds)
        {
            string dir = Path.Combine(TestStylePlugins.BundledPluginsRoot, pluginId);
            Assert.True(Directory.Exists(dir), $"Missing bundled plugin staging folder '{dir}'.");
            Assert.True(File.Exists(Path.Combine(dir, "mda-plugin.json")));
            Assert.False(File.Exists(Path.Combine(dir, "Mmd.Modern.Plugins.Contracts.dll")),
                $"Plugin directory '{dir}' must not carry a duplicate Mmd.Modern.Plugins.Contracts.dll.");
            Assert.Empty(Directory.GetFiles(dir, "*.pdb", SearchOption.AllDirectories));
        }

        string exampleDir = Path.Combine(TestStylePlugins.ExamplePluginsRoot, "mda.style.custom-ink-cel");
        Assert.True(Directory.Exists(exampleDir), $"Missing example plugin staging folder '{exampleDir}'.");
        Assert.True(File.Exists(Path.Combine(exampleDir, "mda-plugin.json")));
        Assert.False(File.Exists(Path.Combine(exampleDir, "Mmd.Modern.Plugins.Contracts.dll")));
        Assert.Empty(Directory.GetFiles(exampleDir, "*.pdb", SearchOption.AllDirectories));

        string showcaseDir = Path.Combine(AppContext.BaseDirectory, "ExampleShowcasePlugins", "mda.examples.api2-showcase");
        Assert.True(Directory.Exists(showcaseDir), $"Missing showcase plugin staging folder '{showcaseDir}'.");
        Assert.True(File.Exists(Path.Combine(showcaseDir, "mda-plugin.json")));
        Assert.False(File.Exists(Path.Combine(showcaseDir, "Mmd.Modern.Plugins.Contracts.dll")));
        Assert.Empty(Directory.GetFiles(showcaseDir, "*.pdb", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CollectiblePluginManagerDiscoversOfficialAndExamplePluginsPrewarmsCustomInkCelAndTogglesCleanly()
    {
        var capabilities = new PluginCapability[]
        {
            new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
            new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))
        };
        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 1, 22), 2, "en"), capabilities);

        var refresh = await manager.RefreshAsync([TestStylePlugins.BundledPluginsRoot, TestStylePlugins.ExamplePluginsRoot], Token);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mda.style.genshin"] = "genshin",
            ["mda.style.star-rail"] = "star-rail",
            ["mda.style.wuthering-waves"] = "wuthering-waves",
            ["mda.style.endfield"] = "endfield",
            ["mda.style.custom-ink-cel"] = "custom-ink-cel",
        };
        Assert.Equal(expected.Count, manager.Plugins.Count);

        foreach (var (pluginId, expectedStyle) in expected)
        {
            var info = manager.Plugins.Single(p => p.Id == pluginId);
            Assert.Equal(PluginState.Disabled, info.State);
            Assert.Contains(PluginCapabilities.RenderingStyles, info.Capabilities!);
            Assert.Contains(expectedStyle, info.ProvidedStyles!);
            Assert.NotNull(info.LocalizedNames);
            Assert.NotNull(info.LocalizedDescriptions);
            foreach (string lang in new[] { "zh-CN", "en", "ja" })
            {
                Assert.True(info.LocalizedNames!.ContainsKey(lang), $"{pluginId} missing localizedName '{lang}'.");
                Assert.True(info.LocalizedDescriptions!.ContainsKey(lang), $"{pluginId} missing localizedDescription '{lang}'.");
                Assert.False(string.IsNullOrWhiteSpace(info.GetDisplayName(lang)));
                Assert.False(string.IsNullOrWhiteSpace(info.GetDescription(lang)));
            }
        }

        foreach (string pluginId in expected.Keys)
        {
            var enabled = await manager.EnableAsync(pluginId, Token);
            Assert.True(enabled.Succeeded, enabled.Diagnostic);
        }

        var providers = manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles);
        Assert.Equal(expected.Count, providers.Count);
        var definitions = providers.SelectMany(ext => ext.Value.GetStyles()).ToArray();
        Assert.Equal(expected.Count, definitions.Length);
        foreach (string styleId in expected.Values)
            Assert.Contains(definitions, def => def.StyleId == styleId);

        var viewCatalog = new D3D12ViewStyleCatalog(definitions, displayLanguage: "en");
        var presetCatalog = viewCatalog.ToD3D12PresetCatalog();
        Assert.Equal(6, presetCatalog.List().Count);
        Assert.NotNull(viewCatalog.FindStyle("custom-ink-cel"));
        Assert.NotNull(presetCatalog.Find("custom-ink-cel").PluginRegistration);

        var warmup = D3D12ViewShaderPrewarm.BuildFromViewRequest(
            new ViewQualityOptions(),
            styleCatalog: viewCatalog,
            stylePresets: presetCatalog);

        var customVariants = warmup.StylizedVariants.Where(v => v.StyleId == "custom-ink-cel").ToArray();
        Assert.Contains(customVariants, v => v.Module.ModuleId == "default");
        var accentVariant = Assert.Single(customVariants, v => v.Module.ModuleId == "ink-rim-accent");
        Assert.Equal("1", accentVariant.Module.Defines!["INK_RIM_ACCENT"]);
        Assert.True(accentVariant.Module.GeometryRequirements.HasFlag(
            D3D12StyleGeometryRequirements.FrontFace | D3D12StyleGeometryRequirements.PrimitiveId));
        var outlineTintVariant = Assert.Single(customVariants, v => v.Module.ModuleId == "ink-outline-tint");
        Assert.True((outlineTintVariant.EffectiveHooksOverride ?? outlineTintVariant.Module.EffectiveHooks)
            .HasFlag(D3D12StyleShaderHookMask.OutlineColor));

        foreach (var variant in customVariants)
        {
            var hooks = variant.EffectiveHooksOverride ?? variant.Module.EffectiveHooks;
            var geom = variant.EffectiveGeometryOverride ?? variant.Module.GeometryRequirements;
            byte[] vs = D3D12StyleShaderAssembler.CompileVertex(variant.Module, geom, nativeLights: false, gi: false, subTexture: false);
            byte[] psSurface = D3D12StyleShaderAssembler.CompilePixel(variant.StyleId, "PSSurface", variant.Module, hooks, geom,
                nativeLights: false, gi: false, textureMorph: false, subTexture: false, variant.CharacterToon, variant.PreserveDirectLightPalette);
            byte[] psGiNative = D3D12StyleShaderAssembler.CompilePixel(variant.StyleId, "PSSurfaceGiNative", variant.Module, hooks, geom,
                nativeLights: true, gi: true, textureMorph: false, subTexture: false, variant.CharacterToon, variant.PreserveDirectLightPalette);
            var (charOutlineVs, charOutlinePs) = D3D12StyleShaderAssembler.CompileCharacterOutline(
                variant.StyleId, variant.Module, hooks, geom, subTexture: false, skyEnvironment: false);
            Assert.NotEmpty(vs);
            Assert.NotEmpty(psSurface);
            Assert.NotEmpty(psGiNative);
            Assert.NotEmpty(charOutlineVs);
            Assert.NotEmpty(charOutlinePs);
            if ((hooks & D3D12StyleShaderAssembler.OutlineHookFlags) != 0)
            {
                var (origOutlineVs, origOutlinePs) = D3D12StyleShaderAssembler.CompileOriginalOutline(
                    variant.StyleId, variant.Module, hooks, geom);
                Assert.NotEmpty(origOutlineVs);
                Assert.NotEmpty(origOutlinePs);
            }
        }

        // Disable example plugin cleanly without interrupting the remaining 4 official plugins.
        var disabled = await manager.DisableAsync("mda.style.custom-ink-cel", Token);
        Assert.True(disabled.Succeeded, disabled.Diagnostic);
        Assert.Equal(PluginState.Disabled, manager.Plugins.Single(p => p.Id == "mda.style.custom-ink-cel").State);
        Assert.DoesNotContain(manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles)
            .SelectMany(ext => ext.Value.GetStyles()), def => def.StyleId == "custom-ink-cel");
        Assert.Equal(4, manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles).Count);

        // Re-enable cleanly.
        var reEnabled = await manager.EnableAsync("mda.style.custom-ink-cel", Token);
        Assert.True(reEnabled.Succeeded, reEnabled.Diagnostic);
        Assert.Equal(PluginState.Active, manager.Plugins.Single(p => p.Id == "mda.style.custom-ink-cel").State);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task CustomInkCelPluginRendersDistinctLutAndRimAccentOnGpuAndRestoresMmdBaseline()
    {
        const int width = 128, height = 96;
        var source = SphereFixture();
        var objectId = Guid.NewGuid();
        var viewCatalog = TestStylePlugins.ViewCatalogWithExample;
        var presetCatalog = TestStylePlugins.PresetCatalogWithExample;
        var request = new ViewRenderRequest(width, height);
        var plan = new OfflineFramePlan(width, height, new(30), 0, 3);

        OfflineFrame FrameWithStyle(int sampleIndex, string styleId) =>
            new(plan.GetSample(sampleIndex), width, height, source, null, null, null)
            {
                RenderingStyles =
                [
                    new SceneRenderingStyleBinding(objectId, new(styleId), ModelRole.Character, 0, source.Materials.Count, true)
                ]
            };

        byte[] mmdBaseline;
        byte[] customDefaultPixels;
        byte[] mmdRestored;

        await using (var renderer = new D3D12ViewRenderer(request, stylePresets: presetCatalog, styleCatalog: viewCatalog))
        {
            Assert.False(renderer.IsWarp);
            using var baseline = await renderer.CaptureAsync(FrameWithStyle(0, "mmd"), Token);
            mmdBaseline = baseline.Pixels.ToArray();

            using var customDefault = await renderer.CaptureAsync(FrameWithStyle(1, "custom-ink-cel"), Token);
            customDefaultPixels = customDefault.Pixels.ToArray();

            using var restored = await renderer.CaptureAsync(FrameWithStyle(2, "mmd"), Token);
            mmdRestored = restored.Pixels.ToArray();
        }

        Assert.True(MeanRgbDifference(mmdBaseline, customDefaultPixels) > 4.0,
            "custom-ink-cel default LUT/ink contour rendering must produce pixels distinctly different from MMD baseline.");
        Assert.Equal(mmdBaseline, mmdRestored);

        // Render with explicit material mode "ink-rim-accent" and tuned StyleGlobalParameters.
        var accentBinding = new D3D12ViewPluginMaterialBinding(
            objectId,
            0,
            new StyleMaterialBindingData(
                "custom-ink-cel",
                "ink-rim-accent",
                NumberValues: new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["AccentBoost"] = 2.8
                })));

        var globalParams = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["custom-ink-cel"] = new StyleMaterialBindingData(
                "custom-ink-cel",
                "default",
                NumberValues: new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["InkEdgeStrength"] = 0.9,
                    ["RimHighlightIntensity"] = 1.35
                }),
                VectorValues: new ReadOnlyDictionary<string, float[]>(new Dictionary<string, float[]>(StringComparer.Ordinal)
                {
                    ["InkWarmTint"] = [1.0f, 0.80f, 0.65f]
                }))
        };

        byte[] customAccentPixels;
        await using (var accentRenderer = new D3D12ViewRenderer(
            request,
            stylePresets: presetCatalog,
            styleCatalog: viewCatalog,
            pluginBindings: [accentBinding],
            styleGlobalParameters: globalParams))
        {
            Assert.False(accentRenderer.IsWarp);
            using var accent = await accentRenderer.CaptureAsync(FrameWithStyle(0, "custom-ink-cel"), Token);
            customAccentPixels = accent.Pixels.ToArray();
        }

        Assert.True(MeanRgbDifference(mmdBaseline, customAccentPixels) > 4.0);
        Assert.True(MeanRgbDifference(customDefaultPixels, customAccentPixels) > 0.5,
            "ink-rim-accent mode + tuned StyleGlobalParameters must measurably change rendered pixels vs custom-ink-cel default.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task CustomInkCelOutlineTintMode_RendersDistinctOutlineOnOriginalAndCharacterOutlines()
    {
        const int width = 64, height = 64;
        var objectId = Guid.NewGuid();
        var viewCatalog = TestStylePlugins.ViewCatalogWithExample;
        var presetCatalog = TestStylePlugins.PresetCatalogWithExample;
        var request = new ViewRenderRequest(width, height);
        var plan = new OfflineFramePlan(width, height, new(30), 0, 2);

        var outlineTintBinding = new D3D12ViewPluginMaterialBinding(
            objectId,
            0,
            new StyleMaterialBindingData("custom-ink-cel", "ink-outline-tint"));

        var globalParams = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["custom-ink-cel"] = new StyleMaterialBindingData(
                "custom-ink-cel",
                "default",
                NumberValues: new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["InkEdgeStrength"] = 1.0
                }),
                VectorValues: new ReadOnlyDictionary<string, float[]>(new Dictionary<string, float[]>(StringComparer.Ordinal)
                {
                    ["InkWarmTint"] = [0.2f, 1.0f, 0.3f]
                }))
        };

        // 1. OriginalOutline GPU path (CharacterOutlineStyle == null -> D3D12OriginalOutlinePass + CompileOriginalOutline)
        {
            var origScene = OutlineFixture(characterOutline: false);
            var origBindings = new[]
            {
                new SceneRenderingStyleBinding(objectId, new("custom-ink-cel"), ModelRole.Character, 0, origScene.Surface.Snapshot.Materials.Count, true)
            };
            var defaultResolved = D3D12ViewRenderingStyles.Resolve(
                origScene, presetCatalog, origBindings, styleCatalog: viewCatalog, styleGlobalParameters: globalParams);
            var tintedResolved = D3D12ViewRenderingStyles.Resolve(
                origScene, presetCatalog, origBindings, pluginBindings: [outlineTintBinding], styleCatalog: viewCatalog, styleGlobalParameters: globalParams);

            using var session = new D3D12FrameSession();
            Assert.False(session.IsWarp);
            var origDefault = session.Capture(origScene, width, height, surfaceStyles: defaultResolved.SurfaceStyles);
            var origTinted = session.Capture(origScene, width, height, surfaceStyles: tintedResolved.SurfaceStyles);
            Assert.NotEqual(origDefault.Rgba, origTinted.Rgba);
            Assert.True(MeanRgbDifference(origDefault.Rgba, origTinted.Rgba) > 0.2,
                "ink-outline-tint must visibly tint OriginalOutline pixels.");
        }

        // 2. CharacterOutline GPU path (D3D12ViewRenderer -> D3D12CharacterOutlinePass + CompileCharacterOutline)
        {
            var charScene = OutlineFixture(characterOutline: true);
            var frame = new OfflineFrame(plan.GetSample(0), width, height, charScene, null, null, null)
            {
                RenderingStyles =
                [
                    new SceneRenderingStyleBinding(objectId, new("custom-ink-cel"), ModelRole.Character, 0, charScene.Surface.Snapshot.Materials.Count, true)
                ]
            };

            byte[] defaultPixels;
            byte[] tintedPixels;
            await using (var defaultRenderer = new D3D12ViewRenderer(
                request,
                stylePresets: presetCatalog,
                styleCatalog: viewCatalog,
                styleGlobalParameters: globalParams))
            {
                Assert.False(defaultRenderer.IsWarp);
                using var img = await defaultRenderer.CaptureAsync(frame, Token);
                defaultPixels = img.Pixels.ToArray();
            }

            await using (var tintedRenderer = new D3D12ViewRenderer(
                request,
                stylePresets: presetCatalog,
                styleCatalog: viewCatalog,
                pluginBindings: [outlineTintBinding],
                styleGlobalParameters: globalParams))
            {
                Assert.False(tintedRenderer.IsWarp);
                using var img = await tintedRenderer.CaptureAsync(frame, Token);
                tintedPixels = img.Pixels.ToArray();
            }

            Assert.NotEqual(defaultPixels, tintedPixels);
            Assert.True(MeanRgbDifference(defaultPixels, tintedPixels) > 0.2,
                "ink-outline-tint must visibly tint CharacterOutline pixels.");
        }
    }

    [Fact]
    public async Task Api2ShowcasePlugin_RenderingExtensionsConvertCleanlyToD3D12Descriptors()
    {
        var (service, tempDir) = await CreateShowcasePluginServiceAsync();
        try
        {
            var effects = service.PostProcessEffects.SelectMany(p => p.Value.GetEffects()).ToArray();
            var effect = Assert.Single(effects, e => e.EffectId == "api2-showcase-warm-vignette");
            var skies = service.SkyEnvironments.SelectMany(p => p.Value.GetEnvironments()).ToArray();
            var sky = Assert.Single(skies, s => s.EnvironmentId == "api2-showcase-studio-sky");

            var scene = TwoMaterialSkyFixture();
            var stack = D3D12PostProcessPluginAdapter.BuildStack(
                scene,
                renderWidth: 64,
                renderHeight: 64,
                displayWidth: 64,
                displayHeight: 64,
                timeSeconds: 0.5f,
                frameIndex: 1u,
                service.CurrentPostProcessCatalog,
                [new PostProcessEntrySnapshot(effect.EffectId, Enabled: true)]);
            Assert.NotNull(stack);
            stack!.Validate(scene);
            var ppDesc = Assert.Single(stack.Effects);
            Assert.Equal(D3D12PostProcessHookPoint.AfterToneCurve, ppDesc.HookPoint);
            Assert.Equal(2, ppDesc.SubPasses.Count);

            var offDesc = D3D12SkyPluginAdapter.BuildDescriptor(
                scene, 0f, 0u, service.CurrentSkyCatalog, new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: sky.EnvironmentId));
            Assert.False(offDesc.Enabled);

            var onDesc = D3D12SkyPluginAdapter.BuildDescriptor(
                scene, 0f, 0u, service.CurrentSkyCatalog, new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: sky.EnvironmentId));
            onDesc.Validate(scene.Surface.Snapshot.Materials.Count);
            Assert.True(onDesc.Enabled);
            Assert.Equal(D3D12SkyEnvironmentSourceKind.Procedural, onDesc.SourceKind);
            Assert.False(onDesc.AllowCharacterDiffuseAmbient);
            Assert.False(string.IsNullOrWhiteSpace(onDesc.ProceduralHlslSource));
        }
        finally
        {
            await service.DisposeAsync();
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task Api2ShowcasePluginShaders_CompileViaFxcAndExecuteCleanlyOnD3D12()
    {
        var (service, tempDir) = await CreateShowcasePluginServiceAsync();
        try
        {
            const string effectId = "api2-showcase-warm-vignette";
            const string skyId = "api2-showcase-studio-sky";

            var ppCatalog = service.CurrentPostProcessCatalog;
            var skyCatalog = service.CurrentSkyCatalog;
            var scene = TwoMaterialSkyFixture();
            var plan = new OfflineFramePlan(64, 64, new(30), 0, 4);
            var offline = new OfflineFrame(plan.GetSample(0), 64, 64, scene, null, null, null);

            await using var renderer = new D3D12ViewRenderer(
                new ViewRenderRequest(64, 64),
                postProcessCatalog: ppCatalog,
                postProcessStack: [new PostProcessEntrySnapshot(effectId, Enabled: false)],
                skyCatalog: skyCatalog,
                skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: skyId));
            Assert.False(renderer.IsWarp);

            using var baselineLease = await renderer.CaptureAsync(offline, Token);
            byte[] baseline = baselineLease.Pixels.ToArray();
            Assert.Equal(0, renderer.Statistics!.PluginPostProcessDrawCalls);
            Assert.Equal(0, renderer.Statistics!.SkyBackgroundDrawCalls);

            // 1. Enable ShowcaseWarmVignetteEffect (2-pass AfterToneCurve space2) -> FXC ps_5_1 compile + D3D12 GPU draw
            var ppParams = new StyleMaterialBindingData(
                effectId,
                "default",
                NumberValues: new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["tintStrength"] = 0.85,
                    ["vignetteStrength"] = 0.90,
                }),
                VectorValues: new ReadOnlyDictionary<string, float[]>(new Dictionary<string, float[]>(StringComparer.Ordinal)
                {
                    ["tintColor"] = [1.0f, 0.35f, 0.20f],
                }));
            await renderer.UpdatePostProcessStackAsync([new PostProcessEntrySnapshot(effectId, Enabled: true, Parameters: ppParams)], Token);
            using var ppLease = await renderer.CaptureAsync(offline, Token);
            byte[] ppPixels = ppLease.Pixels.ToArray();
            Assert.Equal(2, renderer.Statistics!.PluginPostProcessDrawCalls);
            Assert.True(MeanRgbDifference(baseline, ppPixels) > 5.0,
                "ShowcaseWarmVignetteEffect must visibly tint/vignette rendered output.");

            await renderer.UpdatePostProcessStackAsync([new PostProcessEntrySnapshot(effectId, Enabled: false)], Token);
            using var ppOffLease = await renderer.CaptureAsync(offline, Token);
            Assert.Equal(baseline, ppOffLease.Pixels.ToArray());

            // 2. Enable ShowcaseStudioSkyDefinition (Procedural space2 + MdaPrimaryLight*) -> FXC ps_5_1 bake + D3D12 GPU draw
            var skyParams = new StyleMaterialBindingData(
                skyId,
                "default",
                NumberValues: new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["sunGlow"] = 1.0,
                }),
                VectorValues: new ReadOnlyDictionary<string, float[]>(new Dictionary<string, float[]>(StringComparer.Ordinal)
                {
                    ["zenithColor"] = [0.05f, 0.85f, 0.20f],
                    ["horizonColor"] = [0.10f, 0.75f, 0.35f],
                }));
            await renderer.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: skyId, Parameters: skyParams), Token);
            using var skyLease = await renderer.CaptureAsync(offline, Token);
            byte[] skyPixels = skyLease.Pixels.ToArray();
            Assert.Equal(1, renderer.Statistics!.SkyBackgroundDrawCalls);
            Assert.True(skyPixels[1] > baseline[1] + 100, $"Expected procedural green sky background > baseline+100, got baseG={baseline[1]}, skyG={skyPixels[1]}.");

            // Left quad (Character) must remain isolated (AllowCharacterDiffuseAmbient=false); Right quad (Environment) receives sky diffuse.
            int charIdx = (32 * 64 + 48) * 4;
            int envIdx = (32 * 64 + 16) * 4;
            Assert.Equal(baseline[charIdx + 0], skyPixels[charIdx + 0]);
            Assert.Equal(baseline[charIdx + 1], skyPixels[charIdx + 1]);
            Assert.Equal(baseline[charIdx + 2], skyPixels[charIdx + 2]);
            Assert.True(skyPixels[envIdx + 1] > baseline[envIdx + 1] + 5,
                $"Environment material should receive ShowcaseStudioSky diffuse: baseG={baseline[envIdx + 1]}, skyG={skyPixels[envIdx + 1]}");

            await renderer.UpdateSkyEnvironmentAsync(new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: skyId), Token);
            using var skyOffLease = await renderer.CaptureAsync(offline, Token);
            Assert.Equal(baseline, skyOffLease.Pixels.ToArray());
        }
        finally
        {
            await service.DisposeAsync();
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task<(EditorPluginService Service, string TempDir)> CreateShowcasePluginServiceAsync()
    {
        string showcaseRoot = Path.Combine(AppContext.BaseDirectory, "ExampleShowcasePlugins");
        string tempDir = Path.Combine(AppContext.BaseDirectory, "showcase-test-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var service = new EditorPluginService(
            showcaseRoot,
            Path.Combine(tempDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 1, 22), 2, "en"),
            defaultEnabledPluginIds: ["mda.examples.api2-showcase"],
            settingsDirectory: Path.Combine(tempDir, "settings"));
        await service.InitializeAsync(Token);
        var info = Assert.Single(service.Manager.Plugins, p => p.Id == "mda.examples.api2-showcase");
        Assert.Equal(PluginState.Active, info.State);
        return (service, tempDir);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static OriginalFrameScene OutlineFixture(bool characterOutline)
    {
        const float h = 0.6f;
        SceneVertex[] vertices =
        [
            new(new(-h, -h, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( h, -h, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( h,  h, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-h,  h, 0f), -Vector3.UnitZ, new(0, 0)),
            new(new(-h, -h, 0.35f), Vector3.Normalize(new(-h, -h, -0.25f)), new(0, 1)),
            new(new( h, -h, 0.35f), Vector3.Normalize(new( h, -h, -0.25f)), new(1, 1)),
            new(new( h,  h, 0.35f), Vector3.Normalize(new( h,  h, -0.25f)), new(1, 0)),
            new(new(-h,  h, 0.35f), Vector3.Normalize(new(-h,  h, -0.25f)), new(0, 0)),
        ];
        byte[] white = [255, 255, 255, 255];
        var s = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7],
            [new("mat0", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
            [new("white", 1, 1, white)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);
        var surface = new OriginalStyleScene(s, [new(Vector3.One, DoubleSided: false)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
        var outlineVerts = s.Vertices.ToArray().Select(v => new OriginalOutlineVertex(
            v.Position,
            Vector3.Normalize(new Vector3(v.Position.X, v.Position.Y, 0)),
            OriginalOutlineVertexMode.Expand,
            1f,
            0)).ToArray();
        var outlineData = new OriginalOutlineData(outlineVerts, [new(0.22f, new Vector4(0.8f, 0.8f, 0.8f, 1f), true)]);
        var outlineOpts = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, s.Camera.Eye, 30f, 160f, true);
        var matFlags = characterOutline
            ? new OriginalFrameMaterialFlags(true, true, true) { CharacterOutlineStyle = new CharacterOutlineStyle(0.22f, Vector4.UnitW, true) }
            : new OriginalFrameMaterialFlags(true, true, true) { OutlineWidthScale = 1f };
        return new(surface, outlineData, outlineOpts, new(OriginalAlphaBlendMode.Normal, true, false), [matFlags]);
    }

    private static OriginalFrameScene TwoMaterialSkyFixture()
    {
        SceneVertex[] vertices =
        [
            new(new(-1.8f, -0.8f, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(-0.2f, -0.8f, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(-0.2f,  0.8f, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.8f,  0.8f, 0), -Vector3.UnitZ, new(0, 0)),

            new(new(0.2f, -0.8f, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(1.8f, -0.8f, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(1.8f,  0.8f, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(0.2f,  0.8f, 0), -Vector3.UnitZ, new(0, 0)),
        ];
        byte[] gray = [120, 120, 120, 255];
        var scene = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6],
            [
                new("char-mat", 0, 6, Vector4.One, new(0.2f), Vector3.Zero, 10f, 0),
                new("env-mat", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, 0),
            ],
            [new("gray", 1, 1, gray)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);
        var profile = new OriginalStyleProfile(new(0.1f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        var flags = new OriginalFrameMaterialFlags[]
        {
            new(true, true, false) { UseSceneLighting = false },
            new(true, true, false) { UseSceneLighting = true },
        };
        return new(
            new(scene, [new(Vector3.One, DoubleSided: true), new(Vector3.One, DoubleSided: true)], profile),
            options: new(OriginalAlphaBlendMode.Normal, true, false),
            materials: flags);
    }

    private static bool IsConcreteStylePlugin(string name)
        => name.StartsWith("Mda.StylePlugin.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Mda.CustomStylePlugin", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Mda.HelloPlugin", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Mda.Api2ShowcasePlugin", StringComparison.OrdinalIgnoreCase);

    private static bool IsForbiddenPluginOrHostAssembly(string name)
        => name.StartsWith("Mmd.Modern.Plugins", StringComparison.Ordinal)
            || name.Equals("Mmd.Modern.App", StringComparison.Ordinal)
            || IsConcreteStylePlugin(name);

    private static void AssertNoPluginContractTypes(Type type)
    {
        string asmName = type.Assembly.GetName().Name ?? "";
        Assert.False(IsForbiddenPluginOrHostAssembly(asmName),
            $"Public D3D12 API type '{type.FullName}' leaks forbidden assembly '{asmName}'.");
        if (type.HasElementType && type.GetElementType() is { } elem)
            AssertNoPluginContractTypes(elem);
        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
                AssertNoPluginContractTypes(arg);
        }
    }

    private static OriginalFrameScene SphereFixture()
    {
        const int rings = 24, segments = 32;
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();
        for (int r = 0; r <= rings; r++)
        {
            for (int s = 0; s <= segments; s++)
            {
                float theta = MathF.PI * r / rings, phi = 2 * MathF.PI * s / segments;
                var normal = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                vertices.Add(new(normal * .95f, normal, new((float)s / segments, (float)r / rings)));
            }
        }
        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segments; s++)
            {
                uint a = (uint)(r * (segments + 1) + s), b = a + segments + 1;
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        }
        var snapshot = new SceneSnapshot(vertices.ToArray(), indices.ToArray(),
            [new SceneMaterial("body", 0, indices.Count, new(.82f, .52f, .58f, 1), new(.3f, .3f, .3f), Vector3.Zero, 20)],
            camera: new(new(0, 0, -4.5f), Vector3.Zero, Vector3.UnitY, 2.2f, .1f, 20),
            lightDirection: Vector3.Normalize(new(-.65f, .35f, -.6f)));
        return new(
            new(snapshot, [new OriginalStyleMaterialBinding(new(.7f))],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: D3D12OriginalFrameTests.Options());
    }

    private static double MeanRgbDifference(byte[] a, byte[] b)
    {
        long sum = 0;
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i + 3] == 0 && b[i + 3] == 0)
                continue;
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            count++;
        }
        return count == 0 ? 0 : sum / (3.0 * count);
    }
}
