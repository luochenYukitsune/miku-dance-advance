# 实时名单故障后重建

把 [RosterLog.cs](RosterLog.cs) 加入已引用 Yukiori 实时场景和物理组件的 .NET 10 宿主。它是可选的源码示例。一个所有者串行调用，甲常驻，乙可用同一 ID 反复加入。两组角色、动作和布局在整个恢复期保持不变，工厂每次返回独占的全新刚体后端。本例从第 0 帧、零重力开始。

```csharp
using System;
using System.Numerics;
using System.Threading;
using Yukiori.Application;
using Yukiori.Examples.RosterRecovery;
using Yukiori.Physics.Bepu;
using static Yukiori.Examples.RosterRecovery.RosterLog;

public static class Playback
{
    public static void Run(EditableSceneObject a, SceneActorMotion motionA,
        EditableSceneObject b, SceneActorMotion motionB, CancellationToken token,
        CancellationToken recoveryToken, Action<Exception> report)
    {
        var log = new RosterLog(a, motionA, b, motionB,
            () => new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null), capacity: 12);
        try
        {
            log.Send(log.Current, new Call(Op.Join, 1), token);
            log.Send(log.Current, new Call(Op.Warm), token);
            log.Send(log.Current, new Call(Op.Kick, 1, X: 1.5f), token);
            log.Send(log.Current, new Call(Op.Advance, Seconds: 1d / 120), token);
        }
        catch (Exception error) when (log.NeedsRecovery)
        {
            report(error);
            log.Recover(recoveryToken);
            // 此时可用 log.Frame 继续显示。失败的输入是否重新提交由调用方决定。
        }
        finally
        {
            log.Dispose();
            foreach (var error in log.CleanupFailures) report(error);
        }
    }
}
```

- 准备输入时保存 `Current`，提交时传回原修订。第 n 次成功加入用 `Join, n`，`Leave` 和 `Kick` 用当前代号。冲量仅沿世界 X 施给乙的 0 号刚体。`Warm` 预热一步，`Advance` 单位为秒。容量按成功调用数计，满后拒绝新输入。
- 普通拒绝不会触发恢复。活动世界故障时自动关场，`FaultCause` 保留最近一次活动故障，`Frame` 仍为最后好照。恢复从头重做所有正常返回的调用，包含零秒和不足一步的推进。每次重建使用自己的令牌，提交前检查取消。
- 上例在恢复失败时上抛并结束。若要重试，在关闭宿主前捕获重建错误，保留日志对象，再以新令牌调用 `Recover`。失败候选已退役。清理错误单列在 `CleanupFailures`，报告函数应不抛错。成功后旧修订失效。示例不保存跨进程存档，不支持并发或任意跳转。
