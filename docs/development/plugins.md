---
title: 插件开发总览（API 3）
---

# MDA 插件 API 3 开发手册

先运行仓库的 Hello 命令，看到宿主版本和插件接口版本后，再按[专题导航](#专题导航)选择要实现的功能。

## 先选对版本

| 你使用的程序 | 该看哪份手册 |
|---|---|
| 主线源码构建的 `Mda.App.exe` | 使用本页。清单写 `apiVersion: 3`，引用 `Yukiori.Plugins.Contracts` 4.0.0（程序集 4.0.0.0）。主线尚无对应的正式安装包或公开 SDK 下载。 |
| 公开预发行版 `v0.7.1-dev` 的 `Mmd.Modern.App.exe` | 该版使用 API 2，请看[随版本固定的插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。 |

主线只接受 API 3 清单。把清单号改成程序集主版本 `4` 会导致拒载。旧画风与其他扩展的升级条件见[迁移与排错](plugins/migration-and-troubleshooting.md)。

## 先运行 Hello 命令

在 Windows x64 上按[构建说明](build.md)准备主线编辑器，再按[快速上手与打包](plugins/quickstart.md)发布 `examples/Mda.HelloPlugin`。把生成的 ZIP 从**帮助 → 插件**导入，选中并启用“示例插件”。在“所选插件的命令”中运行“插件信息”，检查宿主版本与插件接口版本，接口应为 `3`。

若导入失败，先核对 ZIP 根目录的清单和入口 DLL，确认包中没有重复携带宿主契约。Hello 只声明 `editor.commands`，默认使用独立进程。若启用失败，查看工作进程的启动诊断。导入和授权会写入用户数据目录。验证结束后可在同一窗口停用。

## 专题导航

跑通 Hello 示例后，可按所需能力域查阅对应专题文档：

<div class="card-grid">
  <a class="doc-card" href="plugins/quickstart.html">
    <strong>1. 快速上手与打包</strong>
    <span>建立项目、配置共享契约、编写入口与命令、发布打包 ZIP 以及日志调试。</span>
  </a>
  <a class="doc-card" href="plugins/workspace-and-storage.html">
    <strong>2. 工程操控、事件与存储</strong>
    <span>不可变快照、工作区编辑事务、事件订阅、独立设置与工程扩展存储。</span>
  </a>
  <a class="doc-card" href="plugins/ui-and-menus.html">
    <strong>3. 命令、菜单与界面控件</strong>
    <span>命令、顶栏与右键菜单挂点、声明式界面控件、右栏聚合页签、弹出工具窗与宿主交互弹窗。</span>
  </a>
  <a class="doc-card" href="plugins/rendering-d3d12.html">
    <strong>4. D3D12 渲染扩展</strong>
    <span>Modern V2（<code>IModernV2RenderingStyleDefinition</code>）表面画风、后处理与可选天空 IBL。</span>
  </a>
  <a class="doc-card" href="plugins/io-and-export.html">
    <strong>5. 导入导出与离线渲染</strong>
    <span>自定义格式读写、离线逐帧像素缓冲与场景元数据钩子、单帧 PNG 请求与自定义输出封装器。</span>
  </a>
  <a class="doc-card" href="plugins/migration-and-troubleshooting.html">
    <strong>6. 从 API 1、2 迁移与排错</strong>
    <span>API 1、2 及旧版契约升级说明，以及加载失败、权限异常与着色器报错排查。</span>
  </a>
</div>

---

## 一、核心架构约束

1. **契约中立与升级边界**：
   - `Yukiori.Plugins.Contracts`（包 `4.0.0`、程序集 `4.0.0.0`）只依赖 .NET BCL 和 `System.Numerics`，不引用也不暴露任何 Avalonia、Vortice 或 Direct3D 12 具体类型。UI 以声明式节点描述，渲染以着色器源码与字节缓冲区描述。
   - 清单为 API 3 且基于旧版 `Yukiori.Plugins.Contracts` 3 编译的非画风插件，仅在满足兼容检查时可继续运行；旧版画风插件以及引用已删除类型的私有库会在加载前被拒绝。
   - 画风插件需要改实现 `IModernV2RenderingStyleDefinition`，并将画风插件及相关依赖重新编译到 `Yukiori.Plugins.Contracts` 4；清单 `apiVersion` 保持为 `3`，不再提供 V1 备选方案。
2. **现代管线与传统引擎边界**：
   - Modern 使用 Direct3D 12 执行画风、后处理和天空扩展。Classic 使用独立的 Direct3D 9 / MME 路径，不能启用 Modern 天空。
   - Classic 工程可以保留中性插件数据。需要在另一引擎使用时，请先用副本核对可用效果和资源。
3. **运行方式、进程内授权与生命周期**：
   - 仅声明 `editor.commands` 的普通命令插件默认在独立进程中运行。独立进程不是沙箱，仍使用当前用户的文件和网络权限，仅用于隔离进程故障；工作进程启动失败时不会自动降级为进程内运行。工作进程异常退出时，宿主会撤回命令并停用依赖它的插件，排除故障后可重新启用。
   - 声明工作区、存储、渲染、界面等其他能力的第三方插件须在编辑器进程内运行。启用前请核验插件包及其依赖的可信来源；在插件管理中启用时，宿主会提示“允许在编辑器中运行？”，需选择“信任并启用”。依赖插件需要分别授权，旧启用记录不能代替进程内授权。停用可撤销授权，包内容或位置变更后需重新批准。随附插件继续按编辑器核验的包身份启用。
   - 进程内插件通过可收集的 `PluginLoadContext` 加载，仍可能导致编辑器崩溃。正常停用时宿主会撤回扩展并清理运行实例。
4. **工程扩展存储与文档并发边界**：
   - 插件写入工程的中性可选扩展 JSON 和二进制资源可存入 `.pma`/`.pmc` 原生的 `OptionalExtensions` 和内容寻址 `AdditionalResources`。插件缺席时，另存工程可保留受支持的数据，但不保证未知数据一定逐字节不变。
   - 通过 `io.importers` 导入的网格、动作、姿势和灯光包会被转换为 MDA 标准数据。
   - 按文档绑定的单次调用不会改投到新切换的工程，文档过期时调用可被拒绝。遇到文档过期或工程切换时，插件应停下当前流程并重新读取以核对当前文档，不要向新文档执行清理或回滚。多个调用之间、工作区 `EditAsync` 与独立存储之间没有原子保证。

---

## 二、清单文件 `mda-plugin.json`

每个插件包根目录都必须放置一个 `mda-plugin.json`（UTF-8 无 BOM，文件不超过 `64 KiB`，JSON 嵌套深度不超过 `12`）。加载器采用严格字段白名单，出现未定义字段、重复字段或未填写 `capabilities` 都会拒绝加载。

| 字段 | 类型 | 必填 | 格式与限制 |
|---|---|---|---|
| `schemaVersion` | 整数 | 是 | 固定为 `1` |
| `id` | 字符串 | 是 | 长度 `1–128`，以小写字母开头，只允许 `[a-z0-9._-]` |
| `name` | 字符串 | 是 | 默认显示名称，最长 `200` 字符 |
| `version` | 字符串 | 是 | `2` 至 `4` 段纯数字版本号（如 `1.0.0`） |
| `entryAssembly` | 字符串 | 是 | 入口 `.dll` 相对插件根目录路径（不能带盘符或绝对路径），最多 `512` 字符 |
| `entryType` | 字符串 | 是 | 实现 `IMdaPlugin` 的完整类型名（须为 `public` 非抽象类，含公共无参构造），最多 `512` 字符，不允许包含空白字符 |
| `apiVersion` | 整数 | 是 | 固定为 `3`（拒绝 `1`、`2`、`4` 及其他未知版本） |
| `minimumHostVersion` | 字符串 | 是 | 最低兼容 MDA 版本号（`2` 至 `4` 段数字，如 `0.1.0`） |
| `capabilities` | 字符串数组 | **是** | 最多 `64` 项，必须全部取自 `PluginCapabilities.All`，拒绝未知项与重复项 |
| `dependencies` | 对象数组 | 否 | 最多 `64` 项；每项含必填 `id`、`minimumVersion` 和选填 `maximumVersion`；依赖 `id` 必须唯一，且版本区间不可倒置 |
| `description` | 字符串 | 否 | 默认说明文本，最长 `2048` 字符 |
| `author` | 字符串 | 否 | 作者或团队名，最长 `200` 字符，不允许换行 |
| `localizedNames` | 对象 | 否 | 最多 `64` 个语言键（推荐 `zh-CN`、`en`、`ja`）；键长 `1–32`，以 ASCII 字母开头，后续允许 ASCII 字母、数字、`-`、`_`，忽略大小写排重；值为单行非空，最长 `200` 字符 |
| `localizedDescriptions` | 对象 | 否 | 最多 `64` 个语言键（语言键格式与忽略大小写排重规则同 `localizedNames`）；值最长 `2048` 字符 |
| `providesStyles` | 字符串数组 | 否 | 最多 `64` 项；非空时 `capabilities` 必须包含 `"rendering.styles"`；各项必须唯一，标识长 `1–128`，首字符为 ASCII 字母或数字，其余允许 ASCII 字母、数字及 `.`、`_`、`-`，不等同于插件 `id` |

---

## 三、五大能力域与 21 项标准权限

在 `StartAsync` 中用 `IPluginContext.RegisterExtension` 注册已声明的扩展。注册未声明的扩展会抛出 `InvalidOperationException`。通过 `IPluginContext.Services` 取服务，权限不足时 `GetService<T>()` 抛出 `UnauthorizedAccessException`，未注册服务或权限不足时 `TryGetService<T>()` 返回 `false`。工作区任一能力可满足服务获取条件，具体操作仍逐项检查权限。

| 能力域 | 清单中的能力标识 | 开放的服务或扩展接口 |
|---|---|---|
| **工程与场景操控** | `workspace.read` | `IWorkspaceService.GetSnapshotAsync`、`GetActorMotionAsync`、`GetSceneTracksAsync` |
| | `workspace.scene` | `IWorkspaceTransaction` 模型增删、变换、重命名、用途和显隐 |
| | `workspace.materials` | `IWorkspaceTransaction` 默认画风、模型覆写、全局参数、材质绑定、后处理栈 |
| | `workspace.animation` | `IWorkspaceTransaction` 编辑 IK、表情与物理开关、姿态草稿及骨骼、表情、相机、主光、自阴影键。定位用 `IWorkspaceService.SeekAsync` |
| | `workspace.lighting` | `IWorkspaceTransaction` 现代多光源、灯光分组、环境/曝光、天空环境 |
| | `workspace.settings` | `IWorkspaceTransaction.UpdateProjectSettings` 与 `SetSelection` |
| **声明式 UI 与交互** | `editor.commands` | 注册 `IPluginCommand`。命令上下文含语言与选中摘要，`Ui` 可为空，需要界面服务另声明 `editor.ui` |
| | `editor.menus` | 注册 `IPluginMenuContributor`（挂入顶栏菜单或右键菜单） |
| | `editor.panels` | 注册 `IPluginPanelProvider`（右侧聚合页签或弹出式工具窗） |
| | `editor.ui` | 获取 `IEditorUiService`（模态表单、文件/文件夹选择、进度条、状态通知） |
| **D3D12 渲染扩展** | `rendering.styles` | 注册 `IRenderingStyleProvider`（Modern V2 `IModernV2RenderingStyleDefinition`，着色器 ABI 为 `V2`） |
| | `rendering.postprocess` | 注册 `IPostProcessEffectProvider`（屏幕空间多 Pass 后处理效果） |
| | `rendering.environment` | 注册 `ISkyEnvironmentProvider`（可选天空与环境光 IBL） |
| **导入导出与离线钩子** | `io.importers` | 注册 `IPluginAssetImporter`（产出中立网格/动作/姿势/灯光包） |
| | `io.exporters` | 注册 `IPluginAssetExporter`（读取只读快照导出文件） |
| | `export.frame_processors` | 注册 `IPluginExportFrameProcessor`（离线逐帧像素缓冲与场景元数据） |
| | `export.request_png` | 可选服务 `IPluginPngExportService.RequestAsync`（由宿主决定输出目标并批准单帧 PNG 输出，不向插件提供路径控制） |
| | `export.sinks` | 注册 `IPluginExportSinkProvider`（自定义离线输出格式封装器） |
| **事件与持久化** | `editor.events` | 获取 `IPluginEventBus`（订阅编辑器事件） |
| | `storage.settings` | 获取 `IPluginSettingsStorage`（`Plugins-v3/settings/<id>.json` 全局设置） |
| | `storage.project` | 获取 `IPluginProjectStorage`（限定命名空间的工程可选扩展与二进制资源） |

---

## 四、官方参考实现与目录约定

主线仓库内置以下参考项目，开发对应能力时可直接对照源码：

- `examples/Mda.HelloPlugin`：最简命令插件，演示 `IMdaPlugin` 生命周期与 `IPluginCommand`，引用同仓契约并设置 `Private=false`。
- `examples/Mda.CustomStylePlugin`：纯契约自定义画风参考项目，具体实现与着色器约定以当前仓库源码及 [D3D12 渲染扩展](plugins/rendering-d3d12.md) 为准。
- `examples/Mda.ShowcasePlugin`：覆盖五大能力域的综合示例，包含菜单、双形态面板、工作区事务、自定义导入导出、离线帧处理器与输出封装器、事件总线及配置存储。
- `src/Mda.StylePlugin.StarRail` / `src/Mda.StylePlugin.WutheringWaves` / `src/Mda.StylePlugin.Endfield`：随程序发布的官方画风插件，实现 Modern V2 `IModernV2RenderingStyleDefinition`。

运行期目录约定如下：

- 随附插件存放在安装目录 `plugins/<plugin-id>/` 并按编辑器核验的包身份默认启用，请勿手动修改或覆盖安装目录。
- 用户通过“帮助 → 插件”导入的第三方 `.zip` 插件包解压在个人目录 `Plugins-v3/packages/` 下，默认处于停用状态，需要手动点击启用（涉及进程内能力时需完成授权确认）。
- 启用与授权记录保存在 `Plugins-v3/grants.json`，由宿主维护，请勿手动编辑；插件独立设置保存在 `Plugins-v3/settings/<id>.json`。
