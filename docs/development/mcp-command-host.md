---
title: 在命令宿主中接入 MCP
---

# 在现有 MDA 命令宿主上接入 MCP

先让客户端读出当前工程的画面尺寸和修订号，再由宿主授权，在工程副本上把尺寸改为 1280 × 720 并回读核对。只需要读取场景时，完成第一次查询即可。

本文适用于已有 MDA 命令宿主的开发者，基于 Windows x64 主线源码和 .NET SDK 10.0.102。公开预发行版 `v0.7.1-dev` 和独立单角色 SDK 不在本文范围内。默认启动 MDA 不会为 MCP 打开监听端口或接管标准流。

## 让宿主接入一个客户端

1. 在宿主中准备 `EditorProjectWorkspace` 和 `ICommandTransportListener`。演练写入时，打开一个尺寸与目标不同的工程副本，保留原件。
2. 用 `Mda.App.Commands.HostCommandIpcService.CreateForWorkspace(workspace, listener)` 创建命令服务 `service`，等待 `service.StartAsync(cancellationToken)` 完成。服务未启动时，创建桥会失败。
3. 宿主先验证客户端身份，再准备输入流 `input`、输出流 `output`、稳定的调用者标识 `callerId` 和取消令牌 `cancellationToken`。每个对端分别创建一个 `Mda.App.Mcp.MdaMcpHostBridge`，共用已启动的服务。下面的片段使用 `Mda.App.Mcp` 命名空间。

```csharp
await using var peer = new MdaMcpHostBridge(service, input, output, callerId, leaveOpen: true);
await peer.RunAsync(cancellationToken);
```

在 `RunAsync` 等待消息期间，从客户端执行下面的步骤。一个桥只运行一个读取循环。宿主管理服务、工作区和身份，另行提供受信的确认通道。IPC 的会话令牌和授权不会自动授予 MCP 客户端。只有两个入口确实代表同一身份时，才复用 `callerId`。

## 调用与恢复

### 先只读查询画面尺寸

客户端用 UTF-8 传输，每行一个 JSON-RPC 2.0 对象。按以下顺序完成握手并查询。

1. 发送 `initialize` 请求，令 `params.protocolVersion` 为字符串 `"2025-03-26"`。等到响应中 `result.protocolVersion` 与请求一致，再继续。
2. 发送不带 `id` 的 `notifications/initialized` 通知。此通知没有响应。
3. 发送 `tools/list` 请求。在 `result.tools` 里按 `name` 找到 `mda.scene.snapshot`，查看 `inputSchema`、`annotations.requiredScopes` 和 `annotations.requiresConfirmation`。新桥默认只读。握手失败或找不到工具时，先核对分行、协议版本、通知顺序和当前授权。
4. 发送下面这一行，读取场景快照。

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"mda.scene.snapshot","arguments":{}}}
```

在 `result.structuredContent.settings` 中读取 `width` 和 `height`。同时保留 `result._meta.revision` 中的 `documentId` 和 `revision`，它们标识这次采集对应的文档和修订。

### 在工作副本上修改尺寸

**宿主授权。** 在桥仍运行时，由受信宿主调用 `peer.Session.UpdatePolicy(McpAuthorizationPolicy.AssistedAuthoring)`。策略类型位于 `Yukiori.Application.Mcp`。辅助创作允许写入场景，不授予执行导出的权限。宿主也可以按需使用自定义策略或完全控制。切换策略会取消本会话未完成或尚未使用的确认。

**客户端提交。** 重新调用 `tools/list`，确认能使用 `mda.scene.settings.update`，且具备 `scene.write` 权限。把快照中的 `documentId` 和 `revision` 分别填入 `params._meta.documentId` 和 `params._meta.expectedRevision`，替换下例的占位值。为这次新操作分配未使用过的 `commandId`。

```json
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mda.scene.settings.update","arguments":{"width":1280,"height":720},"_meta":{"commandId":"resize-1","documentId":"00000000-0000-0000-0000-000000000001","expectedRevision":0}}}
```

**回读核对。** 用新的 JSON-RPC `id` 再请求一次 `mda.scene.snapshot`。核对文档标识、修订号和画面尺寸。若这期间没有其他编辑，宽、高应为 1280 和 720，修订号应与写入回执一致。若文档已切换或修订冲突，先读当前状态，再决定是否重新提交。不要把旧命令直接改投当前工程。

### 处理需要确认的操作

删除角色、骨骼或表情关键帧、灯光或灯组，新建场景和执行导出都需要单次确认。工具列表中的确认提示仅涵盖列出工具时已知的条件。写入已有骨骼、表情、IK、镜头、灯光或自阴影键时，宿主还会根据实际编辑计划要求确认。请显式指定目标帧。若依赖当前位置且会覆盖已有键，宿主会拒绝操作。仅修改姿态和登记新键按当前创作策略处理。省略镜头插值时会保留原键的入段曲线。

1. 客户端收到 `error.data.challengeId` 后，等待宿主决定。权限不足时请先核对策略。批准请求不会授予缺失的权限。
2. 宿主通过 `peer.Confirmations.TryGetChallenge` 查找该请求，在受信通道核对调用者、工具、目标文档、预期修订和规范化参数摘要，再由 `peer.Confirmations` 的 `Approve`、`Deny` 或 `Cancel` 作出决定。
3. 只有 `Approve` 返回的 `Succeeded` 为 `true` 时，宿主才通过受信通道将 `PlaintextToken` 交给原调用者。客户端在同一会话对原请求附加 `params._meta.confirmation` 对象，提供 `challengeId` 和 `token`。保留原命令、参数和目标，切勿记录令牌。拒绝或取消后停止本次操作。若授权变化、确认过期或会话关闭，继续操作前必须重新核对权限并申请新的确认。

### 撤销与重做

调用 `mda.scene.undo` 或 `mda.scene.redo` 需要 `scene.write` 权限。工作区执行前还会检查实际栈顶。请求确认或拒绝执行时，栈顶不动。历史项已经变化时，重新查询工程和修订号。无法归属到命令的本地历史项留给编辑器处理。

| 预期操作 | 需要核对的权限与确认 |
| --- | --- |
| 撤销新增对象，或重做删除 | 两者都会删除对象，需要对应删除工具的权限和新的确认。 |
| 撤销覆盖骨骼或表情键 | 需要写回权限。若同一步还新增了键，同时需要删除权限。 |
| 恢复已删除的对象或关键帧 | 恢复对象需要新增权限，恢复键需要写入权限。按宿主要求重新确认。 |

### 区分当前状态和旧回执

- **查询与撤销交错。** 普通查询排队后，若本地在采集前撤销，返回撤销后的内容和修订号。若采集后才撤销，返回的仍是采集时的内容和修订号。查询显式指定 `expectedRevision` 时，实际采集也会核对该修订。
- **跟踪本地编辑。** 在 `CreateForWorkspace` 绑定的工作区中，本地编辑、撤销、重做分别产生 `scene.edited`、`scene.undo`、`scene.redo` 事件，与远程命令共用修订号。可通过同一服务的 IPC 事件订阅跟踪变化。读操作、仅保存和空栈撤销不增加修订号。
- **取回旧回执。** JSON-RPC 的 `id` 只标识一次通信。同一调用者跨入口取回回执时，须保留原 `commandId`、命令、命令协议版本、目标和参数，并仍具备原请求所需权限。同号改动内容会冲突。`result._meta.replayedFromLedger` 为 `true` 表示取回旧回执。即使本地已撤销该命令，回执仍保留原提交时的修订号。请根据最新事件或新查询判断当前状态。
- **处理断线。** 输入结束、取消或异常导致 `RunAsync` 退出时，会话关闭。重连时重新鉴别身份、创建新桥并握手。回执过期或结果未知时，先查工作区是否已发生变化，不要换号盲目重发。
- **释放资源。** 先释放各个桥，再停止服务。默认释放桥会关闭流。上例指定了 `leaveOpen: true`，输入、输出流由接入方关闭。

实际消息序列及事件、撤销的验证见 [MCP 与 IPC 联测](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/tests/Mda.Integration.Tests/Commands/HostCommandIpcEndToEndTests.Mcp.cs)和[六域读取时序验证](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/tests/Mda.Integration.Tests/Commands/HostCommandIpcEndToEndTests.ReadCapture.cs)。

调用端和宿主都用 C# 时，也可以直接[按顺序提交批处理命令](command-batch.md)。
