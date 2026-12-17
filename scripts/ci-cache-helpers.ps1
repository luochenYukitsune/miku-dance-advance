# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

#Requires -Version 5.1
<#
.SYNOPSIS
CI 静态依赖与原生中间产物的严格校验缓存辅助。
.DESCRIPTION
所有缓存命中前均实时重算源码/清单/产物 SHA-256，绝不盲信缓存内容；
任何缺失、多余文件或哈希不符都会丢弃缓存并回退到完整下载或重新编译。
#>

function Get-CiNormalizedSha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-CiDirectoryInventory {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [string[]]$ExcludeDirectories = @('__pycache__'),
        [string[]]$ExcludeFileNames = @()
    )
    $fullRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    if (-not (Test-Path -LiteralPath $fullRoot -PathType Container)) {
        return @()
    }
    $items = @(Get-ChildItem -LiteralPath $fullRoot -Recurse -File | Sort-Object FullName)
    $result = New-Object System.Collections.Generic.List[object]
    foreach ($item in $items) {
        $rel = $item.FullName.Substring($fullRoot.Length + 1).Replace('\', '/')
        $segments = $rel.Split('/')
        $skip = $false
        if ($segments.Length -gt 1) {
            for ($i = 0; $i -lt $segments.Length - 1; $i++) {
                if ($ExcludeDirectories -contains $segments[$i]) {
                    $skip = $true
                    break
                }
            }
        }
        if ($skip) { continue }
        if ($ExcludeFileNames -contains $item.Name) { continue }
        $result.Add([ordered]@{
            path = $rel
            bytes = [long]$item.Length
            sha256 = Get-CiNormalizedSha256 $item.FullName
        })
    }
    return @($result | Sort-Object { $_.path })
}

function Test-CiInventoryExactMatch {
    param(
        [Parameter(Mandatory = $true)][object[]]$Actual,
        [Parameter(Mandatory = $true)][object[]]$Expected
    )
    if ($Actual.Count -ne $Expected.Count) { return $false }
    $sortedActual = @($Actual | Sort-Object { [string]$_.path })
    $sortedExpected = @($Expected | Sort-Object { [string]$_.path })
    for ($i = 0; $i -lt $sortedActual.Count; $i++) {
        $a = $sortedActual[$i]
        $e = $sortedExpected[$i]
        if ([string]$a.path -cne [string]$e.path) { return $false }
        if ([long]$a.bytes -ne [long]$e.bytes) { return $false }
        if ([string]$a.sha256 -ine [string]$e.sha256) { return $false }
    }
    return $true
}

function Expand-CiZipSelectedEntries {
    param(
        [Parameter(Mandatory = $true)][string]$ArchivePath,
        [Parameter(Mandatory = $true)][hashtable]$EntryMap
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        foreach ($pair in $EntryMap.GetEnumerator()) {
            $entryName = [string]$pair.Key
            $destPath = [string]$pair.Value
            $entry = $zip.GetEntry($entryName)
            if ($null -eq $entry) {
                $entry = $zip.Entries | Where-Object { $_.FullName.Replace('\', '/') -eq $entryName } | Select-Object -First 1
            }
            if ($null -eq $entry) {
                throw "压缩包中缺少必要条目：$entryName"
            }
            $parent = [IO.Path]::GetDirectoryName($destPath)
            if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destPath, $true)
        }
    } finally {
        $zip.Dispose()
    }
}

function Restore-CachedDxcDistribution {
    param(
        [string]$CacheDirectory,
        [Parameter(Mandatory = $true)][string]$Destination
    )
    if ([string]::IsNullOrWhiteSpace($CacheDirectory) -or -not (Test-Path -LiteralPath $CacheDirectory -PathType Container)) {
        return $false
    }
    . (Join-Path $PSScriptRoot 'distribution-notices.ps1')
    $writtenTargets = New-Object System.Collections.Generic.List[string]
    $createdDestination = $false
    try {
        $files = @(Get-DxcDistributionFiles $CacheDirectory $CacheDirectory)
        foreach ($file in $files) {
            Assert-DistributionFile $file.Source $file.Sha256
        }
        if (-not (Test-Path -LiteralPath $Destination -PathType Container)) {
            New-Item -ItemType Directory -Force -Path $Destination | Out-Null
            $createdDestination = $true
        }
        foreach ($file in $files) {
            $target = Join-Path $Destination $file.Name
            if (Test-Path -LiteralPath $target -PathType Container) {
                throw "DXC destination path is a directory: $target"
            }
            $writtenTargets.Add($target)
            Copy-Item -LiteralPath $file.Source -Destination $target -Force
            Assert-DistributionFile $target $file.Sha256
        }
        Write-Host "DXC 缓存命中并通过全量 SHA-256 校验（$($files.Count) 项）。"
        return $true
    } catch {
        foreach ($written in $writtenTargets) {
            if (Test-Path -LiteralPath $written -PathType Leaf) {
                Remove-Item -LiteralPath $written -Force -ErrorAction SilentlyContinue
            }
        }
        if ($createdDestination -and (Test-Path -LiteralPath $Destination -PathType Container)) {
            $remaining = @(Get-ChildItem -LiteralPath $Destination -Force -ErrorAction SilentlyContinue)
            if ($remaining.Count -eq 0) {
                Remove-Item -LiteralPath $Destination -Force -ErrorAction SilentlyContinue
            }
        }
        Write-Warning "DXC 缓存校验未通过，将回退重新下载：$($_.Exception.Message)"
        return $false
    }
}

function Save-CachedDxcDistribution {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDirectory,
        [string]$CacheDirectory
    )
    if ([string]::IsNullOrWhiteSpace($CacheDirectory)) { return }
    . (Join-Path $PSScriptRoot 'distribution-notices.ps1')
    $files = @(Get-DxcDistributionFiles $SourceDirectory $SourceDirectory)
    if (Test-Path -LiteralPath $CacheDirectory) {
        Remove-Item -LiteralPath $CacheDirectory -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $CacheDirectory | Out-Null
    foreach ($file in $files) {
        $target = Join-Path $CacheDirectory $file.Name
        Copy-Item -LiteralPath $file.Source -Destination $target -Force
        Assert-DistributionFile $target $file.Sha256
    }
}

function Invoke-CachedMikktspaceBuild {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$OutputDirectory,
        [Parameter(Mandatory = $true)][string]$BuildDirectory,
        [string]$CacheDirectory = $env:MDA_MIKKTSPACE_CACHE_DIR
    )
    $mikkRoot = Join-Path $RepoRoot 'native/Mmd.Modern.Mikktspace'
    $pinnedUpstream = @{
        'mikktspace.h' = '17fc433894f24c73753d548086cc4d8c5c0379f4a6edfb98b5da243e4f0bc3d0'
        'mikktspace.c' = 'de87e74107df766ce68108801262bd8d53899414236b59810509a8fc2a51e288'
    }
    foreach ($name in $pinnedUpstream.Keys) {
        $upstreamPath = Join-Path $mikkRoot "upstream/$name"
        if (-not (Test-Path -LiteralPath $upstreamPath -PathType Leaf) -or
            (Get-CiNormalizedSha256 $upstreamPath) -ine $pinnedUpstream[$name]) {
            throw "Pinned MikkTSpace upstream hash mismatch: $name"
        }
    }

    $liveSources = @(Get-CiDirectoryInventory -Root $mikkRoot)
    if (-not [string]::IsNullOrWhiteSpace($CacheDirectory)) {
        $manifestPath = Join-Path $CacheDirectory 'cache-manifest.json'
        $cachedOut = Join-Path $CacheDirectory 'out'
        if ((Test-Path -LiteralPath $manifestPath -PathType Leaf) -and (Test-Path -LiteralPath $cachedOut -PathType Container)) {
            try {
                $record = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ([int]$record.schemaVersion -ne 1 -or [string]$record.component -cne 'mmd_mikktspace') {
                    throw 'Invalid MikkTSpace cache manifest header.'
                }
                if (-not (Test-CiInventoryExactMatch -Actual $liveSources -Expected @($record.sourceFiles))) {
                    throw 'MikkTSpace source input hashes changed.'
                }
                $cachedOutputs = @(Get-CiDirectoryInventory -Root $cachedOut)
                if ($cachedOutputs.Count -eq 0 -or -not (Test-CiInventoryExactMatch -Actual $cachedOutputs -Expected @($record.outputFiles))) {
                    throw 'MikkTSpace cached output inventory mismatch.'
                }
                $cachedDll = $cachedOutputs | Where-Object { ([IO.Path]::GetFileName([string]$_.path)) -ieq 'mmd_mikktspace.dll' } | Select-Object -First 1
                if (-not $cachedDll) {
                    throw 'MikkTSpace cache missing mmd_mikktspace.dll.'
                }
                $buildManifestPath = Join-Path $cachedOut 'mmd_mikktspace-build-manifest.json'
                if (Test-Path -LiteralPath $buildManifestPath -PathType Leaf) {
                    $buildManifest = Get-Content -LiteralPath $buildManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ([int]$buildManifest.exitCode -ne 0 -or [string]$buildManifest.sha256 -ine [string]$cachedDll.sha256) {
                        throw 'MikkTSpace build-manifest.json hash mismatch.'
                    }
                }
                New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
                foreach ($entry in $cachedOutputs) {
                    $src = Join-Path $cachedOut ($entry.path.Replace('/', [IO.Path]::DirectorySeparatorChar))
                    $dst = Join-Path $OutputDirectory ($entry.path.Replace('/', [IO.Path]::DirectorySeparatorChar))
                    $dstDir = [IO.Path]::GetDirectoryName($dst)
                    if ($dstDir) { New-Item -ItemType Directory -Force -Path $dstDir | Out-Null }
                    Copy-Item -LiteralPath $src -Destination $dst -Force
                    if ((Get-CiNormalizedSha256 $dst) -ine [string]$entry.sha256) {
                        throw "MikkTSpace restored file SHA-256 mismatch: $($entry.path)"
                    }
                }
                Write-Host "MikkTSpace 缓存命中并通过源码与产物全量 SHA-256 校验（$($cachedOutputs.Count) 项）。"
                return
            } catch {
                Write-Warning "MikkTSpace 缓存校验未通过，将回退重新编译：$($_.Exception.Message)"
            }
        }
    }

    $global:LASTEXITCODE = 0
    & (Join-Path $mikkRoot 'build.ps1') -UseCMake -OutputDirectory $OutputDirectory -BuildDirectory $BuildDirectory
    if ((Test-Path -Path Variable:LASTEXITCODE) -and ($LASTEXITCODE -ne 0)) { throw 'MikkTSpace native build failed.' }
    $builtOutputs = @(Get-CiDirectoryInventory -Root $OutputDirectory)
    $builtDll = $builtOutputs | Where-Object { ([IO.Path]::GetFileName([string]$_.path)) -ieq 'mmd_mikktspace.dll' } | Select-Object -First 1
    if (-not $builtDll) { throw 'MikkTSpace build did not produce mmd_mikktspace.dll.' }

    if (-not [string]::IsNullOrWhiteSpace($CacheDirectory)) {
        $cachedOut = Join-Path $CacheDirectory 'out'
        if (Test-Path -LiteralPath $CacheDirectory) {
            Remove-Item -LiteralPath $CacheDirectory -Recurse -Force
        }
        New-Item -ItemType Directory -Force -Path $cachedOut | Out-Null
        foreach ($entry in $builtOutputs) {
            $src = Join-Path $OutputDirectory ($entry.path.Replace('/', [IO.Path]::DirectorySeparatorChar))
            $dst = Join-Path $cachedOut ($entry.path.Replace('/', [IO.Path]::DirectorySeparatorChar))
            $dstDir = [IO.Path]::GetDirectoryName($dst)
            if ($dstDir) { New-Item -ItemType Directory -Force -Path $dstDir | Out-Null }
            Copy-Item -LiteralPath $src -Destination $dst -Force
        }
        $cacheRecord = [ordered]@{
            schemaVersion = 1
            component = 'mmd_mikktspace'
            sourceFiles = $liveSources
            outputFiles = $builtOutputs
        }
        [IO.File]::WriteAllText(
            (Join-Path $CacheDirectory 'cache-manifest.json'),
            (($cacheRecord | ConvertTo-Json -Depth 8) + "`n"),
            [Text.UTF8Encoding]::new($false))
    }
}

function Restore-CachedClassicNative {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$PinnedHostManifestSha256,
        [Parameter(Mandatory = $true)][string]$ExpectedZigSha256,
        [Parameter(Mandatory = $true)][string]$HostOutputDirectory,
        [Parameter(Mandatory = $true)][string]$SessionOutputDirectory,
        [string]$CacheDirectory = $env:MDA_CLASSIC_CACHE_DIR
    )
    if ([string]::IsNullOrWhiteSpace($CacheDirectory)) { return $null }
    $manifestPath = Join-Path $CacheDirectory 'cache-manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { return $null }

    $hostDir = Join-Path $RepoRoot 'compatibility/d3d9-mme-host'
    $nativeDir = Join-Path $RepoRoot 'native/Mmd.Modern.D3D9.Compatibility'
    try {
        # 1. 实时核对宿主 manifest.json 哈希及全部清单输入文件（与 build.py verify_inputs 同等严格）
        $actualHostManifestSha = Get-CiNormalizedSha256 (Join-Path $hostDir 'manifest.json')
        if ($actualHostManifestSha -ine $PinnedHostManifestSha256) {
            throw "Classic host manifest.json SHA-256 mismatch: $actualHostManifestSha"
        }
        $hostManifest = Get-Content -LiteralPath (Join-Path $hostDir 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([int]$hostManifest.schemaVersion -ne 1) {
            throw 'Unsupported Classic host manifest schemaVersion.'
        }
        $liveHostBundle = @(Get-CiDirectoryInventory -Root $hostDir -ExcludeDirectories @('__pycache__') -ExcludeFileNames @('manifest.json'))
        $pinnedHostFiles = @($hostManifest.files | ForEach-Object {
            [ordered]@{ path = [string]$_.path; bytes = [long]$_.bytes; sha256 = ([string]$_.sha256).ToLowerInvariant() }
        })
        if (-not (Test-CiInventoryExactMatch -Actual $liveHostBundle -Expected $pinnedHostFiles)) {
            throw 'Classic host bundle files do not match pinned manifest.json.'
        }

        # 2. 实时核对 cache-manifest.json 与仓内 Classic 源码输入完全一致
        $record = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([int]$record.schemaVersion -ne 1 -or [string]$record.component -cne 'MDA.Classic.Native') {
            throw 'Invalid Classic cache manifest header.'
        }
        if ([string]$record.zigSha256 -ine $ExpectedZigSha256 -or [string]$record.hostManifestSha256 -ine $PinnedHostManifestSha256) {
            throw 'Classic cache toolchain or host manifest pin mismatch.'
        }
        $liveNativeInputs = @(Get-CiDirectoryInventory -Root $nativeDir -ExcludeDirectories @('__pycache__'))
        if (-not (Test-CiInventoryExactMatch -Actual $liveNativeInputs -Expected @($record.nativeInputs))) {
            throw 'Classic native source inputs changed.'
        }

        # 3. 实时校验缓存产物 SHA-256 与 summary.json 不变式
        $cachedArchive = Join-Path $CacheDirectory 'host/MMEffectResearch.a'
        $cachedSummary = Join-Path $CacheDirectory 'host/summary.json'
        $cachedDll = Join-Path $CacheDirectory 'session/Mda.D3D9.Compatibility.dll'
        foreach ($p in @($cachedArchive, $cachedSummary, $cachedDll)) {
            if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "Missing cached Classic output: $p" }
        }
        $archiveSha = Get-CiNormalizedSha256 $cachedArchive
        $summarySha = Get-CiNormalizedSha256 $cachedSummary
        $dllSha = Get-CiNormalizedSha256 $cachedDll
        if ($archiveSha -ine [string]$record.outputs.archiveSha256 -or
            $summarySha -ine [string]$record.outputs.summarySha256 -or
            $dllSha -ine [string]$record.outputs.dllSha256) {
            throw 'Cached Classic native output SHA-256 mismatch.'
        }
        $summaryObj = Get-Content -LiteralPath $cachedSummary -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([string]$summaryObj.status -cne 'archive_created_not_linked_or_run' -or
            [string]$summaryObj.manifestSha256 -ine $PinnedHostManifestSha256 -or
            [int]$summaryObj.archiveMemberCount -ne 23 -or
            [string]$summaryObj.toolSha256 -ine $ExpectedZigSha256 -or
            [string]$summaryObj.archiveSha256 -ine $archiveSha) {
            throw 'Cached Classic host summary invariant check failed.'
        }

        # 4. 复制到工作目录并二次核对
        New-Item -ItemType Directory -Force -Path $HostOutputDirectory, $SessionOutputDirectory | Out-Null
        $dstArchive = Join-Path $HostOutputDirectory 'MMEffectResearch.a'
        $dstSummary = Join-Path $HostOutputDirectory 'summary.json'
        $dstDll = Join-Path $SessionOutputDirectory 'Mda.D3D9.Compatibility.dll'
        Copy-Item -LiteralPath $cachedArchive -Destination $dstArchive -Force
        Copy-Item -LiteralPath $cachedSummary -Destination $dstSummary -Force
        Copy-Item -LiteralPath $cachedDll -Destination $dstDll -Force
        if ((Get-CiNormalizedSha256 $dstArchive) -ine $archiveSha -or
            (Get-CiNormalizedSha256 $dstDll) -ine $dllSha) {
            throw 'Restored Classic native files failed post-copy SHA-256 verification.'
        }
        Write-Host ("Classic 宿主原生缓存命中并通过 {0} 项宿主输入、原生源码与产物 SHA-256 校验（DLL：{1}…）。" -f $pinnedHostFiles.Count, $dllSha.Substring(0, 16))
        return $dllSha
    } catch {
        Write-Warning "Classic 宿主原生缓存校验未通过，将回退完整编译：$($_.Exception.Message)"
        return $null
    }
}

function Save-CachedClassicNative {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$PinnedHostManifestSha256,
        [Parameter(Mandatory = $true)][string]$ExpectedZigSha256,
        [Parameter(Mandatory = $true)][string]$HostOutputDirectory,
        [Parameter(Mandatory = $true)][string]$SessionOutputDirectory,
        [Parameter(Mandatory = $true)][string]$NativeDllSha256,
        [string]$CacheDirectory = $env:MDA_CLASSIC_CACHE_DIR
    )
    if ([string]::IsNullOrWhiteSpace($CacheDirectory)) { return }
    $srcArchive = Join-Path $HostOutputDirectory 'MMEffectResearch.a'
    $srcSummary = Join-Path $HostOutputDirectory 'summary.json'
    $srcDll = Join-Path $SessionOutputDirectory 'Mda.D3D9.Compatibility.dll'
    if (-not ((Test-Path -LiteralPath $srcArchive -PathType Leaf) -and
              (Test-Path -LiteralPath $srcSummary -PathType Leaf) -and
              (Test-Path -LiteralPath $srcDll -PathType Leaf))) {
        return
    }
    $rawSummary = Get-Content -LiteralPath $srcSummary -Raw -Encoding UTF8 | ConvertFrom-Json
    $archiveSha = Get-CiNormalizedSha256 $srcArchive
    $actualDllSha = Get-CiNormalizedSha256 $srcDll
    if ($actualDllSha -ine $NativeDllSha256) {
        throw 'Classic native DLL SHA-256 mismatch before cache save.'
    }

    # 写出脱敏 summary.json（零宿主机绝对路径，同时保留全部下游核验字段）
    $sanitizedSummary = [ordered]@{
        schemaVersion = [int]$rawSummary.schemaVersion
        status = [string]$rawSummary.status
        manifestSha256 = ([string]$rawSummary.manifestSha256).ToLowerInvariant()
        toolSha256 = ([string]$rawSummary.toolSha256).ToLowerInvariant()
        verifiedInputCount = [int]$rawSummary.verifiedInputCount
        archiveSha256 = $archiveSha
        archiveMemberCount = [int]$rawSummary.archiveMemberCount
    }

    if (Test-Path -LiteralPath $CacheDirectory) {
        Remove-Item -LiteralPath $CacheDirectory -Recurse -Force
    }
    $cacheHost = Join-Path $CacheDirectory 'host'
    $cacheSession = Join-Path $CacheDirectory 'session'
    New-Item -ItemType Directory -Force -Path $cacheHost, $cacheSession | Out-Null
    Copy-Item -LiteralPath $srcArchive -Destination (Join-Path $cacheHost 'MMEffectResearch.a') -Force
    Copy-Item -LiteralPath $srcDll -Destination (Join-Path $cacheSession 'Mda.D3D9.Compatibility.dll') -Force
    $cachedSummaryPath = Join-Path $cacheHost 'summary.json'
    [IO.File]::WriteAllText(
        $cachedSummaryPath,
        (($sanitizedSummary | ConvertTo-Json -Depth 6) + "`n"),
        [Text.UTF8Encoding]::new($false))

    $nativeDir = Join-Path $RepoRoot 'native/Mmd.Modern.D3D9.Compatibility'
    $cacheRecord = [ordered]@{
        schemaVersion = 1
        component = 'MDA.Classic.Native'
        zigSha256 = $ExpectedZigSha256.ToLowerInvariant()
        hostManifestSha256 = $PinnedHostManifestSha256.ToLowerInvariant()
        nativeInputs = @(Get-CiDirectoryInventory -Root $nativeDir -ExcludeDirectories @('__pycache__'))
        outputs = [ordered]@{
            archiveSha256 = $archiveSha
            summarySha256 = Get-CiNormalizedSha256 $cachedSummaryPath
            dllSha256 = $actualDllSha
        }
    }
    [IO.File]::WriteAllText(
        (Join-Path $CacheDirectory 'cache-manifest.json'),
        (($cacheRecord | ConvertTo-Json -Depth 8) + "`n"),
        [Text.UTF8Encoding]::new($false))
}
