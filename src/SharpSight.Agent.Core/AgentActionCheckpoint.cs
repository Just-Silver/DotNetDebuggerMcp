namespace SharpSight.Agent.Core;

/// <summary>
/// 动作执行阶段的取消/绝对截止复核。只在进入应用回调（命令属性 Getter、CanExecute、Execute）之前使用：
/// 进入应用代码后不能承诺中断，超时或取消只停止等待；已进入 Execute 的请求不得再宣称未执行。
/// </summary>
public static class AgentActionCheckpoint
{
    /// <summary>请求是否已取消或超过绝对截止时间（与检查时的服务端时钟比较）。</summary>
    public static bool IsExpired(DateTime deadlineUtc, CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested || DateTime.UtcNow >= deadlineUtc;

    /// <summary>
    /// 在进入应用回调前复核；命中时抛出可信任的 <see cref="AgentOutcome.NotExecuted"/>，
    /// 表示尚未越过下一边界（例如尚未调用 Execute）。
    /// </summary>
    public static void ThrowIfExpired(DateTime deadlineUtc, CancellationToken cancellationToken, string message)
    {
        if (!IsExpired(deadlineUtc, cancellationToken)) return;
        throw new AgentOperationException(AgentOutcome.NotExecuted, message);
    }
}
