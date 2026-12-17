# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# One argument list for compilation and the portable record. In the record, paths
# are relative to the repository, a staged SDK and a separate output directory.
function Get-DlssArguments([string]$Sdk, [string]$Source, [string]$OutputDirectory) {
    '/nologo', '/LD', '/MD', '/O2', '/EHsc', '/std:c++17', "/I$Sdk", $Source,
    "/Fo$OutputDirectory/mmd_dlss.obj", '/link', "/OUT:$OutputDirectory/mmd_dlss.dll",
    "/IMPLIB:$OutputDirectory/mmd_dlss.lib", "$Sdk/nvsdk_ngx_d.lib",
    'advapi32.lib', 'user32.lib', 'shell32.lib', 'ole32.lib', 'version.lib', 'wintrust.lib', 'crypt32.lib'
}

function Get-UpscalingProviders {
    $pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../tools/upscaling/manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    return $pin.providers
}

function New-DlssBuildRecord([string]$Dll, [string]$Compiler) {
    $sdk = (Get-UpscalingProviders).dlss
    $library = @($sdk.files | Where-Object { $_.role -eq 'sdk' -and $_.path -eq 'nvsdk_ngx_d.lib' })
    if ($library.Count -ne 1) { throw 'Missing or ambiguous DLSS library pin.' }
    $source = 'native/Mmd.Modern.Dlss/mmd_dlss.cpp'
    $name = [IO.Path]::GetFileName($Compiler)
    if ($name -notmatch '^[a-z0-9_+-][a-z0-9_.+-]*$') { throw 'Invalid compiler name.' }
    [ordered]@{
        source = $source
        sourceSha256 = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot "../$source") -Algorithm SHA256).Hash.ToLowerInvariant()
        sdkLibrary = 'sdk/dlss/nvsdk_ngx_d.lib'
        sdkLibrarySha256 = $library[0].sha256
        sdkCommit = $sdk.commit
        compiler = $name
        arguments = @(Get-DlssArguments 'sdk/dlss' $source 'out')
        output = 'out/mmd_dlss.dll'
        sha256 = (Get-FileHash -LiteralPath $Dll -Algorithm SHA256).Hash.ToLowerInvariant()
    }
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

function Assert-DlssBuildRecord([string]$Root) {
    $receipt = Join-Path $Root 'licenses/dlss/mmd_dlss-build-manifest.json'
    if (-not (Test-Path -LiteralPath $receipt -PathType Leaf)) { throw 'Missing DLSS build record.' }
    $record = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json
    $canonical = New-DlssBuildRecord (Join-Path $Root 'dlss/mmd_dlss.dll') $record.compiler
    # Match the whole portable recipe, including paths embedded in argument switches.
    if (($record | ConvertTo-Json -Depth 5 -Compress) -cne ($canonical | ConvertTo-Json -Depth 5 -Compress)) {
        throw 'DLSS build record differs from the portable recipe or pinned hashes.'
    }
}

function Assert-UpscalingProviderFiles([string]$Root, $Providers, [hashtable]$Actual) {
    $pins = Get-UpscalingProviders
    foreach ($provider in $Providers) {
        if ($provider -isnot [string] -or -not $pins.PSObject.Properties[$provider]) {
            throw "Unknown upscaling provider: $provider"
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

    if ($Index.providers -contains 'dlss') { Assert-DlssBuildRecord $root }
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
