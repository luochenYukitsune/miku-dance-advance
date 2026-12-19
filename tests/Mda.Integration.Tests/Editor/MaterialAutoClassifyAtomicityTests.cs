// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class MaterialAutoClassifyAtomicityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mda-mat-atomicity-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public MaterialAutoClassifyAtomicityTests() => Directory.CreateDirectory(_directory);

    public static IEnumerable<object[]> SpecialUnicodeModelNames()
    {
        yield return ["surrogate-boundary-128", new string('A', 127) + "\U0001F338_tail"];
        yield return ["cjk-ext-b-surrogate-boundary", new string('雪', 127) + "\U00020BB7尾"];
        yield return ["interior-control-chars", "Model\tLine1\nLine2\u0007Name"];
        yield return ["control-chars-only", "\u0001\u0002\u001F\u007F"];
        yield return ["combining-cluster-boundary", new string('a', 127) + "e\u0301\u0308_tail"];
        yield return ["zalgo-single-cluster-over-128", "a" + new string('\u0301', 160)];
        yield return ["fullwidth-over-128", new string('Ｆ', 135)];
        yield return ["turkish-i-surrogate-boundary", "İı" + new string('I', 125) + "\U0001F338_end"];
    }

    [Fact]
    public void Workspace_AndPlugin_SetGuessMaterialRoles_UnpairedSurrogateInModelName_SucceedsAtomically()
    {
        // Construct unpaired surrogates inside the test body so test-runner serialization cannot replace them with U+FFFD.
        string unpairedHigh = "Model" + '\uD83D' + "Broken";
        string unpairedLow = "Model" + '\uDC00' + "Broken";

        using var ws = CreateWorkspace();
        var model1Id = AddCharacter(ws, unpairedHigh);
        var model2Id = AddCharacter(ws, unpairedLow);

        Assert.True(ws.SetGuessMaterialRoles(false));
        Assert.False(ws.GuessMaterialRoles);
        Assert.Equal(2, ws.MaterialBindings.Count);
        Assert.DoesNotContain(ws.MaterialBindings[model1Id].Name, char.IsSurrogate);
        Assert.DoesNotContain(ws.MaterialBindings[model2Id].Name, char.IsSurrogate);
        Assert.True(ws.Undo());
        Assert.True(ws.GuessMaterialRoles);
        Assert.Empty(ws.MaterialBindings);
    }

    [Theory]
    [MemberData(nameof(SpecialUnicodeModelNames))]
    public void Workspace_SetGuessMaterialRoles_SpecialUnicodeLongNames_SucceedsAndUndoesAtomically(string caseId, string specialName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            if (caseId.StartsWith("turkish", StringComparison.Ordinal))
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            using var ws = CreateWorkspace();
            var model1Id = AddCharacter(ws, "Alpha");
            var model2Id = AddCharacter(ws, specialName);
            Assert.True(ws.GuessMaterialRoles);
            Assert.Empty(ws.MaterialBindings);

            Assert.True(ws.SetGuessMaterialRoles(false));
            Assert.False(ws.GuessMaterialRoles);
            Assert.Equal(2, ws.MaterialBindings.Count);
            Assert.False(ws.MaterialBindings[model1Id].GuessMaterialRoles);
            Assert.False(ws.MaterialBindings[model2Id].GuessMaterialRoles);
            Assert.InRange(ws.MaterialBindings[model2Id].Name.Length, 1, 128);
            Assert.True(ws.CanUndo);

            // Single-step atomic Undo restores both profiles and workspace flag.
            Assert.True(ws.Undo());
            Assert.True(ws.GuessMaterialRoles);
            Assert.Empty(ws.MaterialBindings);

            // Single-step atomic Redo restores both profiles and workspace flag.
            Assert.True(ws.Redo());
            Assert.False(ws.GuessMaterialRoles);
            Assert.Equal(2, ws.MaterialBindings.Count);
            Assert.False(ws.MaterialBindings[model1Id].GuessMaterialRoles);
            Assert.False(ws.MaterialBindings[model2Id].GuessMaterialRoles);

            // Re-enabling cleans up default-empty profiles as one undoable step.
            Assert.True(ws.SetGuessMaterialRoles(true));
            Assert.True(ws.GuessMaterialRoles);
            Assert.Empty(ws.MaterialBindings);

            Assert.True(ws.Undo());
            Assert.False(ws.GuessMaterialRoles);
            Assert.Equal(2, ws.MaterialBindings.Count);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Theory]
    [MemberData(nameof(SpecialUnicodeModelNames))]
    public async Task PluginTransaction_SetGuessMaterialRoles_SpecialUnicodeLongNames_SucceedsAndUndoesAtomically(string caseId, string specialName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            if (caseId.StartsWith("turkish", StringComparison.Ordinal))
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            using var ws = CreateWorkspace();
            var model1Id = AddCharacter(ws, "Alpha");
            var model2Id = AddCharacter(ws, specialName);
            var api = ws.CreateScopedWorkspaceService(MakeScope("com.test.mat-atomicity", PluginCapabilities.All));

            var editResult = await api.EditAsync("Disable GuessMaterialRoles", tx =>
            {
                tx.SetGuessMaterialRoles(false);
                Assert.False(tx.Snapshot.Scene.Styles.GuessMaterialRoles);
                return ValueTask.CompletedTask;
            }, Token);

            Assert.True(editResult.Succeeded, editResult.ErrorMessage);
            Assert.False(ws.GuessMaterialRoles);
            Assert.Equal(2, ws.MaterialBindings.Count);
            Assert.False(ws.MaterialBindings[model1Id].GuessMaterialRoles);
            Assert.False(ws.MaterialBindings[model2Id].GuessMaterialRoles);
            Assert.InRange(ws.MaterialBindings[model2Id].Name.Length, 1, 128);

            Assert.True(ws.Undo());
            Assert.True(ws.GuessMaterialRoles);
            Assert.Empty(ws.MaterialBindings);

            Assert.True(ws.Redo());
            Assert.False(ws.GuessMaterialRoles);
            Assert.Equal(2, ws.MaterialBindings.Count);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Theory]
    [MemberData(nameof(SpecialUnicodeModelNames))]
    public async Task PluginTransaction_SetMaterialRole_SpecialUnicodeLongNames_SucceedsAtomically(string caseId, string specialName)
    {
        _ = caseId;
        using var ws = CreateWorkspace();
        var modelId = AddCharacter(ws, specialName);
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.test.mat-role", PluginCapabilities.All));

        var editResult = await api.EditAsync("Set material role", tx =>
        {
            tx.SetMaterialRole(modelId, 0, StyleMaterialRole.Hair);
            return ValueTask.CompletedTask;
        }, Token);

        Assert.True(editResult.Succeeded, editResult.ErrorMessage);
        Assert.True(ws.MaterialBindings.TryGetValue(modelId, out var profile));
        Assert.InRange(profile.Name.Length, 1, 128);
        Assert.Single(profile.Materials);
        Assert.Equal(ViewCharacterMaterialRole.Hair, profile.Materials[0].ViewRole);

        Assert.True(ws.Undo());
        Assert.Empty(ws.MaterialBindings);
    }

    [Theory]
    [MemberData(nameof(SpecialUnicodeModelNames))]
    public void ModelPropertiesViewModel_SpecialUnicodeLongNames_ExportsValidProfile(string caseId, string specialName)
    {
        _ = caseId;
        using var ws = CreateWorkspace();
        var modelId = AddCharacter(ws, specialName);
        var vm = new EditorModelPropertiesViewModel(ws, modelId);

        byte[] encoded = vm.ExportProfile();
        var decoded = D3D12MaterialBindingProfileJson.Decode(encoded);
        Assert.InRange(decoded.Name.Length, 1, 128);
        Assert.DoesNotContain(decoded.Name, char.IsControl);
    }

    [Fact]
    public void StandaloneYukiori_ApplyGuessMaterialRoles_MidLoopFailure_NeverMutatesCallerMappings()
    {
        var validModel = CreateMinimalPmx("ValidFirst");
        var validAsset = EditorProjectWorkspace.CreateModelAsset(validModel, Path.Combine(_directory, "valid.pmx"), Token);
        var model1Id = Guid.NewGuid();
        var model2Id = Guid.NewGuid();
        var existingLayout = D3D12MaterialBindingLayout.Capture(validAsset.Source);
        var existingProfile = new D3D12MaterialBindingProfile(
            "existing-1",
            "ValidFirst",
            existingLayout.Fingerprint,
            [D3D12MaterialBindingProfileRow.Create(0, ViewCharacterMaterialRole.Hair)],
            existingLayout.Version,
            guessMaterialRoles: true);

        var deformedSnapshot = validAsset.Source.Surface.Snapshot.WithDeformedVertices(validAsset.Source.Surface.Snapshot.Vertices.ToArray());
        var deformedSource = new OriginalFrameScene(
            new OriginalStyleScene(deformedSnapshot, validAsset.Source.Surface.Materials, validAsset.Source.Surface.Profile),
            validAsset.Source.Outline,
            validAsset.Source.OutlineOptions,
            validAsset.Source.Options,
            validAsset.Source.Materials,
            validAsset.Source.Lighting,
            validAsset.Source.EditorOverlay);

        var callerMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>
        {
            [model1Id] = existingProfile
        };

        var targets = new[]
        {
            new D3D12MaterialBindingRoleTarget(model1Id, "ValidFirst", IsCharacter: true, validAsset.Source),
            new D3D12MaterialBindingRoleTarget(model2Id, "DeformedSecond", IsCharacter: true, deformedSource)
        };

        Assert.Throws<ArgumentException>(() =>
            D3D12MaterialBindingProfile.ApplyGuessMaterialRoles(targets, callerMappings, enabled: false));

        // Caller's dictionary must remain completely unmodified: Model 1 stays GuessMaterialRoles=true and Model 2 is absent.
        Assert.Single(callerMappings);
        Assert.Same(existingProfile, callerMappings[model1Id]);
        Assert.True(callerMappings[model1Id].GuessMaterialRoles);
        Assert.False(callerMappings.ContainsKey(model2Id));
    }

    [Fact]
    public void StandaloneYukiori_SanitizeName_AndMaterialSemanticRules_HandleSpecialUnicodeWithoutMdaOrUi()
    {
        // Surrogate pair straddling 127..128 is dropped cleanly instead of leaving an unpaired high surrogate.
        string boundaryEmoji = new string('A', 127) + "\U0001F338_tail";
        string sanitizedBoundary = D3D12MaterialBindingProfile.SanitizeName(boundaryEmoji);
        Assert.Equal(new string('A', 127), sanitizedBoundary);

        // Surrogate pair fitting at 126..128 is preserved intact.
        string fittingEmoji = new string('A', 126) + "\U0001F338_tail";
        string sanitizedFitting = D3D12MaterialBindingProfile.SanitizeName(fittingEmoji);
        Assert.Equal(new string('A', 126) + "\U0001F338", sanitizedFitting);
        Assert.Equal(128, sanitizedFitting.Length);

        // Combining cluster straddling 127..128 is not split mid-cluster.
        string combiningBoundary = new string('a', 127) + "e\u0301\u0308_tail";
        Assert.Equal(new string('a', 127), D3D12MaterialBindingProfile.SanitizeName(combiningBoundary));

        // Adversarial single grapheme cluster > 128 chars truncates safely on Rune boundary.
        string zalgo = "a" + new string('\u0301', 160);
        string sanitizedZalgo = D3D12MaterialBindingProfile.SanitizeName(zalgo);
        Assert.Equal(128, sanitizedZalgo.Length);

        // Control chars and unpaired surrogates produce valid UTF-8 profile names or fall back cleanly.
        Assert.Equal("Model Line1 Line2Name", D3D12MaterialBindingProfile.SanitizeName("Model\tLine1\nLine2\u0007Name"));
        Assert.Equal("ModelBroken", D3D12MaterialBindingProfile.SanitizeName("Model" + '\uD83D' + "Broken"));
        Assert.Equal("character", D3D12MaterialBindingProfile.SanitizeName("\u0001\u0002\u001F"));
        Assert.Equal("model", D3D12MaterialBindingProfile.SanitizeName("\u0001\u0002", "\t\n\u0000"));

        // Verify 3F MaterialSemanticClassifier + RenderingStyleDefinitionBase rules remain intact on special Unicode long names.
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            string longFace = new string('x', 200) + "_ＦＡＣＥ_\U0001F338";
            string longEyewear = new string('x', 200) + "_眼鏡_\U00020BB7";
            string longHairAcc = new string('x', 200) + "_hair_metal_" + '\uD83D';
            string longUnknown = new string('z', 250) + "\U0001F338e\u0301";

            Assert.Equal(MaterialSemanticRole.Face, MaterialSemanticClassifier.Guess(longFace));
            Assert.Equal(StyleMaterialRole.Face, RenderingStyleDefinitionBase.GuessMaterialRole(longFace));
            Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Guess(longEyewear));
            Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole(longEyewear));
            Assert.Equal(MaterialSemanticRole.Metal, MaterialSemanticClassifier.Guess(longHairAcc));
            Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole(longHairAcc));
            Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Guess(longUnknown));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task Workspace_AndPlugin_SetGuessMaterialRoles_PreservesExistingExplicitProfileAndRevertsAtomically()
    {
        using var ws = CreateWorkspace();
        var model1Id = AddCharacter(ws, "Alpha");
        var model2Id = AddCharacter(ws, new string('雪', 127) + "\U00020BB7尾");
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.test.mat-preserve", PluginCapabilities.All));

        var roleEdit = await api.EditAsync("Set explicit hair role on Model 1", tx =>
        {
            tx.SetMaterialRole(model1Id, 0, StyleMaterialRole.Hair);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(roleEdit.Succeeded, roleEdit.ErrorMessage);
        Assert.True(ws.MaterialBindings[model1Id].GuessMaterialRoles);
        Assert.Single(ws.MaterialBindings[model1Id].Materials);

        Assert.True(ws.SetGuessMaterialRoles(false));
        Assert.False(ws.GuessMaterialRoles);
        Assert.Equal(2, ws.MaterialBindings.Count);
        Assert.False(ws.MaterialBindings[model1Id].GuessMaterialRoles);
        Assert.Single(ws.MaterialBindings[model1Id].Materials);
        Assert.Equal(ViewCharacterMaterialRole.Hair, ws.MaterialBindings[model1Id].Materials[0].ViewRole);
        Assert.False(ws.MaterialBindings[model2Id].GuessMaterialRoles);
        Assert.Equal(new string('雪', 127), ws.MaterialBindings[model2Id].Name);

        // Re-enabling preserves Model 1's explicit row while removing Model 2's default-empty guess profile.
        Assert.True(ws.SetGuessMaterialRoles(true));
        Assert.True(ws.GuessMaterialRoles);
        Assert.Single(ws.MaterialBindings);
        Assert.True(ws.MaterialBindings[model1Id].GuessMaterialRoles);
        Assert.Single(ws.MaterialBindings[model1Id].Materials);

        Assert.True(ws.Undo());
        Assert.False(ws.GuessMaterialRoles);
        Assert.Equal(2, ws.MaterialBindings.Count);
        Assert.False(ws.MaterialBindings[model1Id].GuessMaterialRoles);
        Assert.False(ws.MaterialBindings[model2Id].GuessMaterialRoles);
    }

    [Fact]
    public void Workspace_SetPostProcessStack_MidListFailure_PreservesExistingStack()
    {
        using var ws = CreateWorkspace();
        var initial = new PostProcessEntryConfig("fx.initial", true);
        ws.SetPostProcessStack([initial], "Set initial stack");
        Assert.Single(ws.PostProcessStack);
        Assert.Equal("fx.initial", ws.PostProcessStack[0].EffectId);

        var replacement = new PostProcessEntryConfig("fx.partial", true);
        Assert.Throws<ArgumentNullException>(() => ws.SetPostProcessStack([replacement, null!], "Should fail atomically"));

        // Existing stack must remain intact (not cleared or partially overwritten with replacement).
        Assert.Single(ws.PostProcessStack);
        Assert.Equal("fx.initial", ws.PostProcessStack[0].EffectId);
    }

    [Fact]
    public async Task PluginTransaction_SetModelPurpose_InvalidEnvironmentIndoor_DoesNotMutateCompositionRole()
    {
        using var ws = CreateWorkspace();
        var envId = AddModel(ws, "StageEnv", ModelRole.Environment);
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.test.purpose-atomic", PluginCapabilities.All));

        var editResult = await api.EditAsync("Rename then catch invalid purpose", tx =>
        {
            // Perform a valid scene edit first so stagedEdit is active in snapshots and commit.
            tx.RenameModel(envId, "StageEnvRenamed");
            Assert.Throws<ArgumentException>(() => tx.SetModelPurpose(envId, WorkspaceModelRole.Character, environmentIndoor: true));
            var modelSnap = Assert.Single(tx.Snapshot.Scene.Models);
            Assert.Equal(WorkspaceModelRole.Environment, modelSnap.Role);
            return ValueTask.CompletedTask;
        }, Token);

        Assert.True(editResult.Succeeded, editResult.ErrorMessage);
        var committed = Assert.Single(ws.Session!.Objects);
        Assert.Equal("StageEnvRenamed", committed.Name);
        Assert.Equal(ModelRole.Environment, committed.Role);
    }

    [Fact]
    public async Task PluginTransaction_AddModelAsync_InvalidTransform_DoesNotLeaveOrphanObjectInStagedComposition()
    {
        using var ws = CreateWorkspace();
        var existingId = AddCharacter(ws, "ExistingActor");
        string pmxPath = WriteTestPmx("extra.pmx", "ExtraActor");
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.test.add-atomic", PluginCapabilities.All));

        var editResult = await api.EditAsync("Rename then catch invalid AddModelAsync transform", async tx =>
        {
            tx.RenameModel(existingId, "ExistingActorRenamed");
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Scale: float.NaN), Token));
            var models = tx.Snapshot.Scene.Models;
            Assert.Single(models);
            Assert.Equal(existingId, models[0].ObjectId);
        }, Token);

        Assert.True(editResult.Succeeded, editResult.ErrorMessage);
        Assert.Single(ws.Session!.Objects);
        Assert.Equal(existingId, ws.Session!.Objects[0].Id);
        Assert.Equal("ExistingActorRenamed", ws.Session!.Objects[0].Name);
    }

    private EditorProjectWorkspace CreateWorkspace() => new(EditorModernRenderEngine.Instance)
    {
        PackageCacheDirectory = Path.Combine(_directory, "cache-" + Guid.NewGuid().ToString("N")),
        PhysicsProviderFactory = () => new NoPhysicsProvider()
    };

    private static PluginServiceScope MakeScope(string pluginId, IEnumerable<string> capabilities) => new(
        pluginId,
        new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
        new HashSet<string>(capabilities, StringComparer.Ordinal));

    private Guid AddCharacter(EditorProjectWorkspace ws, string modelName) => AddModel(ws, modelName, ModelRole.Character);

    private Guid AddModel(EditorProjectWorkspace ws, string modelName, ModelRole role)
    {
        var model = CreateMinimalPmx(modelName);
        string path = Path.Combine(_directory, $"model-{Guid.NewGuid():N}.pmx");
        var asset = EditorProjectWorkspace.CreateModelAsset(model, path, Token);
        return ws.AddModel(path, asset, role);
    }

    private string WriteTestPmx(string fileName, string modelName)
    {
        var model = CreateMinimalPmx(modelName);
        string path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private static PmxModel CreateMinimalPmx(string modelName) => new()
    {
        Header = new()
        {
            Version = 2,
            HeaderDataSize = 8,
            TextEncoding = PmxTextEncoding.Utf8,
            AdditionalUvCount = 0,
            VertexIndexSize = 1,
            TextureIndexSize = 1,
            MaterialIndexSize = 1,
            BoneIndexSize = 1,
            MorphIndexSize = 1,
            RigidBodyIndexSize = 1
        },
        Name = modelName,
        EnglishName = "",
        Comment = "",
        EnglishComment = "",
        Textures = [],
        Faces = [new(0, 1, 2)],
        Materials =
        [
            new()
            {
                Name = "顔",
                EnglishName = "Face",
                Diffuse = Vector4.One,
                Specular = Vector3.Zero,
                SpecularPower = 1,
                Ambient = Vector3.Zero,
                DrawMode = PmxDrawModeFlags.None,
                EdgeColor = Vector4.Zero,
                EdgeSize = 1,
                TextureIndex = -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1,
                Memo = "",
                FaceVertexCount = 3
            }
        ],
        Bones =
        [
            new()
            {
                Name = "root",
                EnglishName = "",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }
        ],
        Morphs = [],
        DisplayFrames = [],
        RigidBodies = [],
        Joints = [],
        SoftBodies = [],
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
        }).ToArray()
    };

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }
}
