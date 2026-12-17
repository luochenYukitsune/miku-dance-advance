#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
CI 用：整理包含现代引擎、FSR／XeSS 两种超分、Classic 传统引擎与完整第三方许可文本的目录，并用 Inno Setup 编译安装程序。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishedDirectory,
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+(\.\d+)?(-[0-9A-Za-z][0-9A-Za-z._-]*)?$')][string]$Version,
    [Parameter(Mandatory = $true)][string]$StageDirectory,
    [Parameter(Mandatory = $true)][string]$InstallerOutputDirectory,
    [string]$NugetPackages,
    [string]$IsccPath,
    [switch]$ModernOnly,
    [string]$ReleaseEvidence = '',
    [switch]$RequireFormalAcceptance,
    [string]$MetadataOutputDirectory = ''
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'installer-components.ps1')
. (Join-Path $PSScriptRoot 'distribution-notices.ps1')
$includeClassic = -not $ModernOnly
$isFormalMode = $RequireFormalAcceptance -or (-not [string]::IsNullOrWhiteSpace($ReleaseEvidence))

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path.TrimEnd('\', '/')
if (-not (Test-Path -LiteralPath $published -PathType Container)) {
    throw "PublishedDirectory must be an existing directory: $PublishedDirectory"
}

function Write-JsonUtf8($Value, [string]$Path) {
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($Path)) | Out-Null
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 15), [Text.UTF8Encoding]::new($false))
}

function Copy-CleanFile([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) { throw "缺少打包所需文件：$Source" }
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($Destination)) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Destination -Force
}

function Test-CiExcludedPublishFile([string]$RelativePath) {
    $normalized = $RelativePath.Replace('\', '/')
    $fileName = [IO.Path]::GetFileName($normalized)
    $component = Get-InstallerFileComponent $normalized
    return $normalized -ieq 'release-acceptance.json' -or
        $normalized -match '(^|/)(fixtures|tests|artifacts)(/|$)' -or
        [IO.Path]::GetExtension($normalized) -ieq '.pdb' -or
        $component -eq 'LooseClassicNative' -or
        (-not $includeClassic -and $component -in @('ClassicRuntime', 'ClassicHost')) -or
        (Test-ExcludedEditorBinary $fileName)
}

# Validate misplaced Classic managed assemblies before self-contained completeness checks
# so root/native layout violations surface directly even on minimal fixtures.
$publishedFiles = @(Get-ChildItem -LiteralPath $published -Recurse -File)
foreach ($file in $publishedFiles) {
    $null = Get-InstallerFileComponent ($file.FullName.Substring($published.Length + 1))
}

$publishInfo = Assert-SelfContainedWinX64Publish $published
$deps = $publishInfo.Deps
$runtime = $publishInfo.RuntimeConfig

$requiredToolFiles = @(
    'tools/dxc/dxc.exe', 'tools/dxc/dxcompiler.dll', 'tools/dxc/dxil.dll',
    'tools/ffmpeg/ffmpeg.exe', 'tools/ffmpeg/ffprobe.exe',
    'tools/upscaling/installed.json'
)
foreach ($rel in $requiredToolFiles) {
    $candidate = Join-Path $published $rel
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "自包含发布目录缺少必要组件：$rel"
    }
}

$classicReady = Get-ClassicRuntimeReadiness $published $includeClassic
Assert-UpscalingCrtProvenance $published
Assert-NativeBuildProvenance $published

$releasePayloadIdentities = @()
$acceptanceMode = 'ci-prerelease'
if ($isFormalMode) {
    if ([string]::IsNullOrWhiteSpace($ReleaseEvidence)) {
        throw '正式发行安装包禁止使用 ci-prerelease 占位回执，必须传入经真机验收并绑定 payload.files 的 -ReleaseEvidence。'
    }
    $acceptanceObj = Assert-ReleaseAcceptanceEvidence $ReleaseEvidence
    $releasePayloadIdentities = @(Assert-ReleasePayloadBinding -PublishedDir $published -BoundFiles @($acceptanceObj.payload.files) -ExcludePredicate { param($rel) Test-CiExcludedPublishFile $rel })
    if ($includeClassic -and -not $classicReady) {
        throw '正式发行安装包启用 Classic 组件时，classic-runtime.json 的 productionReady 必须为 true。'
    }
    $acceptanceMode = if ($acceptanceObj.PSObject.Properties.Match('mode').Count -gt 0 -and -not [string]::IsNullOrWhiteSpace([string]$acceptanceObj.mode)) {
        ([string]$acceptanceObj.mode).Trim()
    } else {
        'formal'
    }
}

& (Join-Path $PSScriptRoot 'verify-bundled-plugins.ps1') -AppDirectory $published -SkipRuntimeLoad

# CI 机器装有 VC 运行库，CPU 也和用户不同；在这里拦下用户电脑上加载不了的原生库。
python -m pip install --disable-pip-version-check capstone==5.0.6
if ($LASTEXITCODE) { throw 'capstone 安装失败。' }
python (Join-Path $repo 'scripts/check-native-portability.py') $published
if ($LASTEXITCODE) { throw '发布目录里有用户电脑上可能加载不了的原生库，见上方列表。' }

$ffmpegPin = Get-Content -LiteralPath (Join-Path $repo 'tools/ffmpeg/manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($name in @('ffmpeg.exe', 'ffprobe.exe')) {
    $expected = [string]$ffmpegPin.files.$name
    $actual = (Get-FileHash -LiteralPath (Join-Path $published "tools/ffmpeg/$name") -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "内置 $name 哈希与 tools/ffmpeg/manifest.json 不一致。"
    }
}

if (Test-Path -LiteralPath $StageDirectory) { throw "StageDirectory 必须是新目录：$StageDirectory" }
if (Test-Path -LiteralPath $InstallerOutputDirectory) { throw "InstallerOutputDirectory 必须是新目录：$InstallerOutputDirectory" }
New-Item -ItemType Directory -Force -Path $StageDirectory, $InstallerOutputDirectory | Out-Null
$stage = (Resolve-Path -LiteralPath $StageDirectory).Path
$installerOut = (Resolve-Path -LiteralPath $InstallerOutputDirectory).Path
$payload = Join-Path $stage 'payload'
New-Item -ItemType Directory -Force -Path $payload | Out-Null

$excluded = [Collections.Generic.List[string]]::new()
foreach ($file in $publishedFiles) {
    $rel = $file.FullName.Substring($published.Length + 1).Replace('\', '/')
    if (Test-CiExcludedPublishFile $rel) {
        $excluded.Add($rel)
        continue
    }
    if ($file.Extension -match '^\.(pmx|pmd|pmm|pma|pmc|vmd|vpd|mp4|avi)$') {
        throw "发布目录出现不允许分发的模型、工程或媒体文件：$rel"
    }
    Copy-CleanFile $file.FullName (Join-Path $payload $rel)
}

Copy-CleanFile (Join-Path $repo 'tools/dxc/manifest.json') (Join-Path $payload 'tools/dxc/upstream-manifest.json')
Copy-CoreLegalAndFfmpegNotices `
    -RepoRoot $repo `
    -PublishedDir $published `
    -PayloadDir $payload `
    -MikuDanceStudioNotice $mikuDanceStudioNotice

if (-not $NugetPackages) { $NugetPackages = $env:NUGET_PACKAGES }
$null = Export-NuGetPackageNotices -Deps $deps -NugetPackages $NugetPackages -PayloadRoot $payload -RepoRoot $repo
$dotnetRuntimeCollection = Export-DotNetRuntimeNotices `
    -Deps $deps `
    -RuntimeConfig $runtime `
    -NugetPackages $NugetPackages `
    -PublishedRoot $published `
    -PayloadRoot $payload `
    -RepoRoot $repo `
    -RequirePinnedPatch:$isFormalMode

Assert-ClassicPayload $payload $includeClassic
Assert-NuGetUpstreamNotices $payload $repo
Assert-DistributionNotices $payload
$stagedFiles = @(Get-ChildItem -LiteralPath $payload -Recurse -File | Sort-Object FullName | ForEach-Object {
    [ordered]@{
        path = $_.FullName.Substring($payload.Length + 1).Replace('\', '/')
        bytes = $_.Length
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
})

$payloadAcceptancePath = Join-Path $payload 'release-acceptance.json'
if ($isFormalMode) {
    Copy-CleanFile (Resolve-Path -LiteralPath $ReleaseEvidence).Path $payloadAcceptancePath
    $null = @(Assert-ReleasePayloadBinding -PublishedDir $published -BoundFiles $releasePayloadIdentities -ExcludePredicate { param($rel) Test-CiExcludedPublishFile $rel })
    foreach ($identity in $releasePayloadIdentities) {
        if (Test-CiExcludedPublishFile $identity.path) { continue }
        $boundPath = Join-Path $payload $identity.path
        if (-not (Test-Path -LiteralPath $boundPath -PathType Leaf) -or
            (Get-PackagingSha256 $boundPath) -ine $identity.sha256) {
            throw "正式验收载荷在暂存期间发生变更：$($identity.path)"
        }
    }
} else {
    Write-JsonUtf8 ([ordered]@{
        schemaVersion = 1
        mode = 'ci-prerelease'
        formalReleaseEligible = $false
        status = 'passed'
        generatedUtc = [DateTime]::UtcNow.ToString('O')
        commit = if ($env:GITHUB_SHA) { $env:GITHUB_SHA } else { '' }
        payload = [ordered]@{ fileCount = $stagedFiles.Count }
    }) $payloadAcceptancePath
}
# Include the receipt itself in the installed payload identity, as in package-editor.
$acceptance = Get-Item -LiteralPath $payloadAcceptancePath
$stagedFiles += [ordered]@{
    path = $acceptance.Name
    bytes = $acceptance.Length
    sha256 = (Get-FileHash -LiteralPath $acceptance.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}

$payloadManifestPath = Join-Path $payload 'package-manifest.json'
Write-JsonUtf8 ([ordered]@{
    schemaVersion = 1
    product = 'MDA'
    version = $Version
    runtime = 'win-x64'
    selfContained = $true
    installerCompiled = $true
    generatedUtc = [DateTime]::UtcNow.ToString('O')
    ffmpegLicense = 'GPL-3.0-or-later'
    releaseEvidencePayloadBound = $isFormalMode
    acceptanceMode = $acceptanceMode
    classicComponentIncluded = $includeClassic
    classicProductionReady = $classicReady
    bundledStylePlugins = @('mda.style.star-rail', 'mda.style.wuthering-waves', 'mda.style.endfield')
    excludedDevelopmentFiles = @($excluded)
    files = $stagedFiles
}) $payloadManifestPath

if (-not $IsccPath) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        $IsccPath = $cmd.Source
    } else {
        $IsccPath = @(
            'C:/Program Files (x86)/Inno Setup 6/ISCC.exe',
            'C:/Program Files/Inno Setup 6/ISCC.exe',
            'C:/Program Files (x86)/Inno Setup 7/ISCC.exe',
            'C:/Program Files/Inno Setup 7/ISCC.exe'
        ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw '未找到 Inno Setup 编译器 ISCC.exe。'
}

& $IsccPath '/Qp' ("/DStageDir=$payload") ("/DMdaVersion=$Version") ("/DInstallerOutput=$installerOut") (Join-Path $repo 'installer/MDA.iss')
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup 编译失败（退出码 $LASTEXITCODE）。"
}

$setupExe = Join-Path $installerOut "MDA-$Version-win-x64-setup.exe"
if (-not (Test-Path -LiteralPath $setupExe -PathType Leaf)) {
    throw "未找到产出的安装程序：$setupExe"
}

$metaOut = if ([string]::IsNullOrWhiteSpace($MetadataOutputDirectory)) {
    $installerOut
} else {
    New-Item -ItemType Directory -Force -Path $MetadataOutputDirectory | Out-Null
    (Resolve-Path -LiteralPath $MetadataOutputDirectory).Path
}
$sidecarAcceptance = Join-Path $metaOut 'release-acceptance.json'
$sidecarManifest = Join-Path $metaOut 'package-manifest.json'
Copy-CleanFile $payloadAcceptancePath $sidecarAcceptance
Copy-CleanFile $payloadManifestPath $sidecarManifest

$installerItem = Get-Item -LiteralPath $setupExe
$installerMeta = [ordered]@{
    schemaVersion = 1
    installerFile = $installerItem.Name
    installerSha256 = Get-PackagingSha256 $setupExe
    installerBytes = [long]$installerItem.Length
    version = $Version
    commit = if ($env:GITHUB_SHA) { $env:GITHUB_SHA } else { '' }
    acceptanceMode = $acceptanceMode
    acceptanceSha256 = Get-PackagingSha256 $sidecarAcceptance
    packageManifestSha256 = Get-PackagingSha256 $sidecarManifest
    classicComponentIncluded = $includeClassic
    classicProductionReady = $classicReady
    runtimePackVersion = [string]$dotnetRuntimeCollection.runtimePackVersion
    runtimePackPinMatched = [bool]$dotnetRuntimeCollection.pinMatched
    sdkRootContaminationBlocked = [bool]$dotnetRuntimeCollection.sdkRootContaminationBlocked
}
Write-JsonUtf8 $installerMeta (Join-Path $metaOut 'installer-meta.json')

$sizeMb = [math]::Round($installerItem.Length / 1MB, 2)
Write-Output "安装包编译完成：$setupExe（$sizeMb MB）"
