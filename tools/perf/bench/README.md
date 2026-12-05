# PerfBench 无头性能基准工具

对应设计文档第 5.0 节的可重复无头性能测量与 ABBA 对照工具。仅引用公开产品 API，内部统计字段通过反射按名读取并在缺失时跳过，可在未改基线（`c6f86ad`）与合并 `t01`–`t09` 后的集成分支上不改代码直接编译运行。

- **模型与资产**：通过命令行参数传入本地路径（如 `<local-assets>\characters\...`、`<local-assets>\stages\...`、`*.vmd`），绝不拷入仓库。
- **缓存隔离**：每个场景配置独立进程运行；冷打开测试在输出目录下的独立目录设置 `MMD_DXC_CACHE`、`LOCALAPPDATA`、`MMD_SHADER_CACHE`、`MMD_FXC_CACHE`、`MMD_PSO_CACHE`，绝不删除或改写共享 `.dev-cache\dxc-shader-cache`。

## 环境与编译

```powershell
$ErrorActionPreference = 'Stop'
. <workspace>\tools\env.ps1
$env:ModernCacheRoot = "$env:MDA_WORKSPACE\.dev-cache\perf-bench"
$env:TEMP = "$env:ModernCacheRoot\tmp"; $env:TMP = $env:TEMP
$env:MDA_WORK_ROOT = "$env:MDA_WORKSPACE\work\mda-work\perf\20261119\bench"
$env:MMD_FFMPEG_PATH = "$env:MDA_WORKSPACE\.dev-cache\ffmpeg-i18n\bin\ffmpeg.exe"
$env:MMD_FFPROBE_PATH = "$env:MDA_WORKSPACE\.dev-cache\ffmpeg-i18n\bin\ffprobe.exe"
New-Item -ItemType Directory -Force -Path $env:TEMP, $env:MDA_WORK_ROOT | Out-Null

Set-Location "$env:MDA_WORKSPACE\wt-perf-t00-bench"
& $env:MDA_DOTNET_EXE restore tools\perf\bench\PerfBench.csproj --locked-mode
& $env:MDA_DOTNET_EXE build tools\perf\bench\PerfBench.csproj -c Release --no-restore -m:3
```

## 单次命令

```powershell
$bench = "$env:ModernCacheRoot\bin\PerfBench\Release\net10.0\PerfBench.dll"

# 1. 采集机器信息（CPU、逻辑核、能效类、GPU 与驱动、OS、.NET、SourceCommit）
& $env:MDA_DOTNET_EXE $bench machine --out "$env:MDA_WORK_ROOT\machine.json"

# 2. 单场景播放（含打开到首帧、流水线播放、串行 submit-to-fence、跳帧与 GC）
& $env:MDA_DOTNET_EXE $bench play `
  --model "<local-assets>\characters\char1.pmx" `
  --characters 1 --gi off --size 960x544 --warmup 60 --frames 300 --serial-frames 60 --seeks 3 `
  --out "$env:MDA_WORK_ROOT\play.json"

# 3. 冷/热打开到首帧（仅跑到首帧完成；冷跑前设置空缓存目录）
& $env:MDA_DOTNET_EXE $bench open --model "<pmx>" --characters 1 --gi off --size 960x544 --tag cache=cold --out "$env:MDA_WORK_ROOT\open-cold.json"

# 4. 真实 FFmpeg 导出短片段
& $env:MDA_DOTNET_EXE $bench export --model "<pmx>" --characters 1 --gi off --size 960x544 --export-frames 60 --export-start 0 --export-fps 30 --out "$env:MDA_WORK_ROOT\export.json"

# 5. 汇总目录与对比两个结果目录（生成 JSON + Markdown delta 对照表）
& $env:MDA_DOTNET_EXE $bench summarize --dir "$env:MDA_WORK_ROOT\run-a" --out "$env:MDA_WORK_ROOT\run-a\summary"
& $env:MDA_DOTNET_EXE $bench --compare "$env:MDA_WORK_ROOT\run-a" "$env:MDA_WORK_ROOT\run-b" --out "$env:MDA_WORK_ROOT\compare"
```

导出区间使用 30 Hz 的 MMD 源帧，起点包含、终点排除。例如 `--export-start 17 --export-frames 30 --export-fps 60` 采样源帧区间 [17, 47)，输出一秒、60 帧 HEVC。结果同时记录源区间、输出帧数和实际刚体后端。

可选参数：`--prop-model <道具.pmx>`（未指定时复用首个 `--model`）、`--props <N>`（生成 `N` 个冻结/非物理附属道具并通过单级与 2 级链式外亲挂载到角色骨骼）、`--pmm-controls`（基于当前多角色与道具合成 `ScenePmmControlState`，含角色/链式/地面 `-2` 外亲切换、重力曲线与物理开关轨道）、`--stage <场景.pmx>`、`--vmd <动作.vmd>`（可多次传入，未传时自动合成确定性舞蹈动作；短于目标帧数时自动循环）、`--physics independent|shared|off`、`--switch name=value`、`--bone-audit <matrices.bin>`（按帧输出各演员与道具世界骨骼矩阵以做比特级一致性校验）、`--frame-timing`（开启阶段剖析；注意开启诊断监听器会强制串行求值，测稳态并行吞吐时应关闭此开关）。

使用 `--solver Bullet` 或 `--solver BepuMmd` 在同一场景比较求解器。省略 `--solver` 或传入 `HostDefault` 时，基准场景按新工程默认值创建 MMD BEPU 2.4.0。`--physics independent|shared|off` 控制角色各自建世界、共用世界或关闭物理。在启用物理的场景中加入 `--coupled-soft-bodies` 可测刚体与 PMX 软体的双向作用。成功运行的 JSON 用 `rigidBackend` 记录实际创建的后端，未创建刚体世界时为 null。每个求解器使用独立的结果目录，再用 `compare` 比较相同场景。

## ABBA 交错驱动脚本（`Run-Matrix.ps1`）

### 1. 快速冒烟（1 角色、GI 关、960×544）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\perf\bench\Run-Matrix.ps1 `
  -Models @("<local-assets>\characters\char1.pmx") `
  -OutDir "$env:MDA_WORK_ROOT\smoke" -Smoke
```

### 2. 基线（`c6f86ad`）vs 集成分支完整 ABBA 矩阵

将 `-BaselineRepo` 指向未改基线 `c6f86ad` 所在工作树，`-CandidateRepo` 指向合并了 `t01`–`t09` 的集成工作树。脚本会自动把 `PerfBench.csproj` 分别针对两个分支的 `src/` 编译到独立缓存，按 `A / B / B / A` 顺序跑完 1/3/5 角色 × GI 关/开 × 960×544/1920×1080 ×（`play` + `open-cold` + `open-warm` + `export`），最终输出各自 `summary.{json,md}` 与 `compare.{json,md}`：

```powershell
$models = @(
  "<local-assets>\characters\char1.pmx",
  "<local-assets>\characters\char2.pmx",
  "<local-assets>\characters\char3.pmx",
  "<local-assets>\characters\char4.pmx",
  "<local-assets>\characters\char5.pmx"
)
$stage = "<local-assets>\stages\stage.pmx"

powershell -NoProfile -ExecutionPolicy Bypass -File tools\perf\bench\Run-Matrix.ps1 `
  -BaselineRepo "$env:MDA_WORKSPACE\wt-perf-baseline" -BaselineName "baseline-c6f86ad" `
  -CandidateRepo "$env:MDA_WORKSPACE\wt-perf-integration" -CandidateName "candidate-integrated" `
  -Models $models -Stage $stage `
  -Characters @(1, 3, 5) -Gi @('off', 'on') -Sizes @('960x544', '1920x1080') `
  -Rounds 2 -OutDir "$env:MDA_WORK_ROOT\compare-c6f86ad-vs-integrated"
```

也可直接传入预先编好的 `-BaselineDll` 与 `-CandidateDll`，或加 `-Vmd @("<motion.vmd>")` 指定外部动作文件。

## 指标说明

表情一致性可在独立的 `play` 轮次加 `--morph-audit morph.bin`。每帧先写完整 CPU 顶点流（含 UV）的 SHA-256，再写变形区间数。每个区间记录起始顶点、顶点数、GPU 表情索引数（-1 表示无表情），存在表情时再写升序索引、位置偏移和 UV 偏移三段原始字节的合并 SHA-256。整数为小端 int32，摘要为 32 个字节。相同模型和动作可直接对比整份文件。此选项会强制生成 CPU 顶点，帧耗时应取关闭审计的单独轮次。

- **姿态求值（`play.poseMs`）**：每源帧 `SceneAnimationSession.Advance` 的 P50 / P95 / P99（含动画、IK、物理、场景合并）。
- **渲染 CPU 录制（`play.renderCallMs` / `play.stat.RecordCpuMilliseconds`）**：宿主 `Render` 调用时长与渲染器统计的录制 CPU 时长。
- **GPU 帧耗时**：若公开 `Statistics` 暴露时间戳字段（`GpuFrameMilliseconds` / `GpuMilliseconds`）则直接读取，否则以串行 `serial.submitToFenceMs`（提交到完整围栏等待）作为 GPU 耗时代理。
- **完成帧与帧率（`play.frameMs` / `play.fps`）**：流水线播放下完整帧间隔 P50 / P95 / P99 与批量实测 FPS。
- **GC（`play.gc.*`）**：窗口期内每帧托管分配字节，以及每百帧 Gen0 / Gen1 / Gen2 回收次数。
- **冷/热打开与跳帧（`open.toFirstFrameMs` / `seek.ms`）**：从工程模型载入、会话/物理初始化、设备创建到首帧完成耗时；跳帧含 `Seek` + 物理稳定 + 渲染完成。
- **导出（`export.run0` / `export.run1`）**：同进程连续两次真实 FFmpeg HEVC 软件编码导出的总耗时、平均帧率及跳过前 1/4 启动区间的稳态帧率。

[物理步进计时](../step-timing/README.md)提供共享世界与后端固定步的独立耗时和调用线程分配统计。

## 刚体耐力与世界释放

`soak` 在真实 PMX 的共享世界上顺序推进指定帧数。使用固定种子，每 30～60 帧随机跳转，每第四次回到零帧。每 180 帧移除并重新绑定一名角色，每 120 帧关闭一名角色物理并于三帧后恢复。工具检查编辑后的世界成员、时钟、每次推进后的全部角色骨矩阵和已注册刚体的 16 个矩阵元素。JSON 保存操作、逐帧姿态耗时、180 帧窗口 P50/P95 和进程内存采样。姿态计时仅包含 `Advance` 调用，跳转、编辑和有限值扫描位于计时范围外。

`world-cycles` 独立装载第一份 PMX 的刚体定义，每轮建立一个共享世界，加入指定数量的角色、推进四个固定步，再释放。首次预热后每轮执行两次完整 GC，中间等待终结器。全部轮次回收通过后，JSON 记录世界与后端能否被回收、托管存活字节、堆大小、Working Set、Private Bytes、句柄数和各代 GC 次数；若任一轮在完整 GC 后仍有世界或后端强可达，`WorldCycles` 会抛出异常，CLI 输出仅含 `error` 字段的失败 JSON（不包含此前已采集的 `memory` 曲线）并以非零退出码结束。单人和多人分别开独立进程运行，报告内存曲线时保留运行时首次扩容的影响。

```powershell
foreach ($actors in 1,3) {
    dotnet $bench soak --model $model --characters $actors --physics shared --solver BepuMmd --warmup 120 --frames 3600 --seed 2718 --out "$out/soak-$actors.json"
    dotnet $bench world-cycles --model $model --characters $actors --solver BepuMmd --cycles 60 --out "$out/world-cycles-$actors.json"
}
```
