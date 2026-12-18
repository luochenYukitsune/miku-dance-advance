#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
下载固定版本的 FSR、XeSS 运行库。
.DESCRIPTION
tools/upscaling/manifest.json 中的每个文件都来自厂商官方仓库的固定提交，SHA-256 一致才保留，不做任何修改。输出结构：
  <Destination>/runtime/{fsr,xess}/...   应用目录 tools/upscaling 下的布局
  <Destination>/licenses/{fsr,xess}/...  厂商许可证
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Destination,
    [ValidateSet('fsr', 'xess')][string[]]$Providers = @('fsr', 'xess')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$manifestPath = Join-Path $PSScriptRoot '../tools/upscaling/manifest.json'
$pin = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$root = [IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $root) { throw "输出目录必须是新目录：$root" }
New-Item -ItemType Directory -Path $root | Out-Null

$cacheRoot = $env:MDA_UPSCALERS_CACHE_DIR
$script:ExpectedUpscalerSigners = @{
    fsr  = [pscustomobject]@{
        DisplayName    = 'Advanced Micro Devices'
        SubjectPattern = '(^|,\s*)O="?Advanced Micro Devices(, Inc\.)?"?(?=,|$)'
    }
    xess = [pscustomobject]@{
        DisplayName    = 'Intel Corporation'
        SubjectPattern = '(^|,\s*)O="?Intel Corporation"?(?=,|$)'
    }
}

function Assert-UpscalerAuthenticodeSignature {
    param(
        [Parameter(Mandatory = $true)][string]$Provider,
        [Parameter(Mandatory = $true)][string]$DllName,
        [Parameter(Mandatory = $true)]$Signature
    )
    if (-not $script:ExpectedUpscalerSigners.ContainsKey($Provider)) {
        throw "未知的超分签名校验规则：$Provider"
    }
    $expected = $script:ExpectedUpscalerSigners[$Provider]
    if ($null -eq $Signature -or
        $Signature.Status -ne 'Valid' -or
        $null -eq $Signature.SignerCertificate -or
        [string]::IsNullOrWhiteSpace($Signature.SignerCertificate.Subject) -or
        $Signature.SignerCertificate.Subject -notmatch $expected.SubjectPattern) {
        $status = if ($null -ne $Signature) { [string]$Signature.Status } else { 'Missing' }
        $subject = if ($null -ne $Signature -and $null -ne $Signature.SignerCertificate) { [string]$Signature.SignerCertificate.Subject } else { '<none>' }
        throw ("超分 DLL Authenticode 签名校验失败：{0}/{1}（期望有效 {2} 签名，实际状态 {3}，主题 {4}）" -f $Provider, $DllName, $expected.DisplayName, $status, $subject)
    }
}

foreach ($provider in $Providers) {
    $entry = $pin.providers.$provider
    if (-not $entry) { throw "清单中没有这个超分：$provider" }
    foreach ($file in $entry.files) {
        $folder = switch ($file.role) {
            'runtime' { "runtime/$provider" }
            'license' { "licenses/$provider" }
            default { throw "未知的文件类型：$($file.role)" }
        }
        $target = Join-Path $root (Join-Path $folder $file.path)
        New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
        $cached = if (-not [string]::IsNullOrWhiteSpace($cacheRoot)) { Join-Path $cacheRoot (Join-Path $folder $file.path) } else { '' }
        $restoredFromCache = $false
        if ($cached -and (Test-Path -LiteralPath $cached -PathType Leaf)) {
            if ((Get-FileHash -LiteralPath $cached -Algorithm SHA256).Hash -ieq $file.sha256) {
                Copy-Item -LiteralPath $cached -Destination $target -Force
                $restoredFromCache = $true
            } else {
                Write-Warning "超分缓存文件哈希不符，将重新下载：$provider/$($file.path)"
            }
        }
        if (-not $restoredFromCache) {
            for ($attempt = 1; ; $attempt++) {
                try { Invoke-WebRequest -Uri $file.url -OutFile $target -UseBasicParsing; break }
                catch { if ($attempt -ge 3) { throw }; Start-Sleep -Seconds (5 * $attempt) }
            }
        }
        $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        if ($actual -ine $file.sha256) { throw "SHA-256 不符：$provider/$($file.path)（实际 $actual）" }
        if ($file.role -eq 'runtime' -and [IO.Path]::GetExtension($target) -ieq '.dll') {
            $signature = Get-AuthenticodeSignature -LiteralPath $target
            Assert-UpscalerAuthenticodeSignature -Provider $provider -DllName ([IO.Path]::GetFileName($target)) -Signature $signature
        }
        if ($cached -and -not $restoredFromCache) {
            New-Item -ItemType Directory -Force -Path (Split-Path $cached -Parent) | Out-Null
            Copy-Item -LiteralPath $target -Destination $cached -Force
        }
    }
    # 厂商 DLL 必须带有对应厂商的有效 Authenticode 签名，校验不通过立即中止。
    $runtimeDlls = @(Get-ChildItem -LiteralPath (Join-Path $root "runtime/$provider") -Filter *.dll -ErrorAction Stop)
    if ($runtimeDlls.Count -eq 0) {
        throw "未找到待验证签名的超分运行库 DLL：$provider"
    }
    foreach ($dll in $runtimeDlls) {
        $signature = Get-AuthenticodeSignature -LiteralPath $dll.FullName
        Assert-UpscalerAuthenticodeSignature -Provider $provider -DllName $dll.Name -Signature $signature
        Write-Output ("{0}/{1}：签名 {2}（{3}）" -f $provider, $dll.Name, $signature.Status, $signature.SignerCertificate.Subject)
    }
}
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $root 'manifest.json')
Write-Output $root
