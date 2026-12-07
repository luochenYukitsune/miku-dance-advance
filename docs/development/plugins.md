---
title: 插件开发总览（API 2）
---

# MDA 插件 API 2 开发手册

这套手册面向希望为 MikuDance Advance 编写扩展功能的开发者。当前契约版本为 **API 2**（`apiVersion: 2`，不保留 API 1 兼容），通过中立契约程序集 `Mmd.Modern.Plugins.Contracts`（`2.0.0.0`）向插件开放五大能力域。

---

## 专题导航

如果你是第一次写 MDA 插件，建议先看“快速上手与打包”，跑通一个最小插件，再按需要查阅对应能力域的专题：

<div class="card-grid">
  <a class="doc-card" href="plugins/quickstart.html">
    <strong>1. 快速上手与打包</strong>
    <span>建立项目、配置共享契约、编写入口与命令、publish 打包 ZIP 以及日志调试。</span>
  </a>
  <a class="doc-card" href="plugins/workspace-and-storage.html">
    <strong>2. 工程操控、事件与存储</strong>
    <span>不可变快照、UI 线程撤销事务、11 类事件订阅、独立设置与工程扩展存储。</span>
  </a>
  <a class="doc-card" href="plugins/ui-and-menus.html">
    <strong>3. 命令、菜单与界面控件</strong>
    <span>13 个菜单挂点、19 种声明式控件、右栏聚合页签、弹出工具窗与宿主交互弹窗。</span>
  </a>
  <a class="doc-card" href="plugins/rendering-d3d12.html">
    <strong>4. D3D12 渲染扩展</strong>
    <span>V1（<code>space2</code> 钩子）与 Modern V2（DXC SM6.0+ 模块化 <code>.hlsli</code>）表面画风、4 挂点后处理、可选天空 IBL。</span>
  </a>
  <a class="doc-card" href="plugins/io-and-export.html">
    <strong>5. 导入导出与离线渲染</strong>
    <span>自定义格式读写、离线逐帧像素缓冲与骨骼元数据钩子、自定义输出封装器。</span>
  </a>
  <a class="doc-card" href="plugins/migration-and-troubleshooting.html">
    <strong>6. 从 API 1 迁移与排错</strong>
    <span>API 1 到 API 2 逐项变更对照，以及加载失败、权限异常与着色器报错排查。</span>
  </a>
</div>

---

## 一、核心架构约束

写代码前先记住四条约束，可以避开后面绝大多数坑：

1. **契约完全中立**：`Mmd.Modern.Plugins.Contracts` 只依赖 .NET BCL 和 `System.Numerics`，不引用也不暴露任何 Avalonia、Vortice 或 Direct3D 12 具体类型。UI 用声明式节点描述，渲染用 HLSL 源码和字节缓冲区描述，升级宿主或换皮肤主题不会轻易破坏你的插件。
2. **传统引擎不受侵入**：现代 Direct3D 12 管线才会加载画风、后处理和天空插件；传统 Direct3D 9 / MME 引擎继续保持原版 MMD/MME 行为，不执行现代渲染插件。`Mmd.Modern.Core` 保持中立。
3. **同进程可收集生命周期**：启用插件时，宿主在独立的 `PluginLoadContext` 中加载你的程序集（与主程序同进程、同权限，没有安全沙箱）。停用插件或 `StartAsync` 抛异常时，宿主会自动撤回全部已注册扩展，并调用 `StopAsync` 和 `DisposeAsync`。
4. **绝不绑架工程文件（无强依赖红线）**：
   - 插件在工程里留下的扩展数据、全局画风参数、后处理配置和天空配置，一律写入 `.pma`/`.pmc` 原生的 `OptionalExtensions` 和内容寻址 `AdditionalResources`，**绝对不使用 `RequiredExtensions`**。
   - 没装你的插件的人，必须也能顺利打开同一个工程：缺失画风安全回退到 `MMD 原版`，缺失后处理在界面标灰跳过并保留参数，缺失天空退回关闭态；保存工程时未修改的扩展数据会原样带走。
   - 通过 `io.importers` 导入的网格、动作、姿势和灯光包会被转成 MDA 标准数据，导入后脱离插件依赖。

---

## 二、清单文件 `mda-plugin.json`

每个插件包根目录都必须放一个 `mda-plugin.json`（UTF-8 无 BOM，文件不超过 `64 KiB`，JSON 嵌套深度不超过 `12`）。加载器采用严格字段白名单，出现未定义字段、重复字段或未填写 `capabilities` 都会拒绝加载。

| 字段 | 类型 | 必填 | 格式与限制 |
|---|---|---|---|
| `schemaVersion` | 整数 | 是 | 固定为 `1` |
| `id` | 字符串 | 是 | 长度 `1–128`，以小写字母开头，只允许 `[a-z0-9._-]` |
| `name` | 字符串 | 是 | 默认显示名称，最长 `200` 字符 |
| `version` | 字符串 | 是 | `2` 至 `4` 段纯数字版本号（如 `1.0.0`） |
| `entryAssembly` | 字符串 | 是 | 入口 `.dll` 相对插件根目录路径（不能带盘符或绝对路径） |
| `entryType` | 字符串 | 是 | 实现 `IMdaPlugin` 的完整类型名（须为 `public` 非抽象类，含无参构造） |
| `apiVersion` | 整数 | 是 | 固定为 `2`（`1` 会直接被拒绝） |
| `minimumHostVersion` | 字符串 | 是 | 最低兼容 MDA 版本号（`2` 至 `4` 段数字，如 `0.1.0`） |
| `capabilities` | 字符串数组 | **是** | 最多 `64` 项，必须全部取自 `PluginCapabilities.All` |
| `dependencies` | 对象数组 | 否 | 最多 `64` 项；每项含必填 `id`、`minimumVersion` 和选填 `maximumVersion` |
| `description` | 字符串 | 否 | 默认说明文本，最长 `2048` 字符 |
| `author` | 字符串 | 否 | 作者或团队名，最长 `200` 字符，不允许换行 |
| `localizedNames` | 对象 | 否 | 最多 `64` 个语言键（推荐 `zh-CN`、`en`、`ja`）；单行非空，最长 `200` 字符 |
| `localizedDescriptions` | 对象 | 否 | 最多 `64` 个语言键；最长 `2048` 字符 |
| `providesStyles` | 字符串数组 | 否 | 最多 `64` 项；声明本插件提供的画风 `StyleId`，**填写此字段时 `capabilities` 必须包含 `"rendering.styles"`** |

---

## 三、五大能力域与 20 项标准权限

宿主通过 `IPluginContext.Services` 实施严格的能力门控：如果没在 `mda-plugin.json` 的 `capabilities` 里声明对应能力，调用 `GetService<T>()` 或 `RegisterExtension` 会直接抛出异常。同时插件管理窗口会把申请的能力用徽章展示给用户。

| 能力域 | 能力标识 (`PluginCapabilities.*`) | 开放的服务或扩展接口 |
|---|---|---|
| **Domain 1：工程与场景操控** | `workspace.read` | `IWorkspaceService.GetSnapshotAsync`、`GetActorMotionAsync`、`GetSceneTracksAsync` |
| | `workspace.scene` | `IWorkspaceTransaction` 模型增删、变换、重命名、用途和显隐 |
| | `workspace.materials` | `IWorkspaceTransaction` 默认画风、模型覆写、全局参数、材质绑定、后处理栈 |
| | `workspace.animation` | `IWorkspaceTransaction` IK/表情/物理开关、姿态草稿、骨骼/表情/相机/主光/自阴影关键帧及 `SeekAsync` |
| | `workspace.lighting` | `IWorkspaceTransaction` 现代多光源、灯光分组、环境/曝光、天空环境（热更新不重置物理） |
| | `workspace.settings` | `IWorkspaceTransaction.UpdateProjectSettings` 与 `SetSelection` |
| **Domain 2：声明式 UI 与交互** | `editor.commands` | 注册 `IPluginCommand`（携带语言、选中摘要、UI 服务） |
| | `editor.menus` | 注册 `IPluginMenuContributor`（挂入顶栏菜单或右键菜单） |
| | `editor.panels` | 注册 `IPluginPanelProvider`（右侧聚合页签或弹出式工具窗） |
| | `editor.ui` | 获取 `IEditorUiService`（模态表单、文件/文件夹选择、进度条、状态通知） |
| **Domain 3：D3D12 渲染扩展** | `rendering.styles` | 注册 `IRenderingStyleProvider`（支持 V1 `StyleShaderModule` 及 Modern V2 `IModernV2RenderingStyleDefinition`） |
| | `rendering.postprocess` | 注册 `IPostProcessEffectProvider`（屏幕空间多 Pass 后处理效果） |
| | `rendering.environment` | 注册 `ISkyEnvironmentProvider`（可选天空与环境光 IBL） |
| **Domain 4：导入导出与离线钩子** | `io.importers` | 注册 `IPluginAssetImporter`（产出中立网格/动作/姿势/灯光包） |
| | `io.exporters` | 注册 `IPluginAssetExporter`（读取只读快照导出文件） |
| | `export.frame_processors` | 注册 `IPluginExportFrameProcessor`（离线逐帧像素缓冲与场景元数据） |
| | `export.sinks` | 注册 `IPluginExportSinkProvider`（自定义离线输出格式封装器） |
| **Domain 5：事件与持久化** | `editor.events` | 获取 `IPluginEventBus`（订阅 11 类编辑器事件） |
| | `storage.settings` | 获取 `IPluginSettingsStorage`（`Plugins/settings/<id>.json` 全局设置） |
| | `storage.project` | 获取 `IPluginProjectStorage`（锁死命名空间的工程可选扩展与二进制资源） |

---

## 四、官方参考实现与目录约定

仓库内自带几套直接编译就能跑的参考项目，开发时对照着看最省时间：

- `examples/Mda.HelloPlugin`：最简命令插件，演示 `IMdaPlugin` 生命周期与 `IPluginCommand`。
- `examples/Mda.CustomStylePlugin`：纯契约自定义画风（“水墨赛璐璐”），演示内联 LUT、全局画风参数、材质模式和可选描边着色器钩子。
- `examples/Mda.Api2ShowcasePlugin`：覆盖五大能力域的综合示例，包含菜单、双形态面板、工作区灯光/后处理/天空事务、自定义导入导出、离线帧处理器与输出封装器、事件总线及配置存储。
- `src/Mda.StylePlugin.StarRail` / `WutheringWaves` / `Endfield`：随程序发布的三套官方画风插件（同时实现 V1 与 Modern V2 `IModernV2RenderingStyleDefinition` 双轨着色器）。

随附插件存放在安装目录 `plugins/<plugin-id>/` 并默认启用；用户通过“帮助 → 插件”导入的第三方 `.zip` 插件包解压在个人目录 `Plugins/` 下，默认处于停用状态，需要手动点击启用后才会运行。启用记录保存在 `Plugins/enabled.json`。
