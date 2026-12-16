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
$archive = Join-Path $root 'ffmpeg.zip'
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
Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $root 'upstream')
$upstream = Join-Path $root ('upstream/' + $pin.archiveRoot)
$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Path $bin | Out-Null
foreach ($entry in $pin.files.PSObject.Properties) {
    $source = Join-Path $upstream ('bin/' + $entry.Name)
    if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ine $entry.Value) { throw "FFmpeg executable hash mismatch: $($entry.Name)" }
    Copy-Item -LiteralPath $source -Destination $bin
}
Copy-Item -LiteralPath (Join-Path $upstream 'LICENSE.txt') -Destination (Join-Path $root 'LICENSE')
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $root 'manifest.json')
Write-Output $bin
