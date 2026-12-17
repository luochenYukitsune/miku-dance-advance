// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

/// <summary>Software acceleration provider. Common GI owns uploads, bindings, PSO, dispatch and frame lifetime.
/// This provider replaces only traversal; it never creates a device, queue, radiance estimator or readback.</summary>
internal static class D3D12SoftwareRayGi
{
    internal static string TraceSource => SoftwareTraceHlsl.Source;
}
