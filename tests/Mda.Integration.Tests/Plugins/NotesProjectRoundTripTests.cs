// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mda.App;
using Mda.ViewOutput.D3D9.Compatibility;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class NotesProjectRoundTripTests : IDisposable
{
    private const string Id = "sample.notes";
    private const string Key = "plugin.sample.notes.memo";
    private const string Resource = "render-resources/plugins/sample.notes/data/note.bin";
    private static readonly byte[] Expected = [0, 255, 0, 128, 42];
    private readonly string root = Directory.CreateTempSubdirectory("notes-host-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(".pma")]
    [InlineData(".pmc")]
    public async Task NotesSurviveRemovalEditAndReinstallation(string extension)
    {
        await AssertReleasedAsync(await WriteAsync(root, extension, Token));
        await EditWithoutPluginAsync(root, extension, Token);
        await AssertReleasedAsync(await ReadAsync(root, extension, Token));
    }

    // Seed a native package without importing effects or starting a renderer.
    private static string CreateProject(string root, string extension, CancellationToken token)
    {
        string model = Path.Combine(root, "actor.pmx");
        var template = EditorClassicToonPackageTests.Model();
        var authored = template.Materials.Single(m => m.ToonMode == PmxToonMode.Separate && m.ToonTextureIndex == 0);
        var actor = PmxModelCloner.CloneWith(template, faces: [new(0, 1, 2)], materials: [authored]);
        File.WriteAllBytes(Path.Combine(root, actor.Textures.Single()), EditorClassicToonPackageTests.Bitmap());
        File.WriteAllBytes(model, PmxWriter.ToBytes(actor));
        var composition = new SceneCompositionEditor();
        var asset = EditorProjectWorkspace.LoadModelAsset(model, token);
        var item = composition.Add("actor", model, ModelRole.Character, asset.Source);
        var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = actor.Name });
        using var scene = new SceneProjectSession(composition, new(),
            [new(item.Id, actor, motion.Motion, PhysicsEnabled: false, Asset: motion)],
            EditorProjectWorkspace.CreatePhysicsProvider(), new ProjectSettings { Width = 1280 }, cancellationToken: token);
        string path = Path.Combine(root, "empty" + extension);
        if (extension == ".pma") PmaProjectStore.Save(path, scene, cancellationToken: token);
        else D3D9ClassicProjectStore.Save(path, scene, cancellationToken: token);
        return path;
    }

    internal static async Task<WeakReference> WriteAsync(string root, string extension, CancellationToken token)
    {
        using var workspace = Workspace(root, extension);
        workspace.Open(CreateProject(root, extension, token), token);
        Assert.False(workspace.IsDirty);
        Install(root);
        await using var service = Host(root, workspace);
        var context = await EnableAsync(service, token);
        Assert.Equal("saved", (await service.RunCommandAsync(Id, "save", token)).Message);
        Assert.True(workspace.IsDirty);
        await AssertWorkspaceAsync(workspace, token);
        string file = Path.Combine(root, "written" + extension);
        workspace.Save(file, token);
        AssertPackage(file, extension);
        await DisableAsync(service, token);
        return context;
    }

    internal static async Task EditWithoutPluginAsync(string root, string extension, CancellationToken token)
    {
        Directory.Move(PluginPath(root), Path.Combine(root, "removed"));
        using var workspace = Workspace(root, extension);
        await using var service = Host(root, workspace);
        await service.InitializeAsync(token);
        Assert.DoesNotContain(service.Manager.Plugins, p => p.Id == Id);
        Assert.Empty(service.Commands);
        string original = Path.Combine(root, "written" + extension);
        byte[] before = File.ReadAllBytes(original);
        workspace.Open(original, token);
        Assert.Equal(1280, workspace.Session!.Settings.Width);
        await AssertWorkspaceAsync(workspace, token);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Width = 1600 });
        string copy = Path.Combine(root, "edited" + extension);
        workspace.Save(copy, token);
        Assert.Equal(before, File.ReadAllBytes(original));
        AssertPackage(copy, extension);
    }

    internal static async Task<WeakReference> ReadAsync(string root, string extension, CancellationToken token)
    {
        string file = Path.Combine(root, "edited" + extension);
        byte[] before = File.ReadAllBytes(file);
        using var workspace = Workspace(root, extension);
        workspace.Open(file, token);
        Assert.Equal(1600, workspace.Session!.Settings.Width);
        Install(root);
        await using var service = Host(root, workspace);
        var context = await EnableAsync(service, token);
        var read = await service.RunCommandAsync(Id, "read", token);
        using var payload = JsonDocument.Parse(read.Message);
        AssertMemo(payload.RootElement.GetProperty("memo"));
        Assert.Equal(Expected, payload.RootElement.GetProperty("resource").GetBytesFromBase64());
        Assert.False(workspace.IsDirty);
        await AssertWorkspaceAsync(workspace, token);
        await DisableAsync(service, token);
        Assert.Equal(before, File.ReadAllBytes(file));
        return context;
    }

    [Theory]
    [InlineData(".pma")]
    [InlineData(".pmc")]
    public async Task ChangedNotesCannotReuseApprovalOrWriteProject(string extension)
    {
        using var workspace = Workspace(root, extension);
        string file = CreateProject(root, extension, Token);
        byte[] original = File.ReadAllBytes(file);
        workspace.Open(file, Token);
        Install(root);

        // Closing the service keeps the grant. Disabling the plugin would revoke it.
        WeakReference firstContext, restoredContext;
        await using (var first = Host(root, workspace))
            firstContext = await EnableAsync(first, Token);
        await AssertReleasedAsync(firstContext);

        string grants = Path.Combine(root, "grants.json");
        byte[] approved = File.ReadAllBytes(grants);
        await using (var same = Host(root, workspace))
        {
            await same.InitializeAsync(Token);
            Assert.Equal(PluginState.Active, Notes(same).State);
            restoredContext = ObserveContext(same);
        }
        await AssertReleasedAsync(restoredContext);

        // Change the bytes at exactly the same location without changing ID, API or version.
        File.AppendAllText(Path.Combine(PluginPath(root), "mda-plugin.json"), " ");
        await using var changed = Host(root, workspace);
        await changed.InitializeAsync(Token);
        await AssertDeniedAsync(changed, Token);
        Assert.Equal(approved, File.ReadAllBytes(grants));
        Assert.False(workspace.IsDirty);
        Assert.Null(await workspace.PluginStorageBackend.ReadOptionalExtensionJsonAsync(Key, Token));
        Assert.Null(await workspace.PluginStorageBackend.ReadAdditionalResourceAsync(Resource, Token));
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LegacyOrMissingStorageCannotWrite(int api)
    {
        using var workspace = Workspace(root, ".pma");
        Install(root);
        string path = Path.Combine(PluginPath(root), "mda-plugin.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        manifest["apiVersion"] = api;
        if (api == 3) manifest["capabilities"] = new JsonArray("editor.commands");
        File.WriteAllText(path, manifest.ToJsonString());
        await using var service = Host(root, workspace);
        await service.InitializeAsync(Token);
        var result = await service.EnablePluginAsync(Id, Token);
        Assert.False(result.Succeeded);
        var info = Notes(service);
        if (api < 3)
        {
            Assert.Equal(PluginState.Incompatible, info.State);
            Assert.Contains($"Unsupported plugin apiVersion {api}.", info.Diagnostic);
            Assert.Contains("recompile the plugin for API 3", info.Diagnostic);
        }
        else
        {
            Assert.Equal(PluginState.Failed, info.State);
            Assert.Contains("storage.project", result.Diagnostic);
        }
        Assert.Empty(service.Commands);
        Assert.False(File.Exists(Path.Combine(root, "grants.json")));
        Assert.Null(await workspace.PluginStorageBackend.ReadOptionalExtensionJsonAsync(Key, Token));
        Assert.Null(await workspace.PluginStorageBackend.ReadAdditionalResourceAsync(Resource, Token));
    }

    private static EditorProjectWorkspace Workspace(string root, string extension)
    {
        string cache = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        if (extension == ".pma") return new() { PackageCacheDirectory = cache };
        // Classic persistence only needs file identities. No native renderer is started.
        string Identity(string name)
        {
            string path = Path.Combine(cache, name);
            File.WriteAllBytes(path, [1]);
            return path;
        }
        var runtime = new EditorCompatibilityRuntimeSource(Identity("Mda.D3D9.Compatibility.dll"),
            Identity("d3dx9_43.dll"), Identity("d3dcompiler_43.dll"));
        foreach (string path in new[] { runtime.NativeLibraryPath, runtime.D3dxLibraryPath, runtime.CompilerLibraryPath })
            File.Delete(path);
        return new(new EditorClassicRenderEngine(runtime, cache)) { PackageCacheDirectory = cache };
    }

    private static string PluginPath(string root) => Path.Combine(root, "packages", Id);

    private static void Install(string root)
    {
        string path = Directory.CreateDirectory(PluginPath(root)).FullName;
        foreach (string file in new[] { "Sample.Notes.dll", "mda-plugin.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "NotesSample", file), Path.Combine(path, file));
    }

    private static EditorPluginService Host(string root, EditorProjectWorkspace workspace)
    {
        var service = EditorPluginService.CreateForDataDirectory(root, new Version(0, 2, 0), "zh-CN");
        workspace.AttachPluginService(service);
        return service;
    }

    private static PluginInfo Notes(EditorPluginService service)
    {
        // The default host also discovers bundled styles. Incompatible manifests have synthetic IDs.
        var item = Assert.Single(service.Manager.Plugins,
            plugin => Path.GetDirectoryName(plugin.Directory) == service.InstallationDirectory);
        Assert.Equal(Path.Combine(service.InstallationDirectory, Id), item.Directory);
        return item;
    }

    private static async Task AssertDeniedAsync(EditorPluginService service, CancellationToken token)
    {
        var selected = Notes(service);
        Assert.Equal(PluginState.Disabled, selected.State);
        Assert.Equal(Id, selected.Id);
        Assert.NotNull(service.Manager.DefaultWorker);
        Assert.False(service.Manager.RunsInWorker(selected));
        Assert.Contains(PluginCapabilities.StorageProject, selected.Capabilities!);
        var direct = await service.EnablePluginAsync(Id, token);
        Assert.False(direct.Succeeded);
        Assert.Contains(Id, direct.Diagnostic);
        Assert.Empty(service.Commands);
        var declined = await ConfirmAsync(service, selected, agree: false, token);
        Assert.False(declined.Succeeded);
        Assert.Equal(PluginState.Disabled, Notes(service).State);
        Assert.Empty(service.Commands);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunCommandAsync(Id, "save", token));
    }

    private static async Task<PluginOperationResult> ConfirmAsync(
        EditorPluginService service, PluginInfo selected, bool agree, CancellationToken token)
    {
        int prompts = 0;
        var result = await service.EnableFromWindowAsync(selected, shown =>
        {
            Assert.Equal(Id, shown.Id);
            Assert.Equal(selected.Package!.Digest, shown.Package!.Digest);
            prompts++;
            return Task.FromResult(agree);
        }, token);
        Assert.Equal(1, prompts);
        return result;
    }

    private static async Task<WeakReference> EnableAsync(EditorPluginService service, CancellationToken token)
    {
        await service.InitializeAsync(token);
        await AssertDeniedAsync(service, token);
        var result = await ConfirmAsync(service, Notes(service), agree: true, token);
        Assert.True(result.Succeeded, result.Diagnostic);
        Assert.Equal(PluginState.Active, Notes(service).State);
        return ObserveContext(service);
    }

    private static WeakReference ObserveContext(EditorPluginService service)
    {
        var command = Assert.Single(service.Commands, c => c.PluginId == Id && c.RegistrationId == "save");
        var assembly = command.Value.GetType().Assembly;
        Assert.Equal("Sample.Notes", assembly.GetName().Name);
        var context = AssemblyLoadContext.GetLoadContext(assembly)!;
        Assert.True(context.IsCollectible);
        Assert.Equal(["Yukiori.Plugins.Contracts"], assembly.GetReferencedAssemblies()
            .Where(a => a.Name!.StartsWith("Yukiori.", StringComparison.Ordinal)).Select(a => a.Name));
        return new WeakReference(context, trackResurrection: true);
    }

    private static async Task AssertReleasedAsync(WeakReference context)
    {
        // Leave the host's completion stack before checking the same GC budget as the SDK sample.
        await Task.Yield();
        for (int i = 0; i < 12 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive, "Notes load context is still alive after shutdown.");
    }

    private static async Task DisableAsync(EditorPluginService service, CancellationToken token)
    {
        var unload = service.GetPluginUnloadToken(Id);
        Assert.False(unload.IsCancellationRequested);
        var result = await service.DisablePluginAsync(Id, token);
        Assert.True(result.Succeeded, result.Diagnostic);
        Assert.True(unload.IsCancellationRequested);
        Assert.Equal(PluginState.Disabled, Notes(service).State);
        Assert.Empty(service.Commands);
    }

    private static async Task AssertWorkspaceAsync(EditorProjectWorkspace workspace, CancellationToken token)
    {
        using var memo = JsonDocument.Parse((await workspace.PluginStorageBackend.ReadOptionalExtensionJsonAsync(Key, token))!);
        AssertMemo(memo.RootElement);
        Assert.Equal(Expected, await workspace.PluginStorageBackend.ReadAdditionalResourceAsync(Resource, token));
    }

    private static void AssertPackage(string file, string extension)
    {
        using var zip = ZipFile.OpenRead(file);
        using var manifest = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
        var data = manifest.RootElement;
        Assert.Equal(extension == ".pma" ? PmaProjectStore.Format : PmcProjectStore.Format, data.GetProperty("format").GetString());
        Assert.Equal(extension == ".pma" ? PmaProjectStore.Version : PmcProjectStore.Version, data.GetProperty("version").GetInt32());
        Assert.Empty(data.GetProperty("requiredExtensions").EnumerateArray());
        AssertMemo(data.GetProperty("optionalExtensions").GetProperty(Key));
        var resource = Assert.Single(data.GetProperty("files").EnumerateArray(), f => f.GetProperty("path").GetString() == Resource);
        using var stream = zip.GetEntry("blobs/" + resource.GetProperty("sha256").GetString())!.Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        Assert.Equal(Expected, bytes.ToArray());
    }

    private static void AssertMemo(JsonElement memo) =>
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>("""{"version":7,"text":"雪❄"}"""), memo));

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // Windows may still map a collectible plugin until finalization.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Directory.Delete(root, recursive: true);
        }
    }
}
