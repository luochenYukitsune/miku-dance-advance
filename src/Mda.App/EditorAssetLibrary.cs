// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Yukiori.Application;
using Yukiori.Application.AssetCatalog;
using Yukiori.Application.Assets;
using Yukiori.Core;

namespace Mda.App;

/// <summary>One editor's last texture preview. Never reuse it on a path or timestamp match.</summary>
internal sealed class EditorAssetThumbnail
{
    private const int Edge = 160;
    private sealed record Preview(AssetContentFingerprint Digest, SceneTexture Image);
    private volatile Preview? last;

    internal SceneTexture? Read(AssetRecord asset, CancellationToken token)
    {
        if (asset.Kind == LocalAssetKind.Texture)
            return Decode(asset.FullPath, asset.Digest, token);

        var texture = asset.Dependencies.FirstOrDefault(d => d.Kind == AssetDependencyKind.Texture &&
            d.Status == AssetDependencyStatus.Resolved);
        return texture?.ResolvedFullPath is { } path && texture.ExpectedDigest is { } digest
            ? Decode(path, digest, token) : null;
    }

    private SceneTexture Decode(string path, AssetContentFingerprint expected, CancellationToken token)
    {
        AssetCatalogFileSystem.EnsureNoReparsePoints(path);
        using var input = File.OpenRead(path);
        if (!expected.Matches(AssetContentHasher.Compute(input, cancellationToken: token)))
            throw new InvalidDataException(EditorLocalization.Text("Mda.Text.Library.Changed"));

        if (last is { } cached && cached.Digest.Matches(expected)) return cached.Image;
        input.Position = 0;
        var source = EditorTextureLoader.Decode(input, path, token);
        double scale = Math.Min(1, Edge / (double)Math.Max(source.Width, source.Height));
        int width = Math.Max(1, (int)Math.Round(source.Width * scale));
        int height = Math.Max(1, (int)Math.Round(source.Height * scale));
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * source.Height / height * source.Width;
            for (int x = 0; x < width; x++)
                source.Rgba.Slice((row + x * source.Width / width) * 4, 4)
                    .CopyTo(pixels.AsSpan((y * width + x) * 4));
        }
        var image = new SceneTexture(expected.Digest, width, height, pixels);
        last = new Preview(expected, image);
        return image;
    }

    internal static Bitmap CreateBitmap(SceneTexture image)
    {
        var data = GCHandle.Alloc(image.Rgba.ToArray(), GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Rgba8888, AlphaFormat.Unpremul, data.AddrOfPinnedObject(),
                new PixelSize(image.Width, image.Height), new Vector(96, 96), image.Width * 4);
        }
        finally { data.Free(); }
    }
}

internal sealed record EditorLibraryModel(LocalAssetCatalogEngine Catalog, AssetRecord Asset)
{
    internal static bool IsModel(AssetRecord asset) =>
        asset.Kind is LocalAssetKind.ModelPmx or LocalAssetKind.ModelPmd;

    // Vault blobs do not preserve the model's relative texture layout.
    internal static bool RequiresLayout(AssetRecord asset) =>
        IsModel(asset) && asset.StorageMode == AssetStorageMode.ManagedVault &&
        asset.Dependencies.Any(d => d.Status == AssetDependencyStatus.Resolved);

    internal static bool IsUsable(AssetRecord asset) => asset.Metadata.ParseSucceeded &&
        asset.Dependencies.All(d => d.Status is AssetDependencyStatus.Resolved or
            AssetDependencyStatus.OptionalSharedBuiltin or AssetDependencyStatus.ReservedKeyword);

    internal void Verify(CancellationToken token)
    {
        var (record, check) = Catalog.VerifySelection(Asset.AssetId, token);
        if (!IsModel(record) || RequiresLayout(record) || record.FullPath != Asset.FullPath ||
            !record.Digest.Matches(Asset.Digest) || !check.IsHealthy || !record.Dependencies.SequenceEqual(Asset.Dependencies) ||
            !IsUsable(record))
            throw new InvalidDataException(EditorLocalization.Text("Mda.Text.Library.Changed"));
    }
}

public partial class EditorWindow
{
    private readonly EditorAssetThumbnail _libraryThumbnail = new();

    internal virtual LocalAssetCatalogEngine OpenCatalog() =>
        new(Path.Combine(EditorUserDataPaths.Current.RootDirectory, "AssetLibrary"));

    private async void OpenAssetLibrary(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell) return;
        var document = shell.Workspace.DocumentId;
        try
        {
            var window = EditorDialogTheme.Apply(new EditorAssetLibraryWindow(OpenCatalog(), _libraryThumbnail), this);
            var selected = await window.ShowDialog<EditorLibraryModel?>(this);
            if (selected is not null && ReferenceEquals(_shell, shell) && shell.Workspace.DocumentId == document)
                await ImportModelAsync(selected.Asset.FullPath, selected);
        }
        catch (Exception error) { shell.ReportActivityFailure(error); }
    }
}
