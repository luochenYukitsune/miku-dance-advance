#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
CI 用：编译测试和发布都需要的原生依赖（Bullet 刚体、Bullet 软体、MikkTSpace），并取得固定版本的 DXC。
.DESCRIPTION
输出目录结构：
  <Output>/rigid/mmd_bullet.dll
  <Output>/soft/mmd_bullet_soft.dll
  <Output>/mikk/mmd_mikktspace.dll
  <Output>/dxc/dxc.exe、dxcompiler.dll、dxil.dll 和三份许可文本（逐个核对 tools/dxc/manifest.json 里的 SHA-256）
在 GitHub Actions 中运行时，会把 MSBuild 参数和 MMD_DXC_PATH 写入 GITHUB_ENV，供后续步骤使用。
#>
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$OutputDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $root | Out-Null
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

. (Join-Path $PSScriptRoot 'ci-cache-helpers.ps1')
& (Join-Path $PSScriptRoot 'ci-bullet.ps1') -OutputDirectory "$root"
Invoke-CachedMikktspaceBuild -RepoRoot $repo -OutputDirectory "$root/mikk" -BuildDirectory "$root/mikk-build"
$mikk = Get-ChildItem -LiteralPath "$root/mikk" -Recurse -Filter mmd_mikktspace.dll | Select-Object -First 1
if (-not $mikk) { throw 'MikkTSpace 编译没有产出 mmd_mikktspace.dll。' }

. (Join-Path $PSScriptRoot 'distribution-notices.ps1')
if (-not (Restore-CachedDxcDistribution -CacheDirectory $env:MDA_DXC_CACHE_DIR -Destination "$root/dxc")) {
    $pin = Get-Content -LiteralPath (Join-Path $repo 'tools/dxc/manifest.json') -Raw | ConvertFrom-Json
    $zip = Join-Path $root 'dxc.zip'
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -Uri $pin.assetUrl -OutFile $zip -UseBasicParsing
            break
        } catch {
            Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
            if ($attempt -ge 3) { throw }
            Write-Warning "下载 DXC 失败（第 $attempt 次），$(5 * $attempt) 秒后重试：$($_.Exception.Message)"
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
    if ((Get-FileHash -LiteralPath $zip).Hash -ine $pin.assetSha256) { throw 'DXC 压缩包哈希不符。' }
    Expand-Archive -LiteralPath $zip -DestinationPath "$root/dxc-archive"
    Copy-DxcDistribution "$root/dxc-archive" "$root/dxc"
    Save-CachedDxcDistribution -SourceDirectory "$root/dxc" -CacheDirectory $env:MDA_DXC_CACHE_DIR
}

$properties = "-p:BulletNativeLibrary=$root\rigid\mmd_bullet.dll -p:SoftBodyNativeLibrary=$root\soft\mmd_bullet_soft.dll -p:MikktspaceNativeLibrary=$($mikk.FullName)"
if ($env:GITHUB_ENV) {
    "MDA_NATIVE_PROPERTIES=$properties" >> $env:GITHUB_ENV
    "MMD_DXC_PATH=$root\dxc\dxc.exe" >> $env:GITHUB_ENV
}
Write-Output $properties
