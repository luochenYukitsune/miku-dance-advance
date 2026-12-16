#Requires -Version 5.1
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Extracted by Setup only. Never import, load or run anything from either installation.
param(
    [ValidateSet('Prepare','Verify','Commit','Rollback')][string]$Phase,
    [string]$Destination,
    [string]$ClassicSelection,
    [string]$PackageVersion
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Setup extracts the same component reader and table used for staging.
$componentReader = if ($Phase) { 'installer-components.ps1' } else { '../scripts/installer-components.ps1' }
. (Join-Path $PSScriptRoot $componentReader) -InstallerComponentManifest (Join-Path $PSScriptRoot 'components.ini')

function Assert-LocalPath([string]$Path) {
    if ($Path -notmatch '^[a-z]:\\[^\\]' -or $Path.Substring(3) -match '[:*?"<>|/\x00-\x1f]|[. ](\\|$)|\\\\' -or
        [IO.Path]::GetFullPath($Path) -ne $Path) { throw "Invalid setup path: $Path" }
    for ($item = $Path; $item; $item = [IO.Path]::GetDirectoryName($item)) {
        try { $attributes = [IO.File]::GetAttributes($item) }
        catch [IO.FileNotFoundException] { continue }
        catch [IO.DirectoryNotFoundException] { continue }
        if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Redirected path: $item" }
        if ($item -ne $Path -and !($attributes -band [IO.FileAttributes]::Directory)) { throw "Not a directory: $item" }
    }
}

function Get-PayloadPath([string]$Root, [string]$Name) {
    if ($Name -notmatch '^[^/\\]' -or $Name -match '\\|//|/$|(^|/)(con|prn|aux|nul|com\d|lpt\d)(\.|/|$)') {
        throw "Invalid relative path: $Name"
    }
    $path = $Root + '\' + $Name.Replace('/', '\')
    Assert-LocalPath $path
    if ([IO.Directory]::Exists($path)) { throw "File expected: $path" }
    return $path
}

function Get-Digest([string]$Path) {
    # Setup can inherit a module path where Windows PowerShell cannot find Get-FileHash.
    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha256 = [Security.Cryptography.SHA256]::Create()
        try {
            return [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
        } finally { $sha256.Dispose() }
    } finally { $stream.Dispose() }
}

function Read-Payload([string]$Manifest, [string]$Version, [bool]$Incoming, [bool]$WithClassic) {
    $data = [IO.File]::ReadAllText($Manifest) | ConvertFrom-Json
    if ($data.schemaVersion -ne 1 -or $data.product -cne 'MDA' -or $data.runtime -ne 'win-x64' -or
        !$Version -or $data.version -ne $Version -or !$data.selfContained) { throw 'Invalid package identity' }
    $files = @{}
    foreach ($file in $data.files) {
        $name = $file.path
        if ($name -isnot [string] -or $file.sha256 -isnot [string] -or $file.sha256 -notmatch '^[a-f0-9]{64}$' -or
            $name -match '(^|/)(unins\d+\.(exe|dat|msg)|package-manifest\.json)$|\.(pma|pmc|pmx|pmd|pmm|vmd|vpd|lnk)$') {
            throw "Invalid file identity: $name"
        }
        if ($Incoming -and $name -match '(^|/)Mmd\.Modern\..*\.(exe|dll|deps\.json|runtimeconfig\.json)$') {
            throw "Retired binary in package: $name"
        }
        if ($Incoming -and !$WithClassic -and $name -match '^(classic-host|tools/classic)/') { continue }
        $files.Add($name, $file.sha256)
    }
    $prefix = if ($files.ContainsKey('Mmd.Modern.App.exe')) { 'Mmd.Modern.App' } else { 'Mda.App' }
    foreach ($suffix in '.exe','.dll','.deps.json','.runtimeconfig.json') {
        if (!$files.ContainsKey($prefix + $suffix) -or
            ($prefix -eq 'Mmd.Modern.App' -and $files.ContainsKey('Mda.App' + $suffix))) { throw 'Ambiguous editor payload' }
    }
    $files.Add('package-manifest.json', (Get-Digest $Manifest))
    return $files
}

function Get-OldPayload($Registration) {
    $root = $Registration.InstallLocation.TrimEnd('\')
    Assert-LocalPath $root
    $manifest = Get-PayloadPath $root 'package-manifest.json'
    $files = Read-Payload $manifest $Registration.DisplayVersion $false $false
    # Earlier CI wrote acceptance after enumerating the manifest.
    if (!$files.ContainsKey('release-acceptance.json')) {
        $acceptance = Get-PayloadPath $root 'release-acceptance.json'
        $evidence = [IO.File]::ReadAllText($acceptance) | ConvertFrom-Json
        if ($evidence.mode -ne 'ci-prerelease' -or $evidence.status -ne 'passed' -or
            $evidence.payload.fileCount -ne ($files.Count - 1)) { throw 'Unknown acceptance receipt' }
        $files.Add('release-acceptance.json', (Get-Digest $acceptance))
    }
    # Bind the Inno metadata to the registered path. Never execute UninstallString.
    if ($Registration.UninstallString -notmatch ('^"' + [regex]::Escape($root) + '\\(unins\d{3})\.exe"$')) {
        throw 'Unexpected uninstall registration'
    }
    $baseName = $Matches[1]
    foreach ($suffix in '.exe','.dat','.msg') {
        $path = Get-PayloadPath $root ($baseName + $suffix)
        if ($suffix -eq '.msg' -and ![IO.File]::Exists($path)) { continue }
        $files.Add($baseName + $suffix, (Get-Digest $path))
    }
    $old = [Collections.Generic.List[object]]::new()
    foreach ($name in ($files.Keys | Sort-Object)) {
        $path = Get-PayloadPath $root $name
        if (![IO.File]::Exists($path) -and $name -match '^(classic-host|tools/classic)/') { continue }
        if ((Get-Digest $path) -ne $files[$name]) { throw "Previous file changed: $name" }
        $old.Add([pscustomobject]@{ name = $name; hash = $files[$name] })
    }
    foreach ($entry in 'Mmd.Modern.App.exe','Mda.App.exe') {
        if (!$files.ContainsKey($entry) -and [IO.File]::Exists((Get-PayloadPath $root $entry))) {
            throw "Unmanaged component: $entry"
        }
    }
    return $old
}

function New-Transfer($Registration, [string]$Target, [string]$PackageHash, [string]$Selection) {
    Assert-LocalPath $Target
    $root = ''
    $files = @()
    if ($null -ne $Registration) {
        $root = $Registration.InstallLocation.TrimEnd('\')
        if ($root -ne $Target -and (($root + '\').StartsWith($Target + '\', [StringComparison]::OrdinalIgnoreCase) -or
            ($Target + '\').StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase))) { throw 'Overlapping installations' }
        $files = @(Get-OldPayload $Registration)
    }
    return [pscustomobject]@{
        source = $root; target = $Target; package = $PackageHash; selection = $Selection
        folder = '.mda-backup-' + [guid]::NewGuid().ToString('N')
        files = $files; committed = $false
    }
}

function Get-Moves($State) {
    if ($State.source) { Assert-LocalPath $State.source }
    if (!$State.source -and $State.files.Count) { throw 'Missing previous installation' }
    if ($State.folder -notmatch '^\.mda-backup-[a-f0-9]{32}$') { throw 'Unknown backup' }
    $i = 0
    foreach ($file in $State.files) {
        $path = Get-PayloadPath $State.source $file.name
        $backup = Get-PayloadPath $State.source ($State.folder + '/' + $i + '.bak')
        [pscustomobject]@{ path = $path; backup = $backup; hash = $file.hash }
        $i++
    }
}

function Assert-Destination($State, $Incoming, [bool]$Resume, [bool]$Installed) {
    Assert-LocalPath $State.target
    $owned = @{}
    if (!$Installed) {
        foreach ($move in Get-Moves $State) {
            if (![IO.File]::Exists($move.backup)) { $owned.Add($move.path, $move.hash) }
        }
    }
    # ResolveManagedHostDirectory rejects even byte-identical copies outside
    # classic-host in these two locations. Only pending, verified moves may remain.
    foreach ($file in $classicHostFiles) {
        foreach ($relative in $file, "runtimes/win-x64/native/$file") {
            $path = Get-PayloadPath $State.target $relative
            if ($Incoming.ContainsKey($relative) -or
                ([IO.File]::Exists($path) -and
                 (!$owned.ContainsKey($path) -or (Get-Digest $path) -ne $owned[$path]))) {
                throw "Misplaced Classic managed file: $path"
            }
        }
    }
    $expected = @{}
    foreach ($name in $Incoming.Keys) {
        $path = Get-PayloadPath $State.target $name
        $expected.Add($path, $Incoming[$name])
        if ($Installed) {
            if (![IO.File]::Exists($path) -or (Get-Digest $path) -ne $Incoming[$name]) { throw "Incomplete install: $name" }
        } elseif ([IO.File]::Exists($path) -and !$owned.ContainsKey($path) -and
            !($Resume -and (Get-Digest $path) -eq $Incoming[$name])) { throw "Occupied target: $name" }
    }
    # An unlisted legacy apphost, optional runtime or plugin must not survive into the active layout.
    foreach ($dir in '', 'classic-host', 'tools/classic', 'plugins') {
        $path = $State.target
        if ($dir) { $path += '\' + $dir.Replace('/', '\') }
        Assert-LocalPath $path
        if (![IO.Directory]::Exists($path)) { continue }
        $queue = [Collections.Generic.Queue[string]]::new()
        $queue.Enqueue($path)
        while ($queue.Count) {
            foreach ($item in [IO.Directory]::EnumerateFileSystemEntries($queue.Dequeue())) {
                if (!$dir -and [IO.Path]::GetFileName($item) -notmatch '^(Mmd\.Modern\..+|Mda\.App)\.(exe|dll|deps\.json|runtimeconfig\.json)$') { continue }
                Assert-LocalPath $item
                if ([IO.Directory]::Exists($item)) {
                    if ($dir) { $queue.Enqueue($item) }
                } elseif (!$expected.ContainsKey($item) -and !$owned.ContainsKey($item)) {
                    throw "Unmanaged component: $item"
                }
            }
        }
    }
}

function Move-PreviousPayload($State) {
    if (!$State.files.Count) { return }
    $moves = @(Get-Moves $State)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($moves[0].backup))
    foreach ($move in $moves) {
        if ([IO.File]::Exists($move.backup)) {
            if ((Get-Digest $move.backup) -ne $move.hash) { throw 'Backup changed' }
        } else {
            if ((Get-Digest $move.path) -ne $move.hash) { throw 'Source changed' }
            [IO.File]::Move($move.path, $move.backup)
        }
    }
}

function Close-Transfer($State) {
    foreach ($move in Get-Moves $State) {
        if (![IO.File]::Exists($move.backup)) {
            if (!$State.committed -and (Get-Digest $move.path) -ne $move.hash) { throw 'Cannot locate original' }
            continue
        }
        if ((Get-Digest $move.backup) -ne $move.hash) { throw 'Backup changed' }
        if ($State.committed) {
            [IO.File]::Delete($move.backup)
        } else {
            # Never replace a file left by a partial install. The same package can resume.
            [IO.File]::Move($move.backup, $move.path)
        }
    }
    if ($State.committed) {
        # Deselecting Classic must also remove its empty directories. Only
        # consider parents of files that were actually accounted for.
        $parents = @{}
        foreach ($file in $State.files) {
            $parent = [IO.Path]::GetDirectoryName((Get-PayloadPath $State.source $file.name))
            while ($parent -ne $State.source) {
                $parents[$parent] = $true
                $parent = [IO.Path]::GetDirectoryName($parent)
            }
        }
        foreach ($parent in ($parents.Keys | Sort-Object -Descending)) {
            Assert-LocalPath $parent
            if ([IO.Directory]::Exists($parent) -and ![IO.Directory]::GetFileSystemEntries($parent).Length) {
                [IO.Directory]::Delete($parent, $false)
            }
        }
    }
    if ($State.source) {
        $folder = $State.source + '\' + $State.folder
        if ([IO.Directory]::Exists($folder)) { [IO.Directory]::Delete($folder, $false) }
    }
}

# One durable record per per-user AppId, including both roots and the exact incoming receipt.
# Multiple launches are serialized by SetupMutex. Do not take a caller-supplied recovery file.
function Invoke-Transfer($Store, $Registration, [string]$Action, [string]$Target, [string]$Selection,
    [string]$Manifest, [string]$Version) {
    $key = 'PendingSetup'
    $raw = $Store.GetValue($key)
    $state = if ($raw) { $raw | ConvertFrom-Json }
    if ($state -and $state.committed) {
        if ($Action -notin 'Prepare','Rollback') { throw 'Transfer already committed' }
        Close-Transfer $state
        $Store.DeleteValue($key)
        $state = $null
    }
    if ($Action -eq 'Rollback' -and !$state) { return }
    $incoming = Read-Payload $Manifest $Version $true ($Selection -eq 'yes')
    $hash = $incoming['package-manifest.json']
    $resume = $null -ne $state
    if ($resume) {
        if ($state.target -ne $Target -or $state.selection -ne $Selection -or $state.package -ne $hash) {
            throw 'Retry with the original installer, destination and component selection'
        }
    } elseif ($Action -eq 'Prepare') {
        $state = New-Transfer $Registration $Target $hash $Selection
    } else { throw 'Missing upgrade receipt' }

    if ($Action -in 'Verify','Commit') {
        Assert-Destination $state $incoming $true $true
        if ($state.source -and $state.source -ne $Target) {
            foreach ($entry in 'Mda.App.exe','Mmd.Modern.App.exe') {
                if ([IO.File]::Exists((Get-PayloadPath $state.source $entry))) { throw 'Previous entry still present' }
            }
        }
    }
    switch ($Action) {
        'Prepare' {
            Assert-Destination $state $incoming $resume $false
            if (!$resume) { $Store.SetValue($key, ($state | ConvertTo-Json -Depth 5 -Compress)) }
            Move-PreviousPayload $state
            $previous = ''
            foreach ($file in $state.files) {
                if ($file.name -in 'Mda.App.exe','Mmd.Modern.App.exe') {
                    $previous = $state.source + '\' + $file.name
                }
            }
            return [pscustomobject]@{ Entry = $previous; Resume = $resume }
        }
        'Commit' {
            foreach ($move in Get-Moves $state) {
                if ((Get-Digest $move.backup) -ne $move.hash) { throw 'Backup changed' }
            }
            $state.committed = $true
            $Store.SetValue($key, ($state | ConvertTo-Json -Depth 5 -Compress))
            Close-Transfer $state
            $Store.DeleteValue($key)
        }
        'Rollback' {
            # Inno normally removes partial output first. Keep the journal if it did
            # not, so that a retry recognizes those files without restoring two hosts.
            $untouched = @{}
            foreach ($move in Get-Moves $state) {
                if (![IO.File]::Exists($move.backup)) {
                    if ((Get-Digest $move.path) -ne $move.hash) { throw 'Source changed' }
                    $untouched.Add($move.path, $true)
                } elseif ([IO.File]::Exists($move.path)) { throw 'Occupied rollback path' }
                elseif ((Get-Digest $move.backup) -ne $move.hash) { throw 'Backup changed' }
            }
            foreach ($name in $incoming.Keys) {
                $path = Get-PayloadPath $state.target $name
                if ([IO.File]::Exists($path) -and !$untouched.ContainsKey($path)) { throw 'Partial output retained' }
            }
            Close-Transfer $state
            $Store.DeleteValue($key)
        }
    }
}

if ($Phase) {
    $user = [Microsoft.Win32.Registry]::CurrentUser
    $store = $user.CreateSubKey('Software\MDA\MikuDanceAdvance')
    $uninstall = $user.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall\MDA.MikuDanceAdvance_is1')
    try {
        $registration = if ($uninstall) {
            [pscustomobject]@{
                InstallLocation = $uninstall.GetValue('InstallLocation')
                DisplayVersion = $uninstall.GetValue('DisplayVersion')
                UninstallString = $uninstall.GetValue('UninstallString')
            }
        }
        $manifest = Join-Path $PSScriptRoot 'mda-incoming.json'
        $source = Invoke-Transfer $store $registration $Phase $Destination $ClassicSelection $manifest $PackageVersion
        if ($Phase -eq 'Prepare') {
            [IO.File]::WriteAllLines((Join-Path $PSScriptRoot 'previous.txt'), [string[]]@(('entry=' + $source.Entry), ('resume=' + $source.Resume)), [Text.Encoding]::UTF8)
        }
    } catch {
        [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'transfer-error.txt'), $_.Exception.Message, [Text.Encoding]::UTF8)
        throw
    } finally {
        if ($uninstall) { $uninstall.Dispose() }
        $store.Dispose()
    }
}
