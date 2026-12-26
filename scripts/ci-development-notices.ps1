# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# The development artifact is a runnable publish directory, not the installer.
. (Join-Path $PSScriptRoot 'installer-components.ps1')
. (Join-Path $PSScriptRoot 'distribution-notices.ps1')

function Get-DevelopmentFiles([string]$Root) {
    if ((Get-Item -LiteralPath $Root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Development reparse point: $Root"
    }
    $files = [Collections.Generic.Dictionary[string, IO.FileInfo]]::new([StringComparer]::Ordinal)
    foreach ($item in Get-ChildItem -LiteralPath $Root -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Development reparse point: $($item.FullName)"
        }
        if (!$item.PSIsContainer) {
            $path = [IO.Path]::GetRelativePath($Root, $item.FullName).Replace('\', '/')
            $files.Add($path, $item)
        }
    }
    return $files
}

function Get-DevelopmentIdentities([string]$MetadataDirectory, [string]$Commit) {
    $meta = Get-Content -LiteralPath (Join-Path $MetadataDirectory 'installer-meta.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $manifest = Join-Path $MetadataDirectory 'package-manifest.json'
    if ($Commit -cnotmatch '^[0-9a-f]{40}$' -or $meta.commit -cne $Commit) {
        throw 'Development notices require the same build commit.'
    }
    Assert-DistributionFile $manifest $meta.packageManifestSha256
    $expected = @{}
    foreach ($row in (Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json).files) {
        # Installer-specific documents are not sources for the development ZIP.
        if ($row.path -cin @('release-acceptance.json', 'CHANGELOG.md', 'RELEASE_NOTES.md')) { continue }
        $expected.Add($row.path, $row)
    }
    return $expected
}

function Assert-DevelopmentFiles($Files, $Expected, [switch]$AllowSymbols) {
    foreach ($path in $Files.Keys) {
        $file = $Files[$path]
        if ($AllowSymbols -and $path -cmatch '^([^/]+)\.pdb$' -and $Expected.ContainsKey($Matches[1] + '.dll')) {
            continue
        }
        $row = $Expected[$path]
        if (!$row -or $path -cne $row.path -or $file.Length -ne $row.bytes -or
            (Get-PackagingSha256 $file.FullName) -ine $row.sha256) {
            throw "Unexpected or conflicting development file: $path"
        }
    }
}

function Assert-DevelopmentLinks($Files) {
    # Follow only local references in the two identical notice trees. Never use
    # Markdown as a copy list or accept a case-insensitive match in a ZIP.
    foreach ($prefix in '', 'licenses/MDA/') {
        foreach ($doc in 'LICENSING.md', 'THIRD_PARTY_NOTICES.md', 'third_party/nanoem-pmm/LICENSE.md') {
            $file = $Files[$prefix + $doc]
            if (!$file) { throw "Missing development document: $prefix$doc" }
            $text = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8
            foreach ($match in [regex]::Matches($text, '\]\(([^)]*)\)')) {
                $link = $match.Groups[1].Value
                if ($link -match '^(https?://|#)') { continue }
                $relative = $doc.Substring(0, $doc.LastIndexOf('/') + 1) + $link
                $target = $prefix + $relative
                if ($link -cnotmatch '^[a-zA-Z0-9_.-]+(/[a-zA-Z0-9_.-]+)*$' -or
                    !$Files.ContainsKey($target)) {
                    throw "Broken development notice link: $prefix$doc -> $link"
                }
            }
        }
    }
}

function Assert-DevelopmentDestinations([string]$Published, $Additions) {
    foreach ($path in $Additions.Keys) {
        if ($path -in 'licenses/NuGet/package-notices.json', 'licenses/NuGet/packages.lock.json', 'licenses/dotnet-runtime/collection.json') {
            if (!(Test-NoHostAbsolutePathText ([IO.File]::ReadAllText($Additions[$path].FullName)))) {
                throw "Host path in development metadata: $path"
            }
        }
        # NuGet exporters can discover new files by name. Require review before
        # including new kinds of package content in the development artifact.
        if ($path -like 'licenses/NuGet/*' -and
            $path -notmatch '^licenses/NuGet/(package-notices|packages\.lock)\.json$' -and
            $path -notmatch '^licenses/NuGet/[^/]+/[^/]+/metadata/[^/]+\.nuspec$' -and
            $path -notmatch '^licenses/NuGet/[^/]+/[^/]+/texts/(LICENSE/)?(LICENSE|THIRD-PARTY-NOTICES)(\.txt)?$') {
            throw "Unapproved development notice: $path"
        }
        $destination = Join-Path $Published $path
        if (Test-Path -LiteralPath $destination -PathType Container) {
            throw "Directory blocks development notice: $path"
        }
        for ($dir = Split-Path $destination; $dir -and $dir -ne $Published; $dir = Split-Path $dir) {
            if (Test-Path -LiteralPath $dir -PathType Leaf) { throw "File blocks development notice: $path" }
        }
    }
}

function Copy-DevelopmentNotices([string]$Published, [string]$Notices, $Expected) {
    $original = Get-DevelopmentFiles $Published
    $additions = Get-DevelopmentFiles $Notices
    Assert-DevelopmentFiles $original $Expected -AllowSymbols
    Assert-DevelopmentFiles $additions $Expected
    # Do not derive a source or destination from a manifest entry. Only the
    # controlled export can supply files, and it must agree with this publish.
    foreach ($path in $Expected.Keys) {
        if (!$original.ContainsKey($path) -and !$additions.ContainsKey($path)) {
            throw "Missing development file: $path"
        }
    }
    Assert-DevelopmentDestinations $Published $additions
    Assert-DevelopmentLinks $additions
    foreach ($path in $additions.Keys) {
        Copy-IdempotentLegalFile $additions[$path].FullName (Join-Path $Published $path)
    }
    $actual = Get-DevelopmentFiles $Published
    Assert-DevelopmentFiles $actual $Expected -AllowSymbols
    foreach ($path in @($Expected.Keys) + @($original.Keys)) {
        if (!$actual.ContainsKey($path)) { throw "Missing development file: $path" }
    }
    Assert-DevelopmentLinks $actual
}

function Publish-DevelopmentNotices {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$PublishedDirectory,
        [Parameter(Mandatory)][string]$MetadataDirectory,
        [Parameter(Mandatory)][string]$NugetPackages,
        [Parameter(Mandatory)][string]$Commit
    )
    $repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
    $expected = Get-DevelopmentIdentities $MetadataDirectory $Commit
    # Bind the dependency graph before allowing it to drive NuGet lookup.
    foreach ($path in 'Mda.App.deps.json', 'Mda.App.runtimeconfig.json') {
        Assert-DistributionFile (Join-Path $published $path) $expected[$path].sha256
    }
    $app = Assert-SelfContainedWinX64Publish $published
    $notices = Join-Path ([IO.Path]::GetTempPath()) ('development-notices-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $notices | Out-Null
    try {
        Copy-EditorNoticeDocuments $repo $notices
        foreach ($path in Get-SharedSourceNoticeList $mikuDanceStudioNotice) {
            Copy-IdempotentLegalFile (Join-Path $repo $path) (Join-Path $notices "licenses/source/$path")
        }
        Copy-IdempotentLegalFile (Join-Path $repo 'tools/dxc/manifest.json') (Join-Path $notices 'tools/dxc/upstream-manifest.json')
        # These packages share repository texts outside the NuGet inventory.
        # SukiUI is already covered by Get-SharedSourceNoticeList.
        foreach ($path in 'src/Yukiori.Physics.Bepu/LICENSE.Bepu.txt', 'src/Mda.App/LICENSE.Pfim.txt',
                          'src/Yukiori.Formats/LICENSE.SharpZipLib.txt') {
            $name = [IO.Path]::GetFileName($path)
            Assert-DistributionFile (Join-Path $published $name) (Get-PackagingSha256 (Join-Path $repo $path))
        }
        $inventory = Export-NuGetPackageNotices -Deps $app.Deps -NugetPackages $NugetPackages -PayloadRoot $notices -RepoRoot $repo
        foreach ($row in $inventory) {
            if ($row.packageCacheMissing -or !$row.collectedMetadataFiles) {
                throw "Missing package metadata: $($row.id)/$($row.version)"
            }
        }
        $null = Export-DotNetRuntimeNotices -Deps $app.Deps -RuntimeConfig $app.RuntimeConfig `
            -NugetPackages $NugetPackages -PublishedRoot $published -PayloadRoot $notices -RepoRoot $repo -RequirePinnedPatch
        Copy-DevelopmentNotices $published $notices $expected
        Assert-DistributionNotices $published
        Assert-UpscalingCrtProvenance $published
        Assert-ClassicPayload $published $true
    } finally {
        Remove-Item -LiteralPath $notices -Recurse -Force
    }
}
