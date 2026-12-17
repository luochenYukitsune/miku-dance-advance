# Yukiori.Application：角色/场景运行时与待拆分应用逻辑

> **模块职责与演进边界**：
> 1. **稳定单角色 SDK 入口**：单角色直调（`PmxCharacterLoader`、`CharacterAnimationController`）及可选独立刚体的稳定兼容范围详见 [SDK 契约](../../scripts/sdk/CONTRACT.md)；未列明的公开类型与内部实现不在单角色 `1.0.0` 兼容承诺内。
> 2. **双驱动场景会话**：[SceneAnimationSession](SceneAnimationSession.cs) 承载的场景运行时区分**时间轴驱动**（创作宿主按目标帧求值、拖动、回跳与末帧冻结）与**运行时驱动**（实时宿主自管主循环、外部时钟、输入事件与角色进出场），两者共用同一套底层角色求值、物理与资产实现。
> 3. **待渐进分离的 MDA 创作子域**：当前程序集内仍历史性承载的工程读写与持久化（`.pma`/`.pmc`/`.mmdscene`/`.pmm`）、轨道编辑、历史/撤销、版权借物表与角色编辑等逻辑均属 MDA 创作子域，计划按 Issue #65 **3E** 路线渐进分离；新增编辑器专属工作流不应混入通用运行时入口。

历史阶段归档与能力演进（实际通过数以对应测试套件与当前 CI 实测结果为准，不再保留静态旧计数）：

- **资产、编辑与 PMM 导出基础**：PortableModelAssets（两 Store 显式选项、layout v2）、BoneEditingBasis（Local/Global/View→VMD 注册）、PmmEditedMotionExporter（模型命名轨道与 saved raw local）已有测试覆盖；完整 Session 布局/场景轨道→PMM 仍未接；普通保存默认复制资源与显式外链策略按既有工程选项执行。
- **求值与离线输出**：可见性/真实空场景、小数帧骨骼、PMM 自阴影出口及离线输出 Plan/Runner 已有测试覆盖。`SetGravity` 沿 Controller/Playback 进入后端，不重启 solver；不等于 PMM 重力轨道已实现；有理 FPS 输出明确报告最近 120Hz 已完成采样。
- **格式扩展与姿态导出**：已集成 PMD 工程入口、外亲 keep-world/偏移/Undo、v5 绑定与 v6 场景 VMD 持久化、相机/灯/自阴影编辑、扩展 UV/纹理/Flip/Impulse 播放出口、VPD 原始 local 及显式烘焙姿态导出；具体支持范围与已知限制以对应测试为准，不代表完整工程与 PMM 写回全部完成。

[项目](Yukiori.Application.csproj) 引用Core／Formats／Animation／Physics，不引用Avalonia／Vortice或具体物理解算器。PMX与VMD适配器连接rig／表情／IK／物理；[CharacterAnimationController](CharacterAnimationController.cs)／CharacterPhysicsPlayback管理会话；[PmmProjectImport](PmmProjectImport.cs)／PmmAssetPathResolver／PmmMotionAdapter／PmmProjectPlayback／PmmSceneTracks／ProjectSceneAssembler处理PMMv2事务式导入和多模型／外亲。

当前 [SceneLightingEditor](SceneLightingEditor.cs) 为光源编辑事务／sidecar，EngineShowcaseController为原创Demo编排；SDK 消费边界见 [SDK 契约](../../scripts/sdk/CONTRACT.md)。测试在 [Application.Tests](../../tests/Yukiori.Application.Tests/Yukiori.Application.Tests.csproj) 与主测试的CharacterPhysicsController／PmmScene／MorphAdapter等；PMM 导入与会话编辑边界以对应测试套件为准，完整编辑／撤销、原PMM写回和资产重定位仍未完成。

测试入口：[PmmProjectImportTests](../../tests/Yukiori.Application.Tests/PmmProjectImportTests.cs)、[CharacterPhysicsControllerTests](../../tests/Mda.Integration.Tests/Physics/CharacterPhysicsControllerTests.cs)、[SceneLightingEditorTests](../../tests/Yukiori.Application.Tests/SceneLightingEditorTests.cs)。

[SceneCompositionEditor](SceneCompositionEditor.cs) 管理静态PMX物体的稳定ID、选择、变换和撤销；复用ProjectSceneAssembler组合共享帧，不依赖GUI或D3D12。

[SceneProjectStore](SceneProjectStore.cs) 提供静态布局`.mmdscene` v1：`Save/Serialize`捕获有序物体ID、路径、变换、用途和原生灯；`Load/Prepare`通过调用方资源加载函数形成独立候选，全部成功后才交给宿主替换。支持取消、严格版本／字段、相对文档路径、带物体ID的资源错误和失败时旧文件保护。用途在文档每物体仅存一次，以现有LightingEditor用户编辑为权威，没有用途键才回退对象Role；不保存孤立用途提示。仅静态源资产＋布局，不包含动作、相机、物理运行态、画风设置或原PMM写回。

[SceneAnimationSession](SceneAnimationSession.cs)在固定布局快照上独立绑定／替换／清除每角色VMD，管理IK／表情／默认独立物理开关、共享30fps时间、末帧冻结、seek及失败恢复。发布中立帧／不可变角色状态／清理诊断；不依赖Avalonia或具体求解器。[SampleAt／EnablePhysicsAt](CharacterAnimationController.cs)保持小数表情重绑时刻，原uint API保留（历史多角色阶段验证了双Bepu后端隔离）。

[SceneMotionAsset](SceneMotionAsset.cs)从同一份私有VMD字节解析Motion并计算SHA256，源文件改删后仍可保存原绑定。持久化绑定使用`SceneActorMotion(..., Asset: asset)`且Motion必须为`asset.Motion`；旧无Asset绑定仍可播放，保存时明确拒绝。[SceneAnimationProjectStore](SceneAnimationProjectStore.cs)的`Save/Load/Prepare`提供`.mmdscene` v2，复制到`assets/motions/<sha>.vmd`并去重，保留布局／灯光／独立动作／三开关及全局小数帧，兼容静态v1。全部VMD先验hash再加载模型，成功候选由调用方替换；`PreparedSceneAnimationProject.Dispose`只释放自己的新动画会话。物理工厂必须为每角色提供新且独占的后端。

动作工程存取回归入口见[项目存取测试](../../tests/Yukiori.Application.Tests/SceneAnimationProjectStoreTests.cs)（实际通过数以当前测试运行结果为准）。PMX／纹理外部引用，物理目标姿态重启，宿主重开后保持暂停；不保存相机／渲染设置／任意编辑或求解器历史，不是原PMM写回。

动作写回（历史阶段记录）：MotionEditor支持骨骼四通道曲线事务／Undo／Redo并保留相机灯光阴影记录；SceneMotionAsset.FromMotion从编辑数据创建验证快照。工程CP932继续v2，非默认CP936使用v3并保存每动作编码；解析缓存以SHA＋编码区分，文件仍按SHA去重。角色编辑保存重开已验，不代表场景轨道播放／编辑或PMM写回完成。

PMM原始名称来源经匹配携入VMD，所有关键帧编辑和历史保留；新登记／粘贴仅继承唯一同类轨道来源。SceneMotionAsset保名称解码配置；工程v4保存非默认逐名称配置，解析缓存含SHA／默认编码／配置，资源文件仍按SHA去重。旧v2／v3读取及候选失败保旧保持，当前GUI入口不新增。
