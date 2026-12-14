# 第四轮 PMX 类型 0 的带符号弹簧

> 历史对齐说明：本文为 `BepuMmd` 第四轮阶段记录（当时普通刚体默认仍为 Bullet）。当前版本中，新建工程已默认使用 `BepuMmd` 全物理后端，而导入的原版 `.pmm` 与继承默认值的 v2–v9 历史工程保留 Bullet 2.75；详见 [BepuMmd 全物理默认后端验收](bepu-full-default-acceptance.md)。

BepuMmd 现在直接求解负刚度的活动轴。同一类型 0 关节中的其余活动弹簧也按各自的正负符号求解。只有正弹簧且含有限宽度止挡的关节使用相同驱动。全正且完全开放的关节保留既有的阻尼收敛行为。锁死的轴不创建马达。BepuMmd 独立、共享两种路径均在当前进程内使用托管刚体。普通刚体的产品默认继续为 Bullet。

## 原生公式与支持边界

类型 0 的原生桥接仅为非零系数启用相应轴，平衡位置为局部坐标零。在 2.75 的 internalUpdateSprings 中，线性力为位移乘刚度，角向力为负角差乘刚度。默认阻尼为 1，以每步 10 次迭代计算目标速度，量级为 force × fps / 10。单行累积冲量限制在 ±abs(force) × dt。get_limit_motor_info2 在范围内按全局 ERP 0.2 调整接近端点的速度，越过端点后由止挡行接管，修复 ERP 为 0.5。线性行的两侧力臂均以 B 锚为作用点。求解代码复用既有逐行有效质量、零起始冲量和累计冲量钳位。类型 1–5 沿用原语义。[原生桥接](../../native/Mmd.Modern.Bullet/mmd_bullet.cpp) · [原生弹簧](../../third_party/bullet-2.75/src/BulletDynamics/ConstraintSolver/btGeneric6DofSpringConstraint.cpp) · [原生马达与限位](../../third_party/bullet-2.75/src/BulletDynamics/ConstraintSolver/btGeneric6DofConstraint.cpp) · [托管弹簧行](../../src/Yukiori.Physics.Bepu/PmxBepuJoint.Spring.cs)

九个实际模型都没有负轴。模型 7、8 各有八个弹簧关节、各 48 个非零正系数，全部为等值锁。负刚度的准入证据来自可公开生成的场景。保持全正且完全开放时的既有行为也有可测量的影响。在无阻尼单轴示例中，角刚度 +8、初始角 0.7 rad，240 步后 Bullet 为 0.400732 rad，既有趋零路径则约为 0.0000004 rad。有有效止挡时该正轴遵循原生马达。工程如果依赖完全开放正弹簧或接触与多轴间的精确相位，仍可固定其原后端。

## 数值验证

|检查|实测|
|---|---|
|同源公开试验，首步正负线角、制动、越界接管、固定及全圆周、极小步长与极端输入|阶段一基线 18/14/0，入选实现 32/0/0。每组前两列为通过/失败，末列为跳过|
|3600 步混合关节终值，线 X / 线 Y / 角 Z|Bullet 0.35 / 0.07221415 / 0.29999995，BepuMmd 0.35 / 0.07221468 / 0.29999995|
|12 个窄有限负轴的 3600 步序列|相对 Bullet 最大坐标绝对差 6.67204 × 10⁻⁸|
|初始偏置且转动的双动态体，240 步|自由混合活动轴的位置 RMS 约 1.4 × 10⁻⁷，角 RMS 0.000221°。另一组同时有未启弹簧的限位轴，位置 RMS 从 0.11885 增至 0.12746，角 RMS 从 15.65° 降至 11.10°|
|公开发链活动 336 步|末端位置 RMS / P95 从 0.156679 / 0.292791 降至 0.105411 / 0.206567，四节姿态 RMS / P95 从 16.117° / 34.684° 降至 9.443° / 17.269°。峰值几何穿入从 0.002696 升至 0.002873，Bullet 为 0.022156|
|两组互连双链、单槽夹具|类型 1 没有弹簧马达，各自整个角色轨迹逐字节等同入选前|
|PMX 往返与独立布料|插件切换、保存和重开后负系数保留，24 帧动态骨复算一致。负弹簧和单向软体同时使用仍可运行|
|阶段物理回归|Release 205 通过、0 失败、0 跳过|

原生与托管各测 38 案。托管的 38 案都输出了 3600 步有限矩阵。冻结版原先忽略负轴，最终版的 12 个旧零刚度、锁轴、纯正自由和类型 1 对照逐值相同，另四个有限正轴因采用原生马达而与 Bullet 的误差缩小。取单精度可表示范围的四次方根作为马达目标速度上限，给平方速度、力臂及惯量运算保留指数余量。

无限制负弹簧会注入能量。常规自由负轴在实际角色会话中可能被原工程的过伸回拉限制。对于量级失真的宽限位，有限矩阵仍可对应完全不可用的画面。以半径 0.5、允许位移 ±10¹⁵ 的合成关节为例，负刚度 −10³⁰ 时，托管在独立、共享路径的骨位置可到约 1.29 × 10¹¹。原生在第三个固定子步已经产生 NaN，原生 C 接口复核确认。运行时诊断及三语模型面板提示宽限或开放轴的风险。此项按可复现的有限限位带符号语义放行，超尺度输入不具有稳定画面的承诺。直接切换到原生无法解决此例。

公开测试命令为 `dotnet test tests/Mda.Integration.Tests/Mda.Integration.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~BepuSignedSpringTests|FullyQualifiedName~NegativeAngularSpringAcceleratesAwayFromZeroOnAFreeAxis"`。原始对照、TRX 和各角色轨迹计入第四轮工作区报告。[公开弹簧用例](../../tests/Mda.Integration.Tests/Physics/BepuSignedSpringTests.cs) · [项目往返用例](../../tests/Mda.Integration.Tests/Physics/BepuProductWorkflowTests.cs)
