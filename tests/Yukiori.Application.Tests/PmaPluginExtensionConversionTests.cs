// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class PmaPluginExtensionConversionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pma-plugin-conv-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PmaPluginExtensionConversionTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void Modern_plugin_extensions_and_resources_archive_in_pmc_and_round_trip_without_RequiredExtensions()
    {
        using var project = Fixture();
        var styleGlobals = JsonSerializer.SerializeToElement(new { cel = new { rim = 0.75 } });
        var postProcess = JsonSerializer.SerializeToElement(new { version = 1, entries = new[] { new { id = "crt", enabled = true } } });
        var skyEnv = JsonSerializer.SerializeToElement(new { enabled = true, environmentId = "studio-sky" });
        var modernPluginData = JsonSerializer.SerializeToElement(new { shaderGain = 1.5 });
        var neutralPluginData = JsonSerializer.SerializeToElement(new { notes = "neutral-shared-note" });
        var trackingManifest = JsonSerializer.SerializeToElement(new
        {
            version = 1,
            extensionKeys = new[] { "plugin.my.shader.params" },
            resourcePrefixes = new[] { "render-resources/plugins/my.shader/" }
        });

        byte[] modernPluginBytes = [10, 20, 30, 40];
        byte[] markedPluginBytes = [50, 60, 70];
        byte[] neutralPluginBytes = [80, 90, 100];

        var pmaPath = Path.Combine(_directory, "source.pma");
        var pmcPath = Path.Combine(_directory, "converted.pmc");
        var resavedPmcPath = Path.Combine(_directory, "resaved.pmc");
        var restoredPmaPath = Path.Combine(_directory, "restored.pma");
        var secondPmcPath = Path.Combine(_directory, "second.pmc");

        PmaProjectStore.Save(pmaPath, project, Options() with
        {
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [PmaProjectStore.StyleGlobalParametersExtensionName] = styleGlobals,
                [PmaProjectStore.PostProcessStackExtensionName] = postProcess,
                [PmaProjectStore.SkyEnvironmentExtensionName] = skyEnv,
                [PmaProjectStore.ModernPluginExtensionsName] = trackingManifest,
                ["plugin.my.shader.params"] = modernPluginData,
                ["plugin.neutral.tool.memo"] = neutralPluginData
            },
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["render-resources/plugins/_modern/my.plugin/lut.bin"] = modernPluginBytes,
                ["render-resources/plugins/my.shader/ramp.bin"] = markedPluginBytes,
                ["render-resources/plugins/neutral.tool/note.bin"] = neutralPluginBytes
            }
        }, Token);

        // Verify RequiredExtensions is strictly empty in .pma manifest.json.
        AssertEmptyRequiredExtensions(pmaPath);

        // .pma -> .pmc
        var toClassic = PmaProjectStore.ConvertPackage(pmaPath, pmcPath, _directory, Token,
            prepareMissingClassicToons: _ => DefaultToon(project.Objects[0].Id));
        AssertEmptyRequiredExtensions(pmcPath);
        Assert.Contains(PmaProjectStore.StyleGlobalParametersExtensionName, toClassic.OmittedExtensions);
        Assert.Contains(PmaProjectStore.PostProcessStackExtensionName, toClassic.OmittedExtensions);
        Assert.Contains(PmaProjectStore.SkyEnvironmentExtensionName, toClassic.OmittedExtensions);
        Assert.Contains(PmaProjectStore.ModernPluginExtensionsName, toClassic.OmittedExtensions);
        Assert.Contains("plugin.my.shader.params", toClassic.OmittedExtensions);
        Assert.DoesNotContain("plugin.neutral.tool.memo", toClassic.OmittedExtensions);
        Assert.Contains("render-resources/plugins/_modern/my.plugin/lut.bin", toClassic.OmittedResources);
        Assert.Contains("render-resources/plugins/my.shader/ramp.bin", toClassic.OmittedResources);
        Assert.DoesNotContain("render-resources/plugins/neutral.tool/note.bin", toClassic.OmittedResources);

        // Classic .pmc must not carry modern-only extensions/resources at top level, while retaining neutral plugin data.
        using (var loadedClassic = PmcProjectStore.Load(pmcPath, Path.Combine(_directory, "load-pmc"), LoadAsset, new TrackingPhysics(), cancellationToken: Token))
        {
            Assert.DoesNotContain(PmaProjectStore.StyleGlobalParametersExtensionName, loadedClassic.OptionalExtensions.Keys);
            Assert.DoesNotContain(PmaProjectStore.PostProcessStackExtensionName, loadedClassic.OptionalExtensions.Keys);
            Assert.DoesNotContain(PmaProjectStore.SkyEnvironmentExtensionName, loadedClassic.OptionalExtensions.Keys);
            Assert.DoesNotContain(PmaProjectStore.ModernPluginExtensionsName, loadedClassic.OptionalExtensions.Keys);
            Assert.DoesNotContain("plugin.my.shader.params", loadedClassic.OptionalExtensions.Keys);
            Assert.True(JsonElement.DeepEquals(neutralPluginData, loadedClassic.OptionalExtensions["plugin.neutral.tool.memo"]));
            Assert.Equal(neutralPluginBytes, loadedClassic.ReadResource("render-resources/plugins/neutral.tool/note.bin"));
            Assert.DoesNotContain("render-resources/plugins/_modern/my.plugin/lut.bin", loadedClassic.ResourcePaths);
            Assert.DoesNotContain("render-resources/plugins/my.shader/ramp.bin", loadedClassic.ResourcePaths);

            // Edit shared settings in Classic and resave .pmc; archived org.mda.project-conversion must survive.
            loadedClassic.Session.Edit(edit => edit.Settings = edit.Settings with { Width = 1920 }, Token);
            PmcProjectStore.Save(resavedPmcPath, loadedClassic.Session, Options(), Token);
        }

        // .pmc -> .pma
        var backToModern = PmaProjectStore.ConvertPackage(resavedPmcPath, restoredPmaPath, _directory, Token);
        Assert.True(backToModern.RestoredArchive);
        AssertEmptyRequiredExtensions(restoredPmaPath);

        using (var loadedRestored = PmaProjectStore.Load(restoredPmaPath, Path.Combine(_directory, "load-pma"), LoadAsset, new TrackingPhysics(), cancellationToken: Token))
        {
            Assert.Equal(1920, loadedRestored.Session.Settings.Width);
            Assert.True(JsonElement.DeepEquals(styleGlobals, loadedRestored.OptionalExtensions[PmaProjectStore.StyleGlobalParametersExtensionName]));
            Assert.True(JsonElement.DeepEquals(postProcess, loadedRestored.OptionalExtensions[PmaProjectStore.PostProcessStackExtensionName]));
            Assert.True(JsonElement.DeepEquals(skyEnv, loadedRestored.OptionalExtensions[PmaProjectStore.SkyEnvironmentExtensionName]));
            Assert.True(JsonElement.DeepEquals(trackingManifest, loadedRestored.OptionalExtensions[PmaProjectStore.ModernPluginExtensionsName]));
            Assert.True(JsonElement.DeepEquals(modernPluginData, loadedRestored.OptionalExtensions["plugin.my.shader.params"]));
            Assert.True(JsonElement.DeepEquals(neutralPluginData, loadedRestored.OptionalExtensions["plugin.neutral.tool.memo"]));
            Assert.Equal(modernPluginBytes, loadedRestored.ReadResource("render-resources/plugins/_modern/my.plugin/lut.bin"));
            Assert.Equal(markedPluginBytes, loadedRestored.ReadResource("render-resources/plugins/my.shader/ramp.bin"));
            Assert.Equal(neutralPluginBytes, loadedRestored.ReadResource("render-resources/plugins/neutral.tool/note.bin"));
        }

        // Second .pma -> .pmc conversion still tracks and archives the restored dynamic modern plugin keys!
        var secondToClassic = PmaProjectStore.ConvertPackage(restoredPmaPath, secondPmcPath, _directory, Token,
            prepareMissingClassicToons: _ => DefaultToon(project.Objects[0].Id));
        Assert.Contains("plugin.my.shader.params", secondToClassic.OmittedExtensions);
        Assert.Contains("render-resources/plugins/my.shader/ramp.bin", secondToClassic.OmittedResources);
    }

    [Fact]
    public void Plugin_id_modern_with_neutral_resource_survives_pma_to_pmc_conversion_without_collision()
    {
        using var project = Fixture();
        byte[] neutralBytes = [1, 2, 3, 4];
        byte[] modernExclusiveBytes = [5, 6, 7, 8];

        var pmaPath = Path.Combine(_directory, "modern-id-source.pma");
        var pmcPath = Path.Combine(_directory, "modern-id-converted.pmc");
        var restoredPmaPath = Path.Combine(_directory, "modern-id-restored.pma");

        PmaProjectStore.Save(pmaPath, project, Options() with
        {
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                ["plugin.modern.memo"] = JsonSerializer.SerializeToElement(new { note = "neutral" })
            },
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["render-resources/plugins/modern/lut.bin"] = neutralBytes,
                ["render-resources/plugins/_modern/modern/shader.bin"] = modernExclusiveBytes
            }
        }, Token);

        var toClassic = PmaProjectStore.ConvertPackage(pmaPath, pmcPath, _directory, Token,
            prepareMissingClassicToons: _ => DefaultToon(project.Objects[0].Id));
        Assert.DoesNotContain("render-resources/plugins/modern/lut.bin", toClassic.OmittedResources);
        Assert.Contains("render-resources/plugins/_modern/modern/shader.bin", toClassic.OmittedResources);

        using (var loadedClassic = PmcProjectStore.Load(pmcPath, Path.Combine(_directory, "modern-id-load-pmc"), LoadAsset, new TrackingPhysics(), cancellationToken: Token))
        {
            Assert.Equal(neutralBytes, loadedClassic.ReadResource("render-resources/plugins/modern/lut.bin"));
            Assert.DoesNotContain("render-resources/plugins/_modern/modern/shader.bin", loadedClassic.ResourcePaths);
            Assert.True(loadedClassic.OptionalExtensions.ContainsKey("plugin.modern.memo"));
        }

        var backToModern = PmaProjectStore.ConvertPackage(pmcPath, restoredPmaPath, _directory, Token);
        Assert.True(backToModern.RestoredArchive);
        using var loadedRestored = PmaProjectStore.Load(restoredPmaPath, Path.Combine(_directory, "modern-id-load-pma"), LoadAsset, new TrackingPhysics(), cancellationToken: Token);
        Assert.Equal(neutralBytes, loadedRestored.ReadResource("render-resources/plugins/modern/lut.bin"));
        Assert.Equal(modernExclusiveBytes, loadedRestored.ReadResource("render-resources/plugins/_modern/modern/shader.bin"));
    }

    [Theory]
    [InlineData("non-plugin-extension")]
    [InlineData("outside-plugin-resource")]
    [InlineData("bad-version")]
    public void Malformed_modern_plugin_extensions_tracking_manifest_is_rejected(string reason)
    {
        using var project = Fixture();
        JsonElement badManifest = reason switch
        {
            "non-plugin-extension" => JsonSerializer.SerializeToElement(new
            {
                version = 1,
                extensionKeys = new[] { "org.mda.traditional-emm" }
            }),
            "outside-plugin-resource" => JsonSerializer.SerializeToElement(new
            {
                version = 1,
                extensionKeys = Array.Empty<string>(),
                resourcePrefixes = new[] { "render-resources/traditional/emm/" }
            }),
            "bad-version" => JsonSerializer.SerializeToElement(new
            {
                version = 2,
                extensionKeys = Array.Empty<string>()
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

        var pmaPath = Path.Combine(_directory, $"bad-{reason}.pma");
        var pmcPath = Path.Combine(_directory, $"bad-{reason}.pmc");
        PmaProjectStore.Save(pmaPath, project, Options() with
        {
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [PmaProjectStore.ModernPluginExtensionsName] = badManifest
            }
        }, Token);

        Assert.Throws<InvalidDataException>(() => PmaProjectStore.ConvertPackage(pmaPath, pmcPath, _directory, Token));
        Assert.False(File.Exists(pmcPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_plugin_data_survives_edit_and_save_as_with_another_plugin_present(bool classic)
    {
        const string key = "plugin.sample.notes.memo";
        const string resource = "render-resources/plugins/sample.notes/data/note.bin";
        const string neighbor = "plugin.sample.notes.extra.memo";
        const string otherFile = "render-resources/plugins/sample.notes.extra/data/note.bin";
        var memo = JsonSerializer.Deserialize<JsonElement>(
            """{"version":7,"text":"雪❄","future":[null,{},false,9007199254740993,{"case":"A","Case":"B"}]}""");
        byte[] bytes = [0, 255, 0, 128, 42];
        string modern = Path.Combine(_directory, "source.pma");
        string source = classic ? Path.Combine(_directory, "source.pmc") : modern;
        string copy = Path.Combine(_directory, "copy" + Path.GetExtension(source));
        using (var project = Fixture())
        {
            PmaProjectStore.Save(modern, project, Options() with
            {
                OptionalExtensions = new Dictionary<string, JsonElement>
                {
                    [key] = memo, [neighbor] = JsonSerializer.SerializeToElement("before")
                },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
                {
                    [resource] = bytes, [otherFile] = new byte[] { 1 }
                }
            }, Token);
            if (classic)
                PmaProjectStore.ConvertPackage(modern, source, _directory, Token,
                    prepareMissingClassicToons: _ => DefaultToon(project.Objects[0].Id));
        }

        // No plugin assembly is loaded. Supply only the changed neighbor, never replay the missing data.
        using (var opened = Open(source, "edit"))
        {
            opened.Session.Edit(edit => edit.Settings = edit.Settings with { Width = 1920 }, Token);
            var updates = Options() with
            {
                OptionalExtensions = new Dictionary<string, JsonElement> { [neighbor] = JsonSerializer.SerializeToElement("after") },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>> { [otherFile] = new byte[] { 2 } }
            };
            if (classic) PmcProjectStore.Save(copy, opened.Session, updates, Token);
            else PmaProjectStore.Save(copy, opened.Session, updates, Token);
        }

        AssertEmptyRequiredExtensions(copy);
        using var reopened = Open(copy, "reopen");
        Assert.Equal(1920, reopened.Session.Settings.Width);
        Assert.True(JsonElement.DeepEquals(memo, reopened.OptionalExtensions[key]));
        Assert.Equal(bytes, reopened.ReadResource(resource));
        Assert.Equal("after", reopened.OptionalExtensions[neighbor].GetString());
        Assert.Equal(new byte[] { 2 }, reopened.ReadResource(otherFile));

        PmaLoadedProject Open(string path, string cache) => classic
            ? PmcProjectStore.Load(path, Path.Combine(_directory, cache), LoadAsset, new TrackingPhysics(), cancellationToken: Token)
            : PmaProjectStore.Load(path, Path.Combine(_directory, cache), LoadAsset, new TrackingPhysics(), cancellationToken: Token);
    }

    private static void AssertEmptyRequiredExtensions(string packagePath)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        using var stream = zip.GetEntry("manifest.json")!.Open();
        using var doc = JsonDocument.Parse(stream);
        var required = doc.RootElement.GetProperty("requiredExtensions");
        Assert.Equal(JsonValueKind.Array, required.ValueKind);
        Assert.Equal(0, required.GetArrayLength());
    }

    [Fact]
    public void PhysicalStageRoundTripsThroughClassicWithoutActivatingItThere()
    {
        using var project = Fixture();
        var stage = project.Objects[0];
        project.Edit(edit =>
        {
            edit.Composition.SetObjectMetadata(stage.Id, stage.Name, ModelRole.Environment);
            edit.Lighting.SetModelRole(stage.Key, ModelRole.Environment, physicalStage: true);
        }, Token);
        string modern = Path.Combine(_directory, "stage.pma"), classic = Path.Combine(_directory, "stage.pmc");
        string restored = Path.Combine(_directory, "restored-stage.pma");
        PmaProjectStore.Save(modern, project, Options(), Token);
        PmaProjectStore.ConvertPackage(modern, classic, _directory, Token, prepareMissingClassicToons: _ => DefaultToon(stage.Id));
        using (var loaded = PmcProjectStore.Load(classic, Path.Combine(_directory, "load-classic"), LoadAsset, new TrackingPhysics(), cancellationToken: Token))
            Assert.False(loaded.Session.GetModelPurpose(stage.Id).PhysicalStage);
        Assert.True(PmaProjectStore.ConvertPackage(classic, restored, _directory, Token).RestoredArchive);
        using var back = PmaProjectStore.Load(restored, Path.Combine(_directory, "load-modern"), LoadAsset, new TrackingPhysics(), cancellationToken: Token);
        Assert.Equal(new ModelPurpose(ModelRole.Environment, PhysicalStage: true), back.Session.GetModelPurpose(stage.Id));
        Assert.Contains(back.Session.Frame.Materials, material => material.PhysicalStage);
    }

    private PmaSaveOptions Options() => new() { CacheDirectory = Path.Combine(_directory, "save-cache") };

    private static PmaSaveOptions DefaultToon(Guid objectId)
    {
        byte[] image = Convert.FromBase64String("Qk06AAAAAAAAADYAAAAoAAAAAQAAAAEAAAABABgAAAAAAAQAAAATCwAAEwsAAAAAAAAAAAAAf6D/AA==");
        string hash = Convert.ToHexString(SHA256.HashData(image));
        string path = "render-resources/classic-toons/" + hash.ToLowerInvariant() + ".bin";
        var manifest = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 2,
            models = new[] { new { objectId, materials = new[] { new { materialIndex = 0, slot = 0, imageSha256 = hash } } } },
            images = new[] { new { sha256 = hash, authoredToken = "toon0.bmp", resourcePath = path } }
        });
        return new()
        {
            OptionalExtensions = new Dictionary<string, JsonElement> { ["org.mda.classic-toons"] = manifest },
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>> { [path] = image }
        };
    }

    private SceneProjectSession Fixture()
    {
        var template = PmmMotionAdapterTests.Pmx(["root"]);
        var model = new PmxModel
        {
            Header = template.Header,
            Name = "actor",
            EnglishName = "",
            Comment = "plugin conversion test",
            EnglishComment = "",
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position,
                Normal = Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0],
                EdgeScale = 1
            }).ToArray(),
            Faces = [new(0, 1, 2)],
            Textures = [],
            Materials = [new()
            {
                Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, EdgeColor = Vector4.Zero, EdgeSize = 1, DrawMode = PmxDrawModeFlags.None,
                TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
            }],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
        var source = Path.Combine(_directory, "actor.pmx");
        File.WriteAllBytes(source, PmxWriter.ToBytes(model));
        var composition = new SceneCompositionEditor();
        composition.Add("actor", source, ModelRole.Character, Rest(model));
        return new SceneProjectSession(composition, new(), [], new TrackingPhysics(), new() { Width = 1280, Height = 720 }, cancellationToken: Token);
    }

    private static OriginalFrameScene Rest(PmxModel model) => new(
        PmxOriginalStyleAdapter.FromRestPose(model).Scene,
        PmxOriginalOutlineAdapter.FromRestPose(model),
        new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
        materials: PmxOriginalFrameAdapter.FromMaterials(model));

    private static SceneAnimationModelAsset LoadAsset(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        var model = PmxReader.Read(input);
        return new(model, Rest(model));
    }

    private sealed class TrackingPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) =>
            throw new InvalidOperationException("No physics.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) =>
            throw new InvalidOperationException("No physics.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
