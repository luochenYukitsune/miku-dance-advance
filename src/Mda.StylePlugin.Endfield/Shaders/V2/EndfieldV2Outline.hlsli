// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"

// Arknights: Endfield V2 Lightweight Colored Outline Evaluator (ZERO full surface re-evaluation!)
float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput oIn, DrawConstantsData drawData)
{
    return MdaV2EvaluateStylizedOutlineColor(
        oIn.SemanticRole, oIn.Uv, drawData,
        1.12, 0.54, 0.030, 0.62, float3(1.03, 0.92, 0.89), 0.20);
}
