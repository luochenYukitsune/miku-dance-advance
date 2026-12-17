// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"

float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput oIn, DrawConstantsData drawData)
{
    float4 edgeAndRim = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 paperTint = MdaV2LoadPluginFloat4(drawData, 16u);
    float inkEdgeStrength = drawData.PluginBufferMeta.y >= 16u ? saturate(edgeAndRim.x) : 0.38;
    float3 inkPaperTint = (drawData.PluginBufferMeta.y >= 32u && dot(paperTint.rgb, paperTint.rgb) > 1e-4)
        ? paperTint.rgb
        : float3(0.91, 0.79, 0.64);
    float3 baseOutline = MdaV2EvaluateStylizedOutlineColor(
        oIn.SemanticRole, oIn.Uv, drawData,
        1.02, 0.32, 0.10, 1.10, float3(0.84, 0.87, 0.96), 0.32);
    return max(lerp(baseOutline, inkPaperTint * float3(0.05, 0.04, 0.06), inkEdgeStrength), 0.0);
}
