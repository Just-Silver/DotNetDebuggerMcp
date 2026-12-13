namespace SharpSight.Agent.Core;

/// <summary>
/// 框架适配层：Core 只负责管道、发现与串行化，具体树/动作/输入/截图由 WPF/Avalonia Agent 实现。
/// 涉及 UI 的操作必须经 <see cref="RunOnUiAsync{T}"/> 在框架 UI 线程执行。
/// </summary>
public interface IAgentTarget
{
    AgentCapabilities Capabilities { get; }

    /// <summary>当前主窗口标题；可为 null（尚未创建主窗口）。</summary>
    string? MainWindowTitle { get; }

    /// <summary>在框架 UI 线程执行；排队/执行前必须重新检查绝对截止时间与取消状态。</summary>
    Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken);

    /// <summary>
    /// 框架 Dispatcher 是否已进入或完成终结（shutdown）。进入终结后 UI 线程不会再处理业务投递，
    /// 被中止的退订投递意味着订阅不可能再触发；拿不到该证据时退订一律按失败保留观察名额。
    /// </summary>
    bool UiDispatcherShuttingDown => false;

    /// <summary>
    /// 属性观察名额与待清理所有权的共享范围：同一框架 Dispatcher 上启停的多个 Agent 代次
    /// 必须共享同一份限额，否则循环启停会在同一控件上累积真实订阅。默认自身（按目标隔离）。
    /// </summary>
    object ObservationScope => this;

    AgentFindResult Find(AgentFindRequest request);

    AgentActionResult Action(AgentActionRequest request);

    /// <summary>
    /// 动作执行入口：<paramref name="deadlineUtc"/>/<paramref name="cancellationToken"/> 供框架在进入
    /// 应用回调前复核。默认实现给只实现 <see cref="Action(AgentActionRequest)"/> 的目标补一次入口检查；
    /// 框架实现应在 CanExecute 前后再设检查点。进入应用代码后不能承诺中断，超时/取消只停止等待。
    /// </summary>
    AgentActionResult Action(AgentActionRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        AgentActionCheckpoint.ThrowIfExpired(deadlineUtc, cancellationToken,
            "请求在进入动作前已取消或超过绝对截止时间，未执行。");
        return Action(request);
    }

    AgentInputResult Input(AgentInputRequest request);

    AgentGetResult Get(AgentGetRequest request);

    AgentHitTestResult HitTest(AgentHitTestRequest request)
        => throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持框架坐标命中测试。");

    AgentWheelEventResult WheelEvent(AgentWheelEventRequest request)
        => throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持坐标滚轮路由事件。");

    AgentBindingDiagnosticResult InspectBinding(AgentBindingRequest request)
        => throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持属性级绑定诊断。");

    AgentBindingUpdateResult UpdateBinding(AgentBindingUpdateRequest request)
        => throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持单独请求绑定更新。");

    AgentPropertyObservation StartPropertyWatch(AgentPropertyWatchRequest request)
        => throw new AgentOperationException(AgentOutcome.Unsupported, "当前 Agent 不支持属性变化观察。");

    /// <summary>可选的进程内绑定错误历史采集通道。</summary>
    IAgentBindingErrorCollector? BindingErrors => null;

    /// <summary>可选的进程内运行时日志采集通道。</summary>
    IAgentRuntimeLogCollector? RuntimeLogs => null;

    AgentScreenshotResult Screenshot(AgentScreenshotRequest request);
}

public sealed class AgentServerOptions
{
    /// <summary>发现目录覆盖；null 使用默认目录。</summary>
    public string? DiscoveryDirectory { get; init; }

    /// <summary>诊断日志（只应写 stderr/调试输出，不得写 stdout 影响宿主协议）。</summary>
    public Action<string>? Log { get; init; }

    /// <summary>管道名覆盖（测试用；生产默认 <c>sharpsight.agent.&lt;pid&gt;</c>）。</summary>
    public string? PipeName { get; init; }

    /// <summary>单连接待处理请求上限；超过时明确拒绝而不是阻塞 reader（保证 cancel/断线仍可处理）。</summary>
    public int MaxPendingRequests { get; init; } = 32;

    /// <summary>已认证连接在无排队/执行中请求时的空闲超时；到时关闭连接释放资源。</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>单次响应写入的上限等待；客户端不读或网络卡住时避免 worker 永久阻塞。</summary>
    public TimeSpan ResponseWriteTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>启动时等待首个命名管道实例创建完成的超时；&lt;= 0 使用默认 3 秒。</summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromMilliseconds(AgentProtocol.HandshakeTimeoutMs);

    /// <summary>
    /// 同一连接内记住已完成请求 Id 的上限（默认 256）。超过后最旧 Id 可再次使用；
    /// 去重只保证当前连接内有界，不承诺跨连接 exactly once。
    /// </summary>
    public int MaxRememberedRequestIds { get; init; } = 256;
}
