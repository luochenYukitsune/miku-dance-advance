# MMD核心：物理中立接口与同步

[项目](Yukiori.Physics.csproj) 不依赖具体求解器。[CharacterPhysicsDefinition](CharacterPhysicsDefinition.cs) 定义刚体／关节；ICharacterPhysicsBackend是后端接口；[CharacterPhysicsSession](CharacterPhysicsSession.cs) 处理骨offset、三模式、120Hz固定步／最多10子步与reset同步，保留Saba MIT许可。

本模块定义软体拓扑、独立软体与耦合绑定的合同。Application 编排物理前骨骼、物理步进与物理后骨骼；跳转时间轴时按目标姿态重新初始化。项目工厂根据保存的有效求解器创建 MMD BEPU 或 Bullet。刚体与软体的实现及对照数据见 [BEPU 模块](../Yukiori.Physics.Bepu/README.md)、[Bullet 兼容模块](../Yukiori.Physics.Bullet/README.md) 和[默认求解器验收](../../docs/development/bepu-full-default-acceptance.md)。

测试入口：[CharacterPhysicsTests](../../tests/Mda.Integration.Tests/Physics/CharacterPhysicsTests.cs)、[PhysicsAffineReflectionTests](../../tests/Mda.Integration.Tests/Physics/PhysicsAffineReflectionTests.cs)。
