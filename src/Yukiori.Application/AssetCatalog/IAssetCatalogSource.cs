// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.AssetCatalog;

/// <summary>A single file entry discovered within an asset catalog source root.</summary>
public sealed record AssetSourceFileEntry(
    string RelativePath,
    string FullPath,
    long ByteLength,
    DateTimeOffset LastWriteTimeUtc);

/// <summary>Bounded scan parameters supplied to an <see cref="IAssetCatalogSource"/>.</summary>
public sealed record AssetSourceScanOptions
{
    public AssetCatalogLimits Limits { get; init; } = AssetCatalogLimits.Default;
    public int AnsiCodePage { get; init; } = 932;
    public IReadOnlySet<string>? IncludeExtensions { get; init; }
}

/// <summary>Result of enumerating a catalog source root without mutating source files.</summary>
public sealed record AssetSourceScanResult(
    string RootId,
    bool IsRootAvailable,
    IReadOnlyList<AssetSourceFileEntry> Files,
    IReadOnlyList<string> SkippedSecurityPaths,
    IReadOnlyList<string> Diagnostics,
    bool TruncatedByBudget);

/// <summary>Neutral abstraction for local or pluggable asset catalog sources.</summary>
public interface IAssetCatalogSource
{
    string SourceId { get; }
    AssetSourceKind Kind { get; }

    bool IsAvailable(AssetCatalogRootRecord root);

    AssetSourceScanResult Scan(
        AssetCatalogRootRecord root,
        AssetSourceScanOptions? options = null,
        CancellationToken cancellationToken = default);

    bool TryStatFile(
        AssetCatalogRootRecord root,
        string relativePath,
        out AssetSourceFileEntry? entry,
        out string? diagnostic);

    Stream OpenReadVerified(
        AssetCatalogRootRecord root,
        string relativePath,
        AssetCatalogLimits? limits = null);
}
