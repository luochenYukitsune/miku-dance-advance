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
function Get-ExpectedUpscalerSigners {
    return @{
        fsr  = [pscustomobject]@{
            DisplayName          = 'Advanced Micro Devices'
            AllowedOrganizations = @('Advanced Micro Devices', 'Advanced Micro Devices, Inc.')
        }
        xess = [pscustomobject]@{
            DisplayName          = 'Intel Corporation'
            AllowedOrganizations = @('Intel Corporation')
        }
    }
}

function Read-Asn1DerElement {
    param(
        [Parameter(Mandatory = $true)][byte[]]$Bytes,
        [Parameter(Mandatory = $true)][int]$Offset,
        [Parameter(Mandatory = $true)][int]$Limit
    )
    if ($Offset -lt 0 -or $Offset -ge $Limit -or $Limit -gt $Bytes.Length) {
        throw "ASN.1 DER 偏移越界（offset=$Offset, limit=$Limit）"
    }
    $firstTag = $Bytes[$Offset]
    $Offset++
    $isSingleByteTag = (($firstTag -band 0x1F) -ne 0x1F)
    if (-not $isSingleByteTag) {
        if ($Offset -ge $Limit -or $Bytes[$Offset] -eq 0x80) {
            throw 'ASN.1 DER 高位标签编码无效'
        }
        $tagOctets = 0
        do {
            if ($Offset -ge $Limit -or $tagOctets -ge 4) {
                throw 'ASN.1 DER 高位标签截断或过长'
            }
            $b = $Bytes[$Offset]
            $Offset++
            $tagOctets++
        } while (($b -band 0x80) -ne 0)
        if ($tagOctets -eq 1 -and $b -lt 31) {
            throw 'ASN.1 DER 高位标签非规范编码'
        }
    }
    if ($Offset -ge $Limit) {
        throw 'ASN.1 DER 缺少长度字节'
    }
    $lenByte = $Bytes[$Offset]
    $Offset++
    if ($lenByte -lt 0x80) {
        $length = [int]$lenByte
    } else {
        $numOctets = $lenByte -band 0x7F
        if ($numOctets -eq 0 -or $lenByte -eq 0xFF -or $numOctets -gt 4) {
            throw ('ASN.1 DER 长度编码无效：0x{0:X2}' -f $lenByte)
        }
        if ($Offset + $numOctets -gt $Limit) {
            throw 'ASN.1 DER 多字节长度截断'
        }
        if ($Bytes[$Offset] -eq 0x00) {
            throw 'ASN.1 DER 长格式长度包含非规范前导零'
        }
        [long]$longLength = 0
        for ($i = 0; $i -lt $numOctets; $i++) {
            $longLength = ($longLength * 256) + [int]$Bytes[$Offset + $i]
        }
        if ($longLength -lt 0x80 -or $longLength -gt [int]::MaxValue) {
            throw "ASN.1 DER 长格式长度非规范或溢出：$longLength"
        }
        $length = [int]$longLength
        $Offset += $numOctets
    }
    if ($length -lt 0 -or ($Limit - $Offset) -lt $length) {
        throw "ASN.1 DER 内容长度越界（offset=$Offset, length=$length, limit=$Limit）"
    }
    [pscustomobject]@{
        Tag             = $firstTag
        IsSingleByteTag = $isSingleByteTag
        ValueStart      = $Offset
        ValueLength     = $length
        NextOffset      = $Offset + $length
    }
}

function Get-X500OrganizationNamesFromDer {
    param(
        [Parameter(Mandatory = $true)][byte[]]$RawData
    )
    if ($RawData.Length -eq 0) {
        throw 'ASN.1 DER SubjectName 为空'
    }
    # X.500 Name ::= SEQUENCE OF RelativeDistinguishedName (SET OF AttributeTypeAndValue)
    $root = Read-Asn1DerElement -Bytes $RawData -Offset 0 -Limit $RawData.Length
    if (-not $root.IsSingleByteTag -or $root.Tag -ne 0x30 -or $root.NextOffset -ne $RawData.Length) {
        throw 'ASN.1 DER SubjectName 根元素不是完整的 SEQUENCE'
    }
    $organizations = [System.Collections.Generic.List[string]]::new()
    $strictUtf8 = [System.Text.UTF8Encoding]::new($false, $true)
    $strictAscii = [System.Text.Encoding]::GetEncoding(
        'us-ascii',
        [System.Text.EncoderExceptionFallback]::new(),
        [System.Text.DecoderExceptionFallback]::new())
    $strictBmp = [System.Text.UnicodeEncoding]::new($true, $false, $true)
    $strictUtf32 = [System.Text.UTF32Encoding]::new($true, $false, $true)
    $latin1 = [System.Text.Encoding]::GetEncoding('iso-8859-1')

    $rdnOffset = $root.ValueStart
    $rdnLimit = $root.NextOffset
    while ($rdnOffset -lt $rdnLimit) {
        $rdnSet = Read-Asn1DerElement -Bytes $RawData -Offset $rdnOffset -Limit $rdnLimit
        if (-not $rdnSet.IsSingleByteTag -or $rdnSet.Tag -ne 0x31 -or $rdnSet.ValueLength -eq 0) {
            throw 'ASN.1 DER RDN 不是非空 SET'
        }
        $atvOffset = $rdnSet.ValueStart
        $atvLimit = $rdnSet.NextOffset
        while ($atvOffset -lt $atvLimit) {
            $atv = Read-Asn1DerElement -Bytes $RawData -Offset $atvOffset -Limit $atvLimit
            if (-not $atv.IsSingleByteTag -or $atv.Tag -ne 0x30) {
                throw 'ASN.1 DER AttributeTypeAndValue 不是 SEQUENCE'
            }
            $oid = Read-Asn1DerElement -Bytes $RawData -Offset $atv.ValueStart -Limit $atv.NextOffset
            if (-not $oid.IsSingleByteTag -or $oid.Tag -ne 0x06 -or $oid.ValueLength -eq 0) {
                throw 'ASN.1 DER AttributeType 不是有效的 OBJECT IDENTIFIER'
            }
            $val = Read-Asn1DerElement -Bytes $RawData -Offset $oid.NextOffset -Limit $atv.NextOffset
            if ($val.NextOffset -ne $atv.NextOffset) {
                throw 'ASN.1 DER AttributeTypeAndValue 包含多余元素'
            }
            # OID 2.5.4.10 (organizationName / O) => DER 值字节 55 04 0A
            if ($oid.ValueLength -eq 3 -and
                $RawData[$oid.ValueStart] -eq 0x55 -and
                $RawData[$oid.ValueStart + 1] -eq 0x04 -and
                $RawData[$oid.ValueStart + 2] -eq 0x0A) {
                if (-not $val.IsSingleByteTag) {
                    throw 'ASN.1 DER organizationName 值标签无效'
                }
                $decoded = switch ($val.Tag) {
                    0x0C { $strictUtf8.GetString($RawData, $val.ValueStart, $val.ValueLength) }
                    0x13 { $strictAscii.GetString($RawData, $val.ValueStart, $val.ValueLength) }
                    0x16 { $strictAscii.GetString($RawData, $val.ValueStart, $val.ValueLength) }
                    0x14 { $latin1.GetString($RawData, $val.ValueStart, $val.ValueLength) }
                    0x1E {
                        if (($val.ValueLength % 2) -ne 0) { throw 'ASN.1 DER BMPString 字节长度必须为偶数' }
                        $strictBmp.GetString($RawData, $val.ValueStart, $val.ValueLength)
                    }
                    0x1C {
                        if (($val.ValueLength % 4) -ne 0) { throw 'ASN.1 DER UniversalString 字节长度必须为 4 的倍数' }
                        $strictUtf32.GetString($RawData, $val.ValueStart, $val.ValueLength)
                    }
                    default { throw ('ASN.1 DER organizationName 不支持的 DirectoryString 标签：0x{0:X2}' -f $val.Tag) }
                }
                $organizations.Add($decoded)
            }
            $atvOffset = $atv.NextOffset
        }
        $rdnOffset = $rdnSet.NextOffset
    }
    return $organizations.ToArray()
}

function Assert-UpscalerAuthenticodeSignature {
    param(
        [Parameter(Mandatory = $true)][string]$Provider,
        [Parameter(Mandatory = $true)][string]$DllName,
        [Parameter(Mandatory = $true)][AllowNull()]$Signature
    )
    $expectedSigners = Get-ExpectedUpscalerSigners
    if (-not $expectedSigners.ContainsKey($Provider)) {
        throw "未知的超分签名校验规则：$Provider"
    }
    $expected = $expectedSigners[$Provider]
    $status = if ($null -ne $Signature -and $null -ne $Signature.PSObject.Properties['Status']) { [string]$Signature.Status } else { 'Missing' }
    $cert = if ($null -ne $Signature -and $null -ne $Signature.PSObject.Properties['SignerCertificate']) { $Signature.SignerCertificate } else { $null }
    $subject = if ($null -ne $cert -and $null -ne $cert.PSObject.Properties['Subject'] -and -not [string]::IsNullOrWhiteSpace([string]$cert.Subject)) { [string]$cert.Subject } else { '<none>' }
    $rawData = if ($null -ne $cert -and
        $null -ne $cert.PSObject.Properties['SubjectName'] -and
        $null -ne $cert.SubjectName -and
        $null -ne $cert.SubjectName.PSObject.Properties['RawData']) {
        [byte[]]$cert.SubjectName.RawData
    } else {
        $null
    }

    $organizations = @()
    $parseError = $null
    if ($null -ne $Signature -and $status -ceq 'Valid' -and $null -ne $cert -and $null -ne $rawData -and $rawData.Length -gt 0) {
        try {
            $organizations = @(Get-X500OrganizationNamesFromDer -RawData $rawData)
        } catch {
            $parseError = $_.Exception.Message
        }
    }

    if ($null -eq $Signature -or
        $status -cne 'Valid' -or
        $null -eq $cert -or
        $null -eq $rawData -or
        $rawData.Length -eq 0 -or
        $null -ne $parseError -or
        $organizations.Count -ne 1 -or
        $expected.AllowedOrganizations -cnotcontains $organizations[0]) {
        $orgDetail = if ($null -ne $parseError) {
            "DER 解析失败：$parseError"
        } elseif ($organizations.Count -eq 0) {
            '<none>'
        } else {
            ($organizations -join ' | ')
        }
        throw ("超分 DLL Authenticode 签名校验失败：{0}/{1}（期望有效 {2} 签名，实际状态 {3}，主题 {4}，提取组织 {5}）" -f $Provider, $DllName, $expected.DisplayName, $status, $subject, $orgDetail)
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
    $runtimeDlls = @(Get-ChildItem -LiteralPath (Join-Path $root "runtime/$provider") -Filter *.dll -Recurse -File -ErrorAction Stop)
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
