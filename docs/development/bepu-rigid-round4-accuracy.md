# 第四轮刚体轨迹与可见轮廓归因

模型 8 第 63 帧的两张画面有 23,365 个前景像素只出现于一侧，占前景并集的 17.3618%。左侧马尾骨 224、231、222 合计贡献 **53.63%** 的轮廓加权屏幕位移。模型 1 的 **98.0136015°** 则出现在第 64 帧的右袖末端骨 143。它的父链中有两节分别形成 56.52° 和 32.53° 的局部朝向差。两例均使用第三轮固定归档和原生产品路径回放。

## 模型 8 的像素、顶点与关节

| 第 63 帧的观测 | 结果 |
|---|---:|
| 两侧前景并集 | 134,577 px |
| 仅 Bullet / 仅 BepuMmd 有前景 | 11,064 / 12,301 px |
| 异或像素中，以有前景一侧的表面几何命中 | 21,668 / 23,365，92.74% |
| 只有有前景一侧的几何命中 / 两侧几何都命中 | 20,179 / 1,489 px |
| 两侧几何都未命中 / 仅相反一侧的几何命中 | 1,690 / 7 px |
| 30,984 个顶点的屏幕位移 P50 / P95 / 峰值 | 0.00 / 11.24 / 56.99 px |
| 逐骨向量重组全部顶点的最大屏幕残差 | 0.000199 px |

BDEF 逐骨位移分解显示，骨 224、231、222 的有符号贡献分别为 24.78%、17.99%、10.86%。只取投影归属与两幅图像一致的 20,179 个异或像素时，三项分别为 25.01%、18.02%、10.96%。直接皮肤权重、父链累计权重和有符号位移是三个不同的统计量。这里的百分比均以位移计算。

| 关节 | 端点骨 | 两侧关节相对朝向差 | 两侧关节相对平移差 | 同帧观察 |
|---|---|---:|---:|---|
| 354 | 222 → 223 | 25.6° | 约 0.01 PMX | 两侧 Z 接近上限 25°。X 分别约 −20.4°、+5.2° |
| 355 | 223 → 224 | 22.2° | 小于 0.01 PMX | X 分别约 +28.5°、+7.2°。两侧锚距约 0.009 PMX |
| 361 | 230 → 231 | 0.60° | 约 0.01 PMX | 两侧 X/Z 均接近 −10°。末端的世界位移包含上游运动 |
| 366 | 210 ↔ 224 | 19.3° | 0.87 PMX | 横向连接。X/Y 作者限位 ±300° 规范化后为自由轴，Z 锁定 |

354、355、361、366 均未设置线性或角弹簧。关节 354/355 的锚点仍接近重合。两侧可在允许角范围内取得不同朝向，末端顶点会放大该差异。对这段 90 帧记录在 ±8 个整帧内作时间平移，354/355 的 X、Z 及 366 的 X、Y 均在零偏移处取得最低角度 RMS。单一时间偏移无法解释这些关节的两条轨迹。

模型 8 的 282 个刚体中有 238 个采用动态位置对齐模式。产品在骨反射时保留动画父链给出的平移，并取刚体旋转。逐关节表使用求解器的真实刚体锚点，顶点表使用最终骨与实际蒙皮。二者可交叉验证，不能直接把关节锚距当成对应骨或顶点的平移。

## 模型 1 的 98.01° 峰值

按第三轮原来使用的矩阵行归一化口径，遍历 277 个受驱动骨 × 90 帧，共 24,930 个角度。最大值为第 **64** 帧骨 **143** 的 **98.0136014566°**，同帧骨原点相距 0.365 PMX。其上游骨 127 及更高祖先在这一帧重合。

| 骨编号 | 两侧世界朝向差 | 两侧相对父骨的朝向差 | 对应刚体 |
|---:|---:|---:|---:|
| 138 | 11.99° | 11.99° | 225 |
| 139 | 18.84° | 7.77° | 226 |
| 140 | 10.42° | 21.68° | 227 |
| 141 | 13.13° | 7.20° | 228 |
| 142 | 67.62° | 56.52° | 229 |
| 143 | 98.01° | 32.53° | 230 |

真实刚体关节 313（228→229）和 314（229→230）的相对朝向差分别为 56.52°、32.53°，与最后两节骨的相对父骨角差一致。两条关节均无弹簧，X/Z 的作者上下限为 ±30°，Y 锁定。第 64 帧关节 313 的 Z 角为 Bullet −30.95°、BepuMmd +21.60°。其最大轴限超差分别为 0.95°、0.87°。314 的锁定 Y 角分别为 −6.11°、−0.67°。这一位置的 98.01° 是一串三维旋转合成后的世界朝向差，不能直接相加各节点角度，也不能由该数值推断某一个轴越限 98°。

模型 1 的四个既有图像帧中，第 **65** 帧轮廓差最大，为 7,747 / 90,307，即 8.5785%。6,824 个异或像素命中有前景一侧的填充几何，其中有 4,841 个只命中这一侧。骨 209、139、140、138 分别贡献 31.66%、23.32%、12.03%、9.44% 的轮廓加权位移，涉及腰带及右袖。37,757 个顶点的屏幕位移 P95 / 峰值为 7.91 / 34.82 px，逐骨重组最大残差 0.000182 px。第 65 帧的像素归因与第 64 帧的全局角度峰值分开报告。

## 公式、来源与测量边界

- **世界姿态角。** 沿用历史评分脚本，将两侧世界矩阵的三个旋转行各自归一化。令对应行点积之和为 `t`，计算 `acos(clamp((t−1)/2, −1, 1))`。这是三维旋转矩阵迹与旋转角的恒等式。父子朝向先去除各自父骨旋转，再用同一口径比较。局部关节角差另由归一化四元数的最短弧计算。
- **关节框架。** 项目采用行向量。先将两端作者局部框架乘以本端刚体世界变换，再计算 `B世界框架 × inverse(A世界框架)`。轴限诊断采用项目 6DoF 的 PMX Euler 约定。角限两端先各自规范化到 ±π，再处理关闭轴和完整圆周。原始 Bullet 2.75 Generic6Dof 实现的许可证署名为 Erwin Coumans，并记载 Francisco León 在 2007 年重构。BepuMmd 的 PMX 适配实现在本项目中。采样时刻为每个显示帧共享世界完成反射和拉回之后。记录覆盖 90 个显示帧，各推进四个固定子步。帧末超差不能替代每次速度迭代的冲量记录。[Bullet 2.75 原实现](../../third_party/bullet-2.75/src/BulletDynamics/ConstraintSolver/btGeneric6DofConstraint.cpp) · [PMX 角度与方向](../../src/Mmd.Modern.Physics.Bepu/PmxBepuJoint.Euler.cs) · [轴限规范化](../../src/Mmd.Modern.Physics.Bepu/PmxBepuJoint.cs)
- **轮廓到骨。** 使用原始 RGBA 的共同背景，某像素任一 RGB 通道相差大于 12 即计为前景。读取已发布帧的真实蒙皮顶点、材料、相机、UV 和网格顺序。在两幅图像的异或像素中心，分别寻找最近的有效材料面片，使用透视校正重心权重、双面状态和产品基础贴图的 alpha 采样。单侧覆盖权重沿三角形顶点和作者骨权重分摊。描边、抗锯齿、半透明混合和特殊着色可令归属与图像有偏差，已列出的 4 类几何/图像一致性数量使其可核对。所有关节都出现在逐帧表中，可见骨链的运动学锚、横向和跨层连接另表列出。多个关节可共享同一批端点像素。
- **逐骨位移。** 两个样本中的所有顶点均为线性 BDEF。对同一含 morph 的变形前顶点 `p`，第 `j` 骨的三维位移贡献为 `w_j × (p × SkinBullet_j − p × SkinBepu_j)`。加总得到实际蒙皮位移。透视投影将其转换为精确的二维差分。以裁剪空间的横坐标 `x` 和齐次分量 `w` 为例，`xA/wA − xB/wB = (Δx − (xB/wB)Δw)/wA`。把每骨二维差投到实测位移方向，再按该顶点承接的异或像素权重累计，可量化正向和相互抵消的贡献。表内百分比以总体像素加权位移归一化。这是本次离线分析做的分解。它量化携带偏差的骨，不能单凭该值区分碰撞、阻尼、约束迭代或拉回各产生了多少偏差。[产品蒙皮实现](../../src/Mmd.Modern.Animation/CharacterAnimator.cs)

## 复现与证据

准备同一份本地授权模型、第三轮固定归档、对应镜头 RGBA 和本轮缓存的分析脚本。在分支工作树中加载工作区环境后，顺序运行下列命令。模型文件、贴图及动作数据均不属于评分输出。

```powershell
$pose = Join-Path $env:ModernCacheRoot 'round4/pose'
python -B "$pose/locator-run.py" 8 63
python -B "$pose/locator-score.py" 8 63
python -B "$pose/locator-run.py" 1 65
python -B "$pose/locator-score.py" 1 65
python -B "$pose/peak1.py"
python -B "$pose/evidence-lag.py"
```

每个求解器各 1 个进程，先预热 30 帧、测量第 31 至 120 帧。两资产合计 4 个 CPU 回放均将全骨世界矩阵与既有归档逐帧逐字节比对，随后校验整段 SHA-256。使用既有画面计算像素统计，未调用渲染器。匿名输出包括 `summary.json`、`linear-bone-motion.csv`、`bone-silhouette.csv`、`joint-time-series.csv`、`visible-chain-incident-joints.csv`、`joint-lag-diagnostic.csv`，以及模型 1 的 `world-angle-peak.json`。

## 两套求解器的公式和处理顺序

- **步序与阻尼。** native/Mmd.Modern.Bullet/mmd_bullet.cpp 建立非耦合 ParallelIslandSolver，其每岛调用 btSequentialImpulseConstraintSolver::solveGroup。mmd_bullet_step 调用 stepSimulation(seconds,0)。btDiscreteDynamicsWorld.cpp 的 predictUnconstraintMotion 先推进速度、再调用 applyDamping，之后碰撞、求解并积分变换。btRigidBody.cpp:147 默认使用 powf(1-d,dt)，setDamping 将参数限制到 [0,1]，构造信息的附加阻尼为 false。BEPU World.Step 缓存相同幂律，先加重力再乘衰减，角速独立乘衰减，先于边界预测。两者正常固定步的无接触线性自由衰减已有一致公式。高转速另有 Bullet integrateVelocities 的每步 π/2 速度限制及 btTransformUtil 积分分支，不应由阻尼误差代解释。
- **接触材料与法向偏置。** Bullet btManifoldResult.cpp 对两个摩擦值的乘积限制到 [-10,10]，弹性相乘。BEPU 针对非负 PMX 材料的乘积封顶 10，负摩擦在适配器处夹到零。btContactSolverInfo.h 默认 10 轮、ERP 0.2、全局 CFM 0、splitImpulse=false。普通接触法向行由 btSequentialImpulseConstraintSolver.cpp:591 写入速度 RHS，行 CFM=0。0.1 的 ERP2 为分离冲量参数。构建时 scripts/bullet_soft_sources.py 的兼容措置会调整同一偏置的单精度乘法顺序。BEPU 默认 SpringSettings(60,1) 给出 x=2π·60·dt、ERP=x/(x+2)，1/120 秒时约 0.611。广义逆质量乘数为 1/(1+1/[x(x+2)])，约 0.942。恢复速度封顶 10。负深度预测、接触首次弹跳专用材料与普通正深度分开验证。
- **滑动与自旋。** btContactSolverInfo.h:80 设置 USE_WARMSTARTING 与 SIMD。不会打开第二摩擦方向、缓存摩擦方向或摩擦热启。btSequentialImpulseConstraintSolver.cpp:615–699 每点投影完整接触相对速度至切平面，平方模大于 SIMD_EPSILON 时沿其归一方向，否则取 btPlaneSpace1 的第一个方向。各接触点有各自的滑动行，法向热启乘 0.85，滑动行热启单独的开关关闭，起始冲量 0。同一轮先处理关节、再所有法向、再摩擦。没有法线扭转行。多个分离的摩擦作用点仍可能产生力偶。BEPU ContactConvexTypes.cs 在一个凸流形上建立固定法向的二维正交切基、2×2 切向质量及圆盘投影，另解扭转行。单点上限是 μ·法向冲量·max(0,深度)，多点则用平均系数、各点法向冲量与到摩擦中心距离。普通持久凸流形的 WarmStart 会应用上次切向、法向和扭转冲量。类型切换时 ContactConstraintAccessor 显式迁移法向冲量，不能概括为所有缓存永远保留。缓存优化保留原有 WarmStart、接触点与舍入顺序。
- **六自由度限位。** native shim 对类型 0/1 使用两个局部坐标系和 useLinearReferenceFrameA=true。btGeneric6DofConstraint.cpp 的 D6_USE_OBSOLETE_METHOD=false。getInfo1 在当前误差出现或有动力马达时才添加对应轴。setLinearLimits 然后 setAngularLimits。线性误差为 B 锚减 A 锚、转至 A 局部坐标。线性行 A/B 两端的扭矩雅可比均以 B 锚为作用点，即 (anchorB-centerA)×axis 与 -(anchorB-centerB)×axis。线性限位的 ERP 来源是 m_linearLimits.m_restitution，默认 0.5。角限位 m_ERP 默认 0.5。get_limit_motor_info2 对相等界且当前误差非零的行关闭独立马达，使用无界双边冲量。普通非接触行每步起始冲量为 0。BEPU 所有线性轴锁住时用一个 BallSocket 的 3×3 联立约束，偏置来自 Stop(60,1)，A 端力臂通常止于 A 锚，B 端止于 B 锚。各轴分别有锁/范围时用 LinearAxisServo/LinearAxisLimit。角约束在子步测量欧拉轴、极点和角度，自定义等值锁按 0.5/dt 生成速度偏置并清掉上一步缓存，区间轴仍保留投影与预测行为。
- **类型 0 弹簧。** btGeneric6DofSpringConstraint.cpp 的平衡点默认 0、阻尼默认 1。每个启用轴先根据局部偏移乘刚度取得力/力矩，线性和角向符号相反。目标速度按 fps·damping / iterations 缩放，最大马达力按 |force|/fps 缩放。若上下界相等且有偏离，限制行关闭马达。准确落于零界且启用零平衡点弹簧时力为零。BEPU 正刚度自由轴映射到等效惯量相关频率并限频，线性锁轴不再建立多余弹簧，角锁轴清除弹簧。不能把模型 8 的八个大数当作八个活动的自由摆弹簧。
- **回拉与骨回写。** native correct_joint_overextension_impl 与 BEPU CorrectJointOverextension 均在 distance−maximumDistance≥2 时把 B 的平移收至最大距离并清空 B 的线/角速度，保留朝向。Bullet 改刚体变换本身且不主动改插值和缓存。BEPU 随后调用 UpdateBounds，这是单独的广相时点差异。SharedCharacterPhysicsSession 在步前准备运动学目标与冲量、推进后端，然后按模型原始关节顺序回拉、按骨层级取姿并反映到骨骼。CharacterPhysicsSession.ReflectCore 保留动态对齐骨的动画平移，使用物理旋转。模型 8 有 238 个模式 2 物体。骨骼位置与刚体锚点不可混用。前三个夹具读取刚体变换，从物理差异中排除骨回写与回拉。真实角色另行保留原会话顺序。

九模型基线复播的 36 个进程共核对 1,236,240 个有限骨矩阵。两个引擎共 18 组跨进程轨迹分别逐字节相同，并复现第三轮原始轨迹。模型 8 所有可响应接触的摩擦系数乘积为零。其八个类型 0 弹簧关节均锁住六轴。模型 1 的类型 0 关节刚度均为零。

## 单变量实验

三个候选均冻结迭代数、固定步长、输入及模型。双体缓存的普通正深度恢复斜率从当前弹簧恢复系数改为 0.2/dt。球窝锁候选只把 A 端力臂改为从 A 质心到 B 锚。单点摩擦候选只关闭独立扭转摩擦。三项分别运行。原处理器克隆在公开夹具的全部 2,050 个样本中与基线相同。

|无资产合成夹具|观测量|现有实现|单变量候选|Bullet 参考|
|---|---|---:|---:|---:|
|偏心锚|相对角 RMS（°）|0.961283|0.447831|0.000000|
|偏心锚交换 A/B|相对位置 RMS|0.005912|0.001106|0.000000|
|压入 0.002|首步法向速度|0.138094|0.045199|0.048000|
|压入 0.01|首步法向速度|0.690468|0.226008|0.239998|
|压入 0.05|首步法向速度|3.452364|1.130040|1.200002|
|纯轴向自旋|2 秒累计转角差（rad）|-0.029341|-0.000004|0.000000|

公开的 PhysicsFormulaReferenceTests 验证 Bullet 的解析单行响应及两后端自由自旋对照，Release 结果为 10 通过、0 失败、0 跳过。

## 角色与通用夹具的交叉验证

|单变量版本|模型 1 位置 RMS / 角峰值|模型 8 全动态关联骨位置 RMS|模型 8 第 63 帧轮廓差|模型 1 第 64 / 65 帧轮廓差|
|---|---:|---:|---:|---:|
|当前实现|0.144252 / 98.0136°|0.229306|17.3618%|7.9008% / 8.5785%|
|线性锁改用 B 锚力臂|0.128923 / 86.6961°|0.224290|16.7401%|6.2684% / 7.4742%|
|接触正深度 ERP 0.2|0.210185 / 121.1159°|0.216368|15.3533%|8.6961% / 10.2751%|
|取消单点扭转|0.145090 / 101.0221°|0.229306|17.3618%|6.9045% / 7.0891%|

B 锚候选重新计算作用于 A 的角雅可比。90 帧中，原模型 1 位置 RMS 改善 10.63%，最高角差降低 11.32°。原发链末端位置 RMS 从 0.156679 降至 0.154038，但四节活动窗口（336 步）角度 P95 从 34.6844° 升至 34.7613°，角峰从 44.6819° 升到 44.9997°。原始宽限位双链双开时，左端 RMS 从 0.64656 升至 0.65285，右端从 0.49257 降至 0.46683。两条链之间的相位从 126.07° 变为 135.12°，Bullet 为 132.98°。五个独立主机变体各跑 75 例，均为 75 通过、0 失败、0 跳过。全轨迹连续指标另作准入。

另外按原生公式把全锁平移行的恢复率单独改为 0.5/dt，保留 3×3 质量矩阵和同一热启动。在 B 锚版本中，模型 1 和模型 8 位置 RMS 进一步降到 0.12739、0.21007，但双开宽链的相位误差从 +2.14° 转至 −63.92°。在 A 锚版本中误差达 +131.21°，模型 1 角峰 112.25°，原发链末端位置 RMS / P95 从 0.15668 / 0.29279 升至 0.15875 / 0.29657。没有将任何候选投入产品。

### B 锚候选的全域检查

九模型的每个带接触探针的回放都先与同一候选的无插桩骨矩阵逐字节核对。下列值来自 360 个播放子步中有响应的正深度，单位为 PMX 模型单位。

|模型|Bullet P95 / 峰值|当前 BepuMmd P95 / 峰值|候选 P95 / 峰值|
|---|---:|---:|---:|
|1|0.05303 / 0.32910|0.01237 / 0.16553|0.01197 / 0.16653|
|2|0.04231 / 0.17027|0.04035 / 0.08861|0.03864 / 0.07946|
|3|0.00000 / 0.00000|0.00000 / 0.00000|0.00000 / 0.00000|
|4|0.04622 / 0.14056|0.00790 / 0.03743|0.00791 / 0.03742|
|5|0.04618 / 0.14702|0.00787 / 0.03743|0.00789 / 0.03742|
|6|0.10744 / 0.32530|0.05646 / 0.12981|0.05663 / 0.13047|
|7|0.04035 / 0.15237|0.02535 / 0.14207|0.02567 / 0.16233|
|8|0.04307 / 0.16201|0.01986 / 0.07999|0.01929 / 0.07998|
|9|0.00000 / 0.00000|0.00000 / 0.00000|0.00000 / 0.00000|

模型 7 的峰值从 0.14207 上升至 0.16233，同场 Bullet 为 0.15237。17 对固定镜头中有 12 对轮廓改善、5 对退化，模型 1 第 60 帧从 4.9461% 升至 5.4020%。即使某一帧或某一角色更接近 Bullet，跨场景和公开夹具的门槛仍然有效。现有试验支持相位与姿态差在约束、接触和骨链之间传递，不能证明剩余分叉理论上不可消除。

专项二产品仍使用原力臂。17 对原始视图均已用同机位重绘，九模型分别在两个后端完整复播两遍，且所选角色与第三轮轨迹相同。本轮保留可复现的数值校验和候选画像。

## 旧工程迁移设计

本次仅静态核查。当前产品的官方刚体默认值是 Bullet。下文的动画工程 v10、固定值字段和默认切换都是后续设计，当前读写器最高支持动画工程 v9。仓库内的路径均相对仓库根目录。

### 现有数据能证明什么

| 输入 | 当前可读信息 | 迁移依据 |
|---|---|---|
| 静态场景布局 | 由布局自己的 format 判定，可能有不同布局版本。动画工程加载器为它构造默认 ProjectSettings | 视为无后端记录的历史项目。不要把内嵌 layout.version 当作动画工程版本 |
| 动画工程 v2–6 | 含动作等内容，格式校验禁止 settings 和 media | 官方兼容策略可固定为 Bullet |
| 动画工程 v7–9 | 必须有 settings 和 media。合法 settings 可省略 physics 或其 backend，默认取枚举零。显式 0 表示 HostDefault，1、2、3 分别表示 Bullet、Bepu、BepuMmd | 0 或字段缺失按历史兼容策略处理。显式 1、2、3 保留值和对应实现。未知值、null physics、非法版本沿用原有失败语义 |
| PMA / PMC | 外包当前均为 v1。project.mmdscene 是同一中立动画格式。manifest.projectSchema 当前是上界，发布器可写 8 而内层实际为 7 | 以内层 version 判定历史策略。先按原规则校验包、资源和声明上界 |
| PMM v1 / v2 | 原格式可表达的仿真控制随版本不同，均没有上述供应方后端枚举和固定值 | 编辑器 Modern 和 Classic 导入均写显式 Bullet。普通工程再次保存时保留它。PMM 读取本身不能还原导出前的选择 |

旧 JSON 若仍在，可区分字段缺席和显式数字 0。当前反序列化后的对象把两者都表示为 HostDefault。二者都没有记录实际宿主版本、注入工厂、刚体实现、库版本、求解器内部状态或用户是否有意长期跟随宿主。按官方历史策略选 Bullet 是可说明的兼容规则，不能据此证明任意第三方宿主当时实际跑过 Bullet。共享开关、耦合开关、重力、地面及动画控制分别保留，不能由它们推断刚体后端。现有会话不序列化求解器历史，迁移只承诺选择和按同序列重放的行为。

### 当前代码的复核入口

| 路径与方法 | 当前作用 |
|---|---|
| `src/Mmd.Modern.Application/ProjectSettings.cs` 的 ProjectPhysicsSettings、Validate 和 IProjectPhysicsBackendProvider。`src/Mmd.Modern.Physics.Runtime/ProjectPhysicsRuntime.cs` 的 CreateProjectProvider、CreateRigid、CreateSoftBody | 定义作者选择及工厂合同。官方 HostDefault 的普通刚体和耦合刚体均解析为 Bullet。Bepu 和 BepuMmd 对应不同类 |
| `src/Mmd.Modern.Application/SceneAnimationProjectStore.cs` 的 SelectDocumentVersion、SaveSnapshot、PrepareCore、Validate。`src/Mmd.Modern.Application/SceneProjectSession.cs` 的 Save、Load | 散装工程入口。PrepareCore 对静态布局单独分流，随后使用设置构造独立／共享刚体和软体。只拿 Func 的旧公开重载没有设置参数 |
| `src/Mmd.Modern.Application/Formats/SceneProjectSession.Pma.cs` 的 CapturePmaSaveInputs、StagePma、LoadPma。`src/Mmd.Modern.Application/Formats/PmaProjectStore.cs` 的 SaveSnapshot、ValidateProjectReferences。`src/Mmd.Modern.Application/Formats/PmcProjectStore.cs` | 两种包都捕获冻结的中立设置、写内层项目并按同一加载器准备。PmaProjectStore 的项目上限和 manifest 写入另有独立判断 |
| `src/Mmd.Modern.App/EditorModernProjectPersistence.cs`、`src/Mmd.Modern.App/EditorClassicProjectPersistence.cs`、`src/Mmd.Modern.ViewOutput.D3D9.Compatibility/D3D9ClassicProjectStore.cs`。`src/Mmd.Modern.Application/Formats/PmaProjectStore.Conversion.cs` 的 ConvertPackage、ProjectEngineData | Classic 入口最终委托 PmcProjectStore。跨引擎转换复制源 manifest，操作内嵌 layout 的光照及引擎扩展，再验证并重封装。动画根的后端语义应跨转换保持 |
| `src/Mmd.Modern.App/EditorProjectInterchange.cs` 的 CreatePmmCandidateCore、InspectPmmExport、ExportPmm。`src/Mmd.Modern.Application/PmmPhysicsSettings.cs` 的 Resolve。`src/Mmd.Modern.Application/Formats/PmaPmmCompatibility.cs` 的 Inspect。`src/Mmd.Modern.Application/SceneProjectSession.PmmControls.cs` 的 ExportPmm、SavePmm | 编辑器导入签入 Bullet，预检当前识别作者显式选择的两种 Bepu。编辑器导出和直接会话导出都经过兼容性判断 |
| `src/Mmd.Modern.Application/PmmProjectPlayback.cs` 构造函数。`src/Mmd.Modern.Demo/FrameViewportProject.cs` 中构造 PmmProjectPlayback 的调用 | 低层 PMM 播放器接收调用者工厂。Demo 显式注入普通 Bepu。这不能推论为编辑器 PMM 导入语义，也不应被工程迁移悄然改写 |
| `src/Mmd.Modern.Plugins.Contracts/WorkspaceContracts.cs` 的 WorkspacePhysicsBackend、ProjectSettingsSnapshot、ProjectSettingsUpdate。`src/Mmd.Modern.App/EditorProjectWorkspace.PluginApi.cs` 的 UpdateProjectSettings、GetOrCreateStagedEdit | Plugin2 快照返回作者枚举。更新的 PhysicsBackend 可空，其他设置也支持局部事务。空场景的首次插件编辑有独立的新建入口 |
| `src/Mmd.Modern.Application/SceneProjectSession.cs` 的 Content、Edit、Restore、Prepare。`src/Mmd.Modern.Application/SceneProjectSession.PosePreviewRequest.cs` 的 CapturePosePreviewRequestWithCancellation。`src/Mmd.Modern.Application/SceneAnimationSession.CoupledSoftBodies.cs` 的 SeekCoupledGraph。`src/Mmd.Modern.App/EditorProjectWorkspace.cs` 的 CaptureRecoverySnapshot | 编辑、撤销、重做、预览、Seek 和恢复均会接触冻结设置或重建所有者。恢复包复用选定引擎的快照与加载入口 |

### 建议的格式与事务语义

1. 在中立工程格式分配新的动画根版本（按当前代码为 v10）。保留 `settings.physics.backend` 作为作者选择。仅当作者选择为 HostDefault 时，增加必填的 `settings.physics.defaultRigidBackend`，存储该工程在**非耦合**状态下使用的具体刚体后端。允许的固定值是 1、2、3。显式后端不带该字段。新版本同时要求明确的 physics 和 backend。非法、重复、与作者选择矛盾的字段在调用模型／求解器工厂前拒绝。旧版本拒绝新增字段，避免伪造降版。两项纳入不可变设置、相等性、快照和历史。应用层解析枚举，运行时只负责选择具体实现，保持 Application 与插件合同无需依赖原生后端。
2. 在 PrepareCore 的旧静态和旧动画分支分别做迁移，先按原格式校验，再把缺省或显式 0 转为内存中的「作者 HostDefault，非耦合固定 Bullet」。保持显式 1、2、3 和其他项目数据。打开、预览、取消均不覆盖原件。用户保存时才写新格式，恢复包写独立目的地。对新建工程，在编辑器首次建会话、Plugin2 空项目首笔事务和正式应用会话构造的共同入口捕获**创建时**策略。先部署能读写固定值且仍选 Bullet 的版本。未来只有通过独立决策后，才把新建策略改为 BepuMmd。旧对象不能通过无参初始化误走新建策略。
3. 散装 SaveSnapshot 统一根据冻结设置选择根版本。v10 仍可携带 v8 的 PMM 控制和 v9 的模型替换元数据。PMA/PMC 从已实际生成的内层版本导出 manifest.projectSchema。旧包的上界语义继续有效。新内层 v10 与相应声明必须一致，旧读器会拒绝超出 v9 的声明和散装文件。跨引擎直接转换可原样保留旧根版本与已有声明。如果转换要升级，就同时执行迁移、更新根版本及 manifest、重算清单哈希，并用临时文件完整验证再提交。固定值保存在引擎中立部分。
4. 没有设置参数的旧 Save/Load 重载与自定义注入宿主需要独立兼容策略。保留旧静态／v2–9 的原始调用约定和受调用方控制的工厂语义，对原始数据使用现有能力检查，避免因新增内存固定值导致原可读文档在结构相等比较中被拒。保存只拿 SceneAnimationSession 且调用方未声明后端时，继续用明确的旧格式路径。无法声明真实具体后端的写入接口不可伪造 v10 固定值。对必须执行 v10 固定选择的读取，使用可履行设置的 IProjectPhysicsBackendProvider。无参工厂无法证明其能力时，在分配模型前明确拒绝。官方编辑器的散装、包、恢复和插件路径都必须走设置型 provider。第三方注入若忽略合同，其实际数值行为仍由该宿主负责。
5. Plugin2 的枚举值及快照语义保持。调用省略 PhysicsBackend，或将现有 HostDefault 回写为同一值，均保留原固定值。显式选择 Bullet、Bepu 或 BepuMmd 时清除固定值。从显式切回 HostDefault 表示本次重新采用当前创建策略并记录。用户需在旧 HostDefault 工程主动迁移时可明确选择 BepuMmd。这些修改均在同一事务提交，并验证 capability。Undo/Redo 必须从 Content 中恢复同一个作者值和同一个固定值。首次导入时产生的格式迁移不占用用户撤销项。预览、后台 Seek、导出、恢复和再次打开均消费相同项目快照。
6. 对 PMM 保持原版导入。导出预检使用与运行时一致的中立有效选择函数，把有效 Bepu 或 BepuMmd 作为现有 physics-backend 能力问题报告。继续报告 shared-physics、coupled-soft-bodies 和现有各类不兼容。若 HostDefault 固定 BepuMmd 正处在耦合状态，其活动刚体按下表为 Bullet。此时耦合告警仍拦截 PMM 导出。编辑器与直接 SceneProjectSession 导出共用预检。

### 所有者路由

| 作者选择 | 普通刚体 | 请求耦合 | 单独的 PMX 软体 |
|---|---|---|---|
| HostDefault | 项目记录的非耦合固定值 | 选 Bullet，保持非耦合固定值供关闭耦合时恢复 | 非耦合时使用单独的 SoftBodyBulletBackend |
| Bullet | Bullet | 使用实际 Bullet 刚体所有者提供的耦合能力 | 非耦合时使用单独的 SoftBodyBulletBackend |
| Bepu | BepuCharacterPhysicsBackend | 抛出 coupledSoftBodies 能力异常 | 非耦合时使用单独的 SoftBodyBulletBackend |
| BepuMmd | MmdBepuPhysicsBackend | 同上 | 非耦合时使用单独的 SoftBodyBulletBackend |

SharedWorld 仅决定跨角色共享一个新所有者或按角色创建独立所有者。耦合时从对应刚体所有者取得同世界软体能力，独立软体工厂不参与。失败事务应保留原先活跃对象、时间轴、设置和历史，清理候选所有者。

### 实施与安全撤回的验收清单

| 用例 | 必须核对的观测 |
|---|---|
| 历史输入与显式选择 | 静态布局、v2–6、合法 v7/8/9 分别覆盖缺 physics、缺 backend、显式 0／1／2／3。记录原始文件哈希、作者值、固定值、实际类、重力与地面。v8 控制和 v9 替换元数据往返完整。旧显式 2 不升级为 3 |
| 双代默认与回滚 | 用同一历史文件在新建默认分别设为 Bullet 和 BepuMmd 的测试宿主载入。历史 0 均为 Bullet。两种策略分别创建的新文件，在另一个宿主打开时保持本工程固定值。回滚新建策略后，已保存的显式／固定 BepuMmd 继续选原后端 |
| 包、散装及恢复 | 散装、PMA、PMC、PMA→PMC→PMA、恢复检查点、异步冻结快照分别验证作者值、固定值、有效类和资源完整。覆盖上一版本合法的“manifest 8、内层 7”。篡改根版本、manifest 上界、固定值和清单哈希时拒绝，原文件与当前场景均完整 |
| 编辑、插件和历史 | 沿插件真实事务测试空场景首建、读后回写 0、只改重力、显式 1→2→3、重置为 HostDefault、同帧 Undo/Redo、保存重开、取消和拒绝提交。比较各次实际类型及作者快照，失败后 Undo/Redo 深度、当前帧、发布结果和活动所有者保持 |
| 刚软、共享与原版导出 | 每种作者值与固定值交叉测试共享／独立、耦合开关、含硬锚点和近锚点软体的动态场景。独立软体仍用 Bullet。显式两种 Bepu 耦合请求失败并释放候选。编辑器 Modern/Classic 导入 PMM v1/v2 为显式 Bullet。两种有效 Bepu 均触发导出预检。另测外部回调播放器保持可注入 |
| 旧重载与畸形输入 | 旧 Func 重载的原有默认、非默认拒绝和无设置 Save 保持原意。v10 缺固定值、固定值为 0 或未知、重复属性、显式值又带固定值、版本冒充等在模型分配前失败。错误输入和取消保存均不能替换原文件 |
| 用户撤回与二进制降级 | 用户可在正式事务改为显式 Bullet，Undo 恢复此前选择和固定值。旧程序打开 v10 应识别为不支持并保留文件。若后续提供“另存旧版”，需写到新文件，将可表达的当前非耦合固定值转成具体显式值，并提示作者继承语义丢失。涉及当前耦合为 Bullet、解除后将返回另一后端等旧格式无法同时表达的情况，应报告损失并拒绝无损转换。依赖文件仍按原版本规则验证 |

现成测试锚点为 `tests/Mmd.Modern.Application.Tests/ProjectSettingsTests.cs` 中的 LegacyProjectsReceiveExplicitDefaults、MalformedVersion7RejectsBeforeHostAllocation。`tests/Mmd.Modern.Tests/ProjectPhysicsRuntimeTests.cs` 中的默认、独立／共享、独立软体、拒绝异常和资源释放用例。`tests/Mmd.Modern.Tests/BepuProductWorkflowTests.cs` 中的 PluginSwitchesLiveSolversAndPmaReopensMotionWithUndoRedoAndPmmPreflight、IndependentClothDeformsWithBepuRigidsAndFailedCouplingPreservesPlayback、InheritedCoupledPmaPreservesHostDefaultAndRunsBullet。以上是未来实施的验收计划，本次未执行这些用例。
