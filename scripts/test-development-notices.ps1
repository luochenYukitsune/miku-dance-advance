# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Offline. Exercise the actual merge on a tiny publish tree; the workflow also
# runs Publish-DevelopmentNotices against the full Windows output.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ci-development-notices.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Diagnostic) {
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message -notlike "*$Diagnostic*") { throw }
        return
    }
    throw "Expected rejection: $Diagnostic"
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('dev-test-' + [guid]::NewGuid().ToString('N'))
$publish = Join-Path $work 'publish'
$export = Join-Path $work 'notices'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$commit = 'a' * 40
$runtime = 'licenses/dotnet-runtime/LICENSE.TXT'
$old = 'licenses/MDA/LICENSING.md'
$linked = 'licenses/MDA/third_party/nanoem-pmm/LICENSE.MIT'
New-Item -ItemType Directory -Path $work | Out-Null
try {
    Copy-EditorNoticeDocuments $repo $export
    Copy-IdempotentLegalFile (Join-Path $export $old) (Join-Path $publish $old)
    $dll = Join-Path $publish 'example.dll'
    $pdb = Join-Path $publish 'example.pdb'
    [IO.File]::WriteAllText($dll, 'fixture')
    [IO.File]::WriteAllText($pdb, 'symbols')
    New-Item -ItemType Directory -Path (Join-Path $export 'licenses/dotnet-runtime') | Out-Null
    [IO.File]::WriteAllText((Join-Path $export $runtime), 'fixture')
    $rows = @(foreach ($file in (Get-ChildItem $export -File -Recurse) + (Get-Item $dll)) {
        $rel = if ($file.FullName -eq $dll) { $file.Name } else { $file.FullName.Substring($export.Length + 1).Replace('\', '/') }
        @{ path = $rel; bytes = $file.Length; sha256 = (Get-FileHash $file.FullName).Hash }
    })
    $manifest = Join-Path $work 'package-manifest.json'
    $rows += @{ path = 'release-acceptance.json'; bytes = 1; sha256 = '0' * 64 }
    @{ files = $rows } | ConvertTo-Json -Depth 5 | Set-Content $manifest -Encoding UTF8
    @{ commit = $commit; packageManifestSha256 = (Get-FileHash $manifest).Hash } |
        ConvertTo-Json | Set-Content (Join-Path $work 'installer-meta.json') -Encoding UTF8
    $expected = Get-DevelopmentIdentities $work $commit
    Assert-Rejected { Get-DevelopmentIdentities $work ('b' * 40) } 'same build commit'
    Add-Content $manifest ' '
    Assert-Rejected { Get-DevelopmentIdentities $work $commit } 'SHA256 mismatch'

    $merge = { Copy-DevelopmentNotices $publish $export $expected }
    $original = Join-Path $publish $old
    [IO.File]::WriteAllText($original, 'keep this')
    Assert-Rejected $merge "conflicting development file: $old"
    if ([IO.File]::ReadAllText($original) -cne 'keep this') { throw 'Replaced old notice' }
    [IO.File]::Copy((Join-Path $export $old), $original, $true)
    $source = Join-Path $export $runtime
    [IO.File]::WriteAllText($source, 'changed')
    Assert-Rejected $merge "conflicting development file: $runtime"
    [IO.File]::Move($source, (Join-Path $work 'removed'))
    Assert-Rejected $merge "Missing development file: $runtime"
    [IO.File]::WriteAllText($source, 'fixture')
    $bad = 'licenses/NuGet/Example/1/texts/LICENSE.key'
    $extra = Join-Path $export $bad
    New-Item -ItemType Directory -Path (Split-Path $extra) -Force | Out-Null
    [IO.File]::Copy($source, $extra)
    $expected[$bad] = @{ path = $bad; bytes = 7; sha256 = $expected[$runtime].sha256 }
    Assert-Rejected $merge 'Unapproved development notice'
    $expected.Remove($bad)
    [IO.File]::Delete($extra)
    $metadata = 'licenses/NuGet/package-notices.json'
    $json = Join-Path $export $metadata
    [IO.File]::WriteAllText($json, ('["' + $work.Replace('\', '/') + '"]'))
    $expected[$metadata] = @{ path = $metadata; bytes = (Get-Item $json).Length; sha256 = (Get-FileHash $json).Hash }
    Assert-Rejected $merge 'Host path in development metadata'
    $expected.Remove($metadata)
    [IO.File]::Delete($json)
    $files = Get-DevelopmentFiles $export
    $files.Add($linked.ToLowerInvariant(), $files[$linked])
    $null = $files.Remove($linked)
    Assert-Rejected { Assert-DevelopmentLinks $files } 'Broken development notice link'
    if (@(Get-ChildItem $publish -File -Recurse).Count -ne 3) { throw 'Wrote files before completing preflight' }

    & $merge
    & $merge
    $result = Get-DevelopmentFiles $publish
    if ($result.Count -ne $expected.Count + 1 -or $result.ContainsKey('release-acceptance.json') -or
        [IO.File]::ReadAllText($pdb) -cne 'symbols') { throw 'Changed development scope' }
    foreach ($path in $expected.Keys) { Assert-DistributionFile (Join-Path $publish $path) $expected[$path].sha256 }
    Write-Output 'Development notices: initial copy, repeat and eight rejection cases passed.'
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
