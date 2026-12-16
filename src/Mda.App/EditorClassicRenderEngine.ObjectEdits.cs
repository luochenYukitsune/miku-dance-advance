// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats;
using Yukiori.ViewOutput;

namespace Mda.App;

internal sealed partial class EditorClassicRenderEngine
{
    internal IClassicCompatEffectsPreparation PrepareObjectEdit(IClassicCompatEffectsPreparation previous,
        IReadOnlyList<EmmObjectBinding> bindings, IReadOnlySet<Guid> changed,
        IReadOnlyDictionary<Guid, int> materialCounts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); runtime.ValidateFiles();
        var nativePaths = new ClassicCompatNativePaths(runtime.NativeLibraryPath, runtime.D3dxLibraryPath, runtime.CompilerLibraryPath);
        var result = previous.PrepareObjectEdit(bindings, changed, nativePaths, null, materialCounts, token);
        token.ThrowIfCancellationRequested();
        if (result.Preparation is { } prepared) return prepared;
        var error = new InvalidDataException("Classic model edit could not prepare all new effect dependencies.");
        error.Data["ClassicEffectDiagnostics"] = result.Diagnostics;
        throw error;
    }
}
