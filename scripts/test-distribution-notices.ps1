# Read the real relay and App output. Only mutate disposable copies.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DxcDirectory,
    [Parameter(Mandatory)][string]$AppDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'distribution-notices.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Diagnostic) {
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message -notmatch $Diagnostic) { throw }
        return
    }
    throw "Missing rejection: $Diagnostic"
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('distribution-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$relay = @(Get-DxcDistributionFiles $DxcDirectory $DxcDirectory)
Assert-BulletNotices $AppDirectory
$credits = Get-Content -LiteralPath (Join-Path $AppDirectory 'LICENSE.BulletCredits.txt') -Raw -Encoding UTF8
foreach ($credit in 'Real-Time Collision Detection by', 'Christer Ericson, published by Morgan Kaufmann Publishers,',
                     '(c) 2005 Elsevier Inc.', 'Copyright (c) 2005 Erwin Coumans', 'Copyright (c) 2006 Francisco Leon Najera') {
    if (-not $credits.Contains($credit)) { throw "Missing Bullet credit: $credit" }
}
$archive = Join-Path $work 'archive'
$bin = Join-Path $archive 'bin/x64'
$payload = Join-Path $work 'payload'
$dxc = Join-Path $payload 'tools/dxc'
New-Item -ItemType Directory -Path $bin, $payload -Force | Out-Null
foreach ($file in $relay) {
    $target = if ($file.Name -like 'LICENSE-*') { $archive } else { $bin }
    Copy-Item -LiteralPath $file.Source -Destination $target
}
Copy-DxcDistribution $archive $dxc
foreach ($name in 'LICENSE.Bullet.txt', 'LICENSE.Nanoem.txt') {
    Copy-Item -LiteralPath (Join-Path $AppDirectory $name) -Destination $payload
}
foreach ($name in 'LICENSE-LLVM.txt', 'LICENSE-MIT.txt', 'LICENSE-MS.txt') {
    $partial = Join-Path $work $name
    New-Item -ItemType Directory -Path $partial | Out-Null
    Get-ChildItem -LiteralPath $archive -File | Where-Object Name -ne $name | Copy-Item -Destination $partial
    Assert-Rejected { Get-DxcDistributionFiles $bin $partial } "Missing distribution file: .*$name"
}
[IO.File]::WriteAllText((Join-Path $archive 'LICENSE-MIT.txt'), 'wrong')
Assert-Rejected { Copy-DxcDistribution $archive $dxc } 'SHA256 mismatch: .*LICENSE-MIT'
$creditFile = Join-Path $payload 'LICENSE.BulletCredits.txt'
Assert-Rejected { Assert-DistributionNotices $payload } 'Missing distribution file: .*BulletCredits'
Copy-Item -LiteralPath (Join-Path $payload 'LICENSE.Bullet.txt') -Destination $creditFile
Assert-Rejected { Assert-DistributionNotices $payload } 'SHA256 mismatch: .*BulletCredits'
Copy-Item -LiteralPath (Join-Path $AppDirectory 'LICENSE.BulletCredits.txt') -Destination $creditFile

Assert-DistributionNotices $payload

# A synthetic bridge isolates receipt and outer inventory checks from the GPU and SDK.
$root = Join-Path $payload 'tools/upscaling'
$bridge = Join-Path $root 'dlss/mmd_dlss.dll'
$receipt = Join-Path $root 'licenses/dlss/mmd_dlss-build-manifest.json'
New-Item -ItemType Directory -Path (Split-Path $bridge), (Split-Path $receipt) -Force | Out-Null
[IO.File]::WriteAllText($bridge, 'synthetic bridge')
Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } 'Missing DLSS build record'
$record = New-DlssBuildRecord $bridge (Join-Path $work 'cl.exe')
$clean = $record | ConvertTo-Json -Depth 5
if ($clean.Contains($work.Replace('\', '\\')) -or $clean -match '[A-Za-z]:[\\/]') { throw 'Host path leaked.' }
[IO.File]::WriteAllText($receipt, $clean)
$null = Write-UpscalingManifest $payload @('dlss')
Assert-DistributionNotices $payload
$inventory = Join-Path $root 'installed.json'
$originalHash = (Get-FileHash -LiteralPath $inventory).Hash
$record.arguments += "/Fo$work"
[IO.File]::WriteAllText($receipt, ($record | ConvertTo-Json -Depth 5))
Assert-Rejected { Assert-DistributionNotices $payload } 'inventory mismatch: .*build-manifest'
Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } 'DLSS build record'
$wrong = $clean | ConvertFrom-Json
$wrong.sdkLibrarySha256 = '0' * 64
[IO.File]::WriteAllText($receipt, ($wrong | ConvertTo-Json -Depth 5))
Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } 'DLSS build record'
[IO.File]::WriteAllText($receipt, $clean)
[IO.File]::AppendAllText($bridge, 'changed')
Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } 'DLSS build record'
if ((Get-FileHash -LiteralPath $inventory).Hash -ne $originalHash) { throw 'Invalid input replaced the inventory.' }
Write-Output 'Distribution notices OK: relay, payload, bridge record and eleven rejection cases.'
