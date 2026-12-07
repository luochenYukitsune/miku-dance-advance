# 用 BEPU 重写 MMD 物理后端的可行性

> 历史对齐说明：本文为 `BepuMmd` 立项前期的可行性调研。当前产品中，新建工程已默认使用 `BepuMmd` 全物理后端，而导入的原版 `.pmm` 与继承默认值的 v2–v9 历史工程保留 Bullet 2.75；详见 [BepuMmd 全物理默认后端验收](bepu-full-default-acceptance.md)。

调研基线为 2026-12-03 的 `f180054`。**建议从零做一个可与现行 Bullet 并排验证的 BEPU 角色刚体后端。第一个要回答的问题，是同一段动作下，发链或裙摆的多轴摆动能否达到项目要求。** 求解器可以通过现有接口接入，BEPU 也提供实现专用约束的公开 API。工程量主要取决于 PMX 关节、接触和刚柔体交互的目标表现。现行 Bullet 2.75 提供可执行的产品对照，早期 BEPU 实验不计入新后端的完成度。[项目后端接口](../../src/Mmd.Modern.Physics/ICharacterPhysicsBackend.cs) · [产品物理工厂](../../src/Mmd.Modern.Physics.Runtime/ProjectPhysicsRuntime.cs) · [BEPU 自定义约束注册](https://github.com/bepu/bepuphysics2/blob/v2.4.0/BepuPhysics/Solver.cs#L290-L317)

## 模型实际依赖什么

用本次构建的 `PmxReader.Read` 只读解析本地验证集的全部 18 个 PMX。18 个读入成功，0 个失败，按文件 SHA-256 去重后仍为 18 个。下表按文件及其记录计数，同一角色的不同版本可能共享骨架。[PMX 读取入口](../../src/Mmd.Modern.Formats/PmxReader.cs) · [字段与关节类型](../../src/Mmd.Modern.Formats/PmxModel.cs)

| 观测项 | 数量 |
|---|---:|
| 含刚体和关节的文件 | 9 / 18 |
| 刚体 | 2,632 |
| 关节 | 3,901，全部为类型 0（弹簧六自由度），两端刚体索引均有效 |
| 至少两个旋转轴设置非零宽度、有限角区间的类型 0 关节 | 2,690 / 3,901（69.0%） |
| 至少一个旋转轴设置正角弹簧系数的关节 | 16 |
| 使用 PMX 2.1 软体的文件 / 使用正反弹系数的刚体 | 0 / 0 |

这里的有限角区间按每轴 `0 < upper − lower < 2π` 计数，固定角不计入。就这批素材，最有代表性的首轮实验是多轴限位在运动中的表现。PMX 2.1 的其他五种关节、布、绳和反弹应另外用可发布的合成夹具覆盖。这批文件只能说明本地样本分布。[PMX 到物理定义的映射](../../src/Mmd.Modern.Application/PmxCharacterPhysicsAdapter.cs) · [已有刚体夹具](../../tests/Mmd.Modern.Tests/Physics/BulletPhysicsTests.cs) · [已有软体夹具](../../tests/Mmd.Modern.Application.Tests/PmxSoftBodyTests.cs)

## 从哪里接入

| 边界 | 新后端要承担的行为 |
|---|---|
| 角色与动画 | 保留现有 PMX 尺寸、刚体与关节局部坐标、动画与物理骨骼的读写顺序。运动学刚体跟随骨骼，动态刚体回写骨骼，“物理＋骨对齐”保留动画平移并采用物理旋转。由会话管理 120 Hz 固定步，BEPU 接收一次明确的步进。[物理定义](../../src/Mmd.Modern.Physics/CharacterPhysicsDefinition.cs) · [角色会话](../../src/Mmd.Modern.Physics/CharacterPhysicsSession.cs) |
| 多角色与回放 | 一个共享世界允许角色互相碰撞。冻结、逐骨开关、替换角色和恢复运动应保留其他角色的动量。工程定位到目标帧可按目标姿态重建并预热，正式工厂默认预热 120 个子步，动画时钟不前进。保留 PMM 重力、地面和控制轨道。[共享世界](../../src/Mmd.Modern.Physics/SharedCharacterPhysicsSession.cs) · [姿态初始化](../../src/Mmd.Modern.Application/SceneAnimationSession.Initialization.cs) · [PMM 播放测试](../../tests/Mmd.Modern.Application.Tests/PmmSharedPhysicsTests.cs) |
| 刚体、接触与关节 | 实现球、盒、胶囊、碰撞组与双向掩码、惯量、阻尼、摩擦和反弹。类型 0 的欧拉角顺序、局部坐标、轴锁定与弹簧需要直接对照当前求解器。骨骼回写前的 MMD 关节过伸回拉另有阈值和清速度规则，在高速转身或跳帧时会影响链尾。[项目 Bullet 桥接](../../native/Mmd.Modern.Bullet/mmd_bullet.cpp) · [六自由度求解](../../third_party/bullet-2.75/src/BulletDynamics/ConstraintSolver/btGeneric6DofConstraint.cpp) · [过伸回拉夹具](../../tests/Mmd.Modern.Tests/Physics/MmdPhysicsPullTests.cs) |
| PMX 2.1 软体 | 独立软体读取刚体代理；同世界耦合还要让普通锚点的反作用传给实际刚体，并按顺序处理 Near 锚点、冻结和恢复。三角网或绳索的节点最终要写回正确的全局顶点，含法线及描边。候选设计需覆盖这两条路径。[软体定义](../../src/Mmd.Modern.Physics/SoftBodyDefinition.cs) · [耦合回写](../../src/Mmd.Modern.Application/PmxCoupledSoftBodyPlayback.cs) · [锚点与冻结夹具](../../tests/Mmd.Modern.Tests/Physics/CoupledBulletTests.cs) |

### BEPU 的版本与实现选择

- **版本。** 本次查到的 NuGet 稳定版为 2.4.0，包目标为 .NET 6，许可为 Apache-2.0。2.5.0-beta.33 的包目标为 .NET 8，发布说明列有会改变运动表现的凸接触摩擦修正。项目目标为 .NET 10。建议先固定稳定版建立可复现的数值基线，若采用预发行版，用同一批接触和轨迹夹具独立验收。[官方版本索引](https://api.nuget.org/v3-flatcontainer/bepuphysics/index.json) · [2.4.0 包](https://www.nuget.org/packages/BepuPhysics/2.4.0) · [2.5.0-beta.33 包](https://www.nuget.org/packages/BepuPhysics/2.5.0-beta.33) · [摩擦变更](https://github.com/bepu/bepuphysics2/releases/tag/2.5.0-beta.33) · [许可](https://github.com/bepu/bepuphysics2/blob/v2.4.0/LICENSE.md) · [项目目标框架](../../Directory.Build.props)
- **多轴关节。** 单轴平移限位和扭转限位可用于建立最小对照。多轴同时旋转时，需要验证 BEPU 的角度定义能否复现 PMX 关节行为。若组合约束偏差明显，2.4.0 支持在引擎库外注册双刚体约束并实现自己的速度求解及暖启动，可直接实现所需旋转顺序、限位和弹簧。BEPU 弹簧参数是频率与阻尼比，角弹簧还应测相同质量、不同转动惯量的响应。[扭转限位](https://github.com/bepu/bepuphysics2/blob/v2.4.0/BepuPhysics/Constraints/TwistLimit.cs) · [弹簧设置](https://github.com/bepu/bepuphysics2/blob/v2.4.0/BepuPhysics/Constraints/SpringSettings.cs) · [官方双刚体约束实现](https://github.com/bepu/bepuphysics2/blob/v2.4.0/Demos/Demos/Characters/CharacterMotionConstraint.cs#L393-L485)
- **接触与软体。** 接触回调能过滤碰撞对并设置成对材质。BEPU 的推测接触模型没有直接对应 PMX 恢复系数的字段，需要用不同入射速度和材质组合比较反弹高度。官方布料示例用节点与距离、面积约束构造布料；它提供实现路径，PMX 的固定点、自碰撞、锚点、绳索拓扑和刚体反向反馈仍需项目实现与验证。[材质与反弹 FAQ](https://github.com/bepu/bepuphysics2/blob/v2.4.0/Documentation/QuestionsAndAnswers.md#L86-L94) · [接触回调](https://github.com/bepu/bepuphysics2/blob/v2.4.0/BepuPhysics/CollisionDetection/INarrowPhaseCallbacks.cs) · [官方布料示例](https://github.com/bepu/bepuphysics2/blob/v2.4.0/Demos/Demos/ClothDemo.cs#L119-L207)

## 建议的第一轮实验与切换条件

1. **先做一条发链。** 一个跟随头骨的运动学刚体带动多节动态刚体，使用不对称多轴限位，配一段转头、急停、回正的动作，再加肩部碰撞体。Bullet 与新 BEPU 走同一会话、同一初姿和固定步。先试内置约束，输出链尾轨迹、逐节旋转角差、穿透深度、首次摆幅与衰减时间；再用真实角色的同类动作做目视对照。若偏差集中在多轴限位，用专用六自由度约束重复实验。限位、碰撞掩码及骨对齐等已有明确断言继续沿用。轨迹偏差以数据和画面对照决定可接受范围。[不对称关节与碰撞夹具](../../tests/Mmd.Modern.Tests/Physics/BulletPhysicsTests.cs) · [骨骼边界夹具](../../tests/Mmd.Modern.Tests/Physics/OriginalPhysicsBoneBoundaryTests.cs)
2. **再测工程规模。** 覆盖单人、多角色共享碰撞、跨帧定位、预览与离线导出。BEPU 的内部子步与缩短宿主时间步有不同的碰撞检测成本，应在固定宿主时钟下分别记录子步和迭代数。为性能工具加显式后端选择并输出实际后端名；现有 `--physics` 选择独立／共享／关闭。以当前已有并行碰撞与约束岛求解的 Bullet 为基线，固定输入串行跑 A/B/B/A，记录物理步进及整帧 P50/P95、分配和轨迹偏差。当前没有新后端的性能数据。[基准入口](../../tools/perf/bench/Scene.cs) · [现行 Bullet 实现](../../native/Mmd.Modern.Bullet/mmd_bullet.cpp) · [BEPU 子步指南](https://github.com/bepu/bepuphysics2/blob/v2.4.0/Documentation/Substepping.md) · [稳定性指南](https://github.com/bepu/bepuphysics2/blob/v2.4.0/Documentation/StabilityTips.md)
3. **最后决定正式默认值。** 完成类型 1–5、独立和双向软体以及长时间重复回放验收。旧工程可能将求解器留为 `HostDefault`，编辑器导入 PMM 会显式选择 Bullet，PMM 本身也无法记录 BEPU 选择。建议按工程版本固定旧工程的回放策略，新工程在验收后选择新默认值；待软体也能由 BEPU 承担，再调整原生库打包和 CI。[工程读取](../../src/Mmd.Modern.Application/SceneAnimationProjectStore.cs) · [PMM 导入](../../src/Mmd.Modern.App/EditorProjectInterchange.cs) · [PMM 导出兼容性](../../src/Mmd.Modern.Application/Formats/PmaPmmCompatibility.cs) · [发布校验](../../scripts/ci-package-installer.ps1)

## 本次验证范围

以下为 `f180054` 上的既有用例。运行时使用工作区便携环境和任务分支专用的 `ModernCacheRoot`。三次测试的筛选和命令列在下方。

| 运行 | 通过 | 失败 | 跳过 | 证明范围 |
|---|---:|---:|---:|---|
| Bullet 刚体、过伸回拉、共享与耦合软体 | 55 | 0 | 0 | 当前产品刚体与耦合行为的基线 |
| 工程姿态初始化、PMM 共享播放、PMX 软体与耦合 | 72 | 0 | 0 | 现有应用层行为，含受控测试后端 |
| 早期 BEPU 锁定轴、运动学目标及当前工厂 | 42 | 0 | 0 | 既有原型与路由检查，新后端验收另计 |

从工作树根目录执行，`$env:MDA_DOTNET_EXE` 由外层工作区的 `tools/env.ps1` 设置。第一次命令也给第二次的 `--no-build` 准备了输出。本次未实现候选后端，也未运行双引擎轨迹对照或性能基准。

```powershell
& $env:MDA_DOTNET_EXE test tests/Mmd.Modern.Tests/Mmd.Modern.Tests.csproj -c Release -p:RestoreLockedMode=true -p:MdaStageBundledStylePlugins=false --filter 'FullyQualifiedName~PhysicsLockedJointTests|FullyQualifiedName~PhysicsKinematicTargetTests|FullyQualifiedName~ProjectPhysicsRuntimeTests'

& $env:MDA_DOTNET_EXE test tests/Mmd.Modern.Tests/Mmd.Modern.Tests.csproj -c Release --no-build --filter 'FullyQualifiedName~BulletPhysicsTests|FullyQualifiedName~MmdPhysicsPullTests|FullyQualifiedName~CoupledBulletTests|FullyQualifiedName~SharedCharacterPhysicsTests'

& $env:MDA_DOTNET_EXE test tests/Mmd.Modern.Application.Tests/Mmd.Modern.Application.Tests.csproj -c Release -p:RestoreLockedMode=true --filter 'FullyQualifiedName~ProjectPoseInitializationTests|FullyQualifiedName~PmmSharedPhysicsTests|FullyQualifiedName~CoupledSoftBodyTests|FullyQualifiedName~PmxSoftBodyTests'
```
