# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

# Run on the disposable Windows packaging runner, using the setup just built.
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [string]$ExpectedVersion = '',
    [string]$PackageManifest = '',
    [string]$InstalledManifestOutput = ''
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw '文件关联安装测试需要 GitHub 托管的临时 Windows 运行器。'
}
$work = (New-Item -ItemType Directory -Path $WorkDirectory).FullName
$app = Join-Path $work 'MDA App'
$inf = Join-Path $work 'setup.inf'
$classes = 'HKEY_CURRENT_USER\Software\Classes'
foreach ($ext in '.pma', '.pmc', '.pmm', '.vpd') {
    $machineDefault = [Microsoft.Win32.Registry]::GetValue("HKEY_LOCAL_MACHINE\Software\Classes\$ext", '', '')
    Write-Output "运行器原有系统关联 $ext = '$machineDefault'"
}
# Override only the disposable runner's per-user defaults. The image may ship
# machine-wide PMA/PMC handlers; the test should exercise the merged HKCR view.
[Microsoft.Win32.Registry]::SetValue("$classes\.pma", '', '')
[Microsoft.Win32.Registry]::SetValue("$classes\.pmc", '', 'MDA.Test.RemovedHandler')
# PMM will gain another candidate; VPD is deliberately left unselected.
$otherExe = Join-Path $work 'OtherViewer.exe'
Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\where.exe') -Destination $otherExe
foreach ($ext in '.pmm', '.vpd') {
    [Microsoft.Win32.Registry]::SetValue("$classes\$ext", '', 'MDA.Test.OtherHandler')
    [Microsoft.Win32.Registry]::SetValue("$classes\$ext\OpenWithProgids", 'MDA.Test.OtherHandler', '')
}
[Microsoft.Win32.Registry]::SetValue("$classes\MDA.Test.OtherHandler", '', 'Existing PMM viewer')
[Microsoft.Win32.Registry]::SetValue("$classes\MDA.Test.OtherHandler\shell\open\command", '', ('"{0}" "%1"' -f $otherExe))

Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using System.Text;
public static class ShellAssociation {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int eventId, uint flags, System.IntPtr item1, System.IntPtr item2);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int AssocQueryStringW(uint flags, uint kind, string ext, string verb, StringBuilder result, ref uint length);
}
'@
function Get-ShellOpenValue([string]$Extension, [uint32]$Kind) {
    $size = [uint32]32768
    $value = [Text.StringBuilder]::new([int]$size)
    $hr = [ShellAssociation]::AssocQueryStringW(0, $Kind, $Extension, 'open', $value, [ref]$size)
    if ($hr -ne 0) { throw "Windows 解析 $Extension 的打开方式失败：HRESULT=$hr" }
    return $value.ToString()
}
# Notify the shell of the fixture registration as a real installer would.
[ShellAssociation]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
$beforePmm = Get-ShellOpenValue '.pmm' 2
if ($beforePmm -ne $otherExe) { throw "安装前 PMM 未关联到测试程序：实际=$beforePmm，预期=$otherExe" }
if ((Get-ShellOpenValue '.vpd' 2) -ne $otherExe) { throw '安装前 VPD 未关联到测试程序' }

$rejectLog = Join-Path $work 'setup-rejected.log'
$rejectArgs = @('/VERYSILENT', '/SP-', '/SUPPRESSMSGBOXES', '/NORESTART', '/LANG=chinesesimplified',
    '/COMPONENTS=editor,d3d12', '/TASKS=associatepma,associatepmc,associatepmm', "/DIR=`"$app`"",
    "/USERDATAROOT=`"$work\MDA Data`"", "/LOG=`"$rejectLog`"")
$rejected = Start-Process -FilePath $Installer -ArgumentList $rejectArgs -WindowStyle Hidden -Wait -PassThru
if ($rejected.ExitCode -ne 7) {
    Get-Content -LiteralPath $rejectLog -Tail 40 -ErrorAction SilentlyContinue
    throw "未传入 /ACCEPTTHIRDPARTYLICENSES=yes 时预期被门禁拒绝（退出码 7），实际退出码：$($rejected.ExitCode)"
}
if (-not (Test-Path -LiteralPath $rejectLog -PathType Leaf) -or
    -not (Select-String -LiteralPath $rejectLog -SimpleMatch '/ACCEPTTHIRDPARTYLICENSES=yes' -Quiet)) {
    throw '第三方专有运行库条款拒绝日志缺少 /ACCEPTTHIRDPARTYLICENSES=yes 提示。'
}
if (Test-Path -LiteralPath $app) {
    $leaked = @(Get-ChildItem -LiteralPath $app -Recurse -Force -ErrorAction SilentlyContinue | Select-Object -First 5 -ExpandProperty FullName)
    $detail = if ($leaked.Count -gt 0) { "（发现：$($leaked -join ', ')）" } else { '' }
    throw "第三方专有运行库条款被拒绝后不应创建安装目录或写入任何文件：$app$detail"
}

$argsList = @('/VERYSILENT', '/SP-', '/SUPPRESSMSGBOXES', '/NORESTART', '/LANG=chinesesimplified',
    '/COMPONENTS=editor,d3d12', '/ACCEPTTHIRDPARTYLICENSES=yes', '/TASKS=associatepma,associatepmc,associatepmm',
    "/DIR=`"$app`"", "/USERDATAROOT=`"$work\MDA Data`"", "/SAVEINF=`"$inf`"", "/LOG=`"$work\setup.log`"")
$install = Start-Process -FilePath $Installer -ArgumentList $argsList -WindowStyle Hidden -Wait -PassThru
if ($install.ExitCode -ne 0) {
    Get-Content -LiteralPath "$work\setup.log" -Tail 40 -ErrorAction SilentlyContinue
    throw "安装失败：$($install.ExitCode)"
}
if (-not (Select-String -LiteralPath $inf -Pattern '^Lang=chinesesimplified$' -Quiet)) { throw '安装包未选中简体中文' }

$editor = Join-Path $app 'Mda.App.exe'
foreach ($suffix in 'exe','dll','deps.json','runtimeconfig.json') {
    if (Test-Path -LiteralPath (Join-Path $app "Mmd.Modern.App.$suffix")) { throw "安装目录存在旧入口文件：$suffix" }
}
if (-not (Test-Path -LiteralPath $editor -PathType Leaf)) { throw "缺少已安装的编辑器：$editor" }
& (Join-Path $PSScriptRoot 'verify-bundled-plugins.ps1') -AppDirectory $app -WorkDirectory (Join-Path $work 'plugin-probe') -ExpectedVersion $ExpectedVersion

. (Join-Path $PSScriptRoot 'installer-components.ps1')
$installedFiles = @(Get-ChildItem -LiteralPath $app -Recurse -File |
    Where-Object { $_.Name -inotmatch '^unins\d{3}\.(exe|dat)$' } |
    Sort-Object FullName |
    ForEach-Object {
        [ordered]@{
            path = $_.FullName.Substring($app.Length + 1).Replace('\', '/')
            bytes = [long]$_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
$installedIndex = @{}
foreach ($item in $installedFiles) {
    $installedIndex[$item.path] = $item
}

if (-not [string]::IsNullOrWhiteSpace($PackageManifest)) {
    if (-not (Test-Path -LiteralPath $PackageManifest -PathType Leaf)) {
        throw "未找到待对账的 package-manifest.json：$PackageManifest"
    }
    $manifest = Get-Content -LiteralPath $PackageManifest -Raw -Encoding UTF8 | ConvertFrom-Json
    $expectedCount = 0
    foreach ($entry in @($manifest.files)) {
        $rel = ([string]$entry.path).Replace('\', '/')
        $component = Get-InstallerFileComponent $rel
        if ($component -in @('ClassicRuntime', 'ClassicHost', 'LooseClassicNative')) {
            continue
        }
        $expectedCount++
        if (-not $installedIndex.ContainsKey($rel)) {
            throw "实装目录缺少 package-manifest.json 中的文件：$rel"
        }
        $actual = $installedIndex[$rel]
        if ([long]$actual.bytes -ne [long]$entry.bytes -or [string]$actual.sha256 -ine [string]$entry.sha256) {
            throw "实装目录文件与 package-manifest.json 哈希或大小不符：$rel"
        }
    }
    foreach ($requiredNotice in @(
        'LICENSE', 'LICENSING.md', 'THIRD_PARTY_NOTICES.md',
        'licenses/FFmpeg/COPYING.GPLv3',
        'licenses/dotnet-runtime/collection.json',
        'licenses/dotnet-runtime/LICENSE.TXT',
        'licenses/dotnet-runtime/THIRD-PARTY-NOTICES.TXT',
        'licenses/NuGet-upstream/manifest.json',
        'licenses/provenance/mmd_bullet-build-manifest.json',
        'licenses/provenance/mmd_bullet_soft-build-manifest.json',
        'licenses/provenance/mmd_mikktspace-build-manifest.json'
    )) {
        if (-not $installedIndex.ContainsKey($requiredNotice)) {
            throw "实装目录缺少关键合规或溯源文件：$requiredNotice"
        }
    }
    Write-Output "实装展开对账通过：共核对 $expectedCount 项 editor+d3d12 文件（0 漂移）。"
}

if (-not [string]::IsNullOrWhiteSpace($InstalledManifestOutput)) {
    $manifestOutDir = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($InstalledManifestOutput))
    if ($manifestOutDir) { New-Item -ItemType Directory -Force -Path $manifestOutDir | Out-Null }
    $installedRecord = [ordered]@{
        schemaVersion = 1
        product = 'MDA'
        expectedVersion = $ExpectedVersion
        selectedComponents = @('editor', 'd3d12')
        fileCount = $installedFiles.Count
        generatedUtc = [DateTime]::UtcNow.ToString('O')
        files = $installedFiles
    }
    [IO.File]::WriteAllText(
        $InstalledManifestOutput,
        (($installedRecord | ConvertTo-Json -Depth 10) + "`n"),
        [Text.UTF8Encoding]::new($false)
    )
}
foreach ($ext in '.pma', '.pmc') {
    $id = if ($ext -eq '.pma') { 'MDA.AdvanceProject' } else { 'MDA.ClassicProject' }
    $icon = [Microsoft.Win32.Registry]::GetValue("$classes\$id\DefaultIcon", '', '')
    $supported = [Microsoft.Win32.Registry]::GetValue("$classes\Applications\Mda.App.exe\SupportedTypes", $ext, $null)
    if ($icon -ne ('"{0}",0' -f $editor) -or $null -eq $supported) { throw "$ext 的文件图标或支持类型未注册" }
    # ASSOCSTR_COMMAND (1) and ASSOCSTR_EXECUTABLE (2) for the effective Shell open verb.
    $command = Get-ShellOpenValue $ext 1
    $exe = Get-ShellOpenValue $ext 2
    if ($exe -ne $editor -or $command -ne ('"{0}" --open "%1"' -f $editor)) {
        throw "Windows 的 $ext 打开方式与本次安装不符：程序=$exe，命令=$command"
    }
}
$afterPmm = Get-ShellOpenValue '.pmm' 2
$pmmProgId = [Microsoft.Win32.Registry]::GetValue("$classes\.pmm", '', '')
$otherCommand = [Microsoft.Win32.Registry]::GetValue("$classes\MDA.Test.OtherHandler\shell\open\command", '', '')
$candidates = [Microsoft.Win32.Registry]::GetValue("$classes\.pmm\OpenWithProgids", 'MDA.MmdProject', $null)
if ($pmmProgId -ne 'MDA.Test.OtherHandler' -or $otherCommand -ne ('"{0}" "%1"' -f $otherExe) -or $null -eq $candidates) {
    throw "PMM 的原始打开命令或候选程序注册不符：ProgID=$pmmProgId，原程序命令=$otherCommand"
}
# No explicit Windows UserChoice was made in this fresh profile. When the
# second candidate registers, Shell can ask the user to choose on next open.
$chooser = Join-Path ([Environment]::SystemDirectory) 'OpenWith.exe'
if ($afterPmm -notin @($beforePmm, $chooser)) { throw "PMM 被其他程序接管：$afterPmm" }
if ((Get-ShellOpenValue '.vpd' 2) -ne $otherExe) { throw '未勾选的 VPD 打开程序发生变化' }
Write-Output "已验证简体中文、PMA/PMC 的实际打开命令、PMM 原程序注册及未勾选的 VPD。PMM 的 Shell 打开程序：$afterPmm"
