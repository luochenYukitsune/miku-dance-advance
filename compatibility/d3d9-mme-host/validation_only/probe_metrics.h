// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#pragma once
extern "C" {
extern unsigned g_probeEffectDispatches,g_probeEffectPassDraws,g_probeEffectPassFailures,g_probeFallbackDraws,g_probePass0,g_probePass1;
void MdaProbeEffectDispatch();
void MdaProbeEffectPassResult(long result,int pass);
void MdaProbeFallbackDraw();
}
