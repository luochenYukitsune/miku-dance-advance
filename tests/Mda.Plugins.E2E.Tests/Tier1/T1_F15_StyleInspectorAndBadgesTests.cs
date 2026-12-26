// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F15")]
public sealed class T1_F15_LocalizationGateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F15_05_CheckLocalizationScriptPassesZeroMissingKeysOrBrokenReferences()
    {
        var (exitCode, stdout, stderr) = await RepoGateRunner.RunCheckLocalizationAsync(Token);
        Assert.True(exitCode == 0, $"check-localization.py failed (exit {exitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }
}

[Trait("Tier", "Tier1")]
[Trait("Feature", "F15")]
[Collection(E2EUiCollection.Name)]
public sealed class T1_F15_StyleInspectorAndBadgesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F15_01_StyleInspectorUpdatesStyleGlobalParametersWithUndoAndReset()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateRenderingFixturesServiceAsync(scope, includeStyle: true);
                    SeedWorkspaceModel(shell.Workspace, scope);
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.style-host", Token)).Succeeded);
                    Assert.True(shell.Workspace.SetDefaultRenderingStyle(new RenderingPresetReference("e2e.style")));
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    var inspector = shell.StyleInspector;
                    Assert.True(inspector.HasStyleGlobalParameters);
                    inspector.UpdateStyleGlobalParameters(new StyleMaterialBindingData(
                        "e2e.style",
                        "global",
                        NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["saturationScale"] = 1.85 }));
                    Assert.Equal(1.85, shell.Workspace.StyleGlobalParameters["e2e.style"].NumberValues!["saturationScale"]);

                    inspector.ResetStyleGlobalParameters();
                    Assert.False(shell.Workspace.StyleGlobalParameters.ContainsKey("e2e.style"));
                    Assert.True(shell.Workspace.Undo());
                    Assert.Equal(1.85, shell.Workspace.StyleGlobalParameters["e2e.style"].NumberValues!["saturationScale"]);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F15_02_StyleInspectorReordersTogglesAndEditsPostProcessStack()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateRenderingFixturesServiceAsync(scope, includePostProcess: true);
                    SeedWorkspaceModel(shell.Workspace, scope);
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.pp-host", Token)).Succeeded);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    var inspector = shell.StyleInspector;
                    inspector.AddPostProcessEffect("fx.1");
                    inspector.AddPostProcessEffect("fx.2");
                    inspector.SetPostProcessEntryEnabled(0, false);
                    inspector.MovePostProcessEntry(1, -1);
                    inspector.UpdatePostProcessEntryParameters(0, new StyleMaterialBindingData(
                        "fx.2",
                        "postprocess",
                        NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["intensity"] = 0.77 }));

                    var stack = shell.Workspace.PostProcessStack;
                    Assert.Equal(["fx.2", "fx.1"], stack.Select(static e => e.EffectId).ToArray());
                    Assert.False(stack[1].Enabled);
                    Assert.Equal(0.77, stack[0].Parameters!.NumberValues!["intensity"]);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F15_03_StyleInspectorConfiguresSkyToggleProviderModeAndMarksProjectDirty()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateRenderingFixturesServiceAsync(scope, includeSky: true);
                    SeedWorkspaceModel(shell.Workspace, scope);
                    shell.Workspace.Save(scope.FilePath("seed-sky.pma"), Token);
                    Assert.False(shell.Workspace.IsDirty);

                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.sky-host", Token)).Succeeded);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    var inspector = shell.StyleInspector;
                    inspector.SkyEnabled = true;
                    inspector.SelectedSkyChoice = Assert.Single(inspector.AvailableSkyEnvironments, static c => c.EnvironmentId == "e2e.sky.procedural");
                    inspector.UpdateSkyParameters(new StyleMaterialBindingData(
                        "e2e.sky.procedural",
                        "sky",
                        NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["turbidity"] = 3.5 }));

                    Assert.True(shell.Workspace.SkyEnvironment.Enabled);
                    Assert.Equal("e2e.sky.procedural", shell.Workspace.SkyEnvironment.EnvironmentId);
                    Assert.Equal(3.5, shell.Workspace.SkyEnvironment.Parameters!.NumberValues!["turbidity"]);
                    Assert.True(shell.Workspace.IsDirty);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F15_04_EditorPluginsWindowRendersLocalizedCapabilityBadgesInAllThreeLanguages()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                using var scope = new E2ETempScope();
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    string root = scope.Subdir("plugins");
                    await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                        Path.Combine(root, "e2e.all-caps"),
                        new PluginManifestSpec
                        {
                            Id = "e2e.all-caps",
                            Name = "All Caps Plugin",
                            EntryAssembly = "E2E.AllCaps.dll",
                            EntryType = "E2E.AllCaps.AllCapsPlugin",
                            Capabilities = PluginCapabilities.All.ToArray()
                        },
                        """
                        using System.Threading;
                        using System.Threading.Tasks;
                        using Yukiori.Plugins.Contracts;
                        namespace E2E.AllCaps;
                        public sealed class AllCapsPlugin : IMdaPlugin
                        {
                            public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                            public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                        }
                        """,
                        cancellationToken: Token);

                    await using var service = new EditorPluginService(
                        root, scope.FilePath("plugins/enabled.json"),
                        new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
                        tracksAppLanguage: true);
                    await service.InitializeAsync(Token);
                    Assert.True((await service.EnablePluginAsync("e2e.all-caps", Token)).Succeeded);

                    foreach (string lang in new[] { "zh-CN", "en", "ja" })
                    {
                        HeadlessUiHarness.SetLanguage(lang);
                        var pluginsWin = new EditorPluginsWindow(window, service);
                        pluginsWin.Show();
                        var list = HeadlessUiHarness.FindNamed<ListBox>(pluginsWin, "InstalledPlugins");
                        Assert.Single(list.Items!);
                        list.SelectedIndex = 0;
                        HeadlessUiHarness.PumpUi();

                        var texts = HeadlessUiHarness.FindAll<TextBlock>(pluginsWin)
                            .Select(static t => t.Text)
                            .Where(static t => !string.IsNullOrEmpty(t))
                            .ToHashSet(StringComparer.Ordinal);
                        Assert.All(PluginCapabilities.All, cap =>
                        {
                            string key = CapabilityResourceKey(cap);
                            string label = EditorLocalization.Text(key);
                            Assert.NotEqual(key, label);
                            Assert.DoesNotContain(cap, texts);
                            Assert.Contains(label, texts);
                        });
                        pluginsWin.Close();
                    }
                }
                finally
                {
                    EditorLocalization.SetLanguage(prevLang);
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    private static void SeedWorkspaceModel(EditorProjectWorkspace ws, E2ETempScope scope)
    {
        ws.PackageCacheDirectory = scope.Subdir("ws-cache-" + Guid.NewGuid().ToString("N"));
        ws.PhysicsProviderFactory = () => new NoPhysicsProvider();

        var model = SyntheticAssetBuilders.CreateMinimalPmxModel();
        string modelDir = scope.Subdir("model-" + Guid.NewGuid().ToString("N"));
        string pmxPath = Path.Combine(modelDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
        ws.AddModel(pmxPath, asset, ModelRole.Character);
    }

    private static async Task<EditorPluginService> CreateRenderingFixturesServiceAsync(
        E2ETempScope scope,
        bool includeStyle = false,
        bool includePostProcess = false,
        bool includeSky = false)
    {
        string pluginsRoot = scope.Subdir("plugins");

        if (includeStyle)
        {
            await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                Path.Combine(pluginsRoot, "e2e.style-host"),
                new PluginManifestSpec
                {
                    Id = "e2e.style-host",
                    Name = "E2E Style Host",
                    EntryAssembly = "E2E.StyleHost.dll",
                    EntryType = "E2E.StyleHost.StylePlugin",
                    Capabilities = [PluginCapabilities.RenderingStyles],
                    ProvidesStyles = ["e2e.style"]
                },
                """
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Yukiori.Plugins.Contracts;
                namespace E2E.StyleHost;
                public sealed class StyleDef : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
                {
                    public override string StyleId => "e2e.style";
                    public override LocalizedText DisplayName => LocalizedText.From("E2E Style");
                    public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
                    public override IReadOnlyList<StyleParameterDescriptor> StyleParameters =>
                        [new StyleParameterDescriptor("saturationScale", LocalizedText.From("Saturation Scale"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 2.0, Step: 0.05)];
                    public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
                    [
                        new StyleV2ShaderModule(
                            "default",
                            "MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) { return EvaluateBuiltInModernV2Surface(input); }",
                            StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                            StyleV2SurfaceFeatures.CustomSurfaceEval)
                    ];
                    public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
                        => new("default", new StyleV2MaterialSurfaceContract(semanticRole));
                }
                public sealed class StylePlugin : IMdaPlugin, IRenderingStyleProvider
                {
                    public ValueTask StartAsync(IPluginContext c, CancellationToken ct) { c.RegisterExtension(PluginCapabilities.RenderingStyles, "e2e.style", this); return ValueTask.CompletedTask; }
                    public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                    public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [new StyleDef()];
                }
                """,
                cancellationToken: Token);
        }

        if (includePostProcess)
        {
            await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                Path.Combine(pluginsRoot, "e2e.pp-host"),
                new PluginManifestSpec
                {
                    Id = "e2e.pp-host",
                    Name = "E2E PP Host",
                    EntryAssembly = "E2E.PpHost.dll",
                    EntryType = "E2E.PpHost.PpPlugin",
                    Capabilities = [PluginCapabilities.RenderingPostProcess]
                },
                """
                using System;
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Yukiori.Plugins.Contracts;
                namespace E2E.PpHost;
                public sealed class FxDef(string id) : IPostProcessEffectDefinition
                {
                    public string EffectId => id;
                    public LocalizedText DisplayName => LocalizedText.From(id);
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public PostProcessHookPoint HookPoint => PostProcessHookPoint.FinalOutput;
                    public bool NeedsSceneDepth => false;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters =>
                        [new StyleParameterDescriptor("intensity", LocalizedText.From("Intensity"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 2.0, Step: 0.05)];
                    public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                        [new PostProcessSubPassDefinition("p0", "float4 PSMain(MdaPostProcessVSOut v):SV_Target{return MdaSampleSceneColor(v.Uv);}")];
                    public PostProcessRenderData BuildRenderData(PostProcessBuildContext ctx) => new([new PostProcessSubPassDrawData("p0")]);
                }
                public sealed class PpPlugin : IMdaPlugin, IPostProcessEffectProvider
                {
                    public ValueTask StartAsync(IPluginContext c, CancellationToken ct) { c.RegisterExtension(PluginCapabilities.RenderingPostProcess, "pp", this); return ValueTask.CompletedTask; }
                    public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                    public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => [new FxDef("fx.1"), new FxDef("fx.2")];
                }
                """,
                cancellationToken: Token);
        }

        if (includeSky)
        {
            await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                Path.Combine(pluginsRoot, "e2e.sky-host"),
                new PluginManifestSpec
                {
                    Id = "e2e.sky-host",
                    Name = "E2E Sky Host",
                    EntryAssembly = "E2E.SkyHost.dll",
                    EntryType = "E2E.SkyHost.SkyPlugin",
                    Capabilities = [PluginCapabilities.RenderingEnvironment]
                },
                """
                using System;
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Yukiori.Plugins.Contracts;
                namespace E2E.SkyHost;
                public sealed class SkyDef : ISkyEnvironmentDefinition
                {
                    public string EnvironmentId => "e2e.sky.procedural";
                    public LocalizedText DisplayName => LocalizedText.From("E2E Procedural Sky");
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters =>
                        [new StyleParameterDescriptor("turbidity", LocalizedText.From("Turbidity"), StyleParameterKind.Float, DefaultNumber: 2.0, MinNumber: 1.0, MaxNumber: 10.0, Step: 0.1)];
                    public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext ctx) =>
                        new(SkyEnvironmentSourceKind.Procedural, ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir){return float3(0.4,0.6,1.0);}");
                }
                public sealed class SkyPlugin : IMdaPlugin, ISkyEnvironmentProvider
                {
                    public ValueTask StartAsync(IPluginContext c, CancellationToken ct) { c.RegisterExtension(PluginCapabilities.RenderingEnvironment, "sky", this); return ValueTask.CompletedTask; }
                    public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                    public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => [new SkyDef()];
                }
                """,
                cancellationToken: Token);
        }

        var svc = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, EditorLocalization.CurrentLanguage),
            tracksAppLanguage: true);
        await svc.InitializeAsync(Token);
        return svc;
    }

    private static string CapabilityResourceKey(string capability) => capability switch
    {
        PluginCapabilities.WorkspaceRead => "Mda.Text.Plugins.Capability.WorkspaceRead",
        PluginCapabilities.WorkspaceScene => "Mda.Text.Plugins.Capability.WorkspaceScene",
        PluginCapabilities.WorkspaceMaterials => "Mda.Text.Plugins.Capability.WorkspaceMaterials",
        PluginCapabilities.WorkspaceAnimation => "Mda.Text.Plugins.Capability.WorkspaceAnimation",
        PluginCapabilities.WorkspaceLighting => "Mda.Text.Plugins.Capability.WorkspaceLighting",
        PluginCapabilities.WorkspaceSettings => "Mda.Text.Plugins.Capability.WorkspaceSettings",
        PluginCapabilities.EditorCommands => "Mda.Text.Plugins.Capability.EditorCommands",
        PluginCapabilities.EditorMenus => "Mda.Text.Plugins.Capability.EditorMenus",
        PluginCapabilities.EditorPanels => "Mda.Text.Plugins.Capability.EditorPanels",
        PluginCapabilities.EditorUi => "Mda.Text.Plugins.Capability.EditorUi",
        PluginCapabilities.RenderingStyles => "Mda.Text.Plugins.Capability.RenderingStyles",
        PluginCapabilities.RenderingPostProcess => "Mda.Text.Plugins.Capability.RenderingPostProcess",
        PluginCapabilities.RenderingEnvironment => "Mda.Text.Plugins.Capability.RenderingEnvironment",
        PluginCapabilities.IoImporters => "Mda.Text.Plugins.Capability.IoImporters",
        PluginCapabilities.IoExporters => "Mda.Text.Plugins.Capability.IoExporters",
        PluginCapabilities.ExportFrameProcessors => "Mda.Text.Plugins.Capability.ExportFrameProcessors",
        PluginCapabilities.RequestPng => "Mda.Text.Plugins.Capability.RequestPng",
        PluginCapabilities.ExportSinks => "Mda.Text.Plugins.Capability.ExportSinks",
        PluginCapabilities.EditorEvents => "Mda.Text.Plugins.Capability.EditorEvents",
        PluginCapabilities.StorageSettings => "Mda.Text.Plugins.Capability.StorageSettings",
        PluginCapabilities.StorageProject => "Mda.Text.Plugins.Capability.StorageProject",
        _ => throw new ArgumentOutOfRangeException(nameof(capability), capability, null)
    };
}
