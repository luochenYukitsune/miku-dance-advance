# 物理步进计时

用与 PerfBench 程序相同版本的源码运行。准备步骤在新缓存里编译一份带计时记录的 `Mmd.Modern.Physics.dll`，并将其装入 PerfBench 的私有副本。所需工具为可构建本仓库的 .NET SDK 和 Python 3.9+。已有的 Release PerfBench 程序及其运行时依赖应在同一目录。

```powershell
$tool = 'tools/perf/step-timing/measure.py'
python $tool prepare --bench $bench --cache $cache
$profiled = Join-Path $cache 'step-timing/app/PerfBench.dll'
$slot = 0
foreach ($solver in 'Bullet','BepuMmd','BepuMmd','Bullet') {
    $slot++
    python $tool run --bench $profiled --model $model --characters 1 --solver $solver --out (Join-Path $out "$slot-$solver")
    if ($LASTEXITCODE) { throw "第 $slot 组未完成" }
}
```

`$bench` 指向原始 PerfBench.dll，`$cache`、`$out` 分别是构建缓存与结果目录。每次 prepare 使用新的缓存前缀，每组 run 使用新的结果子目录。参数 `--source-root` 可显式选择源码检出目录，`--dotnet` 可指定 SDK 程序。单次 run 默认预热 120 帧、采样 180 帧、跳帧 5 次，30 Hz 播放，物理 120 Hz。调整 `--characters`、`--model`、`--warmup`、`--frames`、`--seeks` 或 `--size` 可复测不同负载。

原始播放结果及逐步跟踪分别在 `play.json` 和 `steps.csv`。工具依据播放采样 UTC 窗口剔除预热、初始化与跳帧内的步进，只在每帧四次调用的总数及分配/时间嵌套关系通过校验后写出 `stats.json`。

| 指标 | 边界 |
|---|---|
| `worldStepMs` | 每个固定步从调用具体后端的 `Step` 到返回，包含跨到原生 Bullet 的调用成本与 BEPU 调度成本 |
| `sharedStepMsPerFrame` | 四次 `SharedCharacterPhysicsSession.Step` 耗时之和，含准备、数值求解和骨骼读回 |
| `pairedFrameStages` | 按播放帧顺序配对四个固定步，再分别统计纯求解、共享同步和共享调用之外的耗时。另列姿态最慢的 5% 帧（编号从 1 开始，不足一帧向上取整）及这些帧的分段均值 |
| `poseMs` / `frameMs` / `seekMs` | 原 PerfBench 的姿态推进、整帧与跳帧分布，单位 ms |
| `allocatedBytesPerFrame` | 总计取进程各线程分配。求解和同步只计调用线程；其余包含公共管线、工作线程与测量开销 |
| `collections` | 播放窗口内 Gen0/1/2 回收次数 |
