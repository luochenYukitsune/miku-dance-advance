# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Read the real relay and App output. Only mutate disposable copies.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DxcDirectory,
    [Parameter(Mandatory)][string]$AppDirectory,
    [string]$UpscalingDirectory,
    [switch]$CheckProviderSubsets
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'distribution-notices.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Diagnostic) {
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message -notmatch $Diagnostic) { throw }
        return
    }
    throw "Missing rejection: $Diagnostic"
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('distribution-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$relay = @(Get-DxcDistributionFiles $DxcDirectory $DxcDirectory)
Assert-BulletNotices $AppDirectory
$credits = Get-Content -LiteralPath (Join-Path $AppDirectory 'LICENSE.BulletCredits.txt') -Raw -Encoding UTF8
foreach ($credit in 'Real-Time Collision Detection by', 'Christer Ericson, published by Morgan Kaufmann Publishers,',
                     '(c) 2005 Elsevier Inc.', 'Copyright (c) 2005 Erwin Coumans', 'Copyright (c) 2006 Francisco Leon Najera') {
    if (-not $credits.Contains($credit)) { throw "Missing Bullet credit: $credit" }
}
$archive = Join-Path $work 'archive'
$bin = Join-Path $archive 'bin/x64'
$payload = Join-Path $work 'payload'
$dxc = Join-Path $payload 'tools/dxc'
New-Item -ItemType Directory -Path $bin, $payload -Force | Out-Null
foreach ($file in $relay) {
    $target = if ($file.Name -like 'LICENSE-*') { $archive } else { $bin }
    Copy-Item -LiteralPath $file.Source -Destination $target
}
Copy-DxcDistribution $archive $dxc
foreach ($name in 'LICENSE.Bullet.txt', 'LICENSE.Nanoem.txt', 'GIMPACT-LICENSE-ZLIB.TXT') {
    Copy-Item -LiteralPath (Join-Path $AppDirectory $name) -Destination $payload
}
foreach ($name in 'LICENSE-LLVM.txt', 'LICENSE-MIT.txt', 'LICENSE-MS.txt') {
    $partial = Join-Path $work $name
    New-Item -ItemType Directory -Path $partial | Out-Null
    Get-ChildItem -LiteralPath $archive -File | Where-Object Name -ne $name | Copy-Item -Destination $partial
    Assert-Rejected { Get-DxcDistributionFiles $bin $partial } "Missing distribution file: .*$name"
}
[IO.File]::WriteAllText((Join-Path $archive 'LICENSE-MIT.txt'), 'wrong')
Assert-Rejected { Copy-DxcDistribution $archive $dxc } 'SHA256 mismatch: .*LICENSE-MIT'
$creditFile = Join-Path $payload 'LICENSE.BulletCredits.txt'
Assert-Rejected { Assert-DistributionNotices $payload } 'Missing distribution file: .*BulletCredits'
Copy-Item -LiteralPath (Join-Path $payload 'LICENSE.Bullet.txt') -Destination $creditFile
Assert-Rejected { Assert-DistributionNotices $payload } 'SHA256 mismatch: .*BulletCredits'
Copy-Item -LiteralPath (Join-Path $AppDirectory 'LICENSE.BulletCredits.txt') -Destination $creditFile
$gimpactFile = Join-Path $payload 'GIMPACT-LICENSE-ZLIB.TXT'
Remove-Item -LiteralPath $gimpactFile
Assert-Rejected { Assert-DistributionNotices $payload } 'Missing distribution file: .*GIMPACT-LICENSE-ZLIB'
Copy-Item -LiteralPath (Join-Path $payload 'LICENSE.Bullet.txt') -Destination $gimpactFile
Assert-Rejected { Assert-DistributionNotices $payload } 'SHA256 mismatch: .*GIMPACT-LICENSE-ZLIB'
Copy-Item -LiteralPath (Join-Path $AppDirectory 'GIMPACT-LICENSE-ZLIB.TXT') -Destination $gimpactFile

Assert-DistributionNotices $payload

# Exercise NuGet upstream notice staging and Avalonia NOTICE.md / dual-licence pins.
$depsPath = Join-Path $AppDirectory 'Mda.App.deps.json'
if (-not (Test-Path -LiteralPath $depsPath -PathType Leaf)) { throw "Missing Mda.App.deps.json: $depsPath" }
$deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
$exportedNotices = @(Export-NuGetPackageNotices -Deps $deps -NugetPackages $env:NUGET_PACKAGES -PayloadRoot $payload)
Assert-NuGetUpstreamNotices $payload
Assert-DistributionNotices $payload

$noticeByPkg = @{}
foreach ($row in $exportedNotices) {
    $noticeByPkg[($row.id.ToLowerInvariant() + '/' + $row.version)] = $row
}
$avalonia113 = $noticeByPkg['avalonia/11.3.22']
if ($null -eq $avalonia113 -or $avalonia113.upstreamSupplementId -cne 'UP-08' -or
    $avalonia113.upstreamLicenseFiles -ne 1 -or $avalonia113.upstreamNoticeFiles -ne 1 -or
    $avalonia113.missingLicenseText) {
    throw 'Avalonia 11.3.22 dual-column upstream notice check failed.'
}
foreach ($pkgKey in 'avalonia.controls.datagrid/11.0.5', 'avalonia.themes.simple/11.0.5') {
    $row = $noticeByPkg[$pkgKey]
    if ($null -eq $row -or $row.upstreamSupplementId -cne 'UP-09' -or
        $row.upstreamLicenseFiles -ne 1 -or $row.upstreamNoticeFiles -ne 1 -or
        $row.missingLicenseText) {
        throw "Avalonia 11.0.5 dual-column upstream notice check failed for $pkgKey."
    }
}
$repoBundledPackages = @{
    'bepuphysics/2.4.0' = (Join-Path $AppDirectory 'LICENSE.Bepu.txt')
    'bepuutilities/2.4.0' = (Join-Path $AppDirectory 'LICENSE.Bepu.txt')
    'pfim/0.11.4' = (Join-Path $AppDirectory 'LICENSE.Pfim.txt')
    'sharpziplib/1.4.2' = (Join-Path $AppDirectory 'LICENSE.SharpZipLib.txt')
    'sukiui/5.3.0' = (Join-Path $PSScriptRoot '../src/Mda.App/Assets/Icons/LICENSE-SukiUI.txt')
}
foreach ($row in $exportedNotices) {
    if ($row.publishedLibraryType -ne 'package' -or $row.packageCacheMissing -or -not $row.missingLicenseText) { continue }
    $pkgKey = $row.id.ToLowerInvariant() + '/' + $row.version
    if (-not $repoBundledPackages.ContainsKey($pkgKey) -or
        -not (Test-Path -LiteralPath $repoBundledPackages[$pkgKey] -PathType Leaf)) {
        throw "Runtime NuGet package lacks both in-package and NuGet-upstream license text: $($row.id)/$($row.version)"
    }
}

$upstreamStage = Join-Path $payload 'licenses/NuGet-upstream'
$upstreamSource = Join-Path $PSScriptRoot '../third_party/nuget-notices'
foreach ($rel in 'UP-08/NOTICE.md', 'UP-08/licence.md', 'UP-09/licence.md') {
    $stagedFile = Join-Path $upstreamStage $rel
    $escaped = [regex]::Escape($rel)
    Remove-Item -LiteralPath $stagedFile
    Assert-Rejected { Assert-DistributionNotices $payload } "Missing distribution file: .*$escaped"
    if ($rel -ceq 'UP-09/licence.md') {
        # Ensure Avalonia 11.3.22 (AvaloniaUI OU) cannot substitute for 11.0.5 (.NET Foundation).
        Copy-Item -LiteralPath (Join-Path $upstreamSource 'UP-08/licence.md') -Destination $stagedFile
    } else {
        [IO.File]::WriteAllText($stagedFile, 'tampered')
    }
    Assert-Rejected { Assert-DistributionNotices $payload } "SHA256 mismatch: .*$escaped"
    Copy-Item -LiteralPath (Join-Path $upstreamSource $rel) -Destination $stagedFile -Force
}
$strayFile = Join-Path $upstreamStage 'UP-08/stray.txt'
[IO.File]::WriteAllText($strayFile, 'unlisted')
Assert-Rejected { Assert-DistributionNotices $payload } 'Unlisted file in licenses/NuGet-upstream'
Remove-Item -LiteralPath $strayFile
Assert-DistributionNotices $payload
Write-Output 'NuGet upstream notices and Avalonia NOTICE.md checks passed.'

# The relay job has no vendor binaries. Verify retired provider dlss is hard-rejected.
$root = Join-Path $payload 'tools/upscaling'
$inventory = Join-Path $root 'installed.json'
$retiredRuntime = Join-Path $root 'dlss/nvngx_dlss.dll'
$retiredNotice = Join-Path $root 'licenses/dlss/LICENSE.txt'
New-Item -ItemType Directory -Path (Split-Path $retiredRuntime), (Split-Path $retiredNotice) -Force | Out-Null
[IO.File]::WriteAllText($retiredRuntime, 'retired runtime')
[IO.File]::WriteAllText($retiredNotice, 'retired notice')
Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } 'Unknown upscaling provider: dlss'
if (Test-Path -LiteralPath $inventory) { throw 'Retired DLSS created an inventory.' }
Assert-Rejected { Write-UpscalingManifest $payload @() } 'Unlisted upscaling provider: dlss'
$forgedRetired = @{ schemaVersion = 1; providers = @('dlss'); files = @(Get-UpscalingFiles $payload) } | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText($inventory, $forgedRetired)
Assert-Rejected { Assert-DistributionNotices $payload } 'Unknown upscaling provider: dlss'
$forgedEmpty = @{ schemaVersion = 1; providers = @(); files = @(Get-UpscalingFiles $payload) } | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText($inventory, $forgedEmpty)
Assert-Rejected { Assert-DistributionNotices $payload } 'Unlisted upscaling provider: dlss'
Remove-Item -LiteralPath $root -Recurse -Force
Assert-DistributionNotices $payload
Write-Output 'Relay and retired-provider rejection checks passed.'
if (-not $UpscalingDirectory) {
    if ($CheckProviderSubsets) { throw 'Provider subset checks need a staged upscaling directory.' }
    return
}

# Use explicit fixtures so a missing pin cannot remove its own test case.
$fixtures = @{
    fsr = @('fsr/amd_fidelityfx_loader_dx12.dll', 'fsr/amd_fidelityfx_upscaler_dx12.dll', 'licenses/fsr/LICENSE.md')
    xess = @('xess/libxess.dll', 'licenses/xess/LICENSE.txt')
}
function Assert-InvalidPayload([string]$Diagnostic, [string[]]$Providers) {
    $original = [IO.File]::ReadAllBytes($inventory)
    $originalHash = (Get-FileHash -LiteralPath $inventory).Hash
    $before = @(Get-UpscalingFiles $payload)
    Assert-Rejected { Write-UpscalingManifest $payload $Providers } $Diagnostic
    if ((Get-FileHash -LiteralPath $inventory).Hash -ne $originalHash) { throw 'Invalid input replaced the inventory.' }
    # Simulate an independent producer indexing the already damaged directory.
    $forged = @{ schemaVersion = 1; providers = $Providers; files = $before } | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($inventory, $forged)
    Assert-Rejected { Assert-DistributionNotices $payload } $Diagnostic
    if ([IO.File]::ReadAllText($inventory) -cne $forged) { throw 'Readback changed the inventory.' }
    if ((ConvertTo-Json -InputObject @(Get-UpscalingFiles $payload)) -cne (ConvertTo-Json -InputObject $before)) {
        throw 'Validation changed staged files.'
    }
    [IO.File]::WriteAllBytes($inventory, $original)
}

foreach ($provider in 'fsr', 'xess') {
    if (Test-Path -LiteralPath $root) {
        [IO.Directory]::Move($root, (Join-Path $work ('before-single-' + $provider)))
    }
    foreach ($name in $fixtures[$provider]) {
        $target = Join-Path $root $name
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $UpscalingDirectory $name) -Destination $target -Force
    }
    if ((Write-UpscalingManifest $payload @($provider)) -ne $fixtures[$provider].Count) { throw "Wrong file count for $provider." }
    Assert-DistributionNotices $payload
    foreach ($name in $fixtures[$provider]) {
        $target = Join-Path $root $name
        $expectedPath = [regex]::Escape("tools/upscaling/$name")
        # Even a byte-identical sibling with a different path cannot fill this slot.
        $other = "$target.other"
        [IO.File]::Move($target, $other)
        Assert-InvalidPayload "Missing upscaling file: $expectedPath" @($provider)
        [IO.File]::Move($other, $target)
        [IO.File]::WriteAllText($target, 'wrong content')
        Assert-InvalidPayload "Upscaling SHA256 mismatch: $expectedPath" @($provider)
        Copy-Item -LiteralPath (Join-Path $UpscalingDirectory $name) -Destination $target -Force
        Assert-DistributionNotices $payload
    }
}
Write-Output 'FSR and XeSS payload, independent readback and inventory preservation checks passed.'
if (-not $CheckProviderSubsets) { return }

foreach ($selection in @('fsr'), @('xess'), @('fsr', 'xess')) {
    # Keep the same verified DXC and Bullet files. Park only our previous fixture.
    [IO.Directory]::Move($root, (Join-Path $work ('before-' + ($selection -join '-'))))
    $names = @(foreach ($provider in $selection) { $fixtures[$provider] })
    foreach ($name in $names) {
        $target = Join-Path $root $name
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $UpscalingDirectory $name) -Destination $target
    }
    if ((Write-UpscalingManifest $payload $selection) -ne $names.Count) { throw "Wrong file count for $selection." }
    Assert-DistributionNotices $payload

    # Retired dlss runtime or notice directories must be hard-rejected alongside any valid subset.
    $staleDlssRuntime = Join-Path $root 'dlss'
    $staleDlssNotices = Join-Path $root 'licenses/dlss'
    New-Item -ItemType Directory -Path $staleDlssRuntime | Out-Null
    Assert-InvalidPayload 'Unlisted upscaling provider: dlss' $selection
    Remove-Item -LiteralPath $staleDlssRuntime -Recurse -Force
    New-Item -ItemType Directory -Path $staleDlssNotices | Out-Null
    Assert-InvalidPayload 'Unlisted upscaling provider: dlss' $selection
    Remove-Item -LiteralPath $staleDlssNotices -Recurse -Force
    Assert-DistributionNotices $payload

    if ($selection.Count -ne 2) { continue }

    foreach ($pair in @(,@('fsr', 'xess'), ,@('xess', 'fsr'))) {
        $stale, $keep = $pair
        $diagnostic = "Unlisted upscaling provider: $stale"
        Assert-InvalidPayload $diagnostic @($keep)
        $dll = Join-Path $root $fixtures[$stale][0]
        [IO.File]::WriteAllText($dll, 'wrong runtime')
        Assert-InvalidPayload $diagnostic @($keep)
        Copy-Item -LiteralPath (Join-Path $UpscalingDirectory $fixtures[$stale][0]) -Destination $dll -Force

        $notices = Join-Path $root "licenses/$stale"
        $binaries = Join-Path $root $stale
        $savedNotices = Join-Path $work "$stale-notices-$keep"
        $savedBinaries = Join-Path $work "$stale-runtime-$keep"
        [IO.Directory]::Move($notices, $savedNotices)
        Assert-InvalidPayload $diagnostic @($keep)
        [IO.Directory]::Move($savedNotices, $notices)
        [IO.Directory]::Move($binaries, $savedBinaries)
        Assert-InvalidPayload $diagnostic @($keep)
        [IO.Directory]::Move($notices, $savedNotices)
        New-Item -ItemType Directory -Path $notices | Out-Null
        Assert-InvalidPayload $diagnostic @($keep)
        if (-not (Test-Path -LiteralPath $notices -PathType Container)) { throw 'Empty directory was removed.' }
        Remove-Item -LiteralPath $notices -Recurse -Force
        [IO.Directory]::Move($savedNotices, $notices)
        [IO.Directory]::Move($savedBinaries, $binaries)
        Assert-DistributionNotices $payload
    }
}
Write-Output 'Three provider subsets, retired dlss rejection, and cross-provider stale directory checks passed on write and readback.'
