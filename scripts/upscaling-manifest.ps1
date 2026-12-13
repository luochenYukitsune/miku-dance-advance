# One argument list for compilation and the portable record. In the record, paths
# are relative to the repository, a staged SDK and a separate output directory.
function Get-DlssArguments([string]$Sdk, [string]$Source, [string]$OutputDirectory) {
    '/nologo', '/LD', '/MD', '/O2', '/EHsc', '/std:c++17', "/I$Sdk", $Source,
    "/Fo$OutputDirectory/mmd_dlss.obj", '/link', "/OUT:$OutputDirectory/mmd_dlss.dll",
    "/IMPLIB:$OutputDirectory/mmd_dlss.lib", "$Sdk/nvsdk_ngx_d.lib",
    'advapi32.lib', 'user32.lib', 'shell32.lib', 'ole32.lib', 'version.lib', 'wintrust.lib', 'crypt32.lib'
}

function New-DlssBuildRecord([string]$Dll, [string]$Compiler) {
    $pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../tools/upscaling/manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $sdk = $pin.providers.dlss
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

function Assert-UpscalingManifest([string]$Directory, $Index) {
    $root = Join-Path $Directory 'tools/upscaling'
    if ($null -eq $Index) {
        $Index = Get-Content -LiteralPath (Join-Path $root 'installed.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    if ($Index.schemaVersion -ne 1) { throw 'Unknown upscaling inventory schema.' }
    $actual = @(Get-UpscalingFiles $Directory)
    $expected = @{}
    foreach ($file in $actual) { $expected.Add($file.path, $file) }
    foreach ($row in $Index.files) {
        $file = $expected[$row.path]
        if (-not $file -or $row.path -cne $file.path -or $row.bytes -ne $file.bytes -or $row.sha256 -ine $file.sha256) {
            throw "Upscaling inventory mismatch: $($row.path)"
        }
        $expected.Remove($row.path)
    }
    if ($expected.Count) { throw 'Unlisted upscaling files.' }

    $receipt = Join-Path $root 'licenses/dlss/mmd_dlss-build-manifest.json'
    if ($Index.providers -contains 'dlss' -or (Test-Path (Join-Path $root 'dlss')) -or (Test-Path $receipt)) {
        if ($Index.providers -notcontains 'dlss') { throw 'Unlisted DLSS provider.' }
        if (-not (Test-Path -LiteralPath $receipt -PathType Leaf)) { throw 'Missing DLSS build record.' }
        $record = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json
        $canonical = New-DlssBuildRecord (Join-Path $root 'dlss/mmd_dlss.dll') $record.compiler
        # Match the whole portable recipe, including paths embedded in argument switches.
        if (($record | ConvertTo-Json -Depth 5 -Compress) -cne ($canonical | ConvertTo-Json -Depth 5 -Compress)) {
            throw 'DLSS build record differs from the portable recipe or pinned hashes.'
        }
    }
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
