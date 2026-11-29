---
title: 插件 API 2 开发规范
---

[文档首页](../index.md)

# MDA 插件 API 2 开发规范

调试插件前可从 [GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases) 下载安装对应版本的 MDA，插件接口行为以目标宿主版本为准。

## 1. 适用范围、架构中立与无插件强依赖原则

MDA 当前插件契约版本为 **API 2**（`apiVersion: 2`，不保留 API 1 兼容），通过零外部依赖的中立契约程序集 `Mmd.Modern.Plugins.Contracts`（`AssemblyVersion` 为 `2.0.0.0`，仅依赖 BCL 与 `System.Numerics`，绝不引用或暴露 Avalonia、D3D12 或 Vortice 类型）向插件开放五大能力域。

1. **引擎边界**：现代 Direct3D 12 渲染管线按声明的渲染扩展接入风格、后处理与天空环境；经典渲染引擎（Direct3D 9 / MME）保持原版 MMD／MME 着色与光照行为，不加载或执行现代渲染插件。`Mmd.Modern.Core` 保持完全中立。
2. **进程内可收集生命周期**：插件启用后在独立可收集的 `PluginLoadContext` 中加载（与主程序同进程、同权限，不设安全沙箱）。停用或卸载插件时，宿主撤回其注册扩展并调用 `StopAsync` / `DisposeAsync`。
3. **无强依赖原则（工程可迁移与安全回退）**：
   - 插件在工程中产生的所有自定义数据、全局画风参数、后处理栈与天空环境配置，一律写入 `.pma`/`.pmc` 原生的 `OptionalExtensions`（及内容寻址 `AdditionalResources`），**绝不使用 `RequiredExtensions`**。
   - 未安装对应插件的用户必须能无障碍打开工程：缺失的画风安全回退至基线渲染并支持一键启用/替换，缺失的后处理效果在界面中标灰跳过，缺失的天空环境安全回退至默认关闭态；未修改的扩展数据在工程保存时自动无损往返保留。
   - 资产导入器（`io.importers`）必须产出标准中立工程数据（网格、动作、姿势、灯光包），导入完成后工程完全脱离插件依赖。
4. **目录与默认启用约定**：随附官方画风插件位于程序安装目录 `plugins/<plugin-id>/` 并默认启用（启用状态记录于 `Plugins/enabled.json`）；通过“帮助 → 插件”导入或拖放的第三方 `.zip` 插件包解包至 `Plugins/`，默认处于停用状态，需用户手动启用。

---

## 2. 清单文件 `mda-plugin.json` 与能力授权（20 项）

每个插件包根目录必须提供 `mda-plugin.json`（UTF-8 JSON，无 BOM，上限 `64 KiB`，最大嵌套深度 `12`）。解析器执行严格白名单校验，不允许未定义字段、重复字段或未声明 `capabilities`。

### 2.1 字段定义

| 字段 | 类型 | 必填 | 格式与约束 |
|---|---|---|---|
| `schemaVersion` | 整数 | 是 | 固定为 `1` |
| `id` | 字符串 | 是 | 长度 `1–128`，以小写字母开头，仅允许小写字母、数字、`.`、`_`、`-` |
| `name` | 字符串 | 是 | 默认显示名称，最长 `200` 个字符 |
| `version` | 字符串 | 是 | `2` 至 `4` 段纯数字版本号（如 `1.0.0`） |
| `entryAssembly` | 字符串 | 是 | 入口 `.dll` 在插件目录内的相对路径（不能为绝对路径或带盘符） |
| `entryType` | 字符串 | 是 | 实现 `IMdaPlugin` 的完整类型名（含命名空间，须具公共无参构造函数） |
| `apiVersion` | 整数 | 是 | 固定为 `2`（`apiVersion: 1` 将直接被宿主拒绝） |
| `minimumHostVersion` | 字符串 | 是 | 最低兼容的 MDA 版本号（`2` 至 `4` 段数字，如 `0.1.0`） |
| `capabilities` | 字符串数组 | **是** | **API 2 必填**，最多 `64` 项，每项须为 `PluginCapabilities.All` 中定义的标准能力 ID |
| `dependencies` | 对象数组 | 否 | 最多 `64` 项；每项含必填 `id`、`minimumVersion` 与选填 `maximumVersion`；无依赖可传 `[]` |
| `description` | 字符串 | 否 | 默认描述说明，最长 `2048` 个字符 |
| `author` | 字符串 | 否 | 作者或维护团队名称，最长 `200` 个字符，不允许换行 |
| `localizedNames` | 语言映射对象 | 否 | 最多 `64` 个语言键（推荐 `"zh-CN"`、`"en"`、`"ja"`）；单行非空，最长 `200` 字符 |
| `localizedDescriptions` | 语言映射对象 | 否 | 最多 `64` 个语言键；最长 `2048` 字符 |
| `providesStyles` | 字符串数组 | 否 | 最多 `64` 项；声明风格标识（slug），**声明该字段时 `capabilities` 必须包含 `"rendering.styles"`** |

### 2.2 五大能力域与全部 20 项标准能力

宿主通过 `IPluginContext.Services` 对以下能力实施严格门控；插件管理窗口亦会按域展示对应能力徽章：

| 能力域 | 能力标识 (`PluginCapabilities.*`) | 开放宿主服务 / 允许注册的扩展接口 |
|---|---|---|
| **Domain 1：场景/工程操控** | `workspace.read` | `IWorkspaceService.GetSnapshotAsync` / `GetActorMotionAsync` / `GetSceneTracksAsync` |
| | `workspace.scene` | `IWorkspaceTransaction` 模型增删、变换、重命名、用途与显隐 |
| | `workspace.materials` | `IWorkspaceTransaction` 默认画风、模型覆写、全局参数、材质角色/模式绑定、后处理栈 |
| | `workspace.animation` | `IWorkspaceTransaction` IK/表情/物理开关、姿态草稿、骨骼/表情/IK/相机/主光/自阴影关键帧与 `IWorkspaceService.SeekAsync` |
| | `workspace.lighting` | `IWorkspaceTransaction` 现代原生多光源、灯光分组、环境/曝光参数、天空环境（走 `TryFreezeLightingOnly` 热更新不重置物理） |
| | `workspace.settings` | `IWorkspaceTransaction.UpdateProjectSettings` 与 `SetSelection` |
| **Domain 2：声明式 UI 与交互** | `editor.commands` | 注册 `IPluginCommand`（`PluginCommandContext` 含语言、选中摘要、宿主 UI 服务） |
| | `editor.menus` | 注册 `IPluginMenuContributor`（挂入顶栏“插件”主菜单、现有菜单及右键菜单） |
| | `editor.panels` | 注册 `IPluginPanelProvider`（双形态工具面板：右侧“插件”聚合页签 + 独立弹出窗口） |
| | `editor.ui` | 获取 `IEditorUiService`（参数表单弹窗、文件/目录选择器、可取消进度条、状态通知） |
| **Domain 3：D3D12 渲染管线** | `rendering.styles` | 注册 `IRenderingStyleProvider`（表面画风 + 可选 VS/描边着色器钩子） |
| | `rendering.postprocess` | 注册 `IPostProcessEffectProvider`（屏幕空间多 Pass 后处理） |
| | `rendering.environment` | 注册 `ISkyEnvironmentProvider`（可选天空/IBL 环境光） |
| **Domain 4：导入导出与离线钩子** | `io.importers` | 注册 `IPluginAssetImporter`（产出中立网格/动作/姿势/灯光包） |
| | `io.exporters` | 注册 `IPluginAssetExporter`（消费只读 `WorkspaceSnapshot` / 轨道快照） |
| | `export.frame_processors` | 注册 `IPluginExportFrameProcessor`（离线逐帧像素缓冲 + 有理数时间戳 + 场景元数据） |
| | `export.sinks` | 注册 `IPluginExportSinkProvider`（自定义离线封装输出 `IPluginExportSink`） |
| **Domain 5：事件总线与持久化** | `editor.events` | 获取 `IPluginEventBus`（非阻塞有序事件订阅，播放期 `FrameChangedEvent` 最新帧合批） |
| | `storage.settings` | 获取 `IPluginSettingsStorage`（`Plugins/settings/<plugin-id>.json` 原子持久化） |
| | `storage.project` | 获取 `IPluginProjectStorage`（锁死 `plugin.<plugin-id>.*` 可选扩展与内容寻址资源） |

### 2.3 清单示例

```json
{
  "schemaVersion": 1,
  "id": "mda.examples.api2-showcase",
  "name": "API 2 全域能力展示（示例）",
  "version": "1.0.0",
  "entryAssembly": "Mda.Api2ShowcasePlugin.dll",
  "entryType": "Mda.Api2ShowcasePlugin.Api2ShowcasePlugin",
  "apiVersion": 2,
  "minimumHostVersion": "0.1.0",
  "dependencies": [],
  "capabilities": [
    "workspace.read",
    "workspace.lighting",
    "editor.commands",
    "editor.menus",
    "editor.panels",
    "editor.ui",
    "rendering.postprocess",
    "rendering.environment",
    "io.importers",
    "io.exporters",
    "export.frame_processors",
    "export.sinks",
    "editor.events",
    "storage.settings",
    "storage.project"
  ]
}
```

---

## 3. 插件入口、服务门控与五大能力域接口

### 3.1 插件入口 `IMdaPlugin` 与 `IPluginContext`

`entryType` 实现 `IMdaPlugin`（继承 `IAsyncDisposable`）：

- `StartAsync(IPluginContext context, CancellationToken cancellationToken)`：
  - 通过 `context.Services.GetService<T>()` / `TryGetService<T>(out T?)` / `IsCapabilityGranted(cap)` 获取能力门控宿主服务；未在清单中声明对应能力时 `GetService<T>()` 抛出 `UnauthorizedAccessException`。
  - 通过 `context.Log.Write(level, message, ex)` 写入宿主托管诊断日志（宿主不长期持有插件异常对象）。
  - 仅在 `StartAsync` 期间调用 `context.RegisterExtension(capabilityId, registrationId, extension)` 注册扩展。`registrationId` 须符合标识符规范（小写字母开头，仅含 `[a-z0-9._-]`）。
- `StopAsync` / `DisposeAsync`：释放订阅与托管状态；插件停用或 `StartAsync` 异常时宿主自动撤回全部扩展并释放作用域服务。

### 3.2 Domain 1 — 场景与工程事务 (`IWorkspaceService`)

- **线程安全只读快照**：`GetSnapshotAsync`、`GetActorMotionAsync(objectId)`、`GetSceneTracksAsync()` 返回完全不可变快照（`WorkspaceSnapshot`、`SceneSnapshot`、`ModelSnapshot`、`MaterialSnapshot`、`BoneSnapshot`、`MorphSnapshot`、`PoseDraftSnapshot`、`NativeLightSnapshot`、`LightGroupSnapshot`、`PostProcessEntrySnapshot`、`SkyEnvironmentStateSnapshot`、`SelectionSnapshot`、`PlaybackSnapshot`）。
- **单步原子撤销事务**：所有修改一律通过 `await workspace.EditAsync("撤销说明", tx => ..., ct)` 提交。宿主自动将回调调度至 UI 线程并在单个 `EditorProjectWorkspace` 撤销步骤中执行；回调内抛出异常（含权限不足）会触发完整回滚，成功后支持 `Ctrl+Z` 一步撤销。
- **时间跳转**：`await workspace.SeekAsync(frame, runPhysicsPreRoll: true, ct)`（需 `workspace.animation`）。

### 3.3 Domain 2 — 声明式 UI、菜单与双形态面板

1. **命令与菜单**：
   - `IPluginCommand` 使用 `LocalizedText Title` / `Description` 与 `ExecuteAsync(PluginCommandContext context, CancellationToken ct)`；`context` 携带当前语言 `Language`、选中摘要 `Selection` 与可选 `IEditorUiService? Ui`。
   - `IPluginMenuContributor` 返回 `PluginMenuContribution` 列表，可挂入 `PluginMenuLocation` 的全部 13 个目标位置：`PluginsMainMenu`（顶栏“插件”主菜单）、`FileMenu`、`EditMenu`、`ModelMenu`、`MotionMenu`、`ViewMenu`、`ExportMenu`、`HelpMenu` 以及 5 类右键菜单（`ModelContextMenu`、`BoneContextMenu`、`LightContextMenu`、`ViewportContextMenu`、`TimelineContextMenu`），支持 `IsEnabled` / `IsVisible` 动态谓词与多级 `SubItems`。
2. **19 种声明式 UI 节点 (`PluginUiNode`)**：
   自动响应深/浅主题与 `zh-CN`/`en`/`ja` 三语实时切换：
   - 布局与展示：`PluginUiColumn`、`PluginUiRow`、`PluginUiSection`、`PluginUiText`、`PluginUiSeparator`、`PluginUiStatusCard`、`PluginUiList`
   - 基础输入：`PluginUiButton`、`PluginUiToggle`、`PluginUiSlider`、`PluginUiNumberBox`、`PluginUiDropdown`、`PluginUiColorPicker`、`PluginUiVectorInput`、`PluginUiTextInput`
   - 场景选择器：`PluginUiTextureSlotPicker`、`PluginUiModelPicker`、`PluginUiMaterialPicker`、`PluginUiBonePicker`
3. **双形态工具面板 (`IPluginPanelProvider` / `IPluginPanelDefinition`)**：
   - 仅当至少存在一个已启用的停靠面板时，右侧检查器才会显示统一的 **“插件”聚合页签**；无活跃面板时不占检查器空间。
   - 设置 `CanPopOut = true` 时，用户可将面板弹出为独立非模态工具窗口（`EditorPluginToolWindow`），并在需要时重新停靠；面板通过 `OnActionAsync` 持久化内部状态并按需触发 `StateChanged` 重建节点树。
4. **宿主交互服务 (`IEditorUiService`)**：
   - `ShowFormAsync(PluginFormRequest)`（模态参数表单弹窗）
   - `PickOpenFilesAsync` / `PickSaveFileAsync` / `PickFolderAsync`
   - `RunWithProgressAsync(title, work, isCancellable)`（可取消进度对话框）
   - `NotifyStatus(message, severity)`（状态栏通知）

---

## 4. Domain 3 — Direct3D 12 渲染管线 (`space2` ABI)

### 4.1 表面画风、`StyleParameters` 与 VS / 描边着色器钩子

注册 `IRenderingStyleProvider` 推荐继承 `RenderingStyleDefinitionBase`（其 `DefaultStylizedShading.Contrast` 已默认为中性 `0f`，可直接通过 D3D12 参数校验）。

- **工程级全局参数 (`StyleParameters`)**：在风格定义中声明 `StyleParameterDescriptor` 列表后，检查器自动生成参数控件并将值保存至工程 `OptionalExtensions["org.mda.style-global-parameters"]`，在 `BuildMaterialDrawData(StyleDrawContext)` 中通过 `context.StyleGlobalParameters` 读取。
- **统一 `space2` 资源绑定 ABI**（受 `StyleResourceLimits` 限制）：
  - `b0, space2`：常量缓冲区（上限 `4096` 字节），使用 `StyleConstantBufferBuilder` 按 16 字节对齐打包；
  - `t0..t11, space2`：最多 `12` 个 `Texture2D<float4>`（场景纹理或内联 `StyleInlineTexture`）；
  - `t12..t15, space2`：最多 `4` 个 `StructuredBuffer<T>`（`MikkTangentCorners` 或 `CustomStructured`）；
  - `s0..s3, space2`：内置采样器 `MdaLinearWrapSampler`、`MdaLinearClampSampler`、`MdaPointWrapSampler`、`MdaPointClampSampler`。
- **几何需求标志 (`StyleGeometryRequirements`)**：`SubTextureUv`、`FrontFace`、`PrimitiveId`、`MikkTangentCorners`、`RawRadialSeeds`、`ModelSpacePosition`、`ModelSpaceNormal`。
- **着色器钩子掩码 (`StyleShaderHookMask`)**：
  除表面像素钩子（`LightResponse`、`PaletteFactor`、`Specular`、`AlbedoTransform`、`PrimarySurfacePost`、`FinalEntryPre`、`FinalEntryPost`）外，API 2 新增 4 个 opt-in 顶点与描边钩子（未启用零额外编译与运行开销，启用后纳入 FXC SM 5.1 缓存）：

| `StyleShaderHookMask` 标志 | HLSL 条件宏 | 需实现的 HLSL 函数签名 | 作用阶段 |
|---|---|---|---|
| `VertexDeform` | `MDA_STYLE_HOOK_VERTEX_DEFORM` | `void MdaStyleVertexDeform(inout Input v)` | 表面顶点变换前变形（仅 `MDA_STYLE_TARGET_VS`） |
| `VertexCustomData` | `MDA_STYLE_HOOK_VERTEX_CUSTOM_DATA` | `void MdaStyleVertexCustomData(Input v, inout SurfaceOutput o)` | 写入自定义插值 `o.MdaCustom0`（`TEXCOORD8`）与 `o.MdaCustom1`（`TEXCOORD9`） |
| `OutlineVertex` | `MDA_STYLE_HOOK_OUTLINE_VERTEX` | `void MdaStyleOutlineVertex(MdaOutlineVertexInput ov, inout float3 expanded)` | 描边顶点外扩位置微调（`MDA_STYLE_TARGET_OUTLINE_VS`） |
| `OutlineColor` | `MDA_STYLE_HOOK_OUTLINE_COLOR` | `float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor)` | 描边像素输出染色/透明度调节（`MDA_STYLE_TARGET_OUTLINE_PS`） |

常用目标区分宏：`MDA_STYLE_TARGET_VS`、`MDA_STYLE_TARGET_PS`、`MDA_STYLE_TARGET_OUTLINE`、`MDA_STYLE_TARGET_OUTLINE_VS`、`MDA_STYLE_TARGET_OUTLINE_PS`、`MDA_STYLE_TARGET_ORIGINAL_OUTLINE`。编写多目标共用的风格 HLSL 时，建议用 `#ifdef MDA_STYLE_HOOK_*` 包裹可选钩子函数；若同一个 `StyleShaderModule` 将引用 `FrameConstants`（如 `ShadowOptions`、`IncomingLight`、`EyePosition`、`GroundDirection`）的表面像素钩子与描边钩子（`OutlineVertex` / `OutlineColor`）合并在同一个源码中，必须用 `#ifdef MDA_STYLE_TARGET_PS` ... `#endif` 包裹仅用于表面像素阶段的钩子（因为 `CompileOriginalOutline` 会设置 `MDA_STYLE_TARGET_ORIGINAL_OUTLINE` 并保留各 `MDA_STYLE_HOOK_*` 宏，但既不定义 `MDA_STYLE_TARGET_PS` 也不注入 `FrameConstants`；`#ifdef MDA_STYLE_TARGET_PS` 可同时覆盖表面像素着色器与 `CharacterOutline` 像素着色器，并安全排除顶点着色器与 `OriginalOutline`）。

### 4.2 屏幕空间后处理管线 (`IPostProcessEffectProvider`)

- **4 个合成挂点 (`PostProcessHookPoint`)**：
  - `BeforePostProcess`（可设置 `NeedsSceneDepth = true` 读取深度缓冲 `MdaSceneDepth`）
  - `BeforeBloom`
  - `AfterToneCurve`
  - `FinalOutput`
- **1–4 串行子 Pass (`PostProcessSubPassDefinition`)**：
  复用 `space2`（`b0`、`t0..t11`、`t12..t15`、`s0..s3`），同时宿主在 `space0` 提供全屏上下文：
  - `MdaPostProcessConstants`（`b0, space0`）：`MdaViewport`、`MdaTiming`、`MdaAlphaAndDepth`、`MdaCameraPosition`、`MdaViewProjection`、`MdaInvViewProjection`；
  - `MdaSceneColor`（`t0, space0`）、`MdaPrevPassColor`（`t1, space0`）、`MdaSceneDepth`（`t2, space0`）；
  - 辅助函数：`MdaSampleSceneColor(uv)`、`MdaSamplePrevPassColor(uv)`、`MdaLoadSceneDepth(pixel)`、`MdaSampleSceneDepth(uv)`；
  - 预处理器宏：`MDA_PP_HOOK_POINT`、`MDA_PP_HAS_SCENE_DEPTH`、`MDA_PP_STRAIGHT_ALPHA`。
- **工程无依赖保存**：后处理效果栈（顺序、开关与声明式参数）写入 `OptionalExtensions["org.mda.postprocess-stack"]`；缺少对应插件时在 UI 列表标灰跳过并保留参数。

### 4.3 天空与环境光 IBL (`ISkyEnvironmentProvider`)

- **默认关闭基线**：工程未显式开启天空环境时，系统处于 `Off` 状态，100% 保持 MMD 原版配色、背景与场景光行为。
- **三种来源 (`SkyEnvironmentSourceKind`)**：
  - `Equirectangular`：单张全景图（支持 `Rgba16Float` / `Rgba32Float` / `Rgba8Unorm*`）；
  - `Cubemap`：6 张立方体贴图面（`+X, -X, +Y, -Y, +Z, -Z`）；
  - `Procedural`：提供 `ProceduralHlslSource` 实现 `float3 MdaSampleProceduralSky(float3 dir)`，可直接访问宿主 `MdaPrimaryLightDirection`、`MdaPrimaryLightColor`（`b0, space0`）与插件 `b0, space2` 常量缓冲区。
- **角色材质隔离红线**：宿主将 `UseSceneLighting` 材质映射为 `Environment` 角色（参与天空采样），而将 `Character` 角色材质默认隔离，**绝不接入无关写实环境镜面反射**；仅当插件在天空结果显式设置 `AllowCharacterDiffuseAmbient = true` 时，才向支持环境光的风格着色器提供漫反射球光采样函数 `MdaSampleSkyDiffuse(float3 worldNormal)`。

---

## 5. Domain 4 — 格式导入导出与离线渲染钩子

1. **自定义资产导入器 (`IPluginAssetImporter`)**：
   声明支持的扩展名与 `ImportedAssetKind`（`Mesh` / `Motion` / `Pose` / `LightPack`），在 `ImportAsync` 中返回纯中立 DTO（`ImportedMeshAsset`、`ImportedMotionAsset`、`ImportedPoseAsset`、`ImportedLightPackAsset`）。宿主通过可撤销事务将结果写入工程标准节点，**导入后工程完全不依赖导入插件**。
2. **自定义资产导出器 (`IPluginAssetExporter`)**：
   消费只读 `PluginAssetExportRequest`（含 `DestinationPath`、`WorkspaceSnapshot`、可选 `ActorMotionSnapshot` / `SceneTracksSnapshot` 与参数），写出自定义格式文件。
3. **离线逐帧处理器 (`IPluginExportFrameProcessor`)**：
   由 `ExportCoordinator` 按 `Order` 依次调用 `ProcessFrameAsync(ExportFrameProcessorContext)`；上下文提供可变 RGBA8 像素缓冲 `Memory<byte> RgbaPixels`、精确 `BigInteger` 有理数时间戳、当前相机、主光、自阴影、现代多光源及各模型求值后骨骼世界矩阵/表情权重（`ExportModelPoseMetadata`），支持逐帧画面滤镜修改或旁路元数据导出。
4. **自定义离线输出封装器 (`IPluginExportSinkProvider` / `IPluginExportSink`)**：
   声明 `ExportSinkMetadata`（格式扩展名、是否支持音频、自定义选项）并实现 `BeginAsync` / `WriteFrameAsync` / `CompleteAsync` / `AbortAsync` / `DisposeAsync`，直接接入宿主导出流程并确保异常时清理临时文件。

---

## 6. Domain 5 — 事件总线与持久化

1. **非阻塞异步事件总线 (`IPluginEventBus`)**：
   支持订阅全部 11 类不可变 `PluginEvent` 记录：`ProjectOpenedEvent`、`ProjectSavedEvent`、`ProjectClosedEvent`、`SceneChangedEvent`、`MaterialChangedEvent`、`LightingChangedEvent`、`AnimationChangedEvent`、`SelectionChangedEvent`、`PlaybackStateChangedEvent`、`FrameChangedEvent`、`ExportLifecycleEvent`。
   - 宿主保证有序非阻塞分发与全链路异常隔离（单个插件处理器抛错不会中断其他插件或编辑器主流程）；
   - 连续播放期间，未消费的 `FrameChangedEvent` 会自动按最新帧覆盖合批，避免拖卡实时预览。
2. **全局设置持久化 (`IPluginSettingsStorage`)**：
   宿主以原子写替换（写临时文件后替换）保存在 `Plugins/settings/<plugin-id>.json`，默认单插件配额上限 `1 MiB`（`IPluginSettingsStorage.DefaultMaxBytes`）。
3. **工程内可选扩展持久化 (`IPluginProjectStorage`)**：
   - 键名自动锁定并校验 `plugin.<plugin-id>.*` 命名空间，只写入 `.pma`/`.pmc` 的 `OptionalExtensions`，**绝不写入 `RequiredExtensions`**；
   - 附加二进制资源自动锁定至 `render-resources/plugins/[_modern/]<plugin-id>/...` 并按内容寻址管理；
   - 将 `isModernExclusive` 设为 `true` 时，宿主通过 `org.mda.modern-plugin-extensions` 标记该扩展：在 `.pma ↔ .pmc` 转换期间由 `PmaProjectStore.Conversion` 自动归档至 `org.mda.project-conversion` 并在切回现代工程时无损还原。

---

## 7. 项目配置、构建、ZIP 打包与 API 1 → API 2 迁移清单

### 7.1 共享契约引用与项目文件（关键）

插件 `.csproj` 必须对 `Mmd.Modern.Plugins.Contracts` 设置 `Private="false"`（或 `<ExcludeAssets>runtime</ExcludeAssets>`），开启 `<GenerateDependencyFile>true</GenerateDependencyFile>`，并将 `mda-plugin.json` 复制到输出与发布目录。若外置项目脱离仓库默认锁文件构建，可显式设置 `<RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>`：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <Version>1.0.0</Version>
    <GenerateDependencyFile>true</GenerateDependencyFile>
    <RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\..\src\Mmd.Modern.Plugins.Contracts\Mmd.Modern.Plugins.Contracts.csproj" Private="false" />
    <None Update="mda-plugin.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

### 7.2 官方示例与发布命令

仓库内提供了覆盖从极简到全域能力的官方参考实现：

- **极简命令插件**：`examples/Mda.HelloPlugin`
- **纯契约自定义画风插件（含内联 LUT、全局参数、材质模式与可选描边钩子）**：`examples/Mda.CustomStylePlugin`
- **API 2 五大能力域综合展示插件**：`examples/Mda.Api2ShowcasePlugin`
- **随附官方画风插件**：`src/Mda.StylePlugin.Genshin`、`src/Mda.StylePlugin.StarRail`、`src/Mda.StylePlugin.WutheringWaves`、`src/Mda.StylePlugin.Endfield`

发布示例插件（确保产物目录中**不包含**重复的 `Mmd.Modern.Plugins.Contracts.dll`）：

```powershell
dotnet publish examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj -c Release -o ./pub-hello
dotnet publish examples/Mda.CustomStylePlugin/Mda.CustomStylePlugin.csproj -c Release -o ./pub-style
dotnet publish examples/Mda.Api2ShowcasePlugin/Mda.Api2ShowcasePlugin.csproj -c Release -o ./pub-showcase
```

### 7.3 ZIP 包结构与安全限制

- **目录结构**：在 ZIP 根目录直接放置 `mda-plugin.json` 和插件程序集，或用单层顶层目录包住全部插件文件（勿在顶层目录外混放散落文件）。
- **体积与数量限制**：ZIP 内最多 `2048` 个条目，单个文件解压后不超过 `64 MiB`，总解压体积不超过 `512 MiB`，`mda-plugin.json` 不超过 `64 KiB`。
- **导入、停用与回退**：导入/拖放仅做校验与解包，不立即执行插件代码；重名 ID 拒绝覆盖。工程中缺失插件时安全跳过/标灰/回退并保留原数据。

### 7.4 API 1 → API 2 迁移核对清单

将旧版 API 1 插件升级至 API 2 时，按以下 6 项逐一核对：

1. **升级契约引用**：重新编译链接至 `Mmd.Modern.Plugins.Contracts` `v2.0.0.0`（确认 `Private="false"`，输出目录不携带 `Contracts.dll`）。
2. **更新清单版本**：`mda-plugin.json` 中 `"apiVersion": 1` 改为 `"apiVersion": 2`。
3. **显式声明 `capabilities`**：API 2 强制要求存在 `"capabilities"` 数组；使用了 `providesStyles` 时必须包含 `"rendering.styles"`。
4. **更新 `IPluginCommand` 签名**：
   - `Title` / `Description` 类型由 `string` / `string?` 改为 `LocalizedText` / `LocalizedText?`；
   - `ExecuteAsync(CancellationToken)` 改为 `ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)`。
5. **改用 `IPluginContext.Services` 获取宿主能力**：通过 `context.Services.GetService<T>()` / `TryGetService<T>()` 按权限访问工程事务、UI、事件总线与持久化服务。
6. **遵守无强依赖持久化规范**：所有工程级扩展数据通过 `IPluginProjectStorage` 写入 `OptionalExtensions`（禁止使用 `RequiredExtensions`）。

[查看 API 2 全域展示示例](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/examples/Mda.Api2ShowcasePlugin) · [查看自定义风格插件示例](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/examples/Mda.CustomStylePlugin) · [查看命令示例插件源码](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/examples/Mda.HelloPlugin) · [查看插件契约定义](https://github.com/luochenYukitsune/miku-dance-advance/tree/main/src/Mmd.Modern.Plugins.Contracts)
