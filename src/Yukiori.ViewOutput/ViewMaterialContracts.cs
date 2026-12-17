// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.ViewOutput;

/// <summary>Shared ViewOutput-level constants independent of D3D12 internals.</summary>
public static class ViewStyleConstants
{
    public const string DefaultStyleId = "mmd";
    public const int MaxMaterialBindingTexturesPerObject = 4096;
}

/// <summary>GPU-neutral per-material semantic role for character material overrides.</summary>
public enum ViewCharacterMaterialRole
{
    Body = 0,
    Face = 1,
    Eye = 2,
    Hair = 3,
}

/// <summary>GPU-neutral ordinary-PMX palette, shade and diffuse-transition treatment parameters.</summary>
public sealed record ViewPmxMaterialTreatment(
    float Saturation = 1f,
    float TransitionWidthScale = 1f,
    float ValueContrast = 0f,
    float ShadeGamma = 1f,
    float HairHighlightStrength = 0f,
    float HairHighlightWidth = 0.12f)
{
    public void Validate()
    {
        if (!float.IsFinite(Saturation) || Saturation is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(Saturation), "Ordinary-PMX saturation must be finite and in [0,2].");
        if (!float.IsFinite(TransitionWidthScale) || TransitionWidthScale is < 0.5f or > 1.5f)
            throw new ArgumentOutOfRangeException(nameof(TransitionWidthScale), "Ordinary-PMX transition width scale must be finite and in [0.5,1.5].");
        if (!float.IsFinite(ValueContrast) || ValueContrast is < -0.5f or > 0.5f)
            throw new ArgumentOutOfRangeException(nameof(ValueContrast), "Ordinary-PMX value contrast must be finite and in [-0.5,0.5].");
        if (!float.IsFinite(ShadeGamma) || ShadeGamma is < 0.5f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(ShadeGamma), "Ordinary-PMX shade gamma must be finite and in [0.5,2].");
        if (!float.IsFinite(HairHighlightStrength) || HairHighlightStrength is < 0 or > 0.4f)
            throw new ArgumentOutOfRangeException(nameof(HairHighlightStrength), "Ordinary-PMX hair highlight strength must be finite and in [0,0.4].");
        if (!float.IsFinite(HairHighlightWidth) || HairHighlightWidth is < 0.02f or > 0.4f)
            throw new ArgumentOutOfRangeException(nameof(HairHighlightWidth), "Ordinary-PMX hair highlight width must be finite and in [0.02,0.4].");
    }
}

/// <summary>GPU-neutral stylized cel-shading parameters for character material overrides.</summary>
public sealed record ViewStylizedShading(
    float ShadowStrength,
    float ShadowValue,
    float ShadowHue,
    Vector3 ShadowTint,
    float FaceFlatten,
    Vector3 WarmColor,
    float WarmStrength,
    float RimEdge,
    float RimStrength,
    float Saturation,
    float Contrast,
    float Brightness,
    float OutlineValue = 0.5f,
    float OutlineSaturation = 1.3f,
    float CastShadowStrength = 0f,
    float FaceLightStrength = 0f,
    Vector3? FaceLightDirection = null);

/// <summary>Explicit per-material linear HDR emission color override.</summary>
public sealed record ViewMaterialEmissionOverride(
    Guid ObjectId,
    int LocalMaterialIndex,
    Vector3 EmissionColor)
{
    public void Validate()
    {
        if (ObjectId == Guid.Empty || LocalMaterialIndex < 0)
            throw new ArgumentException("Material emission override requires a non-empty object identity and non-negative material index.");
        if (!float.IsFinite(EmissionColor.X) || !float.IsFinite(EmissionColor.Y) || !float.IsFinite(EmissionColor.Z)
            || EmissionColor.X < 0f || EmissionColor.Y < 0f || EmissionColor.Z < 0f)
            throw new ArgumentOutOfRangeException(nameof(EmissionColor), "Emission color components must be finite and non-negative.");
    }
}

public enum ViewStylePresetStatus
{
    Available,
    Missing,
    IncompatibleSchema,
    InvalidData,
    IoFailure,
    CapacityExceeded,
}

public sealed record ViewStylePresetSummary(
    string StableId,
    string Name,
    string PipelineId,
    CharacterOutlineStyle? CharacterOutlineStyle = null,
    CharacterToonResponse? CharacterToonResponse = null);

public sealed record ViewStylePresetResult(
    string? StableId,
    ViewStylePresetStatus Status,
    ViewStylePresetSummary? Definition,
    string Diagnostic)
{
    public bool IsAvailable => Status == ViewStylePresetStatus.Available && Definition is not null;
}
