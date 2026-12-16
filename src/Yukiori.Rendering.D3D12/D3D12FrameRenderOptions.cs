// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>Immutable per-frame quality, effect, upscaling, and capture options for <see cref="D3D12FrameRenderer"/>.</summary>
public sealed record D3D12FrameRenderOptions
{
    public static D3D12FrameRenderOptions Default { get; } = new();

    public RayGiOptions? RayGiOptions { get; init; }
    public D3D12SpatialUpscalingOptions? SpatialUpscaling { get; init; }
    public D3D12TemporalUpscalingOptions? TemporalUpscaling { get; init; }
    public D3D12SurfaceStyleMap? SurfaceStyles { get; init; }
    public D3D12DiffusionOptions? Diffusion { get; init; }
    public D3D12CaptureMemoryOptions? CaptureMemory { get; init; }
    public D3D12SharpeningOptions? Sharpening { get; init; }
    public D3D12DepthRimOptions? DepthRim { get; init; }
    public D3D12BloomOptions? Bloom { get; init; }
    public D3D12ToneCurveOptions? ToneCurve { get; init; }
    public D3D12PostProcessStackDescriptor? PostProcess { get; init; }
    public D3D12SkyEnvironmentDescriptor? SkyEnvironment { get; init; }
}
