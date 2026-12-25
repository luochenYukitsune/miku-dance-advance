// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Mda.App;
using Mda.ViewOutput.D3D9.Compatibility;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorClassicToonPackageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InPlaceCharacterEditKeepsFrozenEffectsAfterPortableReopen(bool positive)
    {
        var root = Directory.CreateTempSubdirectory();
        try { await VerifyEdit(root.FullName, positive); }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyEdit(string root, bool positive)
    {
        string PathIn(string name) => Path.Combine(root, name);
        string source = Directory.CreateDirectory(PathIn("source")).FullName;
        string path = Path.Combine(source, "actor.pmx");
        var material = Material(PmxToonMode.Separate, 0);
        var model = new PmxBoneEditPatch { BoneChanges = [new() { BoneIndex = 0, Visible = true }] }
            .Apply(Model([material, material, material]));
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(source, "authored.bmp"), Bitmap());
        var asset = Load(path, Token);
        var composition = new SceneCompositionEditor();
        var a = composition.Add("first", path, ModelRole.Character, asset.Source).Id;
        var b = composition.Add("second", path, ModelRole.Character, asset.Source).Id;
        var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = model.Name }, "test.vmd");
        SceneActorMotion Actor(Guid id) => new(id, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion);
        string fx = Path.Combine(source, "actor.fx");
        byte[] bytes = "original FX"u8.ToArray();
        File.WriteAllBytes(fx, bytes);
        var emm = EmmReader.Read("[Info]\nVersion=3\n[Object]\nPmd0=actor.pmx\nPmd1=actor.pmx\n[Effect]\nDefault=none\n"u8);
        var plan = EmmImportPlan.Create(emm, Path.Combine(source, "actor.emm"),
            [new(a, true, path, 0), new(b, true, path, 1)], source);
        var effects = D3D9ClassicEffectsPreparation.Capture(plan, r => r.Object.ObjectId == a ? fx : null,
            new ToonFixtureInspector(), cancellationToken: Token).Preparation!;
        string initial = PathIn("initial.pmc");
        var lighting = new SceneLightingEditor();
        foreach (var obj in composition.Objects) lighting.SetModelRole(obj.Key, ModelRole.Character);
        using (var project = new SceneProjectSession(composition, lighting, [Actor(a), Actor(b)], new NoPhysics()))
            D3D9ClassicProjectStore.Save(initial, project, effects.CreateSaveOptions(project,
                new() { CacheDirectory = PathIn("stage") }, Token), Token);
        Directory.Move(source, PathIn("away"));

        string Identity(string name)
        {
            string file = PathIn(name);
            File.WriteAllBytes(file, [1]);
            return file;
        }
        var runtime = new EditorCompatibilityRuntimeSource(Identity("Mda.D3D9.Compatibility.dll"),
            Identity("d3dx9_43.dll"), Identity("d3dcompiler_43.dll"));
        var engine = new EditorClassicRenderEngine(runtime, root, compatFactory: new D3D9ClassicCompatRuntimeFactory());
        // A true replacement needs discovery. Editing the loaded PMX must work without a runtime.
        File.Delete(runtime.NativeLibraryPath);
        using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = PathIn("cache") };
        workspace.Open(initial, Token);
        Guid target = positive ? a : b;
        EditorModelItem Current(Guid id)
        {
            var item = workspace.Session!.Objects.Single(o => o.Id == id);
            return new(id, item.Name, item.SourcePath, item.Role, workspace.Motions.Single(m => m.ObjectId == id).Model);
        }
        var objToEdit = workspace.Session!.Objects.Single(o => o.Id == target);
        Assert.Equal(ModelRole.Unspecified, objToEdit.Role);
        var actorToEdit = workspace.Motions.Single(m => m.ObjectId == target);
        workspace.ApplyModelProperties(new(target, objToEdit.Name, ModelRole.Character,
            objToEdit.Position, objToEdit.Rotation, objToEdit.Scale, actorToEdit.IkEnabled,
            actorToEdit.MorphsEnabled, actorToEdit.PhysicsEnabled, null, null));
        var current = Current(target);
        Assert.Equal(ModelRole.Character, current.Role);
        Assert.NotEqual(path, current.SourcePath);
        var before = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
        void Check(EditorProjectWorkspace ws)
        {
            var state = Assert.IsType<EditorClassicDocumentState>(ws.ProjectMetadata);
            state.ValidateSession(ws.Session!);
            var native = D3D9ClassicCompatRuntimeFactory.UnwrapEffectsPreparation(state.Effects!);
            var choices = native.FrozenEffects.RootSeeds.ToDictionary(s => s.ObjectId);
            Assert.Equal(2, choices.Count);
            Assert.Null(choices[b].OriginAbsoluteFxPath);
            Assert.Equal(fx, choices[a].OriginAbsoluteFxPath);
            var node = Assert.Single(native.Tree!.DependencyGraph!.Nodes);
            Assert.Equal(choices[a].OriginAbsoluteFxPath, node.OriginAbsolutePath);
            Assert.Equal(bytes, native.Tree.CopyFileBytes(node.RelativePath));
            Assert.Equal(path, native.Emm.ImportPlan.LiveObjects.Single(v => v.ObjectId == a).SourcePath);
            Assert.Equal(path, native.Emm.ImportPlan.LiveObjects.Single(v => v.ObjectId == b).SourcePath);
        }
        Check(workspace);
        var other = Current(positive ? b : a);
        Assert.True(workspace.SetBoneVisibility(current, 0, false));
        Assert.False(Current(target).PmxModel.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible));
        Assert.Same(other.PmxModel, Current(other.ObjectId).PmxModel);
        Check(workspace);
        var after = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
        Assert.True(workspace.Undo());
        Assert.Same(before, workspace.ProjectMetadata);
        Assert.Same(current.PmxModel, Current(target).PmxModel);
        Check(workspace);
        Assert.True(workspace.Redo());
        Assert.Same(after, workspace.ProjectMetadata);
        Assert.True(await workspace.SetMaterialAlphaAsync(Current(target), 0, .5f, () => true, Token));
        Check(workspace);
        Assert.True(workspace.Undo());
        Assert.Same(after, workspace.ProjectMetadata);
        Assert.True(workspace.Redo());
        after = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
        Check(workspace);
        var saved = PathIn("edited.pmc");
        workspace.Save(saved, Token);
        using var reopened = new EditorProjectWorkspace(engine) { PackageCacheDirectory = PathIn("second") };
        reopened.Open(saved, Token);
        Check(reopened);
        foreach (var actor in reopened.Motions)
        {
            Assert.Equal(actor.ObjectId != target, actor.Model.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible));
            Assert.Equal(actor.ObjectId == target ? .5f : 1f, actor.Model.Materials[0].Diffuse.W);
        }

        var replacement = Load(current.SourcePath, Token);
        var swap = workspace.Session!.PrepareModelReplacement(target, current.SourcePath,
            engine.PrepareModelAsset(replacement, current.SourcePath, Token), Token);
        Assert.Throws<FileNotFoundException>(() => workspace.ApplyModelReplacement(swap, false, false, Token));
        Assert.Same(after, workspace.ProjectMetadata);
        Check(workspace);
    }
}
