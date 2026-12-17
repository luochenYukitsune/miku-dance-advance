# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

function Get-UpscalingProviders {
    $pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../tools/upscaling/manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    return $pin.providers
}

function Get-UpscalingFiles([string]$Directory) {
    $root = Join-Path $Directory 'tools/upscaling'
    $index = Join-Path $root 'installed.json'
    Get-ChildItem -LiteralPath $root -File -Recurse | Sort-Object FullName | ForEach-Object {
        if ($_.FullName -ne $index) {
            [ordered]@{
                path = $_.FullName.Substring($Directory.Length + 1).Replace('\', '/')
                bytes = $_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
    }
}

function Assert-UpscalingProviderFiles([string]$Root, $Providers, [hashtable]$Actual) {
    $pins = Get-UpscalingProviders
    foreach ($provider in $Providers) {
        if ($provider -isnot [string] -or -not $pins.PSObject.Properties[$provider]) {
            throw "Unknown upscaling provider: $provider"
        }
    }

    # Reject any unlisted or retired provider directory (runtime or notices), even if empty.
    foreach ($dir in Get-ChildItem -LiteralPath $Root -Directory -ErrorAction SilentlyContinue) {
        if ($dir.Name -ne 'licenses' -and $Providers -notcontains $dir.Name) {
            throw "Unlisted upscaling provider: $($dir.Name)"
        }
    }
    $licensesRoot = Join-Path $Root 'licenses'
    if (Test-Path -LiteralPath $licensesRoot -PathType Container) {
        foreach ($dir in Get-ChildItem -LiteralPath $licensesRoot -Directory -ErrorAction SilentlyContinue) {
            if ($dir.Name -ne 'vc-runtime' -and $Providers -notcontains $dir.Name) {
                throw "Unlisted upscaling provider: $($dir.Name)"
            }
        }
    }

    # The editor discovers providers by directory. A correctly hashed inventory
    # can still include a previous selection, even just its notices.
    foreach ($pin in $pins.PSObject.Properties) {
        $provider = $pin.Name
        if ($Providers -notcontains $provider) {
            if ((Test-Path -LiteralPath (Join-Path $Root $provider)) -or
                (Test-Path -LiteralPath (Join-Path $Root "licenses/$provider"))) {
                throw "Unlisted upscaling provider: $provider"
            }
            continue
        }

        # Anchor selected files to the repository pins, never the inventory row.
        $files = $pin.Value.files
        foreach ($role in 'runtime', 'license') {
            $entries = @($files | Where-Object { $_.role -eq $role })
            if (-not $entries.Count) { throw "Missing $provider $role pin." }
            $folder = if ($role -eq 'license') { 'licenses/' } else { '' }
            foreach ($entry in $entries) {
                $path = "tools/upscaling/$folder$provider/$($entry.path)"
                $file = $Actual[$path]
                if (-not $file -or $file.path -cne $path) { throw "Missing upscaling file: $path" }
                if ($file.sha256 -ine $entry.sha256) { throw "Upscaling SHA256 mismatch: $path" }
            }
        }
    }
}

function Assert-UpscalingManifest([string]$Directory, $Index) {
    $root = Join-Path $Directory 'tools/upscaling'
    if ($null -eq $Index) {
        $Index = Get-Content -LiteralPath (Join-Path $root 'installed.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    if ($Index.schemaVersion -ne 1) { throw 'Unknown upscaling inventory schema.' }
    $actual = @(Get-UpscalingFiles $Directory)
    $expected = @{}
    foreach ($file in $actual) { $expected.Add($file.path, $file) }
    Assert-UpscalingProviderFiles $root $Index.providers $expected
    foreach ($row in $Index.files) {
        $file = $expected[$row.path]
        if (-not $file -or $row.path -cne $file.path -or $row.bytes -ne $file.bytes -or $row.sha256 -ine $file.sha256) {
            throw "Upscaling inventory mismatch: $($row.path)"
        }
        $expected.Remove($row.path)
    }
    if ($expected.Count) { throw 'Unlisted upscaling files.' }
}

function Write-UpscalingManifest([string]$Directory, [string[]]$Providers) {
    $files = @(Get-UpscalingFiles $Directory)
    $index = [ordered]@{ schemaVersion = 1; providers = $Providers; files = $files }
    # Reject a stale or non-portable record before replacing the outer inventory.
    Assert-UpscalingManifest $Directory $index
    [IO.File]::WriteAllText((Join-Path $Directory 'tools/upscaling/installed.json'),
        ($index | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    return $files.Count
}
