// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Rendering.D3D12;

/// <summary>Shared sRGB decoding for D3D12 material colors, sky lighting and backgrounds.</summary>
internal static class D3D12ColorSpace
{
    internal static float DecodeSrgb(float channel)
    {
        if (!float.IsFinite(channel) || channel <= 0f) return 0f;
        return channel <= 0.04045f ? channel / 12.92f : MathF.Pow((channel + 0.055f) / 1.055f, 2.4f);
    }

    private static float Unit(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    internal static Vector3 SrgbToLinear(Vector3 srgb) => new(
        DecodeSrgb(Unit(srgb.X)), DecodeSrgb(Unit(srgb.Y)), DecodeSrgb(Unit(srgb.Z)));

    internal static Vector4 SrgbToLinear(Vector4 srgba) => new(
        SrgbToLinear(new Vector3(srgba.X, srgba.Y, srgba.Z)), Unit(srgba.W));
}
