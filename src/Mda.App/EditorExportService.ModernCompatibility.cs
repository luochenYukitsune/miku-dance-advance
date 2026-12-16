// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

// Compatibility entry points for existing callers; modern policy belongs to the modern engine.
public static partial class EditorExportService
{
    internal static bool HasPaletteReceiver(SceneProjectSession source)
        => EditorModernRenderEngine.HasPaletteReceiver(source);

    internal static ViewRenderRequest BuildRenderRequest(ExportRequest request, bool hasPaletteReceiver)
        => EditorModernRenderEngine.BuildRenderRequest(request, hasPaletteReceiver);

    internal static ExportRequest BuildExportRequest(ExportRequest request, bool hasPaletteReceiver)
        => EditorModernRenderEngine.BuildExportRequest(request, hasPaletteReceiver);

    public static IReadOnlyList<D3D12ResolvedMaterialBindingProfile> ResolveBindings(SceneProjectSession session,
        IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> mappings)
        => EditorModernRenderEngine.ResolveBindings(session, mappings);
}
