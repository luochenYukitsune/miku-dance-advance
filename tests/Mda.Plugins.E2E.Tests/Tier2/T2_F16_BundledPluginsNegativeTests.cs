// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Mda.Plugins.E2E.Tests.Tier1;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F16")]
public sealed class T2_F16_BundledPluginsNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void T2_F16_01_PublishedPluginsDirectoryContainsZeroPdbsAndZeroDuplicateContractsDlls()
    {
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string pluginsDir = Path.Combine(AppContext.BaseDirectory, "plugins");
        if (!Directory.Exists(pluginsDir))
            pluginsDir = Path.Combine(T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot), "plugins");

        Assert.True(Directory.Exists(pluginsDir), $"Expected plugins directory at '{pluginsDir}'.");
        Assert.Empty(Directory.EnumerateFiles(pluginsDir, "*.pdb", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(pluginsDir, "Yukiori.Plugins.Contracts.dll", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task T2_F16_02_VerifyBundledPluginsRejectsDowngradedApiVersion1Manifest()
    {
        using var scope = new E2ETempScope();
        string stagedApp = scope.Subdir("staged-app");
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string sourceApp = T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot);

        foreach (string file in Directory.EnumerateFiles(sourceApp, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(stagedApp, Path.GetFileName(file)));

        string srcPlugins = Path.Combine(sourceApp, "plugins");
        string dstPlugins = Path.Combine(stagedApp, "plugins");
        foreach (string dir in Directory.EnumerateDirectories(srcPlugins))
        {
            string targetDir = Path.Combine(dstPlugins, Path.GetFileName(dir));
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(dir, file);
                string dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst);
            }
        }

        string endfieldManifest = Path.Combine(dstPlugins, "mda.style.endfield", "mda-plugin.json");
        Assert.True(File.Exists(endfieldManifest), $"Expected manifest at '{endfieldManifest}'.");
        var node = JsonNode.Parse(File.ReadAllText(endfieldManifest))!.AsObject();
        node["apiVersion"] = 1;
        File.WriteAllText(endfieldManifest, node.ToJsonString());

        var (exitCode, stdout, stderr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            stagedApp, skipRuntimeLoad: true, workDirectory: scope.Subdir("work"), cancellationToken: Token);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("endfield", stdout + stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T2_F16_03_DisablingOneBundledPluginPersistsAcrossHostRestartWhileOthersAutoEnable()
    {
        using var scope = new E2ETempScope();
        string userPlugins = scope.Subdir("user-plugins");
        string prefsPath = Path.Combine(userPlugins, "enabled.json");
        string bundledRoot = Path.Combine(AppContext.BaseDirectory, "plugins");

        await using (var svc1 = new EditorPluginService(
            userPlugins, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [bundledRoot], EditorPluginAuthorization.IsBundled))
        {
            await svc1.InitializeAsync(Token);
            Assert.True((await svc1.DisablePluginAsync("mda.style.endfield", Token)).Succeeded);
        }

        await using (var svc2 = new EditorPluginService(
            userPlugins, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [bundledRoot], EditorPluginAuthorization.IsBundled))
        {
            await svc2.InitializeAsync(Token);
            Assert.Equal(PluginState.Disabled, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.endfield").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.wuthering-waves").State);
        }
    }

    [Fact]
    public async Task T2_F16_04_ReimportingAlreadyInstalledHelloPluginZipFailsWithDuplicateDiagnostic()
    {
        using var scope = new E2ETempScope();
        string installDir = scope.Subdir("plugins");
        string srcDir = scope.Subdir("hello-src");

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            srcDir,
            new PluginManifestSpec
            {
                Id = "mda.hello",
                Name = "Hello",
                EntryAssembly = "Mda.HelloPlugin.dll",
                EntryType = "Mda.HelloPlugin.HelloPlugin"
            },
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace Mda.HelloPlugin;
            public sealed class HelloPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """,
            cancellationToken: Token);

        string zipPath = PluginPackageBuilder.CreateZipFromDirectory(srcDir, scope.FilePath("hello.zip"));
        Assert.True((await PluginPackageInstaller.InstallAsync(zipPath, installDir, Token)).Succeeded);

        var second = await PluginPackageInstaller.InstallAsync(zipPath, installDir, Token);
        Assert.False(second.Succeeded);
        Assert.Contains("mda.hello", second.Diagnostic ?? string.Empty);
    }

    [Fact]
    public async Task T2_F16_05_ShowcasePluginWithOmittedOptionalCapabilityDegradesGracefully()
    {
        using var scope = new E2ETempScope();
        string stagedShowcase = Path.Combine(AppContext.BaseDirectory, "ExampleShowcasePlugins", "mda.examples.api2-showcase");
        Assert.True(Directory.Exists(stagedShowcase), $"Expected staged showcase plugin at '{stagedShowcase}'.");

        string pluginsRoot = scope.Subdir("plugins");
        string staged = scope.Subdir("plugins/mda.examples.api2-showcase");
        foreach (string file in Directory.EnumerateFiles(stagedShowcase, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(staged, Path.GetFileName(file)), overwrite: true);

        string manifestPath = Path.Combine(staged, "mda-plugin.json");
        var node = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var caps = node["capabilities"]!.AsArray();
        for (int i = caps.Count - 1; i >= 0; i--)
        {
            if (string.Equals(caps[i]?.GetValue<string>(), PluginCapabilities.EditorUi, StringComparison.Ordinal))
                caps.RemoveAt(i);
        }
        File.WriteAllText(manifestPath, node.ToJsonString());

        using var ws = new EditorProjectWorkspace();
        ws.PackageCacheDirectory = scope.Subdir("ws-cache");
        ws.PhysicsProviderFactory = () => new NoPhysicsProvider();

        await using var svc = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: ws,
            settingsDirectory: scope.Subdir("settings"));
        await svc.InitializeAsync(Token);
        var plugin = Assert.Single(svc.Manager.Plugins);
        var enable = await svc.EnablePluginAsync(plugin.Id, Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        Assert.Equal(PluginState.Active, svc.Manager.Plugins.Single().State);
    }

    [Fact]
    public async Task T2_A1_01_VerifyBundledPluginsFailsIfGenshinPluginOrWrongCountPresent()
    {
        using var scope = new E2ETempScope();
        string stagedMissing = StageBundledAppCopy(scope, "missing-endfield");
        Directory.Delete(Path.Combine(stagedMissing, "plugins", "mda.style.endfield"), recursive: true);

        var (exitCode, stdout, stderr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            stagedMissing, skipRuntimeLoad: true, workDirectory: scope.Subdir("work-missing"), cancellationToken: Token);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("endfield", stdout + stderr, StringComparison.OrdinalIgnoreCase);

        string stagedExtra = StageBundledAppCopy(scope, "extra-genshin");
        string stagedExtraPlugins = Path.Combine(stagedExtra, "plugins");
        RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedExtraPlugins);
        string injectedDir = Path.Combine(stagedExtraPlugins, "mda.style.genshin");
        Directory.CreateDirectory(injectedDir);
        File.WriteAllText(Path.Combine(injectedDir, "mda-plugin.json"), "{}");
        var extraEx = Assert.ThrowsAny<Exception>(() =>
            RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedExtraPlugins));
        Assert.Contains("mda.style.genshin", extraEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T2_A1_02_PluginManagerIgnoresOrFailsManualGenshinLoadWithoutBundledSupport()
    {
        using var scope = new E2ETempScope();
        string bundledRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
        await using var svc = new EditorPluginService(
            scope.Subdir("user-plugins"),
            scope.FilePath("settings/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [bundledRoot],
            EditorPluginAuthorization.IsBundled,
            settingsDirectory: scope.Subdir("settings"));
        await svc.InitializeAsync(Token);

        var enable = await svc.EnablePluginForStyleAsync("genshin", Token);
        Assert.False(enable.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(enable.Diagnostic));
        Assert.Null(svc.CurrentStyleCatalog.FindStyle("genshin"));
    }

    [Fact]
    public async Task T2_A1_03_PluginDirectoryContainingDuplicateContractsOrPdbFailsVerification()
    {
        using var scope = new E2ETempScope();
        string stagedApp = StageBundledAppCopy(scope, "stray-pdb");
        string stagedPlugins = Path.Combine(stagedApp, "plugins");
        RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedPlugins);
        string wwDir = Path.Combine(stagedPlugins, "mda.style.wuthering-waves");
        File.WriteAllBytes(Path.Combine(wwDir, "Mda.StylePlugin.WutheringWaves.pdb"), [1, 2, 3, 4]);

        var (exitCode, stdoutPdb, stderrPdb) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            stagedApp, skipRuntimeLoad: true, workDirectory: scope.Subdir("work-pdb"), cancellationToken: Token);
        Assert.NotEqual(0, exitCode);
        Assert.Contains(".pdb", stdoutPdb + stderrPdb, StringComparison.OrdinalIgnoreCase);
        var pdbEx = Assert.ThrowsAny<Exception>(() =>
            RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedPlugins));
        Assert.Contains(".pdb", pdbEx.Message, StringComparison.OrdinalIgnoreCase);

        string stagedContracts = StageBundledAppCopy(scope, "dup-contracts");
        string stagedContractsPlugins = Path.Combine(stagedContracts, "plugins");
        RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedContractsPlugins);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "Yukiori.Plugins.Contracts.dll"),
            Path.Combine(stagedContractsPlugins, "mda.style.wuthering-waves", "Yukiori.Plugins.Contracts.dll"));
        var dupEx = Assert.ThrowsAny<Exception>(() =>
            RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedContractsPlugins));
        Assert.Contains("Yukiori.Plugins.Contracts.dll", dupEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T2_A1_04_DisabledBundledPluginPersistsAcrossRestartForThreePluginsOnly()
    {
        using var scope = new E2ETempScope();
        string userPlugins = scope.Subdir("user-plugins");
        string prefsPath = Path.Combine(userPlugins, "enabled.json");
        string bundledRoot = Path.Combine(AppContext.BaseDirectory, "plugins");

        await using (var svc1 = new EditorPluginService(
            userPlugins, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [bundledRoot], EditorPluginAuthorization.IsBundled))
        {
            await svc1.InitializeAsync(Token);
            Assert.Equal(3, svc1.Manager.Plugins.Count);
            Assert.True((await svc1.DisablePluginAsync("mda.style.endfield", Token)).Succeeded);
        }

        await using (var svc2 = new EditorPluginService(
            userPlugins, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [bundledRoot], EditorPluginAuthorization.IsBundled))
        {
            await svc2.InitializeAsync(Token);
            Assert.Equal(3, svc2.Manager.Plugins.Count);
            Assert.Equal(PluginState.Disabled, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.endfield").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.wuthering-waves").State);
        }
    }

    [Fact]
    public void T2_A2_01_PrepareRejectsGenshinAndUnknownPipelineIds()
    {
        var tex = new SceneTexture("diffuse", 2, 2, new byte[2 * 2 * 4]);
        var snapshot = new SceneSnapshot(
            [new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(0, 1, 0), -Vector3.UnitZ, Vector2.One), new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX)],
            [0, 1, 2],
            [new("mat0", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0)],
            [tex]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One)]));
        D3D12GeneratedStyleMaterialSelection[] selections = [new(0, new D3D12GeneratedPmxMapOptions(D3D12GeneratedPmxSurfaceKind.Cloth))];

        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(sourceRest, selections, "genshin", "id-g", "Genshin", Token));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(sourceRest, selections, "", "id-e", "Empty", Token));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(sourceRest, selections, "unknown", "id-u", "Unknown", Token));
    }

    [Fact]
    public void T2_A2_02_RestoreRejectsTamperedGenshinManifestDigestOrUnknownRevision()
    {
        var sourceTex = new SceneTexture("src", 2, 2, new byte[2 * 2 * 4]);
        var map0 = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, new byte[16 * 16 * 4]);
        var map1 = new SceneTexture("GENERATED/mda-four-style-aux-v1/atlas", 16, 16, new byte[16 * 16 * 4]);
        var snapshot = new SceneSnapshot(
            [new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(0, 1, 0), -Vector3.UnitZ, Vector2.One), new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX)],
            [0, 1, 2],
            [new("hair", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0)],
            [sourceTex, map0, map1]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One)]));
        var layout = D3D12MaterialBindingLayout.Capture(sourceRest);
        var g1 = layout.CaptureTexture(1);
        var g2 = layout.CaptureTexture(2);
        var profile = new D3D12MaterialBindingProfile(
            "legacy-tamper", "Legacy", layout.Fingerprint,
            [new(0, D3D12CharacterMaterialRole.Hair,
                pluginBindings: [new StyleMaterialBindingData("genshin", "hair-atlas", new Dictionary<string, int> { ["lightmap"] = 1, ["atlas"] = 2 })],
                textureGuards: [g1, g2])],
            layout.Version, pipelineId: "genshin");

        JsonObject MakeManifest(string sha, string rev) => new()
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = rev,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "legacy-tamper",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = sha,
                ["sourceWidth"] = 2,
                ["sourceHeight"] = 2,
                ["options"] = new JsonObject { ["kind"] = (int)D3D12GeneratedPmxSurfaceKind.Hair, ["mapSize"] = 16, ["heightFromLuminanceStrength"] = 0.0 },
                ["outputs"] = new JsonArray(
                    new JsonObject { ["name"] = "lightmap", ["guard"] = new JsonObject { ["sourceSceneTextureOrdinal"] = 1, ["width"] = 16, ["height"] = 16, ["kind"] = (int)g1.Kind, ["rgbaSha256"] = g1.RgbaSha256 }, ["userEdited"] = false },
                    new JsonObject { ["name"] = "atlas", ["guard"] = new JsonObject { ["sourceSceneTextureOrdinal"] = 2, ["width"] = 16, ["height"] = 16, ["kind"] = (int)g2.Kind, ["rgbaSha256"] = g2.RgbaSha256 }, ["userEdited"] = false })
            })
        };

        string validSha = Convert.ToHexString(SHA256.HashData(sourceTex.Rgba));
        byte[] tamperedDigest = Encoding.UTF8.GetBytes(MakeManifest(new string('0', 64), D3D12GeneratedStyleMaterialPreparation.GeneratorRevision).ToJsonString());
        byte[] unknownRev = Encoding.UTF8.GetBytes(MakeManifest(validSha, "unknown-rev-v99").ToJsonString());

        Assert.Throws<InvalidDataException>(() => D3D12GeneratedStyleMaterialPreparation.Restore(sourceRest, profile, tamperedDigest));
        Assert.Throws<InvalidDataException>(() => D3D12GeneratedStyleMaterialPreparation.Restore(sourceRest, profile, unknownRev));
    }

    [Fact]
    public void T2_A2_03_LegacySchemaV1ToV12RejectsCrossStyleInvalidEncodingsAndUnknownFields()
    {
        var tex = new JsonObject
        {
            ["sourceSceneTextureOrdinal"] = 0,
            ["width"] = 2,
            ["height"] = 2,
            ["kind"] = "Image",
            ["rgbaSha256"] = new string('a', 64)
        };
        var row = new JsonObject
        {
            ["localMaterialIndex"] = 0,
            ["role"] = "Face",
            ["faceNormalShadeStrength"] = 0.35,
            ["faceGeometricShadowStrength"] = 1.0,
            ["eyeGeometricShadowStrength"] = 0.2,
            ["pmxMaterialTreatment"] = null,
            ["face"] = new JsonObject
            {
                ["pipelineId"] = "star-rail",
                ["primary"] = tex,
                ["secondary"] = null,
                ["headBasis"] = "FixedWorld",
                ["headWorldForward"] = new JsonArray(0, 0, 1),
                ["headWorldRight"] = new JsonArray(1, 0, 0),
                ["transition"] = 0.01,
                ["offset"] = 0.5,
                ["encoding"] = "GenshinSoftFace"
            },
            ["genshinHair"] = null,
            ["starMcHair"] = null,
            ["endfieldRim"] = null,
            ["genshinHairAtlas"] = null,
            ["endfieldHair"] = null,
            ["endfieldMatcap"] = null,
            ["genshinMetallic"] = null,
            ["starMcBody"] = null
        };
        var doc = new JsonObject
        {
            ["format"] = "mda-d3d12-material-binding-profile",
            ["schemaVersion"] = 12,
            ["stableId"] = "bad-legacy",
            ["name"] = "Bad",
            ["layoutVersion"] = 1,
            ["layoutFingerprint"] = new string('a', 64),
            ["materials"] = new JsonArray(row)
        };

        Assert.Throws<InvalidDataException>(() =>
            D3D12MaterialBindingProfileJson.Decode(Encoding.UTF8.GetBytes(doc.ToJsonString())));

        row["face"]!["pipelineId"] = "genshin";
        doc["unexpectedField"] = 1;
        Assert.Throws<InvalidDataException>(() =>
            D3D12MaterialBindingProfileJson.Decode(Encoding.UTF8.GetBytes(doc.ToJsonString())));
    }

    [Fact]
    public void T2_A2_04_PmaRenderingStyleStateRejectsInvalidGenshinOverrideGuidOrControlChars()
    {
        Assert.Throws<ArgumentException>(() => new RenderingPresetReference("genshin bad!"));
        Assert.Throws<ArgumentException>(() => new RenderingPresetReference("genshin\n"));
        Assert.Throws<ArgumentException>(() => new RenderingPresetReference(new string('g', 129)));

        using var scope = new E2ETempScope();
        string basePma = scope.FilePath("base.pma");
        using (var srcSession = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("src"), out _, out _, cancellationToken: Token))
            PmaProjectStore.Save(basePma, srcSession, cancellationToken: Token);

        string MutateStyleExt(string suffix, Action<JsonObject> mutate)
        {
            string copy = scope.FilePath($"mut-{suffix}.pma");
            File.Copy(basePma, copy, overwrite: true);
            using var zip = ZipFile.Open(copy, ZipArchiveMode.Update);
            var manifestEntry = zip.GetEntry("manifest.json")!;
            JsonObject root;
            using (var r = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
                root = JsonNode.Parse(r.ReadToEnd())!.AsObject();
            var opt = root["optionalExtensions"]?.AsObject() ?? new JsonObject();
            root["optionalExtensions"] = opt;
            var styleObj = new JsonObject
            {
                ["version"] = SceneRenderingStyles.ExtensionVersion,
                ["defaultStyle"] = "genshin",
                ["modelOverrides"] = new JsonObject()
            };
            mutate(styleObj);
            opt[SceneRenderingStyles.ExtensionName] = styleObj;
            manifestEntry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
            w.Write(root.ToJsonString());
            return copy;
        }

        string badGuidPma = MutateStyleExt("bad-guid", s =>
            s["modelOverrides"]!.AsObject()[Guid.NewGuid().ToString("D")] = "genshin");
        Assert.Throws<InvalidDataException>(() => PmaProjectStore.Load(
            badGuidPma, scope.Subdir("cache-guid"), SyntheticAssetBuilders.LoadModelAsset, new NoPhysicsProvider(), cancellationToken: Token));

        string badRefPma = MutateStyleExt("bad-ref", s => s["defaultStyle"] = "genshin bad");
        Assert.Throws<InvalidDataException>(() => PmaProjectStore.Load(
            badRefPma, scope.Subdir("cache-ref"), SyntheticAssetBuilders.LoadModelAsset, new NoPhysicsProvider(), cancellationToken: Token));
    }

    [Fact]
    public async Task T2_A2_05_SchemaV14MaterialBindingProfileWithDormantGenshinBindingResolvesGracefully()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var tex = new SceneTexture("tex", 2, 2, new byte[2 * 2 * 4]);
        var snapshot = new SceneSnapshot(
            [new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(0, 1, 0), -Vector3.UnitZ, Vector2.One), new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX)],
            [0, 1, 2],
            [new("mat0", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f)],
            [tex, tex, tex, tex]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One)]));
        var layout = D3D12MaterialBindingLayout.Capture(sourceRest);

        var wwBody = new StyleMaterialBindingData(
            "wuthering-waves", "body",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["warmBandStrength"] = 0.5 });
        var dormantGenshin = new StyleMaterialBindingData(
            "genshin", "hair",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["texture"] = 0 });

        var profile = new D3D12MaterialBindingProfile(
            "v14-mixed", "Mixed Dormant Profile", layout.Fingerprint,
            [
                new D3D12MaterialBindingProfileRow(
                    0, D3D12CharacterMaterialRole.Body,
                    pluginBindings: [dormantGenshin, wwBody],
                    textureGuards: [layout.CaptureTexture(0), layout.CaptureTexture(1), layout.CaptureTexture(2), layout.CaptureTexture(3)])
            ],
            layout.Version, pipelineId: "wuthering-waves");

        byte[] encoded = D3D12MaterialBindingProfileJson.Encode(profile);
        var decoded = D3D12MaterialBindingProfileJson.Decode(encoded, "v14-mixed");
        var decodedRow = Assert.Single(decoded.Materials);
        Assert.Equal(2, decodedRow.PluginBindings.Count);
        Assert.Contains(decodedRow.PluginBindings, static b => b.StyleId == "genshin" && b.ModeId == "hair");
        Assert.Contains(decodedRow.PluginBindings, static b => b.StyleId == "wuthering-waves" && b.ModeId == "body");
        var resolved = D3D12MaterialBindingProfileResolver.Resolve(decoded, sourceRest, Guid.NewGuid(), "wuthering-waves", catalog);
        var active = Assert.Single(resolved.PluginBindings);
        Assert.Equal("wuthering-waves", active.Binding.StyleId);

        // Host material binding validation ignores absent "genshin" style safely.
        D3D12ViewPluginMaterialBindings.Validate(
            resolved.CharacterMaterials,
            [new D3D12ViewPluginMaterialBinding(Guid.NewGuid(), 0, dormantGenshin)],
            catalog);
    }

    [Fact]
    public async Task T2_A3_01_WutheringWavesClassifyMaterialExplicitRoleOverridesBindingAndHandlesNullContext()
    {
        var style = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        Assert.Throws<ArgumentNullException>(() => style.ClassifyMaterial(null!));

        var faceBinding = new StyleMaterialBindingData(
            "wuthering-waves", "face-sdf",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.05, ["offset"] = 0.5 },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = "GrayRed" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));

        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: StyleMaterialRole.Body, GuessMaterialRoles: false, Bindings: [faceBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "   ", ExplicitRole: null, GuessMaterialRoles: true, Bindings: null)).ResolvedRole);
    }

    [Fact]
    public async Task T2_A3_02_WutheringWavesFaceSdfRejectsInvalidEncodingAndSecondaryTexture()
    {
        var style = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        StyleValidationResult Validate(string encoding, int? secondary, StyleMaterialRole role = StyleMaterialRole.Face)
        {
            var slots = new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0 };
            if (secondary.HasValue) slots["secondary"] = secondary.Value;
            var binding = new StyleMaterialBindingData(
                "wuthering-waves", "face-sdf", slots,
                new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.05, ["offset"] = 0.5 },
                StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = encoding },
                BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
            return style.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, "face", role, [binding], 2));
        }

        var r1 = Validate("EndfieldRgbCmM", null);
        Assert.False(r1.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(r1.ErrorMessage));

        var r2 = Validate("", null);
        Assert.False(r2.IsValid);

        var r3 = Validate("Alpha", 0);
        Assert.False(r3.IsValid);

        var r4 = Validate("Alpha", null, StyleMaterialRole.Body);
        Assert.False(r4.IsValid);
    }

    [Fact]
    public async Task T2_A3_06_WutheringWavesDedicatedBindingTakesPrecedenceOverGlobalDefaultReturn()
    {
        var style = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var bodyBinding = new StyleMaterialBindingData(
            "wuthering-waves", "body",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["warmBandStrength"] = 0.5 });
        var globals = new StyleMaterialBindingData(
            "wuthering-waves", "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 1.6 });

        var draw = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(style).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "body", StyleMaterialRole.Body, [bodyBinding],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, 0, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0f, 0f, -5f),
            null, null, style.DefaultFaceEye, StyleGlobalParameters: globals), StyleV2SemanticRole.Body);
        Assert.NotNull(draw);
        Assert.Equal("body", draw!.ShaderModuleId);
    }

    [Fact]
    public async Task T2_A5_01_EndfieldClassifyMaterialNullContextAndExplicitRolePrecedence()
    {
        var style = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        Assert.Throws<ArgumentNullException>(() => style.ClassifyMaterial(null!));

        var hairBinding = new StyleMaterialBindingData(
            "endfield", "hair",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["texture"] = 0 },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["paletteColor"] = [1f, 1f, 1f] });
        var matcapBinding = new StyleMaterialBindingData(
            "endfield", "matcap",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["p"] = 1, ["matcap"] = 2 },
            BoolValues: new Dictionary<string, bool>(StringComparer.Ordinal) { ["coupleEndfieldPalette"] = true },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["baseColor"] = [1f, 1f, 1f] },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["matcapEncoding"] = "LinearRgb" });

        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: StyleMaterialRole.Body, GuessMaterialRoles: false, Bindings: [hairBinding, matcapBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [matcapBinding])).ResolvedRole);
    }

    [Fact]
    public async Task T2_A5_02_EndfieldRejectsOrphanPaletteBaseImageHighlightRangeAndInvalidMatcapCoupling()
    {
        var style = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var orphanPalette = new StyleMaterialBindingData(
            "endfield", "palette",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["palette"] = 0, ["baseImage"] = 1 });
        var orphanHighlight = new StyleMaterialBindingData("endfield", "highlight-range");
        var orphanBaseImage = new StyleMaterialBindingData(
            "endfield", "base-image",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["baseImage"] = 0 });
        var uncoupledMatcap = new StyleMaterialBindingData(
            "endfield", "matcap",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["p"] = 1, ["matcap"] = 2 },
            BoolValues: new Dictionary<string, bool>(StringComparer.Ordinal) { ["coupleEndfieldPalette"] = false },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["baseColor"] = [1f, 1f, 1f] },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["matcapEncoding"] = "LinearRgb" });
        var hair = new StyleMaterialBindingData(
            "endfield", "hair",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["texture"] = 0 },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["paletteColor"] = [0.2f, 0.2f, 0.2f] });

        Assert.False(style.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, "m", StyleMaterialRole.Body, [orphanPalette], 3)).IsValid);
        Assert.False(style.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, "m", StyleMaterialRole.Body, [orphanHighlight], 3)).IsValid);
        Assert.False(style.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, "m", StyleMaterialRole.Body, [orphanBaseImage], 3)).IsValid);
        Assert.False(style.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, "h", StyleMaterialRole.Hair, [uncoupledMatcap, hair], 3)).IsValid);
    }

    internal static string StageBundledAppCopy(E2ETempScope scope, string name)
    {
        string stagedApp = scope.Subdir(name);
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string sourceApp = T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot);

        foreach (string file in Directory.EnumerateFiles(sourceApp, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(stagedApp, Path.GetFileName(file)), overwrite: true);

        string srcPlugins = Path.Combine(sourceApp, "plugins");
        string dstPlugins = Path.Combine(stagedApp, "plugins");
        foreach (string dir in Directory.EnumerateDirectories(srcPlugins))
        {
            string targetDir = Path.Combine(dstPlugins, Path.GetFileName(dir));
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(dir, file);
                string dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, overwrite: true);
            }
        }
        return stagedApp;
    }
}

[Trait("Tier", "Tier2")]
[Trait("Feature", "F16")]
[Collection(E2EUiCollection.Name)]
public sealed class T2_F16_StylePluginUiNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_A1_05_EditorStyleCatalogOrderingHandlesMissingOrUnknownStylesCleanly()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = T1_F16_StylePluginUiAndPmaCompatTests.CopyBundledPlugins(scope);
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var svc = T1_F16_StylePluginUiAndPmaCompatTests.CreateBundledPluginService(pluginsRoot, scope, shell.Workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    Assert.True((await svc.DisablePluginAsync("mda.style.endfield", Token)).Succeeded);

                    using var srcSession = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("src"), out _, out _, cancellationToken: Token);
                    srcSession.SetDefaultRenderingStyle(new RenderingPresetReference("com.e2e.z-custom"), Token);
                    string pma = scope.FilePath("unknown-style.pma");
                    PmaProjectStore.Save(pma, srcSession, cancellationToken: Token);

                    shell.Workspace.Open(pma, Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    string[] ids = shell.StyleInspector.Options.Select(static o => o.StableId).ToArray();
                    Assert.Contains("mmd", ids);
                    Assert.Contains("star-rail", ids);
                    Assert.Contains("wuthering-waves", ids);
                    Assert.DoesNotContain("endfield", ids);
                    Assert.DoesNotContain("genshin", ids, StringComparer.OrdinalIgnoreCase);

                    Guid actorId = shell.Workspace.Session!.Objects[0].Id;
                    var vm = new EditorModelPropertiesViewModel(shell.Workspace, actorId);
                    Assert.DoesNotContain(vm.StyleChoices, static c => string.Equals(c.Reference?.StableId, "genshin", StringComparison.OrdinalIgnoreCase));
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T2_A2_06_SwitchingAwayFromRetainedGenshinStyleInInspectorClearsMissingBannerAndPreventsReselect()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = T1_F16_StylePluginUiAndPmaCompatTests.CopyBundledPlugins(scope);
        string pma = scope.FilePath("legacy-switch.pma");
        using (var srcSession = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("src"), out _, out _, cancellationToken: Token))
        {
            srcSession.SetDefaultRenderingStyle(new RenderingPresetReference("genshin"), Token);
            PmaProjectStore.Save(pma, srcSession, cancellationToken: Token);
        }

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var svc = T1_F16_StylePluginUiAndPmaCompatTests.CreateBundledPluginService(pluginsRoot, scope, shell.Workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    shell.Workspace.Open(pma, Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.True(shell.StyleInspector.HasMissingStyle);
                    Assert.Equal("genshin", shell.StyleInspector.MissingStyleId);

                    int endfieldIdx = -1;
                    for (int i = 0; i < shell.StyleInspector.Options.Count; i++)
                    {
                        if (string.Equals(shell.StyleInspector.Options[i].StableId, "endfield", StringComparison.Ordinal))
                        {
                            endfieldIdx = i;
                            break;
                        }
                    }
                    Assert.True(endfieldIdx >= 0);
                    shell.StyleInspector.SelectedIndex = endfieldIdx;
                    HeadlessUiHarness.PumpUi();

                    Assert.False(shell.StyleInspector.HasMissingStyle);
                    Assert.DoesNotContain(shell.StyleInspector.Options, static o => string.Equals(o.StableId, "genshin", StringComparison.OrdinalIgnoreCase));
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }
}

[Trait("Tier", "Tier2")]
[Trait("Feature", "F16")]
[Trait("Category", "Gpu")]
[Collection(E2EGpuCollection.Name)]
public sealed class T2_F16_StylePluginGpuNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int Width = 128;
    private const int Height = 96;

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A3_03_WutheringWavesFaceSdfGrayRedWithZeroAlphaVsAlphaWithZeroRgb()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);
        var probeTex = D3D12GpuHarness.CreateDualChannelSdfProbeTexture();
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: Vector3.UnitX,
            lightDirection: Vector3.UnitX,
            diffuse: new Vector4(0.6f, 0.4f, 0.2f, 1f),
            uvMin: 0.375f,
            uvMax: 0.375f,
            textures: [probeTex],
            materialName: "face");
        var pmx = SyntheticAssetBuilders.CreateMinimalPmxModel(textureNames: ["probe.png"]);
        var objId = new Guid("44444444-4444-4444-4444-444444444444");

        StyleMaterialBindingData MakeSdf(string encoding, Vector3 right) => new(
            "wuthering-waves", "face-sdf",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.1, ["offset"] = 1.0 },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = encoding },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: right));

        // Pixel 2 of probeTex: R=200, A=30 -> GrayRed is lit, Alpha is dark.
        byte[] grayRight = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("GrayRed", Vector3.UnitX))],
            styleCatalog: catalog, objectId: objId, cancellationToken: Token);
        byte[] alphaRight = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("Alpha", Vector3.UnitX))],
            styleCatalog: catalog, objectId: objId, cancellationToken: Token);

        var pGrayRight = D3D12GpuHarness.SamplePixel(grayRight, Width, Width / 2, Height / 2);
        var pAlphaRight = D3D12GpuHarness.SamplePixel(alphaRight, Width, Width / 2, Height / 2);
        Assert.True(pGrayRight.R > pAlphaRight.R + 25, $"Expected GrayRed lit ({pGrayRight.R}) > Alpha dark ({pAlphaRight.R}).");

        // Reversing right basis samples pixel 1 (R=30, A=200) -> Alpha is lit, GrayRed is dark.
        byte[] grayFlip = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("GrayRed", -Vector3.UnitX))],
            styleCatalog: catalog, objectId: objId, cancellationToken: Token);
        byte[] alphaFlip = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("Alpha", -Vector3.UnitX))],
            styleCatalog: catalog, objectId: objId, cancellationToken: Token);

        var pGrayFlip = D3D12GpuHarness.SamplePixel(grayFlip, Width, Width / 2, Height / 2);
        var pAlphaFlip = D3D12GpuHarness.SamplePixel(alphaFlip, Width, Width / 2, Height / 2);
        Assert.True(pAlphaFlip.R > pGrayFlip.R + 25, $"Expected flipped Alpha lit ({pAlphaFlip.R}) > GrayRed dark ({pGrayFlip.R}).");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A3_04_WutheringWavesBodyWarmBandZeroAndOutOfRangeRejected()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        StyleValidationResult ValidateWarm(double warmBandStrength)
        {
            var binding = new StyleMaterialBindingData(
                "wuthering-waves", "body",
                new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
                new Dictionary<string, double>(StringComparer.Ordinal) { ["warmBandStrength"] = warmBandStrength });
            return ww.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, "body", StyleMaterialRole.Body, [binding], 4));
        }

        Assert.False(ValidateWarm(-0.1).IsValid);
        Assert.False(ValidateWarm(1.5).IsValid);
        Assert.False(ValidateWarm(double.NaN).IsValid);
        Assert.True(ValidateWarm(0.0).IsValid);

        var catalog = new D3D12ViewStyleCatalog([ww]);
        var tex = new SceneTexture("tex", 2, 2, [132, 128, 0, 255, 132, 128, 0, 255, 132, 128, 0, 255, 132, 128, 0, 255]);
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, Vector3.UnitX, new Vector4(0.75f, 0.75f, 0.75f, 1f), textures: [tex, tex, tex, tex], materialName: "body");
        var pmx = SyntheticAssetBuilders.CreateMinimalPmxModel(textureNames: ["n.png", "d.png", "m.png", "mc.png"]);
        var objId = new Guid("55555555-5555-5555-5555-555555555555");
        var zeroWarmBinding = new StyleMaterialBindingData(
            "wuthering-waves", "body",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["warmBandStrength"] = 0.0 });

        byte[] rendered = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, zeroWarmBinding)],
            styleCatalog: catalog, objectId: objId, cancellationToken: Token);
        Assert.Equal(Width * Height * 4, rendered.Length);
        Assert.Contains(rendered, static b => b > 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A3_05_WutheringWavesGlobalStyleParametersClampOutOfRangeAndIgnoreEmptyBinding()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var emptyGlobals = new StyleMaterialBindingData("wuthering-waves", "global");
        Assert.Null(Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(ww).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "body", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0, 0, -5), null, null, ww.DefaultFaceEye, StyleGlobalParameters: emptyGlobals), StyleV2SemanticRole.Body)!.StylizedShadingOverride);

        var extremeGlobals = new StyleMaterialBindingData(
            "wuthering-waves", "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["brightness"] = 100.0,
                ["saturation"] = 50.0,
                ["contrast"] = 5.0
            });
        var draw = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(ww).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "body", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0, 0, -5), null, null, ww.DefaultFaceEye, StyleGlobalParameters: extremeGlobals), StyleV2SemanticRole.Body);
        Assert.NotNull(draw?.StylizedShadingOverride);
        Assert.InRange(draw!.StylizedShadingOverride!.Brightness, 0f, 3f);
        Assert.InRange(draw.StylizedShadingOverride.Saturation, 0f, 3f);

        var catalog = new D3D12ViewStyleCatalog([ww]);
        var scene = D3D12GpuHarness.CreateSphereScene();
        byte[] rendered = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal) { ["wuthering-waves"] = extremeGlobals });
        Assert.Contains(rendered, static b => b > 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A4_01_WutheringWavesOrdinaryPmxRespectsZeroTransitionWidthAndNullStylizedShading()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);

        Assert.Throws<ArgumentException>(static () => CharacterToonMath.Validate(new CharacterToonResponse(0.5f, 0f)));

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp);

        // 1) Null StylizedShading guard: post hooks (0.72x backface darkening, dual warm bands) remain inert.
        var fbScene = D3D12GpuHarness.CreateDoubleSidedLightScene();
        var nullMap = new D3D12SurfaceStyleMap(["wuthering-waves", "wuthering-waves"], registeredStyles: catalog.Registrations);
        Assert.Null(nullMap.EffectiveStylizedShading(0));
        Assert.Null(nullMap.EffectiveStylizedShading(1));
        var nullCapture = session.Capture(fbScene, Width, Height, surfaceStyles: nullMap);
        double nullFront = D3D12GpuHarness.ComputeRegionMeanLuma(nullCapture.Rgba, Width, 44, 16, 84, 38);
        double nullBack = D3D12GpuHarness.ComputeRegionMeanLuma(nullCapture.Rgba, Width, 44, 58, 84, 80);
        Assert.InRange(Math.Abs(nullFront - nullBack), 0.0, 2.0);

        var activeMap = new D3D12SurfaceStyleMap(["wuthering-waves", "wuthering-waves"], registeredStyles: catalog.Registrations)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Body, D3D12CharacterMaterialRole.Body]
        };
        Assert.NotNull(activeMap.EffectiveStylizedShading(0));
        var activeCapture = session.Capture(fbScene, Width, Height, surfaceStyles: activeMap);
        double activeFront = D3D12GpuHarness.ComputeRegionMeanLinearLuma(activeCapture.Rgba, Width, 44, 16, 84, 38);
        double activeBack = D3D12GpuHarness.ComputeRegionMeanLinearLuma(activeCapture.Rgba, Width, 44, 58, 84, 80);
        Assert.True(activeBack < activeFront * 0.85,
            $"Expected active StylizedShading backface darkening (linear): back={activeBack:F4} vs front={activeFront:F4}.");
        D3D12GpuHarness.AssertPixelsDiffer(nullCapture.Rgba, activeCapture.Rgba, minMeanAbsDiff: 5.0);

        // 2) Crisp step boundary (near-zero TransitionWidth = 1e-4f) vs wide softened TransitionWidth = 0.35f.
        const int wide = 256;
        const int tall = 128;
        var baseSphere = D3D12GpuHarness.CreateSphereScene(
            diffuse: new Vector4(0.75f, 0.75f, 0.75f, 1f),
            lightDirection: Vector3.Normalize(new Vector3(0.95f, 0f, -0.30f)));
        var mat0 = baseSphere.Surface.Snapshot.Materials[0] with { Specular = Vector3.Zero };
        var matteSnapshot = new Yukiori.Core.SceneSnapshot(
            baseSphere.Surface.Snapshot.Vertices.ToArray(),
            baseSphere.Surface.Snapshot.Indices.ToArray(),
            [mat0],
            camera: baseSphere.Surface.Snapshot.Camera,
            lightDirection: baseSphere.Surface.Snapshot.LightDirection);
        var matteSphere = new OriginalFrameScene(
            new OriginalStyleScene(matteSnapshot, baseSphere.Surface.Materials.ToArray(), baseSphere.Surface.Profile),
            options: baseSphere.Options);

        var crispMap = new D3D12SurfaceStyleMap(
            ["wuthering-waves"],
            [new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Body, ToonResponse: new CharacterToonResponse(0.5f, 1e-4f))],
            catalog.Registrations);
        var softMap = new D3D12SurfaceStyleMap(
            ["wuthering-waves"],
            [new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Body, ToonResponse: new CharacterToonResponse(0.5f, 0.35f))],
            catalog.Registrations);

        var crispCapture = session.Capture(matteSphere, wide, tall, surfaceStyles: crispMap);
        var softCapture = session.Capture(matteSphere, wide, tall, surfaceStyles: softMap);
        Assert.Contains(crispCapture.Rgba, static b => b > 0);
        D3D12GpuHarness.AssertPixelsDiffer(crispCapture.Rgba, softCapture.Rgba, minMeanAbsDiff: 0.5);

        double crispShadowLuma = D3D12GpuHarness.ComputeRegionMeanLuma(crispCapture.Rgba, wide, 148, tall / 2 - 4, 162, tall / 2 + 4);
        double crispLitLuma = D3D12GpuHarness.ComputeRegionMeanLuma(crispCapture.Rgba, wide, 90, tall / 2 - 4, 106, tall / 2 + 4);
        double softShadowLuma = D3D12GpuHarness.ComputeRegionMeanLuma(softCapture.Rgba, wide, 148, tall / 2 - 4, 162, tall / 2 + 4);
        double softLitLuma = D3D12GpuHarness.ComputeRegionMeanLuma(softCapture.Rgba, wide, 90, tall / 2 - 4, 106, tall / 2 + 4);

        Assert.True(crispLitLuma > crispShadowLuma + 20.0, $"Expected crisp binary step contrast: lit={crispLitLuma:F2} vs shadow={crispShadowLuma:F2}.");
        int crispBand = D3D12GpuHarness.CountTransitionBandPixels(crispCapture.Rgba, wide, tall / 2, crispShadowLuma, crispLitLuma, margin: 5.0);
        int softBand = D3D12GpuHarness.CountTransitionBandPixels(softCapture.Rgba, wide, tall / 2, softShadowLuma, softLitLuma, margin: 5.0);
        Assert.Equal(0, crispBand);
        Assert.True(softBand > 0, $"Expected softened transition band > 0 pixels, got {softBand}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A4_02_WutheringWavesOrdinaryPmxEyeRoleSuppressesShadowAndWarmBand()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);
        var scene = D3D12GpuHarness.CreateSelfShadowScene("eye", diffuse: new Vector4(0.8f, 0.8f, 0.8f, 1f));
        var objId = new Guid("11111111-1111-1111-1111-111111111111");

        byte[] eyePixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Eye, true)
            ]);
        byte[] bodyPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Body, true)
            ]);

        var shadowPt = ProjectPoint(scene, new Vector3(-0.9f, 0f, 0f));
        var litPt = ProjectPoint(scene, new Vector3(0.9f, 0f, 0f));
        double eyeShadowLuma = PixelLuma(eyePixels, shadowPt.X, shadowPt.Y);
        double eyeLitLuma = PixelLuma(eyePixels, litPt.X, litPt.Y);
        double bodyShadowLuma = PixelLuma(bodyPixels, shadowPt.X, shadowPt.Y);
        Assert.True(eyeShadowLuma / Math.Max(1.0, eyeLitLuma) > 0.80,
            $"Expected Eye to suppress shadow attenuation: shadow={eyeShadowLuma:F2}, lit={eyeLitLuma:F2}.");
        Assert.True(eyeShadowLuma > bodyShadowLuma + 20.0,
            $"Expected Eye shadow pixel ({eyeShadowLuma:F2}) brighter than Body ({bodyShadowLuma:F2}).");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A4_03_WutheringWavesOrdinaryPmxOutlineRespectsMaterialEdgeFlag()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        Assert.True(ww.DefaultOutline.RespectMaterialEdgeFlag);
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var withEdge = D3D12GpuHarness.CreateSphereScene(includeOutline: true, outlineWidth: 0.45f, outlineColor: new Vector4(0f, 1f, 0f, 1f));
        var withoutEdge = new OriginalFrameScene(
            withEdge.Surface,
            outline: new OriginalOutlineData(
                withEdge.Outline!.Vertices.ToArray(),
                [new OriginalOutlineMaterial(0.45f, new Vector4(0f, 1f, 0f, 1f), DrawEnabled: false)]),
            outlineOptions: withEdge.OutlineOptions,
            options: withEdge.Options,
            materials: withEdge.Materials.ToArray());

        byte[] pWith = await CaptureAsync(withEdge, "wuthering-waves", catalog);
        byte[] pWithout = await CaptureAsync(withoutEdge, "wuthering-waves", catalog);
        int diffPixels = D3D12GpuHarness.CountDifferingPixels(pWith, pWithout, channelTolerance: 5);
        Assert.True(diffPixels >= 20, $"Expected authored outline difference >= 20 pixels, actual {diffPixels}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A4_04_WutheringWavesOrdinaryPmxZeroWarmStrengthDisablesDualWarmEdge()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);
        var terminatorNormal = Vector3.Normalize(new Vector3(MathF.Sqrt(1f - 0.08f * 0.08f), 0f, -0.08f));
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(terminatorNormal, -Vector3.UnitZ, new Vector4(0.7f, 0.7f, 0.7f, 1f), materialName: "body");

        byte[] defaultPixels = await CaptureAsync(scene, "wuthering-waves", catalog);
        byte[] zeroWarmPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["wuthering-waves"] = new StyleMaterialBindingData(
                    "wuthering-waves", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["warmStrength"] = 0.0 })
            });

        double defaultWarmth = D3D12GpuHarness.ComputeRegionMeanWarmth(defaultPixels, Width, 0, 0, Width, Height);
        double zeroWarmth = D3D12GpuHarness.ComputeRegionMeanWarmth(zeroWarmPixels, Width, 0, 0, Width, Height);
        Assert.True(defaultWarmth > zeroWarmth + 8.0, $"Expected warmStrength=0 to drop warmth: def={defaultWarmth:F2} vs zero={zeroWarmth:F2}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A4_05_WutheringWavesOrdinaryPmxZeroBrightnessFloorAndZeroSaturationGrayscale()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new Vector4(0.95f, 0.35f, 0.20f, 1f), materialName: "body");

        byte[] zeroBrightnessPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["wuthering-waves"] = new StyleMaterialBindingData(
                    "wuthering-waves", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 0.0 })
            });
        byte[] floorBrightnessPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["wuthering-waves"] = new StyleMaterialBindingData(
                    "wuthering-waves", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 0.5 })
            });
        var floorCenter = D3D12GpuHarness.SamplePixel(zeroBrightnessPixels, Width, Width / 2, Height / 2);
        Assert.True(floorCenter.A > 0);
        D3D12GpuHarness.AssertPixelsMatch(zeroBrightnessPixels, floorBrightnessPixels, maxChannelTolerance: 0);

        byte[] grayPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["wuthering-waves"] = new StyleMaterialBindingData(
                    "wuthering-waves", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["saturation"] = 0.0, ["warmStrength"] = 0.0 })
            });

        var center = D3D12GpuHarness.SamplePixel(grayPixels, Width, Width / 2, Height / 2);
        Assert.True(center.A > 0);
        Assert.InRange(Math.Abs(center.R - center.G), 0, 2);
        Assert.InRange(Math.Abs(center.G - center.B), 0, 2);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A5_03_EndfieldGlobalStyleParametersClampExtremesAndEmptyReturnsNull()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var emptyGlobals = new StyleMaterialBindingData("endfield", "global");
        Assert.Null(Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(ef).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "body", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0, 0, -5), null, null, ef.DefaultFaceEye, StyleGlobalParameters: emptyGlobals), StyleV2SemanticRole.Body)!.StylizedShadingOverride);

        var extremeGlobals = new StyleMaterialBindingData(
            "endfield", "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["brightness"] = -10.0,
                ["contrast"] = -9.0,
                ["rimStrength"] = 99.0,
                ["shadowStrength"] = 99.0
            });
        var draw = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(ef).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "body", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0, 0, -5), null, null, ef.DefaultFaceEye, StyleGlobalParameters: extremeGlobals), StyleV2SemanticRole.Body);
        Assert.NotNull(draw?.StylizedShadingOverride);
        var clamped = draw!.StylizedShadingOverride!;
        Assert.Equal(0.5f, clamped.Brightness);
        Assert.Equal(-0.5f, clamped.Contrast);
        Assert.Equal(1f, clamped.RimStrength);
        Assert.Equal(1f, clamped.ShadowStrength);

        var catalog = new D3D12ViewStyleCatalog([ef]);
        var scene = D3D12GpuHarness.CreateSphereScene();
        byte[] rendered = await CaptureAsync(scene, "endfield", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal) { ["endfield"] = extremeGlobals });
        Assert.Equal(Width * Height * 4, rendered.Length);
        Assert.Contains(rendered, static b => b > 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A5_04_EndfieldOrdinaryPmxNonHairRolesNeverReceiveHairMicroStriation()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ef]);
        var objId = new Guid("11111111-1111-1111-1111-111111111111");
        var noRim = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["endfield"] = new StyleMaterialBindingData("endfield", "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.0 })
        };

        foreach (var role in new[] { D3D12CharacterMaterialRole.Body, D3D12CharacterMaterialRole.Face, D3D12CharacterMaterialRole.Eye })
        {
            var quad = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new Vector4(0.8f, 0.8f, 0.8f, 1f), uvMin: 0f, uvMax: 0.01f, materialName: "nonhair");
            byte[] pixels = await CaptureAsync(quad, "endfield", catalog,
                characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, role, true)],
                globals: noRim);
            int opaqueCount = 0;
            for (int y = 36; y < 60; y++)
            {
                for (int x = 44; x < 84; x++)
                {
                    if (D3D12GpuHarness.SamplePixel(pixels, Width, x, y).A >= 250)
                        opaqueCount++;
                }
            }
            Assert.True(opaqueCount >= 480, $"Expected opaque rendered surface for role {role}, got {opaqueCount} pixels.");
            double diff = D3D12GpuHarness.ComputeHorizontalAdjacentLumaDiff(pixels, Width, 44, 36, 84, 60);
            Assert.True(diff < 0.5, $"Role {role} must not show Hair UV micro-striation (diff={diff:F3}).");
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A5_05_EndfieldOrdinaryPmxNullStylizedShadingPreservesExactLightResponse()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ef]);

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp);
        var fbScene = D3D12GpuHarness.CreateDoubleSidedLightScene();
        var directMap = new D3D12SurfaceStyleMap(["endfield", "endfield"], registeredStyles: catalog.Registrations);
        Assert.Null(directMap.EffectiveStylizedShading(0));
        Assert.Null(directMap.EffectiveStylizedShading(1));
        var nullCapture = session.Capture(fbScene, Width, Height, surfaceStyles: directMap);
        double nullFront = D3D12GpuHarness.ComputeRegionMeanLuma(nullCapture.Rgba, Width, 44, 16, 84, 38);
        double nullBack = D3D12GpuHarness.ComputeRegionMeanLuma(nullCapture.Rgba, Width, 44, 58, 84, 80);
        Assert.InRange(Math.Abs(nullFront - nullBack), 0.0, 2.0);

        var activeMap = new D3D12SurfaceStyleMap(["endfield", "endfield"], registeredStyles: catalog.Registrations)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Body, D3D12CharacterMaterialRole.Body]
        };
        Assert.NotNull(activeMap.EffectiveStylizedShading(0));
        var activeCapture = session.Capture(fbScene, Width, Height, surfaceStyles: activeMap);
        double activeFront = D3D12GpuHarness.ComputeRegionMeanLinearLuma(activeCapture.Rgba, Width, 44, 16, 84, 38);
        double activeBack = D3D12GpuHarness.ComputeRegionMeanLinearLuma(activeCapture.Rgba, Width, 44, 58, 84, 80);
        Assert.True(activeBack < activeFront * 0.85,
            $"Expected active StylizedShading backface darkening (linear): back={activeBack:F4} vs front={activeFront:F4}.");
        D3D12GpuHarness.AssertPixelsDiffer(nullCapture.Rgba, activeCapture.Rgba, minMeanAbsDiff: 5.0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_A5_06_EndfieldOrdinaryPmxEyeRoleAndZeroRimSuppressDarkeningAndEdge()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ef]);
        var scene = D3D12GpuHarness.CreateSelfShadowScene("eye", diffuse: new Vector4(0.8f, 0.8f, 0.8f, 1f));
        var objId = new Guid("11111111-1111-1111-1111-111111111111");

        byte[] eyePixels = await CaptureAsync(scene, "endfield", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Eye, true)
            ],
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["endfield"] = new StyleMaterialBindingData("endfield", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.0, ["shadowStrength"] = 0.0 })
            });

        var shadowPt = ProjectPoint(scene, new Vector3(-0.9f, 0f, 0f));
        var litPt = ProjectPoint(scene, new Vector3(0.9f, 0f, 0f));
        double shadowLuma = PixelLuma(eyePixels, shadowPt.X, shadowPt.Y);
        double litLuma = PixelLuma(eyePixels, litPt.X, litPt.Y);
        Assert.True(shadowLuma / Math.Max(1.0, litLuma) > 0.85,
            $"Expected Eye + zero shadow/rim to stay uniformly bright: shadow={shadowLuma:F2}, lit={litLuma:F2}.");
    }

    private async Task<byte[]> CaptureAsync(
        OriginalFrameScene scene,
        string styleId,
        D3D12ViewStyleCatalog catalog,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? globals = null)
    {
        var frame = D3D12GpuHarness.CreateOfflineFrame(Width, Height, scene, styleId);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            Width, Height, styleCatalog: catalog, characterMaterials: characterMaterials, styleGlobalParameters: globals);
        using var lease = await renderer.CaptureAsync(frame, Token);
        return lease.Pixels.ToArray();
    }

    private static (int X, int Y) ProjectPoint(OriginalFrameScene scene, Vector3 point)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), scene.Surface.Snapshot.Camera.ViewProjection(Width, Height));
        return ((int)((clip.X / clip.W * 0.5f + 0.5f) * Width), (int)((0.5f - clip.Y / clip.W * 0.5f) * Height));
    }

    private static double PixelLuma(ReadOnlySpan<byte> rgba, int x, int y)
    {
        var (r, g, b, _) = D3D12GpuHarness.SamplePixel(rgba, Width, x, y);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }
}
