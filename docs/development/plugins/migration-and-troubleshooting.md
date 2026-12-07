---
title: 从 API 1 迁移与排错
---

# 从 API 1 迁移与常见排错

MDA 当前仅支持 **API 2**（`apiVersion: 2`），不会加载旧版 API 1 插件。这一篇列出旧插件升级改造的对照表，以及开发和打包时最常遇到的问题排查方法。

---

## 1. API 1 到 API 2 逐项变更对照

| 变更点 | API 1 旧写法 | API 2 新写法 |
|---|---|---|
| `Mmd.Modern.Plugins.Contracts` 版本 | `1.0.0.0` | `2.0.0.0`（重新编译并保留 `Private="false"`） |
| `mda-plugin.json` `apiVersion` | `1` | `2` |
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

// API 2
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

- **“Unsupported plugin apiVersion; expected 2 (API 1 is not supported).”**
  `mda-plugin.json` 还是 `"apiVersion": 1`。把清单改成 `"apiVersion": 2`，补充必填 `"capabilities"` 并重新编译至 `Contracts 2.0.0.0`。
- **插件启用报错 `FileLoadException: Plugin contract assembly 'Mmd.Modern.Plugins.Contracts' has an incompatible identity.` 或 `InvalidDataException: entryType ...`**
  宿主加载器 `PluginLoadContext` 会优先返回默认上下文里共享的 `Mmd.Modern.Plugins.Contracts` 并核对版本与公钥标记；如果插件是用旧版 `1.0.0.0` 契约编出来的，或入口类型不是 `public`、非抽象、带无参构造函数的 `IMdaPlugin`，启用就会直接失败。检查插件项目引用是否指向 `2.0.0.0` 契约并保持 `Private="false"`，再核对插件管理窗口详情框里的实际异常与 `entryType` 拼写。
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

### 现代卡通 V2（Modern V2）与双代画风排错

- **为什么在部分旧显卡上“现代卡通 V2”表现得像经典前向，或启动时提示硬件回退？**
  现代卡通 V2 需要显卡驱动支持 `Shader Model 6.0+`、`ResourceBindingTier >= Tier2`、`Root Signature 1.1` 以及可用 DXC 编译器。如果不满足（且默认允许 `AllowV1FallbackOnUnsupportedHardware`），宿主会自动回退到 V1 经典前向以保证正常预览与导出。
- **V1 画风插件在现代卡通 V2 下没有执行自定义 `space2` HLSL 钩子**
  这是预期行为：V1 的 `StyleShaderModule`（FXC SM 5.1）仅在 V1 前向 / 分簇前向管线中编译执行；在现代卡通 V2 下，宿主只会读取其调色板与描边数值传给内置 V2 表面。要让画风插件在现代卡通 V2 下运行完整自定义着色器，请按[D3D12 渲染扩展](rendering-d3d12.md)在同一定制类上实现 `IModernV2RenderingStyleDefinition`。
- **V2 模块读取不到插件常量或第 9 张贴图**
  V2 画风模块的常量缓冲改用 `MdaV2LoadPluginFloat4(drawData, byteOffset)` 从 `ByteAddressBuffer` 读取，请确保 `ConstantBufferData` 按 16 字节对齐写入（例如使用 `StyleConstantBufferBuilder` 并 `.PadTo16()`）；纹理槽位 `SlotIndex` 上限为 `[0..7]`（最多 8 个），超出会在适配校验时抛出 `ArgumentOutOfRangeException`。
- **启用了 V1 的 `OutlineVertex` / `OutlineColor` 后，编译时报 FXC `error X3004: undeclared identifier`（如 `IncomingLight`、`EyePosition`、`ShadowOptions`）**
  你的 `StyleShaderModule` 把访问 `FrameConstants` 的表面像素钩子（如 `MdaStyleLightResponse`）和描边钩子放在了同一份 HLSL 里，且没有用 `#ifdef MDA_STYLE_TARGET_PS` 包裹表面像素钩子。加上 `#ifdef MDA_STYLE_TARGET_PS ... #endif` 即可解决。
- **打开别人发来的 `.pma` 工程时，画风退回 `MMD 原版` 或后处理列表出现灰色项**
  这是因为本机未安装或未启用工程中引用的插件，属于正常的安全回退行为。原工程中的参数、绑定和顺序都没有丢失；在“帮助 → 插件”导入或启用对应插件后重新加载即可恢复原效果。
- **新建或启用 `ISkyEnvironmentProvider` 后，角色皮肤/头发上看不到天空高光反射**
  这是 MDA 的有意隔离：为保留三渲二观感，角色材质默认不接写实环境镜面反射。只有场景材质默认采样天空；若希望在画风里加入柔和的漫反射环境光，可在 `SkyEnvironmentBuildResult` 设置 `AllowCharacterDiffuseAmbient = true`，并在自定义风格着色器中调用 `MdaSampleSkyDiffuse(worldNormal)`。
