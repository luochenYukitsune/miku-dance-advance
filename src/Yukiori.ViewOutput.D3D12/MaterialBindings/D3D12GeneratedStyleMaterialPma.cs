// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;

namespace Yukiori.ViewOutput.D3D12;

public sealed record D3D12GeneratedStyleMaterialPmaEntry(Guid ObjectId, D3D12GeneratedStyleMaterialResult Preparation);

/// <summary>Complete desired generated-style mapping set, without modifying live project state.</summary>
public static class D3D12GeneratedStyleMaterialPma
{
    public static string ManifestPath(Guid objectId)
        => D3D12GeneratedMaterialShared.BuildManifestPath("render-resources/generated-styles/", objectId);

    public static PmaSaveOptions CreateSaveOptions(SceneProjectSession project,
        IEnumerable<D3D12GeneratedStyleMaterialPmaEntry> entries, PmaSaveOptions? options = null)
        => D3D12GeneratedMaterialShared.CreateGeneratedPmaSaveOptions(
            project,
            entries,
            options,
            static entry =>
            {
                ArgumentNullException.ThrowIfNull(entry.Preparation);
                return new(entry.ObjectId, entry.Preparation.SourceRest, entry.Preparation.Profile, entry.Preparation.ManifestBytes);
            },
            ManifestPath,
            "Too many generated style instances.",
            "Duplicate generated style resource: ");
}
