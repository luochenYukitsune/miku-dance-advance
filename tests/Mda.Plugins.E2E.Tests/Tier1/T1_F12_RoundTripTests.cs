// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F12")]
public sealed class T1_F12_RoundTripTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F12_05_ReenablingPluginsRebindsPreservedMissingStylePostProcessAndSkyConfig()
    {
        using var scope = new E2ETempScope();
        string pluginRoot = scope.Subdir("plugins");
        string emptyPluginRoot = scope.Subdir("empty-plugins");
        string prefsPath = scope.FilePath("plugins/enabled.json");
        string emptyPrefsPath = scope.FilePath("empty-plugins/enabled.json");

        const string lookdevPluginSource = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.RoundTripLookdev;

            public sealed class RtStyle : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
            {
                public override string StyleId => "e2e.rt.style";
                public override LocalizedText DisplayName => LocalizedText.From("RT Style");
                public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
                public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() => new[]
                {
                    new StyleV2ShaderModule(
                        "default",
                        "MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) { return EvaluateBuiltInModernV2Surface(input); }",
                        StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                        StyleV2SurfaceFeatures.CustomSurfaceEval)
                };
                public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
                    => new("default", new StyleV2MaterialSurfaceContract(semanticRole));
            }

            public sealed class RtStyleProvider : IRenderingStyleProvider
            {
                public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => new IRenderingStyleDefinition[] { new RtStyle() };
            }

            public sealed class RtPostEffect : IPostProcessEffectDefinition
            {
                public string EffectId => "e2e.rt.fx";
                public LocalizedText DisplayName => LocalizedText.From("RT FX");
                public LocalizedText? Description => null;
                public string? Author => "E2E";
                public Version Version => new(1, 0, 0);
                public PostProcessHookPoint HookPoint => PostProcessHookPoint.FinalOutput;
                public bool NeedsSceneDepth => false;
                public IReadOnlyList<StyleParameterDescriptor> Parameters => Array.Empty<StyleParameterDescriptor>();
                public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses()
                    => new[] { new PostProcessSubPassDefinition("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return MdaSampleSceneColor(v.Uv); }") };
                public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
                    => new(new[] { new PostProcessSubPassDrawData("p0") });
            }

            public sealed class RtPostProvider : IPostProcessEffectProvider
            {
                public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => new IPostProcessEffectDefinition[] { new RtPostEffect() };
            }

            public sealed class RtSky : ISkyEnvironmentDefinition
            {
                public string EnvironmentId => "e2e.rt.sky";
                public LocalizedText DisplayName => LocalizedText.From("RT Sky");
                public LocalizedText? Description => null;
                public string? Author => "E2E";
                public Version Version => new(1, 0, 0);
                public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
                public IReadOnlyList<StyleParameterDescriptor> Parameters => Array.Empty<StyleParameterDescriptor>();
                public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context)
                    => new(SkyEnvironmentSourceKind.Procedural, ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.2, 0.4, 0.8); }");
            }

            public sealed class RtSkyProvider : ISkyEnvironmentProvider
            {
                public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => new ISkyEnvironmentDefinition[] { new RtSky() };
            }

            public sealed class RtLookdevPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingStyles, "rt-style", new RtStyleProvider());
                    context.RegisterExtension(PluginCapabilities.RenderingPostProcess, "rt-fx", new RtPostProvider());
                    context.RegisterExtension(PluginCapabilities.RenderingEnvironment, "rt-sky", new RtSkyProvider());
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(pluginRoot, "e2e.rt-lookdev"),
            new PluginManifestSpec
            {
                Id = "e2e.rt-lookdev",
                Name = "RT Lookdev",
                EntryAssembly = "E2E.RoundTripLookdev.dll",
                EntryType = "E2E.RoundTripLookdev.RtLookdevPlugin",
                Capabilities =
                [
                    PluginCapabilities.RenderingStyles,
                    PluginCapabilities.RenderingPostProcess,
                    PluginCapabilities.RenderingEnvironment
                ],
                ProvidesStyles = ["e2e.rt.style"]
            },
            lookdevPluginSource,
            cancellationToken: Token);

        string pma1 = scope.FilePath("proj/initial.pma");
        string pma2 = scope.FilePath("proj/plugin-free-roundtrip.pma");

        // Stage 1: Create project with active style, post-process stack, and sky environment, save .pma.
        await using (var pluginService = new EditorPluginService(
            pluginRoot, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en")))
        {
            await pluginService.InitializeAsync(Token);
            Assert.True((await pluginService.EnablePluginAsync("e2e.rt-lookdev", Token)).Succeeded);
            using var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, pluginService, token: Token);
            var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(ws, PluginCapabilities.All);
            var edit = await wsSvc.EditAsync("SetupLookdev", tx =>
            {
                tx.SetDefaultStyle("e2e.rt.style");
                tx.SetPostProcessStack([new PostProcessEntryConfig("e2e.rt.fx", Enabled: true)]);
                tx.SetSkyEnvironment(new SkyEnvironmentConfig(Enabled: true, EnvironmentId: "e2e.rt.sky"));
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(edit.Succeeded, edit.ErrorMessage);
            ws.Save(pma1, Token);
        }

        // Stage 2: Open with zero plugins installed, rename model, save .pma2.
        await using (var emptyService = new EditorPluginService(
            emptyPluginRoot, emptyPrefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en")))
        {
            await emptyService.InitializeAsync(Token);
            using var cleanWs = new EditorProjectWorkspace
            {
                PackageCacheDirectory = scope.Subdir("open-clean"),
                PhysicsProviderFactory = static () => new NoPhysicsProvider()
            };
            cleanWs.AttachPluginService(emptyService);
            cleanWs.Open(pma1, Token);

            var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(cleanWs, PluginCapabilities.All);
            var snap = await wsSvc.GetSnapshotAsync(Token);
            Assert.True(snap.Scene.PostProcessStack[0].IsPluginMissing);
            Assert.True(snap.Scene.SkyEnvironment.IsPluginMissing);

            var rename = await wsSvc.EditAsync("RenameClean", tx =>
            {
                tx.RenameModel(snap.Scene.Models[0].ObjectId, "EditedWithoutPlugins");
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(rename.Succeeded, rename.ErrorMessage);
            cleanWs.Save(pma2, Token);
        }

        // Stage 3: Re-enable matching plugins and reopen .pma2 -> bindings re-bind immediately.
        await using (var restoredService = new EditorPluginService(
            pluginRoot, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en")))
        {
            await restoredService.InitializeAsync(Token);
            Assert.True((await restoredService.EnablePluginAsync("e2e.rt-lookdev", Token)).Succeeded);
            using var restoredWs = new EditorProjectWorkspace
            {
                PackageCacheDirectory = scope.Subdir("open-restored"),
                PhysicsProviderFactory = static () => new NoPhysicsProvider()
            };
            restoredWs.AttachPluginService(restoredService);
            restoredWs.Open(pma2, Token);

            var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(restoredWs, PluginCapabilities.All);
            var snap = await wsSvc.GetSnapshotAsync(Token);

            Assert.Equal("EditedWithoutPlugins", snap.Scene.Models[0].Name);
            Assert.Equal("e2e.rt.style", snap.Scene.Styles.DefaultStyleId);
            Assert.Equal("e2e.rt.fx", snap.Scene.PostProcessStack[0].EffectId);
            Assert.Equal("e2e.rt.sky", snap.Scene.SkyEnvironment.EnvironmentId);
            Assert.False(snap.Scene.PostProcessStack[0].IsPluginMissing);
            Assert.False(snap.Scene.SkyEnvironment.IsPluginMissing);
        }
    }
}
