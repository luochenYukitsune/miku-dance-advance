# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

[CmdletBinding()]
param(
    [switch]$Check
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Push-Location $projectRoot
try {
    $indexPath = Join-Path $projectRoot 'src/SOURCE_INDEX.json'
    $index = Get-Content -LiteralPath $indexPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $rgCommand = Get-Command rg -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $rgPath = if ($null -ne $rgCommand) {
        $rgCommand.Source
    } else {
        $workspaceTools = Join-Path (Split-Path $projectRoot -Parent) '.tools'
        $localTools = Join-Path $projectRoot '.tools'
        @($localTools, $workspaceTools) |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } |
            ForEach-Object { Get-ChildItem -LiteralPath $_ -Filter 'rg.exe' -Recurse -File -ErrorAction SilentlyContinue } |
            Select-Object -First 1 -ExpandProperty FullName
    }

    function Get-RepoFiles {
        param(
            [string[]]$Roots,
            [string[]]$Patterns = @()
        )
        $existingRoots = @($Roots | Where-Object { Test-Path -LiteralPath $_ })
        if ($existingRoots.Count -eq 0) { return @() }

        if ($rgPath) {
            $rgArgs = [Collections.Generic.List[string]]@('--files')
            foreach ($r in $existingRoots) { $rgArgs.Add($r) }
            foreach ($pat in $Patterns) { $rgArgs.Add('-g'); $rgArgs.Add($pat) }
            return @(& $rgPath @rgArgs | ForEach-Object { $_.Replace('\', '/') } | Sort-Object -Unique)
        }

        $found = [Collections.Generic.List[string]]::new()
        foreach ($r in $existingRoots) {
            foreach ($item in Get-ChildItem -LiteralPath $r -Recurse -File) {
                $rel = $item.FullName.Substring($projectRoot.Length + 1).Replace('\', '/')
                if ($rel -match '(^|/)(bin|obj|\.vs|\.idea|__pycache__|TestResults)(/|$)') { continue }
                if ($Patterns.Count -gt 0) {
                    $matched = $false
                    foreach ($pat in $Patterns) {
                        if ($item.Name -like $pat) { $matched = $true; break }
                    }
                    if (-not $matched) { continue }
                }
                $found.Add($rel)
            }
        }
        return @($found | Sort-Object -Unique)
    }

    # Discover every source project so new product/test/tool files cannot silently fall outside the snapshot.
    $paths = @(Get-RepoFiles -Roots @('src', 'tests', 'tools', 'examples') |
        Where-Object { [IO.Path]::GetExtension($_) -in '.cs', '.csproj' } |
        Where-Object { -not $_.StartsWith('tools/perf/') } |
        Sort-Object -Unique)

    $guiSupport = @(Get-RepoFiles -Roots @('src/Mda.App') -Patterns @('*.axaml')) +
        @(Get-RepoFiles -Roots @('src/Mda.App/Assets/Branding') -Patterns @('*.png', '*.ico')) +
        @(Get-RepoFiles -Roots @('src/Mda.App/Assets/Fonts')) +
        @(Get-RepoFiles -Roots @('src/Mda.App/Assets/Localization') -Patterns @('*.json', 'README.md')) + @(
        'src/Mda.App/LICENSE.Pfim.txt',
        'scripts/localize-editor-static.py', 'scripts/update-source-index.ps1',
        'scripts/distribution-notices.ps1', 'scripts/nuget-upstream-notices.ps1', 'scripts/dotnet-runtime-notices.ps1',
        'scripts/ci-development-notices.ps1', 'scripts/packaging-common.ps1', 'scripts/upscaling-manifest.ps1', 'scripts/ci-refresh-ffmpeg-materials.py',
        'tools/dotnet-runtime/manifest.json',
        'scripts/package-editor.ps1', 'scripts/package-source.ps1', 'scripts/stage-editor-crt.ps1',
        'scripts/installer-components.ps1', 'installer/components.ini', 'installer/transfer.ps1', 'installer/MDA.iss'
    )
    $guiVerification = @(
        'scripts/test-development-notices.ps1', 'scripts/test-distribution-notices.ps1', 'scripts/test-installer-transfer.ps1',
        'scripts/test-ci-publish-release.py', 'scripts/test-ffmpeg-materials.py',
        'scripts/sdk/test_deployment_isolation.py',
        'scripts/audit/s04-symlink-probe/s04_symlink_probe.py', 'scripts/audit/s04-symlink-probe/test_s04_probe.py'
    ) + @(Get-RepoFiles -Roots @('scripts/probes')) +
        @(Get-RepoFiles -Roots @('scripts') -Patterns @('verify*.ps1'))

    $expectedSupporting = [Collections.Generic.List[object]]::new()
    foreach ($roleAndPaths in @(
        [pscustomobject]@{ role = 'product-support'; paths = $guiSupport },
        [pscustomobject]@{ role = 'verification-only'; paths = $guiVerification }
    )) {
        foreach ($relative in $roleAndPaths.paths) {
            $norm = $relative.Replace('\', '/')
            $expectedSupporting.Add([pscustomobject]@{
                path = $norm; project = 'Mda.App'; role = $roleAndPaths.role; productModule = 'GUI'
            })
        }
    }
    $formatsModule = ($index.projects | Where-Object name -eq 'Yukiori.Formats').productModule
    foreach ($relative in @(
        'src/Yukiori.Formats/Resources/cp932-duplicates.bin',
        'src/Yukiori.Formats/Resources/README.md',
        'src/Yukiori.Formats/LICENSE.unicode.txt',
        'src/Yukiori.Formats/LICENSE.MikuDanceStudio.txt'
    )) {
        $expectedSupporting.Add([pscustomobject]@{
            path = $relative; project = 'Yukiori.Formats'; role = 'product-support'; productModule = $formatsModule
        })
    }
    $bulletProject = $index.projects | Where-Object name -eq 'Yukiori.Physics.Bullet'
    foreach ($bulletNotice in @(
        'src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt',
        'src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT'
    )) {
        $expectedSupporting.Add([pscustomobject]@{
            path = $bulletNotice
            project = $bulletProject.name; role = 'product-support'; productModule = $bulletProject.productModule
        })
    }
    $traditionalLicense = 'src/Mda.Rendering.D3D9.Compatibility/LICENSE.MikuDanceStudio.txt'
    $traditionalProject = $index.projects | Where-Object name -eq 'Mda.Rendering.D3D9.Compatibility'
    $expectedSupporting.Add([pscustomobject]@{
        path = $traditionalLicense; project = $traditionalProject.name; role = 'product-support'; productModule = $traditionalProject.productModule
    })
    $cameraFixture = 'tests/Yukiori.Application.Tests/Fixtures/original-camera-main.json'
    $expectedSupporting.Add([pscustomobject]@{
        path = $cameraFixture; project = 'Yukiori.Application.Tests'; role = 'verification-only'; productModule = $formatsModule
    })

    if ($Check) {
        $mismatches = [Collections.Generic.List[string]]::new()
        $pathSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($relative in $paths) { [void]$pathSet.Add($relative) }

        $known = @{}
        foreach ($entry in $index.files) {
            if ($known.ContainsKey($entry.path)) {
                $mismatches.Add("Duplicate path in index.files: $($entry.path)")
            } else {
                $known[$entry.path] = $entry
            }
        }

        $expectedProjectCounts = @{}
        foreach ($project in $index.projects) { $expectedProjectCounts[$project.name] = 0 }

        foreach ($relative in $paths) {
            $ownerName = $null
            if ($known.ContainsKey($relative)) {
                $ownerName = $known[$relative].project
            } else {
                $mismatches.Add("Missing from index.files: $relative")
                $owner = $index.projects | Where-Object { $relative.StartsWith($_.directory + '/') } | Select-Object -First 1
                if (-not $owner) {
                    $mismatches.Add("Source ownership missing in index.projects: $relative")
                } else {
                    $ownerName = $owner.name
                }
            }
            if ($ownerName) {
                if (-not $expectedProjectCounts.ContainsKey($ownerName)) { $expectedProjectCounts[$ownerName] = 0 }
                $expectedProjectCounts[$ownerName]++
            }
        }

        foreach ($entry in $index.files) {
            if (-not $pathSet.Contains($entry.path)) {
                $mismatches.Add("Extra or stale entry in index.files: $($entry.path)")
                continue
            }
            $actualBytes = (Get-Item -LiteralPath $entry.path).Length
            if ($actualBytes -ne [long]$entry.bytes) {
                $mismatches.Add("Byte size mismatch (files): $($entry.path) (indexed=$($entry.bytes), actual=$actualBytes)")
            }
            $actualHash = (Get-FileHash -LiteralPath $entry.path -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actualHash -ne [string]$entry.sha256) {
                $mismatches.Add("SHA-256 mismatch (files): $($entry.path) (indexed=$($entry.sha256), actual=$actualHash)")
            }
        }

        $supportByPath = @{}
        foreach ($entry in $index.supportingFiles) {
            if ($supportByPath.ContainsKey($entry.path)) {
                $mismatches.Add("Duplicate path in index.supportingFiles: $($entry.path)")
            } else {
                $supportByPath[$entry.path] = $entry
            }
        }
        foreach ($expected in $expectedSupporting) {
            if (-not $supportByPath.ContainsKey($expected.path)) {
                $mismatches.Add("Missing from index.supportingFiles: $($expected.path)")
            }
        }
        foreach ($entry in $index.supportingFiles) {
            if (-not (Test-Path -LiteralPath $entry.path -PathType Leaf)) {
                $mismatches.Add("Missing on disk (supportingFiles): $($entry.path)")
                continue
            }
            $actualBytes = (Get-Item -LiteralPath $entry.path).Length
            if ($actualBytes -ne [long]$entry.bytes) {
                $mismatches.Add("Byte size mismatch (supportingFiles): $($entry.path) (indexed=$($entry.bytes), actual=$actualBytes)")
            }
            $actualHash = (Get-FileHash -LiteralPath $entry.path -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actualHash -ne [string]$entry.sha256) {
                $mismatches.Add("SHA-256 mismatch (supportingFiles): $($entry.path) (indexed=$($entry.sha256), actual=$actualHash)")
            }
        }

        foreach ($project in $index.projects) {
            $expectedCount = if ($expectedProjectCounts.ContainsKey($project.name)) { $expectedProjectCounts[$project.name] } else { 0 }
            if ([int]$project.sourceAndProjectFileCount -ne $expectedCount) {
                $mismatches.Add("Project file count mismatch for $($project.name): indexed=$($project.sourceAndProjectFileCount), actual=$expectedCount")
            }
            if (-not (Test-Path -LiteralPath $project.path -PathType Leaf)) {
                $mismatches.Add("Missing project file on disk: $($project.path)")
                continue
            }
            [xml]$projectXml = Get-Content -LiteralPath $project.path -Raw -Encoding UTF8
            $expectedRefs = @($projectXml.SelectNodes('//ProjectReference') | ForEach-Object {
                $absolute = [IO.Path]::GetFullPath((Join-Path (Join-Path $projectRoot $project.directory) $_.GetAttribute('Include')))
                $absolute.Substring($projectRoot.Length + 1).Replace('\', '/')
            })
            $indexedRefs = @($project.projectReferences)
            if ($indexedRefs.Count -ne $expectedRefs.Count -or (($indexedRefs -join "`n") -cne ($expectedRefs -join "`n"))) {
                $mismatches.Add("Project references mismatch for $($project.name): indexed=[$($indexedRefs -join ', ')], actual=[$($expectedRefs -join ', ')]")
            }
            $linkedNodes = $projectXml.SelectNodes('//Compile[@Include and @Link]')
            $expectedLinkedList = [Collections.Generic.List[string]]::new()
            if ($null -ne $linkedNodes) {
                foreach ($linkedNode in $linkedNodes) {
                    $absolute = [IO.Path]::GetFullPath((Join-Path (Join-Path $projectRoot $project.directory) $linkedNode.GetAttribute('Include')))
                    $relLinked = $absolute.Substring($projectRoot.Length + 1).Replace('\', '/')
                    if (-not $expectedLinkedList.Contains($relLinked)) { $expectedLinkedList.Add($relLinked) }
                }
            }
            $expectedLinkedList.Sort([StringComparer]::Ordinal)
            $indexedLinkedList = [Collections.Generic.List[string]]::new()
            if ($project.PSObject.Properties['linkedSources'] -and $null -ne $project.linkedSources) {
                foreach ($item in @($project.linkedSources)) { $indexedLinkedList.Add([string]$item) }
            }
            if ($indexedLinkedList.Count -ne $expectedLinkedList.Count -or (($indexedLinkedList -join "`n") -cne ($expectedLinkedList -join "`n"))) {
                $mismatches.Add("Linked sources mismatch for $($project.name): indexed=[$($indexedLinkedList -join ', ')], actual=[$($expectedLinkedList -join ', ')]")
            }
        }
        if ($index.PSObject.Properties['verificationEntryPoints'] -and $index.verificationEntryPoints) {
            foreach ($entryPoint in $index.verificationEntryPoints) {
                $targetToken = ($entryPoint -split '\s+', 2)[0]
                if (-not [string]::IsNullOrWhiteSpace($targetToken) -and -not (Test-Path -LiteralPath $targetToken -PathType Leaf)) {
                    $mismatches.Add("Stale verificationEntryPoint missing on disk: $entryPoint")
                }
            }
        }

        $expectedSrcCount = @($paths | Where-Object { $_.StartsWith('src/') }).Count
        $expectedTestCount = @($paths | Where-Object { $_.StartsWith('tests/') }).Count
        $expectedSourceProjCount = @($index.projects | Where-Object { $_.directory.StartsWith('src/') }).Count
        $expectedTestProjCount = @($index.projects | Where-Object { $_.role -eq 'test' }).Count
        $expectedToolProjCount = @($index.projects | Where-Object { $_.role -eq 'tool' }).Count
        $expectedSupportCount = @($index.supportingFiles).Count
        $expectedIndexedCount = @($index.files).Count
        foreach ($pair in @(
            @{ Name = 'expectedCsharpAndProjectFiles'; Indexed = [int]$index.coverage.expectedCsharpAndProjectFiles; Actual = $paths.Count },
            @{ Name = 'indexedCsharpAndProjectFiles'; Indexed = [int]$index.coverage.indexedCsharpAndProjectFiles; Actual = $expectedIndexedCount },
            @{ Name = 'srcCsharpAndProjectFiles'; Indexed = [int]$index.coverage.srcCsharpAndProjectFiles; Actual = $expectedSrcCount },
            @{ Name = 'testCsharpAndProjectFiles'; Indexed = [int]$index.coverage.testCsharpAndProjectFiles; Actual = $expectedTestCount },
            @{ Name = 'sourceProjectCount'; Indexed = [int]$index.coverage.sourceProjectCount; Actual = $expectedSourceProjCount },
            @{ Name = 'testProjectCount'; Indexed = [int]$index.coverage.testProjectCount; Actual = $expectedTestProjCount },
            @{ Name = 'toolProjectCount'; Indexed = [int]$index.coverage.toolProjectCount; Actual = $expectedToolProjCount },
            @{ Name = 'supportingFileCount'; Indexed = [int]$index.coverage.supportingFileCount; Actual = $expectedSupportCount }
        )) {
            if ($pair.Indexed -ne $pair.Actual) {
                $mismatches.Add("Coverage count mismatch ($($pair.Name)): indexed=$($pair.Indexed), actual=$($pair.Actual)")
            }
        }

        if ($mismatches.Count -gt 0) {
            foreach ($msg in $mismatches) {
                [Console]::Error.WriteLine("SOURCE_INDEX drift: $msg")
            }
            throw "SOURCE_INDEX.json check failed with $($mismatches.Count) mismatch(es). Run scripts/update-source-index.ps1 to update."
        }

        [pscustomobject]@{
            status = 'ok'
            files = $expectedIndexedCount
            src = $index.coverage.srcCsharpAndProjectFiles
            tests = $index.coverage.testCsharpAndProjectFiles
            support = $expectedSupportCount
        }
        return
    }

    $previousGeneratedAt = $index.generatedAtUtc
    $beforeJson = $index | ConvertTo-Json -Depth 20

    $entries = @()
    $known = @{}
    foreach ($entry in $index.files) { $known[$entry.path] = $entry }
    foreach ($relative in $paths) {
        if ($known.ContainsKey($relative)) {
            $entry = $known[$relative]
        } else {
            $project = $index.projects | Where-Object { $relative.StartsWith($_.directory + '/') } | Select-Object -First 1
            if (-not $project) { throw "Source ownership missing: $relative" }
            $entry = [pscustomobject]@{
                path = $relative
                project = $project.name
                role = $project.role
                productModule = $project.productModule
                relatedProductModules = $project.relatedProductModules
                kind = if ($relative.EndsWith('.csproj')) { 'project' } else { 'csharp' }
                bytes = 0
                sha256 = ''
                verificationStatus = 'evidence-is-scoped-see-current-stage'
            }
        }
        $entry.bytes = (Get-Item -LiteralPath $relative).Length
        $entry.sha256 = (Get-FileHash -LiteralPath $relative -Algorithm SHA256).Hash.ToLowerInvariant()
        $entries += $entry
    }
    $index.files = $entries

    $supportByPath = @{}
    foreach ($entry in $index.supportingFiles) {
        if (Test-Path -LiteralPath $entry.path -PathType Leaf) {
            $supportByPath[$entry.path] = $entry
        }
    }
    foreach ($expected in $expectedSupporting) {
        if (-not $supportByPath.ContainsKey($expected.path)) {
            $supportByPath[$expected.path] = [pscustomobject]@{
                path = $expected.path
                project = $expected.project
                role = $expected.role
                productModule = $expected.productModule
                bytes = 0
                sha256 = ''
            }
        }
    }
    $index.supportingFiles = @($supportByPath.Values | Sort-Object path)
    foreach ($entry in $index.supportingFiles) {
        $entry.bytes = (Get-Item -LiteralPath $entry.path).Length
        $entry.sha256 = (Get-FileHash -LiteralPath $entry.path -Algorithm SHA256).Hash.ToLowerInvariant()
    }

    foreach ($project in $index.projects) {
        $project.sourceAndProjectFileCount = @($entries | Where-Object project -eq $project.name).Count
        [xml]$projectXml = Get-Content -LiteralPath $project.path -Raw -Encoding UTF8
        $project.projectReferences = @($projectXml.SelectNodes('//ProjectReference') | ForEach-Object {
            $absolute = [IO.Path]::GetFullPath((Join-Path (Join-Path $projectRoot $project.directory) $_.GetAttribute('Include')))
            $absolute.Substring($projectRoot.Length + 1).Replace('\', '/')
        })
        $linkedNodes = $projectXml.SelectNodes('//Compile[@Include and @Link]')
        $expectedLinkedList = [Collections.Generic.List[string]]::new()
        if ($null -ne $linkedNodes) {
            foreach ($linkedNode in $linkedNodes) {
                $absolute = [IO.Path]::GetFullPath((Join-Path (Join-Path $projectRoot $project.directory) $linkedNode.GetAttribute('Include')))
                $relLinked = $absolute.Substring($projectRoot.Length + 1).Replace('\', '/')
                if (-not $expectedLinkedList.Contains($relLinked)) { $expectedLinkedList.Add($relLinked) }
            }
        }
        $expectedLinkedList.Sort([StringComparer]::Ordinal)
        if ($expectedLinkedList.Count -gt 0) {
            $expectedLinkedArray = $expectedLinkedList.ToArray()
            if ($project.PSObject.Properties['linkedSources']) {
                $project.linkedSources = $expectedLinkedArray
            } else {
                Add-Member -InputObject $project -NotePropertyName 'linkedSources' -NotePropertyValue $expectedLinkedArray -Force
            }
        } elseif ($project.PSObject.Properties['linkedSources']) {
            $project.PSObject.Properties.Remove('linkedSources')
        }
    }
    if ($index.PSObject.Properties['verificationEntryPoints'] -and $index.verificationEntryPoints) {
        $index.verificationEntryPoints = @($index.verificationEntryPoints | Where-Object {
            $targetToken = ($_ -split '\s+', 2)[0]
            [string]::IsNullOrWhiteSpace($targetToken) -or (Test-Path -LiteralPath $targetToken -PathType Leaf)
        })
    }

    $index.coverage.expectedCsharpAndProjectFiles = $paths.Count
    $index.coverage.indexedCsharpAndProjectFiles = $entries.Count
    $index.coverage.srcCsharpAndProjectFiles = @($paths | Where-Object { $_.StartsWith('src/') }).Count
    $index.coverage.testCsharpAndProjectFiles = @($paths | Where-Object { $_.StartsWith('tests/') }).Count
    $index.coverage.sourceProjectCount = @($index.projects | Where-Object { $_.directory.StartsWith('src/') }).Count
    $index.coverage.testProjectCount = @($index.projects | Where-Object role -eq 'test').Count
    $index.coverage.toolProjectCount = @($index.projects | Where-Object role -eq 'tool').Count
    $index.coverage.supportingFileCount = $index.supportingFiles.Count

    $index.generatedAtUtc = $previousGeneratedAt
    $afterJson = $index | ConvertTo-Json -Depth 20
    if ($afterJson -cne $beforeJson) {
        $index.generatedAtUtc = [DateTime]::UtcNow.ToString('o')
        $finalJson = ($index | ConvertTo-Json -Depth 20) + "`r`n"
        [IO.File]::WriteAllText($indexPath, $finalJson, [Text.UTF8Encoding]::new($true))
    }

    [pscustomobject]@{
        files = $entries.Count
        src = $index.coverage.srcCsharpAndProjectFiles
        tests = $index.coverage.testCsharpAndProjectFiles
        support = $index.supportingFiles.Count
    }
} finally {
    Pop-Location
}
