# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
# Offline accounting only. The caller authenticates the endpoints and the two process handles.
param([Parameter(Mandatory)][object[]]$Windows)
$ErrorActionPreference = 'Stop'

function Require-Counters($row, $fields) {
    foreach ($key in $fields) {
        $v = $row.$key
        if (($v -isnot [long] -and $v -isnot [int]) -or $v -lt 0) { throw "Missing or invalid $key" }
    }
}

function Read-Usage($row) {
    Require-Counters $row @('pid','created','exited','kernel','user')
    if (!$row.pid -or !$row.created) { throw 'Missing process identity' }
    [decimal]$row.kernel + $row.user
}

function Get-Delta($a, $b) {
    $delta = (Read-Usage $b) - (Read-Usage $a)
    if ($a.pid -ne $b.pid -or $a.created -ne $b.created -or $a.exited -or $b.exited -or
        $b.kernel -lt $a.kernel -or $b.user -lt $a.user) { throw 'Discontinuous helper' }
    $delta
}

try {
    $fields = @('time','qpc','hz','processors','idle','kernel','user')
    $last = $null
    $ranges = @{}
    $maxSpanPoints = 10
    $withinSpan = $true
    $results = foreach ($w in $Windows) {
        $a, $b = $w.left, $w.right
        foreach ($p in $a, $b) {
            Require-Counters $p $fields
            if ($p.idle -gt $p.kernel -or $p.runner.pid -eq $p.receiver.pid -or
                $p.runner.created -gt $p.time -or $p.receiver.created -gt $p.time) { throw 'Invalid endpoint' }
        }
        # Adjacent intervals must reuse the exact same reading, including helper counters.
        if ($last -and (Get-Delta $last.runner $a.runner) -ne 0) { throw 'Runner gap' }
        if ($last -and ((Get-Delta $last.receiver $a.receiver) -ne 0 -or
            ($fields | Where-Object { $last.$_ -ne $a.$_ }))) { throw 'Window gap or overlap' }
        if ($a.processors -ne $b.processors -or $a.hz -ne $b.hz -or !$a.hz -or !$a.processors -or
            $b.qpc -le $a.qpc -or $b.time -le $a.time -or $b.idle -lt $a.idle -or
            $b.user -lt $a.user -or $b.kernel - $a.kernel -lt $b.idle - $a.idle) { throw 'Invalid clocks' }

        # Windows kernel includes idle. All CPU counters and FILETIMEs are in 100 ns units.
        $capacity = ([decimal]$b.kernel - $a.kernel) + ($b.user - $a.user)
        $elapsed = ($b.qpc - $a.qpc) / [double]$a.hz
        $expected = $elapsed * 1e7
        if ([math]::Abs($capacity / $a.processors / $expected - 1) -gt 0.02 -or
            [math]::Abs(($b.time - $a.time) / $expected - 1) -gt 0.02) { throw 'Inconsistent time bases' }
        $busy = $capacity - ($b.idle - $a.idle)
        $runner = Get-Delta $a.runner $b.runner
        $receiver = Get-Delta $a.receiver $b.receiver
        $driver = $child = 0
        if ($w.kind -isnot [string]) { throw 'Invalid class' }
        if ($w.kind -ceq 'run') {
            $driver = Read-Usage $w.driver
            $child = Read-Usage $w.child
            if ($w.driver.created -lt $a.time -or $w.driver.exited -gt $b.time -or
                $w.child.created -lt $w.driver.created -or $w.child.exited -gt $w.driver.exited -or
                $w.child.created -ge $w.child.exited -or $w.child.pid -eq $w.driver.pid -or
                $a.runner.pid -in $w.driver.pid,$w.child.pid -or $a.receiver.pid -in $w.driver.pid,$w.child.pid) {
                throw 'Ambiguous process lifetime'
            }
        } elseif ($w.kind -cne 'idle' -or $null -ne $w.driver -or $null -ne $w.child) { throw 'Unexpected work' }

        $other = $busy - $driver - $child - $runner - $receiver
        if ($other -lt 0) { throw 'CPU overdraw' }
        # Running and idle windows keep separate ranges. A later reading cannot cure a failed prefix.
        $pct = 100 * $other / $capacity
        if (!$ranges.ContainsKey($w.kind)) { $ranges[$w.kind] = @{low=$pct; high=$pct} }
        $range = $ranges[$w.kind]
        $range.low = [Math]::Min($range.low, $pct)
        $range.high = [Math]::Max($range.high, $pct)
        $span = $range.high - $range.low
        $withinSpan = $withinSpan -and $span -le $maxSpanPoints
        $last = $b
        [pscustomobject]@{
            state='accounted'; kind=$w.kind; elapsed=$elapsed; capacitySeconds=$capacity/1e7
            totalPct=100*$busy/$capacity; childSeconds=$child/1e7; driverSeconds=$driver/1e7
            runnerSeconds=$runner/1e7; receiverSeconds=$receiver/1e7; helperSeconds=($runner+$receiver)/1e7
            residualPct=$pct; spanPoints=$span; withinSpan=$withinSpan
        }
    }
    $results
} catch {
    [pscustomobject]@{state='unknown'; reason=$_.Exception.Message}
}
