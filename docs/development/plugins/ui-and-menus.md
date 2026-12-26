---
title: 命令、菜单与界面控件
---

# 命令、菜单、声明式面板与宿主交互

把[快速上手](quickstart.md)里自己写的 **查看宿主信息** 同时放进顶栏和骨骼右键菜单。两个入口调用同一个命令，只显示版本和选择摘要，不改工程。

本页使用 Windows x64 主线源码版 `Mda.App.exe`、清单 API 3 和 `Yukiori.Plugins.Contracts` 4.0.0。按[构建指南](../build.md)准备 .NET SDK 10.0.102（latestPatch）。用预发行版 **v0.7.1-dev** 的读者请改看[API 2 手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。主线拒绝 API 1、2 及旧 Modern V1 画风。非画风 API 3 插件对旧契约引用 3.0.0.0 的例外不免除其他检查，详见[迁移与排错](migration-and-troubleshooting.md)。

## 给已有命令加两个入口

**先核对权限。** 只有 `editor.commands` 的用户插件默认在独立进程中运行，仍能使用当前用户的文件和网络权限。增加 `editor.menus`、`editor.panels` 或 `editor.ui` 会让这个示例需要在编辑器进程内运行。仅当你信任整个包及其依赖时才批准。

1. 新建空目录 `HelloApi3Menus`，从上一页的仓外 `HelloApi3` 只复制 `Example.HelloApi3.csproj`、`HelloApi3Plugin.cs` 和 `mda-plugin.json`。保留原目录和旧 ZIP。仓库里的 `Mda.HelloPlugin` 注册的是 `hello`，不适用下面的插入位置。
2. 修改副本清单。将 `id` 改为 `example.hello-menus`，`name` 和 `localizedNames` 里的 `zh-CN` 都改为“示例菜单”。将 `capabilities` 替换为 `["editor.commands", "editor.menus"]`。保留 `schemaVersion` 为 1、`apiVersion` 为 3，入口 DLL 和类名不变。
3. 在 `HelloApi3Plugin.StartAsync` 登记 `inspect-host` 的语句后、`_command = command;` 之前插入以下代码。

```csharp
context.RegisterExtension(
    PluginCapabilities.EditorMenus,
    "inspect-host-menu",
    new InspectHostMenuContributor());
```

在 `HelloApi3Plugin` 类内、`InspectCommand` 类外，加入下面的嵌套类。

```csharp
private sealed class InspectHostMenuContributor : IPluginMenuContributor
{
    public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
    [
        new PluginMenuContribution(
            ContributionId: "hello-api3-menus.plugins-root",
            Location: PluginMenuLocation.PluginsMainMenu,
            Label: LocalizedText.From(
                "Inspect Host",
                zhCn: "检查宿主状态",
                en: "Inspect Host",
                ja: "ホスト状態を確認"),
            CommandRegistrationId: "inspect-host",
            GroupId: "inspect-tools",
            Order: 10),
        new PluginMenuContribution(
            ContributionId: "hello-api3-menus.bone-ctx",
            Location: PluginMenuLocation.BoneContextMenu,
            Label: LocalizedText.From(
                "Inspect Host (Selected Bone)",
                zhCn: "检查宿主状态（已选骨骼）",
                en: "Inspect Host (Selected Bone)",
                ja: "ホスト状態を確認（選択ボーン）"),
            CommandRegistrationId: "inspect-host",
            GroupId: "inspect-tools",
            Order: 20,
            IsVisible: selection => selection.SelectedBoneIndices.Count > 0)
    ];
}
```

在副本目录打开 PowerShell。提示时输入同版宿主的 `Yukiori.Plugins.Contracts.dll` 完整路径，不加引号。每次发布使用新的临时目录。两份示例会生成同名 ZIP，请用这一次输出的完整路径。

```powershell
$contracts = Read-Host 'Full path to Yukiori.Plugins.Contracts.dll (no quotes)'
if (-not (Test-Path -LiteralPath $contracts -PathType Leaf)) { throw 'Missing contract DLL' }
$name = 'Example.HelloApi3'
$project = "$name.csproj"
$properties = @("-p:ContractsPath=$contracts")
dotnet restore $project @properties
if ($LASTEXITCODE) { throw 'Restore failed' }
$stage = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$publish = Join-Path $stage 'out'
dotnet publish $project --no-restore -c Release -o $publish @properties
if ($LASTEXITCODE) { throw 'Publish failed' }
if (Test-Path -LiteralPath (Join-Path $publish 'Yukiori.Plugins.Contracts.dll')) {
    throw 'Remove the private contract reference and publish again'
}
$files = @(
    Join-Path $publish 'mda-plugin.json'
    Join-Path $publish "$name.dll"
    Join-Path $publish "$name.deps.json"
)
Get-Item -LiteralPath $files -ErrorAction Stop
$zip = Join-Path $stage "$name.zip"
Compress-Archive -LiteralPath $files -DestinationPath $zip -ErrorAction Stop
$zip
```

1. 核对输出的三个文件和 ZIP。编译失败时检查契约路径、类的嵌套位置和命令 ID。保留失败目录，改好副本后重跑整段。
2. 打开 **插件 → 管理插件…** 或 **帮助 → 插件**，点 **导入插件…** 选 ZIP，或将它拖进插件窗口。导入不执行插件。选 **示例菜单**，点 **启用**。第一次看到 **允许在编辑器中运行？** 时可先拒绝，确认插件未启用。再次启用，核对来源、能力与依赖后再点 **信任并启用**。批准关联安装位置、包内容、插件 ID、执行方式和 API。
3. 在 **所选插件的命令** 里选 **查看宿主信息**，点 **运行**。再从顶栏 **插件 → 检查宿主状态** 运行，留意操作状态中的 API 3、帧号和选中对象。此菜单项不要求选择骨骼。
4. 打开自己的测试模型，选中一根骨骼，再打开骨骼树右键菜单，找 **检查宿主状态（已选骨骼）**。菜单构建时若摘要中的骨骼索引为空，该项不显示。右键本身可能改变选择，以建菜单时的选择为准。表情树不提供这个入口。
5. 缺项时先检查 **查看宿主信息** 能否运行，再查 `editor.menus` 声明、贡献者注册及两个 `CommandRegistrationId`。点 **停用** 后重新打开菜单，确认入口消失。若需换包，按[快速上手](quickstart.md)备份、关闭宿主、移出旧目录再重导。**重新扫描**会保留未变的活动插件。若活动包已移走、内容变化或与其他包同 ID，先停用受影响的插件，排除冲突后重扫。

## 1. 命令与上下文（`editor.commands`）

`IPluginCommand` 提供 `Title`、可空的 `Description` 与 `ExecuteAsync`。用 `LocalizedText.From` 传入默认文字及可选的 `zhCn`、`en`、`ja` 译文。没有匹配译文时回退到默认文字。

- `PluginCommandContext.Language` 给出界面语言。`Selection` 包括选中对象 ID 和名称、骨骼索引、表情与材质索引、灯光 ID 和当前帧。独立进程也能收到选择摘要。读取工程快照另需 `workspace.read`。
- `TargetMetadata` 是可空的只读字符串字典。有些右键入口会给出目标信息，例如骨骼菜单的 `boneName`。命令也能从管理窗口直接调用，不要假设一定有这些键。
- `Ui` 可能为空。声明 `editor.ui` 后仍要处理没有交互界面的情况。菜单可见、选中过对象或收到了界面服务，都不代表已经获准写工程。
- `storage.project` 的一次调用绑定文档，连续调用可能跨文档，`EditAsync` 不保证把这些存储操作一起回滚。见[工作区与存储](workspace-and-storage.md)。

## 2. 挂入顶栏菜单与右键菜单（`editor.menus`）

`IPluginMenuContributor.GetMenuContributions()` 返回菜单项列表。`PluginMenuLocation` 有 13 个位置。

| 分类 | `PluginMenuLocation` 枚举值 | 界面位置 |
|---|---|---|
| 顶栏主菜单 | `PluginsMainMenu` | 顶栏“插件”主菜单（推荐主要入口放这里） |
| | `FileMenu`、`EditMenu`、`ModelMenu`、`MotionMenu`、`ViewMenu`、`ExportMenu`、`HelpMenu` | 对应现有主菜单栏条目 |
| 上下文右键 | `ModelContextMenu` | 模型列表上下文右键菜单 |
| | `BoneContextMenu` | 骨骼上下文右键菜单 |
| | `LightContextMenu` | 灯光列表上下文右键菜单 |
| | `ViewportContextMenu` | 3D 视口上下文右键菜单 |
| | `TimelineContextMenu` | 时间轴上下文右键菜单 |

- `ContributionId` 标识菜单项。`CommandRegistrationId` 指向同一插件的命令注册 ID，不能写成菜单贡献者 ID。没有有效命令、也没有有效 `SubItems` 子项的条目会被过滤。
- 宿主先按组内最小 `Order`、再按 `GroupId` 排组，组间加分隔线。组内先按 `Order`、再按 `ContributionId` 排序。
- `IsVisible` 和 `IsEnabled` 在构建菜单时读取摘要，抛异常按 `false` 处理。执行命令时还要复查前提。可选的 `InputGesture` 只设置菜单手势属性，解析失败忽略，不保证成为全局快捷键。

## 3. 双形态工具面板与 19 种声明式控件（`editor.panels`）

要做常驻工具，声明 `editor.panels`，在 `StartAsync` 注册 `IPluginPanelProvider`，由 `GetPanels()` 返回面板定义。参考[注册示例](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/examples/Mda.ShowcasePlugin/ShowcasePlugin.cs)与[面板实现](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/examples/Mda.ShowcasePlugin/ShowcasePanelDefinition.cs)。该示例申请了多种权限，仅取需要的部分。

### 界面承载方式

`IPluginPanelDefinition` 用 `PanelId` 标识面板，提供标题、说明和 `PreferredOrder`。宿主在检查器中承载面板。`CanPopOut` 为真时可以点 **独立窗口**，再用 **停靠回检查器** 返回。

### 19 种 `PluginUiNode` 控件一览

`BuildContent(PluginPanelContext context)` 返回控件树。上下文提供 `Language`、`Selection` 和可空的 `Ui`。所有节点都有 `NodeId`、`IsEnabled`、`IsVisible` 和可选的 `Tooltip`。

| 分组 | 节点类型（`PluginUiNode` 子类） | 用途与关键字段 |
|---|---|---|
| 布局容器 | `PluginUiColumn`、`PluginUiRow` | 纵向／横向排版：`Children`、`Spacing`（默认 `8`） |
| | `PluginUiSection` | 带标题的折叠区块：`Header`、`Children`、`IsExpanded`（默认 `true`）、`IsCollapsible`（默认 `true`） |
| | `PluginUiSeparator` | 分隔线 |
| 文本与展示 | `PluginUiText` | 文本展示：`Text`、`Style`（`PluginUiTextStyle`：`Heading` / `Body` / `Caption` / `Muted`） |
| | `PluginUiStatusCard` | 状态提示卡：`Title`、`Message`、`Severity`（`PluginNotificationSeverity`：`Info` / `Success` / `Warning` / `Error`） |
| | `PluginUiList` | 可选列表：`Label`、`Items`（`PluginUiListItem`：`ItemId`、`Title`、`Subtitle`）、`SelectedItemId`、`MaxHeight`（默认 `200`） |
| 基础输入 | `PluginUiButton` | 按钮：`Label`、`ActionId`、`Variant`（`PluginUiButtonVariant`：`Primary` / `Secondary` / `Danger`） |
| | `PluginUiToggle` | 开关：`Label`、`Value`（`bool`） |
| | `PluginUiSlider` | 滑杆：`Label`、`Value`、`Min`、`Max`、`Step`（默认 `0.01`） |
| | `PluginUiNumberBox` | 数字框：`Label`、`Value`、`Min`、`Max`、`Step`（默认 `0.1`）、`Decimals`（默认 `2`） |
| | `PluginUiDropdown` | 下拉选择：`Label`、`Options`（`PluginUiOption`：`Value`、`Label`）、`SelectedValue` |
| | `PluginUiColorPicker` | 颜色选择：`Label`、`Color`（`Vector4`）、`IncludeAlpha`（默认 `false`） |
| | `PluginUiVectorInput` | 向量输入：`Label`、`Components`（`float[]`）、`Dimension`、`Min`、`Max`、`Step`（默认 `0.01`） |
| | `PluginUiTextInput` | 文本输入：`Label`、`Value`、`IsMultiline`、`Placeholder`、`MaxLength` |
| 场景选择器 | `PluginUiModelPicker` | 选择模型：`Label`、`SelectedObjectId`（`Guid?`） |
| | `PluginUiMaterialPicker` | 选择指定模型的材质：`Label`、`ObjectId`（`Guid?`）、`SelectedMaterialIndex`（`int?`） |
| | `PluginUiTextureSlotPicker` | 选择指定模型的纹理槽：`Label`、`ObjectId`（`Guid?`）、`SelectedTextureIndex`（`int?`） |
| | `PluginUiBonePicker` | 选择指定模型的骨骼：`Label`、`ObjectId`（`Guid?`）、`SelectedBoneIndex`（`int?`） |

### 交互与重绘周期

在 `OnActionAsync` 中按 `PluginUiActionEvent.NodeId` 找控件，按 `ActionId` 区分动作，先核对 `Value` 类型再使用。更新面板状态后触发 `StateChanged?.Invoke(this, EventArgs.Empty)` 通知宿主重新取内容。后台回调和界面共享状态时注意同步。重绘面板不会自动写回场景。

## 4. 弹窗、文件选择、进度条与状态通知（`editor.ui`）

另建一个三文件副本，使用第 1 页的 `HelloApi3`，将清单 ID 改为 `example.hello-form`，名称和中文名改为“示例表单”。只申请 `["editor.commands", "editor.ui"]`。将 `InspectCommand` 中原来的整个 `ExecuteAsync` 方法替换成下面的异步方法。这里把取消令牌命名为 `ct`。

```csharp
public async ValueTask<PluginCommandResult> ExecuteAsync(
    PluginCommandContext context, CancellationToken ct)
{
    ct.ThrowIfCancellationRequested();
    log.Write(PluginLogLevel.Debug, $"UI command on API {host.ApiVersion}");
    if (context.Ui is not { } ui)
        return new PluginCommandResult("当前无法使用宿主界面。");

    var form = await ui.ShowFormAsync(new PluginFormRequest(
        Title: LocalizedText.From("预览参数"),
        Fields: [
            new PluginUiSlider("strength", LocalizedText.From("强度"), 0.5, 0, 2, 0.05),
            new PluginUiToggle("hair", LocalizedText.From("包含头发"), true)
        ]), ct);
    if (form is not { Confirmed: true })
        return new PluginCommandResult("已取消。");

    var files = await ui.PickOpenFilesAsync(new PluginFilePickerOptions(
        Title: LocalizedText.From("选择一个 JSON 文件"),
        Filters: [new PluginFileFilter(LocalizedText.From("JSON"), ["json"])]), ct);
    if (files is not { Count: > 0 })
        return new PluginCommandResult("没有选择文件。");

    string summary = await ui.RunWithProgressAsync(
        title: LocalizedText.From("准备预览"),
        work: async (progress, token) =>
        {
            token.ThrowIfCancellationRequested();
            progress.Report(0, LocalizedText.From("读取表单"));
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            form.Values.TryGetValue("strength", out var strength);
            form.Values.TryGetValue("hair", out var hair);
            progress.Report(1);
            return $"强度 {strength}，包含头发 {hair}，选了 {files.Count} 个文件";
        },
        isCancellable: true, cancellationToken: ct);
    ui.NotifyStatus(LocalizedText.From(summary), PluginNotificationSeverity.Success);
    return new PluginCommandResult(summary);
}
```

在这个副本目录重跑本页的 PowerShell 命令。按同一流程导入并审批，选 **示例表单** 运行 **查看宿主信息**。取消表单或没有选文件时，命令提前返回。确认后选一个自有 JSON 文件，命令只汇总表单值和文件数，不读取文件内容。示例用 `RunWithProgressAsync` 报告进度，任务很短时可能看不见进度条。保存路径和文件夹分别用 `PickSaveFileAsync`、`PickFolderAsync`，同样要处理取消。验证后停用副本。更多能力见[插件总览](../plugins.md)。
