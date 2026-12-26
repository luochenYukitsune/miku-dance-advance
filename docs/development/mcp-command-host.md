---
title: 在命令宿主中接入 MCP
---

# 在现有 MDA 命令宿主上接入 MCP

`Mda.App.Mcp.MdaMcpHostBridge` 接收已鉴别对端身份的两个流。每个对端单独创建一个桥，复用通过 `HostCommandIpcService.CreateForWorkspace` 创建并启动的服务。服务、工作区及身份的生命周期由宿主管理。下面的代码用于宿主已取得输入输出流、稳定的调用者标识和取消令牌之后。

```csharp
await using var peer = new MdaMcpHostBridge(service, input, output, callerId, leaveOpen: true);
await peer.RunAsync(cancellationToken);
```

默认策略只读。可信宿主通过 `peer.Session.UpdatePolicy(...)` 选用辅助创作、完全控制或自定义策略。IPC 的会话令牌和授权不会自动授予 MCP 对端。仅在两个入口确实代表同一身份时复用调用者标识。单个桥只允许一个读取循环。持续运行到 EOF 或取消后会话关闭，重新连接应建立新桥。先释放各桥再停止服务。默认情况下释放桥也会关闭流。接入方负责对端认证和受信确认通道，应用默认启动不会打开监听端口或接管标准流。

## 调用与恢复

以 UTF-8 每行传输一个 JSON-RPC 对象。依次发送 `initialize`、`notifications/initialized`、`tools/list`，从返回的工具名、输入结构和授权提示选择操作。写入前可查询当前项目。

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"mda.scene.snapshot","arguments":{}}}
```

从 `result._meta.revision` 读取文档标识和修订号。这两个值和返回的数据对应同一次采集。若本地在排队后、采集前撤销，普通查询返回撤销后的内容与修订号。若在采集后才撤销，本次查询仍保留采集时的内容与修订号。指定 `expectedRevision` 的查询在实际采集时也会核对该修订。下例的标识和修订号须替换为查询值，调用前还需宿主授予场景写入权限。

```json
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mda.scene.settings.update","arguments":{"width":1280,"height":720},"_meta":{"commandId":"resize-1","documentId":"00000000-0000-0000-0000-000000000001","expectedRevision":0}}}
```

- JSON-RPC 的 `id` 只标识本次通信。跨入口取回回执要保留相同的 `commandId`、命令、协议版本、目标和参数，并具备原请求所需权限。相同编号改动内容会冲突。回执过期或执行结果未知时先核对工作区状态，避免改号盲重发。
- 遇到修订冲突先重新读取状态并由调用方重新决定是否提交。不要把旧操作直接重定向到当前项目。
- 删除角色、骨骼或表情关键帧、灯光或灯组，新建场景和执行导出均要求单次确认。辅助创作不授予导出权限。宿主须通过受信渠道核对 `error.data.challengeId` 对应的调用者、工具、目标和规范化参数摘要，使用 `peer.Confirmations` 作出批准、拒绝或取消决定。只有获批后，调用方才能在同一会话用原参数和原目标附加 `params._meta.confirmation` 对象，提供 `challengeId` 与 `token`。切勿记录令牌。授权变化、过期或会话关闭后重新申请确认。

写入已有骨骼、表情、IK、镜头、灯光或自阴影键时，宿主根据实际编辑计划追加一次确认。请显式指定帧。若操作隐式依赖当前位置且会覆盖，宿主拒绝该操作。仅修改姿态和登记新键仍按当前创作策略处理。省略镜头插值时保留原键的入段曲线。

MCP 撤销和重做在工作区执行前还会检查实际历史项的权限。撤销新增对象会删除对象，重做删除也会再次删除，均须有对应删除工具权限并重新确认。撤销覆盖骨骼或表情键要有写回权限，同一步还新增键时也要有删除权限。恢复已删除的对象要有新增权限，恢复已删除的键要有写入权限。确认不能补足缺失的权限。无法归属到命令的本地历史项留给编辑器处理。历史项变化后请重新查询工程和修订。拒绝或请求确认不会移动栈顶。

在通过 `CreateForWorkspace` 绑定的工作区中，本地编辑、撤销和重做分别产生 `scene.edited`、`scene.undo` 和 `scene.redo` 事件。它们与远程命令共用修订号。读操作、仅保存和空栈撤销不增加修订号。旧命令的重放回执保留原提交时的修订号，即使本地已经撤销该命令。通过最新事件或重新查询判断当前状态。

实际消息序列及事件、撤销的验证见 [MCP 与 IPC 联测](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/tests/Mda.Integration.Tests/Commands/HostCommandIpcEndToEndTests.Mcp.cs)和[六域读取时序验证](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/tests/Mda.Integration.Tests/Commands/HostCommandIpcEndToEndTests.ReadCapture.cs)。
