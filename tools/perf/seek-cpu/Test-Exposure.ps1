# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
$ErrorActionPreference = 'Stop'
# Synthetic work only. Four equal processes with separate lifetimes and three fixed phases.
function New-Slot($n) {
    $origin = 1000000000L + $n*100000000L
    $points = foreach ($i in 0..3) {
        $q = $origin + 10000000L + 20000000L*$i
        @{next=60+$i*60; before=$q; after=$q+10; time=$q; kernel=$q*2; idle=$q; user=0
          processKernel=0; processUser=1000000L + 15000000L*$i}
    }
    $edges = foreach ($i in 0,1) {
        $q = $origin + 80000000L*$i
        @{time=$q; qpc=$q; hz=10000000; processors=2; kernel=2*$q; idle=$q; user=0
          runner=@{pid=1; created=10; exited=0; kernel=0; user=$i*100000}
          receiver=@{pid=2; created=20; exited=0; kernel=0; user=$i*100000}}
    }
    $token = ($n+1).ToString('X32')
    $child = @{pid=4; created=$origin+2; exited=$origin+79999998; kernel=0; user=47000000}
    @{index=$n;token=$token;ticks=@(3000)*240
      window=@{kind='run';left=$edges[0];right=$edges[1];child=$child
               driver=@{pid=3;created=$origin+1;exited=$origin+79999999;kernel=0;user=200000}}
      exposure=@{token=$token;pid=4;created=$origin+2;hz=10000000;processors=2;points=$points}}
}
$check = Join-Path $PSScriptRoot 'Measure-Exposure.ps1'
$passed = [Collections.Generic.List[string]]::new()
function Case($name,$expected,$mutate) {
    $rows = @(0..3 | ForEach-Object { New-Slot $_ })
    $x = $rows[1].exposure
    . $mutate
    $result = & $check -Slots $rows -Warmup 60 -PhaseRows 60 -Hz 10000000
    if ($result.state -cne $expected) { throw "$name got $($result.state) $($result.reason)" }
    $passed.Add($name)
}
Case 'equal bytes' consistent {}
Case 'partial' incomplete { $rows = @($rows[0]) }
Case 'past group' invalid { $x.token = $rows[0].token }
Case 'duplicate' invalid { $rows[1] = $rows[0] }
Case 'missing point' invalid { $x.points = $x.points[0..2] }
Case 'wrong phase' diagnostic { $x.points[1].next++ }
Case 'out of lifetime' diagnostic { $x.points[3].processUser = 48000000 }
Case 'clock skew' diagnostic { $x.points[2].after += 100001 }
Case 'time drift' diagnostic { $x.points[2].time += 410000 }
Case 'negative cpu' diagnostic { $x.points[1].processUser = 1 }
Case 'same envelope hot middle' diagnostic { $x.points[2].idle -= 5000000 }
Case 'same envelope outside' consistent { $rows[1].window.right.idle -= 5000000 }
Case 'assistant bound' diagnostic { $rows[1].window.driver.user = 4000000 }
Case 'same envelope changed CPU' noise { $x.points[2].processUser += 1400000 }
Case 'tail drift' noise { foreach ($j in 150..179) { $rows[1].ticks[$j] = 4400 } }
Case 'middle drift' noise { foreach ($j in 140..159) { $rows[1].ticks[$j] = 4400 } }
Case 'impossible prefix' noise { $rows=$rows[0..1]; $rows[0].ticks=@(3423)*240; $rows[1].ticks=@(4577)*240 }
Case 'different halves' noise { $rows[0].ticks=@(3400)*240; $rows[1].ticks=@(3400)*240 }
Case 'no headroom' noise { $rows[1].ticks=@(0)*240 }
Case 'prefix retained' consistent { $rows[1].ticks[0]=9000 }
# 0/3000/6000/9450 ms. Choosing the lower timestamps alone would report exactly 15%.
function New-WallSlot($last, $width) {
    $slot = New-Slot 0
    $w = $slot.window
    $w.right.qpc = $w.right.time = $w.left.time + 120000000L
    $w.right.kernel = 2*$w.right.time
    $w.right.idle = $w.right.time
    $w.driver.exited = $w.right.time-1
    $w.child.exited = $w.right.time-2
    $w.child.user = 72000000
    foreach ($i in 0..3) {
        $p = $slot.exposure.points[$i]
        $p.before = $p.time = $w.left.time + 10000000L + @(0,3000,6000,(6000+$last))[$i]*10000L
        $p.after = $p.before + $(if ($i -in 0,3) { $width*10000 } elseif ($width) { 10000 } else { 0 })
        $p.kernel = 2*$p.time
        $p.idle = $p.time
        $p.processUser = 1000000L + 23000000L*$i
    }
    $slot
}
Case 'envelope only' diagnostic { $rows[1].window.left.idle += 8000000; $rows[1].window.right.idle -= 9000000 }
Case 'excess duration' diagnostic { $rows[1].ticks[134] = 20100000 }
Case 'ambiguous wall' diagnostic { $rows = @(New-WallSlot 3450 8) }
Case 'equal wall' incomplete { $rows = @(New-WallSlot 3450 0) }
Case 'noisy wall' noise { $rows = @(New-WallSlot 3460 0) }
Case 'below wall' incomplete { $rows = @(New-WallSlot 3440 0) }
Case 'zero width at limit' incomplete { $rows = @(New-WallSlot 3450 0); $rows[0].ticks[1]=10L }
Case 'missing frequency' invalid { $x.Remove('hz') }
Case 'typed counter' diagnostic { $x.points[0].user = '0' }
Case 'same-class over budget' diagnostic { $rows[1].window.left.idle += 8000000; $rows[1].window.right.idle -= 8000001 }
Case 'same-class inclusive' consistent { $rows[1].window.left.idle += 8000000; $rows[1].window.right.idle -= 8000000 }
Case 'phase inclusive' consistent { $rows[1].window.driver.user = 3800000 }
Case 'phase one over' diagnostic { $rows[1].window.driver.user = 3800001 }
# Earlier fixtures exercise aggregate busy bounds. Here both system mode deltas also cover
# the corresponding process and helper counters, including warm-up and post-phase work.
Case 'mode feasible' consistent {
    foreach ($slot in $rows) {
        $edges = @($slot.window.left) + $slot.exposure.points + @($slot.window.right)
        foreach ($p in $edges) {
            $p.user = $p.time - $slot.window.left.time
            $p.kernel -= $p.user
        }
    }
}
Case 'warmup equality' consistent { $rows[1].window.left.idle -= 9000000 }
Case 'warmup deficit' diagnostic { $rows[1].window.left.idle -= 9000001 }
Case 'tail equality' consistent { $rows[1].window.right.idle += 9000000 }
Case 'tail deficit' diagnostic { $rows[1].window.right.idle += 9000001 }
Case 'idle before first point exceeds kernel' diagnostic {
    foreach ($p in @($x.points) + @($rows[1].window.right)) {
        $p.kernel -= 10000001
        $p.user += 10000001
    }
}
Case 'idle after last point exceeds kernel' diagnostic {
    $rows[1].window.right.kernel -= 10000001
    $rows[1].window.right.user = 10000001
}
Case 'idle in phase exceeds kernel' diagnostic {
    $x.points[2].kernel -= 20000001
    $x.points[2].user += 20000001
    $x.points[3].kernel -= 20000001
    $x.points[3].user += 20000001
    $rows[1].window.right.kernel -= 20000001
    $rows[1].window.right.user += 20000001
}
@{passed=$passed.Count;failed=0;skipped=0;cases=$passed} | ConvertTo-Json -Compress
