---
title: 从 API 1、2 迁移与排错
---

# 从 API 1、2 迁移与常见排错

先让示例命令显示宿主版本与插件接口版本，再迁移自己的插件。

如果你使用的是公开预发行版 **v0.7.1-dev**（`Mmd.Modern.App.exe`，API 2），请看[对应版插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。不要将下文生成的插件导入这个版本。

以下操作使用[主线固定版本](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/Yukiori.slnx)和从同一版本构建的 `Mda.App.exe`。请先按[构建说明](../build.md)在 Windows x64 上准备 .NET SDK 10.0.102（`latestPatch`）、锁定依赖和宿主。示例直接引用仓内源码，不需要另找插件 SDK 下载。清单填 `"apiVersion": 3`，托管契约用 `Yukiori.Plugins.Contracts` 4.0.0。

## 先运行示例命令

- 清单：[examples/Mda.HelloPlugin/mda-plugin.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.HelloPlugin/mda-plugin.json)
- 入口源码：[examples/Mda.HelloPlugin/HelloPlugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.HelloPlugin/HelloPlugin.cs)
- 项目文件：[examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj)

先备份工程和旧插件。使用[快速上手的第一组命令](quickstart.md)发布 Hello，核对 ZIP 根目录有 `mda-plugin.json` 和 `Mda.HelloPlugin.dll`，清单 ID 为 `mda.hello`。若同版示例已导入，直接选它，不必重复导入。

在同版 `Mda.App.exe` 中打开**帮助 → 插件**。新装示例时点**导入插件…**，选择前面的 ZIP。若提示 ID 重复，先核对已有包。停用只会停止运行，换包时还需备份，关闭宿主后将旧的用户插件移出扫描目录，再重新打开并导入。不要改动随附插件。

只启用你信任的包和依赖。仅声明 `editor.commands` 的插件默认在独立进程中运行。独立进程仍可使用当前用户的文件和网络权限。独立进程启动失败时，宿主不会改在编辑器进程里运行该命令。

在 **插件** 窗口选中 **示例插件**，点 **启用**。状态应为“已启用”，执行方式为“独立进程”。在 **所选插件的命令** 中选 **插件信息**，点 **运行**。结果应包含宿主版本和“插件接口版本：3”。若失败，记录详情中的诊断并按下文排查。

## 1. 从旧版迁移到 API 3

MDA 当前主线仅支持 **`apiVersion: 3`**，不会加载 API 1 或 API 2 插件。即使清单已经改为 `"apiVersion": 3`，只要入口程序集或任一私有托管依赖仍引用旧程序集名 `Mmd.Modern.Plugins.Contracts`，整包都会被拒绝，必须重新编译。

### 核心迁移规则与窄兼容边界

1. **改契约引用并全量重编**：将项目引用与命名空间改用 `Yukiori.Plugins.Contracts` `4.0.0`（程序集版本 `4.0.0.0`），保持契约引用 `Private="false"`，重新编译**入口程序集及全部私有托管依赖**，按实际类型更新清单 `entryType`。包内不要附带任何新旧契约 DLL。
2. **清单版本保持 `3`**：`mda-plugin.json` 中写 `"apiVersion": 3`，**不要填 `4`**。只改清单版本号、改 DLL 文件名或沿用原 ID 都无法升级二进制引用；入口程序集必须直接引用 `Yukiori.Plugins.Contracts`。
3. **旧 API 3（`3.0.0.0`）的窄兼容边界**：引用 `Yukiori.Plugins.Contracts` `3.0.0.0` 的非画风扩展（例如普通命令）**可按条件兼容，但不保证所有旧包均可加载**。若旧契约入口声明了 `rendering.styles`（即使清单省略了 `providesStyles`），或入口/私有依赖引用了已移除的旧画风接口与类型，整包会在加载前被直接拒载。
4. **保原件、保 ID 与数据键、在副本中测试**：迁移旧工程与插件时，保留原工程文件和原插件备份，保留原插件 `id` 以及工程扩展数据键，方便重建后的插件读取既有数据；在**自制工程副本**上完整验证插件缺席、重装与重开工程的行为。

### 从旧目录迁移

- **旧目录不自动迁移**：旧用户目录内的插件、设置及启用记录保留在原处，跨目录迁移不会自动复制。新版插件须通过 **帮助 → 插件 → 导入插件…** 重新导入、核查后手动启用。
- 授权绑定插件位置、ID、API、整包内容与执行方式。不要把可变设置写进插件包。位置或内容变更后重新核对并启用。同 ID 不会继承随附插件的默认授权，随附包的停用选择与替代包的授权分开。
- 对需要在编辑器进程运行的外部依赖，先单独选中它，核实来源并确认授权。启用调用方不能替它获得进程内权限。

### 对照 API 1 的旧写法

API 2 作者也要重编入口和私有依赖，但下表旧列只用于识别 API 1。

| 变更点 | API 1 旧写法 | API 3 新写法（主线 Contracts 4.0.0） |
|---|---|---|
| 契约程序集 | 旧契约 | `Yukiori.Plugins.Contracts` 4.0.0.0，引用设 `Private="false"` |
| `mda-plugin.json` `apiVersion` | `1`（API 2 为 `2`） | `3`（不要填 `4`） |
| `capabilities` | 旧清单可能省略 | 必填，按实际调用列出能力 |
| `IPluginCommand.Title` / `Description` | `string` / `string?` | `LocalizedText` / `LocalizedText?` |
| `IPluginCommand.ExecuteAsync` | `ExecuteAsync(CancellationToken)` | `ExecuteAsync(PluginCommandContext context, CancellationToken)` |
| 宿主服务获取 | 无统一服务定位器 | `context.Services.GetService<T>()` / `TryGetService<T>(out T?)` |
| 诊断日志 | 无统一日志接口 | `context.Log.Write(level, message, ex)` |
| `RenderingStyleDefinitionBase` 默认对比度 | 曾需留意基线默认值 | `DefaultStylizedShading.Contrast` 默认已是中性 `0f` |
| 工程数据 | 旧扩展键 | 保留键名，按 `storage.project` 契约读写可选数据 |

### 命令迁移前后对比

> **代码片段上下文说明**：以下为 `IPluginCommand` 实现的迁移前后对比节选，不能单独编译；需引用 `Yukiori.Plugins.Contracts` 命名空间，并在 `IMdaPlugin.StartAsync` 中通过 `context.RegisterExtension("editor.commands", "<commandKey>", command)` 注册。完整可运行示例请直接查看 [examples/Mda.HelloPlugin/HelloPlugin.cs](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.HelloPlugin/HelloPlugin.cs) 与 [examples/Mda.HelloPlugin/mda-plugin.json](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.HelloPlugin/mda-plugin.json)。

API 1 片段仅供识别，不能放进主线项目。

```csharp
// API 1（已废弃，仅作迁移对照）
public sealed class OldCommand : IPluginCommand
{
    public string Title => "示例";
    public string? Description => null;
    public ValueTask<PluginCommandResult> ExecuteAsync(CancellationToken ct)
        => ValueTask.FromResult(new PluginCommandResult("完成"));
}
```

下面的命令类用于主线示例环境，项目启用隐式 using，在 `IMdaPlugin.StartAsync` 中注册命令。

```csharp
using Yukiori.Plugins.Contracts;

// API 3（当前主线写法）
public sealed class NewCommand : IPluginCommand
{
    public LocalizedText Title { get; } = LocalizedText.From("示例", zhCn: "示例", en: "Sample", ja: "サンプル");
    public LocalizedText? Description => null;
    public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken ct)
        => ValueTask.FromResult(new PluginCommandResult($"在帧 {context.Selection.CurrentFrame} 执行完成"));
}
```

---

## 2. 常见报错与排查方法

排错时建议先用上文 `Mda.HelloPlugin` 验证宿主本身能正常导入并执行命令，再按以下六步顺序定位问题：**① 包拒载 → ② 依赖 → ③ 授权 → ④ 命令 → ⑤ 存储错档 → ⑥ 画风诊断**。

### 加载阶段

#### ① 包拒载（加载前静态检查）

在运行该包代码前，宿主会通过 [`PluginPackage`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/src/Yukiori.Plugins/PluginPackage.cs) 对插件目录、入口程序集以及全部私有托管依赖做只读元数据扫描与哈希清单校验。任一条件不满足都会导致**整个包在加载前被拒载**：

- **“Unsupported plugin apiVersion” 或 “Adapt and recompile the plugin for API 3 without shipping a private contracts assembly.”**
  1. 核对 `mda-plugin.json` 中 `"apiVersion"` 是否为 `3`（不是 `1`、`2` 或 `4`）。
  2. 检查发布目录与 ZIP 内是否夹带了 `Yukiori.Plugins.Contracts.dll` 或旧名 `Mmd.Modern.Plugins.Contracts.dll`；如有，停止打包并确认 `.csproj` 引用已设 `Private="false"`。
  3. 检查入口程序集与所有私有托管依赖是否均已移除对 `Mmd.Modern.Plugins.Contracts` 的引用，且入口程序集直接引用了 `Yukiori.Plugins.Contracts`（版本、区域性、公钥标记与标志位匹配宿主契约）。
  4. 若文件损坏，重建到干净目录。不要直接替换已启用的 DLL。
- **提示 “Modern V1 styles have been retired. Implement IModernV2RenderingStyleDefinition and rebuild the style and its dependencies with Yukiori.Plugins.Contracts 4.0.0 (manifest API 3).”**
  这是加载前的**整包拒载**，不是单个画风跳过：
  - 引用 `3.0.0.0` 旧契约的入口若在清单中声明了 `rendering.styles`，**即使没有写 `providesStyles` 也会被整包拒载**。
  - 入口或任一私有依赖引用了已移除的画风类型（`StyleDrawData`、`StyleShaderModule`、`StyleShaderHookMask`、`StyleGeometryRequirements`），或在 `3.0.0.0` 引用下引用了旧画风接口（`IRenderingStyleProvider`、`RenderingStyleDefinitionBase`、`IRenderingStyleDefinition`、`IModernV2RenderingStyleDefinition`），同样会导致整包拒载。
  - 解决方式：将入口与全部相关私有依赖升级到 `Yukiori.Plugins.Contracts` `4.0.0` 并按 Modern V2 接口重写后整体重编，且不夹带契约 DLL。
- **ZIP 导入直接提示格式或结构无效 / 条目数或体积超限**
  1. 确认 `mda-plugin.json` 为 UTF-8 无 BOM 编码。
  2. 确认 ZIP 要么直接把 `mda-plugin.json` 放在根目录（与 `Compress-Archive -Path (Join-Path $out '*')` 一致），要么只包含一个顶层文件夹，不要在顶层文件夹外面额外放置 `README.txt` 等文件。
  3. 拒绝含 `..` 路径穿越的条目。最多 2048 个条目、每个解压后最多 64 MiB、合计最多 512 MiB。
- **声明了 `providesStyles` 却校验失败**
  清单中列出非空的 `providesStyles` 时，`capabilities` 必须含 `rendering.styles`。

#### ② 依赖与入口类型绑定

- **入口绑定失败**。入口必须是可见、非抽象、带公共无参构造函数的 `IMdaPlugin` 实现。核对 `entryAssembly`、`entryType` 的全限定类型名及契约引用。契约身份不符可能已在包扫描时被拒。
- **提示 “The plugin manifest or package changed after discovery. Refresh before enabling it.” 或 “Plugin dependency changed after discovery.”**
  包发现后文件有变。先停用依赖它的调用方，再停用要更新的包。备份并关闭宿主，换成完整且可信的新包后重新核对并启用。
- **提示先确认依赖**。检查清单 `dependencies`，确认依赖已安装、版本符合要求，并按下节完成必要的独立授权。

### 运行时与权限

#### ③ 授权、进程隔离边界与权限

- **理解进程外白名单与进程内运行确认**
  - 只声明 `editor.commands` 的插件默认在独立进程中运行。它仍有当前用户的文件和网络权限。独立进程启动失败时，宿主不会改在编辑器进程里运行该命令。
  - 导入的画风、后处理、天空等插件需要在编辑器进程中运行。确认来源可信才点 **信任并启用**。拒绝后不会启用。**停用** 可撤销已记住的授权。
- **区分“声明能力”与“已获权限”**
  - 在 `mda-plugin.json` 中写明 `capabilities` **不等于**已经获得运行时权限或宿主授权；不要把命令注册、工程写权限与用户授权混为一谈。
  - 工程扩展数据不能授予插件执行权限。插件文件位置或包内容哈希发生变化后，原有授权会失效，必须重新核查并确认。
- **调用 `GetService<T>()` 或 `IWorkspaceTransaction` 方法时抛 `UnauthorizedAccessException`**
  先核对所需能力。`tx.SetPostProcessStack(...)` 需要 `workspace.materials`，读取 `tx.Snapshot` 另需 `workspace.read`。只声明 `editor.commands` 不能因此修改工程。按最小需要修改清单并重新核查包。
- **重新扫描失败**。窗口重新扫描时保留未变的活动插件。若活动包丢失、内容改变或出现同 ID 冲突，先停用受影响的插件（必要时先停用依赖它的插件），排除冲突后再扫描。

#### ④ 命令执行与线程排查（对照 `Mda.HelloPlugin`）

- **启用后找不到命令或执行失败**
  对照 [`HelloPlugin.cs`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.HelloPlugin/HelloPlugin.cs) 检查以下四点：
  1. 清单 `capabilities` 是否包含 `"editor.commands"`。
  2. `StartAsync` 是否正确调用 `context.RegisterExtension("editor.commands", "<key>", command)`，且没有因重复启动抛异常。
  3. `IPluginCommand` 是否使用 `LocalizedText`（而非 API 1 的 `string`）以及 `ExecuteAsync(PluginCommandContext, CancellationToken)` 签名。
  4. `StopAsync` / `DisposeAsync` 是否及时释放插件自身持有的命令引用（宿主会收回注册）。
- **事件监听拖慢 UI，或在后台线程编辑工程失败**
  不要跨线程直接操作主界面；修改工程务必通过 `IWorkspaceService.EditAsync(...)`，由宿主统一调度到 UI 线程并在单个撤销事务中执行。另外，`FrameChangedEvent` 在连续播放时会按最新帧合批，不要依赖逐帧计数。

#### ⑤ 工程存储错档（`storage.project`）与用户设置分离

- **调用 `storage.project` / `IPluginProjectStorage` 写入或读取被拒绝**
  存储操作绑定调用发起时的工程。若出现“当前工程已切换或不可用。请确认工程后再操作。”，说明旧绑定不可再用。宿主不会把该次操作自动改投新工程。不同调用之间可能已经切档。
  - **恢复方式**：不要盲目重放写操作；先向用户确认当前活动工程无误，再由业务流程针对目标工程重新发起调用。
- **工程数据与用户设置不要混存**
  使用 `storage.project` 的 `IPluginProjectStorage` 写入可选扩展，不写 `RequiredExtensions`。用户偏好用 `storage.settings` 的 `IPluginSettingsStorage`。保留插件 ID 和键，在工程副本中停用插件、重开、编辑其他内容并另存，再启用匹配版本重开另存件，核对数据版本、内容和资源。

### 现代卡通 V2（Modern V2）与画风排错

画风渲染管线与着色器契约细节请同步参阅 [D3D12 渲染扩展](rendering-d3d12.md)。

#### ⑥ 画风诊断：区分“加载前整包拒载”与“加载后跳过定义”

排查画风不显示时，先判断问题发生在**加载前**还是**加载后**：

1. **整包拒载**。检查入口和私有依赖是否还引用旧画风接口，包括清单只声明 `rendering.styles` 而未列出画风 ID 的旧契约入口。
2. **加载后画风定义被跳过并记录诊断**：插件已使用 `Yukiori.Plugins.Contracts` `4.0.0` 重编并成功启用，但某个画风定义缺少 Modern V2 接口（`IModernV2RenderingStyleDefinition`）或未声明 `StyleShaderAbiVersion.V2`（例如仅返回调色板的定义）。此时编辑器会记录诊断并**仅跳过该画风定义**，同包内其他有效的 V2 画风定义仍可正常使用。

Modern V2 迁移核对点：

- 用 `GetV2ShaderModules` 和 `BuildV2MaterialDrawData` 提供模块和逐材质参数。旧画风的 `GetShaderModules`、`BuildMaterialDrawData`、`StyleShaderModule`、`StyleDrawData`、`space2` 钩子与 V1 回退均已移除。独立的后处理契约仍使用 `space2`。
- 完整接口约定见 [D3D12 渲染扩展](rendering-d3d12.md)。

#### 显卡与渲染引擎边界

- **显卡不满足 Modern V2 硬件要求会怎样？**
  Modern V2 需 Shader Model 6.0+、Resource Binding Tier 2+、Root Signature 1.1 和 DXC。Classic（D3D9 / MME）独立运行，处理 .fx 与 .emm，不能热切，也不执行 Modern 画风、后处理或天空插件。

#### V2 常量缓冲、贴图槽位与描边诊断

- **V2 模块读取不到插件常量或第 9 张贴图**
  V2 画风模块的常量缓冲改用 `MdaV2LoadPluginFloat4(drawData, byteOffset)` 从 `ByteAddressBuffer` 读取；确保 `ConstantBufferData` 按 16 字节对齐写入（例如使用 `StyleConstantBufferBuilder` 并调用 `.PadTo16()`）。纹理槽位 `SlotIndex` 允许范围为 `[0..7]`（最多 8 个），超出会在适配校验时抛出 `ArgumentOutOfRangeException`。
- **V2 自定义描边颜色未生效，或描边模块报 DXC 错误**
  确认 `GetV2ShaderModules()` 已注册对应的 `<ShaderModuleId>-outline` 或默认 `outline` 模块，入口为 `MdaV2EvaluateOutlineColor`，且在指定 `FeatureOverride` 时未排除 `CustomOutlineColor`。若 DXC 报错，按诊断核对 `IncludeFiles` 路径与入口签名；描边模块使用 `MdaV2OutlineInput` 与 `DrawConstantsData`，不应直接调用仅在表面模块中定义的函数。旧 V1 顶点描边钩子不能通过加编译宏迁入 V2。

#### 工程中画风退回或后处理变灰

- **打开 `.pma` 工程时，画风退回 `MMD 原版` 或后处理列表出现灰色项**
  1. 先打开 **帮助 → 插件** 查看诊断信息，确认是插件未安装、未授权启用、被拒载还是画风定义被跳过。
  2. **保留原 `.pma` 工程与缺席插件的扩展数据，不要直接覆盖保存。**
  3. 安装同 ID、同画风键/数据键的兼容版本，核查并确认授权后，在**工程副本**上重新打开验证缺席/重装/重开流程；确需替换画风时也请先另存副本。

#### 天空环境与角色漫反射

- **启用 `ISkyEnvironmentProvider` 后，角色皮肤/头发上看不到天空高光或漫反射**
  默认情况下，天空漫反射不影响角色。可在 `SkyEnvironmentBuildResult` 中设置 `AllowCharacterDiffuseAmbient`，在 `ModernV2/LightingFeedback.hlsli` 中核对低频漫反射路径。内置表面的预滤波反射另按材质控制。
