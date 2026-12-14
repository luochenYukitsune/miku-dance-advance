$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'dotnet.ps1') -DotNetArguments @('run', '--project', 'src/Mda.App', '-c', 'Release')
