# BEPU 角色刚体首轮对照

> 历史对齐说明：本文为 `BepuMmd` 早期原型阶段记录（当时正式默认仍为 Bullet 2.75）。当前版本中，新建工程已默认使用 `BepuMmd` 全物理后端，而导入的原版 `.pmm` 与继承默认值的 v2–v9 历史工程保留 Bullet 2.75；详见 [BepuMmd 全物理默认后端验收](bepu-full-default-acceptance.md)。

后续角锁修正、PMX 关节 2–5、恢复系数和九模型复核见[第二轮实测](bepu-rigid-round2-2026-12-03.md)。

基于 `f180054` 新增的 `BepuMmd` 已能驱动真实 PMX 角色。合成发链比旧原型更接近 Bullet，但真实角色的一条横向连接骨链会向另一侧摆动，完整回放的长帧耗时也有差距。建议保留显式选择，把这条骨链作为下一轮兼容实验的重点。正式默认值仍为 Bullet 2.75。[前期调研](bepu-physics-feasibility-2026-12-03.md)

## 实现与使用

在项目设置中显式选 `ProjectPhysicsBackend.BepuMmd`，或通过插件项目设置使用 `WorkspacePhysicsBackend.BepuMmd`。编辑预览和导出使用同一个项目物理工厂。工程保存后会记住选择，原版 PMM 的导出预检会报告该设置无法表达。旧的 `Bepu` 值仍指向早期原型。[项目物理工厂](../../src/Yukiori.Physics.Runtime/ProjectPhysicsRuntime.cs) · [项目设置](../../src/Yukiori.Application/ProjectSettings.cs) · [PMM 预检](../../src/Yukiori.Application/Formats/PmaPmmCompatibility.cs)

新后端通过 BEPU 2.4 的公开接口注册了双刚体角约束。它按两个局部坐标系重算 PMX 欧拉角与三条求解方向，覆盖非对称限位、固定轴、自由轴、跨 ±π 边界和俯仰奇点。**本首轮原型阶段**，类型 0 支持正刚度弹簧，类型 1 使用六自由度限位；球、盒、胶囊、地面过滤、运动学接触、刚体冲量、共享世界增删和关节过伸回拉均已接入既有角色会话，世界重新初始化失败时原来的世界和动量仍可用。[角约束](../../src/Yukiori.Physics.Bepu/PmxBepuJoint.Euler.cs) · [原生对照](../../native/Mmd.Modern.Bullet/mmd_bullet.cpp) · [后端与世界生命周期](../../src/Yukiori.Physics.Bepu/MmdBepuPhysicsBackend.cs)

**首轮原型（`f180054` 当时）**将支持范围限定为角色刚体 0–1 关节：当时类型 2–5 的关节会在建世界时报告不支持，BEPU 接触尚未映射 PMX 恢复系数，且仅支持正刚度弹簧。这些首轮限制已由后续提交补齐（当前已支持 0–5 关节、恢复系数与带符号弹簧，独立软体仍由 Bullet 计算，双向耦合软体须选 Bullet，有限地面覆盖以原点为中心的 50,000 × 50,000 PMX 单位）；详见[第四轮评审报告](bepu-rigid-round4-acceptance.md)与[后端说明](../../src/Yukiori.Physics.Bepu/README.md)。[世界与诊断](../../src/Yukiori.Physics.Bepu/MmdBepuPhysicsBackend.World.cs) · [接触过滤和材质](../../src/Yukiori.Physics.Bepu/MmdBepuPhysicsBackend.Contacts.cs)

## 实验一：转头、急停与肩部碰撞

四节各长 0.9 PMX 单位的胶囊发链挂在头部一侧，连接处施加三轴非对称限位，与球形肩膀发生接触。三个后端各跑一次允许碰撞和一次屏蔽碰撞。每秒 120 步，共 360 步。第 24 步开始转头，第 48 步急停，第 108 步开始回正，第 132 步回到中立姿态。会话逐步回写骨骼，发梢位于最后一节刚体之外。位置误差统计第 25–360 步，取三维欧氏距离的均方根。穿透量由胶囊中心线与肩球的距离计算。[夹具与几何](../../tests/Mda.Integration.Tests/Physics/BepuHairChainScene.cs) · [统计与断言](../../tests/Mda.Integration.Tests/Physics/BepuHairChainTests.cs)

| 指标 | Bullet 2.75 | 早期 BEPU | 新 BEPU |
|---|---:|---:|---:|
| 发梢位置相对 Bullet 的 RMS，PMX 单位 | 0 | 0.641 | 0.157 |
| 发梢位置相对 Bullet 的最大误差 | 0 | 1.223 | 0.347 |
| 末节相对 Bullet 的姿态 RMS | 0° | 48.52° | 20.86° |
| 首次急停后发梢相对急停瞬间的最大位移 | 0.577 | 1.072 | 0.723 |
| 允许肩碰时的最大穿透，PMX 单位 | 0.0222 | 0.00335 | 0.00270 |
| 屏蔽肩碰时的最大穿透，PMX 单位 | 0.499 | 0.500 | 0.490 |

三个后端在关闭肩碰后均实际穿入肩部；截至第 360 步，都还没有持续回到发梢初始静止位置的 0.09 单位以内。重置新后端并重播时，361 个采样点的刚体、骨骼和链尾位置逐项一致。较小的穿透量只说明接触响应不同。[对照测试](../../tests/Mda.Integration.Tests/Physics/BepuHairChainTests.cs)

## 实验二：真实角色播放

只读打开本地样本中的 9 个含物理的 PMX，以一个角色、共享刚体世界、初始化预热、4 个播放预热帧和 12 个测量帧进行无头播放。9/9 都报告实际后端为新 BEPU，姿态有变化。样本覆盖 4–604 个刚体和 3–1,045 个关节。该检查验证了整角色加载与步进，更长的轨迹对照集中在以下一个角色。[场景构造](../../tools/perf/bench/Scene.cs) · [播放及骨矩阵采样](../../tools/perf/bench/Playback.cs)

详细角色有 324 个刚体、405 个关节、439 根骨骼。三个后端走同一 30 FPS 合成动作、同一 120 Hz 物理时钟和 120 步定姿初始化。播放预热 30 帧，再导出 90 帧骨世界矩阵。下表只统计绑定动态或动态对齐刚体的 277 根不同骨骼，共 24,930 个骨帧样本。旋转差取两姿态之间的最小旋转角。用最终构建在独立进程重跑，完整的 90 帧新后端矩阵流逐字节一致。

| 相对 Bullet 的偏差 | 早期 BEPU | 新 BEPU |
|---|---:|---:|
| 骨骼位置中位数 / P95，PMX 单位 | 0.0494 / 0.2344 | 0.0471 / 0.1839 |
| 骨骼位置 RMS / 最大值，PMX 单位 | 0.1998 / 5.5220 | 0.2322 / 5.4906 |
| 骨骼姿态中位数 / P95 | 3.03° / 22.37° | 1.80° / 19.02° |
| 骨骼姿态 RMS / 最大值 | 10.93° / 144.26° | 10.27° / 177.94° |

**偏差集中在一条带横向连接的轻质盒形刚体链。** 链尾三骨占新后端全部位置平方误差的 69.69%。逐关节还原局部角度后，可以看到 Bullet 和 BEPU 在允许区间内分别摆向相反侧，误差沿父子骨累积。177.94° 是末端骨骼的世界姿态差。接触与约束求解顺序各贡献多少，还需对同一拓扑分别启闭碰撞与横向连接才能定位。建议把这种结构做成第二个公开合成夹具，按局部限位、链尾轨迹与接触时刻分别对照。

同一角色另测了三个实例共享世界的播放和跳帧，以及单角色离线导出。多人场景成功推进并完成一次定位。导出通过产品 ExportCoordinator 和 FFmpeg 连续执行两次，两段 HEVC 均解码出 16 帧，320 × 180、30 FPS，两次均记录实际刚体后端为新 BEPU。[离线导出入口](../../tools/perf/bench/Export.cs)

## 实验三：单角色稳态耗时

同一角色在 320 × 180 的无窗口 D3D12 播放器中关闭 GI，保留产品默认分层编译。每个进程先预热 120 个播放帧，再测 180 帧。四个进程串行按 A/B/B/A 运行，计时期间关闭骨矩阵导出。表中是两轮各自的毫秒数。姿态求值包含应用层和物理，整帧包含渲染提交。[测量代码](../../tools/perf/bench/Playback.cs)

| 求解器 | 姿态 P50，ms | 姿态 P95，ms | 整帧 P95，ms |
|---|---|---|---|
| Bullet 2.75 | 4.99 / 5.00 | 5.89 / 5.69 | 6.32 / 6.05 |
| 新 BEPU | 4.54 / 4.78 | 6.67 / 6.89 | 7.01 / 7.29 |

这台机器上，新后端的姿态耗时中位数略低，长帧更慢。单角色数据不足以判断多人、软体或长片导出的性能。另一次串行对照试验比较了子步有效质量的缓存策略，两轮结果区间重叠，交付版本继续在速度迭代中计算。

## 复现与验证

从任务工作树根目录加载外层工作区的便携环境，指定本分支的独立缓存。生成合成发链采样只需该仓库和目前的 Bullet 原生测试依赖。设置 `MMD_HAIR_CHAIN_RESULTS` 后，测试会写出逐帧 CSV 与汇总 CSV，便于比较碰撞开关、各节姿态和恢复阶段。

```powershell
. ../tools/env.ps1
$env:ModernCacheRoot = Join-Path $env:MDA_WORKSPACE '.dev-cache/<task-cache>'
$env:MMD_HAIR_CHAIN_RESULTS = Join-Path $env:MDA_WORKSPACE '<local-evidence-dir>/hair'
& $env:MDA_DOTNET_EXE test tests/Mda.Integration.Tests/Mda.Integration.Tests.csproj -c Release -p:RestoreLockedMode=true --filter 'FullyQualifiedName~BepuHairChainTests'
```

最终物理与相关回归筛选通过 401、失败 0、跳过 0。应用层非 GPU 套件通过 1,887、失败 0、跳过 0。下方命令省略了本地日志重定向。主测试项目按默认配置暂存插件，以满足同一筛选中涉及材质的用例。

```powershell
& $env:MDA_DOTNET_EXE test tests/Mda.Integration.Tests/Mda.Integration.Tests.csproj -c Release --no-restore --filter 'Category!=Gpu&(FullyQualifiedName~Physic|FullyQualifiedName~Bepu|FullyQualifiedName~Bullet|FullyQualifiedName~SoftBody|FullyQualifiedName~Coupled|FullyQualifiedName~OriginalPhysicsBoneBoundaryTests)'
& $env:MDA_DOTNET_EXE test tests/Yukiori.Application.Tests/Yukiori.Application.Tests.csproj -c Release --filter 'Category!=Gpu'
```

本次基准工具的标准锁定还原遇到既有 `NU1004`。`PerfBench` 自己的锁文件缺少 D3D12 视图项目已有的插件契约项目引用。为复测而创建的临时 MSBuild 导入仅对 `PerfBench` 跳过读取和生成锁，产品项目继续按各自的锁还原，仓库依赖锁文件无改动。下面的命令从新的缓存也可构建基准工具。用 `$model` 指定自己的只读 PMX，用 `$out` 指定输出文件。

```powershell
New-Item -ItemType Directory -Force -Path $env:ModernCacheRoot | Out-Null
$targets = Join-Path $env:ModernCacheRoot 'BenchmarkRestore.targets'
@'
<Project>
  <PropertyGroup><RestoreLockedMode>true</RestoreLockedMode></PropertyGroup>
  <PropertyGroup Condition="'$(MSBuildProjectName)' == 'PerfBench'">
    <RestoreLockedMode>false</RestoreLockedMode>
    <RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>
    <NuGetLockFilePath>$(ModernCacheRoot)/unused-benchmark-lock.json</NuGetLockFilePath>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $targets -Encoding utf8
& $env:MDA_DOTNET_EXE build tools/perf/bench/PerfBench.csproj -c Release "-p:CustomAfterMicrosoftCommonTargets=$targets"
$bench = Join-Path $env:ModernCacheRoot 'bin/PerfBench/Release/net10.0/PerfBench.dll'
& $env:MDA_DOTNET_EXE $bench play --model $model --characters 1 --physics shared --solver BepuMmd --gi off --size 320x180 --warmup 120 --frames 180 --serial-frames 0 --seeks 0 --out $out
```

计时基线使用 `--solver Bullet`，每次使用独立输出文件。复现骨姿对照时将预热和采样改为 `--warmup 30 --frames 90`，增加 `--bone-audit <输出文件>`。基准 JSON 的 `rigidBackend` 记录实际创建的求解器。三人检查使用同一个 play 命令，将角色数设为 3，指定 `--warmup 4 --frames 12 --seeks 1`。导出检查使用 `export --characters 1 --physics shared --solver BepuMmd --size 320x180 --gi off --export-frames 16`，再传同一个模型、输出 JSON 和 `--ffmpeg`、`--ffprobe` 路径。合成夹具和仓库回归可以公开复现，真实 PMX 属于本地只读验证素材。
