[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$slnxPath = Join-Path $repoRoot 'Mmd.Modern.slnx'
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

$workflowLines = Get-Content -LiteralPath $workflowPath -Encoding UTF8
$inTestJob = $false
$inMatrixInclude = $false
$matrixProjects = [System.Collections.Generic.List[string]]::new()

foreach ($rawLine in $workflowLines) {
    $line = $rawLine.TrimEnd("`r")
    if ($line -match '^\s*(?:#.*)?$') { continue }

    if ($line -match '^  test:\s*(?:#.*)?$') {
        $inTestJob = $true
        $inMatrixInclude = $false
        continue
    }
    if ($inTestJob -and $line -match '^  [A-Za-z0-9_-]+:\s*(?:#.*)?$') {
        break
    }
    if (-not $inTestJob) { continue }

    if ($line -match '^        include:\s*(?:#.*)?$') {
        $inMatrixInclude = $true
        continue
    }
    if ($inMatrixInclude -and $line -match '^    [A-Za-z0-9_-]+:\s*(?:#.*)?$') {
        $inMatrixInclude = $false
        continue
    }
    if ($inMatrixInclude -and $line -match '^\s+(?:-\s*)?projects:\s*(.+?)\s*$') {
        $value = $Matches[1]
        if ($value -match "^'(.*)'(?:\s*#.*)?$") {
            $value = $Matches[1]
        } elseif ($value -match '^"(.*)"(?:\s*#.*)?$') {
            $value = $Matches[1]
        } else {
            $value = ($value -replace '\s+#.*$', '').Trim()
        }
        foreach ($entry in $value.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) {
            $matrixProjects.Add($entry)
        }
    }
}

if ($matrixProjects.Count -eq 0) {
    throw "No test matrix projects found in $workflowPath"
}

$errors = [System.Collections.Generic.List[string]]::new()
$matrixSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

foreach ($project in $matrixProjects) {
    if (-not $matrixSet.Add($project)) {
        $errors.Add("Duplicate test matrix entry: $project")
    }
    $expectedCsproj = Join-Path $repoRoot "tests/$project/$project.csproj"
    if (-not (Test-Path -LiteralPath $expectedCsproj -PathType Leaf)) {
        $errors.Add("Matrix entry '$project' does not exist at tests/$project/$project.csproj")
    } elseif (-not $slnxTestProjects.Contains($project)) {
        $errors.Add("Matrix entry '$project' is not declared as an <IsTestProject>true</IsTestProject> project in Mmd.Modern.slnx")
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
