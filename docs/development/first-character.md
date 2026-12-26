---
title: 用 Yukiori 接入第一个角色
---

<a id="用-yukiori-接入第一个角色跑通本地示例并集成到你的-net-10-程序"></a>

# 用 Yukiori 接入第一个角色

在仓库外编译一个 .NET 10 控制台程序 `Reader`。它读入自制的 PMX 模型和 VMD 动作，把角色从第 1 帧推进到第 1.5 帧，输出根骨位置、显隐和材质变化。全程使用 CPU，无需启动编辑器或另找素材。

这条路线用[主线源码](https://github.com/luochenYukitsune/miku-dance-advance/tree/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8)生成本地单角色 SDK。`v0.7.1-dev` 安装版没有这个 SDK，公共 NuGet 也没有对应的包。要做动画请看[第一段动画](../guide/first-animation.md)，给 MDA 加功能请看[插件开发](plugins.md)。

<a id="准备工作"></a>

## 准备环境

在 Windows x64 确认 `dotnet` 和 `python` 可用。需要 .NET SDK 10.0.102（[global.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/global.json) 允许同一特性带的新补丁）和 Python 3.10 以上。首次还原需要可用的包源。

将源码放在上级也可写的目录，在含 `Yukiori.slnx` 的仓库根目录打开新的 PowerShell。下面四步用同一个终端，逐块执行。任何一步失败都先停下来，保留原输出。从第一步重新开始时另开终端，避免沿用打包时改过的缓存位置。

## 1. 还原并找到原始 NuGet 包

```powershell
$ErrorActionPreference = 'Stop'
./scripts/dotnet.ps1 -DotNetArguments @('restore','Yukiori.slnx','--locked-mode')
if ($LASTEXITCODE -ne 0) { throw "锁定还原失败，退出码 $LASTEXITCODE" }

$packages = if ($env:ModernCacheRoot) {
    Join-Path $env:ModernCacheRoot "packages"
} else {
    Join-Path (Resolve-Path ..).Path ".dev-cache/modern-dotnet/packages"
}
$packages
```

记住 `$packages`。还原可能使用了回退目录，即使成功也不保证当前缓存包含原始包。如使用回退目录，先把 `$packages` 指向实际保存整套锁定 `.nupkg` 的目录，再检查一件默认示例需要的包。

```powershell
if (-not (Test-Path -LiteralPath (Join-Path $packages 'sharpziplib/1.4.2/sharpziplib.1.4.2.nupkg') -PathType Leaf)) {
    throw '请核对锁定还原使用的原始包目录'
}
```

没有原包就按[构建指南](build.md)检查来源和还原结果，保留原缓存。此项通过只说明找到了 SharpZipLib，其他选件仍需各自的依赖。

<a id="第一步从源码生成本地单角色-sdkkit"></a>

## 2. 从源码生成本地 SDK

在同一目录执行。`$packages` 始终保留第一步的值，不能换成下面的 `pack-cache` 或生成的 `kit/feed`。

```powershell
$workBase = Join-Path (Resolve-Path ..).Path ".dev-cache/sdk-runs"
$run = Join-Path $workBase ([guid]::NewGuid().ToString("N"))
$kit = Join-Path $run "kit"
$env:ModernCacheRoot = Join-Path $run "pack-cache"
python -B -X utf8 -S scripts/sdk/pack.py $kit --packages $packages
if ($LASTEXITCODE -ne 0) { throw "pack.py 失败，退出码 $LASTEXITCODE" }
```

在 `$kit` 中确认有本地包源 `feed/`、`verify.py`、`CONTRACT.md` 和 `sample/Fixtures.cs`。若缺包或编译失败，修好依赖后重跑本段，新的 `$run` 不会覆盖上次结果。

<a id="第二步在同一终端跑通自带的本地核验示例"></a>

## 3. 在仓库外验证本地包

仍在仓库根目录调用脚本。它在新的目录里仅用本地包源还原，使用内存中的样例数据检查行为和预期拒绝。

```powershell
$verifyRun = Join-Path $workBase ([guid]::NewGuid().ToString("N"))
$env:ModernCacheRoot = Join-Path $verifyRun "cache"
python -B -X utf8 -S (Join-Path $kit "verify.py") (Join-Path $verifyRun "check")
if ($LASTEXITCODE -ne 0) { throw "verify.py 失败，退出码 $LASTEXITCODE" }
```

检查退出码为 0，终端应出现下面这行。9 个拒绝都是专门构造的无效输入。

```text
Cpu 17 behavior, 9 expected rejections
```

在 `$verifyRun` 下查看 `check/results.json` 和 `cache/consumer/Cpu/commands.log`。核验失败时保留它们，修正后从本步重试。若把完整 `kit` 搬到了另一位置，重新设置 `$kit` 和可写的 `$workBase` 两个绝对路径再执行本步，避免使用旧的离线源路径。

<a id="第三步把角色接入你自己的-net-10-程序"></a>

## 4. 编译自己的 Reader

<a id="1-配好-csproj-与纯离线-nugetconfig"></a>

### 用刚验证过的项目和包源

在 `check` 旁新建 `Reader`，复制示例项目、离线源配置和生成测试素材的代码。若已有同名目录，本段会停止。

```powershell
$ErrorActionPreference = 'Stop'
$reader = Join-Path $verifyRun 'Reader'
if (Test-Path -LiteralPath $reader) { throw 'Reader already exists. Start a fresh verification run.' }
New-Item -ItemType Directory -Path $reader -ErrorAction Stop | Out-Null
[IO.File]::Copy((Join-Path $verifyRun 'check/build/Cpu/Cpu.csproj'), (Join-Path $reader 'Reader.csproj'), $false)
[IO.File]::Copy((Join-Path $verifyRun 'cache/consumer/Cpu/offline.config'), (Join-Path $reader 'NuGet.Config'), $false)
[IO.File]::Copy((Join-Path $kit 'sample/Fixtures.cs'), (Join-Path $reader 'Fixtures.cs'), $false)
Get-Content -Encoding UTF8 -LiteralPath (Join-Path $reader 'NuGet.Config')
```

核对打印出的 `NuGet.Config` 只指向本次 `$kit/feed`，并清空回退源。`Reader.csproj` 面向 `net10.0`、`win-x64`，启用隐式 using，直接引用 `Yukiori.Application` 的精确版本 `[1.0.0]`。保留传递依赖和 `buildTransitive` 导入，即使关闭求解也需要 `Yukiori.Physics`。

<a id="2-用-24-行完整代码加载角色推进时钟并读姿态"></a>

### 写两个源文件

在 `$reader` 中新建 UTF-8 的 `Quickstart.cs`。以下摘自[仓库示例](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Quickstart.cs)。它只借用输入流，调用方仍负责关闭它们。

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

另存一份 UTF-8 的 `Program.cs`，与上面的文件放在同一目录。它把自制的模型和动作写到新文件，再检查姿态。

```csharp
using CpuSample;
using System.Numerics;
using System.Security.Cryptography;
foreach(var pair in new[] {("F.pmx",Fixtures.Pmx()),("A.vmd",Fixtures.A())}){
    using var output=new FileStream(pair.Item1,FileMode.CreateNew);
    output.Write(pair.Item2);
    Console.WriteLine($"{pair.Item1} {Convert.ToHexString(SHA256.HashData(pair.Item2))}");
}
using var pmx=File.OpenRead("F.pmx");
using var vmd=File.OpenRead("A.vmd");
var pose=Quickstart.ReadPose(pmx,vmd);
Console.WriteLine($"{pose} streams={pmx.CanRead}/{vmd.CanRead}");
if(pose!=(new Vector3(3,0,0),false,.625f) || !pmx.CanRead || !vmd.CanRead)throw new Exception("pose");
```

回到刚才的 PowerShell，用独立的 `reader-packages` 缓存还原，编译、发布并运行。

```powershell
Push-Location -LiteralPath $reader -ErrorAction Stop
try {
    dotnet restore ./Reader.csproj --configfile ./NuGet.Config --source (Join-Path $kit "feed") --packages (Join-Path $verifyRun "reader-packages") -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore 失败，退出码 $LASTEXITCODE" }

    dotnet build ./Reader.csproj -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败，退出码 $LASTEXITCODE" }

    dotnet publish ./Reader.csproj -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败，退出码 $LASTEXITCODE" }

    dotnet ./bin/Release/net10.0/win-x64/publish/Reader.dll
    if ($LASTEXITCODE -ne 0) { throw "Reader.dll 运行失败，退出码 $LASTEXITCODE" }
}
finally {
    Pop-Location
}
```

四条命令都应成功。`Reader` 里会出现 `F.pmx` 与 `A.vmd`，终端先打印两个文件的 SHA-256，再显示以下结果。

- 根骨平移为 `(3, 0, 0)`。此时在样例的隐藏区间 `[1, 3)` 内，因此 `Visible` 是 `False`。
- 漫反射纹理加数的 X 分量为 `0.625`。末尾 `streams=True/True` 表示调用返回后两个流仍可读。
- 在 `bin/Release/net10.0/win-x64/` 及其 `publish/` 下，各有一份 `Licenses/Yukiori/`。本例每份 14 件，按相对路径核对相应文件。

**重试时从第 3 步开始。** `FileMode.CreateNew` 会拒绝覆盖模型或动作。换整套 `$verifyRun`，连同 Reader、包缓存和生成的文件一起隔离。

<a id="3-在真实主循环里推进暂停换动作与接刚体"></a>

## 驱动原理与宿主职责

### 时间轴宿主（MDA）与实时宿主如何分工

Yukiori（`Yukiori.*`，C# / `.NET 10`，首批面向 Windows x64）是底层角色求值、动画、物理、渲染与资产底座，与 `Mda.*` 同在 `Yukiori.slnx` 中，同时支持两类宿主：

| 宿主类型 | 典型代表 | 驱动方式 | 职责归属 |
|---|---|---|---|
| **时间轴宿主** | MDA 编辑器（`Mda.*` / `Mda.App.exe`） | 按目标帧或时刻求值，处理拖动、回跳与有历史依据的恢复（普通定位不保证还原物理历史） | 由 MDA 负责桌面界面、工程读写、轨道编辑、撤销恢复、多灯与导出调度 |
| **实时宿主** | 你的 `.NET 10` 程序（本页目标） | 宿主自管主循环、外部时钟、输入与事件，按时间增量连续推进角色并读出骨骼、显隐与表情几何 | 由你的程序负责时钟推进、状态提交、场景变换与生命周期；无需启动 MDA 编辑器，也无需建立时间轴或工程文件 |

### 推进、定位、暂停与片尾

对照 [CONTRACT.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/CONTRACT.md) 与 [CharacterHost.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/CharacterHost.cs) 组织主循环：

- **未钳位源帧与连续推进**：宿主自己保存未钳位的 `sourceFrame`。每帧按 `target = sourceFrame + elapsedSeconds * FramePlaybackClock.FramesPerSecond`（VMD 每秒 `30` 帧）计算目标帧，调用 `Advance(target, elapsedSeconds)`。`target` 须为有限非负数，`elapsedSeconds` 须有限且在 `0` 到 `86400` 之间。`Advance` 默认施加冲量（`Quickstart.cs` 显式传 `applyImpulses: false`）。**只在 `Advance` 成功后才把宿主时钟提交为 `target`**。
- **绝对定位与复位**：跳帧或倒播使用 `SampleAt(frame)`（支持小数绝对帧，范围 `0` 到 `uint.MaxValue`），它会重建该帧的物理起点，相同的复位姿态可复用；强制从零复位可调用 `ResetPhysics(0)`（整数帧）。两者默认启用 IK 与表情。开启刚体时不能用 `Advance` 倒播，回跳一律走绝对定位。
- **暂停与片尾**：暂停时直接读取 `CurrentSample`，不要重复调用 `Advance`。当播放超过 `DurationFrames` 后，动画局部帧会自动钳在片尾，但宿主继续保留自己的未钳位 `sourceFrame`；若开启刚体，继续传入正秒数仍可让刚体自然摆动。模型隐藏时 `IsVisible` 为 `false`，求值仍可继续。

### 中途切换另一段 VMD（先准备，后切换）

在宿主中保留一份原始 PMX 字节副本与当前未钳位 `sourceFrame`。需要换动作时：

1. 用同一份 PMX 副本与新 VMD 调用 `PmxCharacterLoader.Load` 创建候选控制器；
2. 用当前未钳位 `sourceFrame` 在候选控制器上调用 `SampleAt`（确保 `sourceFrame` 不超过 `uint.MaxValue`）。例如片 A 在第 `4` 帧结束、当前未钳位源帧为 `5.5` 时，切换到片 B 后按 `5.5` 采样即可得到对应新片该源帧的姿态（样例中片 B 此时根骨 `Y = 5.5`）；
3. 候选采样成功后，再替换当前引用并 `Dispose()` 旧控制器；若新 VMD 加载或采样失败，仅释放候选控制器，当前画面中的旧角色不受影响。

换动作不会迁移旧控制器的物理历史。

### 接入真实 PMX 时的坐标系、索引检查与快照读取

- **不要照搬 `[0]`**：`Quickstart.cs` 中的 `[0]` 仅针对只有一根骨、一个材质的样例夹具 `F.pmx`。接入真实模型时，先检查 `BoneWorldMatrices` 与材质数量，按实际模型索引映射读取。
- **坐标系与变换**：`BoneWorldMatrices` 按 PMX 骨骼顺序输出**角色局部空间**的骨骼世界矩阵（含求解结果），沿用模型单位与轴向，Y 向上，`System.Numerics` 行向量，平移读 `.Translation`。把角色摆入你的场景时，由宿主额外乘以场景变换矩阵。
- **表情与几何输出**：材质纹理因子读 `MorphChannels.TextureFactors`，顶点变形读 `CurrentSample.Surface.Snapshot`，轮廓读 `CurrentSample.Outline`。它们都是**求值后的渲染结果**，不能当作按名称查询的原始表情权重。首次采样成功前读取 `CurrentSample` 会抛出 `InvalidOperationException`。
- **只读快照生命周期**：已发布的骨骼、通道、表面与轮廓只读快照在后续采样、换动作甚至释放控制器后仍有效；顶点数据可能在首次读取快照时延迟求值，请勿修改底层数据，也不要假设延迟读取可并发。不再使用时丢弃快照引用即可由托管 GC 回收。

---

## 所有权、刚体接管与失败恢复

### 流、线程与取消边界

- **加载与关流**：`PmxCharacterLoader.Load(pmx, vmd)` 从当前流位置先读 PMX 再读 VMD，默认按 ANSI 代码页 `932` 解码，**不打开外部纹理文件**，返回未采样且未开物理的控制器。省略 `vmd` 或传入合法的无键 VMD 时 `DurationFrames` 为 `0`。无论成功还是失败，均由调用方关闭流（`Load` 返回后即可关闭）；失败不保证回卷流位置，重试前须重新打开或定位流。
- **流限制与安全预算**：不可定位（non-seekable）的 PMX 流需要可写临时目录；面对外部不可信输入，应通过 `pmxOptions.MaxInputBytes` 设置合理的正字节上限（默认 `10 GiB`）。
- **控制器持有与线程模型**：真实程序中应将 `CharacterAnimationController` 持有至角色退场再 `Dispose()`（`Quickstart.cs` 里的 `using` 仅用于演示完整释放）。一个控制器只管一个角色；可同时创建多个控制器交错驱动，但**同一个控制器实例必须串行访问**。
- **同步取消**：同步入口不接受 `CancellationToken`。宿主应在两次调用之间检查取消标记，并等待在途调用返回后再释放控制器。

### 可选刚体接管、故障恢复与关闭顺序

需要独立刚体时，先在打包 `kit` 阶段加入对应后端，再按 [Physics.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Physics.cs) 挂接：

1. 检查 `actor.SupportsPhysics`，确认后为该控制器构造一个**全新后端实例**，再调用 `actor.EnablePhysicsAt(backend, frame)`：
   - Bepu 托管后端（引用 `Yukiori.Physics.Bepu` `[1.0.0]`）：`new Yukiori.Physics.Bepu.MmdBepuPhysicsBackend(gravity, groundY: null)`；
   - Bullet 兼容后端（引用 `Yukiori.Physics.Bullet` `[1.0.0]`）：`new Yukiori.Physics.Bullet.BulletCharacterPhysicsBackend(gravity, groundY: null)`。
2. 运行期用 `PhysicsEnabled`、`PhysicsFaulted` 观察状态，用 `DisablePhysics()` 脱离刚体。
3. **独占所有权与移交规则**：
   - 每个控制器独占一个后端，**禁止跨控制器共享，也禁止把当前已绑定的后端再次传入**。
   - 已释放控制器、空后端或当前后端别名会在接管前被拒绝（别名仍归原控制器所有）。
   - 一旦把全新后端传入有效控制器，即便帧校验或初始化失败，该候选后端也已交由控制器负责清理——调用方**不要再次对其调用 `Dispose()`**；旧后端与已提交状态保持不变，改用另一个全新后端对象重试。
   - 提交前失败时以原始异常和堆栈为准，若清理候选后端时又产生异常，会记录在 `Exception.Data["Physics.CleanupException"]` 及连续键 `.1`、`.2` 等处（可能嵌套）。
4. **故障恢复**：推进失败会保留上次完整显示；一旦 `PhysicsFaulted` 为 `true`，**连零秒推进也要等到一次 `SampleAt` 或 `ResetPhysics(0)` 成功后再试**。
5. **退役诊断与关闭顺序**：
   - 成功换绑或 `DisablePhysics()` 后，旧后端的退役错误进入 `CleanupDiagnostics`（按清理顺序记录，单次退役内同一异常对象仅记一次），汇总信息进入 `Diagnostics`（按文本去重）；不要据此回滚或重交。
   - 退场顺序：**先停止推进与读回 → 释放宿主渲染会话 → 最后 `Dispose()` 控制器**。控制器会尝试释放全部已持有对象并抛出第一个关闭错误；重复 `Dispose()` 无操作。不要另行释放已移交的后端；关闭后继续采样会抛出 `ObjectDisposedException`。

---

## 常见排错

| 现象或异常 | 原因与定位 | 处理方式 |
|---|---|---|
| `pack.py` 在 seed 阶段报 `FileNotFoundError` | `$packages` 为空、缺原始 `.nupkg`，或误指到了 `pack-cache` / `kit/feed` | 确认 `$packages` 指向锁定还原产生的原始 `.nupkg` 根目录（含小写布局如 `sharpziplib/1.4.2/sharpziplib.1.4.2.nupkg`）；缺包先按[从源码构建](build.md)核实来源并补全锁定还原，不要复制裸 DLL |
| `dotnet restore` 报 `NU1101` 或找不到包 | `NuGet.Config` 源路径与当前 `$kit/feed` 不一致，或 `kit` 未打包对应选件 | 检查 `--configfile` 与 `--source`；若移动过 `kit` 目录，先重新运行 `verify.py` 再复制 `offline.config`；使用可选包时先带对应参数重打 `kit` |
| 核验套件的样例宿主（非 Reader）在调用前输出 `REJECT` 并退出码 `20` | 部署目录缺件或摘要校验不符 | 重新部署整组匹配文件；**不要**从 MDA 编辑器目录复制 DLL 补齐 |
| 重跑 `Reader.dll` 失败 | `Program.cs` 使用 `FileMode.CreateNew`，拒绝覆盖已有 `F.pmx` / `A.vmd` | 从第 3 步重建整套核验目录，保留旧文件 |
| 构建或发布在许可通知检查阶段失败 | 旧输出目录残留冲突文件、缺件、摘要不符，或禁用了 `buildTransitive` | 保留 NuGet 的 `buildTransitive` 导入；切换组件组合或版本时换一个全新空输出目录，**不要交付失败目录** |
| `PmxFormatException` / `VmdFormatException` | 输入文件损坏（零字节 VMD 属于损坏输入） | 查看异常的 `Field` 与 `Offset` 定位损坏字段；修正或更换输入后重新打开流重试 |
| `NotSupportedException` | 非空 VMD 中没有任何可用的角色轨道 | 检查输入动作文件是否包含角色骨骼/表情等有效角色轨道 |
| `ArgumentOutOfRangeException` | 帧数非有限/为负/超界，或秒数不在 `0` 到 `86400` 的有限范围内 | 校验宿主时钟增量与源帧边界（`SampleAt` 上限为 `uint.MaxValue`） |
| `InvalidOperationException` | 首次采样成功前读取了 `CurrentSample` | 在读取 `CurrentSample` 前至少完成一次 `SampleAt` 或 `Advance` |
| `ObjectDisposedException` | 控制器已 `Dispose()` 后继续采样或推进 | 修正宿主退场顺序，确保先停主循环与读回再释放控制器 |

---

## 可选后端、许可通知与版本边界

<a id="按需加测可选后端选跑"></a>

### 按需选跑扩展后端与插件样例

在步骤 2 的 `pack.py` 末尾追加对应参数打包后，即可在步骤 3 的 `verify.py` 末尾追加 `--also` 选跑。**同时验证多项时只能写一次 `--also`**，后面以空格分隔多个消费名称（例如 `--also Bepu Bullet`；重复写多个 `--also` 会导致后者静默覆盖前者），且仅能指定当前 `kit` 已包含的包。完整参数见 [scripts/sdk/README.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/README.md)。

| `pack.py` 参数 | `--also` 消费名称 | 说明与前提 |
|---|---|---|
| `--bepu` | `Bepu` | 托管 Bepu 独立刚体后端（双实例反向重力、骨骼、复位与释放） |
| `--bullet <mmd_bullet.dll>` | `Bullet` | 按[从源码构建](build.md)编译的匹配 x64 `mmd_bullet.dll` 刚体桥（独立于 Bepu 与软体桥） |
| `--plugin` | `Plugin` | 宿主引用 `Yukiori.Plugins`，运行 [NotesPlugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/NotesPlugin.cs) 与 [Plugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Plugin.cs) |
| `--dxc <解压根目录>` | `Modern` | **实验性**：需要 DXC 与 D3D12 硬件，须串行运行；[Modern.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Modern.cs) 以自制材质离屏采集 65×65 RGBA8 |

**关于插件权限与宿主直调的区别**：

- 你在自己程序里直接调用 `PmxCharacterLoader.Load` 和 `CharacterAnimationController` 属于普通 `.NET` 类库直调，不经过 MDA 插件权限系统。
- MDA 插件的权限声明、授权与撤回仅适用于 MDA 插件体系（见[插件开发总览（API 3）](plugins.md)与[从 API 1、2 迁移与排错](plugins/migration-and-troubleshooting.md)）。在 `--also Plugin` 样例中，[notes.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/notes.json) 声明 `editor.commands` 和 `storage.project`，[NotesPlugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/NotesPlugin.cs) 仅传入相对键与相对路径并由宿主按插件 ID 限定范围；样例先取消再执行，停用后核对 JSON 与二进制资源、服务关闭与命令撤回（使用内存后端，写资源与写扩展为两个独立调用）；[Plugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Plugin.cs) 展示执行、停用与卸载请求，验证进程在关闭时丢弃插件对象引用并仅在验证进程内强制 GC 以检查可回收性。

<a id="第四步确认构建输出自动带出了离线许可通知"></a>

### 离线许可通知与整组保留要求

只要保留 NuGet 的 `buildTransitive` 导入，`dotnet build` 与 `dotnet publish` 都会在输出目录下自动生成 `Licenses/Yukiori/`，其中包含原件 `LICENSE`、`LICENSING.md`、`THIRD_PARTY_NOTICES.md` 以及按实际引用组件自动汇入的第三方声明（不修改你项目自身的根目录许可文件）：

- 默认 CPU 组合：`14` 个文件（`build` 与 `publish` 输出一致）；
- 直接引用 `Formats` 组合：`11` 个文件；
- 含 Bullet 的 CPU 组合：`20` 个文件，额外带出 `LICENSE.Bullet.txt`、`LICENSE.BulletCredits.txt`、`LICENSE.Nanoem.txt`、`GIMPACT-LICENSE-ZLIB.TXT` 及 `src/Yukiori.Physics.Bullet/` 下对应原件；
- `THIRD_PARTY_NOTICES.md` 中指向 PMM 的 `3` 份链接对应 `third_party/nanoem-pmm/` 子目录下的 `LICENSE.MIT`、`LICENSE.md` 与 `LICENSE.MPL`。

分发与通知条款以 [LICENSE](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSE)、[LICENSING.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSING.md)、[THIRD_PARTY_NOTICES.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/THIRD_PARTY_NOTICES.md) 及对应组件原件为准。保留整个通知目录和相对路径。当前本地包供验证与集成测试，请勿上传包源或作为发行附件分发。

<a id="第五步契约支持范围与实验限制一览"></a>

### 单角色 `1.0.0` 契约支持边界

| 层次 | 包含内容 | 边界与兼容说明 |
|---|---|---|
| **支持 · 单角色直调** | `Yukiori.Application.PmxCharacterLoader.Load` 流入口，以及 `CharacterAnimationController` 在 [CONTRACT.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/CONTRACT.md) 与 [ContractV1.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/ContractV1.cs) 列出的成员、参数与默认值 | 以列出的 C# 源码调用、签名和可观察行为作为本地 `1.0.0` 基线；升级时替换整套包并在干净目录重新编译验证。不承诺免重编替换任意程序集或全部公开类型的二进制兼容 |
| **支持 · 可选独立刚体** | 刚体接管、禁用、失败恢复与释放（`Yukiori.Physics.Bepu` 或 `Yukiori.Physics.Bullet`，见 [Physics.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Physics.cs)） | 每个控制器独占一个全新后端，禁止借用或共享；不承诺跨后端逐位一致 |
| **仅限样例代码** | [CharacterHost.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/CharacterHost.cs) 的 `Pose`、`Switch`、源帧、拷贝与暂停策略，以及夹具生成、部署检查与插件演示宿主 | 仅存在于样例代码，不属于 NuGet 契约 API |
| **实验 / 不在兼容范围** | [Modern.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Modern.cs) 的 D3D12 离屏采集、程序化构造模型、软体与刚柔双向耦合、共享世界多人物理、特殊绑定及其他未列明的公开成员 | 不纳入单角色 `1.0.0` 兼容范围 |
| **尚未验证的宿主场景** | Native AOT、裁剪（trimming）、原生常驻宿主跨线程回调与动态加载；可收集插件加载上下文的即时 GC 回收与崩溃隔离 | 如需硬隔离，请自行验证独立进程与进程间通信边界 |
| **内部实现** | MDA 编辑器服务、场景调度、求解器绑定与缓存、渲染管线内部对象、打包与核验脚本 | 不作为角色 API；扩展编辑器请走 API 3 插件接口 |

升级时请用同一份源码重打所有本地包。主线编辑器使用插件清单 API 3，画风扩展需要 `Yukiori.Plugins.Contracts` 4.0.0，详见[插件迁移与排错](plugins/migration-and-troubleshooting.md)。实验性的 `ModernV2FrameStatistics` 已移除 `UsedV1Fallback`，请核对构造与解构参数，改读 `Active` 和 `FallbackReason`。

## 进一步阅读

- **单角色契约全文与精确签名**：[scripts/sdk/CONTRACT.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/CONTRACT.md) ｜ [ContractV1.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/ContractV1.cs)
- **打包、核验与选跑参数**：[scripts/sdk/README.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/README.md)
- **参考样例源码**：[Quickstart.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Quickstart.cs) ｜ [CharacterHost.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/CharacterHost.cs) ｜ [Physics.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Physics.cs) ｜ [Modern.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Modern.cs) ｜ [Plugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/Plugin.cs) ｜ [NotesPlugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/NotesPlugin.cs) ｜ [notes.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/scripts/sdk/sample/notes.json)
- **相关站内文档**：[从源码构建](build.md) ｜ [插件开发总览（API 3）](plugins.md) ｜ [从 API 1、2 迁移与排错](plugins/migration-and-troubleshooting.md) ｜ [做出第一段动画](../guide/first-animation.md)
