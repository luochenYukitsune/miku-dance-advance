// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Threading;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

public sealed partial class EditorViewportHost
{
    /// <summary>Legacy modern material input. New editor code binds the selected engine instead.</summary>
    public void SetMaterialBindings(IEnumerable<D3D12ResolvedMaterialBindingProfile> bindings)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(bindings);
        if (!ReferenceEquals(RenderEngine, EditorModernRenderEngine.Instance))
            throw new InvalidOperationException("Modern material mappings require the modern render engine.");
        SetRenderBinding(EditorModernRenderEngine.CreatePreviewBinding(bindings));
    }
}
