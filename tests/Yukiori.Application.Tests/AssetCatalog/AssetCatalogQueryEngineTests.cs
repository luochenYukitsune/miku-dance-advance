// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.AssetCatalog;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class AssetCatalogQueryEngineTests
{
    // === Group 10: Multi-term search, category/kind, Unicode NFC tags, favorites, deterministic pagination & facets ===

    [Fact]
    public void Group10_MultiTermSearchNfcTagsFavoritesDeterministicPaginationAndFacets()
    {
        DateTimeOffset t0 = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);

        // Deliberately author tags with NFD decomposed Unicode:
        // "e\u0301tude" (NFD) == "\u00e9tude" (NFC)
        // "か\u3099" (NFD) == "が" (NFC)
        string nfdEtude = "e\u0301tude";
        string nfcEtude = "\u00e9tude";
        string nfdGa = "\u304B\u3099";
        string nfcGa = "\u304C";

        AssetRecord MakeAsset(
            string id,
            string rootId,
            string displayName,
            string relPath,
            LocalAssetKind kind,
            AssetCategory cat,
            long byteLen,
            bool fav,
            string[] tags,
            string? comment = null) => new()
        {
            AssetId = id,
            RootId = rootId,
            StorageMode = AssetStorageMode.InPlace,
            RelativePath = relPath,
            FullPath = "/virtual/" + relPath,
            FileName = Path.GetFileName(relPath),
            Extension = Path.GetExtension(relPath),
            Kind = kind,
            Category = cat,
            DisplayName = displayName,
            Digest = AssetContentFingerprint.CreateSha256(byteLen, id.PadRight(64, 'a')[..64]),
            LastWriteTimeUtc = t0,
            Availability = AssetAvailabilityStatus.Available,
            Tags = AssetCatalogQueryEngine.NormalizeTags(tags),
            IsFavorite = fav,
            AddedAtUtc = t0,
            UpdatedAtUtc = t0,
            Metadata = new AssetExtractedMetadata
            {
                Kind = kind,
                Category = cat,
                DisplayName = displayName,
                Comment = comment
            }
        };

        var assets = new[]
        {
            MakeAsset("a001", "r1", "Alpha", "chars/alpha1.pmx", LocalAssetKind.ModelPmx, AssetCategory.Character, 100, true, [nfdEtude, nfdGa, "idol"], "Winter concert"),
            MakeAsset("a002", "r1", "Alpha", "chars/alpha2.pmx", LocalAssetKind.ModelPmx, AssetCategory.Character, 200, false, [nfcEtude, "idol"], "Summer concert"),
            MakeAsset("a003", "r2", "Bravo Dance", "motions/bravo.vmd", LocalAssetKind.MotionVmd, AssetCategory.Motion, 150, true, [nfcGa, "concert"]),
            MakeAsset("a004", "r2", "Stage Hall", "stages/hall.pmx", LocalAssetKind.ModelPmx, AssetCategory.Stage, 500, false, ["concert"]),
            MakeAsset("a005", "r1", "Portrait Light", "lights/soft.json", LocalAssetKind.LightingPreset, AssetCategory.Lighting, 50, true, ["studio"])
        };

        // 1. Unicode NFC tag matching (author NFD, query NFC and vice versa)
        AssetCatalogQueryResult nfcQuery = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            RequiredTags = [nfcEtude, nfcGa]
        });
        Assert.Equal(1, nfcQuery.TotalCount);
        Assert.Equal("a001", nfcQuery.Items[0].AssetId);
        Assert.Contains(nfcEtude, nfcQuery.Items[0].Tags);
        Assert.Contains(nfcGa, nfcQuery.Items[0].Tags);

        // 2. Multi-term AND search across display name + comment + tags
        AssetCatalogQueryResult multiTerm = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            SearchText = $"concert {nfcEtude}"
        });
        Assert.Equal(2, multiTerm.TotalCount);
        // Tie-breaking on identical DisplayName ("Alpha") MUST be deterministic by RelativePath then AssetId
        Assert.Equal(["a001", "a002"], multiTerm.Items.Select(x => x.AssetId).ToArray());

        // 3. Favorites-only + exact hand-calculated facets
        AssetCatalogQueryResult favs = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            FavoritesOnly = true,
            SortField = AssetCatalogSortField.ByteLength,
            SortDirection = AssetCatalogSortDirection.Descending,
            PageIndex = 0,
            PageSize = 2
        });
        Assert.Equal(3, favs.TotalCount);
        Assert.Equal(2, favs.TotalPages);
        Assert.Equal(2, favs.Items.Count);
        Assert.Equal(["a003", "a001"], favs.Items.Select(x => x.AssetId).ToArray());
        Assert.Equal(3, favs.Facets.FavoriteCount);
        Assert.Equal(3, favs.Facets.TotalMatchingCount);
        Assert.Equal(1, favs.Facets.CategoryCounts[AssetCategory.Character]);
        Assert.Equal(1, favs.Facets.CategoryCounts[AssetCategory.Motion]);
        Assert.Equal(1, favs.Facets.CategoryCounts[AssetCategory.Lighting]);
        Assert.Equal(2, favs.Facets.RootCounts["r1"]);
        Assert.Equal(1, favs.Facets.RootCounts["r2"]);
        Assert.Equal(2, favs.Facets.TagCounts[nfcGa]);

        // Page 1 returns remaining 1 item deterministically
        AssetCatalogQueryResult favsPage1 = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            FavoritesOnly = true,
            SortField = AssetCatalogSortField.ByteLength,
            SortDirection = AssetCatalogSortDirection.Descending,
            PageIndex = 1,
            PageSize = 2
        });
        Assert.Single(favsPage1.Items);
        Assert.Equal("a005", favsPage1.Items[0].AssetId);
    }

    [Fact]
    public void Group10_LargePageIndexDoesNotOverflowAndCaseInsensitiveFacetsAndReverseNfdMatch()
    {
        DateTimeOffset t0 = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        string nfdEtude = "e\u0301tude";
        string nfcEtude = "\u00e9tude";

        AssetRecord MakeSimple(string id, string[] tags) => new()
        {
            AssetId = id,
            RootId = "r1",
            StorageMode = AssetStorageMode.InPlace,
            RelativePath = $"{id}.pmx",
            FullPath = $"/virtual/{id}.pmx",
            FileName = $"{id}.pmx",
            Extension = ".pmx",
            Kind = LocalAssetKind.ModelPmx,
            Category = AssetCategory.Character,
            DisplayName = id,
            Digest = AssetContentFingerprint.CreateSha256(100, id.PadRight(64, 'b')[..64]),
            LastWriteTimeUtc = t0,
            Availability = AssetAvailabilityStatus.Available,
            Tags = AssetCatalogQueryEngine.NormalizeTags(tags),
            Metadata = new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.ModelPmx,
                Category = AssetCategory.Character,
                DisplayName = id
            }
        };

        var assets = new[]
        {
            MakeSimple("a1", ["Idol", nfcEtude]),
            MakeSimple("a2", ["idol"]),
            MakeSimple("a3", ["IDOL"]),
            MakeSimple("a4", ["stage"]),
            MakeSimple("a5", ["stage"])
        };

        // A-BLK-4: Large PageIndex that would overflow int32 to negative (50_000_000 * 50) or wrap positive (85_899_346 * 50 == 4).
        AssetCatalogQueryResult negOverflow = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            PageIndex = 50_000_000,
            PageSize = 50
        });
        Assert.Empty(negOverflow.Items);
        Assert.Equal(5, negOverflow.TotalCount);
        Assert.Equal(1, negOverflow.TotalPages);

        AssetCatalogQueryResult wrapOverflow = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            PageIndex = 85_899_346,
            PageSize = 50
        });
        Assert.Empty(wrapOverflow.Items);
        Assert.Equal(5, wrapOverflow.TotalCount);

        AssetCatalogQueryResult maxOverflow = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            PageIndex = int.MaxValue,
            PageSize = AssetCatalogSchema.MaxPageSize
        });
        Assert.Empty(maxOverflow.Items);

        // A-NBLK-3: Case-variant tags ("Idol" / "idol" / "IDOL") merge into a single facet count of 3.
        AssetCatalogQueryResult all = AssetCatalogQueryEngine.Execute(assets);
        Assert.Equal(3, all.Facets.TagCounts["idol"]);
        Assert.Equal(3, all.Facets.TagCounts["Idol"]);
        Assert.Single(all.Facets.TagCounts.Keys, k => string.Equals(k, "idol", StringComparison.OrdinalIgnoreCase));

        // Reverse NFC/NFD: asset authored NFC, queried with NFD RequiredTags and NFD SearchText.
        AssetCatalogQueryResult reverseNfd = AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery
        {
            RequiredTags = [nfdEtude],
            SearchText = nfdEtude
        });
        Assert.Single(reverseNfd.Items);
        Assert.Equal("a1", reverseNfd.Items[0].AssetId);

        // A-NBLK-6: Invalid SortField throws ArgumentOutOfRangeException.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AssetCatalogQueryEngine.Execute(assets, new AssetCatalogQuery { SortField = (AssetCatalogSortField)999 }));
    }
}
