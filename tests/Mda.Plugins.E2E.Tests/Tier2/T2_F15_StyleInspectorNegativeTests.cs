// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F15")]
public sealed class T2_F15_LocalizationNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F15_05_CheckLocalizationScriptRejectsMissingKeyAndMismatchedPlaceholder()
    {
        using var scope = new E2ETempScope();
        string repoRoot = RepoGateRunner.FindRepoRoot();

        string tempScripts = scope.Subdir("scripts");
        string tempLoc = scope.Subdir("src/Mda.App/Assets/Localization");
        File.Copy(Path.Combine(repoRoot, "scripts", "check-localization.py"), Path.Combine(tempScripts, "check-localization.py"));

        string zhJson = File.ReadAllText(Path.Combine(repoRoot, "src", "Mda.App", "Assets", "Localization", "zh-CN.json"));
        string enJson = File.ReadAllText(Path.Combine(repoRoot, "src", "Mda.App", "Assets", "Localization", "en.json"));
        string jaJson = File.ReadAllText(Path.Combine(repoRoot, "src", "Mda.App", "Assets", "Localization", "ja.json"));

        // Remove one key from en.json and corrupt placeholder in ja.json.
        var enNode = JsonNode.Parse(enJson)!.AsObject();
        string removedKey = enNode.First().Key;
        enNode.Remove(removedKey);

        var jaNode = JsonNode.Parse(jaJson)!.AsObject();
        string? placeholderKey = jaNode.FirstOrDefault(p => p.Value?.GetValue<string>().Contains("{0}", StringComparison.Ordinal) == true).Key;
        if (placeholderKey is not null)
            jaNode[placeholderKey] = "no-placeholder-here";

        File.WriteAllText(Path.Combine(tempLoc, "zh-CN.json"), zhJson);
        File.WriteAllText(Path.Combine(tempLoc, "en.json"), enNode.ToJsonString());
        File.WriteAllText(Path.Combine(tempLoc, "ja.json"), jaNode.ToJsonString());

        var psi = new ProcessStartInfo("python", $"\"{Path.Combine(tempScripts, "check-localization.py")}\"")
        {
            WorkingDirectory = scope.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync(Token);
        string stderr = await proc.StandardError.ReadToEndAsync(Token);
        await proc.WaitForExitAsync(Token);

        Assert.Equal(1, proc.ExitCode);
        Assert.Contains(removedKey, stdout + stderr);
        if (placeholderKey is not null)
            Assert.Contains(placeholderKey, stdout + stderr);
    }
}

[Trait("Tier", "Tier2")]
[Trait("Feature", "F15")]
[Collection(E2EUiCollection.Name)]
public sealed class T2_F15_StyleInspectorNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F15_01_MissingPostProcessPluginRendersGrayedCannotEnableAndPreservesParamsOnSave()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    using var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
                    ws.PackageCacheDirectory = scope.Subdir("ws-cache");
                    ws.PhysicsProviderFactory = () => new NoPhysicsProvider();

                    var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(ws, PluginCapabilities.All.ToArray());
                    await wsSvc.EditAsync("SeedMissingFx", tx =>
                    {
                        tx.SetPostProcessStack([new PostProcessEntryConfig("missing.fx", Enabled: true, new StyleMaterialBindingData("missing.fx", "default", NumberValues: new Dictionary<string, double> { ["gain"] = 0.65 }))]);
                        return ValueTask.CompletedTask;
                    }, Token);
                    string pma1 = scope.FilePath("missing-fx.pma");
                    ws.Save(pma1, Token);

                    ws.Open(pma1, Token);
                    var inspector = new EditorStyleInspectorViewModel();
                    inspector.AttachWorkspace(ws);
                    inspector.Refresh(ws.Session, null, canEditValue: true, hasProjectValue: true);

                    var row = Assert.Single(inspector.PostProcessEntries);
                    Assert.True(row.IsPluginMissing);
                    Assert.False(row.HasParameters);
                    Assert.Equal(0.65, row.ParameterData!.NumberValues!["gain"]);

                    string pma2 = scope.FilePath("missing-fx-saved.pma");
                    ws.Save(pma2, Token);
                    Assert.Contains(PmaProjectStore.PostProcessStackExtensionName, SyntheticAssetBuilders.GetOptionalExtensionKeys(pma2));
                }
                finally
                {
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
    public async Task T2_F15_02_MissingSkyProviderDisplaysFallbackIndicatorWithoutCrashingStyleInspector()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    using var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
                    ws.PackageCacheDirectory = scope.Subdir("ws-cache");
                    ws.PhysicsProviderFactory = () => new NoPhysicsProvider();

                    var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(ws, PluginCapabilities.All.ToArray());
                    await wsSvc.EditAsync("SeedMissingSky", tx =>
                    {
                        tx.SetSkyEnvironment(new SkyEnvironmentConfig(Enabled: true, EnvironmentId: "missing.sky"));
                        return ValueTask.CompletedTask;
                    }, Token);
                    string pma = scope.FilePath("missing-sky.pma");
                    ws.Save(pma, Token);

                    ws.Open(pma, Token);
                    var inspector = new EditorStyleInspectorViewModel();
                    inspector.AttachWorkspace(ws);
                    inspector.Refresh(ws.Session, null, canEditValue: true, hasProjectValue: true);

                    Assert.True(inspector.IsSkyPluginMissing);
                }
                finally
                {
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
    public async Task T2_F15_03_EditorPluginsWindowRendersZeroCapabilityAndFullCapabilityRowsCleanly()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    string root = scope.Subdir("plugins");
                    const string emptyPluginSrc = """
                        using System.Threading;
                        using System.Threading.Tasks;
                        using Yukiori.Plugins.Contracts;
                        namespace E2E.EmptyCaps;
                        public sealed class EmptyPlugin : IMdaPlugin
                        {
                            public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                            public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                        }
                        """;

                    await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                        Path.Combine(root, "e2e.zero-caps"),
                        new PluginManifestSpec
                        {
                            Id = "e2e.zero-caps",
                            Name = "Zero Caps",
                            EntryAssembly = "E2E.ZeroCaps.dll",
                            EntryType = "E2E.EmptyCaps.EmptyPlugin",
                            Capabilities = []
                        },
                        emptyPluginSrc,
                        cancellationToken: Token);

                    await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                        Path.Combine(root, "e2e.full-caps"),
                        new PluginManifestSpec
                        {
                            Id = "e2e.full-caps",
                            Name = "Full Caps",
                            EntryAssembly = "E2E.FullCaps.dll",
                            EntryType = "E2E.EmptyCaps.EmptyPlugin",
                            Capabilities = PluginCapabilities.All.ToArray()
                        },
                        emptyPluginSrc,
                        cancellationToken: Token);

                    await using var service = new EditorPluginService(
                        root, scope.FilePath("plugins/enabled.json"),
                        new PluginHostInfo(new Version(0, 2, 0), 3, "en"));
                    await service.InitializeAsync(Token);

                    var pluginsWin = new EditorPluginsWindow(window, service);
                    pluginsWin.Show();
                    var list = HeadlessUiHarness.FindNamed<ListBox>(pluginsWin, "InstalledPlugins");
                    Assert.Equal(2, list.ItemCount);
                    list.SelectedIndex = 0;
                    HeadlessUiHarness.PumpUi();
                    list.SelectedIndex = 1;
                    HeadlessUiHarness.PumpUi();

                    var unresolved = HeadlessUiHarness.FindAll<TextBlock>(pluginsWin)
                        .Where(static t => t.Text?.Contains("Mda.Text.", StringComparison.Ordinal) == true)
                        .ToArray();
                    Assert.Empty(unresolved);
                    pluginsWin.Close();
                }
                finally
                {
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
    public async Task T2_F15_04_StyleInspectorOutOfRangeNumericInputsClampWithoutNanPropagation()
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
                    string root = scope.Subdir("plugins");
                    await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
                        Path.Combine(root, "e2e.clamp-style"),
                        new PluginManifestSpec
                        {
                            Id = "e2e.clamp-style",
                            Name = "Clamp Style",
                            EntryAssembly = "E2E.ClampStyle.dll",
                            EntryType = "E2E.ClampStyle.ClampStylePlugin",
                            Capabilities = [PluginCapabilities.RenderingStyles],
                            ProvidesStyles = ["e2e.style"]
                        },
                        """
                        using System.Collections.Generic;
                        using System.Threading;
                        using System.Threading.Tasks;
                        using Yukiori.Plugins.Contracts;
                        namespace E2E.ClampStyle;
                        public sealed class ClampStyleDef : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
                        {
                            public override string StyleId => "e2e.style";
                            public override LocalizedText DisplayName => LocalizedText.From("E2E Clamp Style");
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
                        public sealed class ClampStylePlugin : IMdaPlugin, IRenderingStyleProvider
                        {
                            public ValueTask StartAsync(IPluginContext c, CancellationToken ct) { c.RegisterExtension(PluginCapabilities.RenderingStyles, "e2e.style", this); return ValueTask.CompletedTask; }
                            public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                            public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [new ClampStyleDef()];
                        }
                        """,
                        cancellationToken: Token);

                    await using var svc = new EditorPluginService(
                        root, scope.FilePath("plugins/enabled.json"),
                        new PluginHostInfo(new Version(0, 2, 0), 3, "en"));
                    await svc.InitializeAsync(Token);

                    shell.Workspace.PackageCacheDirectory = scope.Subdir("ws-cache");
                    shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();
                    var model = SyntheticAssetBuilders.CreateMinimalPmxModel();
                    string modelDir = scope.Subdir("model");
                    string pmxPath = Path.Combine(modelDir, "actor.pmx");
                    File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
                    File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220));
                    shell.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token), ModelRole.Character);

                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.clamp-style", Token)).Succeeded);
                    Assert.True(shell.Workspace.SetDefaultRenderingStyle(new RenderingPresetReference("e2e.style")));
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    var host = HeadlessUiHarness.FindNamed<ContentControl>(window, "StyleGlobalParametersHost");
                    Assert.NotNull(host.Content);
                    var num = host.GetVisualDescendants().OfType<EditorNumericUpDown>().First();

                    num.Value = -100m;
                    HeadlessUiHarness.PumpUi();
                    double valLow = shell.Workspace.StyleGlobalParameters["e2e.style"].NumberValues!["saturationScale"];
                    Assert.False(double.IsNaN(valLow));
                    Assert.InRange(valLow, 0.0, 2.0);

                    num.Value = 99999m;
                    HeadlessUiHarness.PumpUi();
                    double valHigh = shell.Workspace.StyleGlobalParameters["e2e.style"].NumberValues!["saturationScale"];
                    Assert.False(double.IsNaN(valHigh));
                    Assert.InRange(valHigh, 0.0, 2.0);

                    // NaN input falls back cleanly to DefaultNumber without propagating NaN.
                    var descriptors = new[]
                    {
                        new StyleParameterDescriptor("saturationScale", LocalizedText.From("Saturation Scale"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 2.0)
                    };
                    var sanitized = EditorPluginUiRenderer.BuildBindingDataFromValues(
                        "e2e.style",
                        "global",
                        descriptors,
                        new Dictionary<string, object?> { ["saturationScale"] = double.NaN });
                    Assert.Equal(1.0, sanitized.NumberValues!["saturationScale"]);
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
}
