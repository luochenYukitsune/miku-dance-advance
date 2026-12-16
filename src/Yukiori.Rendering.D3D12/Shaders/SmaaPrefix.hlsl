// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer SmaaConstants : register(b0) { float4 SmaaMetrics; };
#define SMAA_RT_METRICS SmaaMetrics
#define SMAA_HLSL_4
#define SMAA_PRESET_HIGH
#define SMAA_REPROJECTION 0
#define SMAA_PREDICATION 0