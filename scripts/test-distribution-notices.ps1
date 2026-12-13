# Read the real relay and App output. Only mutate disposable copies.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DxcDirectory,
    [Parameter(Mandatory)][string]$AppDirectory,
    [string]$UpscalingDirectory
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

# The relay job has no vendor binaries. Exercise the bridge recipe in isolation.
$root = Join-Path $payload 'tools/upscaling'
$bridge = Join-Path $root 'dlss/mmd_dlss.dll'
$receipt = Join-Path $root 'licenses/dlss/mmd_dlss-build-manifest.json'
New-Item -ItemType Directory -Path (Split-Path $bridge), (Split-Path $receipt) -Force | Out-Null
[IO.File]::WriteAllText($bridge, 'synthetic bridge')
Assert-Rejected { Assert-DlssBuildRecord $root } 'Missing DLSS build record'
$record = New-DlssBuildRecord $bridge (Join-Path $work 'cl.exe')
$clean = $record | ConvertTo-Json -Depth 5
if ($clean.Contains($work.Replace('\', '\\')) -or $clean -match '[A-Za-z]:[\\/]') { throw 'Host path leaked.' }
[IO.File]::WriteAllText($receipt, $clean)
Assert-DlssBuildRecord $root
Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } 'Missing upscaling file'
$inventory = Join-Path $root 'installed.json'
if (Test-Path -LiteralPath $inventory) { throw 'Incomplete DLSS created an inventory.' }
$record.arguments += "/Fo$work"
[IO.File]::WriteAllText($receipt, ($record | ConvertTo-Json -Depth 5))
Assert-Rejected { Assert-DlssBuildRecord $root } 'DLSS build record'
$wrong = $clean | ConvertFrom-Json
$wrong.sdkLibrarySha256 = '0' * 64
[IO.File]::WriteAllText($receipt, ($wrong | ConvertTo-Json -Depth 5))
Assert-Rejected { Assert-DlssBuildRecord $root } 'DLSS build record'
[IO.File]::WriteAllText($receipt, $clean)
[IO.File]::AppendAllText($bridge, 'changed')
Assert-Rejected { Assert-DlssBuildRecord $root } 'DLSS build record'
Write-Output 'Relay and bridge checks passed.'
if (-not $UpscalingDirectory) { return }

# The Windows publish job supplies four real files. Do not stage SDK inputs.
$runtime = 'dlss/nvngx_dlss.dll'
$license = 'licenses/dlss/LICENSE.txt'
foreach ($name in $runtime, $license, 'dlss/mmd_dlss.dll', 'licenses/dlss/mmd_dlss-build-manifest.json') {
    Copy-Item -LiteralPath (Join-Path $UpscalingDirectory $name) -Destination (Join-Path $root $name) -Force
}
if ((Write-UpscalingManifest $payload @('dlss')) -ne 4) { throw 'Expected four DLSS files.' }
Assert-DistributionNotices $payload
$original = [IO.File]::ReadAllBytes($inventory)
$originalHash = (Get-FileHash -LiteralPath $inventory).Hash
function Assert-InvalidPayload([string]$Diagnostic) {
    Assert-Rejected { Write-UpscalingManifest $payload @('dlss') } $Diagnostic
    if ((Get-FileHash -LiteralPath $inventory).Hash -ne $originalHash) { throw 'Invalid input replaced the inventory.' }
    # Simulate an independent producer indexing the already damaged directory.
    $bad = @{ schemaVersion = 1; providers = @('dlss'); files = @(Get-UpscalingFiles $payload) }
    [IO.File]::WriteAllText($inventory, ($bad | ConvertTo-Json -Depth 5))
    Assert-Rejected { Assert-DistributionNotices $payload } $Diagnostic
    [IO.File]::WriteAllBytes($inventory, $original)
}
foreach ($name in $runtime, $license) {
    $target = Join-Path $root $name
    $expectedPath = [regex]::Escape("tools/upscaling/$name")
    # Even a byte-identical sibling with a different path cannot fill this slot.
    $other = "$target.other"
    [IO.File]::Move($target, $other)
    Assert-InvalidPayload "Missing upscaling file: $expectedPath"
    [IO.File]::Move($other, $target)
    [IO.File]::WriteAllText($target, 'wrong content')
    Assert-InvalidPayload "Upscaling SHA256 mismatch: $expectedPath"
    Copy-Item -LiteralPath (Join-Path $UpscalingDirectory $name) -Destination $target -Force
    Assert-DistributionNotices $payload
}
$originalReceipt = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8
[IO.File]::Move($receipt, "$receipt.other")
Assert-InvalidPayload 'Missing DLSS build record'
[IO.File]::Move("$receipt.other", $receipt)
$real = $originalReceipt | ConvertFrom-Json
$real.arguments += "/Fo$work"
[IO.File]::WriteAllText($receipt, ($real | ConvertTo-Json -Depth 5))
Assert-Rejected { Assert-DistributionNotices $payload } 'inventory mismatch: .*build-manifest'
Assert-InvalidPayload 'DLSS build record'
$real = $originalReceipt | ConvertFrom-Json
$real.sdkLibrarySha256 = '0' * 64
[IO.File]::WriteAllText($receipt, ($real | ConvertTo-Json -Depth 5))
Assert-InvalidPayload 'DLSS build record'
Copy-Item -LiteralPath (Join-Path $UpscalingDirectory 'licenses/dlss/mmd_dlss-build-manifest.json') -Destination $receipt -Force
[IO.File]::AppendAllText($bridge, 'changed')
Assert-InvalidPayload 'DLSS build record'
Write-Output 'DLSS payload, independent readback and inventory preservation checks passed.'
