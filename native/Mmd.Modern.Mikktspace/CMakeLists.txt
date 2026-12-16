# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

cmake_minimum_required(VERSION 3.20)
project(MmdModernMikktspace LANGUAGES C)
add_library(mmd_mikktspace SHARED mmd_mikktspace.c upstream/mikktspace.c)
set_target_properties(mmd_mikktspace PROPERTIES C_STANDARD 99 C_STANDARD_REQUIRED YES)
if(WIN32)
  set_target_properties(mmd_mikktspace PROPERTIES PREFIX "")
endif()
if(MSVC)
  # Static CRT like build.ps1 /MT: the app root ships no VCRUNTIME140.dll for this bridge.
  set_target_properties(mmd_mikktspace PROPERTIES MSVC_RUNTIME_LIBRARY "MultiThreaded")
  target_compile_options(mmd_mikktspace PRIVATE /W4 /fp:precise)
else()
  target_compile_options(mmd_mikktspace PRIVATE -Wall -Wextra -fno-fast-math)
  target_link_libraries(mmd_mikktspace PRIVATE m)
endif()
install(TARGETS mmd_mikktspace RUNTIME DESTINATION . LIBRARY DESTINATION .)
install(FILES LICENSE.MikkTSpace.txt UPSTREAM.json DESTINATION .)
