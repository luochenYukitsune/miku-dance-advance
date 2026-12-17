# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
# Exercise the public command with real check rows and synthetic durations only.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$dotnet = if ($env:MDA_DOTNET_EXE) { $env:MDA_DOTNET_EXE } else { (Get-Command dotnet -CommandType Application).Source }
$probe = Join-Path $env:ModernCacheRoot 'seek-cpu/SeekCpu.dll'
$check = & $dotnet $probe check
if ($LASTEXITCODE -ne 0) { throw 'Cannot prepare check fixture.' }
$passed = [Collections.Generic.List[string]]::new()

function New-Records([string]$route, [long[]]$ticks) {
    $header = $check | ConvertFrom-Json
    $header.mode = 'sample'
    $header.samples = $ticks.Length
    $header
    $poses = ($header.checks | Where-Object { $_.route -eq $route -and !$_.traced }).rows
    for ($i = 0; $i -lt $ticks.Length; $i++) {
        $sample = @{ stage = 'sample'; seekTicks = $ticks[$i] }
        if ($route -eq 'single') { $sample.stabilizeTicks = @(6, 0, 4, 2, 8)[$i] }
        $rows = $poses[0..($poses.Length-2)] + @($sample, $poses[-1])
        @{ i = $i; frequency = 2000; run = @{ route = $route; traced = $false; rows = $rows } }
    }
}

function Invoke-ReportCase($name, $records, $expected, $route = 'single', $n = 5, $hz = 2000, $status = 0) {
    $lines = foreach ($record in $records) {
        if ($record -is [string]) { $record } else { $record | ConvertTo-Json -Compress -Depth 12 }
    }
    $output = @($lines | & $dotnet $probe report $route $n $hz $status 2>$null)
    if ($LASTEXITCODE -ne $expected -or $output.Count -ne [int]($expected -eq 0)) {
        throw "$name expected exit $expected, got $LASTEXITCODE with $($output.Count) stdout lines"
    }
    if (!$expected) {
        $result = $output[0] | ConvertFrom-Json
        if ($result.header.checks.Count -ne 4 -or $result.header.samples -ne $n -or
            $result.route -cne $route -or $result.count -ne $n -or $result.frequency -ne $hz -or
            $result.percentile -cne 'Hyndman-Fan type 7' -or $result.series.Count -ne (1 + [int]($route -eq 'single'))) {
            throw "$name report metadata"
        }
        $result
    }
    $passed.Add($name)
}

function Assert-Series($series, $stage, $raw, $mean, $max, $p50, $p95, $p99) {
    if ($series.stage -cne $stage -or $series.count -ne $raw.Length -or
        ($series.ticks -join ',') -cne ($raw -join ',') -or $series.meanMs -ne $mean -or
        $series.maxMs -ne $max -or $series.p50Ms -ne $p50 -or $series.p95Ms -ne $p95 -or $series.p99Ms -ne $p99) {
        throw "$stage unexpected statistics: $($series | ConvertTo-Json -Compress)"
    }
}

# At 2000 Hz these sort to [1,2,3,5,9] ms. The slowest value comes first.
$ticks = @(18, 2, 6, 4, 10)
foreach ($route in 'project', 'single') {
    $result = Invoke-ReportCase $route (New-Records $route $ticks) 0 $route
    Assert-Series $result.series[0] "$route.seek" $ticks 4 9 3 8.2 8.84
    if ($route -eq 'single') { Assert-Series $result.series[1] 'single.stabilize' @(6,0,4,2,8) 2 4 2 3.8 3.96 }
}
$one = Invoke-ReportCase 'singleton' (New-Records project @(0)) 0 project 1
Assert-Series $one.series[0] 'project.seek' @(0) 0 0 0 0 0

$valid = New-Records single $ticks
Invoke-ReportCase 'exit-after-last' $valid 1 -status 1
Invoke-ReportCase 'exit-before-first' @() 1 -status -1
Invoke-ReportCase 'wrong-count' $valid 1 -n 4
Invoke-ReportCase 'wrong-route' $valid 1 -route project
Invoke-ReportCase 'wrong-frequency' $valid 1 -hz 1000
Invoke-ReportCase 'invalid-route' $valid 2 -route other
Invoke-ReportCase 'invalid-count' $valid 2 -n 0
Invoke-ReportCase 'invalid-frequency' $valid 2 -hz 0
Invoke-ReportCase 'invalid-status' $valid 2 -status bad
Invoke-ReportCase 'empty-success' @() 1
Invoke-ReportCase 'no-header' $valid[1..5] 1
Invoke-ReportCase 'missing-middle' $valid[0,1,3,4,5] 1
Invoke-ReportCase 'missing-tail' $valid[0..4] 1
Invoke-ReportCase 'truncated-json' ($valid[0..4] + '{') 1
Invoke-ReportCase 'duplicate' $valid[0,1,1,3,4,5] 1
Invoke-ReportCase 'out-of-order' $valid[0,2,1,3,4,5] 1
Invoke-ReportCase 'extra-record' ($valid + $valid[-1]) 1
Invoke-ReportCase 'duplicate-key' ($valid[0..4] + (($valid[-1] | ConvertTo-Json -Compress -Depth 12) -replace '^\{','{"i":4,')) 1
$mutations = [ordered]@{
    'header-count' = { $r[0].samples = 4 }
    'last-index' = { $r[5].i = 5 }
    'missing-seek' = { $r[2].run.rows[-2].Remove('seekTicks') }
    'missing-frequency' = { $r[3].Remove('frequency') }
    'not-sample' = { $r[0].mode = 'check' }
    'missing-check' = { $r[0].checks = $r[0].checks[0..2] }
    'failed-check' = { $r[0].checks[1].rows[2].releaseFrame = 90 }
    'frequency-change' = { $r[4].frequency = 1000 }
    'mixed-route' = { $r[2].run.route = 'project' }
    'traced' = { $r[2].run.traced = $true }
    'failed-pose' = { $r[3].run.rows[-1] = @{ stage = 'advance'; x = 16 } }
    'missing-warm' = { $r[1].run.rows[-2].Remove('stabilizeTicks') }
    'negative-ticks' = { $r[1].run.rows[-2].seekTicks = -1 }
    'fractional-ticks' = { $r[5].run.rows[-2].stabilizeTicks = 1.5 }
    'wrong-stage' = { $r[1].run.rows[-2].stage = 'seek' }
    'missing-row' = { $r[1].run.rows = $r[1].run.rows[0..3] }
}
foreach ($name in $mutations.Keys) {
    $r = New-Records single $ticks
    & $mutations[$name]
    Invoke-ReportCase $name $r 1
}
$project = New-Records project $ticks
$project[3].run.rows[-2].stabilizeTicks = 0
Invoke-ReportCase 'project-with-warm' $project 1 project
[ordered]@{ passed = $passed.Count; failed = 0; skipped = 0; cases = $passed } | ConvertTo-Json -Compress
exit 0
