---
title: 导入导出与离线渲染
---

# 格式导入导出与离线渲染钩子

Domain 4 提供可选的单帧 PNG 请求服务，并开放四类与资产流通和出片相关的扩展点：`io.importers`、`io.exporters`、`export.frame_processors` 与 `export.sinks`。

---

## 1. 自定义资产导入器（`io.importers`）

实现 `IPluginAssetImporter` 可以把外部文件解析成 MDA 认识的中立数据包：

- `ImportedAssetKind` 支持四种资产类型：`Mesh`（`ImportedMeshAsset`）、`Motion`（`ImportedMotionAsset`）、`Pose`（`ImportedPoseAsset`）和 `LightPack`（`ImportedLightPackAsset`）。
- 可以在 `Options` 中声明 `StyleParameterDescriptor` 列表，导入前自动向用户询问配置。
- 宿主拿到你返回的纯数据 DTO 后，会通过可撤销事务把模型、关键帧、姿势或原生灯光写入当前工程。**写入完成后，工程里存的是标准 MDA 资产，别人不用装你的导入插件也能照常打开、编辑和渲染**。

```csharp
public sealed class SimpleLightPackImporter : IPluginAssetImporter
{
    public string ImporterId => "example.lightpack-json";
    public LocalizedText DisplayName { get; } = LocalizedText.From("JSON 灯光包 (*.mdalights.json)");
    public IReadOnlyList<string> FileExtensions { get; } = [".mdalights.json"];
    public ImportedAssetKind SupportedKinds => ImportedAssetKind.LightPack;

    public async Task<ImportedAssetData> ImportAsync(
        PluginAssetImportRequest request,
        CancellationToken cancellationToken = default)
    {
        string text = await File.ReadAllTextAsync(request.SourcePath, cancellationToken);
        // 解析自定义文本/二进制后返回标准 ImportedLightPackAsset
        return new ImportedLightPackAsset(
            Name: Path.GetFileNameWithoutExtension(request.SourcePath),
            Lights:
            [
                new NativeLightSnapshot(
                    Id: Guid.NewGuid(),
                    Name: "Imported Key",
                    Kind: NativeLightKind.Directional,
                    Position: new Vector3(1f, 3f, -2f),
                    Rotation: Quaternion.Identity,
                    Color: new Vector3(1f, 0.96f, 0.9f),
                    Intensity: 1.2f)
            ],
            Groups: []);
    }
}
```

---

## 2. 自定义资产导出器（`io.exporters`）

实现 `IPluginAssetExporter` 可以把工程数据转存为其他工具或脚本使用的格式。调用 `ExportAsync(PluginAssetExportRequest request, CancellationToken ct)` 时，宿主传入：
- `DestinationPath`：目标输出路径；
- `Snapshot`：完整的只读 `WorkspaceSnapshot`；
- `ActorMotion` / `SceneTracks`：按需带上的选中角色动作轨道或场景轨道；
- `Options`：用户在导出选项表单中填写的参数（`StyleMaterialBindingData`）。

因为只消费只读快照，导出器不需要申请写入工作区的权限。

---

## 3. 离线导出逐帧处理器（`export.frame_processors`）

导出图片、图片序列或视频时，每一帧从 GPU 读回之后、送入 PNG 或 FFmpeg 封装器之前，宿主会按 `Order` 从小到大的顺序依次调用注册的 `IPluginExportFrameProcessor`。

### 可用的像素与精确场景元数据

`ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken ct)` 拿到的信息比实时预览丰富得多：

- **可就地修改的像素缓冲**：`Memory<byte> RgbaPixels`（从上到下排列的 RGBA8 sRGB Straight-Alpha 数据，`Width * Height * 4` 字节）。你可以直接叠加 CPU 水印、滤镜或读取像素统计直方图。
- **精确有理数时间**：`FrameIndex`、`TotalFrames`、以及用 `BigInteger` 分子/分母表达的 `PresentationTimeNumerator / Denominator` 和 `SampledSourceFrameNumerator / Denominator`，在 24/60/120 fps 导出时不会产生浮点累计误差。
- **完整场景与求值后骨骼状态**：
  - `Camera`（`CameraSnapshot`）、`MainLight`（`LightSnapshot`）、`SelfShadow`（`SelfShadowSnapshot`）和全部 `NativeLights`；
  - `Models`（`IReadOnlyList<ExportModelPoseMetadata>`）：包含每个模型在本帧按工程保存的求解器完成动作与物理求值后的每根骨骼世界矩阵 `BoneWorldMatrices` 和表情权重 `MorphWeights`，以及写入目标目录 `OutputDirectory`。

```csharp
public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken ct)
{
    ct.ThrowIfCancellationRequested();

    // 既可以做旁路元数据导出（例如按 FrameIndex 写出骨骼/相机 JSON），
    // 也可以就地微调 context.RgbaPixels.Span 里的像素值。
    Span<byte> pixels = context.RgbaPixels.Span;
    // ...
    return ValueTask.CompletedTask;
}
```

如果逐帧处理器要写旁路文件（如逐帧相机轨迹 CSV/JSON），注意利用 `context.OutputDirectory` 和 `context.FrameIndex` 组织输出文件，并做好 `ExportFrameProcessorContext` 并发访问或顺序写入控制。

---

## 4. 自定义离线输出封装器（`export.sinks`）

除了内置的 PNG、PNG 序列和 FFmpeg（MP4/AVI）之外，声明 `"export.sinks"` 并注册 `IPluginExportSinkProvider`，就能向导出协调器 `ExportCoordinator` 新增输出格式封装器。

- **`ExportSinkMetadata`**：声明 `SinkId`、显示名称 `DisplayName`、文件后缀 `FileExtension`（如 `".rawseq"`）、是否支持接收音频标志 `SupportsAudio` 以及可配置选项。
- **`IPluginExportSink` 生命周期**：
  1. `BeginAsync(ExportSinkBeginContext context, ct)`：收到最终分辨率、帧率分子分母、总帧数 `TotalFrames` 以及音轨采样参数，建议先写入临时暂存文件（`.partial`）；
  2. `WriteFrameAsync(ExportSinkFrame frame, ct)`：逐帧接收只读 `ReadOnlyMemory<byte> RgbaPixels` 与有理数时间戳，写入输出流；
  3. `CompleteAsync(ct)`：验证已写入帧数并刷盘关闭，原子重命名发布到目标路径；
  4. `AbortAsync(Exception? error, ct)` 与 `DisposeAsync()`：导出中途取消或报错时，务必删除未完成的临时文件并释放文件句柄和编码器进程。

不要把 `ExportSinkFrame.RgbaPixels` 的底层内存切片缓存到方法返回之后再读取——宿主会复用像素缓冲区，需要在 `WriteFrameAsync` 返回前完成消费或拷贝。

## 5. 请求宿主输出一帧 PNG

在 API 3 清单中单独声明 `export.request_png`。进程内插件通过 `context.Services.TryGetService<IPluginPngExportService>(out var service)` 查找服务。旧宿主可能不支持此权限，未声明的插件即使可读工作区、导出资产或处理帧，也拿不到该服务。工作进程没有这项宿主服务。

宿主须在 `HostCommandIpcService.CreateForWorkspace` 的选项中提供 `ApprovePluginPngAsync` 并启动服务。默认拒绝。每次调用 `await service.RequestAsync(requestId, frame, token)` 时，宿主核对插件标识、包摘要、文档、修订和帧，向用户展示所选目标及尺寸。取消时返回 null，批准时返回 `PluginPngApproval`。仅在用户明确同意覆盖该目标时设置 `AllowOverwrite`。插件拿不到路径，不能指定程序或编码器。

宿主按原工程和修订依次调用 `export.validate` 和 `export.run`。同一请求重试沿用非空 GUID 和原参数，仍须授权。回执有效期内成功重放返回 `Replayed`，不会再出图。新操作使用新 GUID。发布产生一次导出事件，不更改工程修订或撤销历史。该机制约束宿主代办的导出，进程内插件仍有当前用户的进程权限。
