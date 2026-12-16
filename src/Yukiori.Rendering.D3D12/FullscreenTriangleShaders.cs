// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.D3DCompiler;
using Vortice.Direct3D;

namespace Yukiori.Rendering.D3D12;

/// <summary>
/// Compiles the bootstrap shaders at runtime with D3DCompiler (SM 5.1, no DXC dependency).
/// The pixel shader is deliberately just "return the constant colour"; its purpose is to prove
/// that a real PSO, root signature, root CBV and draw call execute on the device.
/// </summary>
internal static class FullscreenTriangleShaders
{
    private static string Source => D3D12EmbeddedShaders.ReadWithLineDirective("FullscreenTriangle.hlsl");

    public static (byte[] Vertex, byte[] Pixel) Compile()
    {
        byte[] vertex = D3D12FxcShaderCache.Compile(
            Source,
            "VSMain",
            "D3D12FullscreenTriangle.hlsl",
            "vs_5_1",
            ShaderFlags.OptimizationLevel3);

        byte[] pixel = D3D12FxcShaderCache.Compile(
            Source,
            "PSMain",
            "D3D12FullscreenTriangle.hlsl",
            "ps_5_1",
            ShaderFlags.OptimizationLevel3);

        return (vertex, pixel);
    }
}
