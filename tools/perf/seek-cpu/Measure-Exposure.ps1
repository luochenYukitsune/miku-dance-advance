# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
# Offline. Caller verifies plan, receipts, hashes, all work rows, host and independently held lifetimes.
# Only "consistent" for a full block can proceed to the other gates.
param([Parameter(Mandatory)][object[]]$Slots, [Parameter(Mandatory)][int]$Warmup,
      [Parameter(Mandatory)][int]$PhaseRows, [Parameter(Mandatory)][long]$Hz)
$ErrorActionPreference = 'Stop'

function Median-Twice($values) {
    [array]$sorted = $values.Clone()
    [array]::Sort($sorted)
    [bigint]$sorted[($sorted.Count-1) -shr 1] + $sorted[$sorted.Count -shr 1]
}

function Test-Spread($values) {
    $sorted = @($values | Sort-Object)
    $sorted[0] -gt 0 -and 200 * ([bigint]$sorted[-1] - $sorted[0]) -le (Median-Twice $sorted) * 15
}

# Never select the most favourable instant inside the QPC reading bracket.
function Get-WallState($phases) {
    $lo = @($phases.short | Sort-Object)
    $hi = @($phases.long | Sort-Object)
    if (($hi[-1]-$lo[0])*200 -le (Median-Twice $lo)*15) { return 'consistent' }
    if (($lo[-1]-$hi[0])*200 -gt (Median-Twice $hi)*15) { return 'noise' }
    'diagnostic'
}

# GetSystemTimes includes idle in kernel. Check the aggregate child charge even
# outside the measured phases, without assuming synchronised kernel/user attribution.
function Assert-Balance($a, $b, [bigint]$childCpu) {
    $kernel = [bigint]$b.kernel - $a.kernel
    $idle = [bigint]$b.idle - $a.idle
    $user = [bigint]$b.user - $a.user
    if ($user -lt 0 -or $idle -lt 0 -or $kernel -lt $idle -or
        $childCpu -lt 0 -or $childCpu -gt $kernel - $idle + $user) { throw 'CPU balance' }
}

function Get-Phase($left, $right, $ticks, $cores, $budget) {
    $short = [bigint]$right.before - $left.after
    $long = [bigint]$right.after - $left.before
    $wall = [bigint]$right.time - $left.time
    $capacity = ([bigint]$right.kernel - $left.kernel) + ($right.user - $left.user)
    foreach ($pair in @(@($wall,1), @($capacity,$cores))) {
        $observed = $pair[0] * $Hz * 100
        if ($short -le 0 -or $observed -lt $long * 10000000 * 98 * $pair[1] -or
            $observed -gt $short * 10000000 * 102 * $pair[1]) { throw 'clock uncertainty' }
    }
    $cpu = ([bigint]$right.processKernel - $left.processKernel) + ($right.processUser - $left.processUser)
    $busy = $capacity - ($right.idle - $left.idle)
    Assert-Balance $left $right $cpu
    if (!$cpu) { throw 'Missing work' }
    $sum = [bigint]0
    foreach ($t in $ticks) {
        if (($t -isnot [int] -and $t -isnot [long]) -or $t -lt 0) { throw 'ticks' }
        $sum += $t
    }
    if ($sum -gt $short) { throw 'elapsed coverage' }
    $ticks = [long[]]$ticks
    # All auxiliary CPU might fall inside this phase or none of it. Never debit it three times.
    $upper = $busy - $cpu
    [pscustomobject]@{
        capacity=$capacity; lower=[bigint]::Max(0,$upper-$budget); upper=$upper
        cpu=$cpu; short=$short; long=$long; seekTwice=(Median-Twice $ticks); sum=$sum
    }
}

$summary = [Collections.Generic.List[object]]::new()
$tokens = [Collections.Generic.HashSet[string]]::new()
$state = 'invalid'
$noise = $false
try {
    if ($Slots.Count -notin 1..4 -or $PhaseRows -lt 60 -or $PhaseRows % 3 -or $Warmup -le 0 -or $Hz -le 0) {
        throw 'block shape'
    }
    $prior = 0
    $low = $high = $runLow = $runHigh = $null
    $ambiguous = $false
    foreach ($item in $Slots) {
        $run = $item.window
        $x = $item.exposure
        $child = $run.child
        if (($item.index -isnot [int] -and $item.index -isnot [long]) -or $item.index -ne $summary.Count -or
            $item.token -isnot [string] -or $item.token -cnotmatch '^[A-F0-9]{32}$' -or
            !$tokens.Add($item.token) -or $item.token -cne $x.token -or $x.created -ne $child.created -or
            $x.pid -ne $child.pid -or $run.kind -cne 'run' -or $run.left.time -lt $prior -or
            $x.points.Count -ne 4 -or $item.ticks.Count -ne $Warmup+3L*$PhaseRows -or
            ($summary.Count -and ($x.processors -ne $Slots[0].exposure.processors -or $run.left.qpc -lt $lastQpc))) { throw 'identity or shape' }
        foreach ($key in 'pid','created','hz','processors') {
            if (($x.$key -isnot [int] -and $x.$key -isnot [long]) -or $x.$key -le 0) { throw "missing $key" }
        }
        $prior = $run.right.time
        $lastQpc = $run.right.qpc
        $state = 'diagnostic'
        $account = & "$PSScriptRoot/Measure-CpuWindow.ps1" -Windows @($run)
        if ($account.state -cne 'accounted' -or $x.processors -ne $run.left.processors -or
            $x.hz -ne $Hz -or $run.left.hz -ne $Hz) { throw 'envelope' }
        $budget = [bigint]$run.driver.kernel + $run.driver.user
        foreach ($actor in 'runner','receiver') {
            foreach ($key in 'user','kernel') { $budget += $run.right.$actor.$key - $run.left.$actor.$key }
        }
        $capacity = ([bigint]$run.right.kernel-$run.left.kernel) + ($run.right.user-$run.left.user)
        $other = $capacity - ($run.right.idle-$run.left.idle) - $budget - $child.user - $child.kernel
        $ratio = @{n=$other; d=$capacity}
        if (!$runLow -or $other*$runLow.d -lt $runLow.n*$capacity) { $runLow = $ratio }
        if (!$runHigh -or $other*$runHigh.d -gt $runHigh.n*$capacity) { $runHigh = $ratio }
        $phases = foreach ($i in 0..3) {
            $p = $x.points[$i]
            foreach ($field in 'next','before','after','time','kernel','user','idle','processKernel','processUser') {
                $v = $p.$field
                if (($v -isnot [long] -and $v -isnot [int]) -or $v -lt 0 -or
                    ($i -gt 0 -and $v -lt $previous.$field)) { throw "counter $field" }
            }
            if ($p.idle -gt $p.kernel -or $p.next -ne $Warmup+$i*$PhaseRows -or
                $p.time -lt $child.created -or $p.time -gt $child.exited -or
                $p.before -lt $run.left.qpc -or $p.after -gt $run.right.qpc -or $p.before -gt $p.after -or
                ([bigint]$p.after-$p.before)*100 -gt $Hz -or
                $p.processKernel -gt $child.kernel -or $p.processUser -gt $child.user) { throw 'nesting' }
            foreach ($field in 'kernel','user','idle') {
                if ($p.$field -lt $run.left.$field -or $p.$field -gt $run.right.$field) { throw 'system nesting' }
            }
            if ($i) {
                $ticks = $item.ticks[$previous.next..($p.next-1)]
                $phase = Get-Phase $previous $p $ticks $x.processors $budget
                if (!$low -or $phase.lower*$low.capacity -lt $low.lower*$phase.capacity) { $low = $phase }
                if (!$high -or $phase.upper*$high.capacity -gt $high.upper*$phase.capacity) { $high = $phase }
                if ($i -eq 2) { $main = [long[]]$ticks }
                $phase
            }
            $previous = $p
        }
        $first = $x.points[0]
        $last = $x.points[-1]
        Assert-Balance $run.left $first ([bigint]$first.processKernel + $first.processUser)
        Assert-Balance $last $run.right ([bigint]$child.kernel - $last.processKernel + $child.user - $last.processUser)
        $summary.Add([pscustomobject]@{phases=$phases; main=$phases[1]})
        $state = 'invalid'
        switch (Get-WallState $phases) {
            'noise' { $noise = $true }
            'diagnostic' { $ambiguous = $true }
        }
        $third = [int]($PhaseRows/3)
        $parts = foreach ($start in 0,$third,($third*2)) { Median-Twice $main[$start..($start+$third-1)] }
        $change = [bigint]::Abs((Median-Twice $main[0..29]) - (Median-Twice $main[-30..-1]))
        $spread = @($parts | Sort-Object)
        if ($change*100 -gt $phases[1].seekTwice*15 -or
            ($spread[-1]-$spread[0])*100 -gt $phases[1].seekTwice*15) { $noise = $true }
        foreach ($key in 'seekTwice','cpu') {
            if (!(Test-Spread $phases.$key)) { $noise = $true }
        }
    }
    $state = 'diagnostic'
    if (($high.upper*$low.capacity - $low.lower*$high.capacity)*100 -gt $low.capacity*$high.capacity*10) {
        throw 'phase exposure'
    }
    if (($runHigh.n*$runLow.d - $runLow.n*$runHigh.d)*100 -gt $runHigh.d*$runLow.d*10) {
        throw 'envelope exposure'
    }
    $wallState = if ($Slots.Count -eq 4) { Get-WallState $summary.main }
    if ($ambiguous -or $wallState -eq 'diagnostic') { throw 'indeterminate wall spread' }
    $state = 'noise'
    if ($wallState -eq 'noise') { throw 'process wall spread' }
    $mainValues = @($summary.main.seekTwice)
    $order = @($mainValues | Sort-Object)
    if ($noise -or $order[0] -le 0 -or ($order[-1]-$order[0])*100 -gt $order[-1]*15) { throw 'unstable prefix' }
    if ($Slots.Count -eq 4) {
        foreach ($key in 'seekTwice','cpu') {
            if (!(Test-Spread $summary.main.$key)) { throw "process spread $key" }
        }
        $difference = [bigint]::Abs($mainValues[0]+$mainValues[1]-$mainValues[2]-$mainValues[3])
        if ($difference*100 -gt (Median-Twice $mainValues)*10) { throw 'process halves' }
        $state = 'consistent'
    } else { $state = 'incomplete' }
    [pscustomobject]@{state=$state; slots=$summary}
} catch {
    [pscustomobject]@{state=$state; reason=$_.Exception.Message; slots=$summary}
}
