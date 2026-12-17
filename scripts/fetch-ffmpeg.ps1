# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference = 'Stop'
$manifestPath = Join-Path $PSScriptRoot '../tools/ffmpeg/manifest.json'
$pin = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$root = [IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $root) { throw "Destination must be new: $root" }
New-Item -ItemType Directory -Path $root | Out-Null
. (Join-Path $PSScriptRoot 'ci-cache-helpers.ps1')
$archive = Join-Path $root 'ffmpeg.zip'
$cacheDir = $env:MDA_FFMPEG_CACHE_DIR
$cachedArchive = if (-not [string]::IsNullOrWhiteSpace($cacheDir)) { Join-Path $cacheDir 'ffmpeg.zip' } else { '' }
$fromCache = $false
if ($cachedArchive -and (Test-Path -LiteralPath $cachedArchive -PathType Leaf)) {
    if ((Get-FileHash -LiteralPath $cachedArchive -Algorithm SHA256).Hash -ieq $pin.assetSha256) {
        $archive = $cachedArchive
        $fromCache = $true
    } else {
        Write-Warning 'FFmpeg cache archive SHA-256 mismatch; redownloading.'
    }
}
if (-not $fromCache) {
    $urls = @($pin.assetUrl)
    if ($pin.PSObject.Properties.Name -contains 'fallbackAssetUrl') { $urls += $pin.fallbackAssetUrl }
    $downloaded = $false
    for ($index = 0; $index -lt $urls.Count -and -not $downloaded; $index++) {
        for ($attempt = 1; $attempt -le 2; $attempt++) {
            try {
                Invoke-WebRequest -Uri $urls[$index] -OutFile $archive -UseBasicParsing
                $downloaded = $true
                break
            } catch {
                Remove-Item -LiteralPath $archive -Force -ErrorAction SilentlyContinue
                if ($attempt -lt 2) {
                    Start-Sleep -Seconds (5 * $attempt)
                    continue
                }
                if ($index -eq $urls.Count - 1) { throw }
                Write-Warning 'FFmpeg mirror unavailable; trying the pinned upstream archive.'
            }
        }
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $pin.assetSha256) { throw 'FFmpeg download SHA256 mismatch.' }
    if ($cachedArchive) {
        New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
        Copy-Item -LiteralPath $archive -Destination $cachedArchive -Force
    }
}
$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Path $bin | Out-Null
$extractMap = @{
    "$($pin.archiveRoot)/LICENSE.txt" = (Join-Path $root 'LICENSE')
}
foreach ($entry in $pin.files.PSObject.Properties) {
    $extractMap["$($pin.archiveRoot)/bin/$($entry.Name)"] = (Join-Path $bin $entry.Name)
}
Expand-CiZipSelectedEntries -ArchivePath $archive -EntryMap $extractMap
foreach ($entry in $pin.files.PSObject.Properties) {
    $extracted = Join-Path $bin $entry.Name
    if ((Get-FileHash -LiteralPath $extracted -Algorithm SHA256).Hash -ine $entry.Value) { throw "FFmpeg executable hash mismatch: $($entry.Name)" }
}
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $root 'manifest.json')
Write-Output $bin
