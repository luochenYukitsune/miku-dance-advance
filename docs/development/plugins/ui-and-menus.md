---
title: 命令、菜单与界面控件
---

# 命令、菜单、声明式面板与宿主交互

MDA 不允许插件直接构造 Avalonia 控件，而是由插件通过中立数据结构描述菜单、面板和弹窗，再由宿主负责绘制、切换深浅主题以及按 `zh-CN` / `en` / `ja` 三语实时翻译。这一篇介绍 Domain 2 的四项能力：`editor.commands`、`editor.menus`、`editor.panels` 和 `editor.ui`。

---

## 1. 命令与上下文（`editor.commands`）

每个可执行的动作都实现 `IPluginCommand`：

```csharp
public interface IPluginCommand
{
    LocalizedText Title { get; }
    LocalizedText? Description { get; }
    ValueTask<PluginCommandResult> ExecuteAsync(
        PluginCommandContext context,
        CancellationToken cancellationToken);
}
```

相比早期版本，API 2 的 `Title` 和 `Description` 改成了 `LocalizedText`，执行时也会传入 `PluginCommandContext`：
- `context.Language`：当前界面语言（如 `"zh-CN"`、`"en"`、`"ja"`）。
- `context.Selection`：`WorkspaceSelectionSummary`，不用额外申请 `workspace.read` 权限就能直接拿到当前选中模型 ID 与名称、选中的骨骼列表、选中表情/材质/灯光以及当前帧号。
- `context.Ui`：如果插件在清单里声明了 `"editor.ui"`，这里会直接附上可用的 `IEditorUiService`；没声明则为 `null`。

使用 `LocalizedText.From(defaultText, zhCn: ..., en: ..., ja: ...)` 定义标题时，宿主会在用户切换语言时自动匹配对应语言（例如 `"en-US"` 会自动匹配 `"en"`），匹配不到才退回 `DefaultText`。

---

## 2. 挂入顶栏菜单与右键菜单（`editor.menus`）

只注册 `IPluginCommand` 时，命令只出现在“帮助 → 插件”窗口的下拉列表里。想把入口直接挂进主界面菜单或右键菜单，需要在清单加入 `"editor.menus"` 并注册 `IPluginMenuContributor`。

宿主开放了 `PluginMenuLocation` 中的全部 **13 个目标位置**：

| 分类 | `PluginMenuLocation` 枚举值 | 界面位置 |
|---|---|---|
| 顶栏主菜单 | `PluginsMainMenu` | 顶栏“插件”主菜单（推荐主要入口放这里） |
| | `FileMenu`、`EditMenu`、`ModelMenu`、`MotionMenu`、`ViewMenu`、`ExportMenu`、`HelpMenu` | 对应现有主菜单栏条目末尾 |
| 上下文右键 | `ModelContextMenu` | 右侧模型列表右键菜单 |
| | `BoneContextMenu` | 右侧骨骼/表情树右键菜单 |
| | `LightContextMenu` | 右侧灯光列表右键菜单 |
| | `ViewportContextMenu` | 中央 3D 视口右键菜单 |
| | `TimelineContextMenu` | 左侧时间轴右键菜单 |

每条 `PluginMenuContribution` 通过 `CommandRegistrationId` 关联你在 `StartAsync` 里已经注册的某个 `IPluginCommand`（或者带有子菜单 `SubItems` 的父菜单项），还支持：
- `GroupId` 与 `Order`：同一分组按 `Order` 从小到大排列，不同分组之间自动加分隔线。
- `InputGesture`：可选的快捷键文本提示（如 `"Ctrl+Shift+K"`）。
- `IsVisible` 与 `IsEnabled`：传入 `Func<WorkspaceSelectionSummary, bool>` 谓词，根据当前选中状态实时决定菜单项是否显示或置灰。

```csharp
context.RegisterExtension(PluginCapabilities.EditorMenus, "main-menu", new MyMenuContributor());

private sealed class MyMenuContributor : IPluginMenuContributor
{
    public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
    [
        new(
            ContributionId: "my-plugin.plugins-root",
            Location: PluginMenuLocation.PluginsMainMenu,
            Label: LocalizedText.From("Reset Selected Bones", zhCn: "归零选中骨骼", en: "Reset Selected Bones", ja: "選択ボーンをリセット"),
            CommandRegistrationId: "reset-bones",
            GroupId: "pose-tools",
            Order: 10,
            IsEnabled: sel => sel.SelectedObjectId is not null && sel.SelectedBoneIndices.Count > 0),
        new(
            ContributionId: "my-plugin.bone-ctx",
            Location: PluginMenuLocation.BoneContextMenu,
            Label: LocalizedText.From("Reset Selected Bones", zhCn: "归零选中骨骼", en: "Reset Selected Bones", ja: "選択ボーンをリセット"),
            CommandRegistrationId: "reset-bones",
            GroupId: "pose-tools",
            Order: 10,
            IsVisible: sel => sel.SelectedBoneIndices.Count > 0)
    ];
}
```

---

## 3. 双形态工具面板与 19 种声明式控件（`editor.panels`）

需要常驻调参或展示实时状态的工具，可以声明 `"editor.panels"` 并注册 `IPluginPanelProvider`，返回一组 `IPluginPanelDefinition`。

### 界面承载方式

- 没有任何已启用的面板插件时，右侧检查器保持原有的三个页签不变，完全不占位置。
- 只要至少存在一个已启用的面板，右侧检查器就会出现一个统一的 **“插件”聚合页签**，并在顶部提供面板切换下拉框。
- 如果面板定义设置 `CanPopOut = true`，右上角会带出一个“弹出”按钮，把该面板拆成独立的非模态工具窗口（方便拖到旁边或放宽窗口并排使用），随时也能关掉窗口切回右栏。

### 19 种 `PluginUiNode` 控件一览

`BuildContent(PluginPanelContext context)` 返回一棵由不可变记录构成的控件树，所有节点共享 `NodeId`、`IsEnabled`、`IsVisible` 和可选 `Tooltip`：

| 分组 | 节点类型 (`PluginUiNode` 子类) | 用途与关键字段 |
|---|---|---|
| 布局容器 | `PluginUiColumn`、`PluginUiRow` | 纵向／横向排版，`Children` 与 `Spacing` |
| | `PluginUiSection` | 带标题的折叠卡片，`Header`、`IsExpanded`、`IsCollapsible` |
| | `PluginUiSeparator` | 水平分隔线 |
| 文本与展示 | `PluginUiText` | 静态或动态文本，`PluginUiTextStyle`（`Heading` / `Body` / `Caption` / `Muted`） |
| | `PluginUiStatusCard` | 状态提示横幅，`Title`、`Message`、`PluginNotificationSeverity`（`Info` / `Success` / `Warning` / `Error`） |
| | `PluginUiList` | 可选列表，`Items`（`PluginUiListItem`）、`SelectedItemId`、`MaxHeight` |
| 基础输入 | `PluginUiButton` | 点击触发动作，`ActionId`、`PluginUiButtonVariant`（`Primary` / `Secondary` / `Danger`） |
| | `PluginUiToggle` | 开关复选框，`Value`（`bool`） |
| | `PluginUiSlider` | 带数值的滑杆，`Value`、`Min`、`Max`、`Step` |
| | `PluginUiNumberBox` | 精确数字框，`Value`、`Min`、`Max`、`Step`、`Decimals` |
| | `PluginUiDropdown` | 下拉选择，`Options`（`PluginUiOption`）、`SelectedValue` |
| | `PluginUiColorPicker` | 颜色选择器，`Vector4 Color`、`IncludeAlpha` |
| | `PluginUiVectorInput` | 向量输入，`float[] Components`、`Dimension`（2/3/4） |
| | `PluginUiTextInput` | 单行或多行输入框，`Value`、`IsMultiline`、`Placeholder`、`MaxLength` |
| 场景选择器 | `PluginUiModelPicker` | 选择当前工程中的模型（回传 `Guid?`） |
| | `PluginUiMaterialPicker` | 选择指定模型的材质（输入 `ObjectId`，回传 `int?`） |
| | `PluginUiTextureSlotPicker` | 选择指定模型的源纹理槽（输入 `ObjectId`，回传 `int?`） |
| | `PluginUiBonePicker` | 选择指定模型的骨骼（输入 `ObjectId`，回传 `int?`） |

### 交互与重绘周期

用户操作任何控件时，宿主会调用面板的 `OnActionAsync(PluginUiActionEvent action, CancellationToken ct)`：
- 对于输入控件，`action.NodeId` 对应控件 ID，`action.Value` 携带最新值（如 `double`、`bool`、`string`、`Vector4`、`float[]`、`Guid?`、`int?`）。
- 对于按钮，`action.ActionId` 就是你在 `PluginUiButton` 上填的动作标识。
- 当你在插件内部更新了状态（例如收到事件总线推送的帧号或后台任务完成），触发 `StateChanged?.Invoke(this, EventArgs.Empty)`，宿主就会调度回 UI 线程重新调用 `BuildContent` 刷新界面。注意从事件总线或后台线程触发 `StateChanged` 时不用自己切线程，但读写面板内部状态字段记得加锁。

完整面板代码可以参考 `examples/Mda.Api2ShowcasePlugin/ShowcasePanelDefinition.cs`。

---

## 4. 弹窗、文件选择、进度条与状态通知（`editor.ui`）

声明 `"editor.ui"` 后，可以通过 `context.Services.GetService<IEditorUiService>()`（或命令上下文自带的 `context.Ui`）调用四个最常用的宿主交互能力：

```csharp
IEditorUiService ui = context.Ui ?? throw new InvalidOperationException("需要 editor.ui 权限");

// 1. 弹出模态参数表单，复用同一套 PluginUiNode 描述控件
var formResult = await ui.ShowFormAsync(new PluginFormRequest(
    Title: LocalizedText.From("批量调整边缘光"),
    Fields:
    [
        new PluginUiSlider("strength", LocalizedText.From("强度"), 0.5, 0.0, 2.0, 0.05),
        new PluginUiToggle("affectHair", LocalizedText.From("包含头发材质"), true)
    ],
    ConfirmLabel: LocalizedText.From("应用"),
    CancelLabel: LocalizedText.From("取消")), ct);

if (formResult is not { Confirmed: true })
    return new PluginCommandResult("已取消。");

double strength = Convert.ToDouble(formResult.Values["strength"]);

// 2. 打开文件 / 保存文件 / 选择文件夹
var files = await ui.PickOpenFilesAsync(new PluginFilePickerOptions(
    Title: LocalizedText.From("选择配置文件"),
    AllowMultiple: false,
    Filters: [new PluginFileFilter(LocalizedText.From("JSON 文件"), ["json"])]), ct);

// 3. 运行带取消按钮的耗时任务并报告进度（0.0 ~ 1.0，传 null 表示不确定进度）
int processed = await ui.RunWithProgressAsync(
    title: LocalizedText.From("正在处理动作数据"),
    work: async (progress, token) =>
    {
        for (int i = 0; i < 10; i++)
        {
            token.ThrowIfCancellationRequested();
            progress.Report((i + 1) / 10.0, LocalizedText.From($"步骤 {i + 1}/10"));
            await Task.Delay(50, token);
        }
        return 10;
    },
    isCancellable: true,
    cancellationToken: ct);

// 4. 在编辑器底部状态栏发出提示
ui.NotifyStatus(
    LocalizedText.From($"处理完成，共更新 {processed} 项。"),
    PluginNotificationSeverity.Success);
```
