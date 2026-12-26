# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ExpectedStdout)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (![IO.Path]::IsPathFullyQualified($env:ModernCacheRoot)) { throw 'Missing dedicated cache' }
$dotnet = if ($env:MDA_DOTNET_EXE) { $env:MDA_DOTNET_EXE } else { (Get-Command dotnet -CommandType Application).Source }
$root = Join-Path $env:ModernCacheRoot 'check-witness'
$tool = Join-Path $root 'CheckWitness.dll'
if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw 'Build with -WithCheckWitness first' }
$batch = [guid]::NewGuid().ToString('N').ToUpperInvariant()
$dir = Join-Path $root $batch
$passed = [Collections.Generic.List[string]]::new()

function Invoke-Case($name, $code, $arguments) {
    $lines = @(& $dotnet $tool @arguments 2> "$root/$batch-$name.err")
    if ($LASTEXITCODE -ne $code -or $lines.Count -ne [int]($code -eq 0)) {
        throw "$name expected exit $code, got $LASTEXITCODE with $($lines.Count) lines"
    }
    $passed.Add($name)
    if (!$code) { $lines[0] | ConvertFrom-Json }
}

Invoke-Case 'usage' 2 @('unsupported')
Invoke-Case 'bad-batch' 1 @('plan', '..', $ExpectedStdout)
$plan = (Invoke-Case 'plan' 0 @('plan', $batch, $ExpectedStdout)).plan
if ($plan -cne (Get-FileHash "$dir/plan.json").Hash) { throw 'plan' }
Invoke-Case 'wrong-plan' 1 @('capture', $batch, ('0' * 64))
$seal = Invoke-Case 'capture' 0 @('capture', $batch, $plan)
Invoke-Case 'repeat' 1 @('capture', $batch, $plan)
$verify = @('verify', $batch, $plan, $seal.witness)
$file = "$dir/receipt.jsonl"
if ($seal.witness -cne (Get-FileHash "$dir/witness.jsonl").Hash -or
    $seal.receipt -cne (Get-FileHash $file).Hash) { throw 'seals' }
$original = [IO.File]::ReadAllBytes($file)
$rows = [IO.File]::ReadAllLines($file)
$one, $two = $rows | ConvertFrom-Json
if ($rows.Count -ne 2 -or $one.launch.token -ceq $two.launch.token -or
    $one.stdout -cne $two.stdout -or $one.stderr -or $two.stderr -or
    $one.exit -ne 0 -or $two.exit -ne 0) { throw 'distinct launches with identical bytes' }
$null = Invoke-Case 'same-bytes' 0 ($verify + $seal.receipt)
Invoke-Case 'missing-seal' 2 $verify
Invoke-Case 'wrong-witness' 1 @('verify', $batch, $plan, ('F' * 64), $seal.receipt)
Invoke-Case 'wrong-receipt' 1 ($verify + ('E' * 64))

# Alter only the disposable test batch, keeping the launcher's external digest.
function Reject-Repacked($name, $records) {
    [IO.File]::WriteAllText($file, ($records -join "`n") + "`n")
    Invoke-Case $name 1 ($verify + (Get-FileHash $file).Hash)
}
try {
    Reject-Repacked 'swap-pairs' @($rows[1].Replace('"slot":1', '"slot":0'), $rows[0].Replace('"slot":0', '"slot":1'))
    Reject-Repacked 'reuse' @($rows[0], $rows[0].Replace('"slot":0', '"slot":1'))
    Reject-Repacked 'partial' @($rows[0])
    Reject-Repacked 'extra' @($rows[0], $rows[1], $rows[0])
    # With identical streams the child evidence still distinguishes the files.
    Reject-Repacked 'swap-files' @($rows[0].Replace($one.loaded, $two.loaded), $rows[1].Replace($two.loaded, $one.loaded))
    Reject-Repacked 'stdout' @($rows[0], $rows[1].Replace($two.stdout, 'AQ=='))
    Reject-Repacked 'stderr' @($rows[0], $rows[1].Replace('"stderr":""', '"stderr":"AQ=="'))
    Reject-Repacked 'cross-batch' @($rows[0], $rows[1].Replace($batch, ('F' * 32)))
    # Manufacture a consistent new PID in both receipt and child evidence. Only the external witness disagrees.
    $child = Join-Path $dir "$($two.launch.token).json"
    $saved = [IO.File]::ReadAllBytes($child)
    $pidField = '"pid":' + $two.launch.pid
    $other = '"pid":' + ($two.launch.pid + 1)
    try {
        [IO.File]::WriteAllText($child, [IO.File]::ReadAllText($child).Replace($pidField, $other))
        $fake = $rows[1].Replace($pidField, $other).Replace($two.loaded, (Get-FileHash $child).Hash)
        Reject-Repacked 'invented-process' @($rows[0], $fake)
        if ([IO.File]::ReadAllText("$root/$batch-invented-process.err").Trim() -cne 'Launch witness mismatch.') {
            throw 'Expected only the independent witness to reject the reconstructed process'
        }
    } finally {
        [IO.File]::WriteAllBytes($child, $saved)
    }
    Reject-Repacked 'retag' @($rows[0], $rows[1].Replace($two.launch.token, $one.launch.token))
    Reject-Repacked 'failed' @($rows[0], $rows[1].Replace('"exit":0', '"exit":1'))
} finally {
    [IO.File]::WriteAllBytes($file, $original)
}
$confirmed = Invoke-Case 'restored' 0 ($verify + $seal.receipt)
if ($confirmed.verified -ne 2 -or $confirmed.batch -cne $batch -or $confirmed.plan -cne $plan) { throw 'confirmation' }
[ordered]@{ batch = $batch; plan = $plan; seals = $seal; passed = $passed.Count
    failed = 0; skipped = 0; cases = $passed } | ConvertTo-Json -Depth 4 -Compress
