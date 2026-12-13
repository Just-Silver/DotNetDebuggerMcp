using Avalonia.Logging;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>
/// 运行时日志采集通道：用公开 <see cref="ILogSink"/> 包装 <see cref="Logger.Sink"/>，被动观察
/// **实际送达包装器** 的日志，只保留原始模板与有界类型化标量参数，不保存任意对象引用；
/// 展示文本由历史查询时从原始模板渲染。
/// </summary>
/// <remarks>
/// <para>安装协议（与绑定采集器共用 <see cref="AvaloniaBindingLogCapture.SinkGate"/> 与
/// <see cref="IOwnedLogSink"/> 链约定，单链单闸，不另起第二处写槽点）：全局槽只在首次成功 Start 写一次
/// （必须处于应用写入协调的窗口内），此后任何 Start/Stop 都不再写 <see cref="Logger.Sink"/>——
/// 被应用替换/包装后按槽位事实如实报告，绝不抢占应用的后续写入、不恢复外部新值。</para>
/// <para>启用裁决：IsEnabled 完全委托原消费者链（绝不自行放行、不写任何授权槽），因此原 sink 未启用的
/// (级别,区域) 框架不构造、本通道也观察不到；Log 只在实际送达时记录后再原样转发，转发语义与安装前逐位一致。</para>
/// <para>应用未启用日志 sink（Logger.Sink 为 null）时不安装新消费者：安装窗口保持未消费，
/// 下次 start 时应用已启用才安装；状态如实报 Unavailable。</para>
/// <para>边界：Logger.Sink 是普通静态可写属性（Avalonia 11.3.0/12.0.0/12.2.1 均无 CAS、无事件），
/// 安装只能靠私有锁加引用比对，无法与外部并发写原子协商；遇到不透明链路（应用自定义包装在最外层
/// 或整体替换）只报 Replaced/Unknown，不猜测链路。停止只断开采集引用（Detach），包装器留在链上
/// 继续按原 sink 过滤转发，同一包装器跨启停/代次复用不叠层。</para>
/// </remarks>
internal sealed class AvaloniaRuntimeLogCollector : IAgentRuntimeLogCollector
{
    private const string StatusActive = "Active";
    private const string StatusInactive = "Inactive";
    private const string StatusReplaced = "Replaced";
    private const string StatusUnavailable = "Unavailable";
    private const string ChannelLoggerSink = "Logger.Sink";
    private const string CoverageIdle =
        "未启动；启动后包装 Logger.Sink 被动观察实际送达的日志（原始模板与类型化标量参数），不改变原 sink 的启用决定";
    private const string CoverageNoSink =
        "启动时 Logger.Sink 为空（应用未启用日志 sink）：不安装新消费者、无可观察内容；应用之后启用需再次 start";
    private const string CoverageNone = "None";
    private const string CoverageVerified = "实际送达原 sink 的日志（原始模板与类型化标量参数），启用裁决保持原 sink";
    private const string CoverageUnknown = "Unknown";
    private const string CoverageOccupied =
        "包装器正被另一运行时日志采集实例观察（同进程单通道）；其停止后再次 start 可重试";

    private Sink? _sink;   // 首次成功 Start 才创建或复用槽内同组件包装器
    private readonly AgentRuntimeLogHistory _history = new();
    // 提交闸门：安全文本构造完之后、入库之前在本锁内复核仍为当前采集者；Stop 在同一锁撤销。
    // 专用小锁，绝不包住可能触发日志的采集段，也不与安装锁 SinkGate 嵌套。
    private readonly object _commitGate = new();
    private bool _recording;              // commitGate 内读写
    private bool _started;                // SinkGate 内读写
    private long _captureFailures;
    private volatile bool _installedOnce;
    private DateTimeOffset? _startedAtUtc; // 安装锁内读写

    public AgentRuntimeLogHistory History => _history;

    /// <summary>按槽位事实与所有权实时计算；可在后台线程读取，不依赖 Dispatcher。</summary>
    public AgentRuntimeLogState GetState()
    {
        lock (AvaloniaBindingLogCapture.SinkGate)
        {
            if (!_installedOnce)
            {
                var coverage = _startedAtUtc is null ? CoverageIdle : CoverageNoSink;
                return _started
                    ? new AgentRuntimeLogState(StatusUnavailable, ChannelLoggerSink, WithFailureHint(CoverageNoSink), _startedAtUtc)
                    : new AgentRuntimeLogState(StatusInactive, ChannelLoggerSink, WithFailureHint(coverage), _startedAtUtc);
            }

            // 槽位事实优先（含停止后被应用替换/包装的情形）：沿本组件已知包装器纯读遍历到第一个
            // 不透明 sink——已知链内可达自己即事实成立；链路不可见如实 Replaced/Unknown。
            if (!SlotHoldsCollector())
                return new AgentRuntimeLogState(StatusReplaced, ChannelLoggerSink,
                    WithFailureHint(CoverageUnknown), _startedAtUtc);

            // 独占占用事实：复用的包装器正被另一活跃实例观察时如实报占用（不抢占、不误报 Active）。
            var active = _sink!.ActiveOwner;
            if (_started && active is not null && !ReferenceEquals(active, this))
                return new AgentRuntimeLogState(StatusUnavailable, ChannelLoggerSink,
                    WithFailureHint(CoverageOccupied), _startedAtUtc);

            // 所有权判等：共享包装器被新 Agent 代次接管后，旧代不得据共享状态误报 Active。
            if (_sink.IsObservingFor(this))
                return new AgentRuntimeLogState(StatusActive, ChannelLoggerSink,
                    WithFailureHint(CoverageVerified), _startedAtUtc);
            return new AgentRuntimeLogState(StatusInactive, ChannelLoggerSink,
                WithFailureHint(CoverageNone), _startedAtUtc);
        }
    }

    private string WithFailureHint(string coverage)
    {
        var failures = Interlocked.Read(ref _captureFailures);
        return failures == 0 ? coverage : $"{coverage}；采集异常 {failures} 次（已隔离，转发不受影响）";
    }

    /// <summary>
    /// 沿本组件已知包装器纯读遍历：已知链内可达自己返回 true；第一个不透明 sink 出现即停止并返回 false。
    /// 不加任何锁（安装锁内调用）。
    /// </summary>
    private bool SlotHoldsCollector()
    {
        ILogSink? current = Logger.Sink;
        while (current is IOwnedLogSink owned)
        {
            if (ReferenceEquals(current, _sink)) return true;
            current = owned.Previous;
        }
        return false;
    }

    internal void RecordCaptureFailure() => Interlocked.Increment(ref _captureFailures);

    public void Start()
    {
        lock (AvaloniaBindingLogCapture.SinkGate)
        {
            // 同代重复 Start：按所有权判等幂等。
            if (_started && _sink is { } attached && attached.IsObservingFor(this)) return;

            if (!_installedOnce)
            {
                if (Logger.Sink is null)
                {
                    // 应用未启用日志 sink：不安装新消费者（不因诊断改写 Logger.Sink），留待下次 start。
                }
                else
                {
                    // 全局槽的唯一一次写入窗口：复用仍在槽内的同组件惰性包装器（不叠新层），
                    // 否则包装当前链顶；此后永远不再写回（禁止抢占应用对槽位的写入）。
                    _sink = Logger.Sink as Sink ?? new Sink();
                    if (!ReferenceEquals(Logger.Sink, _sink))
                    {
                        _sink.Previous = Logger.Sink;
                        Logger.Sink = _sink;
                    }
                    _installedOnce = true;
                }
            }
            if (_installedOnce)
            {
                // 独占守卫：复用的包装器正被另一活跃实例观察时不得抢占 owner（GetState 如实报占用，
                // 其停止后再次 start 可重试）；无主或本实例持有时正常接管/幂等。
                var active = _sink!.ActiveOwner;
                if (active is null || ReferenceEquals(active, this)) _sink.Attach(this);
            }
            _started = true;
            _startedAtUtc ??= DateTimeOffset.UtcNow;
        }
        // 接管完成后再开门：晚于 Stop 的跨线程记录不会在 Stop 应答后补入库。
        lock (_commitGate) { _recording = _installedOnce && _sink is not null && _sink.IsObservingFor(this); }
    }

    public void Stop()
    {
        // 先在提交闸门内撤销（同锁），再断开采集引用：Stop 应答后任何线程的晚到记录都进不了历史。
        lock (_commitGate) { _recording = false; }
        lock (AvaloniaBindingLogCapture.SinkGate)
        {
            _started = false;
            // 只断开采集引用、不写全局槽：包装器留在链上继续按原 sink 过滤转发；
            // 槽位已被应用替换时 GetState 如实报 Replaced。所有权判等：旧代 Stop 不清新代 owner。
            _sink?.Detach(this);
        }
    }

    private void TryRecord(LogEventLevel level, string area, object? source,
        string messageTemplate, object?[]? propertyValues)
    {
        // 只传原始模板与参数：入库时立即收敛为有界类型化标量，展示文本由历史查询时渲染。
        var signal = new AgentRuntimeLogSignal(level.ToString(), area, messageTemplate ?? string.Empty,
            propertyValues, SourceNameOf(source));

        // 提交闸门：入库之前在本锁内复核仍为当前采集者；捕获只读取已传入的参数标量，
        // 不触框架属性。Stop 应答后任何线程的晚到记录都进不了历史。
        lock (_commitGate)
        {
            if (!_recording) return;
            var sink = _sink;
            if (sink is null || !ReferenceEquals(sink.OwnerSnapshot, this)) return;
            _history.Record(signal);
        }
    }

    /// <summary>日志来源对象只取类型名（元数据，不调用 ToString、不保留引用）；读取失败置 null。</summary>
    private static string? SourceNameOf(object? source)
    {
        try { return source?.GetType().Name; }
        catch (Exception) { return null; }
    }

    private sealed class Sink : ILogSink, IOwnedLogSink
    {
        private AvaloniaRuntimeLogCollector? _owner;
        private ILogSink? _previous;
        private volatile bool _observing;

        public ILogSink? Previous
        {
            get => Volatile.Read(ref _previous);
            set => Volatile.Write(ref _previous, value);
        }

        /// <summary>提交闸门内用的一次原子 owner 快照（代次接管/停止的判等依据）。</summary>
        public AvaloniaRuntimeLogCollector? OwnerSnapshot => Volatile.Read(ref _owner);

        /// <summary>当前活跃观察者（仅观察态）；独占占用判等只读，不作写入。</summary>
        public AvaloniaRuntimeLogCollector? ActiveOwner
            => _observing ? Volatile.Read(ref _owner) : null;

        /// <summary>所有权判等：包装器上只认当前 owner，旧代次不得读/清新代状态。</summary>
        public bool IsObservingFor(AvaloniaRuntimeLogCollector owner)
            => _observing && ReferenceEquals(_owner, owner);

        public void Attach(AvaloniaRuntimeLogCollector owner)
        {
            _owner = owner;
            _observing = true;
        }

        public void Detach(AvaloniaRuntimeLogCollector owner)
        {
            if (!ReferenceEquals(_owner, owner)) return;
            _observing = false;
            // 立刻放弃 owner：留在应用链路里的包装器不得继续持有采集器（及目标对象图）。
            Volatile.Write(ref _owner, null);
        }

        /// <summary>被动启用：完全委托原消费者链，绝不自行放行、不写任何授权槽。</summary>
        public bool IsEnabled(LogEventLevel level, string area)
            => Previous?.IsEnabled(level, area) == true;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
            => LogCore(level, area, source, messageTemplate, null);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
            => LogCore(level, area, source, messageTemplate, propertyValues);

        private void LogCore(LogEventLevel level, string area, object? source, string messageTemplate, object?[]? propertyValues)
        {
            var owner = _owner;
            if (_observing && owner is not null)
            {
                try { owner.TryRecord(level, area, source, messageTemplate, propertyValues); }
                catch (Exception) { owner.RecordCaptureFailure(); }   // 采集异常隔离，绝不影响转发
            }
            // 实际送达即转发：启用裁决已在 IsEnabled 沿链完成（含上层采集通道的裁决），这里原样透传。
            var previous = Previous;
            if (previous is null) return;
            if (propertyValues is null) previous.Log(level, area, source, messageTemplate);
            else previous.Log(level, area, source, messageTemplate, propertyValues);
        }
    }
}

/// <summary>
/// Avalonia 运行时日志采集通道：惰性创建并复用同一实例；启停由 runtime-logs 动作显式驱动，
/// 服务端 dispose 会在后台线程调用 Stop（线程安全、不依赖 Dispatcher）。
/// </summary>
public sealed partial class AvaloniaAgentTarget
{
    private readonly object _runtimeLogsGate = new();
    private AvaloniaRuntimeLogCollector? _runtimeLogs;

    public IAgentRuntimeLogCollector? RuntimeLogs
    {
        get
        {
            lock (_runtimeLogsGate)
                return _runtimeLogs ??= new AvaloniaRuntimeLogCollector();
        }
    }
}
