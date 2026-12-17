# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-BulletBuildManifest([string]$DllPath, [string]$ManifestPath) {
    if (-not (Test-Path -LiteralPath $DllPath -PathType Leaf)) {
        throw "Missing Bullet DLL: $DllPath"
    }
    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "Missing Bullet build-manifest.json: $ManifestPath"
    }
    $raw = [IO.File]::ReadAllText($ManifestPath, [Text.UTF8Encoding]::new($false))
    if ($raw -match '(?:^|[^A-Za-z0-9_])[A-Za-z]:[\\/]' -or
        $raw -match '(?:^|["\s=])/(?:home|Users|tmp|var|opt|root|mnt|private)/' -or
        $raw.Contains('\\\\')) {
        throw "Bullet build-manifest.json contains a host absolute path: $ManifestPath"
    }
    $manifest = $raw | ConvertFrom-Json
    if ($manifest.exitCode -ne 0 -or $manifest.compilerExitCode -ne 0 -or $manifest.buildInputStable -ne $true -or $manifest.profilerDisabled -ne $true) {
        throw "Invalid Bullet build status in manifest: $ManifestPath"
    }
    if ([string]::IsNullOrWhiteSpace([string]$manifest.compiler) -or ([string]$manifest.compiler) -match '[\\/]' -or
        [string]::IsNullOrWhiteSpace([string]$manifest.compilerVersion) -or
        ([string]$manifest.compilerSha256) -cnotmatch '^[0-9a-f]{64}$') {
        throw "Incomplete compiler identity in Bullet manifest: $ManifestPath"
    }
    $expectedOutput = 'out/' + [IO.Path]::GetFileName($DllPath)
    if (([string]$manifest.output) -cne $expectedOutput) {
        throw "Unexpected output path in Bullet manifest ($($manifest.output) vs $expectedOutput): $ManifestPath"
    }
    $actualHash = (Get-FileHash -LiteralPath $DllPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if (([string]$manifest.sha256) -cne $actualHash) {
        throw "Bullet DLL SHA-256 mismatch against build-manifest.json: $DllPath"
    }
    if ($null -eq $manifest.command -or @($manifest.command).Count -eq 0) {
        throw "Missing sanitized command list in Bullet manifest: $ManifestPath"
    }
}

$libraries = [ordered]@{
    'rigid/mmd_bullet.dll' = 'build-bullet.py'
    'soft/mmd_bullet_soft.dll' = 'build-bullet-soft.py'
}
$cache = $env:MDA_BULLET_CACHE_DIR
$restore = $cache -and $env:MDA_BULLET_CACHE_HIT -eq 'true'
if ($restore) {
    foreach ($entry in $libraries.GetEnumerator()) {
        $manifestRel = (Split-Path $entry.Key -Parent) + '/build-manifest.json'
        if (-not (Test-Path -LiteralPath (Join-Path $cache $entry.Key) -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path $cache $manifestRel) -PathType Leaf)) {
            Write-Warning "Bullet cache missing $($entry.Key) or $manifestRel; rebuilding from source."
            $restore = $false
            break
        }
    }
}
if (!$restore) {
    python -B -m pip install --disable-pip-version-check ziglang==0.16.0
    if ($LASTEXITCODE) { throw 'Zig installation failed.' }
    $zig = python -B -c "import pathlib,ziglang; print(pathlib.Path(ziglang.__file__).parent/'zig.exe')"
    if ($LASTEXITCODE) { throw 'Zig executable lookup failed.' }
}
foreach ($entry in $libraries.GetEnumerator()) {
    $file = Join-Path $OutputDirectory $entry.Key
    $manifestRel = (Split-Path $entry.Key -Parent) + '/build-manifest.json'
    $manifestFile = Join-Path $OutputDirectory $manifestRel
    New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
    if ($restore) {
        Copy-Item -LiteralPath (Join-Path $cache $entry.Key) -Destination $file -Force
        Copy-Item -LiteralPath (Join-Path $cache $manifestRel) -Destination $manifestFile -Force
    } else {
        python -B (Join-Path $PSScriptRoot $entry.Value) --compiler $zig --output $file
        if ($LASTEXITCODE) { throw "Failed to build $($entry.Key)." }
        if ($cache) {
            $cached = Join-Path $cache $entry.Key
            $cachedManifest = Join-Path $cache $manifestRel
            New-Item -ItemType Directory -Force (Split-Path $cached) | Out-Null
            Copy-Item -LiteralPath $file -Destination $cached -Force
            Copy-Item -LiteralPath $manifestFile -Destination $cachedManifest -Force
        }
    }
    Assert-BulletBuildManifest -DllPath $file -ManifestPath $manifestFile
}
