using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Logging;
using Avalonia.Threading;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>
/// 持续绑定错误采集通道：用公开 <see cref="ILogSink"/> 包装 <see cref="Logger.Sink"/>，
/// 把 <see cref="LogArea.Binding"/> 的 Warning 及以上日志按固定模板的结构参数固化为
/// <see cref="AgentBindingErrorSignal"/>。不保存 message 原文、异常消息或任意 ToString；
/// 路径与失败位置只取框架公开日志模板已给的字符串参数，仅受长度上限约束。
/// Reason 只取有限分类常量，其余如实归 Unknown。
/// </summary>
/// <remarks>
/// <para>安装协议（竞态分析见 .review/phase-01-r1-binding/LOG_SINK_LIFECYCLE.md）：
/// 全局槽只在首次 Start 写一次，且必须处于应用写入协调的窗口内；写入前后按槽位引用比对观测安装期间的替换。
/// 此后任何 Start/Stop 都不再写 <see cref="Logger.Sink"/>——被应用替换后按槽位事实如实报告，
/// 绝不抢占应用的后续写入。</para>
/// <para>停止只断开采集引用（Detach），包装器留在链上继续按原 sink 自己的过滤转发；
/// 同一包装器跨启停复用，不累积 wrapper/link。Start/Stop/GetState 均不依赖 Dispatcher，
/// 服务端 dispose 在后台停机线程调用 Stop 也安全。</para>
/// <para>与 <see cref="AvaloniaBindingLogCapture"/> 共用安装锁：显式更新的同步作用域与常驻采集的
/// 安装/摘除串行化，嵌套时靠引用比对双向摘除，不互相覆盖。</para>
/// <para>转发裁决（按 area/level 分流、按 wrapper/线程隔离的一次性授权）：Binding Warning+ 在采集态
/// IsEnabled 放行并写下「Log 时补问一次」的授权，惰性态（停采仍在链上）IsEnabled 完全恢复原 sink
/// 语义并把原裁决写进授权；进入 Log 先按 (wrapper, level, area, 线程) 匹配并消费授权——正常框架
/// 即时 TryGet→Log 配对下，原 sink 的 IsEnabled 在整条链上恰好被询问一次、裁决原样保留，
/// 状态型采样语义与原应用日志不变；采集态补问的那一次同时保证停采跨界绝不递送原 sink 未启用的
/// 告警。授权缺失、线程不符或被递归写覆盖（已消费）时保守回退为 Log 时过滤一次——宁可对状态型
/// sink 多问一次也不递送未启用告警，该退化只出现在跨线程缓存 ParametrizedLogger、直接
/// Logger.IsEnabled 探测与递归覆盖边界。其余 area/level 在 IsEnabled 直接委托、Log 原样透传，
/// 不二次调用原 sink。TryGet 与 Log 是公开分离的两次调用、启停可发生在两者之间，无法原子观察；
/// 链上不透明的外部自定义 wrapper 属于不可观测边界，均写实于 LOG_SINK_LIFECYCLE.md。</para>
/// <para>线程：截断只处理日志模板带来的受控字符串，不读取目标属性；后台线程匹配到模板时仍保存安全结构。</para>
/// 绝不因诊断读取失败丢整条记录。采集异常在 Log 内隔离（计数进状态提示），绝不影响原 sink 转发。</para>
/// <para>惰性包装器按所有权引用判等供 Attach/Detach/GetState：新 Agent 代次重启复用仍在全局槽的
/// 同组件包装器（避免每代叠一层），旧代 Stop/GetState 不会误清或误报新代状态；外部不可见的自定义
/// wrapper 无法复用。StartedAtUtc 为每实例首次采集时间（??=），启停轮换不改写。</para>
/// </remarks>
internal sealed class AvaloniaBindingErrorCollector : IAgentBindingErrorCollector
{
    // 初次未启动与正常停止统一 Inactive；槽位被应用拿走（含不知外部包装链）统一 Replaced/Unknown，
    // 不因仍在采集而报 Active。
    private const string StatusActive = "Active";
    private const string StatusInactive = "Inactive";
    private const string StatusReplaced = "Replaced";
    private const string ChannelLoggerSink = "Logger.Sink";
    private const string CoverageNone = "None";
    private const string CoverageVerified = "LogArea.Binding:Warning+";
    private const string CoverageUnknown = "Unknown";

    // Core 白名单内、且本日志通道结构上可达的 Reason 子集。
    // ValidationFailed/SourceUpdateFailed/TargetUpdateFailed/BindingError 在所查三版源码中
    // 没有对应的绑定日志出口（见 LOG_SINK_LIFECYCLE.md 边界），本通道不产出。
    private const string ReasonPathError = "PathError";
    private const string ReasonSourceUnavailable = "SourceUnavailable";
    private const string ReasonConverterFailed = "ConverterFailed";
    private const string ReasonConversionFailed = "ConversionFailed";

    // UntypedBindingExpressionBase/TypedBindingExpression 的无失败位置模板：
    // 参数顺序固定为 Property、Expression、Message。
    private const string TemplatePlain = "An error occurred binding {Property} to {Expression}: {Message}";

    private const int PropertyIndex = 0;
    private const int DescriptionIndex = 1;
    private const int WithPointErrorPointIndex = 2;
    private const int WithPointMessageIndex = 3;
    private const int PlainMessageIndex = 2;
    private const int WithPointValuesLength = 4;
    private const int PlainValuesLength = 3;

    private Sink? _sink;   // 首次 Start 才创建或复用槽内同组件包装器
    private readonly AgentBindingErrorHistory _history = new();
    private readonly Func<object, int?> _nodeLookup;
    private readonly ConditionalWeakTable<object, Sequence> _identities = new();
    // 提交闸门：安全结构 Signal 构造完之后、入库之前在本锁内复核仍为当前采集者；
    // Stop 在同一锁撤销。专用小锁，绝不包住会读框架属性（可能触发 logger）的采集段，
    // 也不与安装锁 SinkGate 嵌套。
    private readonly object _commitGate = new();
    private bool _recording;   // commitGate 内读写
    private long _identitySequence;
    private long _captureFailures;
    private volatile bool _installedOnce;
    private DateTimeOffset? _startedAtUtc;   // 安装锁内读写

    internal AvaloniaBindingErrorCollector(Func<object, int?> nodeLookup)
    {
        _nodeLookup = nodeLookup ?? throw new ArgumentNullException(nameof(nodeLookup));
    }

    public AgentBindingErrorHistory History => _history;

    /// <summary>按槽位事实与所有权实时计算；可在后台线程读取，不依赖 Dispatcher。</summary>
    public AgentBindingErrorState GetState()
    {
        lock (AvaloniaBindingLogCapture.SinkGate)
        {
            if (!_installedOnce)
                return new AgentBindingErrorState(StatusInactive, ChannelLoggerSink, WithFailureHint(CoverageNone));

            // 槽位事实：沿本组件已知包装器（常驻采集器 + 显式 Update 临时作用域）纯读遍历到第一个
            // 不透明 sink——已知链内可达自己（含临时作用域盖在上面）= 槽位事实成立；遇到第三方
            // 包装或整体替换=链路不可见，如实 Replaced/Unknown。固定 Start 与 Update 作用域由
            // UI 线程序列化，遍历只做引用读取、不加新锁（安装先把 Previous 链上再换槽，读侧安全）。
            if (!SlotHoldsCollector())
                return new AgentBindingErrorState(StatusReplaced, ChannelLoggerSink,
                    WithFailureHint(CoverageUnknown), _startedAtUtc);
            // 所有权判等：共享惰性包装器被新 Agent 代次接管后，旧代不得据共享 bool 误报 Active。
            if (_sink!.IsCapturingFor(this))
                return new AgentBindingErrorState(StatusActive, ChannelLoggerSink,
                    WithFailureHint(CoverageVerified), _startedAtUtc);
            return new AgentBindingErrorState(StatusInactive, ChannelLoggerSink,
                WithFailureHint(CoverageNone), _startedAtUtc);
        }
    }

    /// <summary>采集异常计数并入状态提示：隔离自家异常后通道继续工作，但要如实可见。</summary>
    private string WithFailureHint(string coverage)
    {
        var failures = Interlocked.Read(ref _captureFailures);
        return failures == 0 ? coverage : $"{coverage}；采集异常 {failures} 次（已隔离，转发不受影响）";
    }

    /// <summary>
    /// 沿本组件已知包装器纯读遍历：已知链内可达自己返回 true；第一个不透明 sink（应用自定义
    /// 包装或整体替换）出现即停止并返回 false（链路不可见 → Unknown）。不加任何锁。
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
            // 同代重复 Start：按所有权判等幂等（新代接管后的旧代 Start 不得误判）。
            if (_sink is { } attached && attached.IsCapturingFor(this)) return;
            if (!_installedOnce)
            {
                // 全局槽的唯一一次写入窗口：新 Agent 代次重启时若槽内仍是同组件的惰性包装器
                // （上一代次停止后遗留），直接复用而不叠加新层；只有槽内不是本组件包装器时才写入，
                // 且必须处于应用写入协调的窗口内。此后永远不再写回（禁止后续抢占应用对槽位的写入）。
                _sink = Logger.Sink as Sink ?? new Sink();
                if (!ReferenceEquals(Logger.Sink, _sink))
                {
                    _sink.Previous = Logger.Sink;
                    Logger.Sink = _sink;
                }
                _installedOnce = true;
            }
            // 首次采集时间：每实例只记第一次 Start（“首次启用”语义），后续启停轮换不改写。
            _startedAtUtc ??= DateTimeOffset.UtcNow;
            _sink!.Attach(this);
        }
        // 接管完成后再开门：晚于 Stop 的跨线程记录不会在 Stop 应答后补入库。
        lock (_commitGate) { _recording = true; }
    }

    public void Stop()
    {
        // 先在提交闸门内撤销（同锁），再断开采集引用：Stop 应答后任何线程的晚到 Signal 都进不了历史。
        lock (_commitGate) { _recording = false; }
        lock (AvaloniaBindingLogCapture.SinkGate)
        {
            // 只断开采集引用、不写全局槽：包装器留在链上继续按原 sink 过滤转发；
            // 槽位已被应用替换时 GetState 如实报 Replaced。所有权判等：旧代 Stop 不清新代 owner。
            _sink?.Detach(this);
        }
    }

    private void TryCapture(LogEventLevel level, string area, object? source, string messageTemplate, object?[]? propertyValues)
    {
        if (level < LogEventLevel.Warning || !string.Equals(area, LogArea.Binding, StringComparison.Ordinal))
            return;
        if (source is not AvaloniaObject target) return;
        if (propertyValues is not { Length: > PlainMessageIndex }) return;
        if (propertyValues[PropertyIndex] is not AvaloniaProperty property) return;

        var withErrorPoint = string.Equals(messageTemplate, AvaloniaBindingLogCapture.TemplateWithErrorPoint, StringComparison.Ordinal);
        if (withErrorPoint)
        {
            if (propertyValues.Length != WithPointValuesLength) return;
        }
        else if (string.Equals(messageTemplate, TemplatePlain, StringComparison.Ordinal))
        {
            if (propertyValues.Length != PlainValuesLength) return;
        }
        else return;   // 固定模板之外：不猜结构、不采原文

        var rawDescription = propertyValues[DescriptionIndex] as string;
        var rawErrorPoint = withErrorPoint ? propertyValues[WithPointErrorPointIndex] as string : null;

        string? path = null;
        string? failurePoint = null;
        if (rawDescription is not null)
            path = AvaloniaBindingLogCapture.BoundTemplateText(rawDescription);
        if (rawErrorPoint is not null)
            failurePoint = AvaloniaBindingLogCapture.BoundTemplateText(rawErrorPoint);

        var signal = new AgentBindingErrorSignal(
            level.ToString(),
            Classify(withErrorPoint, propertyValues),
            target.GetType().Name,
            property.Name,
            path,
            failurePoint,
            _nodeLookup(target),
            IdentityOf(target));

        // 提交闸门：安全结构构造完之后、入库之前，专用小锁内复核仍为当前采集者
        // （一次原子 owner 快照，配合 Stop 的同锁撤销）——Stop 应答后任何线程的晚到
        // Signal 都进不了历史；锁内不读任何框架属性。
        lock (_commitGate)
        {
            if (!_recording) return;
            var sink = _sink;
            if (sink is null || !ReferenceEquals(sink.OwnerSnapshot, this)) return;
            _history.Record(signal);
        }
    }

    /// <summary>只按固定文案与前缀分类；任意异常文本一律 Unknown，原文绝不入库。</summary>
    private static string Classify(bool withErrorPoint, object?[] propertyValues)
    {
        var message = (withErrorPoint ? propertyValues[WithPointMessageIndex] : propertyValues[PlainMessageIndex]) as string
            ?? string.Empty;
        if (withErrorPoint)
        {
            // OnNodeError 家族（带失败位置）：源链断裂固定文案归 SourceUnavailable，
            // 其余（选择器/索引器读取失败等）归 PathError。
            return message is "Binding Source is null." or "Value is null."
                ? ReasonSourceUnavailable
                : ReasonPathError;
        }
        if (message.StartsWith("Could not convert", StringComparison.Ordinal))
            return message.Contains(" using '", StringComparison.Ordinal) ? ReasonConverterFailed : ReasonConversionFailed;
        if (message.StartsWith("Error getting '", StringComparison.Ordinal)) return ReasonPathError;
        return AgentDiagnosticLabels.Unknown;
    }

    /// <summary>实例内目标身份序号：仅作历史聚合键（Core 不把它写进 IPC），区分同内容不同目标。</summary>
    private long IdentityOf(AvaloniaObject target)
        => _identities.GetValue(target, _ => new Sequence(Interlocked.Increment(ref _identitySequence))).Value;

    private sealed class Sequence(long value)
    {
        public long Value { get; } = value;
    }

    private sealed class Sink : ILogSink, IOwnedLogSink
    {
        private AvaloniaBindingErrorCollector? _owner;
        private ILogSink? _previous;
        private volatile bool _capturing;
        // 授权槽（与显式 Update 作用域包装器共用 AvaloniaSinkAuth 一套逻辑）：进入 Log 立即取走。
        private readonly long _sinkId = AvaloniaSinkAuth.NextSinkId();

        public ILogSink? Previous
        {
            get => Volatile.Read(ref _previous);
            set => Volatile.Write(ref _previous, value);
        }

        /// <summary>提交闸门内用的一次原子 owner 快照（代次接管/停止的判等依据）。</summary>
        public AvaloniaBindingErrorCollector? OwnerSnapshot => Volatile.Read(ref _owner);

        /// <summary>所有权判等：共享惰性包装器上只认当前 owner，旧代次不得读/清新代状态。</summary>
        public bool IsCapturingFor(AvaloniaBindingErrorCollector owner)
            => _capturing && ReferenceEquals(_owner, owner);

        public void Attach(AvaloniaBindingErrorCollector owner)
        {
            _owner = owner;
            _capturing = true;
        }

        public void Detach(AvaloniaBindingErrorCollector owner)
        {
            if (!ReferenceEquals(_owner, owner)) return;
            _capturing = false;
            // 立刻放弃 owner：留在应用链路里的惰性包装器不得继续持有采集器（及目标对象图）。
            Volatile.Write(ref _owner, null);
        }

        public bool IsEnabled(LogEventLevel level, string area)
        {
            if (IsBindingWarningPlus(level, area))
            {
                if (_capturing)
                {
                    // 采集态：额外启用（原 sink 此刻不参与），授权要求 Log 时补问一次原 sink。
                    AvaloniaSinkAuth.Write(_sinkId, level, area, askAtLog: true, allowed: false);
                    return true;
                }
                // 惰性态（停采仍在链上）：完全恢复原 IsEnabled 语义，原 sink 已拒绝的
                // 绑定告警不再被框架构造；授权携带原 sink 的这次裁决，Log 直接使用、不再二次询问。
                var allowed = Previous?.IsEnabled(level, area) == true;
                AvaloniaSinkAuth.Write(_sinkId, level, area, askAtLog: false, allowed: allowed);
                return allowed;
            }
            return Previous?.IsEnabled(level, area) == true;
        }

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
            => LogCore(level, area, source, messageTemplate, null);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
            => LogCore(level, area, source, messageTemplate, propertyValues);

        private void LogCore(LogEventLevel level, string area, object? source, string messageTemplate, object?[]? propertyValues)
        {
            // 进入 Log 立即取走授权（先于采集，采集期重入无法覆写未取消费的授权）。
            var hasAuth = AvaloniaSinkAuth.TryConsume(_sinkId, level, area, out var askAtLog, out var storedAllowed);
            if (IsBindingWarningPlus(level, area))
            {
                var owner = _owner;
                if (_capturing && owner is not null)
                {
                    try { owner.TryCapture(level, area, source, messageTemplate, propertyValues); }
                    catch (Exception) { owner.RecordCaptureFailure(); }   // 采集异常隔离，绝不影响转发
                }
                var previous = Previous;
                if (previous is null) return;
                bool allowed;
                if (hasAuth && !askAtLog)
                {
                    allowed = storedAllowed;   // 惰性态沿用 IsEnabled 时刻的原裁决，不再询问
                }
                else
                {
                    // 采集态补问一次 / 未配对（跨线程缓存 ParametrizedLogger、直接 Logger.IsEnabled
                    // 探测、同线程递归覆写）→ 保守回退为 Log 时过滤一次。
                    allowed = previous.IsEnabled(level, area);
                }
                if (!allowed) return;
                if (propertyValues is null) previous.Log(level, area, source, messageTemplate);
                else previous.Log(level, area, source, messageTemplate, propertyValues);
                return;
            }
            // 无关 area/level：IsEnabled 已经委托过原 sink，这里原样透传，不二次调用其 IsEnabled。
            Forward(level, area, source, messageTemplate, propertyValues);
        }

        private void Forward(LogEventLevel level, string area, object? source, string messageTemplate, object?[]? propertyValues)
        {
            var previous = Previous;
            if (previous is null) return;
            if (propertyValues is null) previous.Log(level, area, source, messageTemplate);
            else previous.Log(level, area, source, messageTemplate, propertyValues);
        }

        private static bool IsBindingWarningPlus(LogEventLevel level, string area)
            => level >= LogEventLevel.Warning && string.Equals(area, LogArea.Binding, StringComparison.Ordinal);
    }
}
