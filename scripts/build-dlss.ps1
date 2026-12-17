# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param(
    [Parameter(Mandatory=$true)][string]$SdkDirectory,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$Compiler = 'cl.exe'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'upscaling-manifest.ps1')
$sdk = [IO.Path]::GetFullPath($SdkDirectory)
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (-not (Test-Path -LiteralPath (Join-Path $sdk 'nvsdk_ngx_d.lib'))) { throw 'Pinned NVIDIA NGX SDK headers and nvsdk_ngx_d.lib are required. See bridge-manifest.json in the optional SDK cache.' }
if (-not (Get-Command $Compiler -ErrorAction SilentlyContinue)) { throw 'Run from a Visual Studio x64 native-tools environment, or supply its cl.exe and matching INCLUDE/LIB environment. NGX uses the Microsoft C++ runtime ABI.' }
[void][IO.Directory]::CreateDirectory($output)
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../native/Mmd.Modern.Dlss/mmd_dlss.cpp'))
$library = Join-Path $sdk 'nvsdk_ngx_d.lib'
$dll = Join-Path $output 'mmd_dlss.dll'
$arguments = @(Get-DlssArguments $sdk $source $output)
& $Compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "DLSS bridge compiler failed: $LASTEXITCODE" }
$manifest = New-DlssBuildRecord $dll $Compiler
if ((Get-FileHash -LiteralPath $library -Algorithm SHA256).Hash -ine $manifest.sdkLibrarySha256) {
    throw 'DLSS SDK library does not match the pinned hash.'
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $output 'build-manifest.json')
