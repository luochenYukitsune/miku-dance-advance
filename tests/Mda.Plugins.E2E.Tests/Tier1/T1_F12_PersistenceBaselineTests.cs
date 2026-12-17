// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

public sealed class T1_F12_PersistenceBaselineTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void T1_F12_01_PmaSaveLeavesRequiredExtensionsEmptyAndStoresOptionalExtensionsAndResources()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            cancellationToken: Token);

        using var customExt = JsonDocument.Parse("{\"schema\":2,\"intensity\":0.75,\"tags\":[\"cel\",\"rim\"]}");
        byte[] customResource = [10, 20, 30, 40, 50];

        string pmaPath = scope.FilePath("out/project.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                OptionalExtensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["plugin.sample.lookdev"] = customExt.RootElement.Clone()
                },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
                {
                    ["render-resources/plugin.sample.lookdev/lut.bin"] = customResource
                }
            },
            Token);

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
        Assert.Contains("plugin.sample.lookdev", SyntheticAssetBuilders.GetOptionalExtensionKeys(pmaPath));
        JsonElement? savedExt = SyntheticAssetBuilders.TryGetOptionalExtension(pmaPath, "plugin.sample.lookdev");
        Assert.NotNull(savedExt);
        Assert.True(JsonElement.DeepEquals(customExt.RootElement, savedExt.Value));
        Assert.Equal(customResource, SyntheticAssetBuilders.ReadPackagedBlob(pmaPath, "render-resources/plugin.sample.lookdev/lut.bin"));
    }

    [Fact]
    public void T1_F12_02_UnknownOptionalExtensionsAndAdditionalResourcesRoundTripLosslesslyWithoutPlugin()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            cancellationToken: Token);

        using var extA = JsonDocument.Parse("{\"plugin\":\"uninstalled.fx\",\"order\":1,\"params\":{\"strength\":0.42}}");
        using var extB = JsonDocument.Parse("{\"sky\":\"uninstalled.sky\",\"enabled\":true}");
        byte[] blobBytes = [1, 3, 5, 7, 11, 13];

        string originalPma = scope.FilePath("out/original.pma");
        PmaProjectStore.Save(
            originalPma,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-1"),
                OptionalExtensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["plugin.uninstalled.fx"] = extA.RootElement.Clone(),
                    ["plugin.uninstalled.sky"] = extB.RootElement.Clone()
                },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
                {
                    ["render-resources/plugin.uninstalled.sky/env.bin"] = blobBytes
                }
            },
            Token);

        // Reopen with zero plugins installed, make an unrelated neutral scene edit, and save to a new .pma.
        string resavedPma = scope.FilePath("out/resaved.pma");
        using (var loaded = PmaProjectStore.Load(
            originalPma,
            scope.Subdir("load-1"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token))
        {
            var actor = loaded.Session.Objects[0];
            loaded.Session.Edit(edit => edit.Composition.SetObjectMetadata(actor.Id, "renamed-without-plugin", actor.Role), Token);
            PmaProjectStore.Save(
                resavedPma,
                loaded.Session,
                new PmaSaveOptions { CacheDirectory = scope.Subdir("save-2") },
                Token);
        }

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(resavedPma));
        using var reopened = PmaProjectStore.Load(
            resavedPma,
            scope.Subdir("load-2"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);

        Assert.Equal("renamed-without-plugin", reopened.Session.Objects[0].Name);
        Assert.True(JsonElement.DeepEquals(extA.RootElement, reopened.OptionalExtensions["plugin.uninstalled.fx"]));
        Assert.True(JsonElement.DeepEquals(extB.RootElement, reopened.OptionalExtensions["plugin.uninstalled.sky"]));
        Assert.Equal(blobBytes, reopened.ReadResource("render-resources/plugin.uninstalled.sky/env.bin"));
    }

    [Fact]
    public void T1_F12_03_PmaRejectsNonEmptyRequiredExtensionsBeforeHostModelLoader()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            cancellationToken: Token);

        string pmaPath = scope.FilePath("out/invalid-required.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions { CacheDirectory = scope.Subdir("save-cache") },
            Token);

        using (var zip = ZipFile.Open(pmaPath, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonNode manifest;
            using (var reader = new StreamReader(entry.Open()))
                manifest = JsonNode.Parse(reader.ReadToEnd())!;
            manifest["requiredExtensions"] = new JsonArray("plugin.forbidden.required");
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write(manifest.ToJsonString());
        }

        int modelLoaderCalls = 0;
        Assert.ThrowsAny<Exception>(() => PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            (path, token) =>
            {
                modelLoaderCalls++;
                return SyntheticAssetBuilders.LoadModelAsset(path, token);
            },
            new NoPhysicsProvider(),
            cancellationToken: Token));

        Assert.Equal(0, modelLoaderCalls);
    }

    [Fact]
    public void T1_F12_04_PmaAdditionalResourcesDeduplicateIdenticalBlobsAndReturnDetachedBytes()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("scene"),
            out _,
            out _,
            cancellationToken: Token);

        byte[] sharedPayload = [13, 27, 91, 4, 42, 99];
        string pmaPath = scope.FilePath("out/dedup.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
                {
                    ["render-resources/plugin.a/copy1.bin"] = sharedPayload,
                    ["render-resources/plugin.a/copy2.bin"] = sharedPayload
                }
            },
            Token);

        var packaged = SyntheticAssetBuilders.GetPackagedFiles(pmaPath)
            .Where(static f => f.Path.StartsWith("render-resources/plugin.a/", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, packaged.Length);
        Assert.Equal(packaged[0].Sha256, packaged[1].Sha256);

        using var zip = ZipFile.OpenRead(pmaPath);
        Assert.Single(zip.Entries, e => e.FullName == "blobs/" + packaged[0].Sha256);

        using var loaded = PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);

        byte[] copy1 = loaded.ReadResource("render-resources/plugin.a/copy1.bin");
        copy1[0] ^= 0xFF;
        Assert.Equal(sharedPayload, loaded.ReadResource("render-resources/plugin.a/copy1.bin"));
        Assert.Equal(sharedPayload, loaded.ReadResource("render-resources/plugin.a/copy2.bin"));
    }
}
