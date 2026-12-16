# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$slnxPath = Join-Path $repoRoot 'Yukiori.slnx'
$workflowPath = Join-Path $repoRoot '.github/workflows/build.yml'

if (-not (Test-Path -LiteralPath $slnxPath -PathType Leaf)) {
    throw "Solution file not found: $slnxPath"
}
if (-not (Test-Path -LiteralPath $workflowPath -PathType Leaf)) {
    throw "Workflow file not found: $workflowPath"
}

[xml]$slnx = Get-Content -LiteralPath $slnxPath -Raw -Encoding UTF8
$slnxTestProjects = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$slnxProjectPaths = @{}

foreach ($node in $slnx.SelectNodes('//Project[@Path]')) {
    $relPath = [string]$node.GetAttribute('Path')
    if ([string]::IsNullOrWhiteSpace($relPath)) { continue }
    $fullPath = [IO.Path]::GetFullPath((Join-Path $repoRoot $relPath))
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        throw "Solution references missing project: $relPath"
    }
    if (-not $fullPath.EndsWith('.csproj', [StringComparison]::OrdinalIgnoreCase)) { continue }

    [xml]$csproj = Get-Content -LiteralPath $fullPath -Raw -Encoding UTF8
    $isTest = $false
    foreach ($prop in $csproj.SelectNodes('//IsTestProject')) {
        if ($prop.InnerText.Trim().Equals('true', [StringComparison]::OrdinalIgnoreCase)) {
            $isTest = $true
            break
        }
    }
    if ($isTest) {
        $name = [IO.Path]::GetFileNameWithoutExtension($fullPath)
        [void]$slnxTestProjects.Add($name)
        $slnxProjectPaths[$name] = $relPath.Replace('\', '/')
    }
}

function Parse-YamlScalar([string]$Value) {
    if ($Value -match "^'(.*)'(?:\s*#.*)?$") {
        return $Matches[1]
    }
    if ($Value -match '^"(.*)"(?:\s*#.*)?$') {
        return $Matches[1]
    }
    return ($Value -replace '\s+#.*$', '').Trim()
}

$workflowLines = Get-Content -LiteralPath $workflowPath -Encoding UTF8
$inTestJob = $false
$inMatrixInclude = $false
$matrixEntries = [System.Collections.Generic.List[object]]::new()
$currentEntry = $null

function Flush-MatrixEntry {
    if ($null -ne $script:currentEntry) {
        $matrixEntries.Add([pscustomobject]$script:currentEntry)
        $script:currentEntry = $null
    }
}

foreach ($rawLine in $workflowLines) {
    $line = $rawLine.TrimEnd("`r")
    if ($line -match '^\s*(?:#.*)?$') { continue }

    if ($line -match '^  test:\s*(?:#.*)?$') {
        $inTestJob = $true
        $inMatrixInclude = $false
        continue
    }
    if ($inTestJob -and $line -match '^  [A-Za-z0-9_-]+:\s*(?:#.*)?$') {
        Flush-MatrixEntry
        break
    }
    if (-not $inTestJob) { continue }

    if ($line -match '^        include:\s*(?:#.*)?$') {
        $inMatrixInclude = $true
        continue
    }
    if ($inMatrixInclude -and $line -match '^    [A-Za-z0-9_-]+:\s*(?:#.*)?$') {
        Flush-MatrixEntry
        $inMatrixInclude = $false
        continue
    }
    if ($inMatrixInclude) {
        if ($line -match '^          -\s*([A-Za-z0-9_-]+):\s*(.+?)\s*$') {
            Flush-MatrixEntry
            $currentEntry = @{ Name = ''; Projects = @(); Filter = '' }
            $key = $Matches[1]; $val = Parse-YamlScalar $Matches[2]
            if ($key -eq 'name') { $currentEntry.Name = $val }
            elseif ($key -eq 'projects') { $currentEntry.Projects = @($val.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) }
            elseif ($key -eq 'filter') { $currentEntry.Filter = $val }
        } elseif ($null -ne $currentEntry -and $line -match '^            ([A-Za-z0-9_-]+):\s*(.+?)\s*$') {
            $key = $Matches[1]; $val = Parse-YamlScalar $Matches[2]
            if ($key -eq 'name') { $currentEntry.Name = $val }
            elseif ($key -eq 'projects') { $currentEntry.Projects = @($val.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) }
            elseif ($key -eq 'filter') { $currentEntry.Filter = $val }
        }
    }
}
Flush-MatrixEntry

if ($matrixEntries.Count -eq 0) {
    throw "No test matrix projects found in $workflowPath"
}

$errors = [System.Collections.Generic.List[string]]::new()
$matrixSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$matrixNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$entriesByProject = @{}

foreach ($entry in $matrixEntries) {
    if ([string]::IsNullOrWhiteSpace($entry.Name) -or -not $matrixNames.Add($entry.Name)) {
        $errors.Add("Duplicate or empty matrix entry name: '$($entry.Name)'")
    }
    foreach ($project in $entry.Projects) {
        [void]$matrixSet.Add($project)
        if (-not $entriesByProject.ContainsKey($project)) {
            $entriesByProject[$project] = [System.Collections.Generic.List[object]]::new()
        }
        $entriesByProject[$project].Add($entry)
        $expectedCsproj = Join-Path $repoRoot "tests/$project/$project.csproj"
        if (-not (Test-Path -LiteralPath $expectedCsproj -PathType Leaf)) {
            $errors.Add("Matrix entry '$project' does not exist at tests/$project/$project.csproj")
        } elseif (-not $slnxTestProjects.Contains($project)) {
            $errors.Add("Matrix entry '$project' is not declared as an <IsTestProject>true</IsTestProject> project in Yukiori.slnx")
        }
    }
}

foreach ($pair in $entriesByProject.GetEnumerator()) {
    $list = $pair.Value
    if ($list.Count -le 1) { continue }
    if ($list.Count -ne 2 -or $list[0].Projects.Count -ne 1 -or $list[1].Projects.Count -ne 1) {
        $errors.Add("Project '$($pair.Key)' appears $($list.Count) times without a valid 2-way single-project shard pair")
        continue
    }
    $f0 = $list[0].Filter
    $f1 = $list[1].Filter
    if (-not (($f0 -match '^(.*)&FullyQualifiedName~([^&]+)$' -and $f1 -match '^(.*)&FullyQualifiedName!~([^&]+)$') -or
              ($f1 -match '^(.*)&FullyQualifiedName~([^&]+)$' -and $f0 -match '^(.*)&FullyQualifiedName!~([^&]+)$'))) {
        $errors.Add("Sharded project '$($pair.Key)' filters are not complementary FullyQualifiedName~ / !~ pairs: '$f0' vs '$f1'")
        continue
    }
    if ($f0 -match '^(.*)&FullyQualifiedName~([^&]+)$') { $b0 = $Matches[1]; $t0 = $Matches[2] } else { $f0 -match '^(.*)&FullyQualifiedName!~([^&]+)$' | Out-Null; $b0 = $Matches[1]; $t0 = $Matches[2] }
    if ($f1 -match '^(.*)&FullyQualifiedName~([^&]+)$') { $b1 = $Matches[1]; $t1 = $Matches[2] } else { $f1 -match '^(.*)&FullyQualifiedName!~([^&]+)$' | Out-Null; $b1 = $Matches[1]; $t1 = $Matches[2] }
    if ($b0 -ne $b1 -or $t0 -ne $t1) {
        $errors.Add("Sharded project '$($pair.Key)' base filter or token mismatch: '$f0' vs '$f1'")
    }
}

foreach ($testProject in ($slnxTestProjects | Sort-Object)) {
    if (-not $matrixSet.Contains($testProject)) {
        $errors.Add("Test project '$testProject' ($($slnxProjectPaths[$testProject])) is missing from .github/workflows/build.yml test matrix")
    }
}

if ($errors.Count -gt 0) {
    foreach ($err in $errors) {
        Write-Error $err -ErrorAction Continue
    }
    exit 1
}

Write-Output ("CI test matrix check passed: {0} test projects covered ({1})." -f $matrixSet.Count, (($matrixSet | Sort-Object) -join ', '))
