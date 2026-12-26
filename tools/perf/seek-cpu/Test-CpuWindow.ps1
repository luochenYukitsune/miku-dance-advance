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
    if ($result.Count -ne 1 -or $result.state -ne 'unknown' -or $null -ne $result.residualPct -or $null -ne $result.withinSpan) { throw $case }
}

# Percentages are residual, after removing both helpers and (for run windows) both processes.
function Assert-Span($name, $series, $expected) {
    $prev = Point 0
    $n = 0
    $inputs = foreach ($sample in $series) {
        $next = Point (++$n)
        $row = @{left=$prev; right=$next; kind=$sample.kind}
        $spent = 2000000
        if ($sample.kind -eq 'run') {
            $row.driver = Worker 3 ($prev.time+1) 1000000 ($next.time-1)
            $row.child = Worker 4 ($prev.time+2) 3000000 ($next.time-2)
            $spent += 4000000
        }
        $next.idle = $prev.idle + 40000000 - $spent - [long]($sample.pct * 400000)
        $row
        $prev = $next
    }
    $actual = @(& $measure -Windows $inputs)
    if ($actual.Count -ne $series.Count -or $actual[-1].withinSpan -isnot [bool] -or
        $actual[-1].withinSpan -ne $expected) { throw $name }
}
$lo = @{kind='idle';pct=15.50}
$hi = @{kind='idle';pct=23.87}
$run = @{kind='run';pct=42}
Assert-Span 'quiet pair' @($lo,$hi) $true
Assert-Span 'inclusive limit' @($lo,@{kind='idle';pct=25.5}) $true
Assert-Span 'over limit' @($lo,@{kind='idle';pct=25.5001}) $false
Assert-Span 'separate classes' @($lo,$run,$hi) $true
Assert-Span 'run spread' @($lo,$run,$hi,@{kind='run';pct=31.99}) $false
Assert-Span 'post run' @(@{kind='idle';pct=13.74},@{kind='idle';pct=6.44},$run,@{kind='idle';pct=24.87}) $false
Assert-Span 'full prefix' @($lo,$run,$hi,@{kind='run';pct=32.01},@{kind='idle';pct=26}) $false

# 37,500,000 ticks over two processors: the individual ratios are repeating decimals.
function Exact-Point($ticks, $busy) {
    @{time=100000000L+$ticks; qpc=$ticks; hz=10000000; processors=2
      kernel=2L*$ticks; user=0; idle=2L*$ticks-$busy
      runner=(Worker 1 10 0); receiver=(Worker 2 20 0)}
}
$edges = 0
foreach ($key in 'kernel','time') {
    $limit = if ($key -eq 'kernel') { 750000 } else { 375000 }
    foreach ($sign in -1,1) {
        foreach ($step in -1,0,1) {
            $w = @{kind='idle'; left=(Exact-Point 0 0); right=(Exact-Point 18750000 26406250)}
            $w.right[$key] += $sign*($limit+$step)
            $actual = & $measure -Windows @($w)
            $expected = if ($step -le 0) { 'accounted' } else { 'unknown' }
            if ($actual.state -cne $expected) { throw "$key $sign $step" }
            $edges++
        }
    }
}
foreach ($factor in 1,2,100000) {
    foreach ($reverse in $true,$false) {
        foreach ($offset in -1,0,1) {
            $lo = @{ticks=18750000L; busy=26406250L}
            $hi = @{ticks=18750000L*$factor; busy=30156250L*$factor+$offset}
            if ($reverse) { $lo,$hi = $hi,$lo }
            $middle = Exact-Point $lo.ticks $lo.busy
            $end = Exact-Point ($lo.ticks+$hi.ticks) ($lo.busy+$hi.busy)
            $actual = & $measure -Windows @(
                @{kind='idle'; left=(Exact-Point 0 0); right=$middle}
                @{kind='idle'; left=$middle; right=$end}
            )
            if ($actual.Count -ne 2 -or $actual[-1].withinSpan -ne ($offset -le 0) -or
                [math]::Sign($actual[-1].spanPoints-10) -ne $offset) { throw "ratio $factor $reverse $offset" }
            $edges++
        }
    }
}
# The same non-terminating percentages across two complete driver/child pairs.
$prev = Exact-Point 0 0
$running = foreach ($charge in 26406250,30156250) {
    $n = $prev.qpc + 18750000
    $next = Exact-Point $n (2*$prev.qpc - $prev.idle + $charge + 1250000)
    @{kind='run'; left=$prev; right=$next
      driver=(Worker 3 ($prev.time+1) 312500 ($next.time-1))
      child=(Worker 4 ($prev.time+2) 937500 ($next.time-2))}
    $prev = $next
}
$actual = & $measure -Windows $running
if ($actual.Count -ne 2 -or !$actual[-1].withinSpan -or $actual[-1].spanPoints -ne 10) { throw 'run limit' }

@{passed=9+$bad.Count+$edges; failed=0; skipped=0; rejected=@($bad.Keys)} | ConvertTo-Json -Compress
