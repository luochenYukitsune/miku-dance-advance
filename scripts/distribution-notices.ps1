# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Shared checks for the test relay, Windows publish and installer staging.
. (Join-Path $PSScriptRoot 'upscaling-manifest.ps1')
. (Join-Path $PSScriptRoot 'nuget-upstream-notices.ps1')
. (Join-Path $PSScriptRoot 'dotnet-runtime-notices.ps1')
. (Join-Path $PSScriptRoot 'packaging-common.ps1')
function Assert-DistributionFile([string]$Path, [string]$Sha256) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing distribution file: $Path" }
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Sha256) {
        throw "Distribution SHA256 mismatch: $Path"
    }
}

function Assert-BulletNotices([string]$Directory) {
    foreach ($name in 'LICENSE.Bullet.txt', 'LICENSE.BulletCredits.txt', 'LICENSE.Nanoem.txt', 'GIMPACT-LICENSE-ZLIB.TXT') {
        $source = Join-Path $PSScriptRoot "../src/Yukiori.Physics.Bullet/$name"
        Assert-DistributionFile (Join-Path $Directory $name) (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    }
}

function Get-DxcDistributionFiles([string]$BinaryDirectory, [string]$LicenseDirectory) {
    $pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../tools/dxc/manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    # A truncated pin must not silently remove a notice from every channel.
    $required = @('bin/x64/dxc.exe', 'bin/x64/dxcompiler.dll', 'bin/x64/dxil.dll',
                  'LICENSE-LLVM.txt', 'LICENSE-MIT.txt', 'LICENSE-MS.txt')
    if (Compare-Object $required @($pin.files.path) -CaseSensitive) { throw 'Incomplete DXC distribution manifest.' }
    foreach ($entry in $pin.files) {
        $name = [IO.Path]::GetFileName($entry.path)
        $folder = if ($entry.path.StartsWith('bin/')) { $BinaryDirectory } else { $LicenseDirectory }
        $source = Join-Path $folder $name
        Assert-DistributionFile $source $entry.sha256
        [pscustomobject]@{ Source = $source; Name = $name; Sha256 = $entry.sha256 }
    }
}

function Copy-DxcDistribution([string]$ArchiveRoot, [string]$Destination) {
    $files = @(Get-DxcDistributionFiles (Join-Path $ArchiveRoot 'bin/x64') $ArchiveRoot)
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    foreach ($file in $files) {
        $target = Join-Path $Destination $file.Name
        Copy-Item -LiteralPath $file.Source -Destination $target -Force
        Assert-DistributionFile $target $file.Sha256
    }
}

function Assert-DistributionNotices([string]$Directory) {
    Assert-BulletNotices $Directory
    $dxc = Join-Path $Directory 'tools/dxc'
    $null = Get-DxcDistributionFiles $dxc $dxc
    if (Test-Path -LiteralPath (Join-Path $Directory 'tools/upscaling')) {
        Assert-UpscalingManifest $Directory
    }
    if (Test-Path -LiteralPath (Join-Path $Directory 'licenses/NuGet-upstream')) {
        Assert-NuGetUpstreamNotices $Directory
    }
    if (Test-Path -LiteralPath (Join-Path $Directory 'licenses/dotnet-runtime')) {
        $null = Assert-DotNetRuntimeNotices -Directory $Directory
    }
    if (Test-Path -LiteralPath (Join-Path $Directory 'licenses/provenance')) {
        Assert-NativeBuildProvenance $Directory
    }
}
