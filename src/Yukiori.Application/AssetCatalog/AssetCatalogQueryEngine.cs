// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Deterministic in-memory query engine providing multi-term AND search, category/kind filtering,
/// Unicode NFC tag normalization and matching, favorites filtering, deterministic pagination, and facets.
/// </summary>
public static class AssetCatalogQueryEngine
{
    public static string NormalizeTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            throw new ArgumentException("Tag must not be null or whitespace.", nameof(tag));

        string trimmed = tag.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
                throw new ArgumentException("Tag must not contain control characters.", nameof(tag));
        }

        return trimmed.Normalize(NormalizationForm.FormC);
    }

    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>();

        foreach (string raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string nfc = NormalizeTag(raw);
            if (seen.Add(nfc))
                normalized.Add(nfc);
        }

        normalized.Sort((a, b) =>
        {
            int ci = StringComparer.OrdinalIgnoreCase.Compare(a, b);
            return ci != 0 ? ci : StringComparer.Ordinal.Compare(a, b);
        });

        return normalized;
    }

    public static AssetCatalogQueryResult Execute(
        IReadOnlyList<AssetRecord> assets,
        AssetCatalogQuery? query = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        query ??= new AssetCatalogQuery();

        if (query.PageIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(query), query.PageIndex, "PageIndex must be non-negative.");
        if (query.PageSize is < 1 or > AssetCatalogSchema.MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, $"PageSize must be between 1 and {AssetCatalogSchema.MaxPageSize}.");
        if (!Enum.IsDefined(query.SortField))
            throw new ArgumentOutOfRangeException(nameof(query), query.SortField, $"Unsupported sort field '{query.SortField}'.");
        if (!Enum.IsDefined(query.SortDirection))
            throw new ArgumentOutOfRangeException(nameof(query), query.SortDirection, $"Unsupported sort direction '{query.SortDirection}'.");

        string[] searchTerms = ParseSearchTerms(query.SearchText);
        HashSet<AssetCategory>? categoryFilter = query.Categories is { Count: > 0 } ? new HashSet<AssetCategory>(query.Categories) : null;
        HashSet<LocalAssetKind>? kindFilter = query.Kinds is { Count: > 0 } ? new HashSet<LocalAssetKind>(query.Kinds) : null;
        HashSet<string>? rootFilter = query.RootIds is { Count: > 0 } ? new HashSet<string>(query.RootIds, StringComparer.Ordinal) : null;
        HashSet<AssetAvailabilityStatus>? availabilityFilter = query.AvailabilityFilter is { Count: > 0 }
            ? new HashSet<AssetAvailabilityStatus>(query.AvailabilityFilter)
            : null;
        IReadOnlyList<string> requiredTags = NormalizeTags(query.RequiredTags);

        var matched = new List<AssetRecord>();
        foreach (AssetRecord asset in assets)
        {
            if (query.FavoritesOnly && !asset.IsFavorite)
                continue;
            if (categoryFilter is not null && !categoryFilter.Contains(asset.Category))
                continue;
            if (kindFilter is not null && !kindFilter.Contains(asset.Kind))
                continue;
            if (rootFilter is not null && !rootFilter.Contains(asset.RootId))
                continue;
            if (availabilityFilter is not null && !availabilityFilter.Contains(asset.Availability))
                continue;
            if (requiredTags.Count > 0 && !MatchesAllTags(asset.Tags, requiredTags))
                continue;
            if (searchTerms.Length > 0 && !MatchesAllSearchTerms(asset, searchTerms))
                continue;

            matched.Add(asset);
        }

        matched.Sort((a, b) => CompareAssets(a, b, query.SortField, query.SortDirection));

        AssetCatalogFacets facets = BuildFacets(matched);
        int totalCount = matched.Count;
        int totalPages = totalCount == 0 ? 0 : (totalCount - 1) / query.PageSize + 1;
        long skip = (long)query.PageIndex * query.PageSize;

        IReadOnlyList<AssetRecord> pageItems = skip >= totalCount
            ? []
            : matched.GetRange((int)skip, Math.Min(query.PageSize, totalCount - (int)skip));

        return new AssetCatalogQueryResult(
            pageItems,
            totalCount,
            query.PageIndex,
            query.PageSize,
            totalPages,
            facets);
    }

    private static string[] ParseSearchTerms(string? searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return [];

        string normalized = searchText.Normalize(NormalizationForm.FormC);
        return normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool MatchesAllTags(IReadOnlyList<string> assetTags, IReadOnlyList<string> requiredNfcTags)
    {
        if (assetTags.Count < requiredNfcTags.Count)
            return false;

        var nfcAssetTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string tag in assetTags)
        {
            if (!string.IsNullOrWhiteSpace(tag))
                nfcAssetTags.Add(tag.Trim().Normalize(NormalizationForm.FormC));
        }

        foreach (string required in requiredNfcTags)
        {
            if (!nfcAssetTags.Contains(required))
                return false;
        }

        return true;
    }

    private static bool MatchesAllSearchTerms(AssetRecord asset, string[] terms)
    {
        foreach (string term in terms)
        {
            if (!MatchesSingleTerm(asset, term))
                return false;
        }

        return true;
    }

    private static bool MatchesSingleTerm(AssetRecord asset, string nfcTerm)
    {
        if (ContainsNfcIgnoreCase(asset.DisplayName, nfcTerm)) return true;
        if (ContainsNfcIgnoreCase(asset.SecondaryName, nfcTerm)) return true;
        if (ContainsNfcIgnoreCase(asset.FileName, nfcTerm)) return true;
        if (ContainsNfcIgnoreCase(asset.RelativePath, nfcTerm)) return true;
        if (ContainsNfcIgnoreCase(asset.AssetId, nfcTerm)) return true;
        if (asset.Digest.Digest.Contains(nfcTerm, StringComparison.OrdinalIgnoreCase)) return true;
        if (ContainsNfcIgnoreCase(asset.Metadata.Comment, nfcTerm)) return true;

        foreach (string tag in asset.Tags)
        {
            if (ContainsNfcIgnoreCase(tag, nfcTerm))
                return true;
        }

        foreach (string modelRef in asset.Metadata.ModelReferences)
        {
            if (ContainsNfcIgnoreCase(modelRef, nfcTerm))
                return true;
        }

        return false;
    }

    private static bool ContainsNfcIgnoreCase(string? source, string nfcTerm)
    {
        if (string.IsNullOrEmpty(source))
            return false;

        return EnsureNfc(source).Contains(nfcTerm, StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureNfc(string value) =>
        value.IsNormalized(NormalizationForm.FormC) ? value : value.Normalize(NormalizationForm.FormC);

    private static int CompareAssets(
        AssetRecord a,
        AssetRecord b,
        AssetCatalogSortField sortField,
        AssetCatalogSortDirection direction)
    {
        int primary = sortField switch
        {
            AssetCatalogSortField.DisplayName => CompareStringsDeterministic(a.DisplayName, b.DisplayName),
            AssetCatalogSortField.UpdatedAtUtc => a.UpdatedAtUtc.CompareTo(b.UpdatedAtUtc),
            AssetCatalogSortField.AddedAtUtc => a.AddedAtUtc.CompareTo(b.AddedAtUtc),
            AssetCatalogSortField.ByteLength => a.Digest.Length.CompareTo(b.Digest.Length),
            AssetCatalogSortField.AssetId => StringComparer.Ordinal.Compare(a.AssetId, b.AssetId),
            _ => throw new ArgumentOutOfRangeException(nameof(sortField), sortField, $"Unsupported sort field '{sortField}'.")
        };

        if (primary != 0)
            return direction == AssetCatalogSortDirection.Ascending ? primary : -primary;

        // Deterministic total-order tie-breakers
        int nameCmp = CompareStringsDeterministic(a.DisplayName, b.DisplayName);
        if (nameCmp != 0) return nameCmp;

        int relCmp = StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
        if (relCmp != 0) return relCmp;

        return StringComparer.Ordinal.Compare(a.AssetId, b.AssetId);
    }

    private static int CompareStringsDeterministic(string a, string b)
    {
        string nfcA = EnsureNfc(a);
        string nfcB = EnsureNfc(b);
        int ci = StringComparer.OrdinalIgnoreCase.Compare(nfcA, nfcB);
        return ci != 0 ? ci : StringComparer.Ordinal.Compare(nfcA, nfcB);
    }

    private static AssetCatalogFacets BuildFacets(List<AssetRecord> matched)
    {
        var categoryCounts = new SortedDictionary<AssetCategory, int>();
        var kindCounts = new SortedDictionary<LocalAssetKind, int>();
        var tagBuckets = new Dictionary<string, (string DisplayKey, int Count)>(StringComparer.OrdinalIgnoreCase);
        var rootCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int favoriteCount = 0;

        foreach (AssetRecord asset in matched)
        {
            categoryCounts[asset.Category] = categoryCounts.TryGetValue(asset.Category, out int cc) ? cc + 1 : 1;
            kindCounts[asset.Kind] = kindCounts.TryGetValue(asset.Kind, out int kc) ? kc + 1 : 1;
            rootCounts[asset.RootId] = rootCounts.TryGetValue(asset.RootId, out int rc) ? rc + 1 : 1;

            if (asset.IsFavorite)
                favoriteCount++;

            var seenAssetTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawTag in asset.Tags)
            {
                if (string.IsNullOrWhiteSpace(rawTag))
                    continue;

                string nfc = EnsureNfc(rawTag.Trim());
                if (seenAssetTags.Add(nfc))
                {
                    if (tagBuckets.TryGetValue(nfc, out var existing))
                    {
                        string displayKey = StringComparer.Ordinal.Compare(nfc, existing.DisplayKey) < 0
                            ? nfc
                            : existing.DisplayKey;
                        tagBuckets[nfc] = (displayKey, existing.Count + 1);
                    }
                    else
                    {
                        tagBuckets[nfc] = (nfc, 1);
                    }
                }
            }
        }

        var tagCounts = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((string displayKey, int count) in tagBuckets.Values)
            tagCounts[displayKey] = count;

        return new AssetCatalogFacets(
            categoryCounts,
            kindCounts,
            tagCounts,
            rootCounts,
            favoriteCount,
            matched.Count);
    }
}
