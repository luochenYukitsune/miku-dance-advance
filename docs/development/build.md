---
title: 从源码构建
---

# 从源码构建 MikuDance Advance

先编出 `Mda.App.exe` 并跑一组不使用 GPU 的插件测试。要打开编辑器制作动画，再准备下文的原生组件。只想在自己的程序里读取姿态，可直接按[接入第一个角色](first-character.md)生成本地 SDK。

如果你要使用现成的安装包，请到 [v0.7.1-dev 预发行页](https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.7.1-dev) 选 `MDA-0.7.1-dev-win-x64-setup.exe`，核对 `SHA256SUMS.txt` 后读[同版教程](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/guide/first-animation.md)。该版运行 `Mmd.Modern.App.exe`，插件清单 API 2。下面的步骤针对主线源码。

<a id="1-开发环境与仓库组成"></a>

## 准备源码和工具

1. 在 Windows x64 获取[本页对应的完整源码](https://github.com/luochenYukitsune/miku-dance-advance/tree/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8)。解压到新目录，保留 `src`、`scripts`、`native` 和 `tests` 等子目录。仓库及其上级目录都要可写。
2. 准备 x64 .NET SDK 10.0.102。按 [global.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/global.json) 的 `latestPatch`，可以用同一特性带的新补丁。校验与打包脚本还需 Python 3.10 以上。首次还原需要可访问的 NuGet 源。
3. 在 `Yukiori.slnx` 所在目录打开 PowerShell。后面的命令在同一终端按顺序执行。先为这份源码选一个新的绝对缓存路径。

```powershell
$ErrorActionPreference = 'Stop'
$env:ModernCacheRoot = [IO.Path]::GetFullPath((Join-Path $PWD ("../.dev-cache/mda-" + [guid]::NewGuid().ToString("N"))))
./scripts/dotnet.ps1 -DotNetArguments @('--version')
```

确认版本符合要求。包装脚本依次查找 `MDA_DOTNET_EXE`、仓库上级的 `.tools/dotnet/dotnet.exe`、当前环境可发现的 `dotnet` 和 Windows 默认安装位置。发现版本不对时，先把 `$env:MDA_DOTNET_EXE` 指向合适的可执行文件再检查。

未设置 `ModernCacheRoot` 时，默认位置是仓库上级的 `.dev-cache/modern-dotnet`。缓存包括 `packages`、`bin`、`obj` 和临时目录。并行构建不同检出时请各用一套，避免读到彼此的中间文件。

<a id="2-编译托管代码与示例插件"></a>

## 锁定还原、编译和测试

```powershell
./scripts/dotnet.ps1 -DotNetArguments @('restore','Yukiori.slnx','--locked-mode')
./scripts/dotnet.ps1 -DotNetArguments @('build','Yukiori.slnx','-c','Release','--no-restore')
./scripts/dotnet.ps1 -DotNetArguments @('test','tests/Yukiori.Plugins.Tests/Yukiori.Plugins.Tests.csproj','-c','Release','--no-build','--no-restore','--filter','Category!=Gpu')
```

每条命令应成功退出。检查插件测试有用例实际运行、失败数为零，并逐项查看跳过原因。在 `$env:ModernCacheRoot` 下找 `bin/Mda.App/Release/net10.0/Mda.App.exe`。普通构建和发布都会暂存随附的三套画风。仅编译成功还不能验证显卡、编码器或原生运行库可用。

- 还原报错时，先核对工具版本、包源和锁定版本。不要为了通过还原改写锁文件。
- 出现旧输出冲突时，保留失败日志，另选新缓存，从还原重新开始。
- 测试显示没有匹配项时，检查项目、Release 输出和筛选表达式。单独测试上次编出的程序集不能证明当前源码可用。

<a id="4-编译原生组件与装配运行库"></a>

## 准备运行和导出所需的组件

<a id="42-dxcmikktspace超分与传统引擎"></a>

### 现代引擎与视频工具

现代引擎需要 D3D12、Shader Model 6.0、资源绑定层级 2 或更高、Root Signature 1.1 和 DXC。仍在仓库根目录，按清单准备着色器编译器和视频工具。

```powershell
$dxc = ./scripts/setup-dxc.ps1
$dxc.CompilerPath
$dxc.Version
$newDir = Join-Path $env:ModernCacheRoot ("video-" + [guid]::NewGuid().ToString("N"))
$videoBin = ./scripts/fetch-ffmpeg.ps1 -Destination $newDir
Get-ChildItem -LiteralPath $videoBin -Filter '*.exe'
```

DXC 脚本按 `tools/dxc/manifest.json` 核对文件和版本。从同一终端启动时，编辑器会查找该缓存中的 DXC。若已显式设置 `MMD_DXC_PATH`，请检查它指向有效的 `dxc.exe`。FFmpeg 脚本需要不存在的目标目录，按 `tools/ffmpeg/manifest.json` 核验并返回工具目录。确认看到 `ffmpeg.exe` 与 `ffprobe.exe`。下载与部署是两步，源码版没有随附这两个工具时，在**设置 → 视频工具**里选择两个可执行文件的完整路径。

任何摘要或版本检查失败，都要停用对应文件，核对来源并换新目录重试。可选的 FSR、XeSS 运行库需按各自分发条款另行准备。源码快照不附带这些二进制文件。

### MikkTSpace 切线和传统引擎

需要切线桥接库时，先准备 CMake 和 MSVC。在支持该工具链的 PowerShell 中使用新的构建目录和输出目录。若重开终端，请回到源码根目录并恢复上文同一 `ModernCacheRoot`。

```powershell
$mikkBuild = Join-Path $env:ModernCacheRoot 'mikk-build'
$mikkOut = Join-Path $env:ModernCacheRoot 'mikk-out'
./native/Mmd.Modern.Mikktspace/build.ps1 -UseCMake -BuildDirectory $mikkBuild -OutputDirectory $mikkOut
$env:MikktspaceNativeLibrary = (Resolve-Path -LiteralPath (Join-Path $mikkOut 'mmd_mikktspace.dll')).Path
```

重新运行前面的 Release 构建，确认应用输出中有 `mmd_mikktspace.dll`。实现和校验见 [MikkTSpace 源码](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/native/Mmd.Modern.Mikktspace)。

Classic 还涉及 D3D9、D3DX9 和[传统兼容组件](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/native/Mmd.Modern.D3D9.Compatibility)。资源完整的 `.pmc` 可直接打开，新建传统工程或导入 PMM 时按提示选择自备的原版 MMD 文件夹。原版 Toon 资源不随源码提供。仅验证 Classic 托管宿主冷构建和回退时，用 PowerShell 7 运行 `./scripts/test-classic-host.ps1 -CacheRoot $fresh`，其中 `$fresh` 为新的绝对目录。

<a id="41-编译-bullet-兼容物理库"></a>

### Bullet 兼容物理

新工程默认使用 BepuMmd。需要 Bullet 2.75 兼容路径时，例如导入原版 PMM 或打开受支持的 v2–v9 动画文档，准备 Python 和 [Zig](https://ziglang.org/download/)，让当前终端能找到 `zig.exe`。

```powershell
$zig = (Get-Command zig.exe -CommandType Application).Source
python scripts/build-bullet.py --compiler $zig --output "$env:ModernCacheRoot/bullet/rigid/mmd_bullet.dll"
if ($LASTEXITCODE) { throw 'Bullet rigid build failed' }
python scripts/build-bullet-soft.py --compiler $zig --output "$env:ModernCacheRoot/bullet/soft/mmd_bullet_soft.dll"
if ($LASTEXITCODE) { throw 'Bullet soft build failed' }
./scripts/dotnet.ps1 -DotNetArguments @('build','Yukiori.slnx','-c','Release','--no-restore')
```

两个脚本面向 `x86_64-windows-gnu`，使用基线 CPU 指令集。确认应用输出里同时有 `mmd_bullet.dll` 和 `mmd_bullet_soft.dll`，再打开工程。旧工程升级和 PMM 导入后另存为新文件，保留原件。

<a id="迁移自定义启动与构建脚本"></a>

## 启动与迁移

在本次缓存的 `bin/Mda.App/Release/net10.0` 找到 `Mda.App.exe`，按[第一段动画](../guide/first-animation.md)验证导入、保存与视频输出。迁移旧脚本时，把 `$installDir` 设为实际程序目录，`$projectPath` 设为现有工程的完整路径，再用 `& (Join-Path $installDir 'Mda.App.exe') --open $projectPath`。主线没有旧程序名转发器。入口项目是 `src/Mda.App/Mda.App.csproj`。

### 检查插件和随附画风

主线清单 API 3，画风插件需引用 `Yukiori.Plugins.Contracts` 4.0.0。检查应用 `plugins/` 下的 `mda.style.star-rail`、`mda.style.wuthering-waves` 和 `mda.style.endfield`。命令、工作区和渲染示例见[插件手册](plugins.md)，旧工程请先查[迁移与排错](plugins/migration-and-troubleshooting.md)。

如要单独验证可信的自包含发布输出，在能找到相应 .NET SDK 的终端将 `$published` 设为该输出的绝对路径，运行 `./scripts/verify-bundled-plugins.ps1 -AppDirectory $published`。默认会构建并加载探针，`-SkipRuntimeLoad` 仅检查静态内容，不能证明插件能运行。单角色应用独立打包，见 [SDK 说明](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/README.md)。

<a id="3-本地测试与校验脚本"></a>
<a id="31-常规校验脚本"></a>

## 修改后检查什么

在仓库根目录执行。源码索引的检查用 Windows PowerShell 5.1。

```powershell
python scripts/check-localization.py
if ($LASTEXITCODE) { throw 'Localization failed' }
python scripts/check-docs.py
if ($LASTEXITCODE) { throw 'Documentation failed' }
./scripts/update-source-index.ps1 -Check
./scripts/check-ci-test-matrix.ps1
```

<a id="32-测试并行与串行约定"></a>

### 测试隔离与并行

`Mda.Integration.Tests` 和 `Mda.Plugins.E2E.Tests` 的程序集必须来自当前绝对缓存路径的 `bin/<项目名>/`，避免重解析点。指定 `MDA_WORKSPACE` 后，测试缓存需位于其 `.dev-cache` 下。`editor-tests/` 隔离默认数据、输出和着色器缓存。

非 GPU 测试可分组并行。GPU 测试逐进程串行运行。仅在本机验证集成测试的 GPU 套件时，从对应测试输出目录运行 `./Mda.Integration.Tests.exe -parallel none -trait "Category=Gpu"`。缺少设备、权限或可选素材时记录受影响的测试和原因。

<a id="5-github-actions-自动构建与发版"></a>
<a id="51-构建与测试githubworkflowsbuildyml"></a>

## 从 CI 日志追查失败

[构建工作流](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/.github/workflows/build.yml) 在 Linux 检查三语资源和清单，在 Windows 核对矩阵、源码索引、原生组件和编译。独立的 SDK 作业从仓库外使用本地生成的包，不发布 SDK。

检查九组必跑的非 GPU 作业及各项目的 TRX。集成测试在公共条件 `Category!=Gpu&Category!=SlowShaderCompile` 下分核心和两组编辑器，插件端到端测试按 Tier1 拆分。实际表达式以工作流和[矩阵检查脚本](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/check-ci-test-matrix.ps1)为准。缺少报告、零执行或分组交叠都需要处理。

### 区分发布目录、安装器和开发附件

- `scripts/ci-windows-build.ps1` 需要 `-OutputDirectory` 和 `-WorkDirectory`，请分别使用新目录。后续暂存脚本使用 `-PublishedDirectory` 和 `-WorkDirectory`。
- `scripts/ci-package-installer.ps1` 还需要版本、暂存目录和安装器输出目录。`scripts/package-editor.ps1` 需要 `-PublishDirectory`，默认只暂存。编译安装器有独立的输入和检查条件。
- 核对开发 ZIP 时，在同一提交的 `installer-meta.json` 中定位对应的 `package-manifest.json`。检查根目录和 `licenses/MDA/` 中的许可、第三方声明和 PMM 许可链接，注意大小写。附件检查与实际安装是不同的验证步骤。

<a id="52-发布-github-releasegithubworkflowsreleaseyml"></a>

### 发行工作流

[发行工作流](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/.github/workflows/release.yml) 单独处理版本、安装器、FFmpeg 对应源码材料和校验清单。构建产物与公开发布的附件分开看，实际可获取的版本以[发布页](https://github.com/luochenYukitsune/miku-dance-advance/releases)为准。

<a id="6-开源许可与第三方声明"></a>

## 许可与声明

核对 [LICENSE](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSE)、[LICENSING.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSING.md) 和 [THIRD_PARTY_NOTICES.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/THIRD_PARTY_NOTICES.md)。第三方组件保留各自条款。主线获授权改授的原创内容采用 MPL-2.0（不附 Exhibit B），历史预发行版沿用发布时的许可。
