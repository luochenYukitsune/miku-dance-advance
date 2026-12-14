# MMD 角色物理的 BEPU 后端

新建 `.pma` 和 `.pmc` 工程默认使用 **MMD BEPU 2.4.0**（`ProjectPhysicsBackend.BepuMmd`）。`ProjectPhysicsRuntime` 将此选项的刚体、独立软体和双向耦合都交给本模块。旧工程继承的 Bullet 默认值和显式选择仍由同一工厂解析。[运行时入口](../Yukiori.Physics.Runtime/ProjectPhysicsRuntime.cs) · [默认求解器验收](../../docs/development/bepu-full-default-acceptance.md)

- `MmdBepuPhysicsBackend` 支持单角色与共享世界、PMX 刚体关节 0–5、关节过伸回拉和接触恢复系数乘积。类型 2–5 分别为点约束、锥扭、滑块和铰链。锥扭电机沿用 Bullet 2.75 兼容路径的关闭状态，遇到相关参数时报告诊断。活动轴上的负刚度弹簧会从平衡位置向外施力。[刚体验收](../../docs/development/bepu-full-default-rigid.md)
- `MmdBepuSoftBodyBackend` 为独立软体求解 PMX 三角网格和绳索，通过刚体代理处理碰撞与锚点。需要动态刚体承受布料张力或碰撞冲量时，开启 `CoupledSoftBodies`，由 `MmdBepuPhysicsBackend` 在同一物理世界内处理双向作用。[独立软体验收](../../docs/development/bepu-full-default-soft.md) · [双向耦合验收](../../docs/development/bepu-full-default-coupled.md)

## 早期实验后端 `ProjectPhysicsBackend.Bepu`

此选项为旧工程保留 `BepuCharacterPhysicsBackend` 刚体实现，独立软体使用 Bullet。启用双向耦合时，运行时提示选择 BepuMmd 或 Bullet。以下记录仅描述早期后端。

最新[关节锁定修复](../../docs/stages/2026-10-20-physics-locked-joints.md)：线性／角度锁定时不再叠加冲突归零弹簧，保留自由／非锁定范围内弹簧；17真实Bepu用例修复前12失败、修复后全过，全工程1180非GPU通过。仅两处条件，完整Bullet兼容仍未完成。

最新[IK／物理联动](../../docs/stages/2026-10-20-ik-physics-coupling.md)：运动学目标角速度在微小角处使用连续极限2*xyz/dt，避免旧零死区；真实Bepu7个用例覆盖微角、复合旋转、重复目标、分数步、seek、多子步及接触传速。Playback仅把实际Dynamic／DynamicAligned绑定骨传入IK驱动抑制，Kinematic不禁IK；全工程1163非GPU通过。完整Bullet参数／数值仍未完成，继续核关节兼容。

[项目](Yukiori.Physics.Bepu.csproj) 接固定BepuPhysics 2.4.0。[BepuCharacterPhysicsBackend](BepuCharacterPhysicsBackend.cs) 为角色刚体／关节真实step／reset与反馈实现；[BepuPhysicsBackend](BepuPhysicsBackend.cs) 保留基础冒烟。支持球／盒／胶囊、碰撞mask、部分limit／servo／spring。

验证在主测试的Physics／CharacterPhysics系列及当前EngineShowcaseTests；历史角色反馈见 [阶段](../../docs/stages/2026-10-19-physics-feedback.md)。Bepu不是Bullet，Generic6DOF存在twist近似，其他joint／恢复系数／模型间接触及完整原版数值仍有边界。原创Demo为当前新增阶段，须独立验收。

测试入口：[PhysicsTests](../../tests/Mda.Integration.Tests/Physics/PhysicsTests.cs)、[CharacterPhysicsAnimationTests](../../tests/Mda.Integration.Tests/Physics/CharacterPhysicsAnimationTests.cs)、[EngineShowcaseTests](../../tests/Mda.Integration.Tests/Demo/EngineShowcaseTests.cs)。
