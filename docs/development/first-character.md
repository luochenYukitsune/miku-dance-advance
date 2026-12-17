---
title: 用 Yukiori 接入第一个角色
---

# 用 Yukiori 接入第一个角色：跑通本地示例并集成到你的 .NET 10 程序

这篇指南面向想在**自己的 Windows x64 `.NET 10` 程序**里直接驱动 MMD（PMX/VMD）角色的开发者。

先理清定位与两种驱动方式的关系：

- **Yukiori（雪织，`Yukiori.*`）** 是面向虚拟角色与场景的通用技术底座（C# / .NET 10，首批面向 Windows x64），支持**时间轴驱动**与**运行时驱动**，两者共用同一套底层角色求值、动画、物理、渲染与资产实现（与 `Mda.*` 同在全仓解决方案 `Yukiori.slnx` 中）。
- **时间轴驱动 → MDA 编辑器（`Mda.*` / `Mda.App.exe`）** 是基于雪织的首个落地产品：创作宿主按目标帧/时刻求值并处理拖动、回跳与有历史依据的恢复（普通定位不保证还原物理历史），由 MDA 负责桌面界面、工程读写、轨道编辑、撤销恢复、多灯与导出调度。
- **运行时驱动（本指南面向的实时宿主）**：由你的实时程序自管主循环、外部时钟、输入与事件，按时间增量连续推进角色并读出骨骼世界矩阵、显隐和表情几何——**完全不需要启动 MDA 编辑器，也不需要建立编辑器时间轴或工程文件**。

> **先说清楚当前状态（别跑偏）**：Yukiori 单角色 SDK（本地 `1.0.0` 契约）目前由当前源码在本地打包生成，**仅供本地验证与集成测试，尚未发布到公共 NuGet 包源，也禁止把本地包上传包源或直接当发行附件分发**。如果你的目标是给 MDA 编辑器写扩展，请看[插件开发总览（API 3）](plugins.md)；如果你只是想自己做 MMD 视频，去[做出第一段动画](../guide/first-animation.md)。

---

## 准备工作

开始前，本机需要：

- **Windows x64**
- **x64 `.NET SDK 10`**（在源码仓库根打包时，沿用 [global.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/global.json) 指定的 `.NET SDK 10.0.102`，`rollForward: latestPatch` 允许自动前滚至同特性带的更新补丁）
- **Python 3.10+**（只用标准库，不需要额外 `pip` 装依赖）
- 已经在仓库根按[从源码构建](build.md)执行过锁定还原（`./scripts/dotnet.ps1 -DotNetArguments @('restore','Yukiori.slnx','--locked-mode')`）。默认情况下，`scripts/dotnet.ps1` 会把原始 `.nupkg` 包缓存放在仓库上一级的 `../.dev-cache/modern-dotnet/packages`（如果你执行时自定义过 `ModernCacheRoot`，则位于 `<ModernCacheRoot>/packages`）。

---

## 第一步：从源码生成本地单角色 SDK（kit）

在 MDA 源码仓库根目录打开 PowerShell，直接复制执行下面这段命令：

```powershell
$workBase = Join-Path (Resolve-Path ..) ".dev-cache/sdk-runs"
$packages = Join-Path (Resolve-Path ..) ".dev-cache/modern-dotnet/packages"
$run = Join-Path $workBase ([guid]::NewGuid().ToString("N"))
$kit = Join-Path $run "kit"
$env:ModernCacheRoot = Join-Path $run "pack-cache"
python -B -X utf8 -S scripts/sdk/pack.py $kit --packages $packages
```

- 如果你在执行 `scripts/dotnet.ps1` 时自定义过 `ModernCacheRoot`，把上面的 `$packages` 改成对应的 `<ModernCacheRoot>\packages`。
- `$workBase` 必须位于仓库检出之外，且其任意上层目录不含 `Directory.Build.*`、`Directory.Packages.props` 或 `global.json`。每轮运行都会在 `$workBase` 下自动建一个全新目录，重复执行（例如补加 `--bepu` 重打）不会相互覆盖或嵌套。

脚本只从锁定还原得到的原始包和当前 Release DLL 装配一个干净的离线 `kit` 目录，里面带齐了：`feed/`（本地离线 NuGet 源）、`verify.py`（仓外核验脚本）、`CONTRACT.md`（本地 `1.0.0` 契约全文）和 `sample/`（参考样例源码）。

---

## 第二步：在同一终端跑通自带的本地核验示例

不需要切换目录，紧接着在**同一个 PowerShell 终端**里直接粘贴下面这段命令（复用了上一步的 `$workBase` 和 `$kit`）：

```powershell
$verifyRun = Join-Path $workBase ([guid]::NewGuid().ToString("N"))
$env:ModernCacheRoot = Join-Path $verifyRun "cache"
python -B -X utf8 -S (Join-Path $kit "verify.py") (Join-Path $verifyRun "check")
```

> 如果你把整个 `kit` 目录拷到无源码的独立目录单独运行，在该目录打开 PowerShell，先设 `$kit = "."`、`$workBase = Resolve-Path ..`（保证上层不含仓库配置文件），再执行上面三行即可。

这个默认验证完全使用内存夹具运行，**不启动编辑器，也不需要显卡或外部 PMX/VMD 素材**。跑通后会输出：

```text
Cpu 17 behavior, 9 expected rejections
```

接着重点看这三份生成出来的产物，能帮你省掉后面自己摸索的大半时间：

1. **`check/results.json`**：记录实际还原的包、加载版本、每项行为轨迹与预期拒绝（完整命令和输出日志在 `cache/consumer/*/commands.log`）。
2. **`check/build/Cpu/Cpu.csproj`**：一份现成的最小项目文件模板——演示如何在 `net10.0`、`win-x64` 项目里**只直接引用 `Yukiori.Application` 精确版本 `[1.0.0]`**（保留全部传递依赖，即使关闭物理求解也需要 `Yukiori.Physics` 契约）。注意 `.csproj` 内不包含还原源配置。
3. **`cache/consumer/Cpu/offline.config`**：纯离线 NuGet 配置模板——用 `<packageSources><clear/>` 只指向本地 `kit/feed`，并用 `<fallbackPackageFolders><clear/>` 清空本机回退目录（核验脚本在 `dotnet restore` 时通过 `--configfile` 和 `--source` 传入）。

### 按需加测可选后端（选跑）

如果在第一步打包时在 `pack.py` 末尾追加了对应选件，就可以在第二步 `verify.py` 末尾追加选跑参数。**同时验证多项时只能写一次 `--also`**，后面用空格列出多个消费名称（例如 `--also Bepu Bullet`；重复写多个 `--also` 会让后者静默覆盖前者）：

| `pack.py` 打包参数 | 消费名称（接在单个 `--also` 后） | 验证范围与前提 |
|---|---|---|
| `--bepu` | `Bepu` | 托管 Bepu 独立刚体后端（双实例反向重力、骨骼、复位与释放） |
| `--bullet <mmd_bullet.dll>` | `Bullet` | 按[从源码构建](build.md)本地编译的 x64 `mmd_bullet.dll` 刚体桥（独立于 Bepu 与软体桥） |
| `--plugin` | `Plugin` | 宿主引用 `Yukiori.Plugins`，与现有 Hello 示例共享唯一 `Yukiori.Plugins.Contracts` 契约 |
| `--dxc <解压根目录>` | `Modern` | **实验性**：需要 DXC 与 D3D12 硬件，须串行运行；对角色三角形离屏采 65×65 RGBA8 |

---

## 第三步：把角色接入你自己的 .NET 10 程序

核验跑通后，就能把这套本地源接到你自己的应用里了。

### 1. 配好 `.csproj` 与纯离线 `NuGet.Config`

在你自己的 `net10.0`、`win-x64` 项目里：

- 对照上面的 `cache/consumer/Cpu/offline.config`，在项目目录放一份 `NuGet.Config`，在 `<packageSources>` 里先写 `<clear/>` 再指向本地 `kit/feed`，并在 `<fallbackPackageFolders>` 里同样加上 `<clear/>`，避免还原时意外连网或混入本机回退包；
- 直接添加精确版本的 `PackageReference`：`Yukiori.Application` 版本 `[1.0.0]`（如需独立刚体，另按需加 `Yukiori.Physics.Bepu` `[1.0.0]` 或 `Yukiori.Physics.Bullet` `[1.0.0]`，前提是打包 `kit` 时带了对应选件）；
- **保留所有传递依赖**（包含关闭物理时也会用到的 `Yukiori.Physics`），并且**不要禁用 NuGet 的 `buildTransitive` 导入**（它负责在构建和发布时自动带出离线许可通知）；
- 如果你之前用**相同版本号**的旧本地包试过，重新还原前请清掉对应包缓存，免得 NuGet 沿用旧缓存。

### 2. 用 24 行完整代码加载角色、推进时钟并读姿态

下面这段代码直接保留仓库里 [Quickstart.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Quickstart.cs) 的完整类声明与 `ReadPose` 方法名，可以直接复制进独立 `.cs` 文件编译。它演示宿主借出 PMX 和 VMD 两个流，用 60 Hz 外部时钟推进一步，再读出根骨位移、显隐状态和材质纹理表情因子：

```csharp
using System.IO;
using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;

namespace CpuSample;

internal static class Quickstart
{
    // F.pmx 和 A.vmd 有一根骨、一个材质。宿主借出流，按自己的时钟推进一次。
    public static (Vector3 Root, bool Visible, float Tint) ReadPose(Stream pmx, Stream vmd)
    {
        using var actor = PmxCharacterLoader.Load(pmx, vmd);
        const double start = 1;
        actor.SampleAt(start);

        const double seconds = 1d / 60;
        double target = start + seconds * FramePlaybackClock.FramesPerSecond; // VMD 每秒 30 帧
        actor.Advance(target, seconds, applyImpulses: false);
        var root = actor.BoneWorldMatrices[0].Translation;
        var tint = actor.MorphChannels.TextureFactors[0].Diffuse.Add.X;
        return (root, actor.IsVisible, tint);
    }
}
```

- **怎么在自己的程序里调用**：按你项目的命名空间和可见性需要微调 `namespace` 或把 `internal` 改为 `public`，然后在宿主代码里用 `using var pmx = File.OpenRead(pmxPath); using var vmd = File.OpenRead(vmdPath);` 打开两个流传入 `Quickstart.ReadPose(pmx, vmd)` 即可。
- **内存夹具预期结果**（对应核验里的 `C02 quickstart`）：传入样例内存夹具 `F.pmx` 和动作 `A.vmd`、以 60 Hz 从第 `1` 帧推进一步到第 `1.5` 帧时，返回期望值为 `Root = (3, 0, 0)`、`Visible = false`（模型在 `[1, 3)` 区间隐藏）、`Tint = 0.625f`（漫反射纹理加数 X）。

把这几行拆开看，接自己模型时先记住三个基本习惯：

1. **流归调用方关，控制器留到角色退场再释放**
   - `ReadPose` 里用 `using var actor` 是为了把释放演示完整；真实程序里应把 `CharacterAnimationController` 留成角色对象的成员，直到角色退场时再 `Dispose()`。
   - `PmxCharacterLoader.Load(pmx, vmd)` 从当前流位置先读 PMX 再读 VMD，默认按 ANSI 代码页 `932` 解码，**不打开外部纹理文件**；返回后即可关流。无动作时可省略 `vmd`（或传合法的无键 VMD），此时 `DurationFrames` 为 `0`。
   - 不可定位（non-seekable）的 PMX 流需要可写临时目录；面对外部不可信输入，请通过 `pmxOptions.MaxInputBytes` 设一个合理的正字节上限（默认 10 GiB）。
2. **多角色各管各的，单实例串行调用**
   - 一个控制器只持有一个角色。你可以同时创建多个实例交错驱动，但**同一个控制器实例必须串行访问**，不要多线程并发调它。
3. **读出来的坐标系和索引怎么用**
   - `BoneWorldMatrices` 按 PMX 的骨骼顺序给出**角色局部空间**里的世界矩阵（沿用模型单位与轴向，Y 向上，`System.Numerics` 行向量，平移读 `.Translation`）。把角色摆进你的大场景时，由宿主再乘自己的场景变换矩阵。
   - 接入你自己的真实 PMX 时，先核对骨骼和材质数量，按你自己的索引映射去读，不要照搬示例里的 `[0]`。
   - 材质纹理表情看 `MorphChannels.TextureFactors`，顶点变形看 `CurrentSample.Surface.Snapshot`，轮廓看 `CurrentSample.Outline`。注意它们是**求值后的渲染结果**，不是按名字查原始表情权重；首次采样成功之前读 `CurrentSample` 会抛 `InvalidOperationException`。
   - 已发布出来的只读快照（骨骼、通道、表面、轮廓）在后续采样、换片甚至释放控制器后依然有效；但顶点可能在你首次读取快照时延迟求值，不要修改底层数据，也不要假设延迟读取可并发。

### 3. 在真实主循环里推进、暂停、换动作与接刚体

真正写宿主循环时，建议对着 [CharacterHost.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/CharacterHost.cs)、[Physics.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Physics.cs) 和 [CONTRACT.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/CONTRACT.md) 来组织：

- **正常播放**：宿主自己保存未钳位的源帧 `sourceFrame`，每帧按 `target = sourceFrame + elapsedSeconds * FramePlaybackClock.FramesPerSecond` 算目标帧，调用 `Advance(target, elapsedSeconds)`（秒数须有限且在 `0` 到 `86400` 之间；默认会施加冲量，示例显式写 `applyImpulses: false`）。只有调用成功之后，再把宿主时钟提交成 `target`。
- **暂停与片尾**：暂停时直接读 `CurrentSample`，不要重复调 `Advance`。播放超过 `DurationFrames` 后，动画局部帧会自动钳在片尾，但宿主继续保留自己的源帧；如果开了刚体，继续传正秒数仍能让刚体自然摆动。
- **跳帧与倒播**：用 `SampleAt(frame)`（支持小数绝对帧，范围 `0` 到 `uint.MaxValue`），它会重建该帧的物理起点。开启刚体时不能用 `Advance` 倒播，回跳一律走绝对定位；想强制归零复位可调 `ResetPhysics(0)`（整数帧）。
- **中途切换另一段 VMD（先准备，后切换）**：在宿主里保留一份 PMX 字节副本和当前 `sourceFrame`。切动作时，先用同一个 PMX 和新 VMD 调 `PmxCharacterLoader.Load`，再在当前 `sourceFrame` 上 `SampleAt` 成功，最后才替换引用并释放旧控制器。万一新 VMD 损坏，释放新候选即可，屏幕上的老角色纹丝不动。注意换动作不会迁移旧物理历史；另外 `SampleAt` 上限是 `uint.MaxValue`，宿主源帧别越界。
- **按需挂接独立刚体（Bepu 或 Bullet，完整示例见 [Physics.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Physics.cs)）**：
  - 先检查 `actor.SupportsPhysics`，确认支持后按所引用的可选包构造一个**全新后端实例**，再调用 `actor.EnablePhysicsAt(backend, frame)`：
    - **Bepu 托管后端**：引用 `Yukiori.Physics.Bepu` `[1.0.0]`（由 `pack.py --bepu` 打包），构造 `new Yukiori.Physics.Bepu.MmdBepuPhysicsBackend(gravity, groundY: null)`；
    - **Bullet 兼容后端**：引用 `Yukiori.Physics.Bullet` `[1.0.0]`（由 `pack.py --bullet <mmd_bullet.dll>` 打包），构造 `new Yukiori.Physics.Bullet.BulletCharacterPhysicsBackend(gravity, groundY: null)`。
  - 运行中用 `PhysicsEnabled`、`PhysicsFaulted` 观察状态，用 `DisablePhysics()` 脱离。
  - **严格所有权规则**：每个控制器独占一个后端，**绝不能跨实例共享，也不能把当前正绑着的后端再次传入**。一旦把全新后端传给有效控制器，哪怕初始化报错，清理责任也已移交给控制器，调用方不要自己二次 `Dispose()` 该后端；如果运行中 `PhysicsFaulted` 变为 `true`，就连零秒推进也要先等一次 `SampleAt` 或 `ResetPhysics(0)` 成功后再试。
  - **收尾顺序**：先停掉推进与读回、释放宿主渲染会话，最后再 `Dispose()` 控制器。
- **按异常类型分清锅在谁身上**：
  - `PmxFormatException` / `VmdFormatException`：输入文件损坏（可查 `Field`、`Offset`；零字节 VMD 属于损坏输入）；
  - `NotSupportedException`：非空 VMD 里没有任何可用的角色轨道；
  - `ArgumentOutOfRangeException`：非法帧数或秒数；
  - `ObjectDisposedException`：控制器已释放后继续采样。

---

## 第四步：确认构建输出自动带出了离线许可通知

在普通 `.NET 10` 项目中引用本地 Yukiori 包（且保留了 `buildTransitive` 导入）后，执行常规构建或发布：

```powershell
dotnet build -c Release
dotnet publish -c Release
```

无需运行 Python 脚本或手工拷贝，两个输出目录下都会自动生成一个 **`Licenses/Yukiori/`** 文件夹，里面带齐了：

- 包内原文的 `LICENSE`、`LICENSING.md` 与 `THIRD_PARTY_NOTICES.md`（不碰你项目自己的根许可）；
- 按你实际引用组件自动汇入的第三方声明（例如默认 CPU 组合共 `14` 个文件，直接引用 Formats 时共 `11` 个文件；含 Bullet 的 CPU 组合共 `20` 个文件，额外带出 `LICENSE.Bullet.txt`、`LICENSE.BulletCredits.txt`、`LICENSE.Nanoem.txt`、`GIMPACT-LICENSE-ZLIB.TXT` 及 `src/Yukiori.Physics.Bullet/` 下对应原件；总声明里的 `3` 份 PMM 链接指向 `third_party/nanoem-pmm/` 子目录下的 `LICENSE.MIT`、`LICENSE.md` 与 `LICENSE.MPL`，分发时须保留相对目录结构）。

几点务必留意：

- **切换组件组合或版本时换一个空输出目录**：构建任务不会帮你清理旧输出目录里残留的通知或无关宿主文件；如果缺件、摘要不符或同路径内容冲突，构建会直接失败，不要拿失败目录交付。
- **自动带出通知 ≠ 取得发行授权**：当前主线原创代码与文档采用标准 **MPL-2.0**（不附 Exhibit B；历史已发布版本维持 `AGPL-3.0-only` 不追溯，正式公开 Release 尚未放行），第三方组件各自保留原有条款；带出通知不替代对应源码交付义务，且当前本地验证包**禁止公开再分发**。

---

## 第五步：契约支持范围与实验限制一览

动工前建议核对一遍这张边界表，别把内部实现或实验样例当成稳定 API 来依赖：

| 层次 | 包含什么 | 兼容性与说明 |
|---|---|---|
| **支持 · 单角色直调** | `Yukiori.Application.PmxCharacterLoader.Load` 流入口，以及 `CharacterAnimationController` 在 [CONTRACT.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/CONTRACT.md) 中列出的成员 | 本地 `1.0.0` 基线；升级时需整套替换包并在干净目录重新编译验证 |
| **支持 · 可选独立刚体** | 刚体接管、禁用、失败恢复与释放（`Yukiori.Physics.Bepu` 或 `Yukiori.Physics.Bullet`） | 每个实例独占一个全新后端，禁止共享；不承诺跨后端逐位一致 |
| **仅限样例代码** | `CharacterHost` 的 `Pose` / `Switch` / 源帧缓存策略、内存夹具生成、部署摘要检查与插件演示宿主 | 供你抄思路或改写进自己宿主，不属于 NuGet 契约 API |
| **实验 / 不在兼容范围** | D3D12 硬件离屏采集示例（`Modern.cs`）、程序化构造模型、软体与刚柔双向耦合 SDK、共享世界多人物理、特殊绑定、未列明的其他公开类型 | 随时可能变动，不纳入单角色 `1.0.0` 契约承诺 |
| **尚未验证的宿主场景** | Native AOT、裁剪（trimming）、原生常驻宿主跨线程回调与动态加载；可收集插件加载上下文的即时 GC 回收与崩溃隔离 | 如需硬隔离，请自行验证独立进程与进程间通信边界 |
| **内部实现** | MDA 编辑器服务、场景调度、求解器内部绑定/缓存、渲染管线内部对象、打包与验证脚本 | 不作为角色 API；扩展 MDA 编辑器请走 [Plugin API 3](plugins.md) |

---

## 进一步阅读

- **单角色完整契约原文**：[scripts/sdk/CONTRACT.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/CONTRACT.md)
- **打包、核验与选跑详细参数**：[scripts/sdk/README.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/README.md)
- **参考示例源码**：[Quickstart.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Quickstart.cs) ｜ [CharacterHost.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/CharacterHost.cs) ｜ [Physics.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Physics.cs)
- **相关站内文档**：[从源码构建](build.md) ｜ [插件开发总览（API 3）](plugins.md) ｜ [从 API 1、2 迁移与排错](plugins/migration-and-troubleshooting.md)
