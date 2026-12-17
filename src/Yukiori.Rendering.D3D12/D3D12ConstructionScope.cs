// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

/// <summary>Owns completed native allocations until a resource bundle is successfully constructed.</summary>
internal sealed class D3D12ConstructionScope : IDisposable
{
    private readonly List<IDisposable> resources = [];
    internal T Own<T>(T resource) where T : IDisposable { resources.Add(resource); return resource; }
    internal void Complete() => resources.Clear();
    public void Dispose()
    {
        for (int i = resources.Count - 1; i >= 0; i--) resources[i].Dispose();
        resources.Clear();
    }
}
