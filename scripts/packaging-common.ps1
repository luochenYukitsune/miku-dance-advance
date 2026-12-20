#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Shared packaging validation, legal/notice staging, Classic readiness reading,
# native build provenance verification, and formal release acceptance checks.
# Dot-sourced by scripts/distribution-notices.ps1 (used by package-editor.ps1 and ci-package-installer.ps1).
# Note: Get-ClassicRuntimeReadiness requires scripts/installer-components.ps1 to be dot-sourced first
# (provides Assert-ClassicPayload).

$script:PinnedGplv3Sha256 = '8ceb4b9ee5adedde47b31e975c1d90c73ad27b6b165a1dcd80c7c545eb65b903'
$script:RequiredReleaseAcceptanceChecks = @(
    'editorWorkflow',
    'gpuAndVisual',
    'saveReopen',
    'imageAndVideoExport',
    'localizationAndKeyboard',
    'outsideWorkspace'
)

function Get-PackagingSha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-NoHostAbsolutePathText([string]$RawText) {
    if ([string]::IsNullOrEmpty($RawText)) { return $true }
    if ($RawText -match '(?:^|[^A-Za-z0-9_])[A-Za-z]:[\\/]' -or
        $RawText -match '(?:^|["\s=])/(?:home|Users|tmp|var|opt|root|mnt|private)/' -or
        $RawText.Contains('\\\\')) {
        return $false
    }
    return $true
}

function Find-PublishedPayloadFile([string]$PublishedDir, [string]$Name) {
    $candidates = @(
        (Join-Path $PublishedDir $Name),
        (Join-Path $PublishedDir ("runtimes/win-x64/native/" + $Name))
    )
    return @($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1)
}

function Assert-SelfContainedWinX64Publish([string]$PublishedDir) {
    $root = [IO.Path]::GetFullPath($PublishedDir).TrimEnd('\', '/')
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "PublishDirectory must be an existing directory: $PublishedDir"
    }

    $requiredFiles = @(
        'Mda.App.exe', 'Mda.App.dll', 'Mda.App.deps.json',
        'Mda.App.runtimeconfig.json', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll',
        'System.Private.CoreLib.dll', 'Yukiori.Rendering.D3D12.dll', 'Yukiori.ViewOutput.D3D12.dll',
        'mmd_bullet.dll', 'mmd_bullet_soft.dll', 'mmd_mikktspace.dll',
        'libSkiaSharp.dll', 'libHarfBuzzSharp.dll', 'av_libglesv2.dll'
    )
    foreach ($name in $requiredFiles) {
        if (@(Find-PublishedPayloadFile $root $name).Count -eq 0) {
            throw "Not a complete win-x64 self-contained publish: missing $name"
        }
    }

    $runtimeConfigPath = Join-Path $root 'Mda.App.runtimeconfig.json'
    $runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $runtimeConfig.runtimeOptions -or
        $runtimeConfig.runtimeOptions.PSObject.Properties.Name -contains 'framework' -or
        $runtimeConfig.runtimeOptions.PSObject.Properties.Name -contains 'frameworks') {
        throw 'Framework-dependent runtimeconfig is not accepted. Publish with --self-contained true.'
    }

    $depsPath = Join-Path $root 'Mda.App.deps.json'
    $deps = Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $deps.runtimeTarget -or [string]$deps.runtimeTarget.name -notmatch '/win-x64$') {
        throw 'The publish runtime target must be win-x64.'
    }

    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Publish reparse point is not accepted: $($item.FullName)"
        }
    }

    return [pscustomobject]@{
        Deps = $deps
        RuntimeConfig = $runtimeConfig
    }
}

function Assert-UpscalingCrtProvenance([string]$PublishedDir) {
    $root = [IO.Path]::GetFullPath($PublishedDir).TrimEnd('\', '/')
    $upscalingRoot = Join-Path $root 'tools/upscaling'
    if (-not (Test-Path -LiteralPath $upscalingRoot -PathType Container)) { return }

    foreach ($retiredPath in @((Join-Path $upscalingRoot 'dlss'), (Join-Path $upscalingRoot 'licenses/dlss'))) {
        if (Test-Path -LiteralPath $retiredPath) {
            throw "Retired upscaling provider directory is forbidden: $retiredPath"
        }
    }

    $crtProviders = [ordered]@{
        fsr = 'amd_fidelityfx_loader_dx12.dll'
        xess = 'libxess.dll'
    }
    $includedProviders = @($crtProviders.Keys | Where-Object {
        Test-Path -LiteralPath (Join-Path $upscalingRoot ($_ + '/' + $crtProviders[$_])) -PathType Leaf
    } | Sort-Object)
    if ($includedProviders.Count -eq 0) { return }

    $crtNoticeRoot = Join-Path $upscalingRoot 'licenses/vc-runtime'
    $crtProvenancePath = Join-Path $crtNoticeRoot 'provenance.json'
    if (-not (Test-Path -LiteralPath $crtProvenancePath -PathType Leaf)) {
        throw 'Vendor runtime payload needs the VC runtime provenance and license. Run scripts/stage-editor-crt.ps1 first.'
    }

    $crtProvenance = Get-Content -LiteralPath $crtProvenancePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($crtProvenance.schemaVersion -ne 1 -or
        $crtProvenance.unmodified -ne $true -or
        [string]$crtProvenance.architecture -cne 'AMD64' -or
        [version]$crtProvenance.fileVersion -lt [version]'14.44.35229.0') {
        throw 'Invalid or outdated VC runtime provenance.'
    }

    if ($crtProvenance.PSObject.Properties.Match('providers').Count -eq 0 -or $null -eq $crtProvenance.providers) {
        throw 'VC runtime provenance is missing required providers list. Re-stage with scripts/stage-editor-crt.ps1.'
    }
    $declaredProviders = @($crtProvenance.providers | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | ForEach-Object { ([string]$_).ToLowerInvariant() } | Sort-Object -Unique)
    if ($declaredProviders.Count -eq 0) {
        throw 'VC runtime provenance providers list is empty. Re-stage with scripts/stage-editor-crt.ps1.'
    }
    if ($declaredProviders -contains 'dlss') {
        throw 'Retired upscaling provider dlss is not allowed in VC runtime provenance.'
    }
    if (($declaredProviders -join ',') -cne ($includedProviders -join ',')) {
        throw "VC runtime provenance providers ($($declaredProviders -join ', ')) do not match staged upscaling providers ($($includedProviders -join ', '))."
    }

    $crtLicensePath = Join-Path $crtNoticeRoot 'Visual-C-V14-Runtime-2026-License.docx'
    if (-not (Test-Path -LiteralPath $crtLicensePath -PathType Leaf) -or
        (Get-PackagingSha256 $crtLicensePath) -ine [string]$crtProvenance.license.sha256) {
        throw 'The complete VC runtime license is missing or differs from provenance.'
    }

    foreach ($crtName in @('msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')) {
        $crtIdentity = @($crtProvenance.files | Where-Object { ([string]$_.name) -ieq $crtName })
        if ($crtIdentity.Count -ne 1 -or ([string]$crtIdentity[0].sha256) -notmatch '^[A-Fa-f0-9]{64}$') {
            throw "VC runtime provenance needs one identity: $crtName"
        }
        foreach ($provider in $includedProviders) {
            $crtPath = Join-Path $upscalingRoot ($provider + '/' + $crtName)
            if (-not (Test-Path -LiteralPath $crtPath -PathType Leaf) -or
                (Get-PackagingSha256 $crtPath) -ine [string]$crtIdentity[0].sha256) {
                throw "Vendor runtime dependency is missing or changed: $provider/$crtName"
            }
        }
    }
}

function Copy-NativeBuildProvenance {
    param(
        [Parameter(Mandatory = $true)][string]$WorkNativeDirectory,
        [Parameter(Mandatory = $true)][string]$OutputDirectory
    )
    $nativeRoot = [IO.Path]::GetFullPath($WorkNativeDirectory).TrimEnd('\', '/')
    $outRoot = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\', '/')
    $provenanceDest = Join-Path $outRoot 'licenses/provenance'
    $mikkSourceDest = Join-Path $outRoot 'licenses/source/native/Mmd.Modern.Mikktspace'
    New-Item -ItemType Directory -Force -Path $provenanceDest, $mikkSourceDest | Out-Null

    $manifestCopies = @(
        @{ Source = (Join-Path $nativeRoot 'rigid/build-manifest.json'); Dest = (Join-Path $provenanceDest 'mmd_bullet-build-manifest.json') },
        @{ Source = (Join-Path $nativeRoot 'soft/build-manifest.json'); Dest = (Join-Path $provenanceDest 'mmd_bullet_soft-build-manifest.json') },
        @{ Source = (Join-Path $nativeRoot 'mikk/mmd_mikktspace-build-manifest.json'); Dest = (Join-Path $provenanceDest 'mmd_mikktspace-build-manifest.json') }
    )
    foreach ($entry in $manifestCopies) {
        if (-not (Test-Path -LiteralPath $entry.Source -PathType Leaf)) {
            throw "Missing native build provenance manifest: $($entry.Source)"
        }
        Copy-Item -LiteralPath $entry.Source -Destination $entry.Dest -Force
    }

    foreach ($noticeName in @('LICENSE.MikkTSpace.txt', 'UPSTREAM.json')) {
        $src = Join-Path $nativeRoot ('mikk/' + $noticeName)
        if (-not (Test-Path -LiteralPath $src -PathType Leaf)) {
            throw "Missing MikkTSpace notice file in native build output: $src"
        }
        Copy-Item -LiteralPath $src -Destination (Join-Path $mikkSourceDest $noticeName) -Force
    }
}

function Assert-NativeBuildProvenance([string]$RootDir) {
    $root = [IO.Path]::GetFullPath($RootDir).TrimEnd('\', '/')
    $provenanceDir = Join-Path $root 'licenses/provenance'
    if (-not (Test-Path -LiteralPath $provenanceDir -PathType Container)) {
        throw "Missing native build provenance directory: $provenanceDir"
    }

    $entries = @(
        @{ Manifest = 'mmd_bullet-build-manifest.json'; Dll = 'mmd_bullet.dll' },
        @{ Manifest = 'mmd_bullet_soft-build-manifest.json'; Dll = 'mmd_bullet_soft.dll' },
        @{ Manifest = 'mmd_mikktspace-build-manifest.json'; Dll = 'mmd_mikktspace.dll' }
    )
    foreach ($entry in $entries) {
        $manifestPath = Join-Path $provenanceDir $entry.Manifest
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
            throw "Missing native build provenance manifest: licenses/provenance/$($entry.Manifest)"
        }
        $raw = [IO.File]::ReadAllText($manifestPath, [Text.UTF8Encoding]::new($false))
        if (-not (Test-NoHostAbsolutePathText $raw)) {
            throw "Native build provenance manifest contains a host absolute path: licenses/provenance/$($entry.Manifest)"
        }
        $parsed = $raw | ConvertFrom-Json
        if ($parsed.PSObject.Properties.Match('exitCode').Count -eq 0 -or [int]$parsed.exitCode -ne 0) {
            throw "Native build provenance manifest exitCode is not 0: licenses/provenance/$($entry.Manifest)"
        }
        if ($parsed.PSObject.Properties.Match('compilerExitCode').Count -gt 0 -and [int]$parsed.compilerExitCode -ne 0) {
            throw "Native build provenance manifest compilerExitCode is not 0: licenses/provenance/$($entry.Manifest)"
        }
        $expectedSha = [string]$parsed.sha256
        if ($expectedSha -notmatch '^[A-Fa-f0-9]{64}$') {
            throw "Native build provenance manifest has invalid sha256: licenses/provenance/$($entry.Manifest)"
        }
        $dllMatches = @(Find-PublishedPayloadFile $root $entry.Dll)
        if ($dllMatches.Count -eq 0) {
            throw "Missing published native DLL for provenance check: $($entry.Dll)"
        }
        $actualSha = Get-PackagingSha256 $dllMatches[0]
        if ($actualSha -ine $expectedSha) {
            throw "Native DLL SHA-256 mismatch against provenance manifest ($($entry.Dll)): actual=$actualSha expected=$expectedSha"
        }
    }

    $mikkLicense = Join-Path $root 'licenses/source/native/Mmd.Modern.Mikktspace/LICENSE.MikkTSpace.txt'
    if (-not (Test-Path -LiteralPath $mikkLicense -PathType Leaf)) {
        throw 'Missing MikkTSpace license archive: licenses/source/native/Mmd.Modern.Mikktspace/LICENSE.MikkTSpace.txt'
    }
}

function Get-LinkedSourceNoticeList {
    return @(
        'third_party/smaa/LICENSE.txt',
        'third_party/fsr1/LICENSE.txt',
        'third_party/fsr-api/LICENSE.md',
        'third_party/fsr-api/3rdpartynotice.md',
        'third_party/xess-api/LICENSE.txt',
        'third_party/xess-api/third-party-programs.txt',
        'third_party/saba/LICENCE.txt',
        'third_party/nanoem-pmm/LICENSE.MIT',
        'third_party/nanoem-pmm/LICENSE.md',
        'third_party/nanoem-pmm/LICENSE.MPL',
        'native/Mmd.Modern.Mikktspace/LICENSE.MikkTSpace.txt',
        'src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT'
    )
}

function Get-SharedSourceNoticeList([string]$MikuDanceStudioNotice) {
    return (Get-LinkedSourceNoticeList) + @(
        'third_party/bullet-2.75/BulletLicense.txt',
        'native/Mmd.Modern.Mikktspace/UPSTREAM.json',
        'src/Yukiori.Formats/LICENSE.unicode.txt',
        $MikuDanceStudioNotice,
        'src/Yukiori.Formats/Resources/README.md',
        'src/Mda.App/Assets/Icons/LICENSE-Phosphor.txt',
        'src/Mda.App/Assets/Icons/LICENSE-SukiUI.txt'
    )
}

function Copy-IdempotentLegalFile([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        throw "Required legal/notice file missing: $Source"
    }
    $sourceHash = Get-PackagingSha256 $Source
    if (Test-Path -LiteralPath $Destination -PathType Leaf) {
        $existingHash = Get-PackagingSha256 $Destination
        if ($existingHash -ine $sourceHash) {
            throw "Refusing to overwrite conflicting destination file: $Destination"
        }
        return
    }
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($Destination)) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Destination
    if ((Get-PackagingSha256 $Destination) -ine $sourceHash) {
        throw "Distribution SHA256 mismatch after copy: $Destination"
    }
}

function Copy-EditorNoticeDocuments([string]$RepoRoot, [string]$PayloadDir) {
    # Keep both copies of the repository documents byte-identical. Only stage
    # approved notice files, never arbitrary paths read from Markdown.
    $relativePaths = @(
        'LICENSE'
        'LICENSING.md'
        'THIRD_PARTY_NOTICES.md'
        Get-LinkedSourceNoticeList
        'src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt'
        'src/Yukiori.Animation/LICENSE.BabylonMmd.txt'
        # The linked manifest needs its complete set of pinned companions.
        'third_party/nuget-notices/manifest.json'
        foreach ($file in Get-NuGetUpstreamNoticeFiles $RepoRoot) {
            'third_party/nuget-notices/' + $file.RelativePath
        }
    )
    foreach ($root in $PayloadDir, (Join-Path $PayloadDir 'licenses/MDA')) {
        foreach ($relative in $relativePaths) {
            Copy-IdempotentLegalFile (Join-Path $RepoRoot $relative) (Join-Path $root $relative)
        }
    }
}

function Copy-CoreLegalAndFfmpegNotices {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$PublishedDir,
        [Parameter(Mandatory = $true)][string]$PayloadDir,
        [Parameter(Mandatory = $true)][string]$MikuDanceStudioNotice,
        [string]$FfmpegLicenseSource = ''
    )
    $repo = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
    $published = [IO.Path]::GetFullPath($PublishedDir).TrimEnd('\', '/')
    $payload = [IO.Path]::GetFullPath($PayloadDir).TrimEnd('\', '/')

    Copy-EditorNoticeDocuments $repo $payload
    Copy-IdempotentLegalFile (Join-Path $repo 'CHANGELOG.md') (Join-Path $payload 'CHANGELOG.md')

    $releaseNotesSource = Join-Path $repo 'docs/RELEASE_NOTES_V1.md'
    if (-not (Test-Path -LiteralPath $releaseNotesSource -PathType Leaf)) {
        $releaseNotesSource = Join-Path $repo 'CHANGELOG.md'
    }
    Copy-IdempotentLegalFile $releaseNotesSource (Join-Path $payload 'RELEASE_NOTES.md')

    foreach ($rel in Get-SharedSourceNoticeList $MikuDanceStudioNotice) {
        Copy-IdempotentLegalFile (Join-Path $repo $rel) (Join-Path $payload ('licenses/source/' + $rel))
    }

    $ffmpegTarget = Join-Path $payload 'licenses/FFmpeg/COPYING.GPLv3'
    if (-not (Test-Path -LiteralPath $ffmpegTarget -PathType Leaf)) {
        $candidates = @(
            $FfmpegLicenseSource,
            (Join-Path $published 'licenses/FFmpeg/COPYING.GPLv3'),
            (Join-Path $published 'licenses/FFmpeg/LICENSE')
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }
        $selectedSource = @($candidates | Select-Object -First 1)
        if ($selectedSource.Count -eq 0) {
            throw 'Missing FFmpeg GPLv3 license text (COPYING.GPLv3).'
        }
        Copy-IdempotentLegalFile $selectedSource[0] $ffmpegTarget
    }

    $actualGplHash = Get-PackagingSha256 $ffmpegTarget
    if ($actualGplHash -ine $script:PinnedGplv3Sha256) {
        throw "FFmpeg licenses/FFmpeg/COPYING.GPLv3 SHA-256 mismatch (actual=$actualGplHash expected=$($script:PinnedGplv3Sha256))."
    }

    $legacyFfmpegLicense = Join-Path $payload 'licenses/FFmpeg/LICENSE'
    if (Test-Path -LiteralPath $legacyFfmpegLicense -PathType Leaf) {
        Remove-Item -LiteralPath $legacyFfmpegLicense -Force
    }
}

function Get-ClassicRuntimeReadiness([string]$RootDir, [bool]$IncludeClassic) {
    # Modern-only packaging may crop a full publish directory containing classic-host/ or
    # tools/classic/; staging filters exclude them and Assert-ClassicPayload enforces absence
    # on the staged payload directory instead.
    if (-not $IncludeClassic) { return $false }
    if (-not (Get-Command -Name 'Assert-ClassicPayload' -CommandType Function -ErrorAction SilentlyContinue)) {
        throw 'Get-ClassicRuntimeReadiness requires scripts/installer-components.ps1 to be dot-sourced first (missing Assert-ClassicPayload).'
    }
    $root = [IO.Path]::GetFullPath($RootDir).TrimEnd('\', '/')
    Assert-ClassicPayload $root $true

    $classicRoot = Join-Path $root 'tools/classic'
    $runtimePath = Join-Path $classicRoot 'classic-runtime.json'
    $provenancePath = Join-Path $classicRoot 'provenance.json'
    if (-not (Test-Path -LiteralPath $runtimePath -PathType Leaf)) {
        throw "Missing Classic runtime manifest: $runtimePath"
    }
    if (-not (Test-Path -LiteralPath $provenancePath -PathType Leaf)) {
        throw "Missing Classic provenance manifest: $provenancePath"
    }

    $runtime = Get-Content -LiteralPath $runtimePath -Raw -Encoding UTF8 | ConvertFrom-Json
    $provenance = Get-Content -LiteralPath $provenancePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($runtime.schemaVersion -ne 1 -or
        [string]$runtime.component -cne 'MDA.Classic' -or
        [string]$runtime.architecture -cne 'win-x64') {
        throw "Invalid Classic runtime manifest header: $runtimePath"
    }
    if ($provenance.schemaVersion -ne 1 -or
        [string]$provenance.component -cne 'MDA.Classic' -or
        $provenance.originalMmdOrMmeBinariesIncluded -ne $false) {
        throw "Invalid Classic provenance manifest header: $provenancePath"
    }

    $appDllPath = Join-Path $root 'Mda.App.dll'
    if (-not (Test-Path -LiteralPath $appDllPath -PathType Leaf)) {
        throw "Missing Mda.App.dll for Classic readiness check: $appDllPath"
    }
    $actualAppSha = Get-PackagingSha256 $appDllPath
    if ([string]$runtime.appSha256 -ine $actualAppSha) {
        throw "Classic runtime manifest appSha256 does not match Mda.App.dll (manifest=$($runtime.appSha256), actual=$actualAppSha)."
    }

    $nativeDllPath = Join-Path $classicRoot 'Mda.D3D9.Compatibility.dll'
    if (-not (Test-Path -LiteralPath $nativeDllPath -PathType Leaf)) {
        throw "Missing Classic native DLL: $nativeDllPath"
    }
    $actualNativeSha = Get-PackagingSha256 $nativeDllPath
    if ([string]$provenance.native.sha256 -ine $actualNativeSha) {
        throw 'Classic provenance native.sha256 does not match Mda.D3D9.Compatibility.dll.'
    }

    $classicFiles = @($runtime.files)
    if ($classicFiles.Count -ne 9) {
        throw "Classic runtime manifest expected 9 file entries (found $($classicFiles.Count))."
    }
    foreach ($item in $classicFiles) {
        $rel = ([string]$item.path).Replace('\', '/')
        if ([string]::IsNullOrWhiteSpace($rel) -or [IO.Path]::IsPathRooted($rel) -or $rel.Contains('..')) {
            throw "Invalid Classic runtime file path: $rel"
        }
        $diskPath = Join-Path $classicRoot $rel
        if (-not (Test-Path -LiteralPath $diskPath -PathType Leaf)) {
            throw "Classic runtime file missing on disk: tools/classic/$rel"
        }
        $actualBytes = (Get-Item -LiteralPath $diskPath).Length
        if ($actualBytes -ne [long]$item.bytes) {
            throw "Classic runtime file size mismatch: tools/classic/$rel"
        }
        if ((Get-PackagingSha256 $diskPath) -ine [string]$item.sha256) {
            throw "Classic runtime file SHA-256 mismatch: tools/classic/$rel"
        }
    }

    return [bool]$runtime.productionReady
}

function Assert-ReleaseAcceptanceEvidence([string]$EvidencePath) {
    if ([string]::IsNullOrWhiteSpace($EvidencePath) -or -not (Test-Path -LiteralPath $EvidencePath -PathType Leaf)) {
        throw "Release acceptance evidence file missing: $EvidencePath"
    }
    $acceptance = Get-Content -LiteralPath $EvidencePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($acceptance.schemaVersion -ne 1 -or [string]$acceptance.status -cne 'passed') {
        throw 'Release evidence must have schemaVersion 1 and status passed.'
    }

    if ($acceptance.PSObject.Properties.Match('mode').Count -gt 0 -and -not [string]::IsNullOrWhiteSpace([string]$acceptance.mode)) {
        $mode = ([string]$acceptance.mode).Trim()
        if ($mode -ieq 'ci-prerelease' -or $mode -imatch '^ci-' -or $mode -imatch 'placeholder') {
            throw "Placeholder acceptance mode is forbidden for formal releases: $mode"
        }
    }
    if ($acceptance.PSObject.Properties.Match('formalReleaseEligible').Count -gt 0 -and $acceptance.formalReleaseEligible -eq $false) {
        throw 'Release evidence explicitly marks formalReleaseEligible=false.'
    }

    $checks = @()
    if ($acceptance.PSObject.Properties.Match('checks').Count -gt 0 -and $null -ne $acceptance.checks) {
        $checks = @($acceptance.checks)
    }
    foreach ($id in $script:RequiredReleaseAcceptanceChecks) {
        $matched = @($checks | Where-Object {
            $null -ne $_ -and
            $_.PSObject.Properties.Match('id').Count -gt 0 -and
            [string]$_.id -ceq $id -and
            $_.PSObject.Properties.Match('status').Count -gt 0 -and
            [string]$_.status -ceq 'passed' -and
            $_.PSObject.Properties.Match('evidence').Count -gt 0 -and
            -not [string]::IsNullOrWhiteSpace([string]$_.evidence)
        })
        if ($matched.Count -ne 1) {
            throw "Release evidence needs one passed check with evidence: $id"
        }
    }

    if ($acceptance.PSObject.Properties.Match('payload').Count -eq 0 -or
        $null -eq $acceptance.payload -or
        $acceptance.payload.PSObject.Properties.Match('files').Count -eq 0 -or
        @($acceptance.payload.files).Count -eq 0) {
        throw 'Release evidence needs a non-empty payload.files identity binding.'
    }

    return $acceptance
}

function Assert-ReleasePayloadBinding {
    param(
        [Parameter(Mandatory = $true)][string]$PublishedDir,
        [Parameter(Mandatory = $true)][object[]]$BoundFiles,
        [Parameter(Mandatory = $true)][scriptblock]$ExcludePredicate
    )

    $published = [IO.Path]::GetFullPath($PublishedDir).TrimEnd('\', '/')
    $publishFiles = @{}
    $requiredBindings = @{}
    foreach ($file in Get-ChildItem -LiteralPath $published -Recurse -File) {
        $relative = $file.FullName.Substring($published.Length + 1).Replace('\', '/')
        $publishFiles[$relative] = $file
        if (-not (& $ExcludePredicate $relative)) {
            $requiredBindings[$relative] = $true
        }
    }

    $seenBindings = @{}
    $normalizedBindings = [Collections.Generic.List[object]]::new()
    foreach ($identity in $BoundFiles) {
        if ($null -eq $identity -or
            $identity.PSObject.Properties.Name -notcontains 'path' -or
            $identity.PSObject.Properties.Name -notcontains 'sha256' -or
            $identity.path -isnot [string] -or [string]::IsNullOrWhiteSpace($identity.path) -or
            $identity.sha256 -isnot [string] -or $identity.sha256 -notmatch '^[A-Fa-f0-9]{64}$' -or
            [IO.Path]::IsPathRooted($identity.path)) {
            throw 'Release evidence payload binding has an invalid relative path/SHA256.'
        }
        $boundPath = [IO.Path]::GetFullPath((Join-Path $published $identity.path))
        if (-not $boundPath.StartsWith($published + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Release evidence payload binding escapes PublishDirectory: $($identity.path)"
        }
        $relative = $boundPath.Substring($published.Length + 1).Replace('\', '/')
        if ($seenBindings.ContainsKey($relative)) {
            throw "Release evidence payload binding has a duplicate path: $relative"
        }
        if (-not $publishFiles.ContainsKey($relative) -or
            (Get-PackagingSha256 $boundPath) -ine $identity.sha256) {
            throw "Release evidence no longer matches this publish: $($identity.path)"
        }
        $seenBindings[$relative] = $true
        $requiredBindings.Remove($relative)
        $normalizedBindings.Add([pscustomobject]@{
            path = $relative
            sha256 = $identity.sha256.ToLowerInvariant()
        })
    }

    if ($requiredBindings.Count -ne 0) {
        throw "Release evidence payload binding is missing published files: $(@($requiredBindings.Keys | Sort-Object) -join ', ')"
    }
    return $normalizedBindings.ToArray()
}
