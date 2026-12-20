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
. (Join-Path $PSScriptRoot 'installer-components.ps1')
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
Copy-Item -LiteralPath $depsPath -Destination $payload
$exportedNotices = @(Export-NuGetPackageNotices -Deps $deps -NugetPackages $env:NUGET_PACKAGES -PayloadRoot $payload)
Assert-NuGetUpstreamNotices $payload
Assert-DistributionNotices $payload

# The staged inventory must cover the actual published deps, including RID-only
# rows. Keep the real upstream files intact to isolate inventory failures.
$inventoryPath = Join-Path $payload 'licenses/NuGet/package-notices.json'
$inventoryBytes = [IO.File]::ReadAllBytes($inventoryPath)
$stagedDepsPath = Join-Path $payload 'Mda.App.deps.json'
try {
    Remove-Item -LiteralPath $stagedDepsPath
    Assert-Rejected { Assert-NuGetUpstreamNotices $payload } 'Missing distribution file: .*Mda\.App\.deps\.json'
    Copy-Item -LiteralPath $depsPath -Destination $payload
    Remove-Item -LiteralPath $inventoryPath
    Assert-Rejected { Assert-NuGetUpstreamNotices $payload } 'Missing distribution file: .*package-notices\.json'
    $withoutAvalonia = @($exportedNotices | Where-Object { $_.id -ne 'Avalonia' })
    [IO.File]::WriteAllText($inventoryPath, (ConvertTo-Json -InputObject $withoutAvalonia -Depth 15))
    Assert-Rejected { Assert-NuGetUpstreamNotices $payload } 'Missing NuGet inventory entry: Avalonia/'
    $duplicate = $withoutAvalonia + @($withoutAvalonia[0])
    [IO.File]::WriteAllText($inventoryPath, (ConvertTo-Json -InputObject $duplicate -Depth 15))
    Assert-Rejected { Assert-NuGetUpstreamNotices $payload } 'Duplicate NuGet inventory entry'
    foreach ($field in 'version', 'publishedLibraryType', 'inventorySource', 'runtimeTarget', 'contentHash') {
        $records = [Text.Encoding]::UTF8.GetString($inventoryBytes) | ConvertFrom-Json
        $records[0].$field = 'stale'
        [IO.File]::WriteAllText($inventoryPath, (ConvertTo-Json -InputObject $records -Depth 15))
        $diagnostic = if ($field -eq 'version') { 'Unexpected NuGet inventory entry' } else { "NuGet inventory mismatch .*$field" }
        Assert-Rejected { Assert-NuGetUpstreamNotices $payload } $diagnostic
    }
} finally {
    [IO.File]::WriteAllBytes($inventoryPath, $inventoryBytes)
}
Assert-NuGetUpstreamNotices $payload

$noticeByPkg = @{}
foreach ($row in $exportedNotices) {
    $noticeByPkg[($row.id.ToLowerInvariant() + '/' + $row.version)] = $row
}
$materialIcons = $noticeByPkg['material.icons/2.0.3']
if ($null -eq $materialIcons -or $materialIcons.upstreamSupplementId -cne 'UP-06' -or
    $materialIcons.upstreamLicenseFiles -ne 1 -or $materialIcons.upstreamNoticeFiles -ne 1 -or
    $materialIcons.missingLicenseText) {
    throw 'Material.Icons 2.0.3 dual-column upstream license + Pictogrammers MDI notice check failed.'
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
foreach ($rel in 'UP-06/LICENSE.MaterialDesignIcons', 'UP-08/NOTICE.md', 'UP-08/licence.md', 'UP-09/licence.md') {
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

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
# Resolve inline links from each shipped document, independently of the staging lists.
$noticePayload = Join-Path $work 'editor-notices'
Copy-EditorNoticeDocuments $repoRoot $noticePayload
foreach ($base in $noticePayload, (Join-Path $noticePayload 'licenses/MDA')) {
    foreach ($relative in 'THIRD_PARTY_NOTICES.md', 'LICENSING.md', 'third_party/nanoem-pmm/LICENSE.md') {
        $original = Join-Path $repoRoot $relative
        $document = Join-Path $base $relative
        Assert-DistributionFile $document (Get-PackagingSha256 $original)
        $text = Get-Content -LiteralPath $document -Raw -Encoding UTF8
        $localLinks = @([regex]::Matches($text, '\]\(([^)]+)\)') | ForEach-Object {
            $_.Groups[1].Value
        } | Where-Object { $_ -notmatch '^(https?://|#)' })
        if (!$localLinks.Count) { throw "No local notice links in $relative" }
        foreach ($link in $localLinks) {
            if ($link -notmatch '^[a-z0-9_./-]+$' -or $link.StartsWith('/') -or $link.Contains('..')) {
                throw "Expected a repository-relative notice link: $link"
            }
            $source = Join-Path (Split-Path $original) $link
            $destination = Join-Path (Split-Path $document) $link
            Assert-DistributionFile $destination (Get-PackagingSha256 $source)
        }
    }
    $upstream = Join-Path $base 'third_party/nuget-notices'
    $linkedManifest = Get-Content -LiteralPath (Join-Path $upstream 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($file in $linkedManifest.entries.files) {
        Assert-DistributionFile (Join-Path $upstream $file.path) $file.sha256
    }
}
$collision = Join-Path $noticePayload 'licenses/MDA/third_party/smaa/LICENSE.txt'
[IO.File]::WriteAllText($collision, 'conflicting text')
Assert-Rejected { Copy-EditorNoticeDocuments $repoRoot $noticePayload } 'conflicting destination file: .*smaa'
if ([IO.File]::ReadAllText($collision) -cne 'conflicting text') { throw 'Replaced conflicting notice' }

# Offline dual-anchor check: tools/upscaling/manifest.json license pins <-> third_party/ <-> AppDirectory.
$upscalingManifest = Get-Content -LiteralPath (Join-Path $repoRoot 'tools/upscaling/manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$providerSourceDirs = @{
    fsr = 'third_party/fsr-api'
    xess = 'third_party/xess-api'
}
foreach ($provider in 'fsr', 'xess') {
    $providerPin = $upscalingManifest.providers.$provider
    if ($null -eq $providerPin) { throw "Missing provider pin in tools/upscaling/manifest.json: $provider" }
    $licensePins = @($providerPin.files | Where-Object { $_.role -eq 'license' })
    if ($licensePins.Count -lt 2) { throw "Expected at least 2 license/notice pins for $provider in tools/upscaling/manifest.json." }
    foreach ($entry in $licensePins) {
        $repoFile = Join-Path (Join-Path $repoRoot $providerSourceDirs[$provider]) $entry.path
        if (-not (Test-Path -LiteralPath $repoFile -PathType Leaf)) {
            throw "Missing repo upscaling license/notice original: $($providerSourceDirs[$provider])/$($entry.path)"
        }
        $actualBytes = (Get-Item -LiteralPath $repoFile).Length
        if ($actualBytes -ne [long]$entry.bytes) {
            throw "Byte size mismatch between manifest.json and repo file: $($providerSourceDirs[$provider])/$($entry.path)"
        }
        Assert-DistributionFile $repoFile $entry.sha256
    }
}
foreach ($appNoticePair in @(
    @{ AppName = 'LICENSE.FidelityFXApi.md'; RepoRel = 'third_party/fsr-api/LICENSE.md' },
    @{ AppName = 'NOTICE.FidelityFXApi.3rdpartynotice.md'; RepoRel = 'third_party/fsr-api/3rdpartynotice.md' },
    @{ AppName = 'LICENSE.XeSS.txt'; RepoRel = 'third_party/xess-api/LICENSE.txt' },
    @{ AppName = 'NOTICE.XeSS.third-party-programs.txt'; RepoRel = 'third_party/xess-api/third-party-programs.txt' }
)) {
    $repoHash = (Get-FileHash -LiteralPath (Join-Path $repoRoot $appNoticePair.RepoRel) -Algorithm SHA256).Hash
    Assert-DistributionFile (Join-Path $AppDirectory $appNoticePair.AppName) $repoHash
}
Write-Output 'AMD FidelityFX and Intel XeSS dual-anchor third-party notice checks passed.'

# Exercise .NET 10.0.2 win-x64 runtimepack isolation and 4 SDK-root / pin negative checks.
$dotnetManifest = Get-DotNetRuntimeNoticeManifest $repoRoot
$pinnedVer = [string]$dotnetManifest.runtimePackVersion
$runtimePackIdLower = ([string]$dotnetManifest.runtimePackId).ToLowerInvariant()
$dotnetTestDir = Join-Path $work 'dotnet-runtime-test'
$dotnetPublished = Join-Path $dotnetTestDir 'published'
$dotnetPayload = Join-Path $dotnetTestDir 'payload'
New-Item -ItemType Directory -Force -Path $dotnetPublished, $dotnetPayload | Out-Null

$hasRealPublishRuntimePack = @($deps.libraries.PSObject.Properties | Where-Object {
    $null -ne $_.Value -and $_.Value.PSObject.Properties.Match('type').Count -gt 0 -and
    [string]$_.Value.type -ceq 'runtimepack' -and
    $_.Name -cmatch '^runtimepack\.Microsoft\.NETCore\.App\.Runtime\.win-x64/(.+)$'
}).Count -eq 1
$realNugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { '' }
$realPackDir = if ($realNugetRoot) { Join-Path (Join-Path $realNugetRoot $runtimePackIdLower) $pinnedVer } else { '' }

if ($hasRealPublishRuntimePack -and $realPackDir -and (Test-Path -LiteralPath $realPackDir -PathType Container)) {
    $runtimeCfg = Get-Content -LiteralPath (Join-Path $AppDirectory 'Mda.App.runtimeconfig.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $exportedRuntime = Export-DotNetRuntimeNotices `
        -Deps $deps -RuntimeConfig $runtimeCfg -NugetPackages $realNugetRoot `
        -PublishedRoot $AppDirectory -PayloadRoot $dotnetPayload -RepoRoot $repoRoot -RequirePinnedPatch
    if (-not $exportedRuntime.pinMatched) { throw 'Expected pinMatched=true for pinned .NET 10.0.2 publish.' }
    $null = Assert-DotNetRuntimeNotices -Directory $dotnetPayload -RepoRoot $repoRoot -RequirePinnedPatch
} elseif ($realPackDir -and (Test-Path -LiteralPath $realPackDir -PathType Container)) {
    $syntheticDeps = [pscustomobject]@{
        libraries = [pscustomobject]@{
            ("runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$pinnedVer") = [pscustomobject]@{ type = 'runtimepack' }
        }
    }
    $syntheticRuntimeCfg = [pscustomobject]@{
        runtimeOptions = [pscustomobject]@{
            includedFrameworks = @([pscustomobject]@{ name = 'Microsoft.NETCore.App'; version = $pinnedVer })
        }
    }
    $exportedRuntime = Export-DotNetRuntimeNotices `
        -Deps $syntheticDeps -RuntimeConfig $syntheticRuntimeCfg -NugetPackages $realNugetRoot `
        -PublishedRoot $dotnetPublished -PayloadRoot $dotnetPayload -RepoRoot $repoRoot -RequirePinnedPatch
    if (-not $exportedRuntime.pinMatched) { throw 'Expected pinMatched=true for real cached .NET 10.0.2 runtimepack.' }
    $null = Assert-DotNetRuntimeNotices -Directory $dotnetPayload -RepoRoot $repoRoot -RequirePinnedPatch
} else {
    $syntheticNuget = Join-Path $dotnetTestDir 'synthetic-nuget'
    $synPack = Join-Path $syntheticNuget "$runtimePackIdLower/$pinnedVer"
    New-Item -ItemType Directory -Force -Path $synPack | Out-Null
    [IO.File]::WriteAllText((Join-Path $synPack "$runtimePackIdLower.nuspec"),
        '<?xml version="1.0" encoding="utf-8"?><package><metadata><license type="expression">MIT</license><repository commit="44525024595742ebe09023abe709df51de65009b" /></metadata></package>',
        [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $synPack 'LICENSE.TXT'),
        "The MIT License (MIT)`nCopyright (c) .NET Foundation and Contributors`n",
        [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $synPack 'THIRD-PARTY-NOTICES.TXT'),
        "Synthetic .NET runtime third-party notices`n",
        [Text.UTF8Encoding]::new($false))
    $syntheticDeps = [pscustomobject]@{
        libraries = [pscustomobject]@{
            ("runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$pinnedVer") = [pscustomobject]@{ type = 'runtimepack' }
        }
    }
    $syntheticRuntimeCfg = [pscustomobject]@{
        runtimeOptions = [pscustomobject]@{
            includedFrameworks = @([pscustomobject]@{ name = 'Microsoft.NETCore.App'; version = $pinnedVer })
        }
    }
    $null = Export-DotNetRuntimeNotices `
        -Deps $syntheticDeps -RuntimeConfig $syntheticRuntimeCfg -NugetPackages $syntheticNuget `
        -PublishedRoot $dotnetPublished -PayloadRoot $dotnetPayload -RepoRoot $repoRoot
    $null = Assert-DotNetRuntimeNotices -Directory $dotnetPayload -RepoRoot $repoRoot
}

$stagedRuntimeLicense = Join-Path $dotnetPayload 'licenses/dotnet-runtime/LICENSE.TXT'
$stagedRuntimeNotice = Join-Path $dotnetPayload 'licenses/dotnet-runtime/THIRD-PARTY-NOTICES.TXT'
$origRuntimeLicenseBytes = [IO.File]::ReadAllBytes($stagedRuntimeLicense)
$origRuntimeNoticeBytes = [IO.File]::ReadAllBytes($stagedRuntimeNotice)

# Negative 1: SDK-root 9,519-byte MICROSOFT SOFTWARE LICENSE TERMS contamination.
$sdkContamText = ('MICROSOFT SOFTWARE LICENSE TERMS' + "`n" + ('X' * (9519 - 33)))
[IO.File]::WriteAllText($stagedRuntimeLicense, $sdkContamText, [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-DotNetRuntimeNotices -Directory $dotnetPayload -RepoRoot $repoRoot } 'Forbidden SDK license marker'
[IO.File]::WriteAllBytes($stagedRuntimeLicense, $origRuntimeLicenseBytes)

# Negative 2: Conflicting forged LICENSE.txt dropped into app root.
$rootConflict = Join-Path $dotnetPayload 'LICENSE.txt'
[IO.File]::WriteAllText($rootConflict, 'Forged conflicting root LICENSE.txt', [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-DotNetRuntimeNotices -Directory $dotnetPayload -RepoRoot $repoRoot } 'conflicting or SDK-root \.NET LICENSE'
Remove-Item -LiteralPath $rootConflict -Force

# Negative 3: Tampered THIRD-PARTY-NOTICES.TXT and blocked SDK-root digest rejection.
[IO.File]::WriteAllText($stagedRuntimeNotice, 'tampered third-party notices', [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-DotNetRuntimeNotices -Directory $dotnetPayload -RepoRoot $repoRoot } 'THIRD-PARTY-NOTICES\.TXT does not match'
[IO.File]::WriteAllBytes($stagedRuntimeNotice, $origRuntimeNoticeBytes)
$mockBlockedManifest = [pscustomobject]@{
    files = [pscustomobject]@{
        'LICENSE.TXT' = [pscustomobject]@{
            requiredMarkers = @('The MIT License (MIT)', '.NET Foundation and Contributors')
            forbiddenMarkers = @('MICROSOFT SOFTWARE LICENSE TERMS')
        }
    }
    blockedSdkRootDigests = @((Get-FileHash -LiteralPath $stagedRuntimeNotice -Algorithm SHA256).Hash.ToLowerInvariant())
}
Assert-Rejected { Assert-DotNetRuntimeNoticeContent -LicensePath $stagedRuntimeLicense -NoticePath $stagedRuntimeNotice -Manifest $mockBlockedManifest } 'Blocked \.NET SDK-root ThirdPartyNotices'

# Negative 4: Rolled-forward unpinned runtimePackVersion 10.0.99 under -RequirePinnedPatch.
$unpinnedNuget = Join-Path $dotnetTestDir 'unpinned-nuget'
$unpinnedPack = Join-Path $unpinnedNuget "$runtimePackIdLower/10.0.99"
New-Item -ItemType Directory -Force -Path $unpinnedPack | Out-Null
[IO.File]::WriteAllText((Join-Path $unpinnedPack "$runtimePackIdLower.nuspec"),
    '<?xml version="1.0" encoding="utf-8"?><package><metadata><license type="expression">MIT</license><repository commit="0000000000000000000000000000000000000000" /></metadata></package>',
    [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllBytes((Join-Path $unpinnedPack 'LICENSE.TXT'), $origRuntimeLicenseBytes)
[IO.File]::WriteAllBytes((Join-Path $unpinnedPack 'THIRD-PARTY-NOTICES.TXT'), $origRuntimeNoticeBytes)
$unpinnedDeps = [pscustomobject]@{
    libraries = [pscustomobject]@{
        'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.99' = [pscustomobject]@{ type = 'runtimepack' }
    }
}
$unpinnedRuntimeCfg = [pscustomobject]@{
    runtimeOptions = [pscustomobject]@{
        includedFrameworks = @([pscustomobject]@{ name = 'Microsoft.NETCore.App'; version = '10.0.99' })
    }
}
Assert-Rejected {
    Export-DotNetRuntimeNotices `
        -Deps $unpinnedDeps -RuntimeConfig $unpinnedRuntimeCfg -NugetPackages $unpinnedNuget `
        -PublishedRoot $dotnetPublished -PayloadRoot (Join-Path $dotnetTestDir 'payload-unpinned') `
        -RepoRoot $repoRoot -RequirePinnedPatch
} 'Formal release requires pinned \.NET runtimepack'

# Positive & Negative 5: Mda.App.csproj self-contained win-x64 pin and Assert-PublishedDotNetRuntimePin.
[xml]$appCsproj = Get-Content -LiteralPath (Join-Path $repoRoot 'src/Mda.App/Mda.App.csproj') -Raw -Encoding UTF8
$pinGroup = @($appCsproj.SelectNodes('/Project/PropertyGroup') | Where-Object {
    $cond = $_.GetAttribute('Condition')
    $cond.Contains("'`$(SelfContained)' == 'true'") -and $cond.Contains("'`$(RuntimeIdentifier)' == 'win-x64'")
})
$rfvNode = if ($pinGroup.Count -eq 1) { $pinGroup[0].SelectSingleNode('RuntimeFrameworkVersion') } else { $null }
$tlrpNode = if ($pinGroup.Count -eq 1) { $pinGroup[0].SelectSingleNode('TargetLatestRuntimePatch') } else { $null }
if ($pinGroup.Count -ne 1 -or
    $null -eq $rfvNode -or $rfvNode.InnerText.Trim() -cne $pinnedVer -or
    $null -eq $tlrpNode -or $tlrpNode.InnerText.Trim() -cne 'false') {
    throw "src/Mda.App/Mda.App.csproj must pin RuntimeFrameworkVersion=$pinnedVer and TargetLatestRuntimePatch=false for self-contained win-x64."
}
$pinCheckGood = Join-Path $dotnetTestDir 'pin-check-good'
$pinCheckDrift = Join-Path $dotnetTestDir 'pin-check-drift'
New-Item -ItemType Directory -Force -Path $pinCheckGood, $pinCheckDrift | Out-Null
[IO.File]::WriteAllText((Join-Path $pinCheckGood 'Mda.App.deps.json'),
    (@{ libraries = @{ "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$pinnedVer" = @{ type = 'runtimepack' } } } | ConvertTo-Json -Depth 5),
    [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $pinCheckGood 'Mda.App.runtimeconfig.json'),
    (@{ runtimeOptions = @{ includedFrameworks = @(@{ name = 'Microsoft.NETCore.App'; version = $pinnedVer }) } } | ConvertTo-Json -Depth 5),
    [Text.UTF8Encoding]::new($false))
$pinResult = Assert-PublishedDotNetRuntimePin -PublishedDirectory $pinCheckGood -RepoRoot $repoRoot
if ($pinResult.RuntimePackVersion -cne $pinnedVer) { throw 'Assert-PublishedDotNetRuntimePin returned unexpected version.' }
[IO.File]::WriteAllText((Join-Path $pinCheckDrift 'Mda.App.deps.json'),
    (@{ libraries = @{ 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.16' = @{ type = 'runtimepack' } } } | ConvertTo-Json -Depth 5),
    [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $pinCheckDrift 'Mda.App.runtimeconfig.json'),
    (@{ runtimeOptions = @{ includedFrameworks = @(@{ name = 'Microsoft.NETCore.App'; version = '10.0.16' }) } } | ConvertTo-Json -Depth 5),
    [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-PublishedDotNetRuntimePin -PublishedDirectory $pinCheckDrift -RepoRoot $repoRoot } 'Published \.NET runtimepack version mismatch'
Write-Output '.NET runtimepack isolation, Mda.App.csproj pin alignment, and 5 negative anti-contamination checks passed.'

# Exercise native build provenance validation (positive + 3 negative checks).
$nativeTestDir = Join-Path $work 'native-provenance-test'
$provDir = Join-Path $nativeTestDir 'licenses/provenance'
$mikkNoticeDir = Join-Path $nativeTestDir 'licenses/source/native/Mmd.Modern.Mikktspace'
New-Item -ItemType Directory -Force -Path $provDir, $mikkNoticeDir | Out-Null
[IO.File]::WriteAllText((Join-Path $mikkNoticeDir 'LICENSE.MikkTSpace.txt'), 'MikkTSpace license', [Text.UTF8Encoding]::new($false))
$nativeEntries = @(
    @{ Dll = 'mmd_bullet.dll'; Manifest = 'mmd_bullet-build-manifest.json'; Body = 'bullet-rigid-bin' },
    @{ Dll = 'mmd_bullet_soft.dll'; Manifest = 'mmd_bullet_soft-build-manifest.json'; Body = 'bullet-soft-bin' },
    @{ Dll = 'mmd_mikktspace.dll'; Manifest = 'mmd_mikktspace-build-manifest.json'; Body = 'mikktspace-bin' }
)
$validManifestJson = @{}
foreach ($ne in $nativeEntries) {
    $dllPath = Join-Path $nativeTestDir $ne.Dll
    [IO.File]::WriteAllText($dllPath, $ne.Body, [Text.UTF8Encoding]::new($false))
    $dllHash = (Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $jsonText = (@{ schemaVersion = 1; exitCode = 0; compilerExitCode = 0; sha256 = $dllHash; command = @('zig', 'c++') } | ConvertTo-Json -Depth 5) + "`n"
    $validManifestJson[$ne.Manifest] = $jsonText
    [IO.File]::WriteAllText((Join-Path $provDir $ne.Manifest), $jsonText, [Text.UTF8Encoding]::new($false))
}
Assert-NativeBuildProvenance $nativeTestDir

# Native Negative 1: Host path leak.
$bulletManifestPath = Join-Path $provDir 'mmd_bullet-build-manifest.json'
[IO.File]::WriteAllText($bulletManifestPath, ($validManifestJson['mmd_bullet-build-manifest.json'] -replace '"zig"', '"C:/Users/dev/zig.exe"'), [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-NativeBuildProvenance $nativeTestDir } 'host absolute path'
[IO.File]::WriteAllText($bulletManifestPath, $validManifestJson['mmd_bullet-build-manifest.json'], [Text.UTF8Encoding]::new($false))

# Native Negative 2: Non-zero exitCode.
$softManifestPath = Join-Path $provDir 'mmd_bullet_soft-build-manifest.json'
[IO.File]::WriteAllText($softManifestPath, ($validManifestJson['mmd_bullet_soft-build-manifest.json'] -replace '"exitCode":\s*0', '"exitCode": 1'), [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-NativeBuildProvenance $nativeTestDir } 'exitCode is not 0'
[IO.File]::WriteAllText($softManifestPath, $validManifestJson['mmd_bullet_soft-build-manifest.json'], [Text.UTF8Encoding]::new($false))

# Native Negative 3: DLL SHA-256 mismatch.
$mikkManifestPath = Join-Path $provDir 'mmd_mikktspace-build-manifest.json'
[IO.File]::WriteAllText($mikkManifestPath, ($validManifestJson['mmd_mikktspace-build-manifest.json'] -replace '[0-9a-f]{64}', ('0' * 64)), [Text.UTF8Encoding]::new($false))
Assert-Rejected { Assert-NativeBuildProvenance $nativeTestDir } 'SHA-256 mismatch'
[IO.File]::WriteAllText($mikkManifestPath, $validManifestJson['mmd_mikktspace-build-manifest.json'], [Text.UTF8Encoding]::new($false))
Assert-NativeBuildProvenance $nativeTestDir
Write-Output 'Native build provenance positive and 3 negative checks passed.'

# Exercise Classic readiness and Modern-only cropping from a full publish directory.
$classicCropWork = Join-Path $work 'classic-modern-only-crop'
$classicFullPublish = Join-Path $classicCropWork 'full-publish'
$classicStagedPayload = Join-Path $classicCropWork 'staged-payload'
New-Item -ItemType Directory -Force -Path $classicFullPublish, $classicStagedPayload | Out-Null
[IO.File]::WriteAllText((Join-Path $classicFullPublish 'Mda.App.dll'), 'app-dll-body', [Text.UTF8Encoding]::new($false))
foreach ($hostFile in $classicHostFiles) {
    $hostPath = Join-Path $classicFullPublish ($classicHostDirectory + '/' + $hostFile)
    New-Item -ItemType Directory -Force -Path (Split-Path $hostPath) | Out-Null
    [IO.File]::WriteAllText($hostPath, "host-$hostFile", [Text.UTF8Encoding]::new($false))
}
$classicRuntimeRoot = Join-Path $classicFullPublish $classicRuntimeDirectory
foreach ($runtimeRel in ($classicNativeFiles + @(
    'licenses/Microsoft.DXSDK.D3DX/LICENSE.txt',
    'licenses/Microsoft.DXSDK.D3DX/NOTICE.md',
    'licenses/Microsoft.DXSDK.D3DX/README.md',
    'licenses/Microsoft.DXSDK.D3DX/Microsoft.DXSDK.D3DX.nuspec',
    'licenses/MikuDanceStudio/LICENSE'
))) {
    $runtimeFilePath = Join-Path $classicRuntimeRoot $runtimeRel
    New-Item -ItemType Directory -Force -Path (Split-Path $runtimeFilePath) | Out-Null
    [IO.File]::WriteAllText($runtimeFilePath, "classic-$runtimeRel", [Text.UTF8Encoding]::new($false))
}
$classicNativeSha = (Get-FileHash -LiteralPath (Join-Path $classicRuntimeRoot 'Mda.D3D9.Compatibility.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText(
    (Join-Path $classicRuntimeRoot 'provenance.json'),
    (@{
        schemaVersion = 1
        component = 'MDA.Classic'
        originalMmdOrMmeBinariesIncluded = $false
        native = @{ sha256 = $classicNativeSha }
    } | ConvertTo-Json -Depth 5),
    [Text.UTF8Encoding]::new($false)
)
$classicRuntimeEntries = @(Get-ChildItem -LiteralPath $classicRuntimeRoot -Recurse -File | Sort-Object FullName | ForEach-Object {
    [ordered]@{
        path = $_.FullName.Substring($classicRuntimeRoot.Length + 1).Replace('\', '/')
        bytes = $_.Length
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
})
$classicAppSha = (Get-FileHash -LiteralPath (Join-Path $classicFullPublish 'Mda.App.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText(
    (Join-Path $classicRuntimeRoot $classicRuntimeMarker),
    (@{
        schemaVersion = 1
        component = 'MDA.Classic'
        architecture = 'win-x64'
        productionReady = $true
        appSha256 = $classicAppSha
        files = $classicRuntimeEntries
    } | ConvertTo-Json -Depth 6),
    [Text.UTF8Encoding]::new($false)
)
if ((Get-ClassicRuntimeReadiness $classicFullPublish $false) -ne $false) {
    throw 'Expected Modern-only Get-ClassicRuntimeReadiness to return false for a full publish containing Classic directories.'
}
if ((Get-ClassicRuntimeReadiness $classicFullPublish $true) -ne $true) {
    throw 'Expected full Get-ClassicRuntimeReadiness to return true for a valid Classic publish.'
}
Assert-ClassicPayload $classicStagedPayload $false
foreach ($classicSubdir in $classicRuntimeDirectory, $classicHostDirectory) {
    $leakedDir = Join-Path $classicStagedPayload $classicSubdir
    New-Item -ItemType Directory -Force -Path $leakedDir | Out-Null
    [IO.File]::WriteAllText((Join-Path $leakedDir 'leaked.bin'), 'leaked', [Text.UTF8Encoding]::new($false))
    Assert-Rejected { Assert-ClassicPayload $classicStagedPayload $false } "Unselected Classic component is present: $([regex]::Escape($classicSubdir))"
    Remove-Item -LiteralPath $leakedDir -Recurse -Force
}
Assert-ClassicPayload $classicStagedPayload $false
Write-Output 'Classic readiness and Modern-only staging absence checks passed.'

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
    fsr = @(
        'fsr/amd_fidelityfx_loader_dx12.dll',
        'fsr/amd_fidelityfx_upscaler_dx12.dll',
        'licenses/fsr/LICENSE.md',
        'licenses/fsr/3rdpartynotice.md'
    )
    xess = @(
        'xess/libxess.dll',
        'licenses/xess/LICENSE.txt',
        'licenses/xess/third-party-programs.txt'
    )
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

    foreach ($pair in @('fsr', 'xess'), @('xess', 'fsr')) {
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
