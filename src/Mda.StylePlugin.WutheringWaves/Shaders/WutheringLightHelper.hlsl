// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

float WutheringRawLightResponse(float nDotL, float visibility) {
    // Preserve the [0,1] threshold control while evaluating directly in raw [-1,1] NdotL.
    float threshold = ShadowOptions.w * 2 - 1;
    float band;
    if (IncomingLight.w <= 0) band = nDotL >= threshold ? 1 : 0;
    else {
        float lower = threshold - IncomingLight.w * .5;
        float width = IncomingLight.w;
        if (StylizedGradeParams.z > 0 && StylizedShadeParams.x > 0) {
            // With Body TransitionWidthScale=1.50, 2x yields 0.30 raw NdotL (0.15 half-Lambert) softness.
            width *= 2.0;
            lower = threshold - width * .5;
        }
        float t = saturate((nDotL - lower) / width);
        band = t * t * (3 - 2 * t);
    }
    if (EyePosition.w < 1) band = lerp(1, band, EyePosition.w);
    if (GroundDirection.w < 1) visibility = lerp(1, visibility, GroundDirection.w);
    return band * visibility;
}