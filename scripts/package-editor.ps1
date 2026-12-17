# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

<#
.SYNOPSIS
Stages an already published self-contained Windows x64 editor. Does not build, publish or run tests.
.DESCRIPTION
The default output is an internal, new .dev-cache directory. Only -CompileInstaller invokes Inno
Setup, after a completed release evidence file is supplied. No existing directory is removed or
overwritten. User projects, originals and LocalApplicationData settings are never modified.
Classic is omitted unless both explicit Classic input directories are supplied. Its app-local
Microsoft.DXSDK.D3DX 9.29.952.8 files and full terms are hash-pinned. A stage without Classic
release evidence remains unavailable at startup; compiling that component requires four passed
App composition/deployment checks bound to the exact App and native DLL.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishDirectory,
    [ValidatePattern('^\d+\.\d+\.\d+(\.\d+)?(-[0-9A-Za-z][0-9A-Za-z._-]*)?$')][string]$Version = '0.1.0',
    [string]$StageDirectory,
    [string]$BulletNativeLibrary,
    [string]$SoftBodyNativeLibrary,
    [string]$MikktspaceNativeLibrary,
    [string]$DxcDirectory,
    [string]$FfmpegDirectory,
    [string]$FfmpegEvidenceDirectory,
    [string]$FfmpegSourceDirectory,
    [string]$NugetPackages,
    [string]$ClassicNativeBuildDirectory,
    [string]$ClassicDirectXPackageDirectory,
    [string]$ClassicReleaseEvidence,
    [switch]$CompileInstaller,
    [string]$ReleaseEvidence,
    [string]$IsccPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'installer-components.ps1')
. (Join-Path $PSScriptRoot 'distribution-notices.ps1')
$includeClassic = [bool]$ClassicNativeBuildDirectory -and [bool]$ClassicDirectXPackageDirectory
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$workspaceRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot '..'))
$cacheBase = if ($env:ModernCacheRoot) { [IO.Path]::GetFullPath($env:ModernCacheRoot) } else { Join-Path $workspaceRoot '.dev-cache' }
$published = (Resolve-Path -LiteralPath $PublishDirectory).Path.TrimEnd('\', '/')
if (-not (Test-Path -LiteralPath $published -PathType Container)) { throw 'PublishDirectory must be a directory.' }

function Write-JsonFile($Value, [string]$Path) {
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 15), [Text.UTF8Encoding]::new($false))
}
function Copy-One([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) { throw "Required file missing: $Source" }
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($Destination)) | Out-Null
    if (Test-Path -LiteralPath $Destination) { throw "Refusing to overwrite: $Destination" }
    Copy-Item -LiteralPath $Source -Destination $Destination
}
function Find-PayloadFile([string]$Name) {
    return @(Find-PublishedPayloadFile $published $Name)
}
function Test-ExcludedPublishFile([string]$RelativePath) {
    $fileName = [IO.Path]::GetFileName($RelativePath)
    $component = Get-InstallerFileComponent $RelativePath
    # Native Classic files require independently verified local inputs, never the publish copy.
    return $RelativePath -match '(^|[\\/])(fixtures|tests|artifacts)([\\/]|$)' -or
        $component -in @('ClassicRuntime', 'LooseClassicNative') -or
        ($component -eq 'ClassicHost' -and -not $includeClassic) -or
        [IO.Path]::GetExtension($RelativePath) -eq '.pdb' -or
        (Test-ExcludedEditorBinary $fileName)
}

# Validate misplaced Classic managed assemblies before self-contained completeness checks
# to keep publish-layout diagnostics consistent with ci-package-installer.ps1.
foreach ($file in Get-ChildItem -LiteralPath $published -Recurse -File) {
    $null = Get-InstallerFileComponent ($file.FullName.Substring($published.Length + 1))
}

# A normal framework-dependent bin folder is intentionally rejected. RID-specific publishing is
# necessary for Avalonia/Skia native assets; a runtimeconfig alone does not establish portability.
$publishInfo = Assert-SelfContainedWinX64Publish $published
$deps = $publishInfo.Deps
$runtime = $publishInfo.RuntimeConfig
& (Join-Path $PSScriptRoot 'verify-bundled-plugins.ps1') -AppDirectory $published -SkipRuntimeLoad
Assert-UpscalingCrtProvenance $published
$nativeCandidates = @{
    'mmd_bullet.dll' = @(
        $BulletNativeLibrary,
        (Join-Path $cacheBase 'native/rigid/mmd_bullet.dll'),
        (Join-Path $cacheBase 'bullet/rigid/mmd_bullet.dll'),
        (Join-Path $workspaceRoot '.dev-cache/bullet/rigid/mmd_bullet.dll')
    )
    'mmd_bullet_soft.dll' = @(
        $SoftBodyNativeLibrary,
        (Join-Path $cacheBase 'native/soft/mmd_bullet_soft.dll'),
        (Join-Path $cacheBase 'bullet/soft/mmd_bullet_soft.dll'),
        (Join-Path $workspaceRoot '.dev-cache/bullet/soft/mmd_bullet_soft.dll')
    )
    'mmd_mikktspace.dll' = @(
        $MikktspaceNativeLibrary,
        (Join-Path $cacheBase 'native/mikk/mmd_mikktspace.dll'),
        (Join-Path $workspaceRoot '.dev-cache/mikktspace-native/mmd_mikktspace.dll')
    )
}
$verifiedNativePaths = @{}
foreach ($name in $nativeCandidates.Keys) {
    $verified = $nativeCandidates[$name] | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
    if (-not $verified) {
        throw "Verified native library missing for $name. Build native dependencies into ModernCacheRoot or pass -$($name -replace '\.dll$', '') path explicitly."
    }
    if ((Get-FileHash -LiteralPath (Find-PayloadFile $name) -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $verified -Algorithm SHA256).Hash) {
        throw "Native publish does not match the current verified runtime: $name ($verified). Do not package a mismatched native DLL."
    }
    $verifiedNativePaths[$name] = $verified
}

# Optional Classic inputs are assembled independently of the common managed adapters. Only
# this allowlist is copied: the project DLL statically contains the pinned MIT host; the two
# unmodified Microsoft release runtimes come from Microsoft.DXSDK.D3DX 9.29.952.8.
$classicFiles = [Collections.Generic.List[object]]::new()
$classicProvenance = $null
$classicReady = $false
$classicNativeIdentity = $null
if ([bool]$ClassicNativeBuildDirectory -ne [bool]$ClassicDirectXPackageDirectory) {
    throw 'Supply both -ClassicNativeBuildDirectory and -ClassicDirectXPackageDirectory, or neither.'
}
if ($ClassicReleaseEvidence -and -not $ClassicNativeBuildDirectory) { throw 'Classic release evidence requires its explicit runtime inputs.' }
if ($includeClassic) {
    foreach ($name in $classicHostFiles) {
        $relative = "$classicHostDirectory/$name"
        if (-not (Test-Path -LiteralPath (Join-Path $published $relative) -PathType Leaf)) {
            throw "Required Classic publish file missing: $relative"
        }
    }
    $classicBuild = (Resolve-Path -LiteralPath $ClassicNativeBuildDirectory).Path
    $classicPackage = (Resolve-Path -LiteralPath $ClassicDirectXPackageDirectory).Path
    $classicSummary = Get-Content -LiteralPath (Join-Path $classicBuild 'summary.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $classicNative = Join-Path $classicBuild 'Mda.D3D9.Compatibility.dll'
    $classicNativeIdentity = (Get-FileHash -LiteralPath $classicNative -Algorithm SHA256).Hash.ToLowerInvariant()
    $hostManifestHash = (Get-FileHash -LiteralPath (Join-Path $projectRoot 'compatibility/d3d9-mme-host/manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($classicSummary.schemaVersion -ne 1 -or $classicSummary.status -ne 'dll_linked_not_executed' -or
        $classicSummary.dllSha256 -ne $classicNativeIdentity -or $classicSummary.hostManifestSha256 -ne $hostManifestHash -or
        $classicSummary.hostArchiveSha256 -notmatch '^[a-f0-9]{64}$') { throw 'Classic native build identity or pinned host differs from its summary.' }
    $sourceIdentities = [Collections.Generic.List[object]]::new()
    $seenNativeSources = @{}
    foreach ($identity in $classicSummary.sourceInputs) {
        $name = [IO.Path]::GetFileName([string]$identity.path)
        $source = Join-Path $projectRoot ('native/Mmd.Modern.D3D9.Compatibility/' + $name)
        if ($seenNativeSources.ContainsKey($name) -or -not (Test-Path -LiteralPath $source -PathType Leaf) -or
            (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $identity.sha256) {
            throw "Classic native build no longer matches current source: $name"
        }
        $seenNativeSources[$name] = $true
        $sourceIdentities.Add([pscustomobject]@{ path = 'native/Mmd.Modern.D3D9.Compatibility/' + $name; sha256 = $identity.sha256 })
    }
    foreach ($name in @('mda_d3d9_session.h', 'session.cpp', 'frame_packet.hpp', 'visual_packet.hpp', 'surface.fx', 'build.py')) {
        if (-not $seenNativeSources.ContainsKey($name)) { throw "Classic build summary lacks current source identity: $name" }
    }
    $classicFiles.Add([pscustomobject]@{ source = $classicNative; path = 'Mda.D3D9.Compatibility.dll'; sha256 = $classicNativeIdentity })
    $directXInputs = @(
        @{ source = 'build/native/release/bin/x64/D3DX9_43.dll'; path = 'd3dx9_43.dll'; sha256 = '36b84dfa0ef9d3ff3549a7ad54d2a8032bd22c879219ee1a959137c4ef8786c4' },
        @{ source = 'build/native/release/bin/x64/D3DCompiler_43.dll'; path = 'd3dcompiler_43.dll'; sha256 = 'ffedb064adc25328b24dcf145b04045a867a5574c931516d7845babf2a08937f' },
        @{ source = 'LICENSE.txt'; path = 'licenses/Microsoft.DXSDK.D3DX/LICENSE.txt'; sha256 = 'd287af0e16fbcee5c96fba66a3030e2cb09e3a782b80553a27fc0e19c76f02fb' },
        @{ source = 'NOTICE.md'; path = 'licenses/Microsoft.DXSDK.D3DX/NOTICE.md'; sha256 = '4345a681ab4edb11118c2c60394b3cb1aba92d8921020cc1771f50143904d768' },
        @{ source = 'README.md'; path = 'licenses/Microsoft.DXSDK.D3DX/README.md'; sha256 = '75ca088678de1da6b1852c866c1c1b957e10635d6b4990312e12963b23156959' },
        @{ source = 'Microsoft.DXSDK.D3DX.nuspec'; path = 'licenses/Microsoft.DXSDK.D3DX/Microsoft.DXSDK.D3DX.nuspec'; sha256 = '33382aa602447726502b8c39da4e63158ebd116065463bf6adf26d49172cf464' }
    )
    foreach ($identity in $directXInputs) {
        $source = Join-Path $classicPackage $identity.source
        if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $identity.sha256) {
            throw "Classic DirectX input differs from the pinned official NuGet package: $($identity.source)"
        }
        $classicFiles.Add([pscustomobject]@{ source = $source; path = $identity.path; sha256 = $identity.sha256 })
    }
    $hostLicense = Join-Path $projectRoot 'compatibility/d3d9-mme-host/upstream/LICENSE'
    $hostLicenseHash = 'd808f870fd8fe49e6d1e34f763d9f2590bb619a10f009f934257e2ff7c968dfc'
    if ((Get-FileHash -LiteralPath $hostLicense -Algorithm SHA256).Hash -ne $hostLicenseHash) { throw 'The fixed MIT host license differs from its pin.' }
    $classicFiles.Add([pscustomobject]@{ source = $hostLicense; path = 'licenses/MikuDanceStudio/LICENSE'; sha256 = $hostLicenseHash })
    if ($ClassicReleaseEvidence) {
        $classicAcceptance = Get-Content -LiteralPath $ClassicReleaseEvidence -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($classicAcceptance.schemaVersion -ne 1 -or $classicAcceptance.status -ne 'passed' -or
            $classicAcceptance.payload.appSha256 -ne (Get-FileHash -LiteralPath (Join-Path $published 'Mda.App.dll') -Algorithm SHA256).Hash -or
            $classicAcceptance.payload.nativeSha256 -ne $classicNativeIdentity) { throw 'Classic acceptance is missing or bound to a different App/native payload.' }
        # portableProject covers the new App import/binding/save/open composition; existing
        # schema3 FX and X persistence evidence is referenced, not rerun by this packaging step.
        foreach ($id in @('previewExport', 'realProject', 'portableProject', 'runtimeDeployment')) {
            if (@($classicAcceptance.checks | Where-Object { $_.id -eq $id -and $_.status -eq 'passed' -and $_.evidence }).Count -ne 1) {
                throw "Classic acceptance needs one passed check with evidence: $id"
            }
        }
        $classicReady = $true
    }
    if ($CompileInstaller -and -not $classicReady) { throw 'Classic installer compilation requires -ClassicReleaseEvidence for this exact App/native payload.' }
    $classicProvenance = [ordered]@{ schemaVersion = 1; component = 'MDA.Classic'; originalMmdOrMmeBinariesIncluded = $false;
        host = @{ repository = 'https://github.com/jstzwj/MikuDanceStudio'; revision = 'bfb6297aa63a37770efcd3f7a599de5dd39be12b';
            license = 'MIT'; linkage = 'static in project native DLL'; manifestSha256 = $hostManifestHash; archiveSha256 = $classicSummary.hostArchiveSha256 };
        native = @{ sha256 = $classicNativeIdentity; sourceInputs = $sourceIdentities.ToArray(); toolSha256 = $classicSummary.toolSha256 };
        microsoft = @{ id = 'Microsoft.DXSDK.D3DX'; version = '9.29.952.8';
            source = 'https://api.nuget.org/v3-flatcontainer/microsoft.dxsdk.d3dx/9.29.952.8/microsoft.dxsdk.d3dx.9.29.952.8.nupkg';
            packageSha256 = 'ead0906ae8a26c18a7525da7490127a2110f7c58f18293738283e30e97c6ea4b';
            deployment = 'unmodified release x64, Windows application-local'; license = 'Microsoft proprietary; excluded from project MPL-2.0 license';
            licenseAcceptanceRequired = $true };
        acceptance = if ($classicReady) { @{ sha256 = (Get-FileHash -LiteralPath $ClassicReleaseEvidence -Algorithm SHA256).Hash.ToLowerInvariant();
            checks = @($classicAcceptance.checks | ForEach-Object { @{ id = $_.id; status = $_.status } }) } } else { $null } }
}

$releasePayloadIdentities = @()
if ($CompileInstaller) {
    if (-not $ReleaseEvidence) { throw 'Complete release acceptance checks and supply -ReleaseEvidence before compiling the installer.' }
    $acceptance = Assert-ReleaseAcceptanceEvidence $ReleaseEvidence
    # Bind every included publish file, including the app host/configuration, CLR, managed and
    # native/vendor runtimes. Stage-generated notices stay outside this publish binding;
    # the separately bundled DXC/FFmpeg tools are checked against their fixed identities.
    $releasePayloadIdentities = @(Assert-ReleasePayloadBinding -PublishedDir $published -BoundFiles @($acceptance.payload.files) -ExcludePredicate { param($rel) Test-ExcludedPublishFile $rel })
    if (-not $IsccPath) {
        $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($compiler) { $IsccPath = $compiler.Source }
        else {
            $IsccPath = @('C:/Program Files (x86)/Inno Setup 6/ISCC.exe', 'C:/Program Files/Inno Setup 6/ISCC.exe',
                'C:/Program Files (x86)/Inno Setup 7/ISCC.exe', 'C:/Program Files/Inno Setup 7/ISCC.exe') |
                Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        }
    }
    if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
        throw 'Inno Setup is not installed. See docs/development/build.md; this script never installs it.'
    }
}

$dxcManifestPath = Join-Path $projectRoot 'tools/dxc/manifest.json'
$dxcManifest = Get-Content -LiteralPath $dxcManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if (-not $DxcDirectory) {
    $dxcCandidates = @(
        $(if ($env:MMD_DXC_PATH) { [IO.Path]::GetDirectoryName($env:MMD_DXC_PATH) }),
        (Join-Path $cacheBase 'native/dxc'),
        (Join-Path $cacheBase "dxc/tools/dxc/$($dxcManifest.releaseTag)/bin/x64"),
        (Join-Path $workspaceRoot ".dev-cache/dxc/tools/dxc/$($dxcManifest.releaseTag)/bin/x64"),
        (Join-Path $workspaceRoot '.dev-cache/modern-dotnet/dxc/bin/x64')
    )
    $DxcDirectory = $dxcCandidates |
        Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $_ 'dxc.exe') -PathType Leaf) } | Select-Object -First 1
}
if (-not $DxcDirectory) { throw 'Pinned DXC missing. Prepare it separately with scripts/setup-dxc.ps1.' }
$dxcFiles = @(Get-DxcDistributionFiles $DxcDirectory (Join-Path $projectRoot 'tools/dxc/licenses'))

$ffmpegEvidence = if ($FfmpegEvidenceDirectory) { (Resolve-Path -LiteralPath $FfmpegEvidenceDirectory).Path } else { $null }
$ffmpegManifestPath = Join-Path $projectRoot 'tools/ffmpeg/manifest.json'
$ffmpegPin = Get-Content -LiteralPath $ffmpegManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$ffmpegProvenance = if ($ffmpegEvidence) {
    Get-Content -LiteralPath (Join-Path $ffmpegEvidence 'provenance.json') -Raw -Encoding UTF8 | ConvertFrom-Json
} else {
    $null
}
if (-not $FfmpegDirectory) {
    if ($ffmpegProvenance) {
        $FfmpegDirectory = [IO.Path]::GetDirectoryName($ffmpegProvenance.'ffmpeg.exe'.path)
    } else {
        $ffmpegCandidates = @(
            $(if ($env:MMD_FFMPEG_PATH) { [IO.Path]::GetDirectoryName($env:MMD_FFMPEG_PATH) }),
            (Join-Path $cacheBase 'ffmpeg/bin'),
            (Join-Path $workspaceRoot '.dev-cache/modern-dotnet/ffmpeg/bin')
        )
        $FfmpegDirectory = $ffmpegCandidates |
            Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $_ 'ffmpeg.exe') -PathType Leaf) } | Select-Object -First 1
    }
}
if (-not $FfmpegDirectory) { throw 'Pinned FFmpeg missing. Supply -FfmpegDirectory or prepare it with scripts/fetch-ffmpeg.ps1.' }
foreach ($name in @('ffmpeg.exe', 'ffprobe.exe')) {
    $file = Join-Path $FfmpegDirectory $name
    $expectedHash = if ($ffmpegProvenance) {
        $ffmpegProvenance.PSObject.Properties[$name].Value.sha256
    } else {
        [string]$ffmpegPin.files.$name
    }
    if (-not (Test-Path -LiteralPath $file -PathType Leaf) -or
        (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHash) {
        throw "FFmpeg differs from the verified pair: $name. Record and verify an updated toolchain before packaging it."
    }
}

if (-not $StageDirectory) {
    $stageName = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $StageDirectory = Join-Path $cacheBase ('editor-release/' + $stageName)
}
$stage = [IO.Path]::GetFullPath($StageDirectory).TrimEnd('\', '/')
if (Test-Path -LiteralPath $stage) { throw "StageDirectory must be new: $stage" }
if ($stage.StartsWith($published + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    $stage.Equals($published, [StringComparison]::OrdinalIgnoreCase)) { throw 'StageDirectory cannot be inside PublishDirectory.' }
foreach ($directory in Get-ChildItem -LiteralPath $published -Recurse -Directory) {
    if (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Publish reparse point is not accepted: $($directory.FullName)" }
}
if ($FfmpegSourceDirectory) {
    $sourceRoot = (Resolve-Path -LiteralPath $FfmpegSourceDirectory).Path.TrimEnd('\', '/')
    if (-not (Test-Path -LiteralPath $sourceRoot -PathType Container) -or
        $stage.StartsWith($sourceRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        $sourceRoot.StartsWith($stage + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        $sourceRoot.Equals($stage, [StringComparison]::OrdinalIgnoreCase)) { throw 'FFmpeg sources and staging must be independent directories.' }
    foreach ($item in Get-ChildItem -LiteralPath $sourceRoot -Recurse -Force) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "FFmpeg source reparse point is not accepted: $($item.FullName)" }
    }
}
New-Item -ItemType Directory -Path $stage | Out-Null
$payload = Join-Path $stage 'payload'
New-Item -ItemType Directory -Path $payload | Out-Null
$excluded = [Collections.Generic.List[string]]::new()
foreach ($file in Get-ChildItem -LiteralPath $published -Recurse -File) {
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Publish reparse point is not accepted: $($file.FullName)" }
    $relative = $file.FullName.Substring($published.Length + 1)
    if (Test-ExcludedPublishFile $relative) { $excluded.Add($relative); continue }
    if ($file.Extension -match '^\.(pmx|pmd|pmm|pma|vmd|vpd|mp4|avi)$') { throw "Unexpected model, project or media in publish: $relative" }
    Copy-One $file.FullName (Join-Path $payload $relative)
}
foreach ($file in $dxcFiles) { Copy-One $file.Source (Join-Path $payload ('tools/dxc/' + $file.Name)) }
if ($classicFiles.Count -ne 0) {
    $classicDestination = Join-Path $payload $classicRuntimeDirectory
    foreach ($file in $classicFiles) {
        if ((Get-FileHash -LiteralPath $file.source -Algorithm SHA256).Hash -ne $file.sha256) { throw "Classic source changed during staging: $($file.path)" }
        Copy-One $file.source (Join-Path $classicDestination $file.path)
    }
    Write-JsonFile $classicProvenance (Join-Path $classicDestination 'provenance.json')
    $classicIdentities = @(Get-ChildItem -LiteralPath $classicDestination -Recurse -File | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{ path = $_.FullName.Substring($classicDestination.Length + 1).Replace('\', '/'); bytes = $_.Length;
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    })
    Write-JsonFile ([ordered]@{ schemaVersion = 1; component = 'MDA.Classic'; architecture = 'win-x64'; abiVersion = 1;
        hostRevision = 'bfb6297aa63a37770efcd3f7a599de5dd39be12b'; productionReady = $classicReady;
        appSha256 = (Get-FileHash -LiteralPath (Join-Path $published 'Mda.App.dll') -Algorithm SHA256).Hash.ToLowerInvariant();
        files = $classicIdentities }) (Join-Path $classicDestination $classicRuntimeMarker)
}
Copy-One $dxcManifestPath (Join-Path $payload 'tools/dxc/upstream-manifest.json')
foreach ($name in @('ffmpeg.exe', 'ffprobe.exe')) { Copy-One (Join-Path $FfmpegDirectory $name) (Join-Path $payload ('tools/ffmpeg/' + $name)) }
if ($ffmpegEvidence) {
    foreach ($name in @('provenance.json', 'version.txt', 'buildconf.txt', 'license.txt')) {
        Copy-One (Join-Path $ffmpegEvidence $name) (Join-Path $payload ('licenses/FFmpeg/' + $name))
    }
} else {
    Copy-One $ffmpegManifestPath (Join-Path $payload 'licenses/FFmpeg/manifest.json')
    Copy-One (Join-Path $projectRoot 'tools/ffmpeg/README.md') (Join-Path $payload 'licenses/FFmpeg/README.md')
}
$ffmpegFullLicense = Join-Path ([IO.Path]::GetDirectoryName($FfmpegDirectory)) 'LICENSE'
$ffmpegSourceMaterialFileCount = 0
if ($FfmpegSourceDirectory) {
    $ffmpegSources = (Resolve-Path -LiteralPath $FfmpegSourceDirectory).Path.TrimEnd('\', '/')
    foreach ($file in Get-ChildItem -LiteralPath $ffmpegSources -Recurse -File) {
        Copy-One $file.FullName (Join-Path $payload ('licenses/FFmpeg/corresponding-source/' + $file.FullName.Substring($ffmpegSources.Length + 1)))
        $ffmpegSourceMaterialFileCount++
    }
}

$nativeManifestMap = @(
    @{ Dll = 'mmd_bullet.dll'; SourceName = 'build-manifest.json'; TargetName = 'mmd_bullet-build-manifest.json' },
    @{ Dll = 'mmd_bullet_soft.dll'; SourceName = 'build-manifest.json'; TargetName = 'mmd_bullet_soft-build-manifest.json' },
    @{ Dll = 'mmd_mikktspace.dll'; SourceName = 'mmd_mikktspace-build-manifest.json'; TargetName = 'mmd_mikktspace-build-manifest.json' }
)
$allNativeManifestsPresent = $true
foreach ($entry in $nativeManifestMap) {
    $destManifest = Join-Path $payload ('licenses/provenance/' + $entry.TargetName)
    if (Test-Path -LiteralPath $destManifest -PathType Leaf) { continue }
    $candidateManifest = Join-Path ([IO.Path]::GetDirectoryName($verifiedNativePaths[$entry.Dll])) $entry.SourceName
    if (Test-Path -LiteralPath $candidateManifest -PathType Leaf) {
        Copy-One $candidateManifest $destManifest
    } else {
        $allNativeManifestsPresent = $false
    }
}

Copy-CoreLegalAndFfmpegNotices `
    -RepoRoot $projectRoot `
    -PublishedDir $published `
    -PayloadDir $payload `
    -MikuDanceStudioNotice $mikuDanceStudioNotice `
    -FfmpegLicenseSource $ffmpegFullLicense

if ($allNativeManifestsPresent -and (Test-Path -LiteralPath (Join-Path $payload 'licenses/provenance') -PathType Container)) {
    Assert-NativeBuildProvenance $payload
}

# Keep actual license/notice texts separate from package metadata. A nuspec with an SPDX
# expression or license URL does not count as collecting the corresponding full license text.
# The published deps inventory also includes RID-specific packages absent from the base lock group.
# This material collection does not establish an exhaustive distribution compliance review.
if (-not $NugetPackages) { $NugetPackages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } elseif ($env:ModernCacheRoot) { Join-Path $cacheBase 'packages' } else { Join-Path $workspaceRoot '.dev-cache/modern-dotnet/packages' } }
$NugetPackages = [IO.Path]::GetFullPath($NugetPackages)
$null = Export-NuGetPackageNotices -Deps $deps -NugetPackages $NugetPackages -PayloadRoot $payload -RepoRoot $projectRoot
$null = Export-DotNetRuntimeNotices `
    -Deps $deps `
    -RuntimeConfig $runtime `
    -NugetPackages $NugetPackages `
    -PublishedRoot $published `
    -PayloadRoot $payload `
    -RepoRoot $projectRoot `
    -RequirePinnedPatch:$CompileInstaller
if ($CompileInstaller) { Copy-One (Resolve-Path -LiteralPath $ReleaseEvidence).Path (Join-Path $payload 'release-acceptance.json') }
Assert-ClassicPayload $payload $includeClassic
Assert-NuGetUpstreamNotices $payload $projectRoot
Assert-DistributionNotices $payload
$files = @(Get-ChildItem -LiteralPath $payload -Recurse -File | Sort-Object FullName | ForEach-Object {
    [pscustomobject]@{ path = $_.FullName.Substring($payload.Length + 1).Replace('\', '/'); bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
Write-JsonFile ([ordered]@{ schemaVersion = 1; product = 'MDA'; version = $Version; runtime = 'win-x64'; selfContained = $true;
    installerCompiled = $false; generatedUtc = [DateTime]::UtcNow.ToString('O'); ffmpegLicense = 'GPL-3.0-or-later';
    releaseEvidencePayloadBound = ($releasePayloadIdentities.Count -ne 0);
    classicComponentIncluded = $includeClassic; classicProductionReady = $classicReady;
    # Copying a supplied folder proves transport only. This script does not yet verify
    # exact FFmpeg/static-dependency revisions, modifications and build materials.
    ffmpegSourceMaterialIncluded = ($ffmpegSourceMaterialFileCount -gt 0);
    ffmpegSourceMaterialFileCount = $ffmpegSourceMaterialFileCount;
    ffmpegCorrespondingSourceIncluded = $false; ffmpegCorrespondingSourceStatus = 'not-verified';
    excludedDevelopmentFiles = @($excluded); files = $files }) (Join-Path $payload 'package-manifest.json')

if ($CompileInstaller) {
    # Re-enumerate as well as re-hash, so files added after the acceptance check cannot slip in.
    $null = @(Assert-ReleasePayloadBinding -PublishedDir $published -BoundFiles $releasePayloadIdentities -ExcludePredicate { param($rel) Test-ExcludedPublishFile $rel })
    foreach ($identity in $releasePayloadIdentities) {
        if (Test-ExcludedPublishFile $identity.path) { continue }
        $boundPath = Join-Path $payload $identity.path
        if (-not (Test-Path -LiteralPath $boundPath -PathType Leaf) -or
            (Get-FileHash -LiteralPath $boundPath -Algorithm SHA256).Hash -ne $identity.sha256) {
            throw "Release evidence payload changed during staging: $payload/$($identity.path)"
        }
    }
    $installerRoot = Join-Path $workspaceRoot 'deliverables/Installer'
    $installerOutput = Join-Path $installerRoot ([IO.Path]::GetFileName($stage))
    if (Test-Path -LiteralPath $installerOutput) { throw "Installer output must be new: $installerOutput" }
    & $IsccPath ('/DStageDir=' + $payload) ('/DMdaVersion=' + $Version) ('/DInstallerOutput=' + $installerOutput) (Join-Path $projectRoot 'installer/MDA.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE" }
    Write-Output "Installer compiled for validation: $installerOutput"
    Write-Output 'Installation, upgrade and uninstall validation remain necessary before delivery.'
}
Write-Output "Staged payload: $payload"
Write-Output 'Staging and a manifest do not constitute software acceptance. See docs/development/build.md.'
