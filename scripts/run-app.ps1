param(
    [string]$CacheRoot,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$AppArguments = @()
)
$ErrorActionPreference = 'Stop'
$arguments = @('run', '--project', 'src/Mmd.Modern.App', '-c', 'Release')
if ($CacheRoot) { $arguments += "-p:ModernCacheRoot=$([IO.Path]::GetFullPath($CacheRoot))/" }
if ($AppArguments.Count -gt 0) {
    $arguments += '--'
    $arguments += $AppArguments
}
& (Join-Path $PSScriptRoot 'dotnet.ps1') -DotNetArguments $arguments
