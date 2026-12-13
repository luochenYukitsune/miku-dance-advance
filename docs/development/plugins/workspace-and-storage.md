---
title: 工程操控、事件与存储
---

# 工程操控、事件总线与持久化

这一篇覆盖插件和编辑器核心数据打交道的三项基础能力：读写工程与场景（Domain 1）、订阅编辑器事件（Domain 5），以及保存全局配置和工程扩展数据（Domain 5）。

---

## 1. 读取工程与场景：不可变快照

在清单中声明 `"workspace.read"` 后，就可以在 `StartAsync(IPluginContext context, ...)` 里通过 `context.Services.GetService<IWorkspaceService>()` 获取工作区服务（并在插件或命令里保存下来，不要在 `ExecuteAsync` 的 `PluginCommandContext` 上访问 `Services` 或 `Log`）。

读取端提供三个异步方法，返回全部都是线程安全的不可变 `record` 快照，拿出来后可以在任何后台线程安全遍历，不用担心播放或用户操作时集合被改乱：

- `Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken ct = default)`：返回当前工程总览，包括 `DocumentId`、`ProjectPath`、`EngineMode`、完整 `SceneSnapshot`（模型列表、相机、主光、自阴影、现代多光源与灯光分组、画风全局与覆写状态、后处理栈、天空环境）、`ProjectSettingsSnapshot`、`SelectionSnapshot` 和 `PlaybackSnapshot`。
- `Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken ct = default)`：按需读取指定模型的全部骨骼、表情与 IK 关键帧（包括可选的 64 字节 VMD 插值曲线）。因为动作轨道数据通常比较大，主快照里不直接带它们，需要分析或导出动作时单独调用。
- `Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken ct = default)`：按需读取场景级的相机、主光和自阴影关键帧轨道。

```csharp
// 在 StartAsync 中通过 IPluginContext 解析并传入命令或面板实例：
// var workspace = pluginContext.Services.GetService<IWorkspaceService>();
// var log = pluginContext.Log;
WorkspaceSnapshot snap = await workspace.GetSnapshotAsync(ct);

if (!snap.HasProject)
    return new PluginCommandResult("当前还没有打开工程。");

foreach (ModelSnapshot model in snap.Scene.Models)
{
    // 只读遍历骨骼、材质、当前姿态草稿与关键帧数量
    int totalBoneKeys = model.Bones.Sum(b => b.KeyframeCount);
    log.Write(PluginLogLevel.Info, $"{model.Name}: 材质 {model.Materials.Count}，骨骼关键帧 {totalBoneKeys}");
}
```

---

## 2. 修改工程与场景：单步原子撤销事务

修改工程必须统一走 `IWorkspaceService.EditAsync`：

```csharp
Task<WorkspaceEditResult> EditAsync(
    string undoDescription,
    Func<IWorkspaceTransaction, ValueTask> action,
    CancellationToken cancellationToken = default);
```

这套事务机制帮插件兜住了三个最容易出错的地方：

1. **自动切换回 UI 线程**：无论你在事件回调、后台线程还是按钮响应里调用 `EditAsync`，宿主都会自动把委托调度到 UI 线程安全执行。
2. **严格粒度门控**：事务对象 `IWorkspaceTransaction` 上的每个方法都有独立权限要求。如果在未声明相应 capability 时调用，方法会抛出 `UnauthorizedAccessException`。
3. **原子提交与一步撤销**：事务回调里只要有任意一步抛异常，整次改动会全部回滚，工程和撤销栈都保持原样；执行成功后，用户在编辑器里按一次 `Ctrl+Z` 就能完整撤回你这次在事务里做的全部修改（菜单会显示你传入的 `undoDescription`）。

### 6 项工作区写入权限对照

| 声明的能力 | 允许在事务中执行的操作 |
|---|---|
| `workspace.read` | 读取事务内的实时快照 `tx.Snapshot`（改完模型后能立刻读到最新状态） |
| `workspace.scene` | `AddModelAsync`、`RemoveModel`、`SetModelTransform`、`RenameModel`、`SetModelPurpose`、`SetModelVisibility` |
| `workspace.materials` | `SetDefaultStyle`、`SetModelStyleOverride`、`SetGuessMaterialRoles`、`SetStyleGlobalParameters`、`SetMaterialRole`、`SetMaterialBindings`、`SetMaterialTreatment`、`SetPostProcessStack` |
| `workspace.animation` | `SetModelAnimationFlags`（IK/表情/物理开关）、骨骼/表情姿态草稿（`SetBonePoseDraft`、`SetMorphPoseDraft` 及对应 Clear）、批量登记或删除骨骼/表情/IK 关键帧、`SetCameraPose`、`SetMainLightPose`、`SetSelfShadowPose`；以及事务外的 `workspace.SeekAsync(frame, runPhysicsPreRoll)` |
| `workspace.lighting` | 添加/修改/删除现代原生灯光与灯光分组、`AssignLightsToGroup`、`SetLightingSettings`（环境光强与曝光）、`SetSkyEnvironment` |
| `workspace.settings` | `UpdateProjectSettings`（分辨率、帧率、物理后端、重力、描边/阴影总开关、背景色）、`SetSelection`（切换当前选中模型、骨骼、材质、灯光或右侧检查器页签） |

`ProjectSettingsSnapshot.PhysicsBackend` 返回工程菜单中的选择。`WorkspacePhysicsBackend.HostDefault`（0）表示继承工程保存的默认值。新工程继承 `BepuMmd`（3），从旧格式迁入且原先使用默认物理的工程继承 `Bullet`（1）。`Bepu`（2）指旧版刚体后端。只改重力或共享世界时，可在 `UpdateProjectSettings` 的参数中省略 `PhysicsBackend`，保留用户原有选择。

Modern 插件通过 `AddModelAsync` 导入角色时，宿主会检查 `workspace.lighting`。同时具有场景和灯光权限且工程有可用灯位时，宿主会为角色创建专属补光，并在事务提交后发布 `LightingChangedEvent`。仅具有 `workspace.scene` 的插件可以导入角色。

`RemoveModel` 的场景权限包含一项级联清理：删除角色时，宿主会同时移除导入时为该角色生成、且仍只照该角色的专属补光，释放灯位并发布灯光变更事件。这条规则同时适用于场景里还有其他模型和删除最后一个模型。若在同一事务内接着导入其他模型，原角色的专属补光也已清理。手工灯及已改为照亮其他对象的灯不属于这项级联清理。插件直接增删或编辑任何灯仍须声明 `workspace.lighting`。

### 事务写法示例：新增三点布光并保留物理状态

如果一个事务只改动了现代多光源或天空配置（即不涉及模型结构与画风外的几何变更），宿主底层会自动走灯光热更新路径，**不会重新构建刚柔体物理世界**，实时预览不会突然卡顿或重置头发飘动。

```csharp
var result = await workspace.EditAsync(
    "添加辅助轮廓光",
    tx =>
    {
        var groupId = tx.AddLightGroup("插件辅助灯光", enabled: true, intensity: 1.0f);
        tx.AddNativeLight(new NativeLightSnapshot(
            Id: Guid.NewGuid(),
            Name: "Rim Fill",
            Kind: NativeLightKind.Spot,
            Position: new Vector3(-2.5f, 3.0f, 3.5f),
            Rotation: Quaternion.Identity,
            Color: new Vector3(0.85f, 0.92f, 1.0f),
            Intensity: 1.4f,
            Range: 12f,
            GroupId: groupId));
        return ValueTask.CompletedTask;
    },
    ct);

if (!result.Succeeded)
    context.Log.Write(PluginLogLevel.Warning, $"事务失败：{result.ErrorMessage}");
```

关于姿态草稿与关键帧的区别也要分清：`SetBonePoseDraft` / `SetMorphPoseDraft` 修改的是“未登记的当前帧预览姿态”，就像用户在视口里临时掰了一下手臂还没按 Enter；而 `RegisterBoneKeyframes` / `RegisterMorphKeyframes` 则是把动作直接写入时间轴持久化轨道。

---

## 3. 事件总线（`IPluginEventBus`）

声明 `"editor.events"` 后，可以通过 `context.Services.GetService<IPluginEventBus>()` 订阅编辑器内发生的 11 类事件：

| 事件类型 | 触发时机与携带核心字段 |
|---|---|
| `ProjectOpenedEvent` | 新建或打开工程后（`DocumentId`、`ProjectPath`、`EngineMode`） |
| `ProjectSavedEvent` | 工程保存完成后（`DocumentId`、`ProjectPath`、`EngineMode`） |
| `ProjectClosedEvent` | 工程关闭时（`DocumentId`） |
| `SceneChangedEvent` | 场景对象、设置或综合变更（`ChangeKind`、可选 `ObjectId`） |
| `MaterialChangedEvent` | 画风或材质调整后（`ObjectId`、可选 `MaterialIndex` / `StyleId`） |
| `LightingChangedEvent` | 灯光、分组或环境光照变更后（可选 `LightId` / `GroupId`） |
| `AnimationChangedEvent` | 关键帧或姿态草稿变更后（可选 `ObjectId`、`ChangeKind`） |
| `SelectionChangedEvent` | 当前选中模型/骨骼/材质/灯光变化后（`WorkspaceSelectionSummary`） |
| `PlaybackStateChangedEvent` | 播放或暂停状态切换（`IsPlaying`、`CurrentFrame`） |
| `FrameChangedEvent` | 播放或跳转帧号变化（`CurrentFrame`、`DurationFrames`、`IsPlaying`） |
| `ExportLifecycleEvent` | 离线导出开始、完成、失败或取消（`PluginExportStage`、`DestinationPath`、`TotalFrames`、`ErrorMessage`） |

### 订阅注意事项

- **非阻塞有序派发**：事件按顺序在后台异步派发，你不需要担心拖慢主线程；就算某个事件回调里抛了异常，宿主也会拦截记录而不会带崩编辑器或影响其他插件。
- **播放帧合批**：连续播放时每秒触发几十次 `FrameChangedEvent`，如果上一个回调还没处理完，中间积压的旧帧通知会被宿主自动丢弃，**只把最新那一帧送过来**。所以不要在 `FrameChangedEvent` 里做“靠逐帧递增计数”的逻辑，一律以收到的 `evt.CurrentFrame` 为准。
- **记得释放订阅**：`Subscribe` 返回一个 `IDisposable`，保存下来并在 `StopAsync` / `DisposeAsync` 里全部 `.Dispose()`。支持直接传基类 `Subscribe<PluginEvent>(...)` 用 `switch` 统一分流，也可以按具体类型分别订阅。

---

## 4. 持久化存储：全局配置与工程扩展数据

插件需要存数据时，先想清楚这份数据是“跟着用户电脑走”（比如插件面板偏好、上次导出目录），还是“跟着具体 `.pma`/`.pmc` 工程文件走”（比如针对这个工程的备注、后处理微调、附加贴图资源）。

### 4.1 全局配置存储（`storage.settings`）

通过 `IPluginSettingsStorage` 读写当前插件的独立配置文件。宿主将其保存在用户个人目录 `Plugins-v3/settings/<plugin-id>.json`，采用写入临时文件再原子替换的方式，防止写一半断电损坏配置。

```csharp
var settings = context.Services.GetService<IPluginSettingsStorage>();
var data = await settings.ReadAsync<MyPluginConfig>(ct) ?? new MyPluginConfig();
await settings.WriteAsync(data with { LastPreset = "Warm" }, ct);
```

默认单插件配置文件上限为 `1 MiB`（`IPluginSettingsStorage.DefaultMaxBytes`），超过会直接报错拒绝写入，适合放 JSON 偏好而不适合塞大块二进制资源。

### 4.2 工程级扩展存储（`storage.project`）

通过 `IPluginProjectStorage` 读写绑定到当前工程文件内部的扩展数据。这套接口直接对接 `.pma`/`.pmc` 原生的 `OptionalExtensions` 和内容寻址资源区，从设计上保证三件事：

1. **命名空间锁死**：你传入短键名（例如 `"mood-note"`），宿主会自动补成 `plugin.<plugin-id>.mood-note`，二进制资源路径则自动锁在 `render-resources/plugins/<plugin-id>/...` 下。插件之间互相隔离，也没法改写宿主核心字段或 `RequiredExtensions`。
2. **未装插件时无损保留**：任何通过它存进工程的数据都属于可选扩展，别人没装你的插件一样能打开工程；如果他改了别的动作并保存工程，你的扩展键和资源会被原封不动写回新包。
3. **现代/传统互转控制**：调用 `WriteExtensionJsonAsync` 或 `WriteResourceAsync` 时，记得留意 `isModernExclusive` 参数：
   - 如果设为 `false`（默认），这段数据在 `.pma` 和 `.pmc` 之间转换时会一直留在包内可见。
   - 如果设为 `true`，宿主会把该扩展标记在 `org.mda.modern-plugin-extensions` 下；当用户把 `.pma` 转为传统工程 `.pmc` 时，它会被暂存进 `org.mda.project-conversion` 归档区不污染传统模式，等将来转回 `.pma` 且身份匹配时再自动还原。

```csharp
var projectStorage = context.Services.GetService<IPluginProjectStorage>();

// 写入一段仅对现代引擎有效的工程扩展 JSON
await projectStorage.WriteExtensionJsonAsync(
    key: "rig-notes",
    json: "{\"authorNote\":\"舞台第二幕偏暖光\"}",
    isModernExclusive: true,
    cancellationToken: ct);

// 写入一段附带二进制资源（如小尺寸自定义查找表）
await projectStorage.WriteResourceAsync(
    relativePath: "tables/lut.bin",
    data: rawBytes,
    isModernExclusive: false,
    cancellationToken: ct);
```
