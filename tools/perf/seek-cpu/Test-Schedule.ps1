# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
# Real check and offline records only. Never invoke a sampler or inspect machine load.
param([switch]$WithSlotPreview)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$dotnet = if ($env:MDA_DOTNET_EXE) { $env:MDA_DOTNET_EXE } else { (Get-Command dotnet -CommandType Application).Source }
if (!$env:ModernCacheRoot -or ![IO.Path]::IsPathFullyQualified($env:ModernCacheRoot)) {
    throw 'Set ModernCacheRoot to an absolute, dedicated build cache first.'
}
$probe = Join-Path $env:ModernCacheRoot 'seek-cpu/SeekCpu.dll'
$dir = Join-Path $env:ModernCacheRoot ("schedule-test-" + [guid]::NewGuid().ToString('N'))
[void](New-Item -Path $dir -ItemType Directory)
$logs = $dir
$check = & $dotnet $probe check
if ($LASTEXITCODE) { throw 'Cannot prepare check fixture.' }
$passed = [Collections.Generic.List[string]]::new()

function Write-Records($name, $records) {
    $path = Join-Path $dir $name
    $records | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 16 -Compress } |
        Set-Content -LiteralPath $path -Encoding utf8
    (Get-FileHash -LiteralPath $path).Hash
}

function Invoke-Case($name, $expected, $arguments, $tool = $probe) {
    $lines = @(& $dotnet $tool @arguments 2> "$logs/$name.stderr")
    if ($LASTEXITCODE -ne $expected -or $lines.Count -ne [int]($expected -eq 0)) {
        throw "$name expected exit $expected, got $LASTEXITCODE and $($lines.Count) lines"
    }
    $passed.Add($name)
    if (!$expected) { $lines[0] | ConvertFrom-Json }
}

$plan = @{ cell = 'C' * 64; reference = 'D' * 64; a = 'A' * 64; b = 'B' * 64; thermal = 'process-hot'
           route = 'single'; stage = 'single.stabilize'; metric = 'p50Ms'; count = 1; hz = 2000; aa = 1; abba = 2 }
Invoke-Case 'usage' 2 @('audit', $dir)
foreach ($bad in @(@{ thermal = 'cold' }, @{ stage = 'project.seek' }, @{ metric = 'combined' },
                   @{ count = '1' }, @{ hz = 0 }, @{ b = $plan.a }, @{ aa = 0 }, @{ abba = -1 })) {
    $copy = $plan.Clone()
    foreach ($key in $bad.Keys) { $copy[$key] = $bad[$key] }
    $null = Write-Records 'plan.json' $copy
    Invoke-Case "bad-$key" 1 @('plan', $dir)
}

$digest = Write-Records 'plan.json' $plan
$schedule = Invoke-Case 'order' 0 @('plan', $dir)
if ($schedule.plan -cne $digest -or ($schedule.sampleArgs -join ' ') -cne 'sample single 1' -or
    ($schedule.slots.slotId -join ',') -cne (('A1,B1,B2,A2,' * 3).TrimEnd(',')) -or
    (($schedule.slots | ForEach-Object { $_.image[0] }) -join '') -cne 'AAAAABBAABBA') { throw 'Schedule' }

$header = $check | ConvertFrom-Json
$header.mode = 'sample'
$header.samples = 1
$poses = ($header.checks | Where-Object { $_.route -eq 'single' -and !$_.traced }).rows
$ticks = @(0, 2, 0, 2, 10, 8, 6, 12, 2, 4, 6, 8)
$batch = 'F' * 32
$events = [Collections.Generic.List[object]]::new()
$entries = foreach ($i in 0..11) {
    $token = ($i + 1).ToString('X32')
    $events.Add(@{ batch = $batch; plan = $digest; observed = $schedule.slots[$i]; token = $token })
    $timing = @{ stage = 'sample'; seekTicks = 80; stabilizeTicks = $ticks[$i] }
    $rows = $poses[0..($poses.Length - 2)] + @($timing, $poses[-1])
    $sample = @{ i = 0; frequency = 2000; run = @{ route = 'single'; traced = $false; rows = $rows } }
    $raw = Write-Records "$token.jsonl" @($header, $sample)
    $events.Add(@{ batch = $batch; token = $token; stdout = $raw; exit = 0 })
    @{ observed = $schedule.slots[$i]; plan = $digest; token = $token; exit = 0
       raw = $raw
       thermal = $plan.thermal; reference = $plan.reference; before = 'quiet'; after = 'quiet'
       exclusive = $true; drained = $true; state = 'clean' }
}
$aa = Write-Records 'aa.jsonl' $entries[0..3]
$abba = Write-Records 'abba.jsonl' $entries[4..11]
$cmd = @('audit', $dir, $digest, $aa)
$calibration = Invoke-Case 'calibration' 0 $cmd
$full = Invoke-Case 'full' 0 ($cmd + $abba)
if ($calibration.phase -cne 'AA' -or $calibration.blocks.Count -ne 1 -or $calibration.blocks[0].d -ne 0 -or
    $full.phase -cne 'AA+ABBA' -or $full.blocks.Count -ne 3 -or $full.blocks[1].first -ne -1 -or
    $full.blocks[1].second -ne -3 -or $full.blocks[1].d -ne -2 -or $full.blocks[2].first -ne 1 -or
    $full.blocks[2].second -ne -1 -or $full.blocks[2].d -ne 0) { throw 'Block arithmetic' }

# Freeze the simulated observer's stream independently of subsequent receipt mix-ups.
Invoke-Case 'missing-witness' 1 @('audit-witness', $dir, $digest, $batch, $aa, $aa)
$wa = Write-Records 'aa.witness.jsonl' $events[0..7]
$wb = Write-Records 'abba.witness.jsonl' $events[8..23]
$strict = @('audit-witness', $dir, $digest, $batch, $aa, $wa)
$series = $strict + @($abba, $wb)
$one = Invoke-Case 'witness-aa' 0 $strict
$both = Invoke-Case 'witness-series' 0 $series
if ($one.report.phase -cne 'AA' -or $one.aaWitness -cne $wa -or $null -ne $one.abbaWitness -or
    $both.batch -cne $batch -or $both.aa -cne $aa -or $both.aaWitness -cne $wa -or
    $both.abba -cne $abba -or $both.abbaWitness -cne $wb -or
    ($both.report | ConvertTo-Json -Depth 10) -cne ($full | ConvertTo-Json -Depth 10) -or
    $entries[0].raw -cne $entries[2].raw) { throw 'Witness report or identical-byte control' }

Invoke-Case 'incomplete-arguments' 2 ($strict + $abba)
Invoke-Case 'wrong-batch' 1 @('audit-witness', $dir, $digest, ('E' * 32), $aa, $wa)
Invoke-Case 'wrong-witness-seal' 1 ($strict + @($abba, $abba))

# Each receipt has its actual hash. The original witness must catch all three changes.
function Test-Reassignment($name, $from, $to, [switch]$MoveToken) {
    $changed = $entries[4..11] | ForEach-Object { $_.Clone() }
    foreach ($i in 0..($from.Count - 1)) {
        $source = $entries[$from[$i]]
        $dest = $changed[$to[$i] - 4]
        if ($MoveToken) { $dest.token = $source.token }
        else { Copy-Item "$dir/$($source.token).saved" "$dir/$($dest.token).jsonl" }
        $dest.raw = $source.raw
    }
    $seal = Write-Records 'abba.jsonl' $changed
    Invoke-Case $name 1 ($strict + @($seal, $wb))
}
foreach ($i in 0,4,5) { Copy-Item "$dir/$($entries[$i].token).jsonl" "$dir/$($entries[$i].token).saved" }
Test-Reassignment 'swap-pairs' @(4,5) @(5,4) -MoveToken
Test-Reassignment 'swap-files' @(4,5) @(5,4)
Copy-Item "$dir/$($entries[4].token).saved" "$dir/$($entries[4].token).jsonl"
Test-Reassignment 'reuse-aa-file' @(0) @(5)
foreach ($i in 4,5) { Copy-Item "$dir/$($entries[$i].token).saved" "$dir/$($entries[$i].token).jsonl" }
$null = Write-Records 'abba.jsonl' $entries[4..11]

function Test-Events($name, $rows) {
    $seal = Write-Records 'abba.witness.jsonl' $rows
    Invoke-Case $name 1 ($strict + @($abba, $seal))
}
Test-Events 'missing-exit' $events[8..22]
Test-Events 'extra-pair' $events[8..23 + 22..23]
Test-Events 'duplicate-pair' $events[8..21 + 20..21]
Test-Events 'reordered' $events[10..11 + 8..9 + 12..23]
$wrongImage = $schedule.slots[11].PSObject.Copy()
$wrongImage.image = $plan.b
foreach ($key in 'batch','plan','observed','token','stdout','exit') {
    $bad = $events[8..23]
    $pos = if ($key -in 'plan','observed') { 14 } else { 15 }
    $bad[$pos] = $bad[$pos].Clone()
    $bad[$pos][$key] = @{ batch = 'E' * 32; plan = $aa; observed = $wrongImage
                         token = $entries[10].token; stdout = $aa; exit = 7 }[$key]
    Test-Events "witness-$key" $bad
}
$null = Write-Records 'abba.witness.jsonl' $events[8..23]
$null = Invoke-Case 'restored-series' 0 $series

Invoke-Case 'wrong-plan' 1 @('audit', $dir, $aa, $aa)
Invoke-Case 'wrong-seal' 1 ($cmd + $aa)
foreach ($key in 'exclusive','drained','before','after','state','exit','reference','thermal','token','raw') {
    $bad = $entries[4..11]
    $bad[0] = $bad[0].Clone()
    $bad[0][$key] = @{ exclusive = $false; drained = $false; before = 'unknown'; after = 'busy'
                       state = 'pending'; exit = 1; reference = $plan.a; thermal = 'disk-hot'
                       token = $entries[0].token; raw = $entries[1].raw }[$key]
    Invoke-Case "reject-$key" 1 ($cmd + (Write-Records 'abba.jsonl' $bad))
}
Invoke-Case 'missing' 1 ($cmd + (Write-Records 'abba.jsonl' $entries[4..10]))
Invoke-Case 'extra' 1 ($cmd + (Write-Records 'abba.jsonl' $entries[4..11 + 11]))
Invoke-Case 'order-swap' 1 ($cmd + (Write-Records 'abba.jsonl' $entries[5,4,6,7,8,9,10,11]))
$null = Write-Records 'abba.jsonl' $entries[4..11]
$entries[1].observed.image = $plan.b
Invoke-Case 'candidate-in-aa' 1 @('audit', $dir, $digest, (Write-Records 'aa.jsonl' $entries[0..3]))
$entries[1].observed.image = $plan.a
$null = Write-Records 'aa.jsonl' $entries[0..3]

# Refresh both seals: reject the content itself, even in the last process.
$header.processors++
$entries[11].raw = Write-Records "$token.jsonl" @($header, $sample)
Invoke-Case 'host-drift' 1 ($cmd + (Write-Records 'abba.jsonl' $entries[4..11]))
$header.processors--
$sample.run.rows[-1] = @{ stage = 'advance'; x = 16 }
$entries[11].raw = Write-Records "$token.jsonl" @($header, $sample)
Invoke-Case 'wrong-pose' 1 ($cmd + (Write-Records 'abba.jsonl' $entries[4..11]))

if ($WithSlotPreview) {
    $driver = Join-Path $env:ModernCacheRoot 'check-witness/CheckWitness.dll'
    $inventory = Invoke-Case 'inventory' 0 @('slot-image') $driver
    if ($inventory.files.images.Count -ne 12 -or $inventory.files.config.path -cne
        [IO.Path]::ChangeExtension($probe, '.runtimeconfig.json')) { throw 'Inventory' }

    # Isolate synthetic authorizations from both the audit fixtures and any real batch.
    $dir = (New-Item -Path "$dir/preview" -ItemType Directory).FullName
    $plan.a = $inventory.image
    $digest = Write-Records 'plan.json' $plan
    $sequence = Invoke-Case 'preview-order' 0 @('plan', $dir)
    $preview = @('preview-slot', $dir, $batch, $digest)
    $permit = @{ purpose = 'preview-slot'; batch = $batch; plan = $digest; slot = $sequence.slots[0]
                 inventory = $inventory.inventory; reference = $plan.reference; before = 'quiet'
                 exclusive = $true; drained = $true; previous = $null; aaDecision = $null }
    function Test-Preview($case, $index, $approval, $rc = 1) {
        $pin = Write-Records "$index.approval.json" $approval
        $result = Invoke-Case $case $rc ($preview + @($index, $pin)) $driver
        if (!$rc -and ($result.preview -ne $true -or $result.slot.index -ne $index -or
            ($result.command -join '|') -cne "$probe|sample|single|1" -or
            ($result.PSObject.Properties.Name -join ',') -cne 'preview,slot,command')) { throw $case }
    }

    Invoke-Case 'no-explicit-flag' 2 @('capture-slot', $dir, $batch, $digest, 0, $digest) $driver
    Invoke-Case 'preview-missing' 1 ($preview + @(0, $digest)) $driver
    Test-Preview 'preview-first' 0 $permit 0
    Invoke-Case 'preview-wrong-pin' 1 ($preview + @(0, $digest)) $driver
    foreach ($key in 'purpose','batch','plan','slot','inventory','reference','before','exclusive','drained','previous','aaDecision') {
        $bad = $permit.Clone()
        $bad[$key] = @{ purpose = 'capture-slot'; batch = 'E' * 32; plan = $wa; slot = $sequence.slots[1]
                       inventory = $wb; reference = $digest; before = 'unknown'; exclusive = $false
                       drained = $false; previous = $wa; aaDecision = $aa }[$key]
        Test-Preview "preview-$key" 0 $bad
    }
    if (@(Get-ChildItem -LiteralPath $dir -Force).Count -ne 2) { throw 'Preview wrote files' }

    $permit.slot = $sequence.slots[1]
    Test-Preview 'no-predecessor' 1 $permit
    $event = @{ batch = $batch; plan = $digest; observed = $sequence.slots[0]; token = $entries[0].token }
    $end = $events[1].Clone()
    $prior = @{ launch = $event; pid = 1; args = @($probe) + $sequence.sampleArgs; approval = $digest
                aaDecision = $null; end = $end; stderr = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]@()))
                witness = Write-Records 'aa.witness.jsonl' @($event, $end) }
    $permit.previous = Write-Records '0.process.json' $prior
    Test-Preview 'preview-next' 1 $permit 0
    $null = Write-Records 'aa.witness.jsonl' @($event)
    Test-Preview 'preview-truncated' 1 $permit
    $end.exit = 1
    $prior.witness = Write-Records 'aa.witness.jsonl' @($event, $end)
    $permit.previous = Write-Records '0.process.json' $prior
    Test-Preview 'preview-failed' 1 $permit
    $permit.slot = $sequence.slots[4]
    $prefix = foreach ($j in 0..3) {
        @{ batch = $batch; plan = $digest; observed = $sequence.slots[$j]; token = $entries[$j].token }
        $events[2 * $j + 1]
    }
    $prior.launch = $prefix[6]
    $prior.end = $prefix[7]
    $prior.witness = Write-Records 'aa.witness.jsonl' $prefix
    $permit.previous = Write-Records '3.process.json' $prior
    Test-Preview 'preview-uncalibrated' 4 $permit
    $permit.aaDecision = $aa
    Test-Preview 'preview-transition' 4 $permit 0
    $null = Write-Records 'aa.witness.jsonl' $prefix[0..6]
    Test-Preview 'preview-changed-aa' 4 $permit
    $permit.slot = $sequence.slots[5]
    Test-Preview 'preview-wrong-image' 5 $permit
    if ((Get-Content "$logs/preview-wrong-image.stderr" -Raw).Trim() -cne 'Wrong image or inventory.') { throw 'Image gate' }
}

# A-only is a distinct, witnessed plan. Warm-up rows must pass the same checks.
$dir = (New-Item -Path "$logs/calibration" -ItemType Directory).FullName
$only = $plan.Clone()
$only.b = $null
$only.abba = 0
$only.count = 3
$only.warmup = 1
$only.route = 'project'
$only.stage = 'project.seek'
foreach ($key in 'warmup','abba','b') {
    $bad = $only.Clone()
    $bad[$key] = @{ warmup = 3; abba = 1; b = $plan.b }[$key]
    $null = Write-Records 'plan.json' $bad
    Invoke-Case "only-reject-$key" 1 @('plan',$dir)
}
$pin = Write-Records 'plan.json' $only
$order = Invoke-Case 'only-plan' 0 @('plan',$dir)
if ($order.plan -cne $pin -or ($order.slots.slotId -join ',') -cne 'A1,A2,A3,A4' -or
    @($order.slots | Where-Object { $_.image -cne $only.a -or $_.kind -cne 'AA' }).Count) { throw 'A-only order' }
$header.samples = 3
$pose = ($header.checks | Where-Object { $_.route -eq 'project' -and !$_.traced }).rows
$lines = foreach ($i in 0..2) {
    $row = @{ stage = 'sample'; seekTicks = @(900,2,6)[$i] }
    $rows = $pose[0..($pose.Length - 2)] + @($row, $pose[-1])
    @{ i = $i; frequency = 2000; run = @{ route = 'project'; traced = $false; rows = $rows } }
}
function Test-Calibration($name, $rc) {
    $ledger = foreach ($i in 0..3) {
        $entry = $entries[$i].Clone()
        $entry.observed = $order.slots[$i]
        $entry.plan = $pin
        $entry.raw = Write-Records "$($entry.token).jsonl" (@($header) + $lines)
        $entry
    }
    $stream = foreach ($e in $ledger) {
        @{ batch = $batch; plan = $pin; observed = $e.observed; token = $e.token }
        @{ batch = $batch; token = $e.token; stdout = $e.raw; exit = 0 }
    }
    $receipt = Write-Records 'aa.jsonl' $ledger
    $witness = Write-Records 'aa.witness.jsonl' $stream
    $argsOnly = @('audit-witness',$dir,$pin,$batch,$receipt,$witness)
    $cal = Invoke-Case $name $rc $argsOnly
    if (!$rc) {
        if (!$cal.calibrationOnly -or $cal.warmup -ne 1 -or $cal.measured -ne 2 -or
            ($cal.report.blocks[0].values -join ',') -cne '2,2,2,2') { throw 'Recorded prefix' }
        Invoke-Case 'only-unwitnessed' 1 @('audit',$dir,$pin,$receipt)
        foreach ($file in 'abba.jsonl','abba.witness.jsonl') { [IO.File]::WriteAllBytes("$dir/$file", [byte[]]@()) }
        $empty = (Get-FileHash "$dir/abba.jsonl").Hash
        Invoke-Case 'only-promote' 1 ($argsOnly + @($empty, $empty))
    }
}
Test-Calibration 'only-audit' 0
$lines[0].run.rows[-2].seekTicks = -1
Test-Calibration 'only-invalid-warmup' 1
# Only the middle half-open interval contributes. All seven rows and the sidecar remain required.
$only.phaseRows = 2
$null = Write-Records 'plan.json' $only
Invoke-Case 'phase-count' 1 @('plan',$dir)
$only.count = $header.samples = 7
$pin = Write-Records 'plan.json' $only
$order = Invoke-Case 'phase-plan' 0 @('plan',$dir)
$lines = foreach ($i in 0..6) {
    $row = @{ stage = 'sample'; seekTicks = @(900,500,500,2,6,500,500)[$i] }
    $rows = $pose[0..($pose.Length - 2)] + @($row, $pose[-1])
    @{ i = $i; frequency = 2000; run = @{ route = 'project'; traced = $false; rows = $rows } }
}
$ledger = foreach ($i in 0..3) {
    $entry = $entries[$i].Clone()
    $entry.observed = $order.slots[$i]
    $entry.plan = $pin
    $entry.raw = Write-Records "$($entry.token).jsonl" (@($header) + $lines)
    $entry
}
$points = foreach ($n in 1,3,5,7) {
    @{next=$n;before=$n;after=$n;time=$n;idle=$n;kernel=$n;user=$n;processKernel=0;processUser=$n}
}
function Test-Phases($name,$rc) {
    $stream = foreach ($e in $ledger) {
        @{ batch = $batch; plan = $pin; observed = $e.observed; token = $e.token }
        $side = @{token=$e.token;pid=1;created=1;hz=2000;processors=2;points=$points}
        $hash = Write-Records "$($e.token).exposure.json" $side
        if ($name -eq 'phase-hash') { $hash = $pin }
        @{ batch = $batch; token = $e.token; stdout = $e.raw; exit = 0; exposure = $hash }
    }
    $receipt = Write-Records 'aa.jsonl' $ledger
    $witness = Write-Records 'aa.witness.jsonl' $stream
    $cal = Invoke-Case $name $rc @('audit-witness',$dir,$pin,$batch,$receipt,$witness)
    if (!$rc -and ($cal.measured -ne 2 -or ($cal.report.blocks[0].values -join ',') -cne '2,2,2,2')) {
        throw 'Phase selection'
    }
}
Test-Phases 'phase-window' 0
Test-Phases 'phase-hash' 1
$points[2].next++
Test-Phases 'phase-shift' 1
$points[2].next--
$lines[-1].run.rows[-2].seekTicks = -1
$ledger[0].raw = Write-Records "$($ledger[0].token).jsonl" (@($header) + $lines)
Test-Phases 'phase-invalid-tail' 1
[ordered]@{ passed = $passed.Count; failed = 0; skipped = 0; cases = $passed } | ConvertTo-Json -Compress
