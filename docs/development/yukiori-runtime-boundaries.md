# Yukiori 第一阶段的运行时依赖边界

[#65 · 1A](https://github.com/luochenYukitsune/miku-dance-advance/issues/65) 以 `0014c5ea110381a3f5ac180a957b4826b876ef58` 为基线，范围为 Windows x64、.NET 10。下表保留第一阶段的引用和部署说明，项目与程序集名按第二阶段 2A 对照更新。独立 SDK 与发布包另行验收。

**无窗口求值从 `Application` 进入。** 它能到达 `Formats`、`Animation`、`Core`、`Physics`，唯一的传递 NuGet 包是 `SharpZipLib`。需要现成的物理后端时再接入 `Physics.Runtime`。两条路径均无需 `Mda.App`、`ViewOutput`、渲染器或插件宿主。`Application` 仍含编辑和工程代码，`Physics.Runtime` 仍引用 `Application`。

**引擎在输出层分流。** `ViewOutput.D3D12` 与 `Mda.ViewOutput.D3D9.Compatibility` 各自引用同名后端的渲染项目，共用 `ViewOutput → Application`。两侧均无法沿项目引用到达对方。`Mda.App` 编译时通过 Modern 输出间接引用 D3D12，运行时按需加载 Classic。两者可在同一进程中使用。

## 项目图

从 [Yukiori.slnx](../../Yukiori.slnx) 的 `Project/@Path` 逐项打开项目，按声明文件所在目录解析 `ProjectReference/@Include`。只在构建时使用的 `ReferenceOutputAssembly="false"` 单列。对每个项目递归去重，去掉直接引用后得到“仅间接可达”。将两列并集与各项目 `packages.lock.json` 的 `dependencies.net10.0` 中 `type=Project` 的名称按大小写不敏感比较，可复核全部 35 个项目。基线共 73 条直接引用、73 对仅间接可达的项目、4 条仅构建引用。

下表省略 `Yukiori.` 前缀，`Mda.*` 保留全名。每个产品项目位于 `src/<项目全名>/<项目全名>.csproj`。最后一列是本行程序集通过 `InternalsVisibleTo` 授权的访问者，授权本身不会引入引用。共 22 处，其中 `Rendering.D3D12`、`ViewOutput.D3D12`、`Mda.App` 在 `AssemblyInfo.cs` 声明，其余在项目文件声明。

| 产品项目 | 直接引用 | 仅间接可达 | 可访问本行内部成员的程序集 |
| --- | --- | --- | --- |
| `Animation` | `Core` | — | `Application`、`Mda.Integration.Tests` |
| `Mda.App` | `Animation`、`Application`、`Core`、`Formats`、`Physics.Runtime`、`Plugins`、`ViewOutput`、`ViewOutput.D3D12`、`ViewOutput.FFmpeg` | `Physics`、`Physics.Bepu`、`Physics.Bullet`、`Plugins.Contracts`、`Rendering.D3D12` | `Mda.Plugins.E2E.Tests`、`Mda.Integration.Tests` |
| `Application` | `Animation`、`Core`、`Formats`、`Physics` | — | — |
| `Core` | — | — | `Application` |
| `Formats` | `Core` | — | `Mda.Rendering.D3D9.Compatibility.Tests` |
| `Mda.StylePlugin.Endfield` | `Plugins.Contracts` | — | — |
| `Mda.StylePlugin.StarRail` | `Plugins.Contracts` | — | — |
| `Mda.StylePlugin.WutheringWaves` | `Plugins.Contracts` | — | — |
| `Physics` | — | — | `Application`、`Physics.Bepu`、`Physics.Bullet`、`Mda.Integration.Tests` |
| `Physics.Bepu` | `Core`、`Physics` | — | `Mda.Integration.Tests` |
| `Physics.Bullet` | `Physics` | — | — |
| `Physics.Runtime` | `Application`、`Physics.Bepu`、`Physics.Bullet` | `Animation`、`Core`、`Formats`、`Physics` | — |
| `Plugins` | `Plugins.Contracts` | — | `Plugins.Tests` |
| `Plugins.Contracts` | — | — | — |
| `Rendering.D3D12` | `Core` | — | `Mda.Integration.Tests`、`ViewOutput.D3D12` |
| `Mda.Rendering.D3D9.Compatibility` | `Formats` | `Core` | `Mda.Rendering.D3D9.Compatibility.Tests` |
| `ViewOutput` | `Application` | `Animation`、`Core`、`Formats`、`Physics` | `Mda.ViewOutput.D3D9.Compatibility.Tests`、`ViewOutput.FFmpeg.Tests`、`ViewOutput.Tests` |
| `ViewOutput.D3D12` | `Plugins.Contracts`、`Rendering.D3D12`、`ViewOutput` | `Animation`、`Application`、`Core`、`Formats`、`Physics` | `Mda.App`、`Mda.Integration.Tests` |
| `Mda.ViewOutput.D3D9.Compatibility` | `Mda.Rendering.D3D9.Compatibility`、`ViewOutput` | `Animation`、`Application`、`Core`、`Formats`、`Physics` | `Mda.ViewOutput.D3D9.Compatibility.Tests` |
| `ViewOutput.FFmpeg` | `ViewOutput` | `Animation`、`Application`、`Core`、`Formats`、`Physics` | `ViewOutput.FFmpeg.Tests` |

内部可见性会影响后续拆分。`Application/CharacterAnimationController.cs` 使用 `Core` 的 `SceneSnapshot.WithOwnedDeformedVertices` 和 `Animation` 的 `CharacterAnimator.DeferVertexSkinning`。`CharacterAnimationController.SharedPhysics.cs` 的 `CreateActorSample` 统一设置 `Physics` 的内部属性 `SharedPhysicsActorSample.ReflectionDestination`。拆分前先把顶点所有权、延迟蒙皮和物理回写的约定落实到调用者测试，再逐一替代内部访问。若回退，先恢复授权，再恢复原调用。

### 示例、工具与验证

`Mda.*` 三个示例在 `examples/`，`ViewOutput.Stage` 在 `tools/`，其余在 `tests/`。插件引用中的 `Private="false"` 保留编译引用并关闭契约程序集的自动复制。综合测试可同时引用两套引擎。

表中仅统计项目引用。`Mda.Integration.Tests` 和 `Mda.Plugins.E2E.Tests` 还会通过 MSBuild 目标暂存画风插件，`Mda.Integration.Tests` 另行暂存 Classic 托管宿主。三个测试项目通过 `Compile` 链接 `Mda.Integration.Tests/Support/MdaWorkRoot.cs`，无需引用 `Mda.Integration.Tests` 程序集。集成测试还链接 `scripts/probes/EditorRuntimeProbePlan.cs`，E2E 项目链接集成测试的 `Support/EditorTestHost.cs` 和 `Support/EditorTestHostTests.cs`。

| 消费项目 | 直接引用 | 仅间接可达 | 仅构建引用 |
| --- | --- | --- | --- |
| `Mda.CustomStylePlugin` | `Plugins.Contracts` | — | — |
| `Mda.HelloPlugin` | `Plugins.Contracts` | — | — |
| `Mda.ShowcasePlugin` | `Plugins.Contracts` | — | — |
| `ViewOutput.Stage` | `ViewOutput.D3D12`、`ViewOutput.FFmpeg` | `Animation`、`Application`、`Core`、`Formats`、`Physics`、`Plugins.Contracts`、`Rendering.D3D12`、`ViewOutput` | — |
| `PluginFixture` | `PluginFixture.PrivateDependency`、`Plugins.Contracts` | — | — |
| `PluginFixture.PrivateDependency` | — | — | — |
| `Plugins.Tests` | `Plugins` | `Plugins.Contracts` | `Mda.ShowcasePlugin`、`Mda.HelloPlugin`、`PluginFixture` |
| `Mda.ViewOutput.D3D9.Compatibility.Tests` | `Mda.ViewOutput.D3D9.Compatibility` | `Animation`、`Application`、`Core`、`Formats`、`Physics`、`Mda.Rendering.D3D9.Compatibility`、`ViewOutput` | — |
| `Mda.Rendering.D3D9.Compatibility.Tests` | `Mda.Rendering.D3D9.Compatibility` | `Core`、`Formats` | — |
| `ViewOutput.Tests` | `ViewOutput` | `Animation`、`Application`、`Core`、`Formats`、`Physics` | — |
| `ViewOutput.FFmpeg.Tests` | `ViewOutput.FFmpeg` | `Animation`、`Application`、`Core`、`Formats`、`Physics`、`ViewOutput` | — |
| `Application.Tests` | `Application`、`Physics.Bullet` | `Animation`、`Core`、`Formats`、`Physics` | — |
| `Formats.Tests` | `Formats` | `Core` | — |
| `Mda.Integration.Tests` | `Animation`、`Mda.App`、`Core`、`Physics`、`Physics.Bepu`、`Physics.Bullet`、`Physics.Runtime`、`Rendering.D3D12`、`Mda.Rendering.D3D9.Compatibility`、`ViewOutput.D3D12`、`Mda.ViewOutput.D3D9.Compatibility` | `Application`、`Formats`、`Plugins`、`Plugins.Contracts`、`ViewOutput`、`ViewOutput.FFmpeg` | `PluginFixture` |
| `Mda.Plugins.E2E.Tests` | `Animation`、`Mda.App`、`Application`、`Core`、`Formats`、`Physics`、`Plugins`、`Plugins.Contracts`、`Rendering.D3D12`、`Mda.Rendering.D3D9.Compatibility`、`ViewOutput`、`ViewOutput.D3D12`、`Mda.ViewOutput.D3D9.Compatibility` | `Physics.Bepu`、`Physics.Bullet`、`Physics.Runtime`、`ViewOutput.FFmpeg` | — |

另有四个工具项目未列入解决方案。`tools/Yukiori.PmxScan` 引用 `Formats`。`tools/perf/bench` 引用 `Mda.App`、`ViewOutput.D3D12`、`ViewOutput.FFmpeg` 和 `Physics.Runtime`。`tools/perf/frame-study` 引用两项输出和 `Physics.Bullet`。`tools/perf/platform-probe` 直接依赖 Avalonia 和 Vortice.DXGI，无项目引用。

## NuGet 包、原生库与运行条件

| 路径 | 包与资源来源 | 在哪里生效 |
| --- | --- | --- |
| 角色与格式 | `Core` 无项目或包引用。`Formats` 直接引用 SharpZipLib 1.4.2，嵌入 `Resources/cp932-duplicates.bin` | `Application` 及其消费者传递引入压缩库。`InteractionDiagnostics` 有 Windows 线程诊断调用，CPU 路径依然以 Windows 为目标 |
| 物理 | `Physics.Bepu` 引用 BepuPhysics 2.4.0，传递引入 BepuUtilities 2.4.0。`Physics.Bullet` 按 `BulletNativeLibrary`、`SoftBodyNativeLibrary` 条件复制 `mmd_bullet.dll` 和 `mmd_bullet_soft.dll` | `Physics.Runtime` 引用两个托管实现。BepuMmd 可独立运行，Bullet 刚体、软体和旧 Bepu 的独立软体路径按需调用相应原生桥接 |
| Modern | `Rendering.D3D12` 引用 Vortice.Direct3D12 和 Vortice.D3DCompiler 2.3.0，传递到 Vortice.DXGI、DirectX、Mathematics、SharpGen 等 | 反射使用 `d3dcompiler_47.dll`，DXC 由 `tools/dxc` 提供。`MikktspaceNativeLibrary` 指定 `mmd_mikktspace.dll`，供求值后 UV 的切线生成使用。可选 FSR、XeSS 从 `tools/upscaling` 加载 |
| Classic | [EditorClassicCompatHost](../../src/Mda.App/EditorClassicCompatHost.cs) 检查 `classic-host/` 中的两项 D3D9 托管 DLL 和输出项目的 `.deps.json`，[ClassicCompatRuntimeLoader](../../src/Yukiori.ViewOutput/ClassicCompatRuntimeLoader.cs) 经默认加载上下文取得工厂 | `tools/classic/` 放置 `Mda.D3D9.Compatibility.dll` 原生桥、`d3dx9_43.dll` 和 `d3dcompiler_43.dll`。兼容层独立处理 MME/FX，不读取 Modern 着色器 |
| 宿主与输出 | `Mda.App` 引用 Avalonia.Desktop、Avalonia.Themes.Fluent、SukiUI、Pfim，传递引入 SkiaSharp 等。`ViewOutput.Stage` 直接引用 SkiaSharp | `ViewOutput` 的 Windows 音频经 `winmm.dll`。`ViewOutput.FFmpeg` 通过子进程调用外部工具。插件由 `Plugins/PluginLoadContext.cs` 解析共享契约、私有程序集和原生依赖 |

### 嵌入着色器

- [Rendering.D3D12.csproj](../../src/Yukiori.Rendering.D3D12/Yukiori.Rendering.D3D12.csproj) 把 `Shaders/*.hlsl` 映射到 `D3D12.Shaders.` 前缀，把 `Shaders/ModernV2/*.hlsl` 和 `*.hlsli` 映射到 `D3D12.ModernV2.Shaders.` 前缀。基线分别是 52、15、8 个文件，读取者为 `D3D12EmbeddedShaders` 与 `ModernV2ShaderLibrary`。另嵌入 `Fsr1.*` 头文件、`Smaa.*` 着色器与查找表及两者许可。
- 三个 `Mda.StylePlugin.*` 各自在程序集内以文件名和 `V2.<文件名>` 嵌入 `Shaders/*.hlsl`、`Shaders/V2/*.hlsli`，经 `Plugins.Contracts` 提供源码。示例 `Mda.CustomStylePlugin` 使用 `Shaders.V2.` 前缀。资源逻辑名和读取端要一起核对。

## 构建与发布入口

1. [global.json](../../global.json) 指定 SDK 10.0.102，允许同系列补丁。[Directory.Build.props](../../Directory.Build.props) 统一 `net10.0`、锁文件与 `ModernCacheRoot`。在 [.github/workflows/build.yml](../../.github/workflows/build.yml) 中，`scripts/ci-native-deps.ps1` 准备 Bullet、MikkTSpace 和 DXC，随后运行 `dotnet restore Yukiori.slnx --locked-mode` 与 `dotnet build Yukiori.slnx -c Release --no-restore`，构建同时传入原生库路径属性。
2. [App 项目](../../src/Mda.App/Mda.App.csproj) 的 `StageBundledStylePlugins`、`StageClassicHost` 及对应的 `ForPublish` 目标默认分别生成 `plugins/<id>/`、`classic-host/`。插件目录只含清单、DLL、`.deps.json`。这两组 MSBuild 目标独立于上表的项目引用。
3. `scripts/ci-windows-build.ps1` 自包含发布 `src/Mda.App`，目标 `win-x64`，带入 FFmpeg 和 DXC。`ci-stage-upscalers.ps1` 装配可选超分，`ci-stage-classic.ps1` 构建 `compatibility/d3d9-mme-host` 与 `native/Mmd.Modern.D3D9.Compatibility` 并装配 Classic 原生运行库。`ci-package-installer.ps1` 检查原生可移植性，再调用 `installer/MDA.iss`。另见 [发布工作流](../../.github/workflows/release.yml) 和 [构建文档](build.md)。仅运行托管构建无法证明这些文件可用。

## 按调用者迁移与回退

下表是基线中的职责交叉和建议顺序。路径沿用上表的项目简称。每次先保留旧入口与独立预期，切换一个调用方并比对，再考虑删除旧实现。各步可单独回退。

| 顺序 | 现有调用点和待分离职责 | 验收与回退 |
| --- | --- | --- |
| 1. 角色绑定 | `App/EditorProjectWorkspace.cs` 负责路径、限制和贴图，调用 `Formats` 的 PMX 静止姿态适配器。`SceneMotionAsset` 用 `VmdReader` 读动作。`SceneAnimationSession.ControllerPreparation.cs` 将过滤后的 `RuntimeMotion` 交给 `CharacterAnimationController`。先在 `Application` 共用模型与动作准备，保留编辑器输入策略 | 从公开角色入口和场景入口分别验证空动作、无匹配、小数帧、骨矩阵和 Morph。偏差时先恢复编辑器构造调用，保留原适配器 |
| 2. 物理 | `EditorProjectWorkspace.CreatePhysicsProvider` 调用 `Physics.Runtime/ProjectPhysicsRuntime.ProjectProvider.cs`（隔离的工程适配器桥接）。纯策略值契约已拆至 `Application/ProjectPhysicsSettings.cs`，`Physics.Runtime/ProjectPhysicsRuntime.cs` 仅解析 `ProjectPhysicsSettings` 到无界面 `CharacterPhysicsProvider`（`CharacterPhysicsProvider.cs` 零引用 `Application`），复用 `Physics/SharedCharacterPhysicsSession.cs` 的世界寿命管理 | 显式选择优先，v10+ 新工程默认 BepuMmd，PMM 与旧 v2–v9 继承 Bullet 2.75。核对重置、异常和释放。回退时可独立回退 C12 拆分，不改变既有公开签名与默认求解器策略 |
| 3. 求值与时间 | `CharacterAnimationController` 构造时经 `PmxCharacterRigAdapter` 绑定，`SampleAt` 复用 `Animation/CharacterAnimator`。IK、约束顺序、蒙皮留在 Animation。`SceneProjectSession` 管工程，`SceneAnimationSession.Seek/Advance` 管编辑器 30 fps 时钟。独立宿主的持续推进与编辑器片尾分开，保留 `SampleBoneWorldMatrices` 等按需路径 | 比对跳转、片尾、快照寿命和释放。先将场景调用切回原会话，再移除新时间入口。仅依赖图无法证明避免了顶点计算 |
| 4. 文件与持久化 | `Application/PortableModelAssets.cs` 调用 `Core/PmdWriter.cs`。先让写出调用方转到 Formats，再处理 `Core/Model.cs` 的 `PmdReader` 与 `PmdTail.cs`，避免 Core 反向引用 Formats。`PmmProjectReader`、`Formats/PmaProjectStore.cs` 均在 Application，PMC 筛选在 `ViewOutput.D3D9.Compatibility/D3D9ClassicProjectStore.cs` | 以 `PmdWriterTests`、`PortableSceneProjectTests` 核对 CP932、尾部和工程往返。保留旧工程读路，先恢复原写入调用 |
| 5. 演示 | `Application/EngineShowcaseController.cs` 使用 `Core/EngineShowcaseScene.cs`，`Core/RayGiDemoScene.cs` 供光照及快照测试建场。先迁移测试建场，再处理演示控制器与场景 | 对照 `EngineShowcaseTests`、`RayGiDemoSceneTests`，需要回退时让调用者恢复原构造入口 |
| 6. 光追与阴影 | `Core/RayGiScene.cs` 惰性构建 `RayGiBvh`，`SceneSurfacePicker` 复用相交算法。先保留 CPU 拾取与几何计算，逐个迁移 `D3D12RayGiRenderer` 和 `D3D12PathTracingRenderer` 的 GPU 布局。再从 `D3D12ViewQuality`、`ModernV2SceneAnalyzer` 追踪 `ModernDirectionalShadowProjection`、`PerCharacterShadowProjection`、`SceneCsmProjection`，先解开演示调用 | 分别验证拾取、BVH、投影与离屏图像。`PmmOriginalSelfShadowAdapter` 和 `D3D9ClassicPassInputs` 共用 `OriginalShadowTransform`，保留原版语义。回退时先恢复投影调用，再恢复 GPU 数据适配与资源绑定 |

## 受控播放的时间与物理交接

受控 PMM 和场景共用 Application 的 `PlaybackStepPlan`。宿主给出展示帧和经过秒数，计划按 120 Hz 最多求解十步。剩下的完整步只计入丢时并移动采样网格，小数秒留到下次。显式 PMM 目标帧不能补足缺少的经过时间。会话成功发布后才提交网格和余量。

- 编辑器按时间升序补齐跨过的角色末帧，同帧共用一次边界。角色控制器在骨骼完成后记录有效姿态，未挂接也有效。展示可以延迟蒙皮。真实步从末帧或更晚开始且已有完成记录时，才能冻结该角色。实时宿主可让物理角色继续运动，末帧冲量只按动作时钟消费。
- 中间末帧按当时的控制轨和父子顺序求值。Animation 完成约束、IK 和蒙皮。Physics 持有世界和后端，接收整批角色目标并回写刚体。只读反射保留已解父骨和位移基准，不积分、不发冲量、不推进噪声、不发布软体碰撞面。正式冻结展示保留软体投影，编辑器活动关节仍按原规则修正。
- 子角色按依赖顺序读取父骨。重置或刚接入且没有实解时，用本次动画输入求出初始物理后骨。活动父角色的物理前骨取当前准备值，尚未完成的物理后骨取上次实解。冻结父角色已经完成两阶段求值，直接提供本边界的投影。展示和临时投影不改写实解历史。
- 求解中途失败后，已发布的画面与骨矩阵保持同一次采样，继续推进前须成功定位或重置。旧无控制独立播放、交互草稿和稳定化保留各自的时间入口。后端继承规则仍由工程设置决定，与渲染器无关。

## 3E 逻辑五模块边界与全量 DAG 守卫

在保持零新增 `.csproj`、零改动 39 份 `packages.lock.json` 与 2C `1.0.0` 单角色稳定 SDK 契约（[CONTRACT.md](../../scripts/sdk/CONTRACT.md)、[ContractV1.cs](../../scripts/sdk/sample/ContractV1.cs)）冻结的前提下，3E（Wave 1–3）已在 `src/Yukiori.Application/` 与 `src/Yukiori.Physics.Runtime/` 内完成 C01–C12 全部 12 条跨层解耦、L257 显式预览补算契约与五模块逻辑 DAG 治理。

- **面向 Yukiori 开发者（最短接入路径）**：单角色稳定接入直接走 `PmxCharacterLoader.Load` + `CharacterAnimationController`；实验性无界面多角色实时接入直接走 `RealtimeRosterActor` + `RealtimeRosterSession` / `SharedReplaySession`，物理后端通过 [CharacterPhysicsProvider](../../src/Yukiori.Physics.Runtime/CharacterPhysicsProvider.cs) 或 [ProjectPhysicsRuntime.ResolveProvider](../../src/Yukiori.Physics.Runtime/ProjectPhysicsRuntime.cs) 获取，全程无需 `EditableSceneObject`、`SceneCompositionEditor`、工程文件或渲染器。
- **面向 MDA 创作者与编辑器维护者（兼容承诺）**：所有旧工程（PMA/PMC/PMM）、1E 物理默认与继承规则（v10+ 新工程默认 `BepuMmd`，v2–v9 与导入 PMM 继承 `Bullet 2.75`）、编辑期预览与撤销体验均 100% 保持兼容；编辑器对象与工程提供者通过 `EditableSceneObjectRuntimeMapping`、`*.EditableCompat.cs`、`OfflineProjectFrameRunner.cs` 与 [ProjectPhysicsRuntime.ProjectProvider.cs](../../src/Yukiori.Physics.Runtime/ProjectPhysicsRuntime.ProjectProvider.cs) 桥接。

`src/Yukiori.Application/` 全部 160 份 `.cs` 文件（含 `#137` `Commands/*.cs`、`#138` `CharacterFrozenAttachmentReprojector.cs` 与 C12 新增 [ProjectPhysicsSettings.cs](../../src/Yukiori.Application/ProjectPhysicsSettings.cs)）按单一逻辑归属划入以下五模块，并由自动化 DAG 守卫强制零漏盘、零重盘：

| 逻辑模块 | 文件数 | 代表职责与关键入口 | 严格禁止的依赖方向 |
| --- | ---: | --- | --- |
| `Yukiori.Runtime` | 54 | 单份求值、蒙皮/IK/Morph、共享物理步进协调与快照发布（`PmxCharacterLoader`、`CharacterAnimationController` 及其 5 个内部协作者、`RuntimeSceneObject`、`SceneMotionDetachment`、`SceneAnimationSession` 含 `HasPendingPreviewLeaves`/`FlushPendingPreviewLeaves`） | 禁止反向引用 `Timeline`、`Realtime`、`Mda.Editing`、`Mda.Projects` 及 `MotionEditing`/`Commands` 命名空间（仅少量已冻结的 Wave 1 兼容重载与共享值 DTO 在白名单内受单调收敛监控） |
| `Yukiori.Timeline` | 25 | 按目标帧/30fps 定位、回跳、PMM 控制轨与离线帧步进（`SceneAnimationSession.SceneTracks`、`VmdSceneTracks`、`VmdMotionSnapshot`、`PmmProjectPlayback`、`OfflineFrameRunner`） | **零豁免禁止引用 `Yukiori.Realtime` 与 `Commands` 命名空间**；禁止引用编辑器/工程控制器（`PmmAccessorySampleInputs`/`PmmAccessoryScene` 对 `MotionEditing` 仅存 2 条共享值 DTO 冻结白名单受单调收敛监控） |
| `Yukiori.Realtime` | 6 | 外部时钟连续推进、动态名册进出场、双角色历史重放与独立/配对/循环时钟（`RealtimeRosterActor`、`RealtimeRosterSession`、`SharedReplaySession`、`SceneAnimationSession.{Realtime,Roster,ActorClocks}`） | **零豁免禁止引用 `Yukiori.Timeline`**；禁止引用编辑器/工程控制器与 `MotionEditing`/`Commands` 命名空间 |
| `Mda.Editing` | 44 | 构图/灯光/画风编辑、外亲撤销历史（`SceneOutsideParentHistory`）、`MotionEditing/*`、统一命令协议（`Commands/*`）、`SceneProjectSession*` 与兼容桥接（`EditableSceneObjectRuntimeMapping`、`*.EditableCompat`、`OfflineProjectFrameRunner`） | 仅可向下调用 `Runtime` / `Timeline` / `Realtime` 及 `Projects` 契约 |
| `Mda.Projects` | 31 | PMA/PMC 持久化（`Formats/*`）、纯物理策略值契约（`ProjectPhysicsSettings`）、工程配置与提供者接口（`ProjectSettings`）、PMM 导入/导出与便携资产 | **零豁免禁止引用 `Yukiori.Realtime`** |

`src/Yukiori.Physics.Runtime/` 的 C12 三分界：

1. [CharacterPhysicsProvider.cs](../../src/Yukiori.Physics.Runtime/CharacterPhysicsProvider.cs)：完全独立于 `Yukiori.Application` 的无界面物理工厂（支持 `BepuMmd`、`Bullet`、旧 `Bepu`）。
2. [ProjectPhysicsRuntime.cs](../../src/Yukiori.Physics.Runtime/ProjectPhysicsRuntime.cs)：将已校验的 `ProjectPhysicsSettings` / `ProjectPhysicsBackend` 解析为 `CharacterPhysicsProvider` 或独立刚体后端，零引用 `IProjectPhysicsBackendProvider` 与 `EditableSceneObject`。
3. [ProjectPhysicsRuntime.ProjectProvider.cs](../../src/Yukiori.Physics.Runtime/ProjectPhysicsRuntime.ProjectProvider.cs)：唯一承载 `CreateProjectProvider`（`IProjectPhysicsBackendProvider` / `ProjectSettingsBackendProvider`）的薄桥接分部，复用 `ResolveProvider` 零重复求解器分支；若后续获准将工程层物理拆包为独立 `.csproj`，可将此桥接文件迁出并重命名为独立静态入口类型（C# `partial class` 不可跨程序集），无需改动中立求解器路由逻辑。

## 自动回归

[项目图与锁文件检查](../../tests/Mda.Integration.Tests/YukioriRuntimeBoundaryTests.cs) 从解决方案定位入口，递归检查显式项目引用、包引用、程序集和框架引用，再核对入口锁文件的传递依赖。CPU 检查以 Core、Animation、Application、Physics.Runtime 为根，覆盖当前格式与两种物理实现，排除 App、渲染与输出项目及本仓库的 GUI/GPU 包族。两套引擎分别从渲染与输出入口检查相反方向。引入新的中立依赖无需修改检查规则。

[C# 词法边界扫描器](../../tests/Mda.Integration.Tests/Architecture/CSharpBoundaryScanner.cs)（配套正负自测 [CSharpBoundaryScannerTests.cs](../../tests/Mda.Integration.Tests/Architecture/CSharpBoundaryScannerTests.cs)）驱动 [YukioriThreeEBoundaryTests.cs](../../tests/Mda.Integration.Tests/Architecture/YukioriThreeEBoundaryTests.cs) 与 [YukioriTimelineDecoupleBoundaryTests.cs](../../tests/Mda.Integration.Tests/Architecture/YukioriTimelineDecoupleBoundaryTests.cs)，执行四类自动守卫：① `src/Yukiori.Application/` 全量 160 文件零漏盘/零重盘校验（任何未归类新增 `.cs` 立即阻断）；② 五模块单向 DAG 与双驱动零豁免互斥（兼查 `using`/`using static`/别名/限定名与冻结白名单防漂移）；③ C01–C12 全部解耦边界与 C12 物理策略/提供者分离；④ [ProjectPhysicsRuntimeTests.cs](../../tests/Mda.Integration.Tests/Physics/ProjectPhysicsRuntimeTests.cs) 验证默认 `BepuMmd`、继承 `Bullet`、旧 `Bepu` 耦合拒绝与无 `EditableSceneObject` 的 `ResolveProvider`。

上述检查按当前项目的字面路径与 C# 源码词法扫描，保守计入条件引用，不执行 MSBuild、不加载原生库。锁文件覆盖已还原的包图。动态加载、嵌入资源、设备可用性和外部宿主行为另行验收。原有 `StageCAcceptanceAndDecouplingTests` 保留 Core 零项目与包引用、内部可见性和 App 直接引用约束。`ModernV2CoreTests`、`ModernRenderingBoundaryTests` 与插件 F08 用例检查编译后的程序集。

在仓库根完成 Release 构建（`dotnet build Yukiori.slnx -c Release`）后运行下列无设备检查。新增架构守卫由 CI 的 `Mda.Integration.Tests` 非 Editor 分组执行。

```powershell
dotnet test tests/Mda.Integration.Tests -c Release --no-build --no-restore --filter "FullyQualifiedName~YukioriRuntimeBoundaryTests|FullyQualifiedName~YukioriThreeEBoundaryTests|FullyQualifiedName~YukioriTimelineDecoupleBoundaryTests|FullyQualifiedName~CSharpBoundaryScannerTests|FullyQualifiedName~ProjectPhysicsRuntimeTests|FullyQualifiedName~StageCAcceptanceAndDecouplingTests.ModuleBoundaries_|FullyQualifiedName~ModernV2CoreTests.CoreAndContractsMaintainZeroGpuGuiOrExternalDependencies|FullyQualifiedName~ModernRenderingBoundaryTests.ModernRenderAndOutputDependencyGraphsContainNoMmeAssembly"
dotnet test tests/Mda.Plugins.E2E.Tests -c Release --no-build --no-restore --filter "FullyQualifiedName~T1_F08_01_|FullyQualifiedName~T1_F08_02_|FullyQualifiedName~T1_F08_03_|FullyQualifiedName~T2_F08_02_"
```
