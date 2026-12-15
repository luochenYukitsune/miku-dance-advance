# CPU 回跳基准

用同一份内存数据核对工程完整回跳、单会话定位、显式稳定化。只调用公开的 CPU 接口。每次从源帧 90 新建会话，回到 15，再推进 1/30 秒。两种会话在起点就有不同的物理历史，单次 Seek 的耗时不能直接互比。

## 构建和校验

Windows x64、PowerShell 7、.NET 10 SDK。先设置指向独占缓存的绝对路径 `ModernCacheRoot`，使用仓库指定的 SDK。在仓库根目录执行以下命令。只构建已锁定的 `Yukiori.Physics.Runtime` 依赖图。`Build.ps1` 用同一 SDK 的 Roslyn 将工具及运行依赖放在缓存的 `seek-cpu` 下，无需新增工程、还原工具包或准备素材。

```powershell
$ErrorActionPreference = 'Stop'
$project = 'src/Yukiori.Physics.Runtime/Yukiori.Physics.Runtime.csproj'
dotnet restore $project --locked-mode --configfile ./NuGet.Config
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet build $project -c Release --no-restore -p:CopyLocalLockFileAssemblies=true -p:GenerateRuntimeConfigurationFiles=true
if ($LASTEXITCODE) { throw 'Build failed' }
& ./tools/perf/seek-cpu/Build.ps1
$probe = Join-Path $env:ModernCacheRoot 'seek-cpu/SeekCpu.dll'
dotnet $probe check
if ($LASTEXITCODE) { throw 'Check failed' }
```

`check` 不读计时器。每条路径各跑一次原生后端和一次转发计数，成功输出一行 JSON。验证失败返回 1，参数错误返回 2。原生路径的 `calls` 为 null。跟踪路径按创建次序列出各后端的累计调用，关闭时逐个核对只释放一次，且再读刚体会被拒绝。转发器只覆盖这个无软体样本的刚体接口。

## 输入与独立预期

- 沿用 SDK 示例的动态球几何。单根骨、质量 1、零阻尼、无地面、共享 BepuMmd 世界，重力 (0, −225, 0)。根骨在 0、15、16、90 帧的 X 位移等于帧号。三顶点按 BDEF1 绑定，位置为球心、球心加单位 X、球心加单位 Y。启用延迟蒙皮，校验时读取完整 CPU 顶点。无文件加载、图像或呈现。
- 以 1/120 秒固定步从 y=8、v=0 逐步执行单精度 `v += -225*h` 和 `y += v*h`。120 步应为 `C2D2E001`，124 步为 `C2E23001`。实数闭式 `8-k(k+1)/128` 在 120 步转为单精度得到 `C2D2E000`，相差 1 ULP。校验逐步舍入后的骨矩阵、顶点及跟踪刚体，不以容差吸收差值。

|观测点|工程 SceneProjectSession|单会话 SceneAnimationSession|
|---|---|---|
|构造于 90|默认提供者稳定 120 步|初始 0 步|
|Seek(15)|新建后端，初始化并加球各 1 次，执行 120 步。旧后端释放时可读到返回的新帧|沿用后端，再次 Initialize 和 AddBody，未调 ResetBody，0 步，y=8|
|显式稳定化|已包含在完整回跳中|StabilizePhysicsAtCurrentFrame(120) 后仍在 15，姿态与工程路径相同|
|推进到 16|新后端累计 124 步，保留第 15 帧快照|累计 124 步，保留重置和稳定化快照。两条路径动态球的 X 都保持 15|

后端对象存活期间也能换世界。共享会话的 `ResetAll` 重新调用 `Initialize`，Bepu 在这里新建世界并释放旧世界。工具只计公开调用，内部世界的更替依据 [共享会话](../../../src/Yukiori.Physics/SharedCharacterPhysicsSession.cs) 和 [Bepu 实现](../../../src/Yukiori.Physics.Bepu/MmdBepuPhysicsBackend.cs) 判断。

## 可选热进程采样

只在安静环境中单进程串行运行。每次选一条路径。例如 `dotnet $probe sample project 30` 或 `dotnet $probe sample single 30`。末项是正整数样本数，示例不代表统计门槛。记录提交、CPU、供电、系统与运行时。首行是上述四组检查。再丢弃一次完整带计时预热，随后每轮用全新会话、无计数转发器，输出一行 JSON。检查退出码和行数后再使用数据，失败应丢弃整批。

- `seekTicks` 包围同步 Seek 调用。工程路径包含候选构建、稳定化、发布和旧会话回收。单会话的 `stabilizeTicks` 单独包围显式稳定化，中间做过姿态和顶点读取。构造、验证、推进、末次关闭和 JSON 输出均在计时区间外。
- 毫秒数为 ticks × 1000 / frequency。按路径、阶段、版本分组，保留原始序列，可用排序后的第 ⌈p × n⌉ 项报告分位数。跨版本对照保持输入、硬件、构建、预热和样本数一致，按同一路径严格串行 ABBA。这里不测冷启动、内部各子阶段独立耗时、分配、GC、GPU 或长跑。
