# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Compile only the probe against the existing locked Release output. No restore or product edits.
#requires -Version 7.0
param([switch]$WithCheckWitness)
$ErrorActionPreference = 'Stop'
if (!$env:ModernCacheRoot -or ![IO.Path]::IsPathFullyQualified($env:ModernCacheRoot)) {
    throw 'Set ModernCacheRoot to an absolute, dedicated build cache first.'
}
$dotnet = if ($env:MDA_DOTNET_EXE) { $env:MDA_DOTNET_EXE } else { (Get-Command dotnet -CommandType Application).Source }
$root = Split-Path $dotnet
$runtime = Join-Path $env:ModernCacheRoot 'bin/Yukiori.Physics.Runtime/Release/net10.0'
$out = Join-Path $env:ModernCacheRoot 'seek-cpu'
Push-Location $PSScriptRoot
try {
    $sdk = & $dotnet --version
    if ($LASTEXITCODE -or $sdk -notlike '10.*') { throw 'Requires the .NET 10 SDK.' }
    $compiler = Join-Path $root "sdk/$sdk/Roslyn/bincore/csc.dll"
    $pack = Get-ChildItem "$root/packs/Microsoft.NETCore.App.Ref/10.*" -Directory |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (!$pack) { throw 'Missing .NET 10 reference pack.' }
    $references = Get-ChildItem "$($pack.FullName)/ref/net10.0/*.dll" | ForEach-Object { "-r:$($_.FullName)" }
    if ($WithCheckWitness) {
        $witness = Join-Path $env:ModernCacheRoot 'check-witness'
        [void][IO.Directory]::CreateDirectory($witness)
        Copy-Item "$runtime/Yukiori.Physics.Runtime.runtimeconfig.json" -Destination "$witness/CheckWitness.runtimeconfig.json"
        & $dotnet $compiler -noconfig -nostdlib -nologo -optimize+ -nullable:enable -warnaserror -target:exe "-out:$witness/CheckWitness.dll" @references CheckWitness.cs SlotWitness.cs ProbeIdentity.cs PhaseEvidence.cs SchedulePlan.cs
        if ($LASTEXITCODE) { throw 'Check witness compilation failed.' }
    }
    $libraries = 'Yukiori.Core','Yukiori.Animation','Yukiori.Formats','Yukiori.Application',
                 'Yukiori.Physics','Yukiori.Physics.Runtime','Yukiori.Physics.Bepu','Yukiori.Physics.Bullet',
                 'BepuPhysics','BepuUtilities','ICSharpCode.SharpZipLib'
    [void][IO.Directory]::CreateDirectory($out)
    foreach ($name in $libraries) {
        Copy-Item -LiteralPath "$runtime/$name.dll" -Destination $out
        $references += "-r:$out/$name.dll"
    }
    Copy-Item -LiteralPath "$runtime/Yukiori.Physics.Runtime.runtimeconfig.json" -Destination "$out/SeekCpu.runtimeconfig.json"
    & $dotnet $compiler -noconfig -nostdlib -nologo -optimize+ -nullable:enable -warnaserror -target:exe "-out:$out/SeekCpu.dll" @references Ball.cs Observed.cs SeekCpu.cs Report.cs ProbeIdentity.cs PhaseEvidence.cs SchedulePlan.cs Schedule.cs Pose.cs Pair.cs Playback.cs Pendulum.cs Joint.cs Load.cs Open.cs Scrub.cs ExportCpu.cs LongRun.cs
    if ($LASTEXITCODE) { throw 'SeekCpu compilation failed.' }
}
finally { Pop-Location }
