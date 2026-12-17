# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$BuildDirectory = (Join-Path $PSScriptRoot '../../../.dev-cache/mikktspace-native'),
    [string]$Compiler = '',
    [string[]]$IncludeDirectories = @(),
    [string[]]$LibraryDirectories = @(),
    [switch]$UseCMake,
    [string]$Generator = '',
    [string]$CCompiler = ''
)
$ErrorActionPreference = 'Stop'
function Resolve-ProviderPath([string]$Path) {
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}
$expected = @{
    'mikktspace.h' = '17fc433894f24c73753d548086cc4d8c5c0379f4a6edfb98b5da243e4f0bc3d0'
    'mikktspace.c' = 'de87e74107df766ce68108801262bd8d53899414236b59810509a8fc2a51e288'
}
foreach ($name in $expected.Keys) {
    if ((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot "upstream/$name") -Algorithm SHA256).Hash -ne $expected[$name]) {
        throw "Pinned upstream hash mismatch: $name"
    }
}
if ($UseCMake) {
    $nativeBuildPath = (Resolve-ProviderPath $BuildDirectory).TrimEnd('\', '/')
    $nativeOutputPath = (Resolve-ProviderPath $OutputDirectory).TrimEnd('\', '/')
    $cmakeCommand = Get-Command -Name cmake -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $cmakeVersionOutput = @(& $cmakeCommand.Source --version)
    if ($LASTEXITCODE -ne 0 -or $cmakeVersionOutput.Count -eq 0 -or [string]::IsNullOrWhiteSpace([string]$cmakeVersionOutput[0])) {
        throw 'Failed to query cmake version.'
    }
    $cmakeVersion = ([string]$cmakeVersionOutput[0]).Trim()
    $cmakeSha256 = (Get-FileHash -LiteralPath $cmakeCommand.Source -Algorithm SHA256).Hash.ToLowerInvariant()

    $configure = @('-S', $PSScriptRoot, '-B', $nativeBuildPath, '-DCMAKE_BUILD_TYPE=Release')
    $sanitizedConfigure = @($cmakeCommand.Name, '-S', 'native/Mmd.Modern.Mikktspace', '-B', 'build', '-DCMAKE_BUILD_TYPE=Release')
    if ($Generator) {
        $configure += @('-G', $Generator)
        $sanitizedConfigure += @('-G', $Generator)
    }
    if ($CCompiler) {
        $configure += "-DCMAKE_C_COMPILER=$CCompiler"
        $sanitizedConfigure += "-DCMAKE_C_COMPILER=$([IO.Path]::GetFileName($CCompiler))"
    }
    & $cmakeCommand.Source @configure
    $configureExit = $LASTEXITCODE
    if ($configureExit -ne 0) { throw 'MikkTSpace CMake configuration failed.' }
    & $cmakeCommand.Source --build $nativeBuildPath --config Release
    $buildExit = $LASTEXITCODE
    if ($buildExit -ne 0) { throw 'MikkTSpace native build failed.' }
    & $cmakeCommand.Source --install $nativeBuildPath --config Release --prefix $nativeOutputPath
    $installExit = $LASTEXITCODE
    if ($installExit -ne 0) { throw 'MikkTSpace installation failed.' }

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE.MikkTSpace.txt') -Destination (Join-Path $nativeOutputPath 'LICENSE.MikkTSpace.txt') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UPSTREAM.json') -Destination (Join-Path $nativeOutputPath 'UPSTREAM.json') -Force

    $installedLibraries = @(Get-ChildItem -LiteralPath $nativeOutputPath -Recurse -File |
        Where-Object { $_.Name -in @('mmd_mikktspace.dll', 'libmmd_mikktspace.so', 'libmmd_mikktspace.dylib') })
    if ($installedLibraries.Count -eq 0) { throw 'MikkTSpace CMake install did not produce mmd_mikktspace library.' }
    if ($installedLibraries.Count -ne 1) {
        throw "MikkTSpace CMake install matched $($installedLibraries.Count) libraries in output directory; expected exactly 1."
    }
    $installedLibrary = $installedLibraries[0]
    $libraryRel = 'out/' + $installedLibrary.FullName.Substring($nativeOutputPath.Length + 1).Replace('\', '/')
    $librarySha256 = (Get-FileHash -LiteralPath $installedLibrary.FullName -Algorithm SHA256).Hash.ToLowerInvariant()

    $detectedGenerator = $Generator
    $detectedCompilerPath = $CCompiler
    $detectedCompilerId = ''
    $detectedCompilerVersion = ''
    $cmakeCachePath = Join-Path $nativeBuildPath 'CMakeCache.txt'
    if (Test-Path -LiteralPath $cmakeCachePath -PathType Leaf) {
        foreach ($line in Get-Content -LiteralPath $cmakeCachePath -Encoding UTF8) {
            if (-not $detectedGenerator -and $line -match '^CMAKE_GENERATOR:INTERNAL=(.+)$') {
                $detectedGenerator = $Matches[1].Trim()
            } elseif ((-not $detectedCompilerPath -or -not (Test-Path -LiteralPath $detectedCompilerPath -PathType Leaf)) -and $line -match '^CMAKE_C_COMPILER:FILEPATH=(.+)$') {
                $candidate = $Matches[1].Trim()
                if ($candidate) { $detectedCompilerPath = $candidate }
            } elseif (-not $detectedCompilerId -and $line -match '^CMAKE_C_COMPILER_ID:[^=]+=(.+)$') {
                $detectedCompilerId = $Matches[1].Trim()
            } elseif (-not $detectedCompilerVersion -and $line -match '^CMAKE_C_COMPILER_VERSION:[^=]+=(.+)$') {
                $detectedCompilerVersion = $Matches[1].Trim()
            }
        }
    }
    $cmakeFilesDir = Join-Path $nativeBuildPath 'CMakeFiles'
    if (Test-Path -LiteralPath $cmakeFilesDir -PathType Container) {
        $cmakeCompilerFiles = @(Get-ChildItem -LiteralPath $cmakeFilesDir -Directory |
            ForEach-Object { Join-Path $_.FullName 'CMakeCCompiler.cmake' } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            ForEach-Object { Get-Item -LiteralPath $_ } |
            Sort-Object LastWriteTimeUtc -Descending)
        foreach ($compilerFile in $cmakeCompilerFiles) {
            foreach ($line in Get-Content -LiteralPath $compilerFile.FullName -Encoding UTF8) {
                if ((-not $detectedCompilerPath -or -not (Test-Path -LiteralPath $detectedCompilerPath -PathType Leaf)) -and
                    $line -match '^\s*set\(\s*CMAKE_C_COMPILER\s+(?:"([^"]*)"|([^\s)]+))\s*\)$') {
                    $candidate = if ($Matches.ContainsKey(1) -and $Matches[1]) { $Matches[1].Trim() } elseif ($Matches.ContainsKey(2) -and $Matches[2]) { $Matches[2].Trim() } else { '' }
                    if ($candidate) { $detectedCompilerPath = $candidate }
                } elseif (-not $detectedCompilerId -and
                    $line -match '^\s*set\(\s*CMAKE_C_COMPILER_ID\s+(?:"([^"]*)"|([^\s)]+))\s*\)$') {
                    $candidate = if ($Matches.ContainsKey(1) -and $Matches[1]) { $Matches[1].Trim() } elseif ($Matches.ContainsKey(2) -and $Matches[2]) { $Matches[2].Trim() } else { '' }
                    if ($candidate) { $detectedCompilerId = $candidate }
                } elseif (-not $detectedCompilerVersion -and
                    $line -match '^\s*set\(\s*CMAKE_C_COMPILER_VERSION\s+(?:"([^"]*)"|([^\s)]+))\s*\)$') {
                    $candidate = if ($Matches.ContainsKey(1) -and $Matches[1]) { $Matches[1].Trim() } elseif ($Matches.ContainsKey(2) -and $Matches[2]) { $Matches[2].Trim() } else { '' }
                    if ($candidate) { $detectedCompilerVersion = $candidate }
                }
            }
        }
    }
    if ($detectedCompilerPath -and -not (Test-Path -LiteralPath $detectedCompilerPath -PathType Leaf)) {
        $resolvedCompiler = Get-Command -Name $detectedCompilerPath -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($resolvedCompiler -and $resolvedCompiler.Source) {
            $detectedCompilerPath = $resolvedCompiler.Source
        }
    }
    $compilerName = if ($detectedCompilerPath) { [IO.Path]::GetFileName($detectedCompilerPath) } else { '' }
    $compilerSha256 = ''
    if ($detectedCompilerPath -and (Test-Path -LiteralPath $detectedCompilerPath -PathType Leaf)) {
        $compilerSha256 = (Get-FileHash -LiteralPath $detectedCompilerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    }

    $sourceRelativePaths = @(
        'CMakeLists.txt',
        'LICENSE.MikkTSpace.txt',
        'UPSTREAM.json',
        'build.ps1',
        'mmd_mikktspace.c',
        'upstream/mikktspace.c',
        'upstream/mikktspace.h'
    )
    $sourceFiles = @(foreach ($rel in $sourceRelativePaths) {
        $srcPath = Join-Path $PSScriptRoot $rel
        [ordered]@{
            path = 'native/Mmd.Modern.Mikktspace/' + $rel
            sha256 = (Get-FileHash -LiteralPath $srcPath -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
    $notices = @(foreach ($noticeName in @('LICENSE.MikkTSpace.txt', 'UPSTREAM.json')) {
        $dstNotice = Join-Path $nativeOutputPath $noticeName
        [ordered]@{
            path = 'out/' + $noticeName
            sha256 = (Get-FileHash -LiteralPath $dstNotice -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })

    $manifest = [ordered]@{
        schemaVersion = 1
        component = 'mmd_mikktspace'
        buildMode = 'cmake'
        exitCode = 0
        toolchain = [ordered]@{
            cmake = $cmakeCommand.Name
            cmakeVersion = $cmakeVersion
            cmakeSha256 = $cmakeSha256
            generator = $detectedGenerator
            cCompiler = $compilerName
            cCompilerId = $detectedCompilerId
            cCompilerVersion = $detectedCompilerVersion
            cCompilerSha256 = $compilerSha256
        }
        steps = @(
            [ordered]@{ name = 'configure'; command = $sanitizedConfigure; exitCode = $configureExit },
            [ordered]@{ name = 'build'; command = @($cmakeCommand.Name, '--build', 'build', '--config', 'Release'); exitCode = $buildExit },
            [ordered]@{ name = 'install'; command = @($cmakeCommand.Name, '--install', 'build', '--config', 'Release', '--prefix', 'out'); exitCode = $installExit }
        )
        sourceFiles = $sourceFiles
        output = $libraryRel
        bytes = $installedLibrary.Length
        sha256 = $librarySha256
        notices = $notices
    }
    $manifestJson = ($manifest | ConvertTo-Json -Depth 8) + "`n"
    if ($manifestJson -match '(?:^|[^A-Za-z0-9_])[A-Za-z]:[\\/]' -or
        $manifestJson -match '(?:^|["\s=])/(?:home|Users|tmp|var|opt|root|mnt|private)/' -or
        $manifestJson.Contains('\\\\')) {
        throw 'Host path leaked into mmd_mikktspace-build-manifest.json.'
    }
    [IO.File]::WriteAllText(
        (Join-Path $nativeOutputPath 'mmd_mikktspace-build-manifest.json'),
        $manifestJson,
        [Text.UTF8Encoding]::new($false))
    return
}
if ($Generator -or $CCompiler) { throw '-Generator and -CCompiler require -UseCMake.' }
$nativeCompiler = $Compiler
if (-not $nativeCompiler) {
    $compilerCommand = Get-Command -Name cl.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $compilerCommand) { throw 'MSVC cl.exe is not on PATH. Pass -Compiler with its exact file and the required -IncludeDirectories/-LibraryDirectories, or select -UseCMake.' }
    $nativeCompiler = $compilerCommand.Source
}
$nativeBuildPath = Resolve-ProviderPath $BuildDirectory
$nativeOutputPath = Resolve-ProviderPath $OutputDirectory
New-Item -ItemType Directory -Force -Path $nativeBuildPath, $nativeOutputPath | Out-Null
$objectDirectory = $nativeBuildPath + [System.IO.Path]::DirectorySeparatorChar
$compileArguments = @('/nologo', '/LD', '/MT', '/O2', '/fp:precise', '/W4', '/TC', '/std:c11',
    "/Fo$objectDirectory", "/Fe$(Join-Path $nativeOutputPath 'mmd_mikktspace.dll')")
foreach ($includeDirectory in $IncludeDirectories) { $compileArguments += "/I$(Resolve-ProviderPath $includeDirectory)" }
$compileArguments += @((Join-Path $PSScriptRoot 'mmd_mikktspace.c'), (Join-Path $PSScriptRoot 'upstream/mikktspace.c'),
    '/link', '/INCREMENTAL:NO', "/IMPLIB:$(Join-Path $nativeBuildPath 'mmd_mikktspace.lib')", "/PDB:$(Join-Path $nativeBuildPath 'mmd_mikktspace.pdb')")
foreach ($libraryDirectory in $LibraryDirectories) { $compileArguments += "/LIBPATH:$(Resolve-ProviderPath $libraryDirectory)" }
& $nativeCompiler @compileArguments
if ($LASTEXITCODE -ne 0) { throw 'MikkTSpace direct MSVC native build failed.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE.MikkTSpace.txt') -Destination $nativeOutputPath
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UPSTREAM.json') -Destination $nativeOutputPath
