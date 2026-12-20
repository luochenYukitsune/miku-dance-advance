# 用本地 NuGet 包运行单角色示例

适用于 Windows x64、.NET SDK 10 与 Python 3.10+ 标准库。示例用内存生成的 PMX、VMD。默认只引用 `Yukiori.Application`，不启动编辑器、图形设备或物理求解器。所有包仅供本地验证；当前主线自有代码与文档采用标准 MPL-2.0（不附 Exhibit B；历史已发布版本维持 AGPL-3.0-only 不追溯，正式公开 Release 尚未放行），第三方组件保留各自原有条款。不要上传到包源或用作发行附件。

已有 kit 时，直接阅读随附的[单角色契约与快速入门](CONTRACT.md)。[最小 C# 示例](sample/Quickstart.cs)使用外部时钟读取根骨、显隐和材质表情。插件作者另见 [API 3 迁移与排错](../../docs/development/plugins/migration-and-troubleshooting.md)。

## 生成本地源

在源码根运行。预先按[构建说明](../../docs/development/build.md)准备便携 SDK，并让 `NUGET_PACKAGES` 指向含锁定版本原始 nupkg 的生产缓存，`ModernCacheRoot` 指向检出之外的工作目录。脚本只从这些原包建立离线源，使用现有项目和锁定还原，打包时核对 Release DLL。每轮使用新目录。

```powershell
$run = Join-Path $env:ModernCacheRoot ([guid]::NewGuid().ToString("N"))
$env:ModernCacheRoot = Join-Path $run "cache"
$kit = Join-Path $run "kit"
python -B -X utf8 -S scripts/sdk/pack.py $kit --packages $env:NUGET_PACKAGES
```

## 普通项目自动携带通知

在仓外普通 .NET 10 项目中以本地 `kit/feed` 为源还原 `Yukiori.Application`。还原后的 `obj/*.nuget.g.targets` 会导入本包和传递依赖的 `buildTransitive` 目标。正常构建和发布都会在输出目录的 `Licenses/Yukiori/` 放置[契约所列的通知](CONTRACT.md#离线通知与再分发准备)。无需运行下面的 Python 校验工具。

```powershell
dotnet build -c Release
dotnet publish -c Release
```

在两个输出目录中分别打开 `Licenses/Yukiori/THIRD_PARTY_NOTICES.md`。默认 CPU 组合（共 14 个文件；直接引用 Formats 时共 11 个文件）可直接打开根许可和许可说明、Saba、babylon-mmd 及 `third_party/nanoem-pmm/` 下的 3 份 PMM 声明文件（`LICENSE.MIT`、`LICENSE.md`、`LICENSE.MPL`）。选择 Bullet 后（共 20 个文件）还应能打开 `LICENSE.BulletCredits.txt` 与 `GIMPACT-LICENSE-ZLIB.TXT` 等附加署名。分发时请保留整个通知目录及其子目录。

## 运行 kit 自带的核验工具

可将新生成的 `kit` 整个移到无源码的工作目录。在该目录打开 PowerShell，确保能找到 Python 和 x64 的 `dotnet.exe`。下列命令只需要这个目录、工具链和系统运行环境。请使用可信的本地验证包，随包摘要只用于发现错件。

```powershell
$run = Join-Path (Resolve-Path ..) ([guid]::NewGuid().ToString("N"))
$env:ModernCacheRoot = Join-Path $run "cache"
python -B -X utf8 -S ./verify.py (Join-Path $run "check")
```

在 `check/build` 生成外部项目，每个项目从空缓存只向 `kit/feed` 还原。核对 `project.assets.json`、`.deps.json`、包及 DLL 摘要，并只读核对实际构建、`check/publish` 发布与部署目录中的通知，再用独立空缓存运行 `check/run` 中的部署副本。查看 `check/results.json` 的包、资产、加载版本、轨迹及预期拒绝，命令和进程输出见 `cache/consumer/*/commands.log`。任何意外结果都会非零退出。默认应得到 17 项行为和 9 项预期拒绝。

[CharacterHost.cs](sample/CharacterHost.cs) 示范每个实例保留自己的模型副本和源帧，借用输入流。先用 `PmxCharacterLoader.Load` 读入，再按源帧采样新控制器。两步都成功后才替换并释放原控制器。旧片在 4 帧结束时，源帧 5.5 切到新片应得到根骨 Y = 5.5。失败不改旧姿态。已发布快照在控制器释放后仍能首次读取顶点。示例按实例串行调用，不管理多人场景，也不在换片时迁移物理状态。

## 通知回归

开发者可从源码根针对刚生成的本地源运行下列检查。请使用新的工作和缓存目录。第二条在独立项目中验证默认、直接和多包引用、重复发布、缺件与内容冲突；若包源包含 Bullet，可在末尾追加 `--bullet`。测试仅对隔离副本注错。

```powershell
python -B -X utf8 -S scripts/sdk/test_notices.py
python -B -X utf8 -S scripts/sdk/test_delivery.py (Join-Path $kit "feed") (Join-Path $run "delivery")
```

## 兼容检查

[构建工作流](../../.github/workflows/build.yml)在独立的 `SDK 仓外契约验证` 并行作业中运行通知与发布溯源单测（`test_notices.py`、`test_pack_release.py`）并选跑 CPU、Bepu、Bullet 和 Plugin。生产者从锁定还原取得原始依赖，另外打包。消费项目在运行器临时目录创建，只读本地源。每个部署副本在独立进程启动，核对实际加载的映像。工作流不上传 kit，也不运行 Modern 硬件示例（正式公开 Release 与公开发包仍未放行）。

- P01–P09 检查流、时间、变形、失败与快照，H01–H06 检查宿主换片、重试和实例隔离。固定夹具摘要和手算预期保存在 [Cpu.cs](sample/Cpu.cs)。
- C01 用[手写的 1.0.0 基线](sample/ContractV1.cs)检查公共方法、属性读取、参数名和默认值。比如把 `Advance` 的 `applyImpulses` 默认值改为 `false`，旧调用仍可能编译，但 C01 必须失败。禁止从待验 DLL 自动刷新预期。C02 实际运行入门示例。
- 两种刚体后端均验证活动对象别名拒绝、候选失败释放与继续推进。提交前首因和提交后退役多错另由 [Application 测试](../../tests/Yukiori.Application.Tests/ControllerRigidBackendIdentityTests.cs)做故障注入。

## 选跑

在打包命令末尾追加所需参数，在消费命令末尾追加 `--also` 和相应名称，例如 `--also Bepu Bullet Plugin Modern`。CPU 始终先跑。仅显式选择 Modern 才使用 GPU，请串行运行。

| 打包参数 | 消费名称 | 验证的入口和范围 |
|---|---|---|
| `--bepu` | Bepu | 直接构造 Bepu 后端，两实例反向重力，逐步检查刚体、骨骼、复位和释放 |
| `--bullet <mmd_bullet.dll>` | Bullet | 使用[本地编译](../../docs/development/build.md)的 x64 刚体桥，独立于 Bepu 和软体桥 |
| `--plugin` | Plugin | 分别只用 Contracts 编译 Hello 和第三方 [Notes](sample/NotesPlugin.cs)，宿主引用 Plugins，验证发现、拒载旧清单、执行、停用与释放 |
| `--dxc <解压根目录>` | Modern | 按仓内 DXC 清单核对二进制与声明。用 D3D12 硬件会话对角色三角形离屏取两帧，检查运动前后的中心像素和背景，首帧保存为 65×65 RGBA8 |

关物理仍需 `Yukiori.Physics` 契约。宿主在调用示例之前检查部署清单，缺 DLL、原生文件或字节不匹配时输出 `REJECT` 和文件名并退出 20。缺传递包在还原阶段按包名报告 NU1101。检查只覆盖本示例的独立部署，不提供任意宿主进程的冲突处理。Notes 在独立测试进程内验证释放后的回收，实际宿主不能依赖即时回收。实验不覆盖软体 SDK、MatCap、超分组件、安装或正式发布。
