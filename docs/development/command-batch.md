---
title: C# 无界面批处理
---

# 从 C# 无界面批处理调用工作区命令

在已有的 `HostCommandIpcService` 上使用已通过 `ConnectAsync` 认证的 `YukioriCommandClient`。批处理不启动服务，不创建身份，也不改变 MDA 的默认启动行为。宿主应显式限制会话权限。每项还要指定非空的请求权限，服务端逐条核验。MCP 的对端授权与确认仍走原桥。

以下示例假设已从当前文档查询得到角色 `actorId`。把针对同一快照的两条命令保存到本次作业的计划中。调用方应在首次发送前保存命令号和输入，避免重试时重新生成。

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

每项通过版本化 `command.submit` 顺序提交，沿用客户端的有限重连策略。批次没有整体事务。每条有效编辑各自进入历史，后续失败不会撤销此前编辑。所有项都按计划中的工程和修订提交。读取和同值改名不推进修订。如后续操作取决于实际结果，先取回执并核对当前文档，再生成下一段计划。

列表按输入位置返回。命令号、名称、工程或权限缺失等计划错误在首条发送前抛出参数异常。正常返回时按下表处理。

| 状态 | 处理 |
| --- | --- |
| `Succeeded` | 读取 `Receipt`。原回执重放时 `ReplayedFromLedger` 为真。当前工程以 `PingAsync` 或 `RevisionGuard` 为准。 |
| `Rejected` | 本次请求被拒。查 `Receipt.Error` 或 `Failure`。同号异载荷可能冲突，即使改名后的显示值相同。拒绝重试不能证明此前未提交。 |
| `Indeterminate` | 取消等待、失联、超帧或执行结果无法确认。保留原号，按原身份和权限查 `GetReceiptAsync` 与工作区状态。回执超帧、过期或服务重启后切勿盲目重发。 |
| `NotSubmitted` | 本轮尚未发送。开始前已取消，或前项未成功。 |

[集成测试](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/tests/Mda.Integration.Tests/Commands/HostCommandIpcEndToEndTests.Batch.cs) 使用同一宿主的真实命令、查询、事件和历史，演示撤权、断线及切档后的处理。
