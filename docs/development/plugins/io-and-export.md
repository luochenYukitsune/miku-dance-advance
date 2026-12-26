---
title: 导入导出与离线渲染
---

# 格式导入导出与离线渲染钩子

先把当前工程的模型名称和标识导出为一个新的 JSON 文件。完成后，你可以按任务选择导入器、逐帧处理器、输出封装器或单帧 PNG 请求服务。

使用公开预发行版 `v0.7.1-dev` 的读者请看 [API 2 插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。以下步骤用于 **Windows x64 主线源码版**。按[构建指南](../build.md)准备 .NET SDK 10.0.102 和 `Mda.App.exe`，再按[插件入门](quickstart.md)建好插件项目。在 `mda-plugin.json` 中写 `"apiVersion": 3`，引用 `Yukiori.Plugins.Contracts` 4.0.0（程序集 4.0.0.0），插件 ZIP 不附带契约 DLL。

主线拒绝插件 API 1、2 和依赖已移除的 Modern V1 专属画风接口的包。引用旧契约 3.0.0.0 的画风插件及其依赖需按 V2 接口重编，即使清单已是 API 3。非画风 API 3 包可保留 3.0.0.0 引用，仍需逐包验证。详见[插件总览](../plugins.md)和[迁移与排错](migration-and-troubleshooting.md)。

**先导出模型清单**

1. 在入门项目的 `capabilities` 中只声明 `io.exporters`，移除入门示例的命令注册。新增 `ModelListExporter.cs`，粘贴下面的类。将第二段代码放到 `StartAsync(IPluginContext context, CancellationToken cancellationToken)` 方法返回之前，入口文件引用 `Yukiori.Plugins.Contracts` 和 `ExamplePlugin`。
2. 按入门页打包，打开 **帮助 → 插件 → 导入插件…** 选择自己的 ZIP。第三方包默认停用。核对来源、能力和依赖，点 **启用**。看到“允许在编辑器中运行？”时，只有确认可信才点 **信任并启用**。依赖插件要分别确认。只声明 `editor.commands` 时默认使用独立工作进程，失败不会自动回退。该进程仍有当前用户权限。本页五种能力都需要进程内运行，清单声明不能代替授权。
3. 打开含模型的工程副本，选 **文件 → 使用插件导出… → 工程模型清单 (.json)**。选一个可写目录，输入未用过的文件名。确认状态栏提示“已通过插件导出”，打开文件，按模型数核对 `ObjectId` 和 `Name`。JSON 数组能保留旧名称里的换行等特殊字符。
4. 看不到子菜单时先查是否有已启用并成功注册的导出器。移动目录或更换包内容后重新核对授权，**停用** 可以撤销授权。取消或写入失败时先核实目标和临时文件，改用新文件名再试。示例用 `FileMode.CreateNew` 创建同目录临时文件，关闭后才尝试无覆盖移动。即使对话框允许覆盖，重名时它也会失败。清理失败可能留下 `.list-*.tmp`，只清理确定属于此次调用的文件。

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Plugins.Contracts;

namespace ExamplePlugin;

public sealed class ModelListExporter : IPluginAssetExporter
{
    public string ExporterId => "example.list";
    public LocalizedText DisplayName => LocalizedText.From("工程模型清单");
    public IReadOnlyList<string> FileExtensions => new[] { ".json" };
    public IReadOnlyList<StyleParameterDescriptor> Options => Array.Empty<StyleParameterDescriptor>();

    public async Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var fullDestination = Path.GetFullPath(request.DestinationPath);
        var tempPath = Path.Combine(Path.GetDirectoryName(fullDestination)!,
            $".list-{Guid.NewGuid():N}.tmp");
        bool tempCreated = false;
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                tempCreated = true;

                var models = request.Snapshot.Scene.Models.Select(m => new { m.ObjectId, m.Name });
                await JsonSerializer.SerializeAsync(stream, models,
                    cancellationToken: cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 同目录唯一临时文件写完后再移入目标路径，禁止覆盖
            File.Move(tempPath, fullDestination, overwrite: false);
            tempCreated = false;
        }
        catch
        {
            // 仅清理本方法自建的临时文件，不触碰任何既有文件
            if (tempCreated)
            {
                try { File.Delete(tempPath); }
                catch (IOException) { /* 保留首个写入异常 */ }
                catch (UnauthorizedAccessException) { /* 保留首个写入异常 */ }
            }
            throw;
        }
    }
}
```

```csharp
context.RegisterExtension(
    PluginCapabilities.IoExporters,
    "example.list",
    new ModelListExporter());
```

**按任务选择入口**

| 能力标识 | 契约接口 | 触发方式 | 典型职责与边界 |
| --- | --- | --- | --- |
| `io.importers` | `IPluginAssetImporter` | **文件 → 使用插件导入…** | 读取外部文件并返回标准资产对象，由宿主转换 |
| `io.exporters` | `IPluginAssetExporter` | **文件 → 使用插件导出…** | 读取工作区只读快照并写出外部文件，无需工作区写权限 |
| `export.frame_processors` | `IPluginExportFrameProcessor` | 输出设置 **离线逐帧处理器** | 按用户选择参与离线逐帧像素处理，不承诺预览调用 |
| `export.sinks` | `IPluginExportSinkProvider` / `IPluginExportSink` | 离线导出输出封装 | 接收逐帧像素并自行封装落盘，不承诺音频流与自动清理 |
| `export.request_png` | `IPluginPngExportService` | 可选进程内服务 | 向宿主请求输出单帧 PNG，此接口不返回路径，默认无审批即拒绝 |

后面的示例各自独立。在同一个项目中只注册要试的扩展，清单增加对应能力后重新打包并批准。各个类放入单独的同名文件，注册语句仍放在 `StartAsync` 中。

## 1. 自定义资产导入器（`io.importers`）

在 **文件 → 使用插件导入…** 中选择已激活的导入器。有 `Options` 时先填选项，再选文件。`ImportAsync` 返回 `ImportedAssetData`，宿主检查返回值及 `SupportedKinds`，再按类型转换。先另存工程副本，尤其要检查选中的角色和时间轴帧。

| 返回类型 | 导入前要确认的内容 |
| --- | --- |
| `ImportedMeshAsset`（`Mesh`） | 顶点、索引、材质和内联纹理，可附骨骼与变形。查看转换诊断，有损转换不合适时取消。 |
| `ImportedMotionAsset`（`Motion`） | 骨骼、表情与 IK 针对角色，相机、灯光和自阴影属于场景。导入可能替换角色动作或场景轨道，先备份。 |
| `ImportedPoseAsset`（`Pose`） | 骨骼姿态与表情权重写入目标模型的当前帧，可能覆盖已有记录。 |
| `ImportedLightPackAsset`（`LightPack`） | 灯、分组和可选灯光设置仅适用于 Modern 工程。 |

含角色轨道的动作和姿态需要可用的目标模型。没有指定目标时宿主会选第一个，指定的标识已失效则报错。导入后核对轨道与模型，若目标不对就撤销并复查，必要时从未修改的副本重开。确认转换后的资源和引用一起保存、重开可用后再分享。

**试一份文本表情姿态**　声明 `io.importers`。准备 UTF-8 文件 `smile.pose`，每行一条 `表情名=权重`，例如 `笑い=0.5`，先把名称换成模型实际存在的表情名。下面的解析器只接受 0 到 1 的有限权重，忽略空行与以 `#` 开头的注释，拒绝重复名称。选择 **纯文本表情姿态 (.pose)**，成功后检查目标帧表情。若格式报错，修正输入副本中提示的行再试。

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Plugins.Contracts;

namespace ExamplePlugin;

public sealed class SimplePoseImporter : IPluginAssetImporter
{
    public string ImporterId => "example.simple_pose";
    public LocalizedText DisplayName => LocalizedText.From("纯文本表情姿态");
    public IReadOnlyList<string> FileExtensions => new[] { ".pose" };
    public ImportedAssetKind SupportedKinds => ImportedAssetKind.Pose;
    public IReadOnlyList<StyleParameterDescriptor> Options => Array.Empty<StyleParameterDescriptor>();

    public async Task<ImportedAssetData> ImportAsync(
        PluginAssetImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.PreferredKind is { } preferred && (preferred & ImportedAssetKind.Pose) == 0)
        {
            throw new NotSupportedException($"当前导入器仅支持姿态资产，不支持：{preferred}");
        }

        var morphs = new List<ImportedMorphPose>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StreamReader(request.SourcePath, new UTF8Encoding(false, true));
        int lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } rawLine)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;

            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int separatorIndex = line.IndexOf('=');
            if (separatorIndex <= 0 || separatorIndex == line.Length - 1)
            {
                throw new FormatException($"第 {lineNumber} 行格式无效，应为 名称=权重。");
            }

            string morphName = line[..separatorIndex].Trim();
            string weightText = line[(separatorIndex + 1)..].Trim();
            if (morphName.Length == 0 ||
                !float.TryParse(weightText, NumberStyles.Float, CultureInfo.InvariantCulture, out float weight) ||
                !float.IsFinite(weight) || weight is < 0 or > 1 || !names.Add(morphName))
            {
                throw new FormatException($"第 {lineNumber} 行的名称重复或权重无效。");
            }

            morphs.Add(new ImportedMorphPose(morphName, weight));
        }

        if (morphs.Count == 0)
            throw new FormatException("没有可导入的表情。");
        string assetName = Path.GetFileNameWithoutExtension(request.SourcePath);
        return new ImportedPoseAsset(assetName, Array.Empty<ImportedBonePose>(), morphs);
    }
}
```

```csharp
context.RegisterExtension(
    PluginCapabilities.IoImporters,
    "example.simple_pose",
    new SimplePoseImporter());
```

## 2. 自定义资产导出器（`io.exporters`）

页首示例只消费 `PluginAssetExportRequest.Snapshot.Scene.Models`，无需另申请工作区写权限。宿主先收集 `Options`，再选目标文件，随后把以下信息传给 `ExportAsync`。

- `DestinationPath` 是目标文件的完整路径。外部写盘由插件负责，工程撤销不会删除已生成文件。
- `Snapshot` 是只读的 `WorkspaceSnapshot`。更多字段见[工程操控、事件与存储](workspace-and-storage.md)。
- `ActorMotion` 按指定模型、快照选中项、第一个模型的顺序寻找标识。没有有效目标时可能为空。`SceneTracks` 只在有工程时采集。快照和轨道分次采集，使用前检查可空值，导出期间避免切换或编辑工程。
- `Options` 是可空的 `StyleMaterialBindingData`。没有选项时使用自己的默认值。

## 3. 离线导出逐帧处理器（`export.frame_processors`）

声明 `export.frame_processors` 并注册下方处理器。在 **输出 → 导出图片…** 的 **离线逐帧处理器** 中勾选 **离线 RGB 反相**。对同一帧分别勾选和取消勾选，各输出到一个新文件。比较颜色，示例只反相 RGB，保留透明度。效果作用于离线输出，不能靠预览判断。处理失败时先取消勾选核对原图，检查尺寸与缓冲区。

宿主在帧读回后、送给封装器前依次调用选中的处理器。`Order` 较小者先执行，同值按传入顺序。界面明确不选时传空列表。程序接入时省略处理器筛选与传空列表含义不同，省略筛选可能运行所有已注册处理器。

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Plugins.Contracts;

namespace ExamplePlugin;

public sealed class InvertRgbFrameProcessor : IPluginExportFrameProcessor
{
    public string ProcessorId => "example.invert_rgb";
    public LocalizedText DisplayName => LocalizedText.From("离线 RGB 反相");
    public int Order => 100;
    public IReadOnlyList<StyleParameterDescriptor> Parameters => Array.Empty<StyleParameterDescriptor>();

    public ValueTask ProcessFrameAsync(
        ExportFrameProcessorContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        int stride = checked(context.Width * 4);
        Span<byte> pixels = context.RgbaPixels.Span[..checked(stride * context.Height)];
        for (int row = 0; row < pixels.Length; row += stride)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = row; i < row + stride; i += 4)
            {
                pixels[i] = (byte)(255 - pixels[i]);
                pixels[i + 1] = (byte)(255 - pixels[i + 1]);
                pixels[i + 2] = (byte)(255 - pixels[i + 2]);
            }
        }
        return ValueTask.CompletedTask;
    }
}
```

```csharp
context.RegisterExtension(
    PluginCapabilities.ExportFrameProcessors,
    "example.invert_rgb",
    new InvertRgbFrameProcessor());
```

### 可用的像素与精确场景元数据

`ExportFrameProcessorContext` 中的 `Memory<byte> RgbaPixels` 可就地修改。按 `Width × Height × 4` 字节处理从上到下紧密排列的 RGBA8 像素，颜色为 sRGB，透明度未预乘。返回前完成操作，需要稍后使用时复制到自己的缓冲区。不要让后台任务继续读写宿主内存。

- `FrameIndex`、`TotalFrames` 是 `long`。用 `PresentationTimeNumerator / PresentationTimeDenominator` 表示呈现时间，`SampledSourceFrameNumerator / SampledSourceFrameDenominator` 表示采样源帧。保留 `BigInteger` 分子和分母，避免整数相除截断或累加浮点误差。
- `Camera`、`MainLight`、`SelfShadow`、`NativeLights` 描述当前帧。`Models` 中的 `ExportModelPoseMetadata` 包括 `ObjectId`、`Name`、`Role`、`BoneWorldMatrices` 与 `MorphWeights`，读取前检查所需键是否存在。
- `Parameters` 可为空。需要旁路文件时，按 `OutputDirectory` 和帧序号组织新文件，取消时自行处理残件。

## 4. 自定义离线输出封装器（`export.sinks`）

若只要调色，沿用内置 PNG、图片序列或视频输出即可。要自己决定文件结构，声明 `export.sinks`，注册 `IPluginExportSinkProvider`。下面把每帧的序号与呈现时间分数写成索引，便于核对采样，文件不含图像或音频。

在 **输出 → 导出视频…** 中找到 **自定义输出封装器**，将 **输出封装器** 设为 **离线帧时间戳索引 (.fidx)**，指定新的 `.fidx` 路径和短帧段。完成后按行检查序号和时间分数。若只有内置输出，检查注册和授权。自定义封装器取代内置封装，`SupportsAudio`、`HasAudio` 等元数据不提供音频流。

```csharp
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Plugins.Contracts;

namespace ExamplePlugin;

public sealed class FrameIndexSinkProvider : IPluginExportSinkProvider
{
    public ExportSinkMetadata Metadata { get; } = new(
        SinkId: "example.frame_index",
        DisplayName: LocalizedText.From("离线帧时间戳索引"),
        FileExtension: ".fidx",
        FileTypeDescription: LocalizedText.From("帧时间戳索引"),
        SupportsAudio: false);

    public IPluginExportSink CreateSink(ExportSinkCreateContext context) => new FrameIndexSink();
}

public sealed class FrameIndexSink : IPluginExportSink
{
    private string? target;
    private string? temp;
    private FileStream? stream;

    public Task BeginAsync(ExportSinkBeginContext context, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (target is not null) throw new InvalidOperationException("不能重复初始化。");
        target = Path.GetFullPath(context.DestinationPath);
        var path = Path.Combine(Path.GetDirectoryName(target)!, $".index-{Guid.NewGuid():N}.tmp");
        stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        temp = path;
        return Task.CompletedTask;
    }

    public async Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken token = default)
    {
        var file = stream ?? throw new InvalidOperationException("封装器尚未就绪。");
        string line = FormattableString.Invariant(
            $"{frame.FrameIndex}\t{frame.PresentationTimeNumerator}/{frame.PresentationTimeDenominator}\n");
        await file.WriteAsync(Encoding.UTF8.GetBytes(line), token);
    }

    public async Task CompleteAsync(CancellationToken token = default)
    {
        if (target is null || temp is null || stream is null)
            throw new InvalidOperationException("封装器尚未就绪。");
        await CloseAsync();
        token.ThrowIfCancellationRequested();
        File.Move(temp, target, overwrite: false);
        temp = null;
    }

    public Task AbortAsync(Exception? error, CancellationToken token = default)
        => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        try { await CloseAsync(); }
        finally
        {
            if (temp is not null)
            {
                File.Delete(temp);
                temp = null;
            }
        }
    }

    private async ValueTask CloseAsync()
    {
        var file = stream;
        stream = null;
        if (file is not null) await file.DisposeAsync();
    }
}
```

```csharp
context.RegisterExtension(
    PluginCapabilities.ExportSinks,
    "example.frame_index",
    new FrameIndexSinkProvider());
```

`Metadata` 声明标识、名称、后缀和可选参数。`CreateSink` 为每次导出创建实例。`BeginAsync` 接收路径、分辨率、帧率分数与总帧数。`WriteFrameAsync` 的 `ReadOnlyMemory<byte> RgbaPixels` 只在该次调用期间有效。成功时 `CompleteAsync` 关闭文件后发布，失败或取消时宿主尝试 `AbortAsync`，最后释放实例。清理也可能失败。遇到错误先核实目标与 `.index-*.tmp`，保留原件，不要假定宿主自动回滚。

## 5. 请求宿主输出一帧 PNG

想让宿主代为生成一张 PNG 时，单独声明 `export.request_png`。在 `StartAsync` 用 `context.Services.TryGetService<IPluginPngExportService>(out var service)` 查询服务。返回 `false` 就提示不可用。成功时把实例交给稍后执行的命令，命令还要声明 `editor.commands`。不能从 `PluginCommandContext` 查服务。插件未激活时请求也会被拒绝。

在命令中用 `await service.RequestAsync(requestId, frame, token)` 请求一帧。`requestId` 是本次操作保存的非空 `Guid`，`frame` 为 `uint`。接口只返回 `PluginPngResult`，插件不能通过它提供或取得输出路径，也不能指定编码程序。进程内插件仍具备当前用户权限。

**宿主接入条件**　宿主开发者需要在 `HostCommandIpcService.CreateForWorkspace` 的选项中接入 `ApprovePluginPngAsync` 并启动服务。默认没有审批就拒绝，不会因为插件已启用而自动出图。审批方应逐次核对插件标识、包摘要、文档、修订、请求号和帧，向用户确认完整 PNG 路径与尺寸。拒绝时返回 `null`，同意时返回 `PluginPngApproval`，只有明确同意覆盖时才设置 `AllowOverwrite`。宿主复核当前目标，依次走 `export.validate` 与 `export.run`。

| 返回或异常 | 如何处理 |
| --- | --- |
| `Denied` | 未接入、未批准、目标已变化或校验未通过等。核对服务和目标，尊重拒绝。 |
| `Published` | 由宿主核对实际文件。一次新发布产生导出事件，不增加工程修订或撤销步。 |
| `Replayed` | 已命中有效回执，没有再次出图。重试仍须批准，保留同一请求号、包、文档、修订、帧、路径、尺寸与覆盖选项。 |
| `Failed`、取消或异常 | 先让宿主核对回执和实际文件，不要把失联当作未写入。回执并非永久保存，切勿换号盲重试。明确的新操作才用新号。 |

**源码复核**　在源码仓库根目录打开 PowerShell，先按[构建指南](../build.md)完成锁定还原并以 Release 构建同版 `tests/Mda.Integration.Tests`。第一条筛选资产交换与导出适配器，第二条筛选 PNG 审批和重放。

```powershell
dotnet test tests/Mda.Integration.Tests -c Release --no-build --no-restore --filter "Category!=Gpu&(FullyQualifiedName~PluginInterchange_|FullyQualifiedName~PluginExportAdapters_)"
dotnet test tests/Mda.Integration.Tests -c Release --no-build --no-restore --filter "Category!=Gpu&FullyQualifiedName~HostCommandIpcEndToEndTests.PluginPng_"
```

逐条确认匹配数大于零，检查失败与跳过。没有匹配时核对测试名称、当前目录及构建产物。适配器测试不能代替实际出片，仍需核对你自己的插件输出。
