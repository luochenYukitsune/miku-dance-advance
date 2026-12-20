#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Shared staging, dual-column accounting, and verification for verbatim upstream
# license/notice texts supplementing runtime NuGet packages whose .nupkg archives
# omit embedded license files.

$script:NuGetUpstreamRequiredIds = @(
    'UP-05', 'UP-06', 'UP-07', 'UP-08', 'UP-09',
    'UP-10', 'UP-11', 'UP-12', 'UP-13', 'UP-14'
)

# Hard-pinned upstream notice invariants so a truncated manifest cannot silently
# drop Avalonia NOTICE.md (MS-PL / BSD-3-Clause sub-components), either Avalonia
# copyright holder, or the Pictogrammers Material Design Icons Apache-2.0 notice.
$script:NuGetUpstreamMandatoryPins = @(
    @{
        Path = 'UP-06/LICENSE.MaterialDesignIcons'
        Bytes = 1012
        Sha256 = 'f3bc8715bad84b26396bb42d2abd11f919cf58163be158eab79ecbaabf84cdf2'
        RequiredMarkers = @('Pictogrammers Free License', 'Icons: Apache 2.0', 'Code: MIT')
    },
    @{
        Path = 'UP-08/NOTICE.md'
        Bytes = 18076
        Sha256 = '0e1ecea8b94eaacec8ade631994149d678940d05163b21d6f4be3d5dccb0a08d'
        RequiredMarkers = @('Silverlight Toolkit', 'Metsys.Bson', 'EllipticalArc.java', 'Chromium', 'Flutter')
    },
    @{
        Path = 'UP-08/licence.md'
        Bytes = 1096
        Sha256 = '213814d306090074d234d760239ff0f67eb9b8d20eefb4d5631bb39dbe0b769b'
        RequiredMarkers = @("Copyright (c) AvaloniaUI O$([char]0x00DC)")
    },
    @{
        Path = 'UP-09/licence.md'
        Bytes = 1114
        Sha256 = 'dafb7de77796bf6adf2544f7b27560f41b11b5be4391b2324e5a6fb335888ecd'
        RequiredMarkers = @('Copyright (c) .NET Foundation and Contributors')
    }
)

function Resolve-NuGetNormalizedPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    $resolved = if ([IO.Path]::IsPathRooted($Path)) {
        $Path
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    }
    return [IO.Path]::GetFullPath($resolved).TrimEnd('\', '/')
}

function Get-NuGetUpstreamRepoRoot([string]$RepoRoot) {
    if ($RepoRoot) { return Resolve-NuGetNormalizedPath $RepoRoot }
    return [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\', '/')
}

function Get-NuGetUpstreamNoticeManifest([string]$RepoRoot) {
    $root = Get-NuGetUpstreamRepoRoot $RepoRoot
    $manifestPath = Join-Path $root 'third_party/nuget-notices/manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Missing NuGet upstream notice manifest: $manifestPath"
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 1) {
        throw "Unsupported NuGet upstream notice manifest schemaVersion: $($manifest.schemaVersion)"
    }
    $entries = @($manifest.entries)
    if ($entries.Count -eq 0) { throw 'NuGet upstream notice manifest has no entries.' }
    $ids = @($entries | ForEach-Object { [string]$_.id })
    foreach ($requiredId in $script:NuGetUpstreamRequiredIds) {
        if ($ids -cnotcontains $requiredId) {
            throw "Incomplete NuGet upstream notice manifest: missing $requiredId"
        }
    }
    return $manifest
}

function Get-NuGetUpstreamNoticeFiles([string]$RepoRoot) {
    $root = Get-NuGetUpstreamRepoRoot $RepoRoot
    $archiveRoot = [IO.Path]::GetFullPath((Join-Path $root 'third_party/nuget-notices')).TrimEnd('\', '/')
    $manifest = Get-NuGetUpstreamNoticeManifest $root
    $seenPaths = @{}
    $seenExact = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $records = [Collections.Generic.List[object]]::new()

    foreach ($entry in @($manifest.entries)) {
        foreach ($file in @($entry.files)) {
            $rel = ([string]$file.path).Replace('\', '/')
            if ([string]::IsNullOrWhiteSpace($rel) -or [IO.Path]::IsPathRooted($rel) -or $rel.Contains('..')) {
                throw "Invalid NuGet upstream notice relative path: $rel"
            }
            if ($seenPaths.ContainsKey($rel)) {
                throw "Duplicate NuGet upstream notice path in manifest: $rel"
            }
            $source = Join-Path $archiveRoot $rel
            if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
                throw "Missing NuGet upstream notice source file: third_party/nuget-notices/$rel"
            }
            $actualBytes = (Get-Item -LiteralPath $source).Length
            if ($actualBytes -ne [long]$file.bytes) {
                throw "NuGet upstream notice byte count mismatch: third_party/nuget-notices/$rel (expected $($file.bytes), actual $actualBytes)"
            }
            $actualHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actualHash -ine [string]$file.sha256) {
                throw "NuGet upstream notice SHA256 mismatch: third_party/nuget-notices/$rel"
            }
            $record = [pscustomobject]@{
                UpstreamId = [string]$entry.id
                RelativePath = $rel
                SourcePath = $source
                RepoPath = [string]$file.repoPath
                Kind = [string]$file.kind
                Bytes = $actualBytes
                Sha256 = $actualHash
            }
            $seenPaths[$rel] = $record
            $null = $seenExact.Add($rel)
            $records.Add($record)
        }
    }

    foreach ($entry in @($manifest.entries)) {
        if ($entry.PSObject.Properties['sharedFiles'] -and $null -ne $entry.sharedFiles) {
            foreach ($shared in @($entry.sharedFiles)) {
                $rel = ([string]$shared.path).Replace('\', '/')
                if (-not $seenPaths.ContainsKey($rel)) {
                    throw "NuGet upstream sharedFile target missing from manifest: $rel"
                }
                $target = $seenPaths[$rel]
                if ($target.Bytes -ne [long]$shared.bytes -or $target.Sha256 -ine [string]$shared.sha256) {
                    throw "NuGet upstream sharedFile digest mismatch: $rel"
                }
            }
        }
    }

    foreach ($pin in $script:NuGetUpstreamMandatoryPins) {
        if (-not $seenPaths.ContainsKey($pin.Path)) {
            throw "Mandatory upstream notice missing from manifest: $($pin.Path)"
        }
        $pinned = $seenPaths[$pin.Path]
        if ($pinned.Bytes -ne $pin.Bytes -or $pinned.Sha256 -ine $pin.Sha256) {
            throw "Mandatory upstream notice digest mismatch: $($pin.Path)"
        }
    }

    foreach ($diskFile in Get-ChildItem -LiteralPath $archiveRoot -File -Recurse) {
        $rel = $diskFile.FullName.Substring($archiveRoot.Length + 1).Replace('\', '/')
        if ($rel -ceq 'manifest.json') { continue }
        if (-not $seenExact.Contains($rel)) {
            throw "Unlisted file in third_party/nuget-notices: $rel"
        }
    }

    return $records.ToArray()
}

function Get-NuGetUpstreamPackageIndex([object]$Manifest) {
    $index = @{}
    foreach ($entry in @($Manifest.entries)) {
        $licensePaths = [Collections.Generic.List[string]]::new()
        $noticePaths = [Collections.Generic.List[string]]::new()
        $companionPaths = [Collections.Generic.List[string]]::new()

        $allRefs = [Collections.Generic.List[object]]::new()
        foreach ($f in @($entry.files)) { $allRefs.Add($f) }
        if ($entry.PSObject.Properties['sharedFiles'] -and $null -ne $entry.sharedFiles) {
            foreach ($f in @($entry.sharedFiles)) { $allRefs.Add($f) }
        }
        foreach ($ref in $allRefs) {
            $stagedRel = 'licenses/NuGet-upstream/' + ([string]$ref.path).Replace('\', '/')
            switch ([string]$ref.kind) {
                'license' { if (-not $licensePaths.Contains($stagedRel)) { $licensePaths.Add($stagedRel) } }
                'notice' { if (-not $noticePaths.Contains($stagedRel)) { $noticePaths.Add($stagedRel) } }
                default { if (-not $companionPaths.Contains($stagedRel)) { $companionPaths.Add($stagedRel) } }
            }
        }

        foreach ($pkg in @($entry.packages)) {
            $key = ([string]$pkg.id).ToLowerInvariant() + '/' + [string]$pkg.version
            if ($index.ContainsKey($key)) {
                throw "Duplicate package mapping in third_party/nuget-notices/manifest.json: $key"
            }
            $index[$key] = [pscustomobject]@{
                UpstreamId = [string]$entry.id
                LicensePaths = $licensePaths.ToArray()
                NoticePaths = $noticePaths.ToArray()
                CompanionPaths = $companionPaths.ToArray()
            }
        }
    }
    return $index
}

function Copy-NuGetUpstreamNotices([string]$PayloadRoot, [string]$RepoRoot) {
    $root = Get-NuGetUpstreamRepoRoot $RepoRoot
    $files = @(Get-NuGetUpstreamNoticeFiles $root)
    $manifestSource = Join-Path $root 'third_party/nuget-notices/manifest.json'
    $manifestHash = (Get-FileHash -LiteralPath $manifestSource -Algorithm SHA256).Hash.ToLowerInvariant()
    $targetRoot = Join-Path $PayloadRoot 'licenses/NuGet-upstream'
    New-Item -ItemType Directory -Force -Path $targetRoot | Out-Null

    $manifestTarget = Join-Path $targetRoot 'manifest.json'
    if (Test-Path -LiteralPath $manifestTarget) { throw "Refusing to overwrite: $manifestTarget" }
    Copy-Item -LiteralPath $manifestSource -Destination $manifestTarget
    if ((Get-FileHash -LiteralPath $manifestTarget -Algorithm SHA256).Hash -ine $manifestHash) {
        throw "Distribution SHA256 mismatch: $manifestTarget"
    }

    foreach ($file in $files) {
        $target = Join-Path $targetRoot $file.RelativePath
        New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($target)) | Out-Null
        if (Test-Path -LiteralPath $target) { throw "Refusing to overwrite: $target" }
        Copy-Item -LiteralPath $file.SourcePath -Destination $target
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ine $file.Sha256) {
            throw "Distribution SHA256 mismatch: $target"
        }
    }
    return $files
}

function Get-PublishedNuGetLibraries([object]$Deps) {
    foreach ($entry in $Deps.libraries.PSObject.Properties | Sort-Object Name) {
        if ($entry.Value.type -notin @('package', 'runtimepack')) { continue }
        $separator = $entry.Name.LastIndexOf('/')
        if ($separator -lt 1 -or $separator -eq $entry.Name.Length - 1) {
            throw "Invalid published package identity: $($entry.Name)"
        }
        [pscustomobject]@{
            id = $entry.Name.Substring(0, $separator) -replace '^runtimepack\.', ''
            version = $entry.Name.Substring($separator + 1)
            publishedLibraryType = $entry.Value.type
            inventorySource = 'Mda.App.deps.json'
            runtimeTarget = $Deps.runtimeTarget.name
            contentHash = if ($entry.Value.PSObject.Properties['sha512']) { $entry.Value.sha512 } else { $null }
        }
    }
}

function Export-NuGetPackageNotices {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][object]$Deps,
        [string]$NugetPackages,
        [Parameter(Mandatory = $true)][string]$PayloadRoot,
        [string]$RepoRoot
    )

    $root = Get-NuGetUpstreamRepoRoot $RepoRoot
    $null = Copy-NuGetUpstreamNotices -PayloadRoot $PayloadRoot -RepoRoot $root
    $manifest = Get-NuGetUpstreamNoticeManifest $root
    $upstreamIndex = Get-NuGetUpstreamPackageIndex $manifest

    $pkgRoot = if ($NugetPackages -and (Test-Path -LiteralPath $NugetPackages -PathType Container)) {
        Resolve-NuGetNormalizedPath $NugetPackages
    } else {
        $null
    }

    $copyNoOverwrite = {
        param([string]$Src, [string]$Dst)
        New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($Dst)) | Out-Null
        if (Test-Path -LiteralPath $Dst) { throw "Refusing to overwrite: $Dst" }
        Copy-Item -LiteralPath $Src -Destination $Dst
    }

    $packageNotices = foreach ($library in Get-PublishedNuGetLibraries $Deps) {
        $packageId = $library.id
        $packageVersion = $library.version
        $directory = if ($pkgRoot) {
            [IO.Path]::GetFullPath((Join-Path (Join-Path $pkgRoot $packageId.ToLowerInvariant()) $packageVersion)).TrimEnd('\', '/')
        } else {
            $null
        }
        $licenses = @()
        $notices = @()
        $metadata = @()
        $declaredLicenseType = $null
        $declaredLicenseValue = $null
        $cacheExists = [bool]$directory -and (Test-Path -LiteralPath $directory -PathType Container)
        if ($cacheExists) {
            $files = @(Get-ChildItem -LiteralPath $directory -File -Recurse)
            $licenses = @($files | Where-Object { $_.Name -match '^(licen[cs]e|copying)' -and $_.Extension -ne '.nuspec' })
            $notices = @($files | Where-Object { $_.Name -match '^(notice|third[._ -]?party)' -and $_.Extension -ne '.nuspec' })
            $metadata = @($files | Where-Object { $_.Extension -eq '.nuspec' })
            foreach ($file in $metadata) {
                [xml]$specification = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8
                $licenseElement = $specification.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]/*[local-name()="license"]')
                if ($licenseElement) {
                    $declaredLicenseType = $licenseElement.GetAttribute('type')
                    $declaredLicenseValue = $licenseElement.InnerText
                    if ($declaredLicenseType -eq 'file') {
                        $licensePath = [IO.Path]::GetFullPath((Join-Path $directory $declaredLicenseValue))
                        if ($licensePath.StartsWith($directory + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
                            (Test-Path -LiteralPath $licensePath -PathType Leaf)) {
                            $licenses = @($licenses) + @(Get-Item -LiteralPath $licensePath)
                        }
                    }
                }
                & $copyNoOverwrite $file.FullName (Join-Path $PayloadRoot ('licenses/NuGet/' + $packageId + '/' + $packageVersion + '/metadata/' + $file.FullName.Substring($directory.Length + 1)))
            }
            $licenses = @($licenses | Sort-Object FullName -Unique)
            $licensePaths = @($licenses | ForEach-Object { $_.FullName })
            $notices = @($notices | Sort-Object FullName -Unique | Where-Object { $_.FullName -notin $licensePaths })
            foreach ($file in @($licenses) + @($notices)) {
                & $copyNoOverwrite $file.FullName (Join-Path $PayloadRoot ('licenses/NuGet/' + $packageId + '/' + $packageVersion + '/texts/' + $file.FullName.Substring($directory.Length + 1)))
            }
        }

        $lookupKey = $packageId.ToLowerInvariant() + '/' + $packageVersion
        $upstream = if ($upstreamIndex.ContainsKey($lookupKey)) { $upstreamIndex[$lookupKey] } else { $null }
        $upstreamLicensePaths = @(if ($upstream) { $upstream.LicensePaths })
        $upstreamNoticePaths = @(if ($upstream) { $upstream.NoticePaths })
        $upstreamCompanionPaths = @(if ($upstream) { $upstream.CompanionPaths })

        [ordered]@{
            id = $packageId
            version = $packageVersion
            publishedLibraryType = $library.publishedLibraryType
            inventorySource = $library.inventorySource
            runtimeTarget = $library.runtimeTarget
            contentHash = $library.contentHash
            collectedLicenseFiles = $licenses.Count
            collectedNoticeFiles = $notices.Count
            collectedMetadataFiles = $metadata.Count
            inPackageLicenseFiles = $licenses.Count
            inPackageNoticeFiles = $notices.Count
            upstreamSupplementId = if ($upstream) { $upstream.UpstreamId } else { $null }
            upstreamLicenseFiles = $upstreamLicensePaths.Count
            upstreamNoticeFiles = $upstreamNoticePaths.Count
            upstreamCompanionFiles = $upstreamCompanionPaths.Count
            missingInPackageLicenseText = ($licenses.Count -eq 0)
            missingLicenseText = ($licenses.Count -eq 0 -and $upstreamLicensePaths.Count -eq 0)
            packageCacheMissing = (-not $cacheExists)
            declaredLicenseType = $declaredLicenseType
            declaredLicenseValue = $declaredLicenseValue
            licenseFiles = @($licenses | ForEach-Object { $_.FullName.Substring($directory.Length + 1).Replace('\', '/') })
            noticeFiles = @($notices | ForEach-Object { $_.FullName.Substring($directory.Length + 1).Replace('\', '/') })
            metadataFiles = @($metadata | ForEach-Object { $_.FullName.Substring($directory.Length + 1).Replace('\', '/') })
            upstreamLicensePaths = $upstreamLicensePaths
            upstreamNoticePaths = $upstreamNoticePaths
            upstreamCompanionPaths = $upstreamCompanionPaths
        }
    }

    $nugetNoticeRoot = Join-Path $PayloadRoot 'licenses/NuGet'
    New-Item -ItemType Directory -Force -Path $nugetNoticeRoot | Out-Null
    [IO.File]::WriteAllText(
        (Join-Path $nugetNoticeRoot 'package-notices.json'),
        (ConvertTo-Json -InputObject @($packageNotices) -Depth 15),
        [Text.UTF8Encoding]::new($false)
    )
    & $copyNoOverwrite (Join-Path $root 'src/Mda.App/packages.lock.json') (Join-Path $nugetNoticeRoot 'packages.lock.json')
    return @($packageNotices)
}

# Re-read the staged dependency list. Checking only the rows supplied by the
# inventory cannot detect an omitted package or a stale inventory from another RID.
function Get-VerifiedNuGetNoticeInventory([string]$Directory) {
    $depsPath = Join-Path $Directory 'Mda.App.deps.json'
    $inventoryPath = Join-Path $Directory 'licenses/NuGet/package-notices.json'
    foreach ($path in $depsPath, $inventoryPath) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing distribution file: $path" }
    }
    $deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $expected = @{}
    foreach ($library in Get-PublishedNuGetLibraries $deps) {
        $key = "$($library.id)/$($library.version)"
        if ($expected.ContainsKey($key)) { throw "Duplicate published NuGet library: $key" }
        $expected[$key] = $library
    }
    if (-not $expected.Count) { throw 'No published NuGet libraries in Mda.App.deps.json' }

    $records = Get-Content -LiteralPath $inventoryPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $seen = @{}
    foreach ($row in $records) {
        $key = "$($row.id)/$($row.version)"
        if ($seen.ContainsKey($key)) { throw "Duplicate NuGet inventory entry: $key" }
        $seen[$key] = $true
        if (-not $expected.ContainsKey($key)) { throw "Unexpected NuGet inventory entry: $key" }
        foreach ($field in 'publishedLibraryType', 'inventorySource', 'runtimeTarget', 'contentHash') {
            if (-not [object]::Equals($expected[$key].$field, $row.$field)) {
                throw "NuGet inventory mismatch for $key ($field)"
            }
        }
    }
    foreach ($key in $expected.Keys) {
        if (-not $seen.ContainsKey($key)) { throw "Missing NuGet inventory entry: $key" }
    }
    return $records
}

function Assert-NuGetUpstreamNotices([string]$Directory, [string]$RepoRoot) {
    $root = Get-NuGetUpstreamRepoRoot $RepoRoot
    $expectedFiles = @(Get-NuGetUpstreamNoticeFiles $root)
    $manifest = Get-NuGetUpstreamNoticeManifest $root
    $resolvedDirectory = Resolve-NuGetNormalizedPath $Directory
    $stagedRoot = [IO.Path]::GetFullPath((Join-Path $resolvedDirectory 'licenses/NuGet-upstream')).TrimEnd('\', '/')
    if (-not (Test-Path -LiteralPath $stagedRoot -PathType Container)) {
        throw "Missing NuGet-upstream notices directory: $stagedRoot"
    }

    $sourceManifest = Join-Path $root 'third_party/nuget-notices/manifest.json'
    $stagedManifest = Join-Path $stagedRoot 'manifest.json'
    if (-not (Test-Path -LiteralPath $stagedManifest -PathType Leaf)) {
        throw "Missing distribution file: $stagedManifest"
    }
    $expectedManifestHash = (Get-FileHash -LiteralPath $sourceManifest -Algorithm SHA256).Hash
    if ((Get-FileHash -LiteralPath $stagedManifest -Algorithm SHA256).Hash -ine $expectedManifestHash) {
        throw "Distribution SHA256 mismatch: $stagedManifest"
    }

    $expectedSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in $expectedFiles) {
        $null = $expectedSet.Add($file.RelativePath)
        $stagedPath = Join-Path $stagedRoot $file.RelativePath
        if (-not (Test-Path -LiteralPath $stagedPath -PathType Leaf)) {
            throw "Missing distribution file: licenses/NuGet-upstream/$($file.RelativePath)"
        }
        $actualBytes = (Get-Item -LiteralPath $stagedPath).Length
        if ($actualBytes -ne $file.Bytes) {
            throw "Distribution SHA256 mismatch: licenses/NuGet-upstream/$($file.RelativePath)"
        }
        if ((Get-FileHash -LiteralPath $stagedPath -Algorithm SHA256).Hash -ine $file.Sha256) {
            throw "Distribution SHA256 mismatch: licenses/NuGet-upstream/$($file.RelativePath)"
        }
    }

    foreach ($pin in $script:NuGetUpstreamMandatoryPins) {
        $stagedPath = Join-Path $stagedRoot $pin.Path
        if (-not (Test-Path -LiteralPath $stagedPath -PathType Leaf)) {
            throw "Missing mandatory upstream notice: licenses/NuGet-upstream/$($pin.Path)"
        }
        if ((Get-FileHash -LiteralPath $stagedPath -Algorithm SHA256).Hash -ine $pin.Sha256) {
            throw "Mandatory upstream notice SHA256 mismatch: licenses/NuGet-upstream/$($pin.Path)"
        }
        $text = Get-Content -LiteralPath $stagedPath -Raw -Encoding UTF8
        foreach ($marker in $pin.RequiredMarkers) {
            if (-not $text.Contains($marker)) {
                throw "Mandatory upstream notice content marker missing ($marker): licenses/NuGet-upstream/$($pin.Path)"
            }
        }
    }

    foreach ($diskFile in Get-ChildItem -LiteralPath $stagedRoot -File -Recurse) {
        $rel = $diskFile.FullName.Substring($stagedRoot.Length + 1).Replace('\', '/')
        if ($rel -ceq 'manifest.json') { continue }
        if (-not $expectedSet.Contains($rel)) {
            throw "Unlisted file in licenses/NuGet-upstream: $rel"
        }
    }

    $records = Get-VerifiedNuGetNoticeInventory $resolvedDirectory
    $upstreamIndex = Get-NuGetUpstreamPackageIndex $manifest
    foreach ($row in $records) {
        $key = ([string]$row.id).ToLowerInvariant() + '/' + [string]$row.version
        if (-not $upstreamIndex.ContainsKey($key)) { continue }
        $expected = $upstreamIndex[$key]
        if ([string]$row.upstreamSupplementId -cne $expected.UpstreamId) {
            throw "package-notices.json missing or mismatched upstreamSupplementId for $($row.id)/$($row.version)"
        }
        if ([int]$row.upstreamLicenseFiles -lt @($expected.LicensePaths).Count -or [bool]$row.missingLicenseText) {
            throw "package-notices.json failed dual-column license coverage for $($row.id)/$($row.version)"
        }
        if ([int]$row.upstreamNoticeFiles -lt @($expected.NoticePaths).Count) {
            throw "package-notices.json missing upstream notice count for $($row.id)/$($row.version)"
        }
        $recordedLicenses = @($row.upstreamLicensePaths)
        foreach ($expectedPath in $expected.LicensePaths) {
            if ($recordedLicenses -cnotcontains $expectedPath -or
                -not (Test-Path -LiteralPath (Join-Path $resolvedDirectory $expectedPath) -PathType Leaf)) {
                throw "package-notices.json missing staged upstream license path ($expectedPath) for $($row.id)/$($row.version)"
            }
        }
        $recordedNotices = @($row.upstreamNoticePaths)
        foreach ($expectedPath in $expected.NoticePaths) {
            if ($recordedNotices -cnotcontains $expectedPath -or
                -not (Test-Path -LiteralPath (Join-Path $resolvedDirectory $expectedPath) -PathType Leaf)) {
                throw "package-notices.json missing staged upstream notice path ($expectedPath) for $($row.id)/$($row.version)"
            }
        }
    }
}
