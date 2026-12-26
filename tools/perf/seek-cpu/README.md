# CPU 回跳基准与姿态检查

用同一份内存数据核对工程完整回跳、单会话定位、显式稳定化。只调用公开的 CPU 接口。回跳检查每次从源帧 90 新建会话，回到 15，再推进 1/30 秒。两种会话在起点就有不同的物理历史，单次 Seek 的耗时不能直接互比。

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

## 逐项核对十个非计时场景

上面的 `check` 只验证回跳。下面的命令沿用同一个 `$probe`，为每个场景顺序启动一个新进程，核对退出码、单行 JSON 和入口标识。每个场景内部负责验证姿态、工作量或资源生命周期，具体边界见各节。

```powershell
$scenarios = 'check','pose','pair','playback','joint','load','open','scrub','export-cpu','long-run'
foreach ($scenario in $scenarios) {
    $lines = @(& dotnet $probe $scenario)
    if ($LASTEXITCODE -ne 0 -or $lines.Count -ne 1) { throw "Failed to run $scenario" }
    $result = $lines[0] | ConvertFrom-Json -ErrorAction Stop
    if ($result.mode -cne $scenario) { throw "Unexpected result for $scenario" }
    $lines[0]
}
```

这组命令只做 CPU 正确性回归。若需要原始字节与来源证明，请单独保留标准输出、错误流及进程记录。以下见证入口仅覆盖 `check`。正式基线、同版校准、候选对照和优化由 #158 单独跟进，不能从场景通过数、合成报告或运行日志推断性能收益。

## 独立记录两次非计时 check

需要逐进程来源时，显式运行 `& ./tools/perf/seek-cpu/Build.ps1 -WithCheckWitness`。它另编独立驱动。本节的 `capture` 只启动固定 `SeekCpu.dll check`，驱动兼作此路径的子进程加载观察器。运行条件为可信的同一 dotnet、原位不变的独占缓存、没有其他启动钩子。每批固定两个顺序槽，前一进程退出、双流读完且核对成功才会启动下一进程。这里不做采样或计时，不能作为 A/A、ABBA 或 `audit-witness` 的输入。

按以下三步分别运行。每一步都要求退出码 0。批号是外部登记的一次性 32 位大写十六进制字符串。所有摘要都是原件字节的大写 SHA-256。

```powershell
$driver = Join-Path $env:ModernCacheRoot 'check-witness/CheckWitness.dll'
# 从独立确认的同条件 check 原始 stdout 取摘要，包含行尾。不要用文本管道重编码。
dotnet $driver plan $batch $expectedStdout
if ($LASTEXITCODE) { throw 'Plan failed' }
# 外部持有人核实计划和 13 件实物后，另存批号、计划原文和摘要，再传入已固定的摘要。
dotnet $driver capture $batch $planSha
if ($LASTEXITCODE) { throw 'Capture failed' }
# 将启动端返回的 witness、receipt 分开保管。复核人从外部记录取三个摘要。
dotnet $driver verify $batch $planSha $witnessSha $receiptSha
if ($LASTEXITCODE) { throw 'Verification failed' }
```

批目录在驱动旁，以批号命名。计划固定宿主、驱动、运行配置、两槽和 12 个程序集，前十项是预期实载，另两项为 SharpZipLib 和 Bullet。逐件核对规范路径、长度、文件摘要和 ProductVersion，程序集另核名称、版本、MVID、信息版本属性存在位和可空原值。配置文件只核路径、长度与摘要。每次启动独立生成 token，父进程将槽号、token、句柄对应的 PID 和结束记录顺序写入 `witness.jsonl`。子进程退出时把实参、身份与加载记录写入 `<token>.json`。另存 `receipt.jsonl`，stdout、stderr 为原始字节的 Base64，附实际退出码和子记录摘要。失败保留现场，不能补槽。记录含本机路径，只在本地保管。

外核要求完整顺序、空 stderr、零退出和预定 stdout。两次相同的正文可以合法出现，无法仅凭相同字节分辨拷贝。来源取决于可信启动端、外部封存与独占目录。不能从待验回执推回见证，不能识别整套外部记录一同被替换或再次提交同一批，也不证明现场安静。运行 `& ./tools/perf/seek-cpu/Test-CheckWitness.ps1 -ExpectedStdout $expectedStdout` 可在一次性测试批中验证同文、错配和重封拒绝，测试会临时改写该测试批的文件并复原，不能用它替代独立持有。

## 回跳输入与独立预期

- 沿用 SDK 示例的动态球几何。单根骨、质量 1、零阻尼、无地面、共享 BepuMmd 世界，重力 (0, −225, 0)。根骨在 0、15、16、90 帧的 X 位移等于帧号。三顶点按 BDEF1 绑定，位置为球心、球心加单位 X、球心加单位 Y。启用延迟蒙皮，校验时读取完整 CPU 顶点。无文件加载、图像或呈现。
- 以 1/120 秒固定步从 y=8、v=0 逐步执行单精度 `v += -225*h` 和 `y += v*h`。120 步应为 `C2D2E001`，124 步为 `C2E23001`。实数闭式 `8-k(k+1)/128` 在 120 步转为单精度得到 `C2D2E000`，相差 1 ULP。校验逐步舍入后的骨矩阵、顶点及跟踪刚体，不以容差吸收差值。

|观测点|工程 SceneProjectSession|单会话 SceneAnimationSession|
|---|---|---|
|构造于 90|默认提供者稳定 120 步|初始 0 步|
|Seek(15)|新建后端，初始化并加球各 1 次，执行 120 步。旧后端释放时可读到返回的新帧|沿用后端，再次 Initialize 和 AddBody，未调 ResetBody，0 步，y=8|
|显式稳定化|已包含在完整回跳中|StabilizePhysicsAtCurrentFrame(120) 后仍在 15，姿态与工程路径相同|
|推进到 16|新后端累计 124 步，保留第 15 帧快照|累计 124 步，保留重置和稳定化快照。两条路径动态球的 X 都保持 15|

后端对象存活期间也能换世界。共享会话的 `ResetAll` 重新调用 `Initialize`，Bepu 在这里新建世界并释放旧世界。工具只计公开调用，内部世界的更替依据 [共享会话](../../../src/Yukiori.Physics/SharedCharacterPhysicsSession.cs) 和 [Bepu 实现](../../../src/Yukiori.Physics.Bepu/MmdBepuPhysicsBackend.cs) 判断。

## 拖动预览与同帧提交

`dotnet $probe scrub` 通过两个独立的共享 BepuMmd 工程检查拖动。自制动态球从第 90 帧开始，预览到 15 帧并准备候选，再预览到 42 帧并退回 15 帧。前一候选虽同帧仍须拒绝。核对预取消保留预览、新候选完整预热后仅发布一次、后继推进及关闭后旧照。预览不预热，原后端累计步数仍为 120。

`whole` 推进一帧，`split` 先走两个半物理步再走三步。按 30 帧/秒、120 步/秒，分段显示帧 15.125、15.25 对应新后端累计 120、121 步。两路在第 16 帧均为 124 步，动态球的 X 仍是 15。逐点核对骨、真实刚体、三顶点和释放。输出含帧、根骨 X、骨与首顶点 Y 的单精度位串及调用计数。`& ./tools/perf/seek-cpu/Test-Scrub.ps1` 从公开入口复核两路输出和非法参数。这里顺序驱动应用层 CPU 路径，未测界面消息、并发竞态或响应时间。

## 连续播放检查

构建后运行 `dotnet $probe playback`，无需素材或计时。与回跳使用同一动态球和动作。先直接使用真实共享世界，再用转发器跟踪另一个全新世界。两次分别校验，成功后输出一行 JSON，含 `direct` 和 `tracked` 的逐帧记录。只有跟踪侧提供刚体读数和后端调用计数。

每次核对 36 个状态。初建时第 0 帧尚未推进，启用延迟蒙皮后原帧稳定 120 步。随后连续调用 34 次 `Advance(1d / 30)`，前 30 帧热身，后 4 帧继续播放。逐帧检查返回对象与当前发布、角色身份和局部钟、累计步数 `120 + 4f`，不通过定位重建。只看终点会漏掉相邻两帧以 3 步和 5 步代替各 4 步的错误。

球从 X=0 自由下落。用与回跳相同的单精度递推求骨心高度 h。初态直接读三点，其余状态先核蒙皮矩阵的 Y 平移 `d = float(h - 8)`，再用绑定位置逐点加 d。输出的高度均为单精度位型。第 2、34 帧骨心分别为 `C2F20001`、`C3FD0001`，第一点分别为 `C2F20000`、`C3FD0000`，不能抄用骨心。首读和复读不得推进世界。保留第 2、30 帧，末帧及关闭后复查骨与几何，关闭后的会话与后端应拒绝使用。此检查限无地面、无接触的短程 CPU 路径。

## 无物理姿态与 CPU 顶点

构建后执行 `dotnet $probe pose`。成功输出一行 JSON，校验失败返回 1，参数错误返回 2。此命令不计时。输入是内存生成的单骨 PMX 和 VMD，输出包含两者的 SHA256。1366 个三角形共 4098 个顶点，按当前 4096 点分块时末块有两个点。模型没有刚体、软体或外部资源。

两个独立的 `PmxCharacterLoader.Load` 控制器分别按 0、1.5、1.5、4、0.5、0 调用 `SampleAt`。这是绝对采样，回跳不恢复物理历史。对源帧 f，根骨平移 (f,8,0)，蒙皮平移 (f,0,0)。第 t 个三角形从 (2t,8,0) 起，另两点分别加单位 X、Y。所有点沿 X 移动 f，只有末点沿 Z 再加 f/4。法线 +Z，UV 为静止横坐标除以 4096 和相对高度。第 1.5 帧末点应为 (2731.5,9,0.375)。

- `poseOnly` 只核骨矩阵、蒙皮矩阵及稀疏表情位移。到释放控制器为止不读取顶点。
- `cpu` 在同样检查后单点读取末点，再将全量顶点复制到预分配的调用方缓冲并逐点核对。连续第二个 1.5 帧复用快照。复制由调用方发起，另核末块最后一点。两次复读都不能触发新变形。
- `atPose`、`after` 为当前路径采样后和消费后的累计延迟 CPU 求值次数。CPU 路应分别为 0、1、2、2、3、4 和 1、2、2、3、4、5。两路关闭时的 `closed` 分别为 0 和 5。随后单独倒序读取保留的旧快照，两路 `retained` 均为 5。计数不代表分配或复制次数。

## 双人即时 CPU 校验

构建后执行 `dotnet $probe pair`。此命令不计时。两组各先跑单人 A、B，再跑双人 AB、BA。每次从内存构造独立的单骨网格和动作，关闭物理和延迟蒙皮。双人动作列表与对象顺序相反，按 ID 核对角色、材质归属和世界骨矩阵。

- A 有 1024 面、3072 点，B 有 10923 面、32769 点。沿用 `pose` 的静止网格。读初始帧后每次推进 0.25 秒，依次核对 0、7.5、15、22.5、30 帧。令 `q = (15 - |f - 15|) / 60`，A 的根 X 位移和末点 Z 增量均为 q，B 分别为 −0.25−2q 和 0.25−q。
- A 的摆放平移为 (−32,2,1)。B 把局部点 (x,y,z) 放到 (512+2z,−16+2x,4+2y)。第 15 帧 B 末点应为 (512,43670.5,22)。每次发布后显式复制到调用方缓冲，分段逆变换后逐点核对位置、世界法线与 UV，再查前帧及关闭后保留的帧。B 的最后一点越过当前单角色 32768 点蒙皮分界。
- 串行组仅在本工具进程内把控制器准备和蒙皮并行度设为 1，并传可取消令牌限制角色求值。要求启动时两项无覆盖，退出串行组时清除设置。默认组使用不可取消令牌。两组均按角色比对单人和双人顶点字节的 SHA256，成功输出一行 JSON，`serial` 与 `default` 保留 AB 的各帧结果，`First` 为 A，`Second` 为 B。失败返回 1，参数错误返回 2。只验证结果一致性，不观测工作线程、实际调度分块或耗时。

## 双骨单关节连续推进

构建后运行 `dotnet $probe joint`。该命令不计时，成功输出一行 JSON，检查失败返回 1，额外参数返回 2。输入在内存中写成 PMX、VMD 并重新读取，输出包含两份字节的 SHA-256。只需要上面的 Release 依赖图。

- 单角色、单位摆放、共享 BepuMmd、重力 Y 为 −98、无地面。两球以一个六自由度关节相连。静态上体跟随 root，动态下体绑定 tip。0 到 4200 帧每 15 帧交替取低、高线性键。令 `n = min(f % 30, 30 - f % 30)`、`x = n / 60f`。根沿 X 平移 x，形变使首点沿 Y 升高 x。三个点都绑在根骨，单看几何无法判断下体是否求解。
- 两条路径各从一个新世界的第 0 帧开始，先检查初态，再原帧稳定 120 步。每次 `Advance(1d / 30)` 推进 4 步。热身 30 帧后，跟踪路径再走 301 帧，直接路径再走 30 帧。依次核对 333、62 个状态，累计 1444、360 步。每次检查发布、角色与场景时钟、骨、CPU 三点和读回前后步数，并在末帧和关闭后复读第 15、30 帧。两路重合段逐点对照 tip。
- 跟踪路径另核关节绑定、锚点和下体矩阵。此夹具的绑定偏移为单位阵，父空间换算使发布矩阵的 M41 应等于 `(body.M41 - x) + x`，减法和加法各按单精度舍入，其他项直接相等。`bodyDifferences` 记录若直接比较两矩阵会有多少个状态不等，仅作观察。相邻刚体值可能映到同一骨值，不能反推唯一刚体。直接路径不插计数器，`calls` 和 `bodyDifferences` 为 null。
- 仅对这份输入的推进区间，逐帧拒绝 tip 恰好等于静态随动平移 `(x, 2, 0)`，包括骨和刚体一起被替换的情况。两段还须分别出现横向偏离、转动和变化。此检查不提供每个关节角的独立解，也不能排除所有同步篡改。无渲染、呈现或性能结论。

## PMX 读取与角色加载

构建后运行 `dotnet $probe load`。成功输出一行 JSON，校验失败返回 1，参数错误返回 2。全程不计时。准备阶段沿用 `pose` 的单骨网格和动作，在内存写出 PMX 2.0 和 VMD，并记录 SHA256。PMX 写入器自带的回读校验属于准备阶段。

- 10923 个三角形共 32769 点，末面索引为 32766、32767、32768。两路分别显式调用 `PmxReader.Read` 和 `PmxCharacterLoader.Load`。`seekable` 从一个字节前缀之后读，复位再加载。`segmented` 分别用同一组字节新建不可寻址流，单次最多返回 7 字节。两路均核对输入流仍归调用方，关闭输入后再采样。
- 保留第 1.5 帧，先读第 4 帧末点 (21848,9,1)，释放控制器后才经旧照描边首读末点 (21845.5,9,0.375)，再核旧照全部表面顶点。`successorZ` 和 `retainedZ` 分别记录这两个点的 Z。
- `truncated` 只截去 PMX 最后一个字节。末尾零关节计数占 4 字节，错误字段应为 `joints.count`，相对偏移为完整 PMX 长度减 4。此时 VMD 尚未读取，两条流仍然打开。

## PMA 工程打包探测与加载

构建后运行 `dotnet $probe open`。成功输出一行 JSON，校验失败返回 1，额外参数返回 2。全程不计时，须先设置指向独占缓存的绝对路径 `ModernCacheRoot`。

- 临时工作目录严格限定在 `$env:ModernCacheRoot/seek-cpu/tmp-open-<guid>`，显式配置 PMA 保存与加载缓存目录，不接触系统 `%TEMP%`，并在 `finally` 块彻底删除，同时核对加载释放后解包目录已被清理。
- 复用动态球（单骨、质量 1、零阻尼、无地面、共享 BepuMmd、重力 Y 为 −225）及四帧动作，在内存写入源 PMX/VMD 后经 `PmaProjectStore.Save` 打包为 `.pma`，先以 `PmaProjectStore.InspectPackageFormat` 探测封装格式为 `mmd-modern-pma`，再分别通过原生提供者和转发计数提供者执行 `PmaProjectStore.Load`。
- 核对加载时完成 120 步物理初始化，第 0 帧快照骨心与三顶点高度满足精确 binary32 位型 `C2D2E001`（区别于实数闭式舍入结果），推进 1 帧后满足 124 步位型 `C2E23001`，保留的第 0 帧快照在推进和关闭后仍保持不变，跟踪后端仅释放一次且关闭后拒绝读取。

## 离线 60fps 导出预演

构建后运行 `dotnet $probe export-cpu`。成功输出一行 JSON，校验失败返回 1，额外参数返回 2。全程不计时，无图像或编码器依赖。

- 使用动态球工程会话（动作时长 22 帧）和 `OfflineFrameRunner.RunProjectAsync`，配置 60fps、`startFrame = 15`、`endFrame = 22`、`physicsPreRollFrames = 15`（共 15 帧输出、15 帧物理预演、88 个 120Hz 步进，加上 `Seek(0)` 的 120 步初始化共 208 步）。
- 分别运行 `serial`（`overlapCapture = false`）与 `overlap`（`overlapCapture = true`），逐帧核对输出索引、呈现时间、采样源帧、骨矩阵与精确 binary32 顶点及顶点字节 SHA-256，校验两路逐帧完全一致、保留帧在会话关闭后不变，并通过转发计数器证明初始与 Seek 重建的两个后端各自仅释放一次且关闭后拒绝使用。
- 另以 `endFrame = DurationFrames + 1`（23）构造越界计划，验证 `RunProjectAsync` 抛出 `ArgumentOutOfRangeException`，不触发采集回调且不重建物理世界。

## 双骨单关节延迟蒙皮长跑稳态

构建后运行 `dotnet $probe long-run`。成功输出一行 JSON，校验失败返回 1，额外参数返回 2。严禁使用 `Stopwatch` 或输出任何耗时字段。

- 复用 `Pendulum` 两球一六自由度关节夹具（共享 BepuMmd、重力 Y 为 −98、无地面）并开启 `DeferVertexSkinningToRenderer = true`。从第 0 帧稳定 120 步后，连续热身 60 帧，再执行 4 个连续稳态窗、每窗 300 帧（共 1260 帧、累计 5160 步）。
- 逐帧只核对延迟变形输入、骨矩阵、锚点与关节运动，不触发 CPU 顶点物化，校验全程及关闭后 `SceneDeformation.CpuMaterializations` 增量为 0。
- 热身结束与每窗末尾执行 FullGC 核对堆留存，校验各窗相对基线的堆留存漂移绝对值均不超过 256 KiB，且四窗全进程托管分配字节不存在单调膨胀（含首窗热身尾差后连续递增且累计增幅 ≥ 4 KiB）或相对前两窗最小值的超上限增长；关闭后验证会话与后端拒绝使用且仅释放一次。

## 离线报告与功能验证

构建后运行 `& ./tools/perf/seek-cpu/Test-Report.ps1`。脚本从 `check` 取得真实的检查行，用固定 ticks 合成 JSONL，逐例调用 `report`，不调用 `sample`。例如在 2000 Hz 下，定位序列 [18, 2, 6, 4, 10] 排序换算后是 [1, 2, 3, 5, 9] ms，均值 4，最大 9，p50、p95、p99 分别是 3、8.2、8.84。另验显式稳定化、单个零值、截断、错序、检查失败及异常退出等。合成值只检验算法。

`report project|single <预期条数> <每秒 ticks> <采样退出码>` 从标准输入读取**一次**采样的完整 JSONL。路径、正整数条数与频率取自采样计划和采样机，退出码取自采样进程，不能从到手的行数倒推或补填成功。报告会在本机重做四条无计时检查，逐项核对首行检查结果、每行路径、连续序号 0 到 n−1、频率、姿态与计量字段。只接受原生路径、非负整数 ticks 及完整结尾。非零采样退出码即使有足量记录也整批拒绝。参数错误返回 2，数据或检查失败返回 1，均无报告输出。请用同版工具复核，保留原文件和退出记录，缺任一项就作废。

## 安静独占对照的准备与核验

`plan` 只生成顺序，`audit` 和 `audit-witness` 只读已封存的文件并复用 `report` 的原始行和正确性校验。运行 `& ./tools/perf/seek-cpu/Test-Schedule.ps1` 可用真实 `check` 和合成 ticks 验证计划和两种核验方式，无需启动采样。只有本节末尾所述的热进程回跳有计时入口。现有十项命令提供非计时检查，包括打开工程、拖动、CPU 导出预演和连续播放。拖动延迟、首个可见画面、实际编码、离屏像素与长跑性能仍需各自的量具和资格核验。

1. 下列步骤适用于双映像计划。单独校准 A 见下文。一次只登记一个单元。A、B 在各自工作树和缓存锁定 Release 构建，量具源码、输入、后端和运行条件相同，只改变一个因素。分别运行 `check`，保留零退出及相同的四路结果，先完成受影响场景的独立正确性验证。固定两版提交、依赖与映像清单，保留散列及实际加载证明。
2. 在单元说明中冻结主指标、方向、最小实际差距、护栏、作废条件、轮数和现场规则。写明本例的 90→15→16、无图形、共享物理、计时范围、CPU、供电、系统、运行时和预热。只接收 `process-hot`，每槽新进程，槽内按下节热身。进程冷启动和独立预填的磁盘热态须另立单元与量具。未控制的系统或驱动缓存如实标注，不清系统缓存。
3. 先在同机同条件下独立确认定长空闲参考及剔除规则。参考和现场各段均需完整的整机 CPU、磁盘与 GPU 引擎来源和可核归因。只允许有证据的正常系统显示活动。缺覆盖、不可归因、供电不明、无独占、持续漂移或并行任务均停。禁止滚动挑低值、事后放宽或拿本批校准自身。
4. 在新目录 `$folder` 保存 UTF-8 无 BOM 的 `plan.json`。以下 PowerShell 变量取自外部核准记录。四项摘要为大写 SHA-256，分别对应单元说明、空闲参考和 A、B 映像清单。示例的条数与块数仅展示格式。`count`、`aa` 和 `abba` 都须为正整数。`hz` 为事前核实的采样机频率。单会话可选 `single.seek` 或 `single.stabilize`。主指标可选 `meanMs`、`maxMs`、`p50Ms`、`p95Ms` 或 `p99Ms`。

```powershell
@{ cell=$cell; reference=$reference; a=$imageA; b=$imageB; thermal='process-hot'
   route='project'; stage='project.seek'; metric='p50Ms'; count=30; hz=$hz; aa=1; abba=2
} | ConvertTo-Json | Set-Content (Join-Path $folder plan.json) -Encoding utf8
$sequence = dotnet $probe plan $folder
if ($LASTEXITCODE) { throw 'Invalid plan' }
$sequence | ConvertFrom-Json | Select-Object -ExpandProperty slots
```

5. 由独立记录方预存计划原字节摘要。确认 `$sequence` 的 `plan` 等于外部摘要后，先按 `slots` 做 AA，四槽名依次为 A1、B1、B2、A2，但全部运行 A。校准核验和独立判读通过后才做 ABBA，四槽运行 A、B、B、A。两阶段块号和槽序号从零连续递增。全机串行，逐槽获得授权、确认空闲后，对指定映像运行下节单次 `sample`，参数取 `sampleArgs`。等待进程、子进程、写入及设备排空，复核空闲后才开始下一槽。报告与审计放在块外。
6. 每次启动分配唯一的 32 位大写十六进制 `token`，保留原 stdout 为 `<token>.jsonl`、stderr、实参、原退出码和现场证据。独立记录方按实际发生顺序写两份 UTF-8 无 BOM 的回执 `aa.jsonl`、`abba.jsonl`，每进程一行。下列字段均必填，`observed` 依据实际身份与次序填写，不能从计划照抄。

|回执字段|含义与准入要求|
|---|---|
|`observed`|与槽对象同形，含 `index`、`block`、`kind`、`slotId`、`image`，逐项与计划核对|
|`plan`、`token`、`raw`、`exit`|计划摘要、启动标记、原 stdout 的 SHA-256、实际退出整数 0|
|`thermal`、`reference`|实际冷热态和所用独立参考摘要，须与登记一致|
|`before`、`after`、`exclusive`、`drained`、`state`|前后观察均为 `quiet`，独占和排空均为布尔真，全槽无异常且证据齐全才记 `clean`|

7. 从启动端独立保留见证。先在计划之外登记本批唯一的 32 位大写十六进制 `batch`，AA 和后续 ABBA 共用，不得跨批复用。在汇总回执形成前，观察者按实际顺序追加 `aa.witness.jsonl`、`abba.witness.jsonl`（UTF-8 无 BOM）。每个进程恰好两行，示例中尖括号内容用实值替换。

```jsonl
{"batch":"<批号>","plan":"<计划摘要>","observed":{"index":0,"block":0,"kind":"AA","slotId":"A1","image":"<实际映像摘要>"},"token":"<启动标记>"}
{"batch":"<批号>","token":"<同一启动标记>","stdout":"<实收原流摘要>","exit":0}
```

启动时记录计划、实际槽和已核实的实装映像。通过同一启动标记和进程句柄跟踪到退出，按接收的原始字节计算 stdout 的大写 SHA-256，写实际退出整数。先固定这一对，再进入下一槽。不同进程的原流可以逐字相同。观察者在各阶段末独立封存见证原件和整件摘要，禁止从汇总回执或待验目录推回见证。回执另行封存。所有摘要取自外部保管记录。

8. 用 `audit-witness` 先核 AA，再沿用同一批号、计划、AA 回执和 AA 见证摘要核全组。结果的 `report` 复用原报告，外层列出 `batch`、`aa`、`aaWitness`、`abba` 和 `abbaWitness`，仅校准时后两者为 null。缺证、错配、失败或额外事件均不能以部分好块补足。独立记录来源、现场真实性及全套材料封存前共同伪造仍需外部把关。缺证保留未决，有干扰整块作废，产品异常按失败保留。不得补槽、覆盖失败或删除慢帧与 GC。

```powershell
dotnet $probe audit-witness $folder $planSha $batch $aaSha $aaWitnessSha
if ($LASTEXITCODE) { throw 'Invalid calibration' }
# 另行确认校准，完成并封存全部对照块后
dotnet $probe audit-witness $folder $planSha $batch $aaSha $aaWitnessSha $abbaSha $abbaWitnessSha
if ($LASTEXITCODE) { throw 'Invalid series' }
```

旧命令 `audit <folder> <plan-sha256> <aa-sha256> [abba-sha256]` 保留平铺结果，只检查回执与文件一致性。它不能识别回执封存前的原流错配。不得用旧命令替代见证核对，也不能仅凭任一命令成功放行实测。

参数形状错误返回 2，文件、数据或校验失败返回 1，任一失败都不能使用部分输出。成功返回 0，每槽仅取一个进程指标（毫秒），按块列四值、两半差 B1−A1、B2−A2 及其平均 d。AA 单列，不能并入版本差。检查两半方向、首尾漂移和噪声，零分母只报绝对差。一块对照仅查流程，探索建议至少两块。另报各块 d 的中位数和范围、各侧进程中位数和四分位距，按预登记护栏判断。工具不签发性能结论。

## 独立启动端逐槽见证

上面的可选驱动还提供三个独立入口。它们不改变 `check`、`plan`、`sample` 或审计格式。默认构建不生成驱动。先按上节完成资格核验，确定可信宿主、专用目录和不可变的两套构建。用 `dotnet $driver slot-image` 分别导出清单，保留在本地。计划 A、B 各取对应的 `image`（按输出顺序的 12 库及探针配置的文件名与 SHA-256 清单摘要）。`inventory` 另绑定本槽的原位路径、版本、宿主、驱动及配置。仅换目录不能产生 B。摘要不同也不能证明单因素或实载一致。

独立记录方在批目录中提供 `<index>.approval.json`（UTF-8 无 BOM，字段均必填），在目录外固定其原件摘要。批号、计划与许可三者分别从外部记录取值。

|字段|要求|
|---|---|
|`purpose`、`batch`、`plan`、`slot`|分别为 `preview-slot` 或 `capture-slot`、批号、计划摘要和完整槽对象|
|`inventory`、`reference`|本槽驱动的原位清单摘要与已批准的空闲参考摘要|
|`before`、`exclusive`、`drained`|外部确认本槽前安静、独占且已排空，分别为 `"quiet"`、`true`、`true`|
|`previous`|第 0 槽为 null，之后为独立确认的紧前槽 `process` 摘要，跨阶段不断链|
|`aaDecision`|校准期为 null，对照期为同一份独立校准通过记录的摘要。该记录需绑定本批、计划、已封 AA 回执、见证和判读|

只读预演用 `dotnet $driver preview-slot $folder $batch $planSha $index $approvalSha`。它核计划、许可、实物和前序绑定，只返回 `preview`、`slot`、`command`，不启动子进程或产生见证。预演许可不能用于正式启动。`Test-Schedule.ps1 -WithSlotPreview` 增测预演和合成前序，不启动采样。

仅当独立批准本次真实采样时，使用新许可和单独的 `dotnet $driver capture-slot $folder $batch $planSha $index $approvalSha --run-approved-sample`。每次只启动同一宿主、相邻探针及计划推导的参数，不装子进程钩子。批目录内互斥，按同一进程句柄收原始双流和退出，写上述两行见证及 `<index>.process.json`。成功返回标记、PID、进程记录摘要 `process` 和本阶段截至此槽的见证摘要 `witness`。独立持有人须立即保存原件与摘要，核实进程、双流、退出、全程现场和槽后排空，再出回执及下一槽许可。阶段最后的 `witness` 供 `audit-witness` 核对。启动或写入异常、子进程失败、空输出或非空诊断都应停批保留现场，禁止覆盖重试。

驱动只核对外部声明和紧前槽绑定，不签发许可、回执或合格结论。目录锁不能保证全机独占，摘要不能证明外部记录真实、无共同替换或全局唯一。先用非计时入口另核实载，双映像计划的正式槽只查启动前实物，不在计时进程内观测加载或新增诊断。独立记录方还须把关环境、跨目录串行、存储不变及完整证据链。

### 只校准 A

没有候选版本时，先固定 A 和现场规则。沿用上节驱动和见证，计划中明确写 `"b":null,"abba":0`，`aa` 仍为正整数。每块四个新进程，槽名 A1、A2、A3、A4，均运行 A。计划可加整数 `warmup`（默认 0，非负且小于 `count`）。它指定每个进程保留在输出里的预热前缀长度，原来不入列的那一次热身照旧。所有行都须通过验证，原 `report` 仍报全量。只允许单阶段 `audit-witness`，返回 `calibrationOnly`、`warmup` 和每进程 `measured`，主指标只取预先规定的后段。两半差只用于观察同版噪声。禁止拼入对照阶段。将来有真实单因素 B 时用新批号和独立双映像计划。

独立观察者预先封存同机、同配置和输入、供电、采样顺序、预热与主指标、负载参考、噪声、漂移和整组作废及重测条件。须保证项目独占和低干扰，避开其他重负载。正常轻量后台活动可保持，记录前后及槽中 CPU、GPU 和未知项。引擎缺少类型仍应计入负载，不单凭缺类型拒绝 CPU 校准。证据不够判断可比性时只作诊断，不报告收益。

仅纯 A 的实跑驱动在追加启动行后原子发布 `<index>.started.json`，外部观察者应在进程存活期独立核对。子进程工作目录为批目录，使用专用标记 `SEEK_AA_TOKEN`，在全部样本输出后另写 `<token>.loaded.json`，包含实参、PID、宿主和同一进程实际加载的程序集。驱动核对原位清单和实载，无启动钩子。按槽独立保管文件与退出记录，见证完成再准下一槽。批目录须全新、独占并保留原位，含路径的记录仅供本地核对。

## 可选热进程采样

仅在安静环境中全局严格串行运行。每次选一条路径，例如 `dotnet $probe sample project 30` 或 `dotnet $probe sample single 30`。末项是正整数样本数，示例不代表统计门槛。记录提交、CPU、供电、系统与运行时。首行是四组检查。再丢弃一次完整带计时预热，随后每轮用全新会话、无计数转发器，输出一行 JSON。以下仅演示直接调用与报告，缺少逐槽见证，不能单独送入正式对照。用 PowerShell 7.4+ 保留原生 stdout 字节。先将 `$probe` 指向本槽已核映像，`$hz` 沿用已核计划。保存退出记录后，任何失败立即停止。

```powershell
$sampleArgs = ($sequence | ConvertFrom-Json).sampleArgs
$route = $sampleArgs[1]
$n = [int]$sampleArgs[2]
$token = [guid]::NewGuid().ToString('N').ToUpperInvariant()
$id = Join-Path $folder $token
dotnet $probe @sampleArgs 1> "$id.jsonl" 2> "$id.stderr"
$sampleExit = $LASTEXITCODE
@{ route=$route; n=$n; hz=$hz; exitCode=$sampleExit } | ConvertTo-Json | Set-Content "$id.json" -Encoding utf8
if ($sampleExit) { throw "Sample failed ($sampleExit)" }

# 离线复核时，指定已保存的 $id 和同版 $probe
$plan = Get-Content "$id.json" -Raw -Encoding utf8 | ConvertFrom-Json
Get-Content "$id.jsonl" -Encoding utf8 | dotnet $probe report $plan.route $plan.n $plan.hz $plan.exitCode
if ($LASTEXITCODE) { throw 'Invalid batch' }
```

成功返回 0，输出一行 JSON，包含原首行 `header`、路径、样本数、频率和各阶段的 `series`。每组 `ticks` 保持采样顺序，数组下标就是序号。只对副本换算毫秒（ticks × 1000 / frequency）和排序，保留零值和慢帧。各组分别给出样本数、均值、最大值和 p50/p95/p99，时间统计字段后缀为 `Ms`。沿用 [Playback.Percentile](../bench/Playback.cs) 的 Hyndman–Fan 第 7 型算法，在从零开始的 (n−1) × p 位置按相邻值线性插值，单样本取自身。旧的最近秩结果需从原序列重算才能并列。

|报告阶段|原字段|同步调用范围|
|---|---|---|
|project.seek|seekTicks|工程 Seek，包括候选构建、稳定化、发布与旧会话回收|
|single.seek|seekTicks|单会话 Seek，重建世界，尚未推进|
|single.stabilize|stabilizeTicks|单会话显式稳定 120 步，与 Seek 之间有姿态和顶点读取|

构造、验证、推进、末次关闭与 JSON 输出均在计时区间外。各阶段单列，不相加替代工程回跳。跨版本对照保持输入、硬件、构建、预热和样本数一致，按同一路径严格串行 ABBA。这里不测冷启动、内部各子阶段独立耗时、分配、GC、GPU 或长跑。

### 离线核算 CPU 窗口

在 PowerShell 7 中运行 Test-CpuWindow.ps1 可查看合成输入和反例。Measure-CpuWindow.ps1 -Windows $windows 只读调用者给出的连续窗口，不启动进程、不查询设备。调用者先独立核对清单、进程身份、启动和退出，确认计数器覆盖同一处理器组、同一可用核数。每窗传 kind（idle 或 run）和共用的 left、right 端点。端点含 FILETIME 的 time、单调时钟 qpc 与频率 hz、有效处理器数 processors、GetSystemTimes 的 idle/kernel/user 及常驻采集与见证进程 runner/receiver。运行窗另传 driver、child 的独立终态。各进程用 pid、created、exited（存活为 0）、kernel、user，时间字段除单调时钟外均为整数 100 ns。

整机容量为内核增量（已含空闲）加用户增量。用单调时长乘核数交叉核对，容量和墙钟相对单调时长的误差预算各 2%，用秒级窗口，过短或时基不一致返回 unknown。总忙仅供诊断。按进程自身 CPU 时间分别扣一次父、子全寿命及两辅助进程同窗增量。剩余包含共享服务、计数粒度和端点偏差，不能精确归因。出现重复、断链、缺项或负余额时整列未知，不补零。不得把子树汇总再当成父进程自身值。

原整窗协议的预检、运行、退出后和离线验收都传入从首个参考窗开始的完整序列。每次检查输出数量、每窗 state=accounted 和末行 withinSpan=true。spanPoints 是当前类别截至本窗的剩余 CPU 占比极差，空闲只比空闲，运行只比运行。两类各自不超过 10 个百分点才满足跨度要求，保留原始占用，不设 CPU 绝对上限。单窗跨度为零，不能代替完整计划。未知不得当成可比。仍须核对供电、GPU、项目独占、工作量、首尾漂移与进程间重复性。核算成功本身不签发合格凭据。

时基误差恰为 ±2% 或同类跨度恰为 10 个百分点均在界内。容量、墙钟和跨度用原始整数交叉相乘比较，不从已取整的百分比相减。spanPoints 从精确差值向上取至小数点后 26 位，验收读取 withinSpan。

### 工程回跳的分段校准

仅 Windows 单处理器组的纯 A 计划可选 `phaseRows`。限定 project.seek 和 p50Ms，count 必须是 warmup 加三倍 phaseRows。未指定或为零沿用原协议。每槽预热后依次执行等长前参考、主段和后参考。只取主段作跨进程指标。例为前 2400 行预热，随后每段 3000 行，共 11400 行，主段为零起下标 [5400,8400)。普通 report 仍保留全列，audit-witness 核全部行及四界旁证摘要。两者均不能独立签发可比结论。

原批准启动器在该计划下通知子进程取四次行间快照，结束时保存 `<token>.exposure.json`。独立见证需绑定原流、旁证、槽序、PID 与创建代次和全寿命 CPU。每段涵盖构造、断言、推进、序列化等工作。段内墙时和子进程 CPU 均不能解释成纯 Seek。每段保留原值、Seek 总和、p50、p95、最大值及每 30 行中位，不剔除慢点。

短合成计划可用每段 2 行检验计划格式和原流绑定。分段核算另要求每段至少 60 行，且行数能被 3 整除，供首末各 30 行和三等分检查使用。短计划通过格式校验不能证明工作量满足核算条件。

离线运行 `Test-Exposure.ps1`。按槽序向 `Measure-Exposure.ps1 -Slots $slots -Warmup 2400 -PhaseRows 3000 -Hz 10000000` 传 index、token、全列 ticks、exposure 对象和对应运行 window。调用方另核连续端点、实物、供电、GPU、独占和工作等价。每次读取最多 10 ms，右端最早减左端最迟为时长下界，反之为上界。容量和墙钟须在整个区间满足 2%。从运行窗左端（子 CPU 为零）到第一界、每对相邻界、末界到子进程退出后的右端都须满足系统计数单调、空闲增量不超过内核增量、子 CPU 增量不超过总忙。分项采样不保证同步，只核合计与计数类型，矛盾时仅作诊断。各段只扣本段子 CPU，辅助开销未知，用整个运行窗辅助总量界定最坏情形，不重复实扣。全运行窗间和全部段间的余额跨度各须在 10 个百分点内。静段单列作干扰诊断，不能沿用整窗协议跨类累计的 withinSpan 作运行结论。

三段内以及四个进程主段之间分别核 CPU、墙时和 Seek 中位的极差/中位 ≤15%。墙时用最大上界减最小下界除以下界中位证明通过，反向界仍超标才确认噪声。主段首末 30 行中位差与三等分中位极差各不超过主段中位的 15%，前后两对进程中位差不超过全组中位的 10%。已观测主中位极差除以最大值超 15% 可提前止损。invalid 表示身份或结构不符，diagnostic 表示暴露不可比或不确定，noise 表示观察到不稳定。incomplete 不可提前通过，consistent 仍需外封与其他门槛。不得拼批或把同版校准当成 ABBA。
