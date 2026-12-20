// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>An explicitly prepared instance and its generated-data provenance.</summary>
public sealed record D3D12GeneratedMaterialPmaEntry(Guid ObjectId,
    D3D12GeneratedEndfieldMaterialPreparationResult Preparation);

/// <summary>Saves the complete selected generated-mapping set using the existing PMA codec.
/// The source guards, generated pixels and generation/edit provenance travel together.
/// As with the underlying mapping codec, callers must supply every mapping they wish to retain.</summary>
public static class D3D12GeneratedMaterialPma
{
    public static string ManifestPath(Guid objectId)
        => D3D12GeneratedMaterialShared.BuildManifestPath("render-resources/generated-materials/", objectId);

    public static PmaSaveOptions CreateSaveOptions(SceneProjectSession project,
        IEnumerable<D3D12GeneratedMaterialPmaEntry> entries, PmaSaveOptions? options = null)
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
            "Too many generated material instances.",
            "Duplicate generated provenance resource: ");
}
