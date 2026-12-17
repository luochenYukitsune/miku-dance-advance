// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#pragma once
#include <windows.h>
extern "C" int WINAPI MdaProbeMessageBoxA(HWND, LPCSTR, LPCSTR, UINT);
#define MessageBoxA MdaProbeMessageBoxA

#include "probe_metrics.h"
