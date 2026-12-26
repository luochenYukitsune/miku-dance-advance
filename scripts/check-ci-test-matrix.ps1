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
    if ($inMatrixInclude -and $line -match '^    [A-Za-z0-9_-]+:') {
        Flush-MatrixEntry
        $inMatrixInclude = $false
        continue
    }
    if (-not $inMatrixInclude) { continue }

    if ($line -cmatch '^          -\s*([a-z]+):\s*(.+?)\s*$') {
        Flush-MatrixEntry
        $currentEntry = @{ Name = ''; Projects = @(); Filter = ''; Required = $false }
    } elseif ($null -eq $currentEntry -or $line -cnotmatch '^            ([a-z]+):\s*(.+?)\s*$') {
        throw "Unsupported test matrix entry: $line"
    }
    $key = $Matches[1]; $value = $Matches[2]
    switch -CaseSensitive ($key) {
        'name'     { $currentEntry.Name = Parse-YamlScalar $value }
        'projects' { $currentEntry.Projects = @((Parse-YamlScalar $value).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) }
        'filter'   { $currentEntry.Filter = Parse-YamlScalar $value }
        'required' { $currentEntry.Required = $value -cmatch '^true(?:\s+#.*)?$' }
        default    { throw "Unexpected test matrix key: $key" }
    }
}
Flush-MatrixEntry

if ($matrixEntries.Count -eq 0) {
    throw "No test matrix projects found in $workflowPath"
}

$errors = [System.Collections.Generic.List[string]]::new()
$matrixNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$entriesByProject = @{}

foreach ($entry in $matrixEntries) {
    if ([string]::IsNullOrWhiteSpace($entry.Name) -or -not $matrixNames.Add($entry.Name)) {
        $errors.Add("Duplicate or empty matrix entry name: '$($entry.Name)'")
    }
    if (-not $entry.Required -or $entry.Projects.Count -eq 0) {
        $errors.Add("Matrix entry '$($entry.Name)' must be required and contain at least one project")
    }
    foreach ($project in $entry.Projects) {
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

# Check the complete partition, including missing shards. The editor remainder
# negates every term of the union, always inside the original Editor filter.
$integration = 'Category!=Gpu&Category!=SlowShaderCompile'
$editor = "$integration&FullyQualifiedName~Editor"
$groups = 'EditorProject', 'EditorStartup', 'EditorWindow', 'EditorWorkspace', 'EditorOutline', 'EditorRecovery'
$include = ($groups | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
$exclude = ($groups | ForEach-Object { "FullyQualifiedName!~$_" }) -join '&'
$shards = @{
    'Mda.Integration.Tests' = @(
        "$integration&FullyQualifiedName!~Editor"
        "$editor&($include)"
        "$editor&$exclude"
    )
    'Mda.Plugins.E2E.Tests' = @(
        'Category!=Gpu&FullyQualifiedName~Mda.Plugins.E2E.Tests.Tier1.'
        'Category!=Gpu&FullyQualifiedName!~Mda.Plugins.E2E.Tests.Tier1.'
    )
}

foreach ($testProject in ($slnxTestProjects | Sort-Object)) {
    if (-not $entriesByProject.ContainsKey($testProject)) {
        $errors.Add("Test project '$testProject' ($($slnxProjectPaths[$testProject])) is missing from .github/workflows/build.yml test matrix")
        continue
    }
    $entries = $entriesByProject[$testProject]
    $expected = @('Category!=Gpu')
    if ($shards.ContainsKey($testProject)) {
        $expected = $shards[$testProject]
        if ($entries | Where-Object { $_.Projects.Count -ne 1 }) {
            $errors.Add("Each shard of '$testProject' must run as a single-project job")
        }
    }
    foreach ($difference in (Compare-Object $expected @($entries.Filter) -CaseSensitive)) {
        $kind = if ($difference.SideIndicator -eq '<=') { 'Missing' } else { 'Unexpected or duplicate' }
        $errors.Add("$kind filter for '$testProject': $($difference.InputObject)")
    }
}

if ($errors.Count -gt 0) {
    foreach ($err in $errors) {
        Write-Error $err -ErrorAction Continue
    }
    exit 1
}

Write-Output ("CI test matrix check passed: {0} test projects covered ({1})." -f $slnxTestProjects.Count, (($slnxTestProjects | Sort-Object) -join ', '))
