using DotNetDebugger.Engine.Models;
using DotNetDebugger.Engine.Session;
using DotNetDebugger.Session.Models;

namespace DotNetDebugger.Session;

/// <summary>
/// 消费 DebugSession 的 DebugEvent 流，维护线程安全的最新状态快照（供 debug_wait/debug_frame 等查询工具读取，
/// 不等停）。后台任务从 session.Events 读取，更新 CurrentState/LastStop。
/// </summary>
public sealed class SessionEventBuffer : IAsyncDisposable
{
    private readonly object _gate = new();
    private DebugSessionState _state = DebugSessionState.None;
    private StopContext? _lastStop;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _lifetimeToken;
    private Task? _consumer;
    private DebugSession? _session;
    private int _disposed;
    private int _skippedExceptionCount;
    private string? _lastSkippedExceptionType;
    private readonly List<TraceHitPayload> _traces = new();
    private int _tracesDropped;
    private int _conditionFailedCount;
    private int _lastConditionFailedBreakpointId;
    private string? _lastConditionFailedError;

    public SessionEventBuffer() => _lifetimeToken = _cts.Token;

    /// <summary>trace 轨迹环形上限（条）：超出丢最旧（进程内轨迹，防 token 失控）。</summary>
    public const int MaxTraces = 100;

    public DebugSessionState CurrentState { get { lock (_gate) return _state; } }
    public StopContext? LastStop { get { lock (_gate) return _lastStop; } }
    public int StoppedThreadId => LastStop?.ThreadId ?? -1;

    /// <summary>当前断点快照（引擎事件驱动更新；无会话/未变更过为空）。</summary>
    public IReadOnlyList<BreakpointSnapshot> CurrentBreakpoints { get { lock (_gate) return _breakpoints; } }

    /// <summary>
    /// 取走自上次消费以来被异常过滤器跳过的异常统计（次数 + 最近类型），并清零。
    /// 「期间」语义由消费方驱动：debug_wait 每次调用时取走，向 agent 反馈
    /// 「过滤器在工作、不命中」——防「设错类型名导致断点永不命中」的静默空等。
    /// </summary>
    public (int Count, string? LastType) ConsumeSkippedExceptions()
    {
        lock (_gate)
        {
            var result = (_skippedExceptionCount, _lastSkippedExceptionType);
            _skippedExceptionCount = 0;
            _lastSkippedExceptionType = null;
            return result;
        }
    }

    /// <summary>当前未读取的 trace 轨迹条数（debug_breakpoint(action=list) 展示用，不消费）。</summary>
    public int PendingTraceCount { get { lock (_gate) return _traces.Count; } }

    /// <summary>
    /// 取走自上次消费以来「断点条件求值失败」统计（P7：次数 + 最近断点 id + 最近错误），并清零。
    /// consume 式（P2 skipped 同款）：debug_wait 每次调用取走，向 agent 反馈
    /// 「条件写错/变量不可见导致永不命中」——防静默空等。真性 false（条件正常但不成立）不计数。
    /// </summary>
    public (int Count, int BreakpointId, string? LastError) ConsumeConditionFailures()
    {
        lock (_gate)
        {
            var result = (_conditionFailedCount, _lastConditionFailedBreakpointId, _lastConditionFailedError);
            _conditionFailedCount = 0;
            _lastConditionFailedBreakpointId = 0;
            _lastConditionFailedError = null;
            return result;
        }
    }

    /// <summary>
    /// 取走全部 trace 轨迹（旧→新）并清空（消费式，防重复吐给 agent）。
    /// 环形丢弃的条数附在 <paramref name="dropped"/>（0=无丢弃）。
    /// </summary>
    public IReadOnlyList<TraceHitPayload> ConsumeTraces(out int dropped)
    {
        lock (_gate)
        {
            var result = _traces.ToList();
            dropped = _tracesDropped;
            _traces.Clear();
            _tracesDropped = 0;
            return result;
        }
    }

    /// <summary>会话快照变化事件（状态或停点变化后触发；订阅方自行切线程）。UI 推送通道，替代轮询。</summary>
    public event Action<DebugSessionState, StopContext?>? SnapshotChanged;

    /// <summary>断点集合变化事件（快照全量；引擎 BreakpointsChanged 事件驱动，替代轮询）。</summary>
    public event Action<IReadOnlyList<BreakpointSnapshot>>? BreakpointsChanged;

    private IReadOnlyList<BreakpointSnapshot> _breakpoints = [];

    /// <summary>事件历史环形上限（条）：供 debug_timeline 复盘用；含 EngineLog，超限丢最旧（V3）。</summary>
    public const int MaxHistory = 500;

    private readonly Queue<DebugEvent> _history = new();
    private long _historyEvictedCount;

    /// <summary>事件历史快照（旧→新；debug_timeline 事件源）。</summary>
    public IReadOnlyList<DebugEvent> SnapshotHistory() => SnapshotHistory(out _);

    /// <summary>同一时点的历史快照和已淘汰的全部事件数。</summary>
    public IReadOnlyList<DebugEvent> SnapshotHistory(out long evictedCount)
    {
        lock (_gate)
        {
            evictedCount = _historyEvictedCount;
            return _history.ToArray();
        }
    }

    /// <summary>后台消费事件流（生产路径；fire-and-forget，语义同现状）。</summary>
    public void Start(DebugSession session)
    {
        _session = session;
        _consumer = Task.Run(async () =>
        {
            try
            {
                await foreach (var e in session.Events.WithCancellation(_lifetimeToken))
                {
                    OnEvent(e);
                }
            }
            catch (OperationCanceledException) { }
            catch { /* 会话关闭后事件流结束 */ }
        });
    }

    /// <summary>同步喂入事件序列（internal，纯内存测试用：遍历即 OnEvent，返回后断言无竞态）。</summary>
    internal void Feed(IEnumerable<DebugEvent> events)
    {
        foreach (var e in events) OnEvent(e);
    }

    /// <summary>
    /// 等待进程到达停点（Stopped）、退出（Exited）或会话断开（Detached——终态，防断开后干等到超时）。
    /// 只返回与引擎序号相同的当前停点。退出、断开、超时或事件缓冲关闭返回 null。
    /// 取消显式传播 <see cref="OperationCanceledException"/>，与超时 null 区分——debug_wait 据此不把客户端取消误报成「等待未停」。
    /// </summary>
    public async Task<StopContext?> WaitForStopAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Continue 已在泵上生效时，消费端可能还没读到 Running，旧停点不能满足本次等待。
        bool Ready(DebugSessionState state, StopContext? stop) =>
            state is DebugSessionState.Exited or DebugSessionState.Detached ||
            (state == DebugSessionState.Stopped && (_session is null || stop?.StopSerial == _session.StopSerial));
        void OnSnapshot(DebugSessionState state, StopContext? stop)
        {
            if (Ready(state, stop))
                tcs.TrySetResult();
        }
        SnapshotChanged += OnSnapshot;
        try
        {
            lock (_gate)
            {
                if (_lifetimeToken.IsCancellationRequested) return null;
                if (Ready(_state, _lastStop))
                    return _state == DebugSessionState.Stopped ? _lastStop : null;
            }
            using var closed = _lifetimeToken.Register(() => tcs.TrySetResult());
            try { await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
            ct.ThrowIfCancellationRequested();
            if (_lifetimeToken.IsCancellationRequested) return null;
            lock (_gate)
                return _state == DebugSessionState.Stopped && Ready(_state, _lastStop) ? _lastStop : null;
        }
        finally
        {
            SnapshotChanged -= OnSnapshot;
        }
    }

    private void OnEvent(DebugEvent e)
    {
        DebugSessionState prevState;
        StopContext? prevStop;
        lock (_gate) { prevState = _state; prevStop = _lastStop; }
        AppendHistory(e);

        switch (e.Kind)
        {
            case DebugEventKind.SessionStateChanged:
                if (e.Payload is SessionStateChangedPayload sp)
                    lock (_gate) _state = sp.State;
                break;
            case DebugEventKind.BreakpointHit:
                if (e.Payload is BreakpointHitPayload bp)
                {
                    lock (_gate)
                    {
                        _state = DebugSessionState.Stopped;
                        _lastStop = new StopContext(e.UtcTimestamp, e.Kind, bp.ThreadId, bp.TopFrame,
                            $"breakpoint {bp.BreakpointId}", bp.BreakpointId, StopSerial: bp.StopSerial);
                    }
                }
                break;
            case DebugEventKind.StepCompleted:
                if (e.Payload is StepCompletedPayload sc)
                {
                    lock (_gate)
                    {
                        _state = DebugSessionState.Stopped;
                        _lastStop = new StopContext(e.UtcTimestamp, e.Kind, sc.ThreadId, sc.TopFrame, sc.Reason,
                            StopSerial: sc.StopSerial);
                    }
                }
                break;
            case DebugEventKind.ExceptionHit:
                if (e.Payload is ExceptionHitPayload ex)
                {
                    lock (_gate)
                    {
                        _state = DebugSessionState.Stopped;
                        _lastStop = new StopContext(e.UtcTimestamp, e.Kind, ex.ThreadId, ex.TopFrame,
                            $"exception {ex.ExceptionType}", Message: ex.Message, StopSerial: ex.StopSerial);
                    }
                }
                break;
            case DebugEventKind.ExceptionSkipped:
                // 过滤器跳过的异常：不计状态/停点，只累计给 debug_wait 的不命中反馈
                if (e.Payload is ExceptionSkippedPayload sk)
                {
                    lock (_gate)
                    {
                        _skippedExceptionCount++;
                        _lastSkippedExceptionType = sk.ExceptionType;
                    }
                }
                break;
            case DebugEventKind.TraceHit:
                // trace 断点命中：折叠进环形轨迹（不停进程），debug_wait 批量消费
                if (e.Payload is TraceHitPayload th)
                {
                    lock (_gate)
                    {
                        if (_traces.Count >= MaxTraces)
                        {
                            _traces.RemoveAt(0);
                            _tracesDropped++;
                        }
                        _traces.Add(th);
                    }
                }
                break;
            case DebugEventKind.BreakpointConditionFailed:
                // P7 条件求值失败：不计状态/停点，只累计给 debug_wait 的不命中反馈
                if (e.Payload is BreakpointConditionFailedPayload cf)
                {
                    lock (_gate)
                    {
                        _conditionFailedCount++;
                        _lastConditionFailedBreakpointId = cf.BreakpointId;
                        _lastConditionFailedError = cf.Error;
                    }
                }
                break;
            case DebugEventKind.BreakpointsChanged:
                if (e.Payload is BreakpointsChangedPayload bpc)
                {
                    lock (_gate) _breakpoints = bpc.Breakpoints;
                    BreakpointsChanged?.Invoke(bpc.Breakpoints);
                }
                break;
        }

        DebugSessionState nextState;
        StopContext? nextStop;
        lock (_gate) { nextState = _state; nextStop = _lastStop; }
        if (nextState != prevState || !ReferenceEquals(nextStop, prevStop))
            SnapshotChanged?.Invoke(nextState, nextStop);
    }

    /// <summary>把关键事件追加进历史环形（与状态折叠同锁串行，不新增后台任务）。TraceHit 存原 DebugEvent
    /// （载荷对象引用共享，非复制字符串；_traces 消费式语义不动——双轨并存）。</summary>
    private void AppendHistory(DebugEvent e)
    {
        if (!IsHistoryKind(e.Kind)) return;
        lock (_gate)
        {
            _history.Enqueue(e);
            while (_history.Count > MaxHistory)
            {
                _history.Dequeue();
                _historyEvictedCount++;
            }
        }
    }

    private static bool IsHistoryKind(DebugEventKind k) => k is
        DebugEventKind.SessionStateChanged or DebugEventKind.BreakpointHit or
        DebugEventKind.StepCompleted or DebugEventKind.ExceptionHit or
        DebugEventKind.ExceptionSkipped or DebugEventKind.ExceptionObserved or
        DebugEventKind.TraceHit or DebugEventKind.EngineLog;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        if (_consumer is not null)
        {
            try { await _consumer; } catch { }
        }
        _cts.Dispose();
    }
}
