---
title: 快速上手与打包
---

# 快速上手、调试与 ZIP 打包

这篇教程带你从零建立一个可编译、可打包并能直接拖进 MDA 运行的 API 3 插件。

---

## 1. 创建项目并配置共享契约

新建你的插件项目目录（可参考仓库内已有示例 `examples/Mda.HelloPlugin/` 与 `examples/Mda.Api2ShowcasePlugin/`），并在目录中建立插件 `.csproj`（下文以演示项目 `Example.HelloApi3.csproj` 为例，目标框架与宿主一致，当前为 `net10.0`；项目文件名保持与 `mda-plugin.json` 中 `entryAssembly` 同名，或显式设置 `<AssemblyName>Example.HelloApi3</AssemblyName>`），并引用仓库里的 `Mmd.Modern.Plugins.Contracts`。如果你在仓库外部建立独立解决方案开发插件，请把下方 `<ProjectReference>` 的相对路径改为指向本机检出的 `Mmd.Modern.Plugins.Contracts.csproj` 实际路径。

**最重要的一条 `.csproj` 规则**：引用 `Mmd.Modern.Plugins.Contracts` 时必须加上 `Private="false"`（或 `<ExcludeAssets>runtime</ExcludeAssets>`），并且开启 `<GenerateDependencyFile>true</GenerateDependencyFile>`。原因在于宿主和插件必须共享默认加载上下文里的同一份契约类型身份——确保输出目录与宿主共享契约版本。

如果独立项目不想受仓库根目录 NuGet 锁文件检查约束，可以把 `<RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>` 一并加上：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>Example.HelloApi3</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <Version>1.0.0</Version>
    <GenerateDependencyFile>true</GenerateDependencyFile>
    <RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="../../src/Mmd.Modern.Plugins.Contracts/Mmd.Modern.Plugins.Contracts.csproj"
                      Private="false" />
    <None Update="mda-plugin.json"
          CopyToOutputDirectory="PreserveNewest"
          CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

---

## 2. 编写清单文件 `mda-plugin.json`

在项目根目录新建 `mda-plugin.json`（务必保存为 **UTF-8 无 BOM**）。下面是最小可用命令插件的清单，注意 `apiVersion` 必须是 `3`，且必须提供 `capabilities`：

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
  "author": "YourName",
  "description": "Demonstrates a minimal MDA API 3 command plugin.",
  "localizedNames": {
    "zh-CN": "示例工具",
    "en": "Hello API 3",
    "ja": "サンプルツール"
  }
}
```

几点提醒：
- `id` 必须以小写字母开头，只允许小写字母、数字、`.`、`_` 和 `-`。
- 如果你的插件声明了 `providesStyles`，`capabilities` 数组里必须同时写上 `"rendering.styles"`，否则清单校验会直接报错。
- 实际使用时用到的所有能力（比如 `workspace.read`、`editor.ui`）都要提前列进 `capabilities`，否则运行时向 `context.Services` 索取服务会被拒绝。

---

## 3. 实现 `IMdaPlugin` 与扩展点

插件入口类必须是 `public`、非抽象，并且带有一个无参构造函数。核心生命周期只有三个方法：

- `StartAsync(IPluginContext context, CancellationToken ct)`：插件被启用时调用。这里适合读取宿主服务（`context.Services`）、订阅事件以及调用 `context.RegisterExtension(...)` 登记扩展。
- `StopAsync(CancellationToken ct)`：停用或关闭软件时由宿主调用，用来清理事件订阅和释放内部状态。宿主会同步撤回你在 `StartAsync` 登记的所有扩展。
- `DisposeAsync()`：紧接在 `StopAsync` 之后调用，释放托管或非托管资源。

下面是可以直接编译运行的完整示例（对照 `examples/Mda.HelloPlugin`）：

```csharp
using Mmd.Modern.Plugins.Contracts;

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
        // registrationId 同样必须以小写字母开头，只包含 [a-z0-9._-]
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
            zhCn: "显示当前 MDA 版本与选中的模型摘要。",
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

关于日志要留个心眼：永远通过 `context.Log.Write(level, message, exception)` 记录诊断信息，**不要在插件静态字段里长期保存宿主传入的引用或异常对象**，也不要把异常对象直接挂进对外字符串外的大型缓存里，否则会导致 `PluginLoadContext` 在停用插件时无法被 GC 回收。

---

## 4. 发布构建与 ZIP 打包规则

执行发布命令：

```powershell
dotnet publish -c Release -o ./publish-out
```

先检查 `./publish-out` 目录内容：
1. 必须包含 `mda-plugin.json`、入口 `.dll`（例如 `Example.HelloApi3.dll`）、`.deps.json` 以及你自己的第三方依赖。
2. **绝对不能**包含 `Mmd.Modern.Plugins.Contracts.dll`。如果目录里出现了它，回头检查 `.csproj` 是否漏掉了 `Private="false"`。

确认干净后打包成 `.zip`：

- **允许的目录结构**：把 `mda-plugin.json` 和文件直接放在 ZIP 根目录，或者用**唯一一个**顶层文件夹包住全部文件。不要在顶层文件夹外面再混放额外文件（如说明文档）。
- **安全与体积限制**：压缩包内最多 `2048` 个条目；单个文件解压后不超过 `64 MiB`；全部解压总体积不超过 `512 MiB`；`mda-plugin.json` 不超过 `64 KiB`。

### 发布官方三个示例试试手

在仓库根目录运行下面任意一条发布命令，把生成的 `./pub-*` 目录内容压缩成 `.zip`（保留 `mda-plugin.json` 在压缩包根目录或唯一顶层目录内），再拖进 MDA 的“帮助 → 插件”窗口就能导入试用：

```powershell
dotnet publish examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj -c Release -o ./pub-hello
dotnet publish examples/Mda.CustomStylePlugin/Mda.CustomStylePlugin.csproj -c Release -o ./pub-style
dotnet publish examples/Mda.Api2ShowcasePlugin/Mda.Api2ShowcasePlugin.csproj -c Release -o ./pub-showcase
```

---

## 5. 导入、启用与调试循环

1. 打开 MDA 后进入 **帮助 → 插件**，把打好的 `.zip` 拖进窗口（或点“导入插件…”选择）。导入过程校验清单及程序集元数据并解包到个人目录 `Plugins-v3/packages/<plugin-id>/`，此时不会运行任何插件代码。
2. 如果本地已经安装过相同 `id` 的插件，导入会被拒绝，避免误覆盖正在使用的版本。调试迭代时，在插件管理窗口先停用旧插件，删除 `Plugins-v3/packages/<plugin-id>/` 目录再点“重新扫描”或重新导入新包。
3. 勾选或点击“启用”后，`StartAsync` 立即执行；右侧检查面板会显示该插件的说明、能力徽章和命令列表。如果启用失败，下方详情框会显示完整异常摘要，也能到个人目录 `Logs/` 查看详细日志。

### 调试画风或后处理插件的小技巧

如果你写的是渲染插件，不用每次改几行 HLSL 就手工压缩打包。开发期可以先在测试或个人 `Plugins-v3/packages/<plugin-id>/` 目录放置编译输出（需先在编辑器里停用插件再覆盖 DLL，然后点“重新扫描”并启用），或者直接参考 `tests/Mmd.Modern.PluginApi2.E2E.Tests` 里的无头加载与 D3D12 离屏渲染测试写法，把核心验证自动化。
