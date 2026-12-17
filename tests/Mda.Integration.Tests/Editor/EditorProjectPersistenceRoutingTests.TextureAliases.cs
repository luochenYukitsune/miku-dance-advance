// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text.Json;
using Mda.App;
using Yukiori.Formats;
using Yukiori.Plugins;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    [Theory]
    [InlineData(false, false, "img/COLORA~1.BMP", false, true)]
    [InlineData(false, true, "img/COLORA~1.BMP", false, true)]
    [InlineData(true, false, "img/COLORA~1.BMP", false, true)]
    [InlineData(true, true, "img/COLORA~1.BMP", false, true)]
    [InlineData(false, false, "img/COLORA~1.BMP", true, true)]
    [InlineData(true, true, "img/COLORA~1.BMP", true, true)]
    [InlineData(false, true, "LONGTE~1/C.bmp", false, true)]
    [InlineData(true, false, "LONGTE~1/C.bmp", true, true)]
    [InlineData(false, false, "LONGTE~1/COLORA~1.BMP", true, true)]
    [InlineData(true, false, "LongTextures/COLORA~1.BMP", false, true)]
    [InlineData(false, false, "../LONGMO~1/img/C.bmp", false, true)]
    [InlineData(true, false, "../LONGMO~1/img/C.bmp", true, true)]
    [InlineData(false, true, "img/GONE~1.BMP", false, true)]
    [InlineData(true, false, "img/COLORA+1.BMP", false, false)]
    [InlineData(true, true, "img/a~1/../C.bmp", false, false)]
    [InlineData(false, false, "img/ColorAtlas.bmp", false, false)]
    public async Task UpgradeChecksOriginalFileIdentity(
        bool classic, bool pmd, string reference, bool current, bool shortName)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string models = "LongModels/";
        const string active = models + "model.pmx";
        string folder = reference.Contains("img/", StringComparison.Ordinal) ? "img" : "LongTextures";
        string name = reference.EndsWith("/C.bmp", StringComparison.Ordinal) ? "C.bmp" : "ColorAtlas.bmp";
        string canonical = folder + "/" + name;
        string texture = models + canonical;
        string original = models + (pmd ? "base.pmd" : "base.pmx");
        byte[] pixels = EditorMaterialReloadTests.Bmp24(1, 2, 41);
        byte[] backup = pmd ? CanonicalPmd(reference) : PmxWriter.ToBytes(
            EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 2, reference));
        byte[] model = PmxWriter.ToBytes(
            EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1, canonical));
        var sidecars = new Dictionary<string, byte[]> { [original] = backup, [texture] = pixels };
        string source = Legacy(files, classic, version: current ? 10 : 9, backend: 1, layout: new(models, sidecars, new()),
            editedModels: new Dictionary<string, byte[]> { [active] = model, [models + "second.pmx"] = model });
        EditModelVersion(source, row =>
        {
            if ((string)row["editedModelPath"]! == active) row["originalModelPath"] = original;
        }, count: 2);
        byte[] before = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        var first = workspace.Session!.Objects.Single(actor => Path.GetFileName(actor.SourcePath) == "model.pmx");
        string directory = Path.GetDirectoryName(first.SourcePath)!;
        string file = Path.Combine(directory, canonical);
        string authored = Path.Combine(directory, reference);
        // Only probe these controlled fixture paths. Volumes without short names must still save.
        bool readable = File.Exists(Path.GetFullPath(authored));
        if (readable) Assert.Equal(pixels, File.ReadAllBytes(Path.GetFullPath(authored)));
        bool unstable = readable && shortName;
        void CheckOriginal(string root)
        {
            var asset = EditorProjectWorkspace.LoadModelAsset(Path.Combine(root, original), Token);
            if (readable) Assert.Equal((byte)41, EditorMaterialReloadTests.DiffuseRed(asset.Source, 0));
            else Assert.Equal(-1, asset.Source.Surface.Snapshot.Materials[0].DiffuseTexture);
        }
        CheckOriginal(Path.GetDirectoryName(directory)!);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Height = 791 });
        string? project = workspace.ProjectPath;
        if (unstable)
        {
            void Reject(string target, byte[]? prior, byte red, int actors = 2)
            {
                var error = Assert.ThrowsAny<IOException>(() => workspace.Save(target, Token));
                Assert.Contains(original, error.Message);
                Assert.Contains(reference, error.Message);
                Assert.Contains(canonical, error.Message);
                Assert.Contains("relative", error.Message);
                string summary = EditorShellViewModel.DescribeActivityFailure(error, previewFailure: false);
                Assert.Contains(original, summary);
                Assert.Contains(reference, summary);
                Assert.Contains(canonical, summary);
                if (prior is null) Assert.False(File.Exists(target));
                else Assert.Equal(prior, File.ReadAllBytes(target));
                Assert.Equal(before, File.ReadAllBytes(source));
                Assert.Equal(project, workspace.ProjectPath);
                Assert.Equal(!current, workspace.NeedsUpgradeCopy);
                Assert.True(workspace.IsDirty);
                Assert.Equal(791, workspace.Session!.Settings.Height);
                Assert.Equal(actors, workspace.Session.Objects.Count);
                Assert.All(workspace.Session.Objects, actor =>
                    Assert.Equal(red, EditorMaterialReloadTests.DiffuseRed(actor.Source, 0)));
            }
            Reject(copy, null, 41);
            File.WriteAllBytes(file, EditorMaterialReloadTests.Bmp24(1, 2, 177));
            Assert.Equal(2, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
            Reject(copy, null, 177);
            if (current) Reject(source, before, 177);
            File.WriteAllBytes(file, pixels);
            Assert.Equal(2, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
            Reject(copy, null, 41);
            // Removing an actor cannot release a model still used by an independent extension.
            using var storage = new ScopedPluginProjectStorage(workspace.PluginStorageBackend, "example.neutral");
            await storage.WriteExtensionJsonAsync("note", JsonSerializer.Serialize(new { path = original }), false, Token);
            workspace.RemoveModel(first.Id);
            Reject(copy, null, 41, actors: 1);
            await storage.WriteExtensionJsonAsync("note", "{}", false, Token);
        }
        for (int pass = 0; pass < 2; pass++)
        {
            workspace.Save(copy, Token);
            workspace.New();
            workspace.Open(copy, Token);
            Assert.Equal(791, workspace.Session!.Settings.Height);
            Assert.Equal(unstable ? 1 : 2, workspace.Session.Objects.Count);
            Assert.All(workspace.Session.Objects, actor =>
                Assert.Equal((byte)41, EditorMaterialReloadTests.DiffuseRed(actor.Source, 0)));
            Assert.Equal(before, File.ReadAllBytes(source));
            if (unstable) CheckPackageFiles(copy, new(), original, texture);
            else
            {
                if (!readable) sidecars.Remove(texture);
                CheckPackageFiles(copy, sidecars, readable ? [] : [texture]);
                using var zip = ZipFile.OpenRead(copy);
                var manifest = ReadPackageManifest(zip);
                var row = manifest["models"]!.AsArray().Single(item => (string)item!["originalModelPath"]! == original)!;
                string root = workspace.Session.Objects.Single(actor => actor.Id == first.Id).SourcePath;
                foreach (string part in ((string)row["editedModelPath"]!).Split('/'))
                    root = Path.GetDirectoryName(root)!;
                CheckOriginal(root);
            }
        }
    }
}
