// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier5;

[Trait("Tier", "Tier5")]
public sealed class T5_AdversarialHeadlessHardeningTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T5_01_LightingAndRenderStateOnlyEditAsyncPreservesPhysicsAndRenderBinding()
    {
        using var scope = new E2ETempScope();
        var physicsTracker = new TrackingPhysicsProvider();
        string modelDir = scope.Subdir("model");
        var baseModel = SyntheticAssetBuilders.CreateMinimalPmxModel("phys-t5");
        var rigidModel = new PmxModel
        {
            Header = baseModel.Header,
            Name = baseModel.Name,
            EnglishName = baseModel.EnglishName,
            Comment = baseModel.Comment,
            EnglishComment = baseModel.EnglishComment,
            Vertices = baseModel.Vertices,
            Faces = baseModel.Faces,
            Textures = baseModel.Textures,
            Materials = baseModel.Materials,
            Bones = baseModel.Bones,
            Morphs = baseModel.Morphs,
            DisplayFrames = baseModel.DisplayFrames,
            RigidBodies =
            [
                new PmxRigidBody
                {
                    Name = "rb-0",
                    EnglishName = "rb-0",
                    BoneIndex = 0,
                    Group = 0,
                    CollisionGroup = 0xFFFF,
                    Shape = PmxRigidBodyShape.Sphere,
                    ShapeSize = new(1, 1, 1),
                    Translation = Vector3.Zero,
                    Rotation = Vector3.Zero,
                    Mass = 1f,
                    TranslationDamping = 0.5f,
                    RotationDamping = 0.5f,
                    Repulsion = 0f,
                    Friction = 0.5f,
                    Operation = PmxRigidBodyOperation.Dynamic
                }
            ],
            Joints = [],
            SoftBodies = []
        };
        string pmxPath = Path.Combine(modelDir, "phys-t5.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(rigidModel));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 200, 200, 255));

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var shell = new EditorShellViewModel();
                var workspace = shell.Workspace;
                workspace.PackageCacheDirectory = scope.Subdir("pkg-cache");
                workspace.PhysicsProviderFactory = () => physicsTracker;

                var asset = EditorProjectWorkspace.CreateModelAsset(rigidModel, pmxPath, Token);
                Guid modelId = workspace.AddModel(pmxPath, asset, ModelRole.Character);
                HeadlessUiHarness.PumpUi();

                int physicsCreatesAfterLoad = physicsTracker.CreateCount;
                Assert.True(physicsCreatesAfterLoad >= 1);
                long rev0 = shell.RenderBindingRevision;

                var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);

                var res1 = await wsSvc.EditAsync("AddNativeLight + Sky", tx =>
                {
                    tx.AddNativeLight(new NativeLightSnapshot(
                        Guid.NewGuid(), "T5 Light", NativeLightKind.Point, new Vector3(0, 4, -2), Quaternion.Identity, Vector3.One));
                    tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.t5.01"));
                    return ValueTask.CompletedTask;
                }, Token);
                Assert.True(res1.Succeeded, res1.ErrorMessage);
                HeadlessUiHarness.PumpUi();
                Assert.Equal(physicsCreatesAfterLoad, physicsTracker.CreateCount);
                Assert.Equal(rev0, shell.RenderBindingRevision);

                var res2 = await wsSvc.EditAsync("Sky + PP + Globals", tx =>
                {
                    tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.t5.02"));
                    tx.SetPostProcessStack([new PostProcessEntryConfig("fx.t5", true)]);
                    tx.SetStyleGlobalParameters("mmd", new StyleMaterialBindingData(
                        "mmd", "global", NumberValues: new Dictionary<string, double> { ["exposure"] = 1.2 }));
                    return ValueTask.CompletedTask;
                }, Token);
                Assert.True(res2.Succeeded, res2.ErrorMessage);
                HeadlessUiHarness.PumpUi();
                Assert.Equal(physicsCreatesAfterLoad, physicsTracker.CreateCount);
                Assert.Equal(rev0, shell.RenderBindingRevision);

                Assert.True(workspace.Undo());
                HeadlessUiHarness.PumpUi();
                Assert.Equal(rev0, shell.RenderBindingRevision);
                Assert.True(workspace.Redo());
                HeadlessUiHarness.PumpUi();
                Assert.Equal(rev0, shell.RenderBindingRevision);

                var res3 = await wsSvc.EditAsync("Transform model", tx =>
                {
                    tx.SetModelTransform(modelId, new Vector3(1, 0, 0), Quaternion.Identity, 1f);
                    return ValueTask.CompletedTask;
                }, Token);
                Assert.True(res3.Succeeded, res3.ErrorMessage);
                HeadlessUiHarness.PumpUi();
                Assert.True(physicsTracker.CreateCount > physicsCreatesAfterLoad);
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T5_02_ClassicWorkspaceRejectsModernOnlyEditAsyncWithoutStateLeakOrBindFailure()
    {
        using var scope = new E2ETempScope();
        var noOutlineBase = SyntheticAssetBuilders.CreateMinimalPmxModel("classic-t5");
        var noOutlineModel = new PmxModel
        {
            Header = noOutlineBase.Header,
            Name = noOutlineBase.Name,
            EnglishName = noOutlineBase.EnglishName,
            Comment = noOutlineBase.Comment,
            EnglishComment = noOutlineBase.EnglishComment,
            Vertices = noOutlineBase.Vertices,
            Faces = noOutlineBase.Faces,
            Textures = noOutlineBase.Textures,
            Materials = noOutlineBase.Materials.Select(static m => new PmxMaterial
            {
                Name = m.Name,
                EnglishName = m.EnglishName,
                Diffuse = m.Diffuse,
                Specular = m.Specular,
                SpecularPower = m.SpecularPower,
                Ambient = m.Ambient,
                EdgeColor = m.EdgeColor,
                EdgeSize = 0f,
                DrawMode = PmxDrawModeFlags.BothFaces,
                TextureIndex = m.TextureIndex,
                SphereTextureIndex = m.SphereTextureIndex,
                SphereMode = m.SphereMode,
                ToonMode = m.ToonMode,
                ToonTextureIndex = m.ToonTextureIndex,
                Memo = m.Memo,
                FaceVertexCount = m.FaceVertexCount
            }).ToArray(),
            Bones = noOutlineBase.Bones,
            Morphs = noOutlineBase.Morphs,
            DisplayFrames = noOutlineBase.DisplayFrames,
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
        string modelDir = scope.Subdir("classic-model");
        string pmxPath = Path.Combine(modelDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(noOutlineModel));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220, 255));
        using var workspace = new EditorProjectWorkspace(CreateClassicEngineForTest(scope))
        {
            PackageCacheDirectory = scope.Subdir("pkg-cache-classic"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };
        workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(noOutlineModel, pmxPath, Token), ModelRole.Character);
        Assert.Equal(EditorProjectFormat.Classic, workspace.ProjectFormat);
        Assert.NotNull(workspace.CaptureRenderBinding());
        Guid modelId = workspace.Session!.Objects[0].Id;

        string initialPmc = scope.FilePath("out/classic-initial.pmc");
        Directory.CreateDirectory(Path.GetDirectoryName(initialPmc)!);
        workspace.Save(initialPmc, Token);
        Assert.False(workspace.IsDirty);

        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);

        var attempts = new (string Label, Action<IWorkspaceTransaction> Mutate)[]
        {
            ("SetPostProcessStack", tx => tx.SetPostProcessStack([new PostProcessEntryConfig("fx.t5", true)])),
            ("SetSkyEnvironment", tx => tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.t5"))),
            ("SetStyleGlobalParameters", tx => tx.SetStyleGlobalParameters("star-rail", new StyleMaterialBindingData("star-rail", "global"))),
            ("AddNativeLight", tx => tx.AddNativeLight(new NativeLightSnapshot(Guid.NewGuid(), "L", NativeLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One))),
            ("SetDefaultStyle", tx => tx.SetDefaultStyle("star-rail")),
            ("SetModelStyleOverride", tx => tx.SetModelStyleOverride(modelId, "star-rail")),
            ("SetMaterialRole", tx => tx.SetMaterialRole(modelId, 0, StyleMaterialRole.Hair)),
            ("SetMaterialBindings", tx => tx.SetMaterialBindings(modelId, 0, [new StyleMaterialBindingData("star-rail", "hair")]))
        };

        foreach (var (label, mutate) in attempts)
        {
            var res = await wsSvc.EditAsync(label, tx =>
            {
                mutate(tx);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.False(res.Succeeded, $"Classic workspace should reject {label}.");
            Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
        }

        // Also test direct workspace API guards & LightPack interchange guard
        Assert.Throws<NotSupportedException>(() =>
            workspace.SetStyleGlobalParameters("star-rail", new StyleMaterialBindingData("star-rail", "global")));
        Assert.Throws<NotSupportedException>(() =>
            workspace.SetPostProcessStack([new PostProcessEntryConfig("fx.t5", true)]));
        Assert.Throws<NotSupportedException>(() =>
            workspace.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.t5")));

        var lightPackImporter = new InlineImporter(
            "t5.lightpack",
            ImportedAssetKind.LightPack,
            () => new ImportedLightPackAsset(
                "pack",
                [new NativeLightSnapshot(Guid.NewGuid(), "p", NativeLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One)],
                []));
        string dummyPath = scope.FilePath("dummy.lp");
        File.WriteAllText(dummyPath, "lp");
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            EditorPluginInterchangeService.ImportWithPluginAsync(workspace, lightPackImporter, dummyPath, cancellationToken: Token));

        // Verify zero in-memory state leaks and CaptureRenderBinding succeeds cleanly.
        Assert.Empty(workspace.PostProcessStack);
        Assert.False(workspace.SkyEnvironment.Enabled);
        Assert.Null(workspace.SkyEnvironment.EnvironmentId);
        Assert.Empty(workspace.StyleGlobalParameters);
        Assert.Empty(workspace.Session.Lighting.Lights);
        Assert.Equal("mmd", workspace.Session.RenderingStyles.DefaultStyle.StableId);
        Assert.Empty(workspace.MaterialBindings);
        Assert.False(workspace.IsDirty);
        Assert.NotNull(workspace.CaptureRenderBinding());

        string pmcPath = scope.FilePath("out/classic-clean.pmc");
        Directory.CreateDirectory(Path.GetDirectoryName(pmcPath)!);
        workspace.Save(pmcPath, Token);
        string[] keys = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmcPath);
        Assert.DoesNotContain("org.mda.postprocess-stack", keys);
        Assert.DoesNotContain("org.mda.sky-environment", keys);
        Assert.DoesNotContain("org.mda.style-global-parameters", keys);
    }

    [Fact]
    public async Task T5_05_ProjectConversionArchiveOverlapDefersOnExtensionAndPluginResourceCollisions()
    {
        using var scope = new E2ETempScope();
        string pmaPath = scope.FilePath("conv/source.pma");
        string pmcPath = scope.FilePath("conv/mid.pmc");
        string pma2Path = scope.FilePath("conv/restored.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

        // Create Modern .pma with modern-exclusive extension AND modern-exclusive resource
        using (var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token))
        {
            using var storage = new ScopedPluginProjectStorage(ws.PluginStorageBackend, "com.foo");
            await storage.WriteExtensionJsonAsync("data", "{\"ver\":1,\"source\":\"modern\"}", isModernExclusive: true, Token);
            await storage.WriteResourceAsync("lut.bin", new byte[] { 1, 2, 3 }, isModernExclusive: true, Token);
            ws.Save(pmaPath, Token);
        }

        // Convert .pma -> .pmc (archives plugin.com.foo.data and render-resources/plugins/_modern/com.foo/lut.bin)
        var toClassic = PmaProjectStore.ConvertPackage(pmaPath, pmcPath, scope.Subdir("c1"), Token);
        Assert.Contains("plugin.com.foo.data", toClassic.OmittedExtensions);
        Assert.Contains("render-resources/plugins/_modern/com.foo/lut.bin", toClassic.OmittedResources);

        // Mutate .pmc side with overlapping neutral extension + neutral resource
        string pmcEditedPath = scope.FilePath("conv/mid-edited.pmc");
        using (var wsClassic = new EditorProjectWorkspace(CreateClassicEngineForTest(scope)))
        {
            wsClassic.PackageCacheDirectory = scope.Subdir("ws-classic");
            wsClassic.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            wsClassic.Open(pmcPath, Token);
            using var storage = new ScopedPluginProjectStorage(wsClassic.PluginStorageBackend, "com.foo");
            await storage.WriteExtensionJsonAsync("data", "{\"ver\":2,\"source\":\"classic\"}", isModernExclusive: false, Token);
            await storage.WriteResourceAsync("lut.bin", new byte[] { 9, 8, 7 }, isModernExclusive: false, Token);
            wsClassic.Save(pmcEditedPath, Token);
        }

        // Case 1: Both extension & resource collide -> DeferredArchive == true, RestoredArchive == false, classic edits win
        var backToModern = PmaProjectStore.ConvertPackage(pmcEditedPath, pma2Path, scope.Subdir("c2"), Token);
        Assert.True(backToModern.DeferredArchive);
        Assert.False(backToModern.RestoredArchive);

        using (var wsCheck = new EditorProjectWorkspace())
        {
            wsCheck.PackageCacheDirectory = scope.Subdir("ws-check1");
            wsCheck.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            wsCheck.Open(pma2Path, Token);
            using var storage = new ScopedPluginProjectStorage(wsCheck.PluginStorageBackend, "com.foo");
            string? extJson = await storage.ReadExtensionJsonAsync("data", Token);
            byte[]? lutBytes = await storage.ReadResourceAsync("lut.bin", Token);
            Assert.Contains("\"classic\"", extJson, StringComparison.Ordinal);
            Assert.Equal(new byte[] { 9, 8, 7 }, lutBytes);
        }
        Assert.Contains(PmaProjectStore.ConversionExtensionName, SyntheticAssetBuilders.GetOptionalExtensionKeys(pma2Path));

        // Case 2: Resource-only _modern vs neutral collision (no extension collision!)
        string pmaResPath = scope.FilePath("conv/res-only.pma");
        string pmcResPath = scope.FilePath("conv/res-only.pmc");
        string pmcResEditedPath = scope.FilePath("conv/res-only-edited.pmc");
        string pmaRes2Path = scope.FilePath("conv/res-only-restored.pma");
        using (var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token))
        {
            using var storage = new ScopedPluginProjectStorage(ws.PluginStorageBackend, "com.foo");
            await storage.WriteResourceAsync("lut.bin", new byte[] { 1, 2, 3 }, isModernExclusive: true, Token);
            ws.Save(pmaResPath, Token);
        }
        PmaProjectStore.ConvertPackage(pmaResPath, pmcResPath, scope.Subdir("c3"), Token);
        using (var wsClassic = new EditorProjectWorkspace(CreateClassicEngineForTest(scope)))
        {
            wsClassic.PackageCacheDirectory = scope.Subdir("ws-classic2");
            wsClassic.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            wsClassic.Open(pmcResPath, Token);
            using var storage = new ScopedPluginProjectStorage(wsClassic.PluginStorageBackend, "com.foo");
            await storage.WriteResourceAsync("lut.bin", new byte[] { 9, 8, 7 }, isModernExclusive: false, Token);
            wsClassic.Save(pmcResEditedPath, Token);
        }

        var resReport = PmaProjectStore.ConvertPackage(pmcResEditedPath, pmaRes2Path, scope.Subdir("c4"), Token);
        Assert.True(resReport.DeferredArchive);
        Assert.False(resReport.RestoredArchive);

        using (var wsCheck2 = new EditorProjectWorkspace())
        {
            wsCheck2.PackageCacheDirectory = scope.Subdir("ws-check2");
            wsCheck2.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            wsCheck2.Open(pmaRes2Path, Token);
            using var storage = new ScopedPluginProjectStorage(wsCheck2.PluginStorageBackend, "com.foo");
            byte[]? lutBytes = await storage.ReadResourceAsync("lut.bin", Token);
            Assert.Equal(new byte[] { 9, 8, 7 }, lutBytes);
        }
    }

    [Fact]
    public async Task T5_06_ExportFrameProcessorFilterOrderFailureAbortAndConcurrentSeekIsolation()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string p1Dir = scope.Subdir("Plugins/com.e2e.t506.p1");
        string p2Dir = scope.Subdir("Plugins/com.e2e.t506.p2");

        const string procPluginTemplate = """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T506Fixture;

            public sealed class __CLASS__ : IMdaPlugin, IPluginExportFrameProcessor
            {
                public string ProcessorId => "__PROC_ID__";
                public LocalizedText DisplayName => LocalizedText.From("__CLASS__");
                public int Order => __ORDER__;
                public IReadOnlyList<StyleParameterDescriptor> Parameters => [];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.ExportFrameProcessors, "__REG_ID__", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken)
                {
                    if (!string.IsNullOrEmpty(context.OutputDirectory))
                        File.AppendAllText(Path.Combine(context.OutputDirectory, "trace.txt"), $"FRAME:{context.FrameIndex}:__CLASS__:{context.OutputDirectory}" + Environment.NewLine);
                    return ValueTask.CompletedTask;
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            p1Dir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t506.p1",
                Name = "P1",
                EntryAssembly = "T506P1.dll",
                EntryType = "T506Fixture.ProcOnePlugin",
                Capabilities = [PluginCapabilities.ExportFrameProcessors]
            },
            procPluginTemplate.Replace("__CLASS__", "ProcOnePlugin").Replace("__PROC_ID__", "procA").Replace("__REG_ID__", "dup").Replace("__ORDER__", "10"),
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            p2Dir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t506.p2",
                Name = "P2",
                EntryAssembly = "T506P2.dll",
                EntryType = "T506Fixture.ProcTwoPlugin",
                Capabilities = [PluginCapabilities.ExportFrameProcessors]
            },
            procPluginTemplate.Replace("__CLASS__", "ProcTwoPlugin").Replace("__PROC_ID__", "proc-dup-mismatch").Replace("__REG_ID__", "other").Replace("__ORDER__", "-5"),
            cancellationToken: Token);

        // Compile a third plugin whose ProcessorId == "dup" while RegistrationId == "other3" to verify no conflation!
        string p3Dir = scope.Subdir("Plugins/com.e2e.t506.p3");
        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            p3Dir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t506.p3",
                Name = "P3",
                EntryAssembly = "T506P3.dll",
                EntryType = "T506Fixture.ProcThreePlugin",
                Capabilities = [PluginCapabilities.ExportFrameProcessors]
            },
            procPluginTemplate.Replace("__CLASS__", "ProcThreePlugin").Replace("__PROC_ID__", "dup").Replace("__REG_ID__", "other3").Replace("__ORDER__", "-20"),
            cancellationToken: Token);

        var engine = new CpuExportEngine();
        using var workspace = new EditorProjectWorkspace(engine)
        {
            PackageCacheDirectory = scope.Subdir("ws-cache"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };
        string pmxPath = scope.FilePath("model/actor.pmx");
        Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
        var model = SyntheticAssetBuilders.CreateMinimalPmxModel("export-t5", boneNames: ["root"]);
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(scope.FilePath("model/texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 200, 200, 255));
        Guid modelId = workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token), ModelRole.Character);
        workspace.CommitMotion(modelId, new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes =
            [
                new() { BoneName = "root", Frame = 0 },
                new() { BoneName = "root", Frame = 10, Translation = new(5, 0, 0) }
            ]
        });

        await using var ps = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => plugin.Id is "com.e2e.t506.p1" or "com.e2e.t506.p2" or "com.e2e.t506.p3",
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await ps.InitializeAsync(Token);
        workspace.AttachPluginService(ps);

        var events = new ConcurrentQueue<PluginEvent>();
        using var sub = ps.EventBus.CreateScope("test.observer").Subscribe<ExportLifecycleEvent>(e => events.Enqueue(e));

        // 1. Filter ["dup"] selects ONLY P1 (RegistrationId="dup"), NOT P3 (ProcessorId="dup"), and normalizes outputDir for plugin sink!
        string outDir1 = scope.Subdir("out1");
        string sinkDest1 = Path.Combine(outDir1, "movie.custom");
        var sink1 = new TrackingPluginSink();
        var draft1 = OfflineExportHarness.CreatePluginOutputDraft(
            new OfflineFramePlan(4, 4, new(30), 0, 1),
            sinkDest1,
            mediaKind: OutputMediaKind.PngSequence,
            directSinkProvider: new TrackingPluginSinkProvider(sink1),
            frameProcessorRegistrationIds: ["dup"]);
        var res1 = await OfflineExportHarness.ExportWithEditorServiceAsync(workspace, draft1, cancellationToken: Token);
        Assert.Equal(2, res1.CompletedFrames);
        Assert.True(sink1.Completed);
        Assert.True(sink1.Disposed);
        string trace1 = await File.ReadAllTextAsync(Path.Combine(outDir1, "trace.txt"), Token);
        Assert.Contains("ProcOnePlugin", trace1, StringComparison.Ordinal);
        Assert.DoesNotContain("ProcThreePlugin", trace1, StringComparison.Ordinal);
        Assert.DoesNotContain(sinkDest1, trace1, StringComparison.Ordinal);

        // 2. Order sorting across plugins (Order -20 < -5 < 10)
        string outDir2 = scope.Subdir("out2");
        string sinkDest2 = Path.Combine(outDir2, "movie2.custom");
        var sink2 = new TrackingPluginSink();
        var draft2 = OfflineExportHarness.CreatePluginOutputDraft(
            new OfflineFramePlan(4, 4, new(30), 0, 0),
            sinkDest2,
            directSinkProvider: new TrackingPluginSinkProvider(sink2),
            frameProcessorRegistrationIds: ["dup", "other", "other3"]);
        var res2 = await OfflineExportHarness.ExportWithEditorServiceAsync(workspace, draft2, cancellationToken: Token);
        Assert.Equal(1, res2.CompletedFrames);
        var frameLines2 = (await File.ReadAllLinesAsync(Path.Combine(outDir2, "trace.txt"), Token))
            .Where(l => l.StartsWith("FRAME:0:", StringComparison.Ordinal))
            .Select(l => string.Join(':', l.Split(':', 4)[..3]))
            .ToArray();
        Assert.Equal(["FRAME:0:ProcThreePlugin", "FRAME:0:ProcTwoPlugin", "FRAME:0:ProcOnePlugin"], frameLines2);

        // 3. Throwing processor & throwing sink -> AbortAsync + DisposeAsync + ExportLifecycleEvent(Failed) + clean recovery
        var sinkFailProc = new TrackingPluginSink();
        var throwingProc = new ThrowingFrameProcessor();
        var draftFailProc = OfflineExportHarness.CreatePluginOutputDraft(
            new OfflineFramePlan(4, 4, new(30), 0, 1),
            scope.FilePath("out3/fail.custom"),
            directSinkProvider: new TrackingPluginSinkProvider(sinkFailProc),
            directFrameProcessors: [throwingProc],
            frameProcessorRegistrationIds: []);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OfflineExportHarness.ExportWithEditorServiceAsync(workspace, draftFailProc, cancellationToken: Token));
        Assert.True(sinkFailProc.Aborted);
        Assert.True(sinkFailProc.Disposed);
        Assert.False(sinkFailProc.Completed);

        var throwingSink = new TrackingPluginSink { FailOnWrite = true };
        var draftFailSink = OfflineExportHarness.CreatePluginOutputDraft(
            new OfflineFramePlan(4, 4, new(30), 0, 1),
            scope.FilePath("out4/failsink.custom"),
            directSinkProvider: new TrackingPluginSinkProvider(throwingSink),
            frameProcessorRegistrationIds: []);
        await Assert.ThrowsAsync<IOException>(() =>
            OfflineExportHarness.ExportWithEditorServiceAsync(workspace, draftFailSink, cancellationToken: Token));
        Assert.True(throwingSink.Aborted);
        Assert.True(throwingSink.Disposed);

        for (int i = 0; i < 40 && !events.Any(e => e is ExportLifecycleEvent { Stage: PluginExportStage.Failed }); i++)
            await Task.Delay(15, Token);
        Assert.Contains(events, e => e is ExportLifecycleEvent { Stage: PluginExportStage.Failed });

        // Verify double DisposeAsync on PluginExportSinkAdapter is safe
        var adapterSink = new TrackingPluginSink();
        var adapter = OfflineExportHarness.AdaptSink(adapterSink, scope.FilePath("out4/d.bin"));
        await adapter.DisposeAsync();
        await adapter.DisposeAsync();
        Assert.True(adapterSink.Disposed);

        // 4. Concurrent SeekAsync + ExportAsync isolation (no RequireIdle race)
        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.WorkspaceAnimation, PluginCapabilities.WorkspaceRead);
        engine.CaptureDelayMs = 15;
        var sinkConcurrent = new TrackingPluginSink();
        var draftConcurrent = OfflineExportHarness.CreatePluginOutputDraft(
            new OfflineFramePlan(4, 4, new(30), 0, 3),
            scope.FilePath("out5/concurrent.custom"),
            directSinkProvider: new TrackingPluginSinkProvider(sinkConcurrent),
            frameProcessorRegistrationIds: []);

        var seekTask = Task.Run(async () =>
        {
            for (int f = 1; f <= 8; f++)
                await wsSvc.SeekAsync(f, runPhysicsPreRoll: false, Token);
        }, Token);
        var exportTask = Task.Run(() => OfflineExportHarness.ExportWithEditorServiceAsync(workspace, draftConcurrent, cancellationToken: Token), Token);
        await Task.WhenAll(seekTask, exportTask);
        Assert.Equal(4, (await exportTask).CompletedFrames);
        Assert.True(sinkConcurrent.Completed);
    }

    [Fact]
    public async Task T5_08_AssetInterchangeMultiKindAndNullCollectionHardening()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string dummyFile = scope.FilePath("in/asset.t508");
        Directory.CreateDirectory(Path.GetDirectoryName(dummyFile)!);
        File.WriteAllText(dummyFile, "data");

        // 1. Null collections hardening on Motion (camera-only with null BoneKeyframes/MorphKeyframes), Pose, LightPack
        using (var wsNull = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token))
        {
            var camOnlyMotion = new InlineImporter(
                "cam-only",
                ImportedAssetKind.Motion,
                () => new ImportedMotionAsset(
                    "cam",
                    null!,
                    null!,
                    CameraKeyframes: [new CameraKeyframeData(5, new Vector3(1, 2, 3), Vector3.Zero, -30f, 35f, true)]));
            var camCommit = await EditorPluginInterchangeService.ImportWithPluginAsync(wsNull, camOnlyMotion, dummyFile, cancellationToken: Token);
            Assert.Equal(ImportedAssetKind.Motion, camCommit.Kind);
            Assert.Single(wsNull.Session!.CaptureAuthoredContent().SceneMotion!.Motion.CameraKeyframes);

            var validBoneNullMorphPose = new InlineImporter("bone-null-morph", ImportedAssetKind.Pose,
                () => new ImportedPoseAsset("bone-only", [new ImportedBonePose("root", Vector3.Zero, Quaternion.Identity)], null!));
            var poseCommit = await EditorPluginInterchangeService.ImportWithPluginAsync(wsNull, validBoneNullMorphPose, dummyFile, cancellationToken: Token);
            Assert.Equal(ImportedAssetKind.Pose, poseCommit.Kind);

            var emptyPose = new InlineImporter("null-pose", ImportedAssetKind.Pose, () => new ImportedPoseAsset("empty", null!, null!));
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                EditorPluginInterchangeService.ImportWithPluginAsync(wsNull, emptyPose, dummyFile, cancellationToken: Token));

            var nullPack = new InlineImporter("null-pack", ImportedAssetKind.LightPack, () => new ImportedLightPackAsset("empty", null!, null!));
            var packCommit = await EditorPluginInterchangeService.ImportWithPluginAsync(wsNull, nullPack, dummyFile, cancellationToken: Token);
            Assert.Equal(ImportedAssetKind.LightPack, packCommit.Kind);
        }

        // 2. Full multi-kind import (Mesh + Motion + Pose + LightPack) -> Undo/Redo -> uninstall importer -> ExportWithPluginAsync -> reopen .pma
        string importerDir = scope.Subdir("Plugins/com.e2e.t508.imp");
        string exporterDir = scope.Subdir("Plugins/com.e2e.t508.exp");
        const string multiImporterSource = """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T508Fixture;

            public sealed class MultiKindImporter : IMdaPlugin, IPluginAssetImporter
            {
                public string ImporterId => "t508-importer";
                public LocalizedText DisplayName => LocalizedText.From("T5-08 Importer");
                public IReadOnlyList<string> FileExtensions => [".t508"];
                public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh | ImportedAssetKind.Motion | ImportedAssetKind.Pose | ImportedAssetKind.LightPack;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoImporters, ImporterId, this);
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
                    => Task.FromResult<ImportedAssetData>(request.PreferredKind switch
                    {
                        ImportedAssetKind.Motion => new ImportedMotionAsset(
                            "t508-motion",
                            [new BoneKeyframeData("root", 4, new Vector3(0, 2, 0), Quaternion.Identity)],
                            []),
                        ImportedAssetKind.Pose => new ImportedPoseAsset(
                            "t508-pose",
                            [new ImportedBonePose("root", new Vector3(1, 0, 0), Quaternion.Identity)],
                            []),
                        ImportedAssetKind.LightPack => new ImportedLightPackAsset(
                            "t508-lights",
                            [new NativeLightSnapshot(Guid.NewGuid(), "PackLight", NativeLightKind.Point, new Vector3(2, 4, 0), Quaternion.Identity, Vector3.One)],
                            []),
                        _ => new ImportedMeshAsset(
                            "t508-mesh",
                            [
                                new ImportedMeshVertex(new Vector3(-1, 0, 0), Vector3.UnitZ, Vector2.Zero),
                                new ImportedMeshVertex(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0.5f, 1f)),
                                new ImportedMeshVertex(new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX)
                            ],
                            [0, 1, 2],
                            [new ImportedMeshMaterial("mat0", Vector4.One, Vector3.One * 0.2f, 8f, Vector3.One * 0.3f)],
                            [],
                            [new ImportedBone("root", -1, Vector3.Zero)])
                    });
            }
            """;

        const string exporterSource = """
            using System.Collections.Generic;
            using System.IO;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T508Fixture;

            public sealed class MultiExporter : IMdaPlugin, IPluginAssetExporter
            {
                public string ExporterId => "t508-exporter";
                public LocalizedText DisplayName => LocalizedText.From("T5-08 Exporter");
                public IReadOnlyList<string> FileExtensions => [".json"];
                public IReadOnlyList<StyleParameterDescriptor> Options => [];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoExporters, ExporterId, this);
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public async Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
                {
                    string json = JsonSerializer.Serialize(new
                    {
                        models = request.Snapshot.Scene.Models.Count,
                        lights = request.Snapshot.Scene.NativeLights.Count,
                        boneKeys = request.ActorMotion?.BoneKeyframes.Count ?? 0
                    });
                    await File.WriteAllTextAsync(request.DestinationPath, json, cancellationToken);
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            importerDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t508.imp",
                Name = "T5-08 Importer",
                EntryAssembly = "T508Imp.dll",
                EntryType = "T508Fixture.MultiKindImporter",
                Capabilities = [PluginCapabilities.IoImporters]
            },
            multiImporterSource,
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            exporterDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t508.exp",
                Name = "T5-08 Exporter",
                EntryAssembly = "T508Exp.dll",
                EntryType = "T508Fixture.MultiExporter",
                Capabilities = [PluginCapabilities.IoExporters]
            },
            exporterSource,
            cancellationToken: Token);

        string pmaPath = scope.FilePath("out/t508.pma");
        string exportOut = scope.FilePath("out/t508.json");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

        using (var ws = new EditorProjectWorkspace())
        {
            ws.PackageCacheDirectory = scope.Subdir("WsCache");
            ws.PhysicsProviderFactory = static () => new NoPhysicsProvider();

            await using var ps = new EditorPluginService(
                pluginsRoot,
                scope.FilePath("settings/s1.json"),
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                isDefaultPlugin: plugin => plugin.Id is "com.e2e.t508.imp" or "com.e2e.t508.exp",
                workspace: ws,
                settingsDirectory: scope.Subdir("PluginSettings"));
            await ps.InitializeAsync(Token);

            var meshRes = await ImportKindAsync(ws, ps, dummyFile, ImportedAssetKind.Mesh, Token);
            var meshFill = Assert.Single(ws.Session!.Lighting.Lights);
            var motionRes = await ImportKindAsync(ws, ps, dummyFile, ImportedAssetKind.Motion, Token);
            var poseRes = await ImportKindAsync(ws, ps, dummyFile, ImportedAssetKind.Pose, Token);
            var lightRes = await ImportKindAsync(ws, ps, dummyFile, ImportedAssetKind.LightPack, Token);

            Assert.Equal(ImportedAssetKind.Mesh, meshRes.Kind);
            Assert.Equal(ImportedAssetKind.Motion, motionRes.Kind);
            Assert.Equal(ImportedAssetKind.Pose, poseRes.Kind);
            Assert.Equal(ImportedAssetKind.LightPack, lightRes.Kind);
            Assert.Single(ws.Session!.Lighting.Lights);

            // Undo LightPack + Redo LightPack
            Assert.True(ws.Undo());
            Assert.Equal(meshFill, Assert.Single(ws.Session.Lighting.Lights));
            Assert.True(ws.Redo());
            Assert.Single(ws.Session.Lighting.Lights);

            // Uninstall importer before exporting and saving
            await ps.DisablePluginAsync("com.e2e.t508.imp", Token);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                try { Directory.Delete(importerDir, recursive: true); break; }
                catch (Exception) when (attempt < 9) { await Task.Delay(50, Token); }
            }
            Assert.False(Directory.Exists(importerDir));

            var exporter = Assert.Single(ps.Exporters).Value;
            await EditorPluginInterchangeService.ExportWithPluginAsync(ws, exporter, exportOut, cancellationToken: Token);
            string exportedJson = await File.ReadAllTextAsync(exportOut, Token);
            Assert.Contains("\"models\":1", exportedJson, StringComparison.Ordinal);
            Assert.Contains("\"lights\":1", exportedJson, StringComparison.Ordinal);
            Assert.Contains("\"boneKeys\":2", exportedJson, StringComparison.Ordinal);

            ws.Save(pmaPath, Token);
        }

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
        using var wsReopened = new EditorProjectWorkspace();
        wsReopened.PackageCacheDirectory = scope.Subdir("ReopenCache");
        wsReopened.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        wsReopened.Open(pmaPath, Token);
        Assert.Single(wsReopened.Session!.Objects);
        Assert.Single(wsReopened.Session.Lighting.Lights);
        Assert.Equal(2, wsReopened.Motions[0].Motion.BoneKeyframes.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<EditorPluginImportCommitResult> ImportKindAsync(
        EditorProjectWorkspace workspace,
        EditorPluginService pluginService,
        string inputFile,
        ImportedAssetKind kind,
        CancellationToken cancellationToken)
    {
        var importer = Assert.Single(pluginService.Importers).Value;
        return await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace, importer, inputFile, preferredKind: kind, cancellationToken: cancellationToken);
    }

    private static EditorCompatibilityRenderEngine CreateClassicEngineForTest(E2ETempScope scope)
    {
        string compatDir = scope.Subdir("classic-compat-" + Guid.NewGuid().ToString("N"));
        string nativePath = Path.Combine(compatDir, "Mda.D3D9.Compatibility.dll");
        string d3dxPath = Path.Combine(compatDir, "d3dx9_43.dll");
        string compilerPath = Path.Combine(compatDir, "d3dcompiler_43.dll");
        File.WriteAllText(nativePath, "fixture");
        File.WriteAllText(d3dxPath, "fixture");
        File.WriteAllText(compilerPath, "fixture");
        return new EditorCompatibilityRenderEngine(
            new EditorCompatibilityRuntimeSource(nativePath, d3dxPath, compilerPath),
            ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm);
    }

    private sealed class TrackingPhysicsProvider : IProjectPhysicsBackendProvider
    {
        private int createCount;
        public int CreateCount => Volatile.Read(ref createCount);

        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject target)
        {
            Interlocked.Increment(ref createCount);
            return new TrackingPhysicsBackend();
        }

        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new NotSupportedException();

        private sealed class TrackingPhysicsBackend : ICharacterPhysicsBackend
        {
            private Matrix4x4[] bodies = [];
            public string Name => "t5-tracking-physics";
            public IReadOnlyList<string> Diagnostics => [];
            public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms)
                => bodies = bodyWorldTransforms.ToArray();
            public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds)
            {
                if ((uint)bodyIndex < (uint)bodies.Length)
                    bodies[bodyIndex] = worldTransform;
            }
            public Matrix4x4 GetBodyWorldTransform(int bodyIndex)
                => (uint)bodyIndex < (uint)bodies.Length ? bodies[bodyIndex] : Matrix4x4.Identity;
            public void Step(float stepSeconds) { }
            public void Dispose() { }
        }
    }

    private sealed class InlineImporter(string id, ImportedAssetKind kinds, Func<ImportedAssetData> factory) : IPluginAssetImporter
    {
        public string ImporterId => id;
        public LocalizedText DisplayName => LocalizedText.From(id);
        public IReadOnlyList<string> FileExtensions => [".tmp"];
        public ImportedAssetKind SupportedKinds => kinds;
        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(factory());
    }

    private sealed class CpuExportEngine : IEditorRenderEngine
    {
        public string Id => "t5.cpu-export-engine";
        public IEditorProjectPersistence Persistence => new EditorModernProjectPersistence(this);
        public int CaptureDelayMs { get; set; }
        public IEditorRenderBinding EmptyBinding => new CpuBinding(this);
        public IEditorRenderBinding Bind(EditorProjectWorkspace workspace) => new CpuBinding(this);

        private sealed class CpuBinding(CpuExportEngine owner) : IEditorRenderBinding
        {
            public IEditorRenderEngine Engine => owner;
            public IEditorViewportRenderer CreatePreview(nint window, ViewRenderRequest request)
                => throw new NotSupportedException();
            public ExportRequest PrepareExport(ExportRequest request) => request;
            public IViewRenderer CreateCapture(ViewRenderRequest request, Vector4 background)
                => new CpuRenderer(owner.CaptureDelayMs);
        }

        private sealed class CpuRenderer(int delayMs) : IViewRenderer
        {
            public ViewRendererCapabilities Capabilities => new("t5.cpu-export-engine", 4096, 4096, true, false);
            public async ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                var buf = new byte[frame.Width * frame.Height * 4];
                return new FrameBufferLease(frame.Width, frame.Height, frame.Width * 4, buf);
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingPluginSinkProvider(TrackingPluginSink sink) : IPluginExportSinkProvider
    {
        public ExportSinkMetadata Metadata { get; } = new("t5.sink", LocalizedText.From("T5 Sink"), ".custom");
        public IPluginExportSink CreateSink(ExportSinkCreateContext context) => sink;
    }

    private sealed class TrackingPluginSink : IPluginExportSink
    {
        public bool FailOnWrite { get; set; }
        public bool Completed { get; private set; }
        public bool Aborted { get; private set; }
        public bool Disposed { get; private set; }

        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
        {
            if (FailOnWrite)
                throw new IOException("Simulated sink write failure.");
            return Task.CompletedTask;
        }
        public Task CompleteAsync(CancellationToken cancellationToken = default) { Completed = true; return Task.CompletedTask; }
        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default) { Aborted = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class ThrowingFrameProcessor : IPluginExportFrameProcessor
    {
        public string ProcessorId => "t5.throwing-proc";
        public LocalizedText DisplayName => LocalizedText.From("Throwing");
        public int Order => 0;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated frame processor failure.");
    }
}

[Trait("Tier", "Tier5")]
[Collection("E2E.Ui")]
public sealed class T5_AdversarialUiHardeningTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T5_03_ModalDialogDoesNotDeadlockGateAndCancelsCleanlyOnPluginUnload()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/com.e2e.t503");

        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T503Fixture;

            public sealed class ModalUnloadPlugin : IMdaPlugin, IPluginCommand, IPluginPanelProvider, IPluginPanelDefinition
            {
                private IEditorUiService? ui;
                public string CommandId => "cmd-modal";
                public LocalizedText Title => LocalizedText.From("Modal Command");
                public LocalizedText? Description => null;
                public string PanelId => "panel-modal";
                public int PreferredOrder => 0;
                public bool CanPopOut => true;
                public event EventHandler? StateChanged;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    ui = context.Services.GetService<IEditorUiService>();
                    context.RegisterExtension(PluginCapabilities.EditorCommands, CommandId, this);
                    context.RegisterExtension(PluginCapabilities.EditorPanels, PanelId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [this];

                public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                {
                    var req = new PluginFormRequest(
                        LocalizedText.From("Command Modal"),
                        [new PluginUiSlider("v", LocalizedText.From("Value"), 0.5, 0, 1, 0.1)]);
                    await (context.Ui ?? ui!).ShowFormAsync(req, cancellationToken);
                    return new PluginCommandResult("ok");
                }

                public PluginUiNode BuildContent(PluginPanelContext context)
                    => new PluginUiButton("open-modal", LocalizedText.From("Open Modal"), "open");

                public async ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken)
                {
                    var req = new PluginFormRequest(
                        LocalizedText.From("Panel Modal"),
                        [new PluginUiSlider("v", LocalizedText.From("Value"), 0.5, 0, 1, 0.1)]);
                    await ui!.ShowFormAsync(req, cancellationToken);
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t503",
                Name = "T5-03 Modal Unload",
                EntryAssembly = "T503Modal.dll",
                EntryType = "T503Fixture.ModalUnloadPlugin",
                Capabilities = [PluginCapabilities.EditorCommands, PluginCapabilities.EditorPanels, PluginCapabilities.EditorUi]
            },
            source,
            cancellationToken: Token);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var ps = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t503",
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(ps);
                await ps.InitializeAsync(Token);
                HeadlessUiHarness.PumpUi();

                try
                {
                    // Case A: Command modal open -> DisablePluginAsync must NOT deadlock on gate and must cancel/close modal cleanly.
                    var cmdTask = ps.RunCommandAsync("com.e2e.t503", "cmd-modal", Token);
                    var cmdModal = await HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    Assert.Equal("PluginFormDialog", cmdModal.Name);

                    var disableTask = ps.DisablePluginAsync("com.e2e.t503", Token);
                    var completed = await Task.WhenAny(disableTask, Task.Delay(5000, Token));
                    Assert.Same(disableTask, completed);
                    var disableRes = await disableTask;
                    Assert.True(disableRes.Succeeded, disableRes.Diagnostic);

                    // Pump UI so Dispatcher.Post(dialog.Close) processes and RunCommandAsync finishes cancelling
                    for (int i = 0; i < 10 && !cmdTask.IsCompleted; i++)
                    {
                        HeadlessUiHarness.PumpUi();
                        await Task.Delay(15, Token);
                    }
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmdTask);
                    HeadlessUiHarness.PumpUi();
                    Assert.False(cmdModal.IsVisible);
                    Assert.Equal(PluginState.Disabled, Assert.Single(ps.Manager.Plugins).State);

                    // Case B: Re-enable -> open panel modal via OnActionAsync -> DisablePluginAsync closes orphaned modal cleanly.
                    Assert.True((await ps.EnablePluginAsync("com.e2e.t503", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();

                    var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");
                    var openBtn = Assert.Single(HeadlessUiHarness.FindAll<Button>(dockedHost));
                    HeadlessUiHarness.Click(openBtn);

                    var panelModal = await HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    Assert.Equal("PluginFormDialog", panelModal.Name);

                    var disableTask2 = ps.DisablePluginAsync("com.e2e.t503", Token);
                    var completed2 = await Task.WhenAny(disableTask2, Task.Delay(5000, Token));
                    Assert.Same(disableTask2, completed2);
                    Assert.True((await disableTask2).Succeeded);
                    HeadlessUiHarness.PumpUi();

                    Assert.False(panelModal.IsVisible);
                    Assert.DoesNotContain(window.OwnedWindows, static w => w.IsVisible);
                    Assert.Equal(PluginState.Disabled, Assert.Single(ps.Manager.Plugins).State);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T5_04_MissingModelOverrideWithMaterialBindingProfileFallsBackAndRebindsOnEnable()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string stylePluginDir = scope.Subdir("Plugins/com.e2e.t504");

        const string styleSource = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T504Fixture;

            public sealed class T504StylePlugin : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition, IMdaPlugin, IRenderingStyleProvider
            {
                public override string StyleId => "t504.style";
                public override LocalizedText DisplayName => LocalizedText.From("T5-04 Style");
                public override string? Author => "T5";
                public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
                public override IReadOnlyList<StyleMaterialModeDescriptor> MaterialModes { get; } =
                [
                    new StyleMaterialModeDescriptor(
                        "body",
                        LocalizedText.From("Body"),
                        [StyleMaterialRole.Body, StyleMaterialRole.Hair, StyleMaterialRole.Face, StyleMaterialRole.Eye],
                        [],
                        [])
                ];

                public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
                [
                    new StyleShaderModule(
                        "default",
                        null,
                        StyleShaderHookMask.AllowStylizedShadingWrapper)
                ];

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

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingStyles, StyleId, this);
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [this];
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            stylePluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t504",
                Name = "T5-04 Style Plugin",
                EntryAssembly = "T504Style.dll",
                EntryType = "T504Fixture.T504StylePlugin",
                Capabilities = [PluginCapabilities.RenderingStyles],
                ProvidesStyles = ["t504.style"]
            },
            styleSource,
            cancellationToken: Token);

        string pmaPath = scope.FilePath("project/t504.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

        Guid objId;
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                // Step 1: Author .pma with ModelOverrides[objId] = "t504.style" + D3D12MaterialBindingProfile (GuessMaterialRoles=false, PluginBindings)
                var (window1, shell1, _) = HeadlessUiHarness.CreateIsolatedEditor(show: false, recoveryDirectory: scope.Subdir("Ed1"));
                await using var ps1 = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/s1.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t504",
                    workspace: shell1.Workspace,
                    settingsDirectory: scope.Subdir("PS1"));
                window1.AttachPlugins(ps1);
                await ps1.InitializeAsync(Token);
                try
                {
                    var model = SyntheticAssetBuilders.CreateMinimalPmxModel("actor-t504");
                    string pmxPath = scope.FilePath("model/actor.pmx");
                    Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                    File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
                    File.WriteAllBytes(scope.FilePath("model/texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 200, 200, 255));
                    objId = shell1.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token), ModelRole.Character);

                    var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(shell1.Workspace, PluginCapabilities.All);
                    var editRes = await wsSvc.EditAsync("Set override + binding", tx =>
                    {
                        tx.SetGuessMaterialRoles(false);
                        tx.SetModelStyleOverride(objId, "t504.style");
                        tx.SetMaterialBindings(objId, 0, [new StyleMaterialBindingData("t504.style", "body")]);
                        return ValueTask.CompletedTask;
                    }, Token);
                    Assert.True(editRes.Succeeded, editRes.ErrorMessage);
                    shell1.Workspace.Save(pmaPath, Token);
                }
                finally
                {
                    await window1.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window1);
                }

                // Step 2: Open .pma with plugin DISABLED -> fallback succeeds, HasMissingStyle == true, override + profile preserved -> enable -> rebinds
                var (window2, shell2, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Ed2"));
                await using var ps2 = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/s2.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: null,
                    workspace: shell2.Workspace,
                    settingsDirectory: scope.Subdir("PS2"));
                window2.AttachPlugins(ps2);
                await ps2.InitializeAsync(Token);
                try
                {
                    shell2.Workspace.Open(pmaPath, Token);
                    HeadlessUiHarness.PumpUi();

                    Assert.NotNull(shell2.Workspace.CaptureRenderBinding());
                    var resolvedDisabled = EditorModernRenderEngine.ResolveBindings(
                        shell2.Workspace.Session!,
                        shell2.Workspace.MaterialBindings,
                        shell2.Workspace.StyleCatalog);
                    Assert.Empty(Assert.Single(resolvedDisabled).PluginBindings);
                    Assert.True(shell2.StyleInspector.HasMissingStyle);
                    Assert.Equal("t504.style", shell2.Workspace.Session!.RenderingStyles.ModelOverrides[objId].StableId);
                    Assert.True(shell2.Workspace.MaterialBindings.ContainsKey(objId));
                    Assert.False(shell2.Workspace.GuessMaterialRoles);

                    long revBefore = shell2.RenderBindingRevision;
                    var enableRes = await shell2.StyleInspector.EnableMissingStylePluginAsync(Token);
                    Assert.True(enableRes.Succeeded, enableRes.Diagnostic);
                    HeadlessUiHarness.PumpUi();

                    Assert.True(shell2.RenderBindingRevision > revBefore);
                    Assert.False(shell2.StyleInspector.HasMissingStyle);
                    Assert.Equal("t504.style", shell2.Workspace.Session.RenderingStyles.ModelOverrides[objId].StableId);

                    Assert.NotNull(shell2.Workspace.CaptureRenderBinding());
                    var resolvedEnabled = EditorModernRenderEngine.ResolveBindings(
                        shell2.Workspace.Session,
                        shell2.Workspace.MaterialBindings,
                        shell2.Workspace.StyleCatalog);
                    Assert.NotEmpty(Assert.Single(resolvedEnabled).PluginBindings);
                }
                finally
                {
                    await window2.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window2);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T5_07_LiveMultilingualSwitchAcrossSimultaneousDockedAndPoppedOutPanelsAndValidationBanners()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/com.e2e.t507");

        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T507Fixture;

            public sealed class PolyglotPanelsPlugin : IMdaPlugin, IPluginPanelProvider, IPluginCommand
            {
                private IEditorUiService? ui;
                public string CommandId => "open-validated-form";
                public LocalizedText Title => new("ZH表单", new Dictionary<string, string> { ["zh-CN"] = "ZH表单", ["en"] = "EN Form", ["ja"] = "JAフォーム" });
                public LocalizedText? Description => null;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    ui = context.Services.GetService<IEditorUiService>();
                    context.RegisterExtension(PluginCapabilities.EditorPanels, "panels", this);
                    context.RegisterExtension(PluginCapabilities.EditorCommands, CommandId, this);
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public IReadOnlyList<IPluginPanelDefinition> GetPanels() =>
                [
                    new PolyPanel("p1", 0, "浮窗标题", "Floating Title", "フローティング"),
                    new PolyPanel("p2", 1, "停靠标题", "Docked Title", "ドックタイトル")
                ];

                public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                {
                    var req = new PluginFormRequest(
                        Title,
                        [new PluginUiNumberBox("num", new LocalizedText("数值", new Dictionary<string, string> { ["zh-CN"] = "数值", ["en"] = "Amount", ["ja"] = "数値" }), 1.0, 0.0, 10.0, 1.0)]);
                    await (context.Ui ?? ui!).ShowFormAsync(req, cancellationToken);
                    return new PluginCommandResult("ok");
                }

                private sealed class PolyPanel(string id, int order, string zh, string en, string ja) : IPluginPanelDefinition
                {
                    public string PanelId => id;
                    public int PreferredOrder => order;
                    public bool CanPopOut => true;
                    public LocalizedText Title => new(zh, new Dictionary<string, string> { ["zh-CN"] = zh, ["en"] = en, ["ja"] = ja });
                    public LocalizedText? Description => null;
                    public event EventHandler? StateChanged { add { } remove { } }
                    public PluginUiNode BuildContent(PluginPanelContext context)
                        => new PluginUiStatusCard(
                            id + "-card",
                            new LocalizedText(zh + "-内容", new Dictionary<string, string> { ["zh-CN"] = zh + "-内容", ["en"] = en + "-Body", ["ja"] = ja + "-本体" }),
                            new LocalizedText("说明", new Dictionary<string, string> { ["zh-CN"] = "说明", ["en"] = "Info", ["ja"] = "説明" }));
                    public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t507",
                Name = "T5-07 Polyglot",
                EntryAssembly = "T507Poly.dll",
                EntryType = "T507Fixture.PolyglotPanelsPlugin",
                Capabilities = [PluginCapabilities.EditorPanels, PluginCapabilities.EditorCommands, PluginCapabilities.EditorUi]
            },
            source,
            cancellationToken: Token);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var model = SyntheticAssetBuilders.CreateMinimalPmxModel("t507-actor");
                string pmxPath = scope.FilePath("model/actor.pmx");
                Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
                File.WriteAllBytes(scope.FilePath("model/texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 200, 200, 255));
                shell.Workspace.AddModel(pmxPath, EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token), ModelRole.Character);

                await using var ps = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t507",
                    tracksAppLanguage: true,
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(ps);
                await ps.InitializeAsync(Token);
                shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                HeadlessUiHarness.PumpUi();

                // Pop out p1 while p2 remains docked simultaneously
                var p1 = shell.PluginPanels.AllPanels.Single(p => p.PanelId == "p1");
                var toolWin = shell.PluginPanels.PopOut(p1, window);
                Assert.NotNull(toolWin);
                HeadlessUiHarness.PumpUi();

                shell.StyleInspector.ReportStatus("Validation error message");
                Assert.True(shell.StyleInspector.HasStatus);

                var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");
                var redockBtn = HeadlessUiHarness.FindNamed<Button>(toolWin!, "PluginToolRedockButton");

                // Open form modal and trigger PluginFormValidationMessage (skipping toolWin in OwnedWindows)
                var formTask = ps.RunCommandAsync("com.e2e.t507", "open-validated-form", Token);
                Window? formDialog = null;
                for (int i = 0; i < 100; i++)
                {
                    HeadlessUiHarness.PumpUi();
                    formDialog = window.OwnedWindows.FirstOrDefault(static w => w.IsVisible && string.Equals(w.Name, "PluginFormDialog", StringComparison.Ordinal));
                    if (formDialog is not null)
                        break;
                    await Task.Delay(10, Token);
                }
                Assert.NotNull(formDialog);
                formDialog!.ApplyTemplate();
                formDialog.UpdateLayout();
                HeadlessUiHarness.PumpUi();
                var numBox = Assert.Single(HeadlessUiHarness.FindAll<EditorNumericUpDown>(formDialog));
                numBox.Text = "not-a-number";
                HeadlessUiHarness.PumpUi();
                var confirmBtn = HeadlessUiHarness.FindNamed<Button>(formDialog, "PluginFormConfirmButton");
                HeadlessUiHarness.Click(confirmBtn);
                var validationMsg = HeadlessUiHarness.FindNamed<TextBlock>(formDialog, "PluginFormValidationMessage");
                Assert.True(validationMsg.IsVisible);

                // Also open EditorPluginsWindow and trigger a localized banner ("Done") via RescanPluginsButton
                var pluginsWin = new EditorPluginsWindow(window, ps, shell.Workspace);
                pluginsWin.Show(window);
                HeadlessUiHarness.PumpUi();
                var rescanBtn = HeadlessUiHarness.FindNamed<Button>(pluginsWin, "RescanPluginsButton");
                HeadlessUiHarness.Click(rescanBtn);
                for (int i = 0; i < 20 && !rescanBtn.IsEnabled; i++)
                {
                    HeadlessUiHarness.PumpUi();
                    await Task.Delay(10, Token);
                }
                var pluginResultTb = HeadlessUiHarness.FindNamed<TextBlock>(pluginsWin, "PluginOperationResult");

                try
                {
                    var dockedTexts = new HashSet<string>(StringComparer.Ordinal);
                    var floatingTexts = new HashSet<string>(StringComparer.Ordinal);
                    var validationTexts = new HashSet<string>(StringComparer.Ordinal);
                    var pluginBannerTexts = new HashSet<string>(StringComparer.Ordinal);

                    foreach (var lang in new[] { "zh-CN", "en", "ja" })
                    {
                        HeadlessUiHarness.SetLanguage(lang);
                        HeadlessUiHarness.PumpUi();

                        Assert.True(shell.StyleInspector.HasStatus);
                        Assert.Equal("Validation error message", shell.StyleInspector.Status);

                        dockedTexts.Add(string.Join("|", HeadlessUiHarness.FindAll<TextBlock>(dockedHost).Select(static t => t.Text ?? "")));
                        floatingTexts.Add($"{toolWin!.Title}|{redockBtn.Content}|{string.Join("|", HeadlessUiHarness.FindAll<TextBlock>(toolWin).Select(static t => t.Text ?? ""))}");
                        validationTexts.Add(validationMsg.Text ?? "");
                        pluginBannerTexts.Add(pluginResultTb.Text ?? "");
                    }

                    Assert.Equal(3, dockedTexts.Count);
                    Assert.Equal(3, floatingTexts.Count);
                    Assert.Equal(3, validationTexts.Count);
                    Assert.Equal(3, pluginBannerTexts.Count);
                }
                finally
                {
                    var cancelBtn = HeadlessUiHarness.FindNamed<Button>(formDialog, "PluginFormCancelButton");
                    HeadlessUiHarness.Click(cancelBtn);
                    await formTask;
                    pluginsWin.Close();
                    HeadlessUiHarness.SetLanguage(prevLang);
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T5_10_PluginImportBannerAndProgressDialogLiveMultilingualSwitch()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pkgSourceDir = scope.Subdir("PackageSrc/com.e2e.t510");
        string zipPath = scope.FilePath("archives/t510-pkg.zip");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T510Fixture;

            public sealed class T510UiPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pkgSourceDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t510",
                Name = "T5-10 Multilingual Import",
                EntryAssembly = "T510Ui.dll",
                EntryType = "T510Fixture.T510UiPlugin",
                Capabilities = [PluginCapabilities.EditorUi]
            },
            source,
            cancellationToken: Token);
        PluginPackageBuilder.CreateZipFromDirectory(pkgSourceDir, zipPath);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                HeadlessUiHarness.SetLanguage("zh-CN");
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var ps = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "zh-CN"),
                    tracksAppLanguage: true,
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(ps);
                await ps.InitializeAsync(Token);

                var pluginsWin = new EditorPluginsWindow(window, ps, shell.Workspace);
                pluginsWin.Show(window);
                HeadlessUiHarness.PumpUi();

                try
                {
                    // Part (a): Import package via EditorPluginsWindow and verify result banner updates across zh-CN -> en -> ja
                    await pluginsWin.ImportPackagesAsync([zipPath]);
                    HeadlessUiHarness.PumpUi();

                    var resultTb = HeadlessUiHarness.FindNamed<TextBlock>(pluginsWin, "PluginOperationResult");
                    var bannerTexts = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string lang in new[] { "zh-CN", "en", "ja" })
                    {
                        HeadlessUiHarness.SetLanguage(lang);
                        HeadlessUiHarness.PumpUi();

                        string text = resultTb.Text ?? "";
                        Assert.Contains("t510-pkg.zip", text, StringComparison.Ordinal);
                        Assert.Contains(EditorLocalization.Text("Mda.Text.Plugins.Imported"), text, StringComparison.Ordinal);
                        bannerTexts.Add(text);
                    }
                    Assert.Equal(3, bannerTexts.Count);

                    // Part (b): Enable imported plugin, get EditorHostUiService, and verify RunWithProgressCoreAsync live language switch
                    Assert.True((await ps.SetEnabledAsync("com.e2e.t510", true, Token)).Succeeded);
                    var ui = ps.CreateUiServiceForPlugin("com.e2e.t510");
                    Assert.NotNull(ui);

                    HeadlessUiHarness.SetLanguage("zh-CN");
                    HeadlessUiHarness.PumpUi();

                    var releaseWork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var titleText = new LocalizedText(
                        "ZH进度",
                        new Dictionary<string, string> { ["zh-CN"] = "ZH进度", ["en"] = "EN Progress", ["ja"] = "JA進捗" });
                    var statusText = new LocalizedText(
                        "ZH状态",
                        new Dictionary<string, string> { ["zh-CN"] = "ZH状态", ["en"] = "EN Status", ["ja"] = "JA状態" });

                    var progressTask = ui!.RunWithProgressAsync(
                        titleText,
                        async (reporter, ct) =>
                        {
                            reporter.Report(0.4, statusText);
                            await releaseWork.Task.WaitAsync(ct);
                            return true;
                        },
                        isCancellable: true,
                        cancellationToken: Token);

                    Window? progressDialog = null;
                    TextBlock? progressStatus = null;
                    for (int i = 0; i < 100; i++)
                    {
                        HeadlessUiHarness.PumpUi();
                        progressDialog = window.OwnedWindows.FirstOrDefault(
                            static w => w.IsVisible && string.Equals(w.Name, "PluginProgressDialog", StringComparison.Ordinal));
                        if (progressDialog is not null)
                        {
                            progressStatus = HeadlessUiHarness.FindNamed<TextBlock>(progressDialog, "PluginProgressStatus");
                            if (string.Equals(progressStatus.Text, "ZH状态", StringComparison.Ordinal))
                                break;
                        }
                        await Task.Delay(10, Token);
                    }

                    Assert.NotNull(progressDialog);
                    Assert.NotNull(progressStatus);
                    Assert.Equal("ZH状态", progressStatus!.Text);

                    var cancelBtn = HeadlessUiHarness.FindNamed<Button>(progressDialog!, "PluginProgressCancelButton");
                    var titles = new HashSet<string>(StringComparer.Ordinal);
                    var messages = new HashSet<string>(StringComparer.Ordinal);
                    var cancels = new HashSet<string>(StringComparer.Ordinal);

                    foreach (string lang in new[] { "zh-CN", "en", "ja" })
                    {
                        HeadlessUiHarness.SetLanguage(lang);
                        HeadlessUiHarness.PumpUi();

                        titles.Add(progressDialog.Title ?? "");
                        messages.Add(progressStatus.Text ?? "");
                        cancels.Add(cancelBtn.Content?.ToString() ?? "");
                    }

                    Assert.Equal(3, titles.Count);
                    Assert.Equal(3, messages.Count);
                    Assert.Equal(3, cancels.Count);
                    Assert.Equal(new[] { "ZH进度", "EN Progress", "JA進捗" }.OrderBy(static x => x), titles.OrderBy(static x => x));
                    Assert.Equal(new[] { "ZH状态", "EN Status", "JA状態" }.OrderBy(static x => x), messages.OrderBy(static x => x));

                    releaseWork.TrySetResult(true);
                    Assert.True(await progressTask);
                }
                finally
                {
                    pluginsWin.Close();
                    HeadlessUiHarness.SetLanguage(prevLang);
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }
}
