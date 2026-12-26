---
title: 从 API 1、2 迁移与排错
---

# 从 API 1、2 迁移与常见排错

MDA 当前仅支持 **API 3**（`apiVersion: 3`），不会加载旧版 API 1、2 插件。即使清单已经声明 API 3，引用旧程序集 `Mmd.Modern.Plugins.Contracts` 的插件和私有依赖也必须重新编译。

将项目引用和命名空间改用 `Yukiori.Plugins.Contracts`，重新生成入口与所有私有依赖，按实际类型更新清单的 `entryType`。包内不要附带新旧契约 DLL。保留插件 ID 和工程扩展键，方便重建后的插件读取原有数据。仅改清单版本或 DLL 文件名无法升级二进制引用。

---

## 1. 从旧版迁移到 API 3

API 2 的作者请将清单版本改为 `"apiVersion": 3`，重新引用 `Yukiori.Plugins.Contracts 4.0.0.0`，重编入口和依赖。不要随包复制契约 DLL。只改清单、改文件名或沿用原 ID 都不够。入口程序集须直接引用当前契约。

旧用户目录内的插件、设置及启用记录保留在原处，跨目录迁移不会复制。新版插件通过“帮助 → 插件”重新导入、核查后启用。启用同时允许运行声明的依赖。宿主以存放位置、ID、API 和整个包的文件内容核对授权，内容或位置变化后须重新确认。请用设置服务保存可变数据，不要写入插件包。随包默认值仅适用于与当前编辑器构建匹配的安装文件。工程扩展不能授予执行权限。

停用随包插件后，若扫描范围内仅有同 ID 的替代包，可以单独启用它，也可以在启用依赖它的插件时一并授权。重启时只恢复位置和内容均未变化的已授权替代包。换回原随包插件后，原来的停用选择仍然有效。随包自动启用不会给其他来源的包授权。

以下对照也适用于从 API 1 迁移的作者。

| 变更点 | API 1 旧写法 | API 3 新写法 |
|---|---|---|
| `Yukiori.Plugins.Contracts` 版本 | `1.0.0.0` | `4.0.0.0`（重新编译并保留 `Private="false"`） |
| `mda-plugin.json` `apiVersion` | `1` | `3` |
| `mda-plugin.json` `capabilities` | 选填 | **必填**，写明用到的全部能力 ID（含 `providesStyles` 时须带 `"rendering.styles"`） |
| `IPluginCommand.Title` / `Description` | `string` / `string?` | `LocalizedText` / `LocalizedText?` |
| `IPluginCommand.ExecuteAsync` | `ExecuteAsync(CancellationToken)` | `ExecuteAsync(PluginCommandContext context, CancellationToken)` |
| 宿主服务获取 | 无统一服务定位器 | `context.Services.GetService<T>()` / `TryGetService<T>(out T?)` |
| 诊断日志 | 无统一日志接口 | `context.Log.Write(level, message, ex)` |
| `RenderingStyleDefinitionBase` 默认对比度 | 曾需留意基线默认值 | `DefaultStylizedShading.Contrast` 默认已是中性 `0f` |
| 工程级数据存储 | 仅画风绑定自动保存 | 统一走 `IPluginProjectStorage` 写入 `OptionalExtensions`（禁止 `RequiredExtensions`） |

### 命令迁移前后对比

```csharp
// API 1（已废弃）
public sealed class OldCommand : IPluginCommand
{
    public string Title => "示例";
    public string? Description => null;
    public ValueTask<PluginCommandResult> ExecuteAsync(CancellationToken ct)
        => ValueTask.FromResult(new PluginCommandResult("完成"));
}

// API 3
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

### 加载阶段

- **“Unsupported plugin apiVersion” 或 “Adapt and recompile”**
  核对清单、入口与所有私有依赖的契约引用。移除包内的契约副本，面向 API 3 重新编译。
- **插件启用报错 `FileLoadException: Plugin contract assembly 'Yukiori.Plugins.Contracts' has an incompatible identity.` 或 `InvalidDataException: entryType ...`**
  宿主加载器 `PluginLoadContext` 会优先返回默认上下文里共享的 `Yukiori.Plugins.Contracts` 并核对版本与公钥标记；如果插件是用旧版 `1.0.0.0` 契约编出来的，或入口类型不是 `public`、非抽象、带无参构造函数的 `IMdaPlugin`，启用就会直接失败。检查插件项目引用是否指向 `4.0.0.0` 契约并保持 `Private="false"`，再核对插件管理窗口详情框里的实际异常与 `entryType` 拼写。
- **ZIP 导入直接提示格式或结构无效**
  检查三件事：`mda-plugin.json` 是否为 UTF-8 无 BOM；ZIP 里是否只有一个顶层文件夹（或者直接放根目录），不要在顶层文件夹外面再放 `README.txt`；ZIP 内不能包含 `..` 路径穿越或超过 2048 个条目。
- **声明了 `providesStyles` 却校验失败**
  只要 `mda-plugin.json` 里写了 `"providesStyles"`，`"capabilities"` 数组就必须包含 `"rendering.styles"`。

### 运行时与权限

- **调用 `GetService<T>()` 或 `IWorkspaceTransaction` 方法时抛 `UnauthorizedAccessException`**
  清单里漏掉了对应能力。比如在 `EditAsync` 里调用了 `tx.SetPostProcessStack(...)`，`capabilities` 就必须同时声明 `"workspace.materials"`（`EditAsync` 事务里读 `tx.Snapshot` 还需要 `"workspace.read"`）。
- **“帮助 → 插件”提示有插件处于启用状态，无法重新扫描**
  按宿主刷新约定，点击“重新扫描”前需先停用当前已启用的第三方插件。
- **事件监听里的动作逻辑拖慢了 UI，或者在后台线程调用编辑失败**
  不要自己跨线程直接操作主界面；修改工程务必通过 `IWorkspaceService.EditAsync(...)`，由宿主统一调度至 UI 线程并在单个撤销事务里执行。另外 `FrameChangedEvent` 在连续播放时会按最新帧合批，不要依赖逐帧计数。

### 现代卡通 V2（Modern V2）与画风排错

- **如果显卡不满足 Modern V2 硬件要求会怎样？**
  现代卡通 V2 需要驱动支持 `Shader Model 6.0+`、`ResourceBindingTier >= Tier2`、`Root Signature 1.1` 以及可用的 DXC 编译器。V1 管线及自动硬件回退已移除；可另行安装和选择独立的传统渲染引擎（Classic，D3D9 / MME），但它不执行 Modern 的画风、后处理或环境光插件。
- **发现插件时要求迁移画风，或启用后目录没有该画风**

  清单仍用 API 3。宿主在加载前检查入口和私有程序集。引用 `3.0.0.0` 的入口若声明 `rendering.styles`，即使省略 `providesStyles` 也会拒载。引用旧契约画风接口或已删除钩子类型的依赖也会使整包被拒。原版 API 3 命令、天空和其他不依赖旧画风的扩展可以继续使用 `3.0.0.0`。

  画风入口及相关依赖请改引 `Yukiori.Plugins.Contracts` 4.0.0 并一起重编。按[D3D12 渲染扩展](rendering-d3d12.md)实现 `IModernV2RenderingStyleDefinition`，声明 `StyleShaderAbiVersion.V2`，用 `GetV2ShaderModules` 和 `BuildV2MaterialDrawData` 提供模块及逐材质参数。旧 `GetShaderModules`、`BuildMaterialDrawData` 和 `space2` 钩子已删除。新版插件若返回只有调色板的定义，编辑器记录诊断并跳过该定义，同包的有效定义仍可用。
- **V2 模块读取不到插件常量或第 9 张贴图**
  V2 画风模块的常量缓冲改用 `MdaV2LoadPluginFloat4(drawData, byteOffset)` 从 `ByteAddressBuffer` 读取，请确保 `ConstantBufferData` 按 16 字节对齐写入（例如使用 `StyleConstantBufferBuilder` 并 `.PadTo16()`）；纹理槽位 `SlotIndex` 上限为 `[0..7]`（最多 8 个），超出会在适配校验时抛出 `ArgumentOutOfRangeException`。
- **V2 自定义描边颜色没有生效，或描边模块报 DXC 错误**
  确认 `GetV2ShaderModules()` 已注册相应的 `<ShaderModuleId>-outline` 或默认的 `outline` 模块，入口为 `MdaV2EvaluateOutlineColor`，且指定了 `FeatureOverride` 时未排除 `CustomOutlineColor`。若 DXC 报错，按诊断检查该模块的 `IncludeFiles` 路径和入口签名；描边模块用 `MdaV2OutlineInput` 和 `DrawConstantsData`，不应直接调用仅在表面模块中定义的函数。旧 V1 的顶点描边钩子不能通过增加编译宏迁入 V2。
- **打开别人发来的 `.pma` 工程时，画风退回 `MMD 原版` 或后处理列表出现灰色项**
  先检查“帮助 → 插件”中的诊断。保留原工程和缺席插件的扩展数据，安装同 ID、同画风键的兼容版本，确认授权后重新打开工程。需要替换画风时先另存副本。
- **新建或启用 `ISkyEnvironmentProvider` 后，角色皮肤/头发上看不到天空高光反射**
  这是 MDA 的有意隔离：为保留三渲二观感，角色材质默认不接写实环境镜面反射。只有场景材质默认采样天空；若希望在画风里加入柔和的漫反射环境光，可在 `SkyEnvironmentBuildResult` 设置 `AllowCharacterDiffuseAmbient = true`，并在自定义风格着色器中调用 `MdaSampleSkyDiffuse(worldNormal)`。
