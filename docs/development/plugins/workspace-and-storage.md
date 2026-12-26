---
title: 工程操控、事件与存储
---

# 工程操控、事件总线与持久化

先给选中的模型改名，再用一次撤销恢复原名。跑通后，可以订阅变更事件，或给工程加一条随文件保存的备注。改名和备注要分开验证，工作区的撤销不会回滚插件存储。

使用公开预发行版 `v0.7.1-dev` 的读者请看 [API 2 插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。以下步骤用于 **Windows x64 主线源码版**。按[构建指南](../build.md)准备 .NET SDK 10.0.102 和 `Mda.App.exe`，再按[插件入门](quickstart.md)建好插件项目。在 `mda-plugin.json` 中写 `"apiVersion": 3`，引用 `Yukiori.Plugins.Contracts` 4.0.0（程序集 4.0.0.0），插件 ZIP 不附带契约 DLL。

主线拒绝插件 API 1、2 和依赖已移除的 Modern V1 专属画风接口的包。引用旧契约 3.0.0.0 的画风插件及其依赖需按 V2 接口重编，即使清单已是 API 3。非画风 API 3 包可保留 3.0.0.0 引用，仍需逐包验证。详见[插件总览](../plugins.md)和[迁移与排错](migration-and-troubleshooting.md)。

**先在工程副本上试一次**

1. 准备含一个模型的工程副本，选中名称与“试验角色”不同的模型。
2. 在入门项目的 `capabilities` 中只保留 `editor.commands`、`workspace.read`、`workspace.scene`。新增 `RenameSelected.cs`，放入下面的类。用第二段代码替换原插件 `StartAsync` 内的注册语句，保留原方法的返回值。入口文件要引用 `Yukiori.Plugins.Contracts`。
3. 按入门页构建并打包自己的 ZIP。在 **帮助 → 插件 → 导入插件…** 中导入，选择插件，核对内容后点 **启用**。第三方包导入后默认停用。只声明 `editor.commands` 的插件默认走独立工作进程，失败不会自动改为进程内运行。工作进程仍有当前用户权限。这个例子还要访问工作区，看到“允许在编辑器中运行？”时，只有确认可信才点 **信任并启用**。依赖插件也要分别确认。
4. 在 **所选插件的命令** 中选择 **改名为试验角色**，点 **运行**。核对模型名，关闭插件窗口后撤销一次，应恢复原名。可先连续执行两次再撤销，第二次同名时不会增加撤销步。
5. 没有命令时，先查插件是否启用、注册是否成功。清单声明不能代替授权。移动插件目录或换包后重新核对授权，选择 **停用** 可撤销授权。操作失败时保留原件，重新核对副本和选择后再试。

```csharp
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Plugins.Contracts;

public sealed class RenameSelected(IWorkspaceService workspace) : IPluginCommand
{
    public LocalizedText Title => LocalizedText.From("改名为试验角色");
    public LocalizedText? Description => null;

    public async ValueTask<PluginCommandResult> ExecuteAsync(
        PluginCommandContext context, CancellationToken token)
    {
        var before = await workspace.GetSnapshotAsync(token);
        if (!before.HasProject || before.Selection.SelectedObjectId is not { } id)
            return new("请打开工程并选中一个模型。");

        const string name = "试验角色";
        string message = "工程或选择已变化，请重新选择模型。";
        var result = await workspace.EditAsync("修改模型名称", tx =>
        {
            var current = tx.Snapshot;
            if (!current.HasProject || current.DocumentId != before.DocumentId ||
                current.Selection.SelectedObjectId != id)
                return ValueTask.CompletedTask;

            var model = current.Scene.Models.FirstOrDefault(m => m.ObjectId == id);
            if (model is null)
                return ValueTask.CompletedTask;

            tx.RenameModel(id, name);
            message = model.Name == name ? "名称未变。" : "已改名，可撤销。";
            return ValueTask.CompletedTask;
        }, token);
        return new(result.Succeeded ? message : result.ErrorMessage ?? "改名失败。");
    }
}
```

```csharp
var workspace = context.Services.GetService<IWorkspaceService>();
context.RegisterExtension(PluginCapabilities.EditorCommands,
    "rename-selected", new RenameSelected(workspace));
```

## 1. 读取工程与场景：不可变快照

在 `StartAsync` 中从 `IPluginContext.Services` 取得服务并传给命令。执行时的 `PluginCommandContext` 提供选择摘要等信息，没有 `Services`。不要跨工程保存模型引用或把名字当作标识。

- `GetSnapshotAsync(token)` 返回 `WorkspaceSnapshot`。先查 `HasProject`，记住 `DocumentId`。从 `Scene.Models` 中按 `ObjectId` 匹配 `Selection.SelectedObjectId`。快照还提供 `Settings`、`Playback`、灯光、画风和姿态草稿。
- 要读角色动作，用 `GetActorMotionAsync(objectId, token)`。要读相机、主光和自阴影轨道，用 `GetSceneTracksAsync(token)`。三项读取都要 `workspace.read`。分次读取可能跨过编辑或切档，不要把它们当同一时刻的记录。

## 2. 修改工程与场景：单步原子撤销事务

宿主调度编辑并在提交前校验。将要一起撤销的编辑放在同一次 `EditAsync` 回调中。第一个参数是撤销说明，第二个参数接收 `IWorkspaceTransaction` 并返回 `ValueTask`。不要嵌套事务或在回调结束后继续使用 `tx`。用 `tx.Snapshot` 复核当前文档和对象，发现不符就在**首次修改前**退出。已经修改后正常返回会提交已暂存的编辑。

先看 `WorkspaceEditResult.Succeeded`，失败时检查 `ErrorMessage`。没有改动也可成功。取消、权限不足或服务已释放时，调用还可能分别抛出 `OperationCanceledException`、`UnauthorizedAccessException` 或 `ObjectDisposedException`。停止后续操作，重新读工程状态再决定是否重试。新名称会去掉首尾空白，空名或内部含控制字符的新名不予接受。不要批量改写旧数据。

### 6 项工作区写入权限对照

按操作选择权限。下表第一项负责读取，后五项负责写入，授权其中一项不会自动授予其他项。

| 权限标识 | 对应能力范围 |
| --- | --- |
| `workspace.read` | 读取事务内的暂存快照 `tx.Snapshot`，以及事务外的快照与轨道只读接口 |
| `workspace.scene` | `AddModelAsync`、`RemoveModel`、`SetModelTransform`、`RenameModel`、`SetModelPurpose`、`SetModelVisibility` |
| `workspace.materials` | `SetDefaultStyle`、`SetModelStyleOverride`、`SetGuessMaterialRoles`、`SetStyleGlobalParameters`、`SetMaterialRole`、`SetMaterialBindings`、`SetMaterialTreatment`、`SetPostProcessStack` |
| `workspace.animation` | `SetModelAnimationFlags`（IK/表情/物理开关）、骨骼/表情姿态草稿（`SetBonePoseDraft`、`SetMorphPoseDraft` 及对应 Clear）、批量登记或删除骨骼和表情关键帧、`RegisterIkKeyframe` 登记 IK 关键帧、`SetCameraPose`、`SetMainLightPose`、`SetSelfShadowPose`，以及事务外的 `workspace.SeekAsync(frame, runPhysicsPreRoll)` |
| `workspace.lighting` | 添加/修改/删除现代原生灯光与灯光分组、`AssignLightsToGroup`、`SetLightingSettings`（环境光强与曝光）、`SetSkyEnvironment` |
| `workspace.settings` | `UpdateProjectSettings`（分辨率、帧率、物理后端、重力、描边/阴影总开关、背景色）、`SetSelection`（切换当前选中模型、骨骼、材质、灯光或右侧检查器页签） |

姿态草稿不会自动登记到时间轴。用 `RegisterBoneKeyframes`、`RegisterMorphKeyframes` 写入对应轨道。相机、主光、自阴影要登记时传 `registerKeyframe: true`。定位用事务外的 `SeekAsync`，它也需要动画权限。

`ProjectSettingsSnapshot.PhysicsBackend` 表示工程菜单选择。`WorkspacePhysicsBackend.HostDefault`（0）继承工程保存的默认值，新工程为 `BepuMmd`（3），旧格式迁入且原来使用默认物理的工程为 `Bullet`（1）。`Bepu`（2）是旧版刚体后端。只改重力或共享世界时省略 `ProjectSettingsUpdate.PhysicsBackend`，保留用户选择。

Modern 下只授 `workspace.scene` 也可导入角色。再授 `workspace.lighting` 且有可用灯位时，`AddModelAsync` 可为角色创建专属补光。`RemoveModel` 会一并清理自动生成且仍只照该角色的补光，释放灯位。删除最后一个角色或在同一事务继续导入时也适用。手工灯及已改照其他对象的灯不在此列。补光实际增删可产生 `LightingChangedEvent`。直接改灯仍需灯光权限。

### 事务写法示例：新增三点布光并保留物理状态

在有三个空灯位的 Modern 副本中试验。将以下代码放进上例的 `ExecuteAsync`，替换从 `var before` 到方法返回的部分。清单保留 `editor.commands` 和 `workspace.read`，将 `workspace.scene` 换成 `workspace.lighting`，并把命令标题改成“新建或查看备注”。重新打包授权后运行，检查一个组和三盏点光源，撤销一次应一起消失。例子不改物理设置，具体场景的物理重建与预览耗时仍由宿主决定。

```csharp
var before = await workspace.GetSnapshotAsync(token);
if (!before.HasProject) return new("请先打开 Modern 工程。");
var result = await workspace.EditAsync("添加三点布光", tx =>
{
    var now = tx.Snapshot;
    if (!now.HasProject || now.DocumentId != before.DocumentId)
        throw new System.InvalidOperationException("工程已切换。");

    var group = tx.AddLightGroup("插件辅助灯光");
    void Add(string name, System.Numerics.Vector3 position, float intensity)
    {
        tx.AddNativeLight(new NativeLightSnapshot(
            System.Guid.NewGuid(), name, NativeLightKind.Point, position,
            System.Numerics.Quaternion.Identity, System.Numerics.Vector3.One,
            Intensity: intensity, Range: 24f, GroupId: group));
    }
    Add("主光", new(-4, 12, 6), 1f);
    Add("补光", new(4, 10, 5), 0.4f);
    Add("轮廓光", new(0, 12, -5), 0.8f);
    return ValueTask.CompletedTask;
}, token);
return new(result.Succeeded ? "已添加灯组。" : result.ErrorMessage ?? "布光失败。");
```

## 3. 事件总线（`IPluginEventBus`）

声明并获批 `editor.events` 后，在 `StartAsync` 用 `context.Services.GetService<IPluginEventBus>()` 取得事件总线。订阅具体类型或用 `Subscribe<PluginEvent>` 统一处理。事件都带 `TimestampUtc`，表中列出各自的附加字段，部分值可为空。

| 事件类型 | 核心字段 | 说明 |
| --- | --- | --- |
| `ProjectOpenedEvent` | `DocumentId`、`ProjectPath`、`EngineMode` | 工程打开通知 |
| `ProjectSavedEvent` | `DocumentId`、`ProjectPath`、`EngineMode` | 工程保存通知 |
| `ProjectClosedEvent` | `DocumentId` | 工程关闭通知 |
| `SceneChangedEvent` | `DocumentId`、`ChangeKind`、`ObjectId` | 场景对象变更通知 |
| `MaterialChangedEvent` | `DocumentId`、`ObjectId`、`MaterialIndex`、`StyleId` | 材质或画风变更通知 |
| `LightingChangedEvent` | `DocumentId`、`LightId`、`GroupId` | 灯光或灯光分组变更通知 |
| `AnimationChangedEvent` | `DocumentId`、`ObjectId`、`ChangeKind`（默认 `"update"`） | 动画数据变更通知 |
| `SelectionChangedEvent` | `Selection`（`WorkspaceSelectionSummary`） | 当前选择项变更通知 |
| `PlaybackStateChangedEvent` | `IsPlaying`、`CurrentFrame` | 播放状态变更通知 |
| `FrameChangedEvent` | `CurrentFrame`、`DurationFrames`、`IsPlaying` | 当前帧变更通知 |
| `ExportLifecycleEvent` | `Stage`、`DestinationPath`、`TotalFrames`、`ErrorMessage` | 导出生命周期通知，`PluginExportStage` 包括 `Started=0`、`Completed=1`、`Failed=2`、`Canceled=3` |

### 订阅注意事项

`Subscribe<TEvent>` 接受 `Action<TEvent>` 或带取消令牌、返回 `ValueTask` 的处理器。保留返回的 `IDisposable`，在 `StopAsync` 或释放时调用 `Dispose()`。例如订阅 `SceneChangedEvent`，改名后核对文档和对象标识，收到迟到通知时丢弃旧工程的结果。

宿主异步投递，单个订阅内保序，未处理的帧通知可合并到最新帧，队列满时还可能丢失通知。回调要短，不要假定运行在界面线程。新建工程也不要依赖必有 `ProjectOpenedEvent`。事件可以提醒插件刷新，不能锁定写入目标。

## 4. 持久化存储：全局配置与工程扩展数据

### 4.1 全局配置存储（`storage.settings`）

用 `context.Services.GetService<IPluginSettingsStorage>()` 取得当前插件的配置服务。默认用户数据目录下的 `Plugins-v3/settings/<插件 ID>.json` 存放这份配置。用 `ReadAsync<T>`、`WriteAsync<T>` 存取偏好，或使用 `ReadRawJsonAsync`、`WriteRawJsonAsync`。宿主通过临时文件替换配置，默认上限 1 MiB，实际看 `MaxBytes`。写前按 UTF-8 字节数检查。遇到损坏或未知版本，保留原配置并提示用户，只有明确重置时才调用 `DeleteAsync`。重启后读回配置核验，工程撤销不会恢复偏好。

### 4.2 工程级扩展存储（`storage.project`）

在 `StartAsync` 中取得 `context.Services.GetService<IPluginProjectStorage>()`，像传入工作区一样传给命令。写一条备注只需 JSON，不必创建资源。下面的例子在当前工程没有该键时尝试新建，已有时只读。清单需要 `editor.commands`、`workspace.read` 和 `storage.project`。在命令类中添加此方法，把构造函数参数改为 `IWorkspaceService workspace, IPluginProjectStorage storage`。将注册时创建实例的表达式换为 `new RenameSelected(workspace, context.Services.GetService<IPluginProjectStorage>())`，把命令标题改成“新建或查看备注”。将 `ExecuteAsync` 方法体替换成下面第一段代码，第二段放在方法外。请在没有并发写入的副本中试用。

```csharp
var target = await workspace.GetSnapshotAsync(token);
var message = await AddOrReadNoteAsync(storage, workspace, target, token);
return new(message);
```

```csharp
private static async Task<string> AddOrReadNoteAsync(IPluginProjectStorage storage,
    IWorkspaceService workspace, WorkspaceSnapshot target, CancellationToken token)
{
    async Task CheckAsync()
    {
        var current = await workspace.GetSnapshotAsync(token);
        if (!target.HasProject || !current.HasProject || target.DocumentId != current.DocumentId)
            throw new System.InvalidOperationException("请重新确认目标工程。");
    }

    const string key = "mood-note";
    const string json = """{"version":1,"text":"舞台第二幕偏暖光"}""";
    await CheckAsync();
    var existing = await storage.ReadExtensionJsonAsync(key, token);
    await CheckAsync();
    if (existing is not null)
    {
        using var document = System.Text.Json.JsonDocument.Parse(existing);
        var root = document.RootElement;
        if (root.GetProperty("version").GetInt32() != 1)
            return "未知版本，保留原数据。";
        return "备注 v1 · " + root.GetProperty("text").GetString();
    }

    await CheckAsync();
    await storage.WriteExtensionJsonAsync(key, json, cancellationToken: token);
    await CheckAsync();
    return "已写入备注，请另存副本并重开核对。";
}
```

**切档时如何处理**

- 每次工程存储调用在第一次等待前绑定工作区与文档。未挂接工作区会拒绝。排队中换档可能得到 `InvalidOperationException`，已进入提交阶段的操作也可能在原对象完成。该次调用不会转投新文档。换档后的新调用会重新选取当前目标。
- 上例的存在检查与写入分两次进行，没有“仅当不存在才写”的原子保证。检查与调用之间仍可能换档，两次快照也可能看不到切走再切回。发现不符、取消或异常就停止，分别重读核实。不要向新档清理、回滚或重放旧档的操作。`EditAsync` 不会把这些调用合成一次事务。
- 另存为新的工程文件，关闭再打开，再运行“新建或查看备注”，检查是否显示“备注 v1 · 舞台第二幕偏暖光”。如再次提示新建，说明没读到原数据，不要保存这次修改。在另一份副本停用插件、另存、重新启用后再核对。分别检查 Modern 的 `.pma` 和 Classic 的 `.pmc`，保留原件直到确认数据可用。

**键、资源与迁移**

- JSON 短键只用 ASCII 字母、数字、点、下划线和连字符，不能有首尾点或连续点。宿主补上 `plugin.<插件 ID>.`。用 `ListExtensionKeysAsync` 枚举，明确要删除时才调用 `RemoveExtensionAsync`。这套接口写可选扩展，不能声明工程必需扩展。
- 二进制附件用 `WriteResourceAsync`、`ReadResourceAsync`、`ListResourcePathsAsync`、`RemoveResourceAsync`。传 `notes/slot-0.bin` 这样的相对路径，以正斜杠分段。普通资源位于 `render-resources/plugins/<插件 ID>/`。写入时传 `isModernExclusive: true` 会把资源放到 `render-resources/plugins/_modern/<插件 ID>/`，专属 JSON 键由 `org.mda.modern-plugin-extensions` 跟踪。转换为 Classic 时，Modern 专属数据进入 `org.mda.project-conversion` 归档。转回时，模型不匹配或已有同名数据可能使恢复推迟。检查转换提示和另存结果，别把保留数据当成另一引擎可用的效果。
- 先核对旧 JSON 的版本、附件是否存在和内容摘要。缺件、损坏或版本未知时保留原件。对串行更新，准备有限数量的候选槽，写入空闲槽并回读核验，最后才改 JSON 指针。没有安全空槽就停下。每步前后都要核对目标。中断后可能留下未引用的资源，恢复时先核实旧指针和资源，再决定如何处理。

**源码复核**　在源码仓库根目录打开 PowerShell，先按[构建指南](../build.md)完成锁定还原并以 Release 构建同版 `tests/Mda.Integration.Tests`。以下筛选检查工程备注往返和切档行为。

```powershell
dotnet test tests/Mda.Integration.Tests -c Release --no-build --no-restore --filter "Category!=Gpu&FullyQualifiedName~NotesProjectRoundTripTests"
```

确认匹配数大于零，逐项检查失败与跳过。若没有匹配，先核版本、测试类名及输出目录，再重新构建测试项目。测试不会执行你编写的命令，仍需按上面的步骤核对工程副本。
