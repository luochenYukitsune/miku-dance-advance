# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Exercise the actual solution graph without starting the app or a renderer.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$CacheRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [IO.Path]::IsPathFullyQualified($CacheRoot) -or (Test-Path -LiteralPath $CacheRoot)) {
    throw 'Supply a new absolute cache directory.'
}

$solution = Join-Path $PSScriptRoot '../Yukiori.slnx'
$classic = 'Mda.ViewOutput.D3D9.Compatibility'
$renderer = 'Mda.Rendering.D3D9.Compatibility'
$files = @("$classic.dll", "$classic.deps.json", "$renderer.dll")
$targets = 'Gui\Mda_App:StageClassicHost;tests\Mda_Integration_Tests:StageClassicHost'
$consumers = @{ 'Mda.App' = 'classic-host'; 'Mda.Integration.Tests' = 'classic-host-tests' }

function Assert-ClassicStage([bool]$Reuse) {
    foreach ($project in $consumers.Keys) {
        $private = Join-Path $CacheRoot $consumers[$project]
        if ((Test-Path -LiteralPath $private) -eq $Reuse) { throw "Wrong cache selection for $project" }
        $source = if ($Reuse) { $CacheRoot } else { $private }
        $from = Join-Path $source "bin/$classic/Release/net10.0"
        $to = Join-Path $CacheRoot "bin/$project/Release/net10.0/classic-host"
        $actual = @(Get-ChildItem -LiteralPath $to -Force | ForEach-Object Name)
        if (Compare-Object $files $actual) { throw "Unexpected Classic files for $project" }
        foreach ($file in $files) {
            if ((Get-FileHash -LiteralPath "$from/$file").Hash -ne (Get-FileHash -LiteralPath "$to/$file").Hash) {
                throw "Wrong $project payload for $file"
            }
        }
    }
}

$previous = $env:ModernCacheRoot
try {
    $env:ModernCacheRoot = $CacheRoot
    dotnet restore $solution --locked-mode --disable-build-servers
    if ($LASTEXITCODE) { throw 'Locked restore failed' }
    $build = @('build', $solution, '-c', 'Release', '--no-restore', '--disable-build-servers', "-t:$targets")
    dotnet @build
    if ($LASTEXITCODE) { throw 'Cold solution staging failed' }
    Assert-ClassicStage $true

    # An incremental Build can be up to date even with a stale same-size file.
    # Neither consumer may treat an earlier invocation as proof of provenance.
    $deps = Join-Path $CacheRoot "bin/$classic/Release/net10.0/$classic.deps.json"
    $stamp = [IO.File]::GetLastWriteTimeUtc($deps)
    $bytes = [IO.File]::ReadAllBytes($deps)
    $bytes[0] = 0
    [IO.File]::WriteAllBytes($deps, $bytes)
    [IO.File]::SetLastWriteTimeUtc($deps, $stamp)
    dotnet @build
    if ($LASTEXITCODE) { throw 'Incremental solution staging failed' }
    Assert-ClassicStage $false
}
finally {
    $env:ModernCacheRoot = $previous
}
