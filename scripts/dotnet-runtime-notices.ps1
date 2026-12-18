#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Authoritative extraction and anti-contamination checks for the self-contained
# Microsoft.NETCore.App.Runtime.win-x64 runtimepack license and third-party notices.
# Never falls back to a .NET SDK installation root (.tools/dotnet or DOTNET_ROOT).

function Resolve-DotNetRuntimePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    $resolved = if ([IO.Path]::IsPathRooted($Path)) {
        $Path
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    }
    return [IO.Path]::GetFullPath($resolved).TrimEnd('\', '/')
}

function Get-DotNetRuntimeRepoRoot([string]$RepoRoot) {
    if ($RepoRoot) { return Resolve-DotNetRuntimePath $RepoRoot }
    return [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\', '/')
}

function Get-DotNetRuntimeNormalizedSha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-DotNetRuntimeNoticeManifest([string]$RepoRoot) {
    $root = Get-DotNetRuntimeRepoRoot $RepoRoot
    $manifestPath = Join-Path $root 'tools/dotnet-runtime/manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Missing .NET runtime notice manifest: $manifestPath"
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 1) {
        throw "Unsupported .NET runtime notice manifest schemaVersion: $($manifest.schemaVersion)"
    }
    if ([string]::IsNullOrWhiteSpace([string]$manifest.runtimePackId) -or
        [string]::IsNullOrWhiteSpace([string]$manifest.runtimePackVersion) -or
        $null -eq $manifest.files -or
        $null -eq $manifest.files.'LICENSE.TXT' -or
        $null -eq $manifest.files.'THIRD-PARTY-NOTICES.TXT') {
        throw "Incomplete .NET runtime notice manifest: $manifestPath"
    }
    return $manifest
}

function Assert-DotNetRuntimeNoticeContent {
    param(
        [Parameter(Mandatory = $true)][string]$LicensePath,
        [Parameter(Mandatory = $true)][string]$NoticePath,
        [Parameter(Mandatory = $true)][object]$Manifest
    )
    if (-not (Test-Path -LiteralPath $LicensePath -PathType Leaf)) {
        throw "Missing .NET runtimepack LICENSE.TXT: $LicensePath"
    }
    if (-not (Test-Path -LiteralPath $NoticePath -PathType Leaf)) {
        throw "Missing .NET runtimepack THIRD-PARTY-NOTICES.TXT: $NoticePath"
    }

    $blocked = @($Manifest.blockedSdkRootDigests | ForEach-Object { ([string]$_).ToLowerInvariant() })
    $licenseSha = Get-DotNetRuntimeNormalizedSha256 $LicensePath
    $noticeSha = Get-DotNetRuntimeNormalizedSha256 $NoticePath

    if ($blocked -contains $licenseSha) {
        throw "Blocked .NET SDK-root LICENSE detected (SHA-256 $licenseSha): $LicensePath"
    }
    if ($blocked -contains $noticeSha) {
        throw "Blocked .NET SDK-root ThirdPartyNotices detected (SHA-256 $noticeSha): $NoticePath"
    }

    $licenseText = Get-Content -LiteralPath $LicensePath -Raw -Encoding UTF8
    foreach ($forbidden in @($Manifest.files.'LICENSE.TXT'.forbiddenMarkers)) {
        if ($licenseText.IndexOf([string]$forbidden, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            throw "Forbidden SDK license marker '$forbidden' detected in .NET runtime license: $LicensePath"
        }
    }
    foreach ($required in @($Manifest.files.'LICENSE.TXT'.requiredMarkers)) {
        if ($licenseText.IndexOf([string]$required, [StringComparison]::Ordinal) -lt 0) {
            throw "Required MIT marker '$required' missing from .NET runtime license: $LicensePath"
        }
    }

    return [pscustomobject]@{
        LicenseBytes = [long](Get-Item -LiteralPath $LicensePath).Length
        LicenseSha256 = $licenseSha
        NoticeBytes = [long](Get-Item -LiteralPath $NoticePath).Length
        NoticeSha256 = $noticeSha
    }
}

function Test-DotNetRuntimePinMatch {
    param(
        [Parameter(Mandatory = $true)][string]$RuntimePackVersion,
        [Parameter(Mandatory = $true)][object]$VerifiedNotices,
        [Parameter(Mandatory = $true)][object]$Manifest
    )
    $pinnedLicense = $Manifest.files.'LICENSE.TXT'
    $pinnedNotice = $Manifest.files.'THIRD-PARTY-NOTICES.TXT'
    return (
        ($RuntimePackVersion -ceq [string]$Manifest.runtimePackVersion) -and
        ($VerifiedNotices.LicenseBytes -eq [long]$pinnedLicense.bytes) -and
        ($VerifiedNotices.LicenseSha256 -ieq [string]$pinnedLicense.sha256) -and
        ($VerifiedNotices.NoticeBytes -eq [long]$pinnedNotice.bytes) -and
        ($VerifiedNotices.NoticeSha256 -ieq [string]$pinnedNotice.sha256)
    )
}

function Assert-NoConflictingRootRuntimeNotices {
    param(
        [Parameter(Mandatory = $true)][string]$RootDirectory,
        [Parameter(Mandatory = $true)][string]$ExpectedLicenseSha256,
        [Parameter(Mandatory = $true)][string]$ExpectedNoticeSha256,
        [Parameter(Mandatory = $true)][object]$Manifest
    )
    if (-not (Test-Path -LiteralPath $RootDirectory -PathType Container)) { return }
    $blocked = @($Manifest.blockedSdkRootDigests | ForEach-Object { ([string]$_).ToLowerInvariant() })
    foreach ($file in Get-ChildItem -LiteralPath $RootDirectory -File) {
        $name = $file.Name
        # Keep MDA's own root THIRD_PARTY_NOTICES.md distinct from .NET runtime notices.
        if ($name -ieq 'THIRD_PARTY_NOTICES.md') { continue }

        if ($name -ieq 'LICENSE') {
            $sha = Get-DotNetRuntimeNormalizedSha256 $file.FullName
            if ($blocked -contains $sha) {
                throw "Blocked .NET SDK-root license contaminates root directory: $($file.Name)"
            }
            $text = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8
            foreach ($forbidden in @($Manifest.files.'LICENSE.TXT'.forbiddenMarkers)) {
                if ($text.IndexOf([string]$forbidden, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    throw "Forbidden SDK license marker contaminates root file: $($file.Name)"
                }
            }
            continue
        }

        if ($name -imatch '^LICENSE\.(txt|md)$') {
            $sha = Get-DotNetRuntimeNormalizedSha256 $file.FullName
            if ($blocked -contains $sha -or $sha -ine $ExpectedLicenseSha256) {
                throw "Root directory contains conflicting or SDK-root .NET LICENSE file: $($file.Name)"
            }
            continue
        }

        if ($name -imatch '^(THIRD-PARTY-NOTICES|ThirdPartyNotices)(\.(txt|md))?$') {
            $sha = Get-DotNetRuntimeNormalizedSha256 $file.FullName
            if ($blocked -contains $sha -or $sha -ine $ExpectedNoticeSha256) {
                throw "Root directory contains conflicting or SDK-root .NET notice file: $($file.Name)"
            }
        }
    }
}

function Export-DotNetRuntimeNotices {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][object]$Deps,
        [Parameter(Mandatory = $true)][object]$RuntimeConfig,
        [Parameter(Mandatory = $true)][string]$NugetPackages,
        [Parameter(Mandatory = $true)][string]$PublishedRoot,
        [Parameter(Mandatory = $true)][string]$PayloadRoot,
        [string]$RepoRoot,
        [switch]$RequirePinnedPatch
    )

    $repo = Get-DotNetRuntimeRepoRoot $RepoRoot
    $manifest = Get-DotNetRuntimeNoticeManifest $repo
    $runtimePackId = [string]$manifest.runtimePackId
    $escapedId = [regex]::Escape($runtimePackId)

    $runtimePackEntries = @($Deps.libraries.PSObject.Properties | Where-Object {
        $null -ne $_.Value -and
        $_.Value.PSObject.Properties.Match('type').Count -gt 0 -and
        [string]$_.Value.type -ceq 'runtimepack' -and
        $_.Name -cmatch "^runtimepack\.$escapedId/(.+)$"
    })
    if ($runtimePackEntries.Count -ne 1) {
        throw "Expected exactly one $runtimePackId runtimepack entry in Mda.App.deps.json (found $($runtimePackEntries.Count))."
    }
    $null = $runtimePackEntries[0].Name -cmatch "^runtimepack\.$escapedId/(.+)$"
    $actualRuntimeVer = $Matches[1]

    $includedFrameworks = @()
    if ($null -ne $RuntimeConfig -and
        $RuntimeConfig.PSObject.Properties.Match('runtimeOptions').Count -gt 0 -and
        $null -ne $RuntimeConfig.runtimeOptions -and
        $RuntimeConfig.runtimeOptions.PSObject.Properties.Match('includedFrameworks').Count -gt 0) {
        $includedFrameworks = @($RuntimeConfig.runtimeOptions.includedFrameworks)
    }
    $netCoreFramework = @($includedFrameworks | Where-Object { [string]$_.name -ceq 'Microsoft.NETCore.App' })
    if ($netCoreFramework.Count -ne 1 -or [string]$netCoreFramework[0].version -cne $actualRuntimeVer) {
        throw "Mda.App.runtimeconfig.json includedFrameworks Microsoft.NETCore.App version does not match deps.json runtimepack ($actualRuntimeVer)."
    }

    $pkgRoot = Resolve-DotNetRuntimePath $NugetPackages
    if (-not $pkgRoot -or -not (Test-Path -LiteralPath $pkgRoot -PathType Container)) {
        throw "NuGet packages cache directory missing for .NET runtimepack notices: $NugetPackages"
    }
    $packDir = Join-Path (Join-Path $pkgRoot $runtimePackId.ToLowerInvariant()) $actualRuntimeVer
    if (-not (Test-Path -LiteralPath $packDir -PathType Container)) {
        throw "Authoritative .NET runtimepack directory not found in NuGet cache (SDK root fallback is forbidden): $packDir"
    }

    $nuspecPath = Join-Path $packDir ($runtimePackId.ToLowerInvariant() + '.nuspec')
    if (-not (Test-Path -LiteralPath $nuspecPath -PathType Leaf)) {
        throw "Missing .NET runtimepack .nuspec: $nuspecPath"
    }
    [xml]$nuspec = Get-Content -LiteralPath $nuspecPath -Raw -Encoding UTF8
    $licenseNode = $nuspec.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]/*[local-name()="license"]')
    if ($null -eq $licenseNode -or
        $licenseNode.GetAttribute('type') -cne 'expression' -or
        $licenseNode.InnerText.Trim() -cne [string]$manifest.expectedLicenseExpression) {
        throw "Unexpected .NET runtimepack .nuspec license expression (expected $($manifest.expectedLicenseExpression)): $nuspecPath"
    }
    $repoNode = $nuspec.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]/*[local-name()="repository"]')
    $upstreamCommit = if ($null -ne $repoNode) { [string]$repoNode.GetAttribute('commit') } else { '' }

    $sourceLicense = Join-Path $packDir 'LICENSE.TXT'
    $sourceNotice = Join-Path $packDir 'THIRD-PARTY-NOTICES.TXT'
    $verified = Assert-DotNetRuntimeNoticeContent -LicensePath $sourceLicense -NoticePath $sourceNotice -Manifest $manifest

    Assert-NoConflictingRootRuntimeNotices `
        -RootDirectory $PublishedRoot `
        -ExpectedLicenseSha256 $verified.LicenseSha256 `
        -ExpectedNoticeSha256 $verified.NoticeSha256 `
        -Manifest $manifest

    $pinMatched = Test-DotNetRuntimePinMatch `
        -RuntimePackVersion $actualRuntimeVer `
        -VerifiedNotices $verified `
        -Manifest $manifest
    if ($RequirePinnedPatch -and -not $pinMatched) {
        throw "Formal release requires pinned .NET runtimepack $($manifest.runtimePackVersion) with exact notice digests (actual version: $actualRuntimeVer)."
    }
    if (-not $pinMatched) {
        Write-Warning "Using rolled-forward or non-pinned .NET runtimepack $actualRuntimeVer (pinned: $($manifest.runtimePackVersion)); formal release requires exact pin match."
    }

    $globalJsonPath = Join-Path $repo 'global.json'
    $globalSdkVersion = ''
    $globalRollForward = ''
    if (Test-Path -LiteralPath $globalJsonPath -PathType Leaf) {
        $globalJson = Get-Content -LiteralPath $globalJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -ne $globalJson.sdk) {
            $globalSdkVersion = [string]$globalJson.sdk.version
            $globalRollForward = [string]$globalJson.sdk.rollForward
        }
    }

    $targetDir = Join-Path $PayloadRoot 'licenses/dotnet-runtime'
    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
    foreach ($pair in @(
        @{ Source = $sourceLicense; Dest = (Join-Path $targetDir 'LICENSE.TXT'); Sha256 = $verified.LicenseSha256 },
        @{ Source = $sourceNotice; Dest = (Join-Path $targetDir 'THIRD-PARTY-NOTICES.TXT'); Sha256 = $verified.NoticeSha256 }
    )) {
        if (Test-Path -LiteralPath $pair.Dest) { throw "Refusing to overwrite: $($pair.Dest)" }
        Copy-Item -LiteralPath $pair.Source -Destination $pair.Dest
        if ((Get-DotNetRuntimeNormalizedSha256 $pair.Dest) -ine $pair.Sha256) {
            throw "Distribution SHA256 mismatch: $($pair.Dest)"
        }
    }

    $collection = [ordered]@{
        schemaVersion = 1
        sourceKind = 'runtimepack-nuget'
        runtimePackId = $runtimePackId
        runtimePackVersion = $actualRuntimeVer
        upstreamCommit = $upstreamCommit
        pinnedVersion = [string]$manifest.runtimePackVersion
        pinMatched = $pinMatched
        sdkRootContaminationBlocked = $true
        globalJsonSdkVersion = $globalSdkVersion
        globalJsonRollForward = $globalRollForward
        files = @(
            [ordered]@{
                name = 'LICENSE.TXT'
                bytes = $verified.LicenseBytes
                sha256 = $verified.LicenseSha256
            },
            [ordered]@{
                name = 'THIRD-PARTY-NOTICES.TXT'
                bytes = $verified.NoticeBytes
                sha256 = $verified.NoticeSha256
            }
        )
        missingPublishedRuntimeLicense = $false
        missingPublishedRuntimeNotice = $false
    }
    $collectionPath = Join-Path $targetDir 'collection.json'
    if (Test-Path -LiteralPath $collectionPath) { throw "Refusing to overwrite: $collectionPath" }
    [IO.File]::WriteAllText(
        $collectionPath,
        (($collection | ConvertTo-Json -Depth 10) + "`n"),
        [Text.UTF8Encoding]::new($false)
    )
    return $collection
}

function Assert-DotNetRuntimeNotices {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [string]$RepoRoot,
        [switch]$RequirePinnedPatch
    )

    $repo = Get-DotNetRuntimeRepoRoot $RepoRoot
    $manifest = Get-DotNetRuntimeNoticeManifest $repo
    $resolvedDirectory = Resolve-DotNetRuntimePath $Directory
    $runtimeDir = Join-Path $resolvedDirectory 'licenses/dotnet-runtime'
    if (-not (Test-Path -LiteralPath $runtimeDir -PathType Container)) {
        throw "Missing .NET runtime notices directory: $runtimeDir"
    }

    $collectionPath = Join-Path $runtimeDir 'collection.json'
    if (-not (Test-Path -LiteralPath $collectionPath -PathType Leaf)) {
        throw "Missing .NET runtime notices collection.json: $collectionPath"
    }
    $collection = Get-Content -LiteralPath $collectionPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($collection.schemaVersion -ne 1 -or
        [string]$collection.sourceKind -cne 'runtimepack-nuget' -or
        $collection.sdkRootContaminationBlocked -ne $true -or
        $collection.missingPublishedRuntimeLicense -ne $false -or
        $collection.missingPublishedRuntimeNotice -ne $false) {
        throw "Invalid .NET runtime notices collection metadata: $collectionPath"
    }

    $allowedNames = @('collection.json', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')
    foreach ($diskFile in Get-ChildItem -LiteralPath $runtimeDir -Recurse -File) {
        $rel = $diskFile.FullName.Substring($runtimeDir.Length + 1).Replace('\', '/')
        if ($allowedNames -cnotcontains $rel) {
            throw "Unlisted file in licenses/dotnet-runtime: $rel"
        }
    }

    $licensePath = Join-Path $runtimeDir 'LICENSE.TXT'
    $noticePath = Join-Path $runtimeDir 'THIRD-PARTY-NOTICES.TXT'
    $verified = Assert-DotNetRuntimeNoticeContent -LicensePath $licensePath -NoticePath $noticePath -Manifest $manifest

    $recordedByName = @{}
    foreach ($entry in @($collection.files)) {
        $recordedByName[[string]$entry.name] = $entry
    }
    if (-not $recordedByName.ContainsKey('LICENSE.TXT') -or -not $recordedByName.ContainsKey('THIRD-PARTY-NOTICES.TXT')) {
        throw "Incomplete files list in licenses/dotnet-runtime/collection.json: $collectionPath"
    }
    if ([long]$recordedByName['LICENSE.TXT'].bytes -ne $verified.LicenseBytes -or
        [string]$recordedByName['LICENSE.TXT'].sha256 -ine $verified.LicenseSha256) {
        throw "Staged .NET runtime LICENSE.TXT does not match collection.json."
    }
    if ([long]$recordedByName['THIRD-PARTY-NOTICES.TXT'].bytes -ne $verified.NoticeBytes -or
        [string]$recordedByName['THIRD-PARTY-NOTICES.TXT'].sha256 -ine $verified.NoticeSha256) {
        throw "Staged .NET runtime THIRD-PARTY-NOTICES.TXT does not match collection.json."
    }

    $actualPinMatched = Test-DotNetRuntimePinMatch `
        -RuntimePackVersion ([string]$collection.runtimePackVersion) `
        -VerifiedNotices $verified `
        -Manifest $manifest
    if ([bool]$collection.pinMatched -ne $actualPinMatched) {
        throw "collection.json pinMatched flag ($($collection.pinMatched)) conflicts with actual runtimepack pin state ($actualPinMatched)."
    }
    if ($RequirePinnedPatch -and -not $actualPinMatched) {
        throw "Formal release requires pinned .NET runtimepack $($manifest.runtimePackVersion) with exact notice digests."
    }

    Assert-NoConflictingRootRuntimeNotices `
        -RootDirectory $resolvedDirectory `
        -ExpectedLicenseSha256 $verified.LicenseSha256 `
        -ExpectedNoticeSha256 $verified.NoticeSha256 `
        -Manifest $manifest

    return $collection
}

function Assert-PublishedDotNetRuntimePin {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$PublishedDirectory,
        [string]$RepoRoot
    )

    $repo = Get-DotNetRuntimeRepoRoot $RepoRoot
    $manifest = Get-DotNetRuntimeNoticeManifest $repo
    $resolvedPublished = Resolve-DotNetRuntimePath $PublishedDirectory
    $depsPath = Join-Path $resolvedPublished 'Mda.App.deps.json'
    $runtimeCfgPath = Join-Path $resolvedPublished 'Mda.App.runtimeconfig.json'
    if (-not (Test-Path -LiteralPath $depsPath -PathType Leaf)) {
        throw "Missing published Mda.App.deps.json: $depsPath"
    }
    if (-not (Test-Path -LiteralPath $runtimeCfgPath -PathType Leaf)) {
        throw "Missing published Mda.App.runtimeconfig.json: $runtimeCfgPath"
    }

    $deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $runtimeCfg = Get-Content -LiteralPath $runtimeCfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $runtimePackId = [string]$manifest.runtimePackId
    $expectedVersion = [string]$manifest.runtimePackVersion
    $escapedId = [regex]::Escape($runtimePackId)

    $runtimePackEntries = @($deps.libraries.PSObject.Properties | Where-Object {
        $null -ne $_.Value -and
        $_.Value.PSObject.Properties.Match('type').Count -gt 0 -and
        [string]$_.Value.type -ceq 'runtimepack' -and
        $_.Name -cmatch "^runtimepack\.$escapedId/(.+)$"
    })
    if ($runtimePackEntries.Count -ne 1) {
        throw "Expected exactly one $runtimePackId runtimepack entry in Mda.App.deps.json (found $($runtimePackEntries.Count))."
    }
    $null = $runtimePackEntries[0].Name -cmatch "^runtimepack\.$escapedId/(.+)$"
    $actualVersion = $Matches[1]
    if ($actualVersion -cne $expectedVersion) {
        throw "Published .NET runtimepack version mismatch: expected $runtimePackId/$expectedVersion (from tools/dotnet-runtime/manifest.json), actual $actualVersion."
    }

    $includedFrameworks = @()
    if ($null -ne $runtimeCfg -and
        $runtimeCfg.PSObject.Properties.Match('runtimeOptions').Count -gt 0 -and
        $null -ne $runtimeCfg.runtimeOptions -and
        $runtimeCfg.runtimeOptions.PSObject.Properties.Match('includedFrameworks').Count -gt 0) {
        $includedFrameworks = @($runtimeCfg.runtimeOptions.includedFrameworks)
    }
    $netCoreFramework = @($includedFrameworks | Where-Object { [string]$_.name -ceq 'Microsoft.NETCore.App' })
    if ($netCoreFramework.Count -ne 1 -or [string]$netCoreFramework[0].version -cne $expectedVersion) {
        $foundVer = if ($netCoreFramework.Count -eq 1) { [string]$netCoreFramework[0].version } else { '<missing>' }
        throw "Published Mda.App.runtimeconfig.json Microsoft.NETCore.App version mismatch: expected $expectedVersion, actual $foundVer."
    }

    return [pscustomobject]@{
        RuntimePackId = $runtimePackId
        RuntimePackVersion = $actualVersion
    }
}
