# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# The same component manifest is read by Inno Setup at compile time.
param([string]$InstallerComponentManifest = (Join-Path $PSScriptRoot '../installer/components.ini'))
$installerComponentSections = @{}
$installerSection = $null
foreach ($line in Get-Content -LiteralPath $InstallerComponentManifest -Encoding UTF8) {
    if ($line -match '^\[([A-Za-z]+)\]$') {
        $installerSection = @{}
        $installerComponentSections[$Matches[1]] = $installerSection
    } elseif ($line -match '^([A-Za-z]+)=(.+)$' -and $null -ne $installerSection) {
        $installerSection[$Matches[1]] = $Matches[2]
    } elseif ($line -notmatch '^\s*(;.*)?$') {
        throw "Invalid installer component manifest entry: $line"
    }
}
$classic = $installerComponentSections.Classic
$script:classicRuntimeDirectory = $classic.RuntimeDirectory
$script:classicHostDirectory = $classic.HostDirectory
$script:classicRuntimeMarker = $classic.RuntimeMarker
$script:classicNativeFiles = @($classic.NativeFiles -split '\|')
$script:classicRuntimeFiles = @($classicRuntimeMarker) + $classicNativeFiles + @($classic.RuntimeFiles -split '\|')
$script:classicHostFiles = @($classic.HostAssembly, $classic.HostDependencies, $classic.RenderingAssembly)
$script:classicComponentRequiredFiles = @(
    foreach ($name in $classicRuntimeFiles) { "$classicRuntimeDirectory/$name" }
    foreach ($name in $classicHostFiles) { "$classicHostDirectory/$name" }
)
$script:mikuDanceStudioNotice = $installerComponentSections.Shared.MikuDanceStudioNotice

# Never ship a second editor entry from a reused publish directory.
function Test-ExcludedEditorBinary([string]$FileName) {
    return $FileName -match '^Mmd\.Modern\..+\.(exe|dll|deps\.json|runtimeconfig\.json)$' -or
        $FileName -match '^(Mmd\.Modern|Yukiori|Mda)\.(Demo|Smoke)\.'
}

function Get-InstallerFileComponent([string]$RelativePath) {
    $relative = $RelativePath.Replace('\', '/')
    $name = [IO.Path]::GetFileName($relative)
    if ($relative.StartsWith("$classicHostDirectory/", [StringComparison]::OrdinalIgnoreCase)) { return 'ClassicHost' }
    if ($name -in $classicHostFiles) {
        throw "Classic managed assemblies must be under classic-host/; invalid path: $RelativePath"
    }
    if ($relative.StartsWith("$classicRuntimeDirectory/", [StringComparison]::OrdinalIgnoreCase)) { return 'ClassicRuntime' }
    if ($name -in $classicNativeFiles) { return 'LooseClassicNative' }
    return 'Shared'
}

function Assert-ClassicPayload([string]$Root, [bool]$IncludeClassic) {
    if (-not $IncludeClassic) {
        foreach ($directory in $classicRuntimeDirectory, $classicHostDirectory) {
            if (Test-Path -LiteralPath (Join-Path $Root $directory)) {
                throw "Unselected Classic component is present: $directory"
            }
        }
        return
    }
    foreach ($relative in $classicComponentRequiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Root $relative) -PathType Leaf)) {
            throw "Required Classic payload file missing: $relative"
        }
    }
}
