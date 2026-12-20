# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (![IO.Path]::IsPathFullyQualified($env:ModernCacheRoot)) { throw 'Missing dedicated cache' }
$dotnet = if ($env:MDA_DOTNET_EXE) { $env:MDA_DOTNET_EXE } else { (Get-Command dotnet -CommandType Application).Source }
$probe = Join-Path $env:ModernCacheRoot 'seek-cpu/SeekCpu.dll'
$invalid = @(& $dotnet $probe scrub extra 2>$null)
if ($LASTEXITCODE -ne 2 -or $invalid.Count) { throw 'Unexpected scrub usage' }
$lines = @(& $dotnet $probe scrub)
if ($LASTEXITCODE -or $lines.Count -ne 1) { throw 'Expected one scrub result' }
$result = $lines[0] | ConvertFrom-Json
if ($result.mode -cne 'scrub' -or $result.warmSteps -ne 120) { throw 'Unexpected scrub result' }

# Stage, source frame, root X, cumulative steps and binary32 Y for both bone and first vertex.
$common = @('start 90 90 120 C2D2E001', 'preview 15 15 120 41000000', 'reverse 42 42 120 41000000',
            'return 15 15 120 41000000', 'commit 15 15 120 C2D2E001')
foreach ($name in 'whole','split') {
    $expected = $common
    if ($name -eq 'split') { $expected += 'half 15.125 15 120 C2D2E001','step 15.25 15 121 C2D6A801' }
    $expected += 'advance 16 15 124 C2E23001'
    $arm = $result.$name
    if ($arm.rows.Count -ne $expected.Count -or ($arm.released.Step -join ',') -cne '120,120,124' -or
        ($arm.released.Dispose -join ',') -cne '1,1,1') { throw "$name lifetime" }
    for ($i = 0; $i -lt $expected.Count; $i++) {
        $row = $arm.rows[$i]
        $actual = "$($row.stage) $($row.frame) $($row.x) $($row.calls.Step) $($row.yBits)"
        if ($actual -cne $expected[$i] -or $row.vertexYBits -cne $row.yBits) { throw "$name row $i" }
    }
}
[ordered]@{ passed = 3; failed = 0; skipped = 0; cases = 'usage','whole','split' } | ConvertTo-Json -Compress
