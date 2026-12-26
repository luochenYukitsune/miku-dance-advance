---
title: C# 无界面批处理
---

# 从 C# 无界面批处理调用工作区命令

在已接入 MDA 工作区的 C# 程序里，你可以先列出角色，再把选定的角色改名为 `Artist`。先在工程副本上练习，保留原件。

本页适用于 Windows x64 上的主线源码（.NET SDK 10.0.102）。预发行版 `v0.7.1-dev` 没有这个批处理入口。

## 准备连接和角色 ID

1. **宿主启动服务。** 默认打开编辑器不会监听命令通道。宿主需显式创建并启动 `HostCommandIpcService`。本例只需读角色和改名，请把主会话的 `HostCommandIpcServiceOptions.DefaultGrantedScopes` 设为 `CommandScopeSet.Of(CommandScopes.CharacterRead, CommandScopes.CharacterWrite)`。省略此设置会默认授予全部命令域权限。
2. **调用端认证。** 在引用 `Yukiori.Application` 的项目中，用获准的通道创建 `YukioriCommandClient` 实例 `client`，再用宿主提供的会话令牌调用 `ConnectAsync`。下文的 `ct` 是 `CancellationToken`。批处理不会创建身份。MCP 对端仍须通过自己的桥接服务授权和确认。
3. **确定改名对象。** 调用 `await client.ListCharactersAsync(new CommandCallOptions(RequestedScopes: [CommandScopes.CharacterRead]), ct)`。检查回执的 `Succeeded`，失败时查看 `Error` 并停止。成功后，在 `ResultJson` 的 `models` 数组中找到目标角色，把它的 `objectId` 读成 `Guid`，记为 `actorId`。保留这次查询的 `Revision` 用于下一步核对。

## 提交两条命令

下面的片段放在已认证的异步调用端。示例使用 `System` 命名空间中的 `Guid` 和 `Console`。第一项 `character.list` 读取改名前的列表，申请 `character.read`。第二项 `character.rename` 使用提前选好的 `actorId`，申请 `character.write`。两项之间不会自动传递结果。每项都要显式请求非空权限，服务端逐项核验。

**首次发送前，请在调用端补上两步。** 示例省略了这些检查和保存操作。

- 取得 `snapshot` 后，先与上次查询的 `Revision` 比较。文档 ID 或修订号变了就停下，重新查询并确认角色。
- 建好 `plan` 后，在调用 `SubmitBatchAsync` 前保存整份计划，包括命令号、命令名、目标文档与修订、权限和载荷。重新运行 `Guid.NewGuid()` 会生成新命令号，不能用来重试原操作。

```csharp
using System.Text.Json;
using Yukiori.Application.Commands;

var snapshot = (await client.PingAsync(ct)).Revision;
CommandBatchItem[] plan =
[
    new(Guid.NewGuid().ToString("D"), "character.list", snapshot,
        CommandScopeSet.Of(CommandScopes.CharacterRead)),
    new(Guid.NewGuid().ToString("D"), "character.rename", snapshot,
        CommandScopeSet.Of(CommandScopes.CharacterWrite),
        JsonSerializer.Serialize(new { objectId = actorId, name = "Artist" }))
];

var results = await client.SubmitBatchAsync(plan, ct);
foreach (var result in results)
    Console.WriteLine($"{result.CommandId} {result.Target} {result.Status} {result.Receipt?.Revision}");
```

正常返回时，控制台按输入顺序打印两行，依次是命令号、原定目标、状态和回执修订。若两项都是 `Succeeded`，重新查询角色列表，核对文档 ID 仍是 `snapshot.DocumentId`，并确认同一 `objectId` 的 `name` 为 `Artist`。示例不会打印角色名称。

## 如果只执行了部分计划

`SubmitBatchAsync` 先复制计划，检查空项、命令号、名称、目标文档 ID 和请求权限等。缺少必填项会在发送首条命令前抛出参数异常。载荷仍可能在执行到该项时才被拒绝。

客户端按顺序逐条发送版本化的 `command.submit`，遇到第一条未成功的命令就停止。**批次没有整体事务。** 已生效的改名会保留，可在工作区历史中逐条撤销。读取和同值改名不会推进修订。

每项的 `Target` 固定，实际改名后，下一项若仍指向旧修订，可能收到 `RevisionConflict`。后续命令依赖前项结果时，先看回执、核对当前文档，再生成下一段计划。

| `Status` | 如何处理 |
| --- | --- |
| `Succeeded` | 查看 `Receipt`。若 `Receipt.ReplayedFromLedger` 为真，服务返回了原回执。它的 `Revision` 可能已过时。 |
| `Rejected` | 查看 `Receipt.Error`，没有回执时查看 `Failure`。同号换载荷可能触发 `IdempotencyConflict`，即使两个名称去掉首尾空格后相同。重试被拒也不能证明上次没执行。 |
| `Indeterminate` | 等待中取消、失联或回执超出帧长限制时，编辑可能已经生效。回执错误为 `SnapshotResyncRequired`、`Cancelled` 或 `ExecutionFailed` 时也按结果未定处理。保留原命令号，先查回执和工作区。 |
| `NotSubmitted` | 本轮尚未发送。可能在轮到该项前已取消，也可能前一项未成功。先核对已提交的部分。 |

## 断线后核对结果

取出待查项的 `CommandId` 作为 `commandId`。用原调用者身份重新确认连接和权限，确保当前权限覆盖原请求。如果 `ct` 已取消，请换用有效的取消令牌。调用 `await client.GetReceiptAsync(commandId, ct)`。检查返回的 `Status` 字符串。

- `completed` 表示已有回执，检查 `Receipt` 中的成功标志和错误。
- `in_flight` 表示仍在处理，等待后再查。
- `pruned` 表示回执已被清理，`not_found` 表示未查到记录。两者都不能证明命令未执行。

`client.RevisionGuard.LastApplied` 只记录最近观察到的状态。用 `PingAsync` 核对当前文档与修订，再查询角色现值。若已切换工程、服务重启或回执过期，先确认原工程中的结果，无法确认时不要重发。回执过大时，不要靠重发命令取回它。

自动重试默认关闭。只有通过通道工厂创建客户端并把 `YukioriCommandClientOptions.MaxIdempotentRetryAttempts` 设为正数，`SubmitAsync` 才会对可重试的 `TransportClosed` 或 `ServerShuttingDown` 有限重连，沿用原命令号。批次本身不会再重试。

[集成测试](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/tests/Mda.Integration.Tests/Commands/HostCommandIpcEndToEndTests.Batch.cs) 使用同一宿主的真实命令、查询、事件和历史，演示撤权、断线及切档后的处理。

要让外部工具按各自的授权调用命令，见[在命令宿主中接入 MCP](mcp-command-host.md)。
