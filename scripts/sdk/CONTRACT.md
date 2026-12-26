# Yukiori 单角色 SDK · 本地 1.0.0 契约

适用 Windows x64、.NET 10 托管进程。一个控制器持有一个角色。多个实例可交错使用，宿主为每个实例分别保存源帧，隔离模型和后端，串行访问同一实例。MDA 继续在场景层管理多人、工程、时间轴、撤销和导出。实时宿主自己处理主循环、输入、事件、时间和对象寿命，无需启动 MDA 或创建工程。

## 离线通知与再分发准备

普通 .NET 10 SDK 项目使用 `PackageReference` 引用本版 Yukiori 包后，执行 `dotnet build -c Release` 或 `dotnet publish -c Release`，对应输出目录中会自动生成 `Licenses/Yukiori/`。只需常规 NuGet 还原，不需要 Python、示例程序或手工复制。保留 NuGet 的 `buildTransitive` 导入。若曾用相同版本号的旧本地包验证，请用空缓存还原新包。

- 目录内的 `LICENSE`、`LICENSING.md` 和 `THIRD_PARTY_NOTICES.md` 沿用包内原文。项目自己的根许可保持原位。总声明中的 PMM 链接分别指向 `third_party/nanoem-pmm/LICENSE.MIT`、`third_party/nanoem-pmm/LICENSE.md` 和同提交原字节归档的 `third_party/nanoem-pmm/LICENSE.MPL`（仅用于离线解析 `LICENSE.md` 第 4 行相对链接；本项目只移植 MIT 文档组件），分发时保留相对目录。
- 直接和间接引用的组件各自贡献随包通知。默认 CPU 共 14 个文件。直接引用 Formats 时共 11 个文件，也包含 `third_party/saba/LICENCE.txt`。使用 Animation 时还会保留 `src/Yukiori.Animation/LICENSE.BabylonMmd.txt`。选择 Bullet 的 CPU 组合共 20 个文件，新增 `LICENSE.Bullet.txt`、`LICENSE.BulletCredits.txt`、`LICENSE.Nanoem.txt`、`GIMPACT-LICENSE-ZLIB.TXT`、`src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt` 和 `src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT`。
- 总声明保持原文，按实际依赖提供相应链接目标。只有 D3D12 包包含 `third_party/smaa/LICENSE.txt`、`third_party/fsr1/LICENSE.txt`、`third_party/fsr-api/LICENSE.md`、`third_party/fsr-api/3rdpartynotice.md`、`third_party/xess-api/LICENSE.txt` 与 `third_party/xess-api/third-party-programs.txt`（不含任何未选用的厂商闭源超分运行时二进制或可选的 MikkTSpace 原生生成器）。同一路径同文只保留一份，不同路径保留链接原件和兼容用的平铺副本。缺件、摘要不符或同一路径内容冲突会使构建或发布失败。请先核对报错的来源和宿主文件，不要用失败目录交付。
- **D3D12 包随附 Microsoft DXC 的下游再分发义务**：`Yukiori.Rendering.D3D12` 随包携带 Microsoft DirectX Shader Compiler 目标代码（`dxc.exe`、`dxcompiler.dll`、`dxil.dll`）及原版 `LICENSE-LLVM.txt`、`LICENSE-MIT.txt`、`LICENSE-MS.txt`（仅用于 Windows，且绝不被 MPL-2.0 覆盖）。消费并随自身产品再分发该包中 DXC 的下游宿主必须独立履行 `LICENSE-MS.txt` 第 36–48 行条款：在自身应用中为 DXC 增加实质主要功能、仅限 Windows 平台使用与分发、要求下游分发商及终端用户同意对 DXC 与 Microsoft 提供不低于 `LICENSE-MS.txt` 保护水平的条款、就自身应用的分发或使用承担对 Microsoft 的抗辩赔偿与免责义务（纯由未修改可分发代码单独引起的索赔除外）、不得使用 Microsoft 商标暗示背书或使可分发代码受开源源码披露条款传染，并保留全部微软及供应商声明。
- 使用干净的输出目录。可向同一目录重复发布相同组合。切换组件或版本时另选空目录，任务不会清理旧通知或未知宿主文件。若禁用构建导入、另行裁剪或重组输出，请重新核对最终文件。**标准 MPL-2.0 §3.2(a) 对应源码告知边界与未放行声明**：自动携带通知仅覆盖许可文本与声明文件，**不含**对应源码交付或公开产品发行授权；凡随产品分发任何 `Yukiori.*.dll` 可执行形式（即使未修改任何源码），下游发行方均须按标准 MPL-2.0 §3.2(a) 在随附文档或“关于”界面中自行明确告知对应版本源码的获取方式（含确切版本或提交标识与仓库位置；若修改了任何 MPL-2.0 源文件，还须按 §3.1 公开对应修改文件源码），且宿主 EULA 不得限制用户对 Yukiori 的 MPL-2.0 权利（§3.2(b)）。当前主线自有代码与文档采用标准 MPL-2.0（不附 Exhibit B；历史已发布版本维持 AGPL-3.0-only 不追溯），各第三方专有与开源条件不变，**正式公开 Release 尚未放行**，本地验证包禁止发布。

在 release 模式下，离线验收会将 `sdk-provenance.json` 的提交号与各 Yukiori 包内的 `.nuspec` 声明逐一核对。闭源游戏样例在普通模式与 release 模式下均核对选用的托管 DLL 与包内原件，包括宿主提供的进程内插件契约。单独交付插件时应按实际随附文件判断，若一并分发契约 DLL，也要提供其对应源码获取说明。上述一致性检查不能证明源码可取得或二进制可由该提交复现。

## 第一次运行

在可信的本地 kit 目录打开 PowerShell。准备 x64 .NET SDK 10 和 Python 3.10+。选择检出之外的可写父目录，避免上级目录的 `Directory.Build.*`、`Directory.Packages.props` 和 `global.json` 干预。

```powershell
$run = Join-Path (Resolve-Path ..) ([guid]::NewGuid().ToString("N"))
$env:ModernCacheRoot = Join-Path $run "cache"
python -B -X utf8 -S ./verify.py (Join-Path $run "check")
```

默认输出 `Cpu 17 behavior, 9 expected rejections`。看 `check/results.json` 和 `check/build/Cpu/Cpu.csproj`。后者展示如何在 `net10.0`、`win-x64` 项目中只直接引用 `Yukiori.Application` 精确版本 `[1.0.0]`。还原源只有 kit 的 `feed`，保留全部传递依赖，包括关闭求解时仍需的 `Yukiori.Physics`。不需要编辑器、GPU 或外部素材。

从 [Quickstart.cs](sample/Quickstart.cs) 的 `ReadPose` 开始。将 [Fixtures.cs](sample/Fixtures.cs) 生成的 PMX 和动作 A 作为两个流传入。外部时钟以 60 Hz 走一步，VMD 从第 1 帧到第 1.5 帧。根骨 X = 3，模型隐藏，材质漫反射纹理加数 X = 0.625。自有模型先检查骨骼和材质数量，按自己的索引映射读取。此例为了展示释放，读一次即关闭。持续播放请把控制器保留到角色退出。

## 哪些入口可以依赖

| 范围 | 本版边界 |
|---|---|
| 支持 · 单角色直调 | `Yukiori.Application.PmxCharacterLoader.Load` 的流入口，以及返回的 `CharacterAnimationController` 下表所列成员。入口的精确参数、默认值和类型见 [ContractV1.cs](sample/ContractV1.cs)。 |
| 支持 · 可选独立刚体 | 控制器的刚体接管、禁用、失败恢复与释放。按 [Physics.cs](sample/Physics.cs) 分别用 Bepu 或 Bullet 创建新后端。每个实例独占一个，禁止跨实例借用或共享。 |
| 宿主示例 | [CharacterHost.cs](sample/CharacterHost.cs) 的 `Pose`、`Switch`、源帧、拷贝及暂停策略只存在于样例。生成夹具、部署检查、插件宿主也由样例提供。 |
| 实验 | [Modern.cs](sample/Modern.cs) 的 D3D12 硬件离屏采集、程序化构造模型、软体与耦合、共享世界、特殊绑定和其余未列明的公开成员均不在单角色兼容范围。 |
| 内部实现 | 编辑器服务、场景调度、求解器绑定和缓存、渲染管线内部对象、打包与验证脚本不作为角色 API。插件另循 API 3。 |

| 操作 | 调用与结果 |
|---|---|
| 读入 | `Load(pmx, vmd)` 返回未采样、未开物理的控制器。省略 VMD 或使用合法无键 VMD 得零时长。默认 ANSI 代码页 932。此入口不打开外部纹理。 |
| 定位和复位 | `SampleAt(frame)` 支持小数绝对帧，范围 0 到 `uint.MaxValue`，重建该位置的物理起点。相同的复位姿态可复用。`ResetPhysics(0)` 强制从零复位，参数为整数帧。两者默认启用 IK 和表情。 |
| 播放 | `Advance(frame, elapsedSeconds)` 传目标源帧和本次秒数。VMD 每秒 30 帧。帧须有限且非负，秒数在 0 到 86400 之间且有限（无物理或独立刚体）。刚体不能倒播，回跳用绝对定位。默认施加冲量，示例显式关闭。 |
| 暂停和片尾 | 暂停读 `CurrentSample`，避免重复推进。动画局部帧钳在 `DurationFrames`，源帧继续由宿主保存。即使动画到尾，继续传正秒数仍可推进刚体。隐藏时 `IsVisible` 为假，求值仍可继续。 |
| 读姿态 | `BoneWorldMatrices` 按 PMX 骨序给出角色空间内的骨世界矩阵，含求解结果。沿用模型单位和轴，Y 向上。`System.Numerics` 行向量，平移读 `Translation`。宿主另加场景变换。 |
| 读表情与几何 | `MorphChannels.TextureFactors` 按材质读纹理因子。顶点变形看 `CurrentSample.Surface.Snapshot`，轮廓看 `CurrentSample.Outline`。这些是求值结果，不能当成按名称查询的原始表情权重。 |
| 管理刚体 | 先看 `SupportsPhysics`，再 `EnablePhysicsAt(backend, frame)`。用 `PhysicsEnabled`、`PhysicsFaulted` 观察状态，`DisablePhysics()` 脱离刚体。读 `CleanupDiagnostics` 与 `Diagnostics` 区分清理和汇总信息，最终 `Dispose()`。 |

## 所有权与失败恢复

1. **输入和取消。** 从当前流位置读，先 PMX 后 VMD。成功和失败都由调用方关流，返回即可关。失败不保证回卷，重试前重新打开或定位。不可定位 PMX 需要可写临时目录。按信任范围设置 `pmxOptions.MaxInputBytes` 正字节预算，默认 10 GiB。同步入口没有取消令牌，宿主在调用之间检查取消，等在途调用返回再释放。
2. **先准备后切换。** 保留自己的 PMX 副本与未钳位源帧。示例先加载候选并在同一源帧采样，失败释放候选并保留原片，成功才换引用并释放旧实例。A 在第 4 帧结束，源帧 5.5 切到 B 应得根骨 Y = 5.5。示例将源帧限制到可绝对定位的范围，换片不迁移物理历史。
3. **读取和提交。** 只在成功后提交宿主时钟。首次完成前读 `CurrentSample` 抛 `InvalidOperationException`。保存已发布的骨、通道、表面和轮廓只读快照，后续采样、换片或释放不会使其失效。顶点可在首次读取时求值。不要修改底层数据，也不要假设延迟读取可并发。释放快照引用即可让托管内存回收。
4. **区分输入与求解错误。** `PmxFormatException`、`VmdFormatException` 可看 `Field`、`Offset`。零字节 VMD 属于损坏输入。非空动作没有可用角色轨道会抛 `NotSupportedException`。非法时间抛 `ArgumentOutOfRangeException`。推进失败保留上次完整显示。若 `PhysicsFaulted`，连零秒推进也要等绝对采样或复位成功后再试。
5. **移交与退役。** 已释放控制器、空后端、当前后端别名在接管前拒绝。别名仍归原控制器。向有效控制器传入全新后端后，即使帧校验或初始化失败也由控制器清理候选。保留旧后端和已提交状态，改用另一全新对象重试。提交前以原异常和栈为准，附加清理异常见 `Exception.Data["Physics.CleanupException"]` 及连续的 `.1`、`.2` 等键，可能嵌套。
6. **关闭。** 成功换绑或禁用后旧对象的退役错误进入 `CleanupDiagnostics`，按清理顺序记录，同一次退役中相同异常对象只记一次，汇总 `Diagnostics` 会按文本去重。不要据此回滚或重交。先停推进和读回，释放宿主渲染会话，再关闭控制器。控制器尝试释放全部持有者并抛第一个关闭错误，重复关闭无操作。不要另行释放已移交的后端。关闭后采样抛 `ObjectDisposedException`。

## 选件、版本与迁移

- 只有 kit 含相应包时才追加 `--also Bepu Bullet Plugin`，可按需选其中一项。Bepu 使用托管依赖，Bullet 需要匹配的 x64 `mmd_bullet.dll`。另选 `Modern` 需要 DXC 与 D3D12 硬件，串行运行，示例以自制材质采集 65×65 RGBA8。缺包先检查还原源和 NU1101。示例宿主发现部署缺件或摘要不符会在调用前报 `REJECT` 并退出 20，重新部署整组匹配文件。不要从编辑器目录补 DLL。
- 本地 1.0.0 以列出的 C# 源码调用、签名及可观察行为作为升级基线。升级时替换整套包，在干净目录重新编译并重放旧场景。兼容更新须保留旧调用与默认值。破坏变更需显式区分契约版本、记录迁移步骤并保留旧预期作对照。未承诺任意程序集免重编替换、全部公开类型的二进制兼容或跨后端逐位一致。
- MDA 清单仍为 `apiVersion: 3`。API 1、2 和旧 `Mmd.Modern.Plugins.Contracts` 二进制不能直接加载。使用 `Yukiori.Plugins.Contracts` 3.0.0 的非画风 API 3 插件仍可使用。画风需改引 4.0.0，连同相关私有依赖重编，提供 `IModernV2RenderingStyleDefinition`，见[迁移说明](../../docs/development/plugins/migration-and-troubleshooting.md)。保留 ID 与工程扩展键，勿附带契约 DLL。缺席时保留可安全往返的数据，重装后重新确认授权。[Plugin.cs](sample/Plugin.cs) 展示执行、停用和卸载请求。
- 本地包请整套重新生成和还原。`Yukiori.Plugins`、`Yukiori.Rendering.D3D12` 及配套视图输出程序集升至 2.0.0，三款随附画风和自定义画风示例也升至 2.0.0。单角色直调契约不变。实验类型 `ModernV2FrameStatistics` 移除了 `UsedV1Fallback` 属性，构造函数与 `Deconstruct` 均去掉原第二项。更新调用后重编，检查 `Active` 与 `FallbackReason`。硬件能力不足时处理显式失败，不能依赖旧管线回退。
- 用 `--also Plugin` 运行 [Notes](sample/NotesPlugin.cs)。[清单](sample/notes.json) 声明 `editor.commands` 和 `storage.project`。插件只传相对键和路径，宿主按 ID 限定范围。样例先取消再执行，停用后核对 JSON 和二进制资源、服务关闭与命令撤回。此处使用内存后端，写资源和写扩展是两个独立调用。关闭时丢弃插件对象引用，示例只在验证进程里强制 GC 检查可回收性。
- 本地验证沿用现行许可和第三方声明，不公开发包。Native AOT、裁剪、原生常驻宿主的跨线程回调与动态加载均未验证。可收集加载上下文收到卸载请求不保证立即回收，也不隔离崩溃。需要硬隔离时另行验证独立进程和通信边界。
