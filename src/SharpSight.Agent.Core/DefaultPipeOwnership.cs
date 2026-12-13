namespace SharpSight.Agent.Core;

/// <summary>
/// 默认管道（未显式指定 PipeName 时的 <c>sharpsight.agent.&lt;pid&gt;</c>）的进程级所有权。
/// 不同 AssemblyLoadContext 各自加载一份 Core 时静态字段不共享，但 AppDomain 及其数据槽由
/// CoreLib 持有、跨 ALC 是同一实例，因此把所有权记在数据槽里，保证同一进程只有一个默认 Agent。
/// </summary>
internal sealed class DefaultPipeOwnership : IDisposable
{
    private const string SlotName = "SharpSight.Agent.Core.DefaultPipeOwnership";

    private readonly string _ownerId = Guid.NewGuid().ToString("N");
    private int _released;

    private DefaultPipeOwnership()
    {
    }

    /// <summary>取得默认管道所有权；本进程已有 Agent 持有时返回 null。</summary>
    public static DefaultPipeOwnership? TryAcquire()
    {
        // 锁对象必须跨 ALC 同一实例：AppDomain 由 CoreLib 提供，各 ALC 看到的是同一个对象。
        var domain = AppDomain.CurrentDomain;
        lock (domain)
        {
            if (domain.GetData(SlotName) is string) return null;
            var ownership = new DefaultPipeOwnership();
            domain.SetData(SlotName, ownership._ownerId);
            return ownership;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        var domain = AppDomain.CurrentDomain;
        lock (domain)
        {
            if (domain.GetData(SlotName) is string current
                && string.Equals(current, _ownerId, StringComparison.Ordinal))
                domain.SetData(SlotName, null);
        }
    }
}
