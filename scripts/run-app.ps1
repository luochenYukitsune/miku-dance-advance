# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param(
    [string]$CacheRoot,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$AppArguments = @()
)
$ErrorActionPreference = 'Stop'
$arguments = @('run', '--project', 'src/Mda.App', '-c', 'Release')
if ($CacheRoot) { $arguments += "-p:ModernCacheRoot=$([IO.Path]::GetFullPath($CacheRoot))/" }
if ($AppArguments.Count -gt 0) {
    $arguments += '--'
    $arguments += $AppArguments
}
& (Join-Path $PSScriptRoot 'dotnet.ps1') -DotNetArguments $arguments
