// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

/// <summary>Convenience slider coordinates for the stored values: brightness received at the aim target
/// (1 matches the fully lit main light; the default track spans 0 to about 10 and expands for HDR) and scene-unit distances.
/// Numeric precision is independent of these thumb bounds.</summary>
internal static class EditorLightParameterScale
{
    internal static double BrightnessPosition(decimal? value) => value is >= 0 ? Math.Log10(1 + 100 * (double)value.Value) : 0;
    internal static decimal BrightnessValue(double position)
    {
        if (position >= BrightnessPosition(decimal.MaxValue)) return decimal.MaxValue;
        return (decimal)((Math.Pow(10, position) - 1) / 100);
    }
    internal static double DistancePosition(decimal? value) => value is > 0 ? Math.Log10((double)value.Value) : -2;
    internal static decimal DistanceValue(double position) => (decimal)Math.Pow(10, position);
}
