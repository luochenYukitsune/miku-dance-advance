// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// CPU admission fixtures own only empty resource descriptors. They deliberately
// do not link the device/script executor. This lifetime-only shim rejects a
// real texture; no admission, parsing or execution behavior is mocked here.
#include "sas_exec.h"
#include <cstdlib>
namespace mme {
SasResource::~SasResource() {
    if (texture != nullptr) std::abort();
}
}
