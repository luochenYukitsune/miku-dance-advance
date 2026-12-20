# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$measure = Join-Path $PSScriptRoot 'Measure-CpuWindow.ps1'
function Worker($id, $birth, $ticks, $end = 0) {
    @{pid=$id; created=$birth; kernel=0; user=$ticks; exited=$end}
}
function Point($n) {
    @{time=100000000 + $n*10000000; qpc=$n*10000000; hz=10000000; processors=4
      kernel=36000000*$n; user=4000000*$n; idle=20000000*$n
      runner=(Worker 1 10 ($n*1000000)); receiver=(Worker 2 20 ($n*1000000))}
}
function Example {
    $a = Point 0
    $b = Point 1
    $c = Point 2
    $b.idle = 34000000
    $c.idle = 54000000
    @(@{kind='idle'; left=$a; right=$b},
      @{kind='run'; left=$b; right=$c; driver=(Worker 3 110100000 2000000 119900000)
        child=(Worker 4 110200000 12000000 119800000)})
}
$out = & $measure -Windows (Example)
if ($out.Count -ne 2 -or $out[0].totalPct -ne 15 -or $out[1].totalPct -ne 50 -or
    $out[1].childSeconds -ne 1.2 -or $out[1].driverSeconds -ne 0.2 -or
    $out[1].helperSeconds -ne 0.2 -or $out[0].residualPct -ne 10 -or $out[1].residualPct -ne 10) {
    throw 'Wrong accounting'
}
$bad = [ordered]@{
    'duplicate child' = { $w[1].child = $w[1].driver }
    'duplicate helper' = { $w[0].left.runner = $w[0].left.receiver }
    'missing value' = { $w[1].child.Remove('kernel') }
    'wrong generation' = { $w[1].right.runner.created++ }
    'outside window' = { $w[1].driver.created = 99999999 }
    'overlap' = { $w += $w[1] }
    'decreasing helper' = { $w[1].right.runner.user = 0 }
    'negative residual' = { $w[1].child.user = 19000000 }
    'wrong capacity' = { $w[1].right.qpc += 10000000 }
    'missing child' = { $w[1].Remove('child') }
    'work during idle' = { $w[1].kind = 'idle' }
    'processor change' = { $w[1].right.processors = 3 }
}
foreach ($case in $bad.Keys) {
    $w = Example
    . $bad[$case]
    $result = & $measure -Windows $w
    if ($result.Count -ne 1 -or $result.state -ne 'unknown' -or $null -ne $result.residualPct) { throw $case }
}
@{passed=1+$bad.Count; failed=0; skipped=0; rejected=@($bad.Keys)} | ConvertTo-Json -Compress
