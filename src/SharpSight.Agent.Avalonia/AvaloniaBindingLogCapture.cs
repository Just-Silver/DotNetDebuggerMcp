using Avalonia;
using Avalonia.Logging;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>本组件已知的日志链节点：状态读取沿它纯读遍历到第一个不透明 sink（应用自定义包装不可见）。</summary>
internal interface IOwnedLogSink
{
    ILogSink? Previous { get; }
}

/// <summary>
/// 绑定告警转发授权（常驻采集器与显式 Update 作用域两处包装器共用这一套逻辑，勿复制）：
/// 每线程一个槽——框架 TryGet→Log 同线程即时配对，线程间互不覆盖；只记 wrapper 的非持有单调
/// ID 与 (level, area)，不持有任何对象引用（线程池线程不会因此强持采集器或业务对象）。
/// 进入 Log 立即取走（先于任何采集/重入）。未配对（跨线程缓存 ParametrizedLogger、直接
/// Logger.IsEnabled 探测、同线程递归覆写）→ 消费失败，调用方保守回退为 Log 时过滤一次。
/// </summary>
internal static class AvaloniaSinkAuth
{
    private static long s_nextId;

    [ThreadStatic] private static long t_sinkId;   // 0=本线程无待消费授权
    [ThreadStatic] private static LogEventLevel t_level;
    [ThreadStatic] private static string? t_area;
    [ThreadStatic] private static bool t_askAtLog;
    [ThreadStatic] private static bool t_allowed;

    public static long NextSinkId() => Interlocked.Increment(ref s_nextId);

    public static void Write(long sinkId, LogEventLevel level, string area, bool askAtLog, bool allowed)
    {
        t_sinkId = sinkId;
        t_level = level;
        t_area = area;
        t_askAtLog = askAtLog;
        t_allowed = allowed;
    }

    /// <summary>进入 Log 立即取走与本 wrapper、本 (level,area) 匹配的授权；一次性，取走即清。</summary>
    public static bool TryConsume(long sinkId, LogEventLevel level, string area, out bool askAtLog, out bool allowed)
    {
        askAtLog = false;
        allowed = false;
        if (t_sinkId != sinkId || t_level != level || !string.Equals(t_area, area, StringComparison.Ordinal))
            return false;
        askAtLog = t_askAtLog;
        allowed = t_allowed;
        t_sinkId = 0;
        t_area = null;
        return true;
    }
}

/// <summary>显式绑定同步作用域内捕获到的一条框架绑定日志证据：只有级别与受长度上限约束的失败位置。</summary>
internal sealed record AvaloniaBindingLogEvidence(LogEventLevel Level, string? ErrorPoint);

/// <summary>
/// 在显式 <c>BindingExpressionBase.UpdateSource()/UpdateTarget()</c> 同步作用域内只读捕获归属明确的
/// 框架绑定 Warning/Error，文本证据可直接并入 <c>AgentBindingUpdateResult.FrameworkLogEvidence</c>。
/// </summary>
/// <remarks>
/// <para>归属：只接受 <see cref="LogArea.Binding"/> 的 Warning/Error；日志 <c>source</c> 必须是注册的目标对象、
/// <c>{Property}</c> 参数必须是注册的 <see cref="AvaloniaProperty"/>（都按引用相等），否则丢弃。</para>
/// <para>隐私：不保存 message 原文、异常文本或任何 propertyValues，不调用应用对象 ToString；
/// 失败位置只取框架公开日志模板已给的字符串参数（<c>{ExpressionErrorPoint}</c>），仅受长度上限约束，
/// 单作用域最多 20 条。</para>
/// <para>转发：包装期间应用原 sink 的 <see cref="ILogSink.IsEnabled"/> 过滤与 Log 转发保持原样；
/// 释放时仅当 <see cref="Logger.Sink"/> 仍是本次安装的包装器才恢复，应用之后替换 sink 不会被覆盖；
/// 无法看见的链路只摘除自己、不写回，且立刻停止持有采集器。</para>
/// <para>边界：<see cref="Logger.Sink"/> 是普通静态可写属性（Avalonia 11.3.0/12.0.0/12.2.1 均无 CAS、无事件），
/// 安装与恢复只能靠私有锁加引用比对，无法与外部并发写原子协商；因此只用于 UI 线程上成对的同步作用域，
/// 不做全局常驻监听。同一实例重复释放无副作用，重复的“级别+失败位置”只记录一次。</para>
/// </remarks>
internal sealed class AvaloniaBindingLogCapture : IDisposable
{
    // Avalonia 11.3.0/12.0.0/12.2.1 的 BindingExpression.Log 原文模板（依次为 BindingExpression.cs
    // 447/398/442 行）：参数顺序固定为 Property、Expression、ExpressionErrorPoint、Message。
    internal const string TemplateWithErrorPoint =
        "An error occurred binding {Property} to {Expression} at {ExpressionErrorPoint}: {Message}";

    private const int ErrorPointIndex = 2;
    private const int MaxRawErrorPointLength = 512;
    private const int MaxErrorPointLength = 128;
    private const int MaxEvidenceCount = 20;

    // 与常驻采集通道（AvaloniaBindingErrorCollector）共用同一安装锁：两个包装器对 Logger.Sink 的
    // 安装/摘除必须串行，否则嵌套作用域的引用比对会互相踩掉。
    internal static readonly object SinkGate = new();

    private readonly object _gate = new();
    private readonly object _source;
    private readonly AvaloniaProperty _property;
    private readonly List<AvaloniaBindingLogEvidence> _evidence = new();
    private readonly Sink _sink;
    private bool _installed;

    private AvaloniaBindingLogCapture(object source, AvaloniaProperty property)
    {
        _source = source;
        _property = property;
        _sink = new Sink(this);
    }

    /// <summary>安装包装 sink 并返回作用域；同一实例只安装一次。</summary>
    internal static AvaloniaBindingLogCapture Begin(object source, AvaloniaProperty property)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(property);
        var capture = new AvaloniaBindingLogCapture(source, property);
        capture.Install();
        return capture;
    }

    /// <summary>在作用域内执行显式更新，返回可直接写入 FrameworkLogEvidence 的文本证据。</summary>
    internal static IReadOnlyList<string> CaptureAround(object source, AvaloniaProperty property, Action update)
    {
        ArgumentNullException.ThrowIfNull(update);
        using var capture = Begin(source, property);
        update();
        return capture.FrameworkLogEvidence;
    }

    /// <summary>当前证据快照（级别与有界失败位置）。</summary>
    internal IReadOnlyList<AvaloniaBindingLogEvidence> Evidence
    {
        get { lock (_gate) return _evidence.ToArray(); }
    }

    /// <summary>当前证据的文本快照，格式为 <c>级别</c> 或 <c>级别: 失败位置</c>。</summary>
    internal IReadOnlyList<string> FrameworkLogEvidence
    {
        get { lock (_gate) return _evidence.Select(Format).ToList(); }
    }

    /// <summary>恢复安装前的 sink；当前 sink 已被替换时不写回，只从自建链路中摘除自己。</summary>
    public void Dispose()
    {
        lock (SinkGate)
        {
            if (!_installed) return;
            _installed = false;
            _sink.StopCapture();
            // 用链上当前前驱而不是安装时快照：外层作用域被摘除时该值已更新，快照会留下死包装器。
            if (ReferenceEquals(Logger.Sink, _sink))
                Logger.Sink = _sink.Previous;
            else
                Unlink();
        }
    }

    private void Install()
    {
        lock (SinkGate)
        {
            if (_installed) return;
            // 必须先把链接上再换下 Logger.Sink，否则中间窗口的日志会丢失应用 sink。
            _sink.Previous = Logger.Sink;
            Logger.Sink = _sink;
            _installed = true;
        }
    }

    private void Unlink()
    {
        // 当前 sink 已被应用或其他作用域替换：只在自己的链路里摘除本包装器，绝不写回 Logger.Sink。
        for (var current = Logger.Sink as Sink; current is not null; current = current.Previous as Sink)
        {
            if (ReferenceEquals(current.Previous, _sink))
            {
                current.Previous = _sink.Previous;
                return;
            }
        }
    }

    private void TryCapture(LogEventLevel level, string area, object? source,
        string messageTemplate, object?[]? propertyValues)
    {
        if (!IsBindingSignal(level, area)) return;
        if (!ReferenceEquals(source, _source)) return;
        if (propertyValues is not { Length: > 0 }) return;
        if (!ReferenceEquals(propertyValues[0], _property)) return;

        var evidence = new AvaloniaBindingLogEvidence(level, ExtractErrorPoint(messageTemplate, propertyValues));
        lock (_gate)
        {
            if (_evidence.Count < MaxEvidenceCount && !_evidence.Contains(evidence)) _evidence.Add(evidence);
        }
    }

    private static bool IsBindingSignal(LogEventLevel level, string area)
        => (level is LogEventLevel.Warning or LogEventLevel.Error) && area == LogArea.Binding;

    private static string? ExtractErrorPoint(string messageTemplate, object?[] propertyValues)
    {
        if (!string.Equals(messageTemplate, TemplateWithErrorPoint, StringComparison.Ordinal)
            || propertyValues.Length <= ErrorPointIndex)
            return null;
        return propertyValues[ErrorPointIndex] is string raw ? BoundTemplateText(raw) : null;
    }

    /// <summary>
    /// 保留框架公开日志模板已经给出的路径/失败位置文本（含索引器、<c>#元素名</c> 与选择器标记），
    /// 只施加长度上限：超长输入直接丢弃，正常文本按输出上限截断。内容就是框架自己记录到公开日志的
    /// 绑定表达式片段，不是诊断额外读取或执行 getter 得到的应用数据；空结果返回 null。
    /// </summary>
    internal static string? BoundTemplateText(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        if (rawText.Length == 0 || rawText.Length > MaxRawErrorPointLength) return null;
        return rawText.Length <= MaxErrorPointLength ? rawText : rawText[..MaxErrorPointLength];
    }

    private static string Format(AvaloniaBindingLogEvidence evidence)
        => evidence.ErrorPoint is null ? evidence.Level.ToString() : $"{evidence.Level}: {evidence.ErrorPoint}";

    private sealed class Sink(AvaloniaBindingLogCapture? owner) : ILogSink, IOwnedLogSink
    {
        private AvaloniaBindingLogCapture? _owner = owner;
        private ILogSink? _previous;
        private volatile bool _capturing = true;

        public ILogSink? Previous
        {
            get => Volatile.Read(ref _previous);
            set => Volatile.Write(ref _previous, value);
        }

        public void StopCapture()
        {
            _capturing = false;
            // 应用可能把本包装器闭包进自己的 sink，Dispose 看不见链；此时必须放弃 owner，
            // 否则已结束的采集器会经 _source 强持有控件。Previous 保留，转发不受影响。
            Volatile.Write(ref _owner, null);
        }

        // 授权槽（与常驻采集器共用 AvaloniaSinkAuth 一套逻辑）：进入 Log 立即取走。
        private readonly long _sinkId = AvaloniaSinkAuth.NextSinkId();

        public bool IsEnabled(LogEventLevel level, string area)
        {
            if (IsBindingSignal(level, area))
            {
                if (_capturing)
                {
                    // 采集态额外启用（原 sink 此刻不参与），授权要求 Log 时补问一次原 sink。
                    AvaloniaSinkAuth.Write(_sinkId, level, area, askAtLog: true, allowed: false);
                    return true;
                }
                // 惰性态恢复原 IsEnabled 语义：原 sink 已拒绝的告警不再被框架构造；
                // 授权携带原裁决，Log 直接使用、不再二次询问。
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
            var owner = _owner;
            if (IsBindingSignal(level, area))
            {
                if (_capturing && owner is not null)
                    owner.TryCapture(level, area, source, messageTemplate, propertyValues);
                var previous = Previous;
                if (previous is null) return;
                bool allowed;
                if (hasAuth && !askAtLog)
                {
                    allowed = storedAllowed;   // 惰性态沿用 IsEnabled 时刻的原裁决，不再询问
                }
                else
                {
                    // 采集态补问一次 / 未配对（跨线程缓存、直接探测、递归覆写）→ 保守回退过滤一次。
                    allowed = previous.IsEnabled(level, area);
                }
                if (!allowed) return;
                if (propertyValues is null) previous.Log(level, area, source, messageTemplate);
                else previous.Log(level, area, source, messageTemplate, propertyValues);
                return;
            }
            // 无关 area/level：IsEnabled 已经委托过原 sink，这里原样透传，不二次调用其 IsEnabled。
            var sink = Previous;
            if (sink is null) return;
            if (propertyValues is null) sink.Log(level, area, source, messageTemplate);
            else sink.Log(level, area, source, messageTemplate, propertyValues);
        }
    }
}
