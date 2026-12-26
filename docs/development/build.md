---
title: 从源码构建
---

# 从源码构建 MikuDance Advance

本文面向准备阅读、修改源码，或在本地编译、测试与打包的开发者。同一个仓库共用根解决方案 **`Yukiori.slnx`**，包含两层内容：**Yukiori 运行时与共享库**（`Yukiori.*`）以及构建在其上的 **MDA 桌面编辑器**（`Mda.*`，入口程序 `Mda.App.exe`）。

按你的目的选最快入口：

- **日常做动画出片**：不需要自己编译，直接前往 [GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases) 下载 `MDA-<版本>-win-x64-setup.exe` 安装，跟着[做出第一段动画](../guide/first-animation.md)上手即可。
- **把 PMX/VMD 单角色接入你自己的 `.NET 10` 程序**：先按本文完成锁定还原，再直接跟着[用 Yukiori 接入第一个角色](first-character.md)打包本地单角色 SDK 并跑通独立消费示例（底层脚本说明见 [scripts/sdk/README.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/README.md)）。
- **给 MDA 编辑器写扩展插件**：参阅[插件开发总览（API 3）](plugins.md)。

---

## 1. 开发环境与仓库组成

MDA 面向 Windows x64 平台开发，托管部分使用 C# / .NET 10 与 Avalonia 11，解决方案入口为仓库根目录的 `Yukiori.slnx`，SDK 版本由 [global.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/global.json) 指定为 `.NET SDK 10.0.102`（`rollForward: latestPatch`，允许自动前滚至同特性带的更新补丁）。

公开源码仓库包含：

- 全部 C# 托管模块、官方随附画风插件（`src/Mda.StylePlugin.*`）、API 3 示例插件（`examples/Mda.HelloPlugin`、`examples/Mda.CustomStylePlugin`、`examples/Mda.ShowcasePlugin`）以及单元测试和端到端测试（`src/`、`tests/`、`examples/`、`tools/`）；
- 原生模块源码：供兼容工程使用的 Bullet 2.75 刚体与软体桥接（`native/Mmd.Modern.Bullet*`）、MikkTSpace 切线计算（`native/Mmd.Modern.Mikktspace`）以及传统引擎 D3D9／MME 兼容层（`native/Mmd.Modern.D3D9.Compatibility`、`compatibility/d3d9-mme-host`）；
- 构建、校验与打包脚本（`scripts/`）、Inno Setup 安装器脚本（`installer/MDA.iss`）及开源许可声明。

出于许可合规与仓库体积考虑，外部二进制工具和第三方运行库不直接放进 Git 仓库，包括：

- `ffmpeg.exe` 与 `ffprobe.exe`（Releases 安装包已内置；本地可通过 `scripts/fetch-ffmpeg.ps1` 按 `tools/ffmpeg/manifest.json` 下载并校验 SHA-256，上游支持基线为 Windows 10 22H2）；
- DirectX 着色器编译器 `dxc.exe`（通过 `scripts/setup-dxc.ps1` 按 `tools/dxc/manifest.json` 拉取并校验）；
- AMD FSR、Intel XeSS 超分运行库（按 `tools/upscaling/manifest.json` 拉取固定版本并校验）；
- DirectX D3DX9 运行库二进制与原版 MMD Toon 贴图资源。

---

### 迁移自定义启动与构建脚本

- 将自行维护的快捷方式、批处理和自动化任务里的 `Mmd.Modern.App.exe` 改为安装目录下的 `Mda.App.exe`。不提供旧名转发器。打开指定工程时仍使用 `& (Join-Path $installDir 'Mda.App.exe') --open $projectPath`，两个变量分别传入安装目录和工程路径。
- 构建脚本改用 `Yukiori.slnx` 和 `src/Mda.App/Mda.App.csproj`，从新输出目录取文件。共享库使用 `Yukiori.*`，编辑器、Classic 兼容层和内置插件使用 `Mda.*`。按解决方案中的项目名调整筛选与引用。自定义运行配置中的并行蒙皮键改为 `Yukiori.Animation.ParallelSkinning.Degree`，并行预览等应用层键改用 `Yukiori.Application.` 前缀。
- 工程格式、扩展键和用户数据目录保持原值。用编辑器导入支持的旧工程并另存为新文件，保留原件。旧插件须按[迁移说明](plugins/migration-and-troubleshooting.md)重新编译。

## 2. 编译托管代码与示例插件

先安装 `.NET SDK 10.0.102`，在仓库根目录打开 PowerShell 执行：

```powershell
./scripts/dotnet.ps1 -DotNetArguments @('restore','Yukiori.slnx','--locked-mode')
./scripts/dotnet.ps1 -DotNetArguments @('build','Yukiori.slnx','-c','Release','--no-restore')
```

首次 `restore` 需要联网访问 NuGet。`scripts/dotnet.ps1` 会把包缓存、临时目录和编译输出统一放在仓库上一级的 `../.dev-cache/modern-dotnet/` 下（默认 NuGet 包缓存位于 `../.dev-cache/modern-dotnet/packages`，自定义 `ModernCacheRoot` 时位于 `<ModernCacheRoot>/packages`），主程序输出路径为 `../.dev-cache/modern-dotnet/bin/Mda.App/Release/net10.0/`。构建或自包含发布 `Mda.App` 时，会自动编译三套官方随附画风插件并暂存到输出目录的 `plugins/<plugin-id>/`（仅含 `mda-plugin.json`、插件 `.dll` 与 `.deps.json`，不附带重复的 `Yukiori.Plugins.Contracts.dll`）。

在干净的 `Yukiori.slnx` 构建中，编辑器和集成测试可直接暂存本次生成的 Classic 宿主 DLL、依赖清单和渲染 DLL。MSBuild 先构建宿主，再核对项目实例返回的文件摘要。已有旧产物、无法确认配置或文件不符时，各自回到独立目录编译。单独构建项目和发布也保留独立路径。要验证冷构建与旧文件回退，可在仓库根用 PowerShell 7 运行 `./scripts/test-classic-host.ps1 -CacheRoot <新的绝对缓存目录>`。

三个官方 API 3 示例插件可单独发布打包：

```powershell
dotnet publish examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj -c Release -o ./pub-hello
dotnet publish examples/Mda.CustomStylePlugin/Mda.CustomStylePlugin.csproj -c Release -o ./pub-style
dotnet publish examples/Mda.ShowcasePlugin/Mda.ShowcasePlugin.csproj -c Release -o ./pub-showcase
```

只跑上面这些托管构建，就能编译全部 C# 项目并运行不依赖原生库与显卡的测试套件（例如 `Yukiori.Plugins.Tests`、`Yukiori.Formats.Tests`、`Yukiori.Application.Tests`）。如果要启动完整编辑器、跑刚柔体物理或测试 D3D12 渲染，请按下一节把原生组件准备好。

---

## 3. 本地测试与校验脚本

### 3.1 常规校验脚本

修改代码、界面文案或增删 `src/` / `tests/` 文件后，建议跑一遍仓库自带的几项检查：

```powershell
# 校验 zh-CN / en / ja 三语本地化键、占位符与 UI 引用是否完整一致
python scripts/check-localization.py

# 同步或校验 src/SOURCE_INDEX.json（-Check 为只读校验，不改写索引文件）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/update-source-index.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/update-source-index.ps1 -Check

# 校验 CI 测试矩阵是否覆盖解决方案内全部 <IsTestProject>true</IsTestProject> 项目
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check-ci-test-matrix.ps1

# 验证随附 3 套 API 3 官方画风插件在自包含发布目录中的装载情况
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify-bundled-plugins.ps1
```

### 3.2 测试并行与串行约定

`Mda.Integration.Tests` 和 `Mda.Plugins.E2E.Tests` 在加载测试程序集时就隔离编辑器数据。请通过 `scripts/dotnet.ps1` 运行，或在还原、编译和测试进程中设置相同的绝对路径 `ModernCacheRoot`。程序集须位于该目录的 `bin/<项目名>/` 下。若设置了 `MDA_WORKSPACE`，缓存还须位于其 `.dev-cache/` 内。缺值、路径不匹配或经过重解析点都会中止初始化。

每个工作进程将编辑器默认数据、默认输出和着色器缓存放在 `<ModernCacheRoot>/editor-tests/<进程号>-<随机值>/`。此约定仅适用于上述测试宿主。显式指定的测试输出、临时目录和其他工具仍需由调用方隔离。正常编辑器启动继续使用原有的个人目录与迁移规则。

- **非 GPU 单元测试（可多项目并行）**：不带 `Category=Gpu` 的测试（如 `Yukiori.Plugins.Tests`、`Yukiori.Application.Tests`、`Yukiori.ViewOutput.Tests` 以及 `Mda.Plugins.E2E.Tests` 的 `--filter "Category!=Gpu"`）支持多项目并行跑，能大幅缩短回归时间；PR CI 对 `Mda.Integration.Tests` 会额外跳过 `[Trait("Category", "SlowShaderCompile")]` 慢速着色器变体编译测试（`Category!=Gpu&Category!=SlowShaderCompile`）。
- **GPU 测试（必须静默串行）**：新增或修改任何涉及 D3D12 设备的测试都须标注 `[Trait("Category", "Gpu")]`（避免无显卡 CI 运行器报错）。注意 `Mda.Integration.Tests` 中部分 GPU 测试类未加入串行集合，本地直接跑 `Mda.Integration.Tests` 的 GPU 套件时须显式传 `-parallel none`（如 `Mda.Integration.Tests.exe -parallel none -trait "Category=Gpu"`），同时不要多个进程同时抢同一张显卡。若本机未配置可选厂商超分运行库（FSR／XeSS）或无 Windows 符号链接权限，对应已知基线项会在结果中单独报错，可与基线对比确认。

---

## 4. 编译原生组件与装配运行库

### 4.1 编译 Bullet 兼容物理库

新工程的 MMD BEPU 2.4.0 使用托管代码求解刚体、独立软体与双向耦合。只运行该物理路径时，可省略 `Yukiori.Physics.Bullet.dll`、`mmd_bullet.dll` 和 `mmd_bullet_soft.dll`。渲染与导出的原生依赖按下一节准备。

完整发行包和兼容回归测试仍装配 Bullet 兼容库。显式 Bullet、继承旧默认值的工程以及导入的原版 PMM 使用 Bullet；选择旧版 `Bepu` 时，独立软体也需要 Bullet 软体库。

两个 Bullet 原生库使用 [Zig](https://ziglang.org/download/) `0.16.0` 通过仓库内的 Python 脚本编译。调用时请显式传入 `--compiler` 指向本机 `zig.exe`（`--compiler` 专门接收 `zig.exe`，不要传成 `cl.exe` 或 `clang++.exe`）；输出路径与 `src/Yukiori.Physics.Bullet/Yukiori.Physics.Bullet.csproj` 默认查找路径一致，也可用 `-p:BulletNativeLibrary=...` 和 `-p:SoftBodyNativeLibrary=...` 在构建时覆盖：

```powershell
python scripts/build-bullet.py --compiler <path-to-zig>/zig.exe --output ../.dev-cache/bullet/rigid/mmd_bullet.dll
python scripts/build-bullet-soft.py --compiler <path-to-zig>/zig.exe --output ../.dev-cache/bullet/soft/mmd_bullet_soft.dll
```

两个脚本固定传入 `-target x86_64-windows-gnu -mcpu=baseline`，避免编译机开启高级指令集导致其他 CPU 加载报错 `0x8007045A`。DLL 生成后重新执行一次托管构建，项目会自动把它们复制到程序输出目录。

### 4.2 DXC、MikkTSpace、超分与传统引擎

本地一键准备测试所需的原生依赖（Bullet、MikkTSpace 与固定版本 DXC）可直接运行：

- `scripts/ci-native-deps.ps1`：一次编译 Bullet 刚体／软体、MikkTSpace（静态链接 CRT）并下载校验 DXC；
- `scripts/ci-windows-build.ps1`：构建包含原生物理库、DXC、固定版本 FFmpeg 与 .NET 自包含运行时的 Windows x64 发布目录；
- `scripts/ci-development-notices.ps1` 在上传 `MDA-modern-development-win-x64` 之前，从同次自包含发布目录的依赖图、NuGet 缓存及仓内清单单独导出声明。两处总声明的本地链接须按大小写可达。核对 `licenses/dotnet-runtime` 的运行时原文、`licenses/NuGet` 和 `licenses/NuGet-upstream`、DXC 清单与原件、各组件声明，按同次安装清单逐件比对。保留开发调试符号和原有声明位置，拒绝冲突，不带入安装回执及发行说明。可先在 PowerShell 7 下运行 `./scripts/test-development-notices.ps1` 检查复制及拒绝路径。开发附件不作为发布凭据。
- `scripts/ci-stage-upscalers.ps1` 与 `scripts/ci-stage-classic.ps1`：向发布目录装配 FSR／XeSS 超分组件与传统引擎组件（见 [Classic 原生目录](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/native/Mmd.Modern.D3D9.Compatibility) 和 [MikkTSpace 目录](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/native/Mmd.Modern.Mikktspace)）；
- `scripts/ci-package-installer.ps1`：先调用 `scripts/check-native-portability.py` 检查发布目录内所有原生库的依赖与 x86-64 基线指令集，通过后调用 Inno Setup 编译 `installer/MDA.iss` 生成 `MDA-<版本>-win-x64-setup.exe`。

---

## 5. GitHub Actions 自动构建与发版

仓库配有两个自动化工作流：

### 5.1 构建与测试（`.github/workflows/build.yml`）

在推送 `main`、提交 PR（纯 `docs/**` 和 `*.md` 改动除外）或手动触发时运行：

1. **文案与清单检查**（Linux）：运行 `scripts/check-localization.py` 检查三语文案键、占位符与界面引用一致，验证 `tools/*/manifest.json` 格式并扫描潜在凭据文本。
2. **编译与一致性校验**（Windows）：运行 `scripts/check-ci-test-matrix.ps1` 校验 CI 测试矩阵覆盖所有测试项目，执行只读的 `scripts/update-source-index.ps1 -Check` 验证 `src/SOURCE_INDEX.json` 无漂移，编译 Bullet 刚体／软体与 MikkTSpace，拉取 DXC，并按 `--locked-mode` 还原与编译整个 `Yukiori.slnx`。
3. **SDK 仓外契约验证**（Windows）：文案与清单检查通过后，与解决方案编译并行。此任务自行检验或编译 Bullet。NuGet 缓存未精确命中时，先运行 `dotnet restore Yukiori.slnx --locked-mode` 补齐离线包源。SDK 从当前检出和锁定包源构建，使用独立目录验证 CPU、Bepu、Bullet、插件、随包通知与模拟闭源游戏部署，无需下载 `build-output`。
4. **非 GPU 测试门禁**（Windows）：编译成功后运行九组必过测试。所有组排除 `Category=Gpu`，集成测试沿用 `Category!=SlowShaderCompile`。插件端到端测试仍按 Tier1 与其余用例分组。每个项目写入独立的 `项目名.矩阵序号.trx`。命令失败、缺少结果或实际执行数为零均阻止通过，失败时仍上传各组测试附件。

   `Mda.Integration.Tests` 保持 `FullyQualifiedName!~Editor` 的核心与渲染组。在 `FullyQualifiedName~Editor` 范围内，工程与窗口组匹配 `EditorProject`、`EditorStartup`、`EditorWindow`、`EditorOutline`、`EditorCharacterAsset` 中任一片段，其余组排除这五个片段。新增编辑器用例按相同规则自动归组。

   调整分组时，参考多轮 TRX 中各测试类的耗时和并发重叠，尽量整类移动。将准备、测试、上传时间分开，比较最晚完成时间和两组累计用时。同步更新工作流和 `scripts/check-ci-test-matrix.ps1`，逐项比对调整前后 TRX 的项目、同环境测试 ID、完整用例名（含参数）、次数、结果与跳过原因。
5. **Windows 构建包与安装验证**：完整打包双引擎、FFmpeg、DXC 和 FSR／XeSS 两种超分，校验原生库可移植性并编译 Inno Setup 安装包，随后通过 `scripts/ci-check-installer-associations.ps1` 实装验证安装向导与文件关联逻辑。
6. **手动发版与真机 GPU 验收**（可选）：手动触发时勾选 `publish_release` 可发布双引擎安装包；勾选 `run_gpu` 则在带 `gpu` 标签的自托管机器上执行真机渲染验收。

### 5.2 发布 GitHub Release（`.github/workflows/release.yml`）

支持推送 `v*` 标签自动触发或手动触发：云端完成双引擎与超分安装包编译及实装验证后，自动附带对应版本 FFmpeg 源码包、生成中英双语更新说明与 `SHA256SUMS.txt` 并发布到 GitHub Releases。

---

## 6. 开源许可与第三方声明

修改源码或分发构建产物前，请查阅仓库根目录下的许可与声明文件：

- [LICENSE](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSE)（原创代码与文档采用标准 MPL-2.0，不附 Exhibit B；历史已发布版本维持 AGPL-3.0-only）
- [LICENSING.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSING.md)（原创代码、文档与第三方组件的许可边界说明）
- [THIRD_PARTY_NOTICES.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/THIRD_PARTY_NOTICES.md)（第三方组件许可与声明）
