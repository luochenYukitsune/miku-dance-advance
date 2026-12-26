---
title: 快速上手与打包
---

# 快速上手、调试与 ZIP 打包

先用仓库里的 Hello 插件查看宿主版本。无需加载模型。跑通后，再用三个文件写自己的命令插件，再到[命令与菜单](ui-and-menus.md)把它挂到菜单。

**先认版本。** 如果你安装了预发行版 **v0.7.1-dev**（`Mmd.Modern.App.exe`），请看[该版 API 2 手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。下文面向 Windows x64 的**主线源码版** `Mda.App.exe`。按[构建指南](../build.md)准备 .NET SDK 10.0.102（允许 latestPatch）、项目依赖和同版宿主。契约随源码构建，下面无需另找 SDK 下载包。

## 先跑一次插件信息

在仓库根目录打开 PowerShell。以下命令按仓库锁文件还原 Hello，发布到临时目录下的新文件夹，只将清单、入口 DLL 和依赖说明打进 ZIP。最后一行是包路径。保留 ZIP 以便回退。

```powershell
$name = 'Mda.HelloPlugin'
$project = "examples/$name/$name.csproj"
$properties = @()
dotnet restore $project --locked-mode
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

1. 确认看到三个文件和新的 ZIP 路径。若还原报错，先用 `dotnet --version` 核对根目录选用的 SDK 和[构建前提](../build.md)，保留锁文件。若提示私有契约副本，检查下面的引用设置。修好后整段重跑，输出会换一个目录。
2. 在主线编辑器打开 **插件 → 管理插件…**，也可以走 **帮助 → 插件**。点 **导入插件…** 选择这个 ZIP，或把它拖进插件窗口。导入会检查包并解压，插件代码还没有运行。
3. 选 **示例插件**，核对来源和能力，再点 **启用**。在 **所选插件的命令** 里选 **插件信息**，点 **运行**。看到 `MDA 宿主版本` 和 `插件接口版本：3` 就走通了。点 **停用**，该命令应从列表撤下。已有相同 ID 时按第 5 节处理。

这个用户插件只申请 `editor.commands`，默认在独立进程里运行。它仍有当前用户的文件和网络权限。只启用你信任的代码。加入菜单、面板或宿主交互能力后，启用流程会改变，见[菜单示例](ui-and-menus.md)。

## 1. 创建项目并配置共享契约

在仓库外新建空目录 `HelloApi3`。接下来把项目文件、清单和 C# 文件并排放在里面。先保存 `Example.HelloApi3.csproj`。第 4 节会传入同版宿主目录中 `Yukiori.Plugins.Contracts.dll` 的完整路径。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>Example.HelloApi3</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <Version>1.0.0</Version>
    <GenerateDependencyFile>true</GenerateDependencyFile>
  </PropertyGroup>

  <ItemGroup>
    <Reference Include="Yukiori.Plugins.Contracts">
      <HintPath>$(ContractsPath)</HintPath>
      <Private>false</Private>
    </Reference>
    <None Update="mda-plugin.json"
          CopyToOutputDirectory="PreserveNewest"
          CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

`Private=false` 让插件使用宿主提供的契约类型，不随包再带一份 DLL。`GenerateDependencyFile` 生成建议随附的 `.deps.json`。最后的复制设置保证发布时带上清单。

若对照[仓库中的 Hello 项目](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj)，它在 `examples/Mda.HelloPlugin/`，从那里向上两级才是仓库根，所以用下面的项目引用替代整个 `Reference`。仓外示例保持上面的写法。

```xml
<ProjectReference Include="../../src/Yukiori.Plugins.Contracts/Yukiori.Plugins.Contracts.csproj"
                  Private="false" />
```

## 2. 编写清单文件 `mda-plugin.json`

用 UTF-8 无 BOM 保存下列文件。入口程序集名与项目里的 `AssemblyName` 对齐，入口类型写完整命名空间和类名。

```json
{
  "schemaVersion": 1,
  "id": "example.hello-api3",
  "name": "示例工具",
  "version": "1.0.0",
  "entryAssembly": "Example.HelloApi3.dll",
  "entryType": "Example.HelloApi3.HelloApi3Plugin",
  "apiVersion": 3,
  "minimumHostVersion": "0.1.0",
  "dependencies": [],
  "capabilities": [
    "editor.commands"
  ],
  "author": "Example",
  "description": "Demonstrates a minimal MDA API 3 command plugin.",
  "localizedNames": {
    "zh-CN": "示例工具",
    "en": "Hello API 3",
    "ja": "サンプルツール"
  }
}
```

- 插件 ID 长 1 至 128 个字符，首字符是小写英文字母，其余可用小写英文字母、数字、点、下划线和短横线。请为自己的包换一个独立 ID。
- 主线使用清单格式 **1**、插件 API **3**、共享契约 **4.0.0**。保留 `apiVersion: 3`。API 1、2 插件会被拒绝。非画风 API 3 插件对共享契约的旧引用 `3.0.0.0` 有版本例外，仍需通过其他检查，不能推断所有第三方包都能用。
- 只声明实际需要的能力。选择摘要不授予工作区访问权。读取工程快照需 `workspace.read`。若以后使用 `storage.project`，单次调用绑定文档，多次调用之间可能切档，`EditAsync` 也不保证存储操作一起回滚。详见[工作区与存储](workspace-and-storage.md)。

## 3. 实现 `IMdaPlugin` 与扩展点

保存为 `HelloApi3Plugin.cs`。入口类公开、非抽象，有公开无参构造函数。在 `StartAsync` 注册扩展。这里的命令 ID 为 `inspect-host`，中文界面显示 **查看宿主信息**。

```csharp
using Yukiori.Plugins.Contracts;

namespace Example.HelloApi3;

public sealed class HelloApi3Plugin : IMdaPlugin
{
    private InspectCommand? _command;

    public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_command is not null)
            throw new InvalidOperationException("Plugin is already started.");

        var command = new InspectCommand(context.Host, context.Log);
        context.RegisterExtension(PluginCapabilities.EditorCommands, "inspect-host", command);
        _command = command;

        context.Log.Write(PluginLogLevel.Info, $"Plugin {context.PluginId} started.");
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        _command = null;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _command = null;
        return ValueTask.CompletedTask;
    }

    private sealed class InspectCommand(PluginHostInfo host, IPluginLog log) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From(
            "Inspect Host",
            zhCn: "查看宿主信息",
            en: "Inspect Host",
            ja: "ホスト情報を表示");

        public LocalizedText? Description { get; } = LocalizedText.From(
            "Show MDA version and current selection.",
            zhCn: "显示当前 MDA 版本与选中对象摘要。",
            en: "Show MDA version and current selection.",
            ja: "MDA バージョンと現在の選択状態を表示します。");

        public ValueTask<PluginCommandResult> ExecuteAsync(
            PluginCommandContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string selected = context.Selection.SelectedObjectName ?? "无";
            log.Write(PluginLogLevel.Debug, $"Command executed under language={context.Language}");

            return ValueTask.FromResult(new PluginCommandResult(
                $"宿主 {host.ApplicationVersion} (API {host.ApiVersion})，当前帧 {context.Selection.CurrentFrame}，选中对象：{selected}"));
        }
    }
}
```

停用时，宿主撤回扩展。用 `StopAsync` 停止任务、解除订阅，用 `DisposeAsync` 释放资源。不要在静态字段里留住宿主对象或异常，否则可能阻碍卸载。

## 4. 发布构建与 ZIP 打包规则

在仓外 `HelloApi3` 目录打开 PowerShell。确认 `dotnet --version` 仍选用匹配的 SDK。运行下面整段，提示时粘贴同版 **契约 DLL 的绝对路径**，不加引号。这个新项目没有仓库锁文件，首次还原和发布都传入同一路径。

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

核对 `Example.HelloApi3.dll`、`Example.HelloApi3.deps.json` 和 `mda-plugin.json`。还原成功后，发布仍可能报 `CS0246`，提示找不到 `Yukiori` 或 `IMdaPlugin`。检查两条命令是否都传了 `ContractsPath`，路径是否指向 4.0.0 的契约 DLL，再从头执行这一段。

- 以上三件适用于这里的两个小示例。其他插件还需带齐自己的依赖和资源。建议附上 `.deps.json`，宿主不会仅凭缺少该文件判定所有包无效。
- 将清单放在 ZIP 根目录，或把所有内容放在唯一顶层目录下，外面不要夹带其他文件。最多 2048 项，单项解压后不超过 64 MiB，合计不超过 512 MiB，清单不超过 64 KiB。

### 发布官方三个示例试试手

先用开头的命令发布 Hello。要看画风或多能力示例，在**仓库根目录**将第一行的 `Mda.HelloPlugin` 分别换成下表的项目名，每次完整重跑首段。先核对各自的清单和发布目录，再决定是否启用。这两个示例都需要进程内授权。

| 项目名 | 预期入口 DLL | 用途 |
|---|---|---|
| `Mda.HelloPlugin` | `Mda.HelloPlugin.dll` | 只读宿主版本 |
| `Mda.CustomStylePlugin` | `Mda.CustomStylePlugin.dll` | 水墨赛璐璐示例，着色器作为资源嵌入 |
| `Mda.ShowcasePlugin` | `Mda.ShowcasePlugin.dll` | API 3 全域能力展示，勿照搬整份权限清单 |

## 5. 导入、启用与调试循环

按开头的操作导入 `Example.HelloApi3.zip`。选 **示例工具 → 启用**，运行 **查看宿主信息**，应看到版本、API 3、当前帧和选中对象，无选中对象时显示“无”。

- **导入失败**时先读窗口反馈，核对清单层级、版本、入口名称和依赖。同 ID 包不会直接覆盖。保留失败包，以便和上一次可用包比较。
- **需要换包**时先停用，再点 **打开目录** 找到安装位置，备份旧包并关闭宿主。将个人数据目录下 `Plugins-v3/packages/<插件 ID>/` 的旧包整体移到扫描范围外。重启后导入新 ZIP，核对来源再启用。要回退，同样移出新包，重导旧 ZIP。**重新扫描**会保留未变的活动插件。要替换某个正在运行的包，先停用该包和依赖它的插件。
- **看到“允许在编辑器中运行？”** 时，核对包和全部依赖，只有信任它们才点 **信任并启用**。拒绝后插件保持未启用。批准与安装位置、包内容、插件 ID、执行方式和 API 有关。换包后不能沿用旧包的批准。

### 调试画风或后处理插件的小技巧

清单的 `providesStyles` 非空时要声明 `rendering.styles`。旧 Modern V1 画风会在加载前被拒绝。将画风实现迁到 `IModernV2RenderingStyleDefinition`，核对依赖，用契约 4 重新编译。先排除包与入口错误，再单独验证渲染效果。命令能运行不代表画风可用。参见[迁移与排错](migration-and-troubleshooting.md)、[插件总览](../plugins.md)。
