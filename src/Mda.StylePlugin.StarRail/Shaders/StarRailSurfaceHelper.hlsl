// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float3 StarRailAuthoredSpecular(float3 n, float3 h) {
    float authoredLobe = pow(max(0, dot(n, h)), SpecularPower.w);
    float highlightBand = smoothstep(.45, .55, authoredLobe);
    return saturate(authoredLobe * SpecularPower.rgb) * highlightBand;
}