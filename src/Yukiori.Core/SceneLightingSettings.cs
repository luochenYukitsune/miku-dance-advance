// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Core;

/// <summary>Project-wide modern lighting controls. EnvironmentStrength adds white uniform diffuse
/// fill in linear light; ExposureEv applies overall exposure in stops. Neutral defaults preserve existing output.</summary>
public sealed record SceneLightingSettings
{
    public const float MinEnvironmentStrength = 0f;
    public const float MaxEnvironmentStrength = 4f;
    public static SceneLightingSettings Default { get; } = new();
    public float EnvironmentStrength { get; }
    public float ExposureEv { get; }

    public SceneLightingSettings(float EnvironmentStrength = 0, float ExposureEv = 0)
    {
        this.EnvironmentStrength = EnvironmentStrength; this.ExposureEv = ExposureEv;
        Validate(this);
    }

    public static void Validate(SceneLightingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!float.IsFinite(settings.EnvironmentStrength) || settings.EnvironmentStrength is < MinEnvironmentStrength or > MaxEnvironmentStrength)
            throw new ArgumentOutOfRangeException(nameof(settings.EnvironmentStrength), "Environment strength must be finite and between 0 and 4.");
        if (!float.IsFinite(settings.ExposureEv) || settings.ExposureEv is < -8 or > 8)
            throw new ArgumentOutOfRangeException(nameof(settings.ExposureEv), "Exposure must be finite and between -8 and 8 EV.");
    }
}
