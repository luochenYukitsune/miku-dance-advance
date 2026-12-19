# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param(
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [Parameter(Mandatory=$true)][string]$WorkDirectory,
    [string]$Version = '',
    [string]$CommitSha = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Build output must be new.' }
New-Item -ItemType Directory -Force -Path $WorkDirectory | Out-Null
$work = [IO.Path]::GetFullPath($WorkDirectory)
$output = [IO.Path]::GetFullPath($OutputDirectory)
$normalizedVersion = ''
$publishVersionArgs = @()
if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $normalizedVersion = $Version.Trim().TrimStart('v', 'V')
    if ($normalizedVersion -notmatch '^(\d+\.\d+\.\d+(?:\.\d+)?)(?:-[0-9A-Za-z][0-9A-Za-z._-]*)?$') {
        throw "Version 格式非法：$Version"
    }
    $numericVersion = $Matches[1]
    $shortSha = $CommitSha.Trim()
    if ($shortSha.Length -gt 12) { $shortSha = $shortSha.Substring(0, 12) }
    $infoVersion = if ($shortSha) { "$normalizedVersion+$shortSha" } else { $normalizedVersion }
    $publishVersionArgs = @(
        "-p:MdaAppVersion=$normalizedVersion",
        "-p:MdaAppNumericVersion=$numericVersion",
        "-p:MdaAppInformationalVersion=$infoVersion"
    )
}
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'ci-cache-helpers.ps1')
. (Join-Path $PSScriptRoot 'packaging-common.ps1')
. (Join-Path $PSScriptRoot 'dotnet-runtime-notices.ps1')
$dotnetRuntimeManifest = Get-DotNetRuntimeNoticeManifest $repo
$pinnedRuntimePackVersion = [string]$dotnetRuntimeManifest.runtimePackVersion
& (Join-Path $PSScriptRoot 'ci-bullet.ps1') -OutputDirectory "$work/native"
Invoke-CachedMikktspaceBuild -RepoRoot $repo -OutputDirectory "$work/native/mikk" -BuildDirectory "$work/mikk-build"
dotnet restore src/Mda.App/Mda.App.csproj --locked-mode
if ($LASTEXITCODE) { throw 'Windows locked restore failed.' }
dotnet publish src/Mda.App -c Release -r win-x64 --self-contained true -o $output -p:PublishReadyToRun=false -p:PublishSingleFile=false "-p:RuntimeFrameworkVersion=$pinnedRuntimePackVersion" -p:TargetLatestRuntimePatch=false "-p:BulletNativeLibrary=$work/native/rigid/mmd_bullet.dll" "-p:SoftBodyNativeLibrary=$work/native/soft/mmd_bullet_soft.dll" "-p:MikktspaceNativeLibrary=$work/native/mikk/mmd_mikktspace.dll" @publishVersionArgs
if ($LASTEXITCODE) { throw 'Windows publish failed.' }
$null = Assert-PublishedDotNetRuntimePin -PublishedDirectory $output -RepoRoot $repo
Copy-NativeBuildProvenance -WorkNativeDirectory "$work/native" -OutputDirectory $output
Assert-NativeBuildProvenance $output
& (Join-Path $PSScriptRoot 'verify-bundled-plugins.ps1') -AppDirectory $output -WorkDirectory "$work/plugin-probe" -ExpectedVersion $normalizedVersion
./scripts/fetch-ffmpeg.ps1 -Destination "$work/ffmpeg"
New-Item -ItemType Directory -Path "$output/tools/ffmpeg","$output/licenses/FFmpeg" -Force | Out-Null
Copy-Item "$work/ffmpeg/bin/*" "$output/tools/ffmpeg"
Copy-Item "$work/ffmpeg/LICENSE" "$output/licenses/FFmpeg/COPYING.GPLv3"
Copy-Item "$work/ffmpeg/manifest.json" "$output/licenses/FFmpeg/manifest.json"
. (Join-Path $PSScriptRoot 'distribution-notices.ps1')
if (-not (Restore-CachedDxcDistribution -CacheDirectory $env:MDA_DXC_CACHE_DIR -Destination "$output/tools/dxc")) {
    $pin = Get-Content tools/dxc/manifest.json -Raw | ConvertFrom-Json
    $dxcZip = "$work/dxc.zip"
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest $pin.assetUrl -OutFile $dxcZip -UseBasicParsing
            break
        } catch {
            Remove-Item -LiteralPath $dxcZip -Force -ErrorAction SilentlyContinue
            if ($attempt -ge 3) { throw }
            Write-Warning "下载 DXC 失败（第 $attempt 次），$(5 * $attempt) 秒后重试：$($_.Exception.Message)"
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
    if ((Get-FileHash $dxcZip).Hash -ine $pin.assetSha256) { throw 'DXC archive hash mismatch' }
    Expand-Archive $dxcZip "$work/dxc"
    Copy-DxcDistribution "$work/dxc" "$output/tools/dxc"
    Save-CachedDxcDistribution -SourceDirectory "$output/tools/dxc" -CacheDirectory $env:MDA_DXC_CACHE_DIR
}
Assert-BulletNotices $output
# The SDK copies a synthetic fixture by default; development packages don't need it.
$fixturePath = Join-Path $output 'fixtures'
if (Test-Path -LiteralPath $fixturePath) { Remove-Item -LiteralPath $fixturePath -Recurse -Force }
Copy-Item tools/ffmpeg/README.md "$output/licenses/FFmpeg/README.md"
