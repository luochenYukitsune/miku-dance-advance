// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>GPU-neutral linear HDR bloom configuration shared across Modern V2 and Path Tracing.</summary>
public sealed record BloomOptions(
    bool Enabled = false,
    float Threshold = 1.05f,
    float Intensity = 0.25f,
    float Scatter = 0.65f)
{
    public static BloomOptions Default { get; } = new();

    public void Validate()
    {
        if (!float.IsFinite(Threshold) || Threshold is < 0.01f or > 20f)
            throw new ArgumentOutOfRangeException(nameof(Threshold), "Threshold must be finite and between 0.01 and 20.");
        if (!float.IsFinite(Intensity) || Intensity is < 0f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(Intensity), "Intensity must be finite and between 0 and 4.");
        if (!float.IsFinite(Scatter) || Scatter is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(Scatter), "Scatter must be finite and between 0 and 1.");
    }
}

/// <summary>GPU-neutral auto-emissive heuristic configuration for materials without explicit authored emission.</summary>
public sealed record AutoEmissiveOptions(
    bool Enabled = false,
    float Intensity = 1.5f,
    float Threshold = 0.65f)
{
    public static AutoEmissiveOptions Default { get; } = new();

    public void Validate()
    {
        if (!float.IsFinite(Intensity) || Intensity is < 0f or > 20f)
            throw new ArgumentOutOfRangeException(nameof(Intensity), "Intensity must be finite and between 0 and 20.");
        if (!float.IsFinite(Threshold) || Threshold is < 0.05f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(Threshold), "Threshold must be finite and between 0.05 and 1.");
    }
}

/// <summary>Shared deterministic emission resolution shared across Modern V2 and Path Tracing.</summary>
public static class AutoEmissiveMath
{
    public static Vector3 ResolveEffectiveEmission(SceneMaterial material, AutoEmissiveOptions? options)
    {
        ArgumentNullException.ThrowIfNull(material);
        var authored = SanitizeNonNegative(material.Emission);
        if (authored != Vector3.Zero)
            return authored;
        if (options is not { Enabled: true } opts)
            return Vector3.Zero;
        if (!float.IsFinite(opts.Intensity) || !float.IsFinite(opts.Threshold) || opts.Intensity <= 0f)
            return Vector3.Zero;
        float threshold = MathF.Max(0f, opts.Threshold);
        var diffuseRgb = SanitizeNonNegative(new Vector3(material.Diffuse.X, material.Diffuse.Y, material.Diffuse.Z));
        float luminance = 0.2126f * diffuseRgb.X + 0.7152f * diffuseRgb.Y + 0.0722f * diffuseRgb.Z;
        return luminance >= threshold ? diffuseRgb * opts.Intensity : Vector3.Zero;
    }

    public static Vector3 SanitizeNonNegative(Vector3 value) => new(
        float.IsFinite(value.X) && value.X > 0f ? value.X : 0f,
        float.IsFinite(value.Y) && value.Y > 0f ? value.Y : 0f,
        float.IsFinite(value.Z) && value.Z > 0f ? value.Z : 0f);
}
