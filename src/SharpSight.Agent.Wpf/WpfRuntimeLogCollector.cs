using System.Diagnostics;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>
/// WPF 运行时日志采集器：向全部 11 个公开 <see cref="PresentationTraceSources"/> 被动挂接本 ALC 单例
/// TraceListener，只读事件级别/事件号/原始模板与参数（入库即收敛为有界类型化标量，展示文本查询时渲染），
/// 不改 Switch、不调 Refresh、不动其他监听器；宿主未启用的源（Switch=Off）静默，采集到的只是宿主已开启的内容。
/// Start/Stop/GetState 不依赖 Dispatcher，可在后台停机线程幂等执行；回调只写线程安全有界历史，
/// 写入闸保证 Stop 返回后零新增（回调绝不持写入闸进入 Trace 全局锁，防 ABBA）。
/// 单例监听器跨代复用：Stop 先使其 inert 再摘除列表；宿主关闭 Trace.UseGlobalLock 时不碰列表
/// （inert 单例保留，下次 Start 检测到仍在列表直接复用），挂接/摘除只在全局锁开启时进行。
/// </summary>
internal sealed class WpfRuntimeLogCollector : IAgentRuntimeLogCollector
{
    private const string Channel = "PresentationTraceSources";
    private const string CoverageIdle =
        "未启动；启动后被动挂接全部 11 个公开 PresentationTraceSources（事件级别/事件号/消息文本），" +
        "不改 Switch/Refresh/其他监听器；宿主未启用的源保持静默";
    private const string IssueGlobalLock =
        "Trace.UseGlobalLock=false（CLR 列表锁边界：挂接后无法安全移除，故不挂接）";
    private const string IssueGlobalLockDisabled = "Trace.UseGlobalLock 已被宿主关闭";
    private const string IssueRemovedByHost = "监听器已被宿主从追踪源移除";
    private const string IssueAttachFailed = "追踪源监听器挂接失败";
    private const string CoverageOccupied =
        "被另一运行时日志采集实例占用（同进程单通道）；其停止后再次 start 可重试";
    private const string CoverageRetry = "占用已释放、尚未挂接；再次 start 可开始采集";

    // ===== 进程/ALC 级静态：单例监听器 + 已挂接源清单 + 11 个公开源的惰性访问器 =====
    // 访问器只创建委托；源实例在首次 Start（AttachSources）才按需读取创建，静态初始化不触碰框架。
    private static readonly object s_attachGate = new();
    private static readonly TraceSink s_sink = new();
    private static readonly List<TraceSource> s_attachedSources = [];
    // 单通道独占占用者（s_attachGate 内读写，弱引用不钉生命周期）：活跃他者存在时后来者如实报占用，
    // 退出（Stop/消亡）后后来者可重试。
    private static WeakReference<WpfRuntimeLogCollector>? s_owner;
    private static readonly (string Name, Func<TraceSource> Access)[] s_sources =
    [
        ("DataBinding", static () => PresentationTraceSources.DataBindingSource),
        ("DependencyProperty", static () => PresentationTraceSources.DependencyPropertySource),
        ("Freezable", static () => PresentationTraceSources.FreezableSource),
        ("NameScope", static () => PresentationTraceSources.NameScopeSource),
        ("RoutedEvent", static () => PresentationTraceSources.RoutedEventSource),
        ("Animation", static () => PresentationTraceSources.AnimationSource),
        ("Documents", static () => PresentationTraceSources.DocumentsSource),
        ("ResourceDictionary", static () => PresentationTraceSources.ResourceDictionarySource),
        ("Markup", static () => PresentationTraceSources.MarkupSource),
        ("HwndHost", static () => PresentationTraceSources.HwndHostSource),
        ("Shell", static () => PresentationTraceSources.ShellSource),
    ];

    private readonly object _gate = new();
    // 写入闸：只保护「最终 _collecting 判定 + 历史提交」，与 Start/Stop 的标记切换同锁，
    // 保证 Stop 返回（响应发出）后不再有新记录落库。锁序 _gate → _writeGate；回调只取 _writeGate。
    private readonly object _writeGate = new();
    private readonly AgentRuntimeLogHistory _history = new();

    private bool _started;              // _gate 内
    private bool _ownsChannel;          // _gate 内：本实例持有 s_owner 占用
    private volatile bool _collecting;
    private string? _attachIssue;       // _gate 内
    private int _attachedCount;         // _gate 内：本次 Start 实际挂接成功的源数
    private bool _removalFailed;        // _gate 内
    private DateTimeOffset? _firstStartedAt;
    private long _captureFailures;

    public AgentRuntimeLogHistory History => _history;

    public void Start()
    {
        lock (_gate)
        {
            // 已占用并挂接成功：幂等。被占用拒绝或挂接失败的实例允许重试（占用者退出后后来者可重试）。
            if (_started && _ownsChannel && _attachIssue is null) return;
            _firstStartedAt ??= DateTimeOffset.UtcNow;
            _ownsChannel = TryClaimOwnership(this);
            if (_ownsChannel) AttachSources();
            lock (_writeGate) { _collecting = _ownsChannel; }
            _started = true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            // 先在写入闸内关掉提交口：此后回调最多读完参数即被丢弃，绝不晚于 Stop 返回落库；
            // 随即释放写入闸——之后的 Detach/Listeners.Remove 会进入 Trace 全局锁（critSec），
            // 持写入锁等 critSec 会与「持有 critSec 的发出回调等写入锁」形成 ABBA。
            lock (_writeGate) { _collecting = false; }

            // 未占用者（被拒的第二实例）：从未挂接过回调/监听器，直接返回。
            // 不得在闸外读写 _active：否则与新 owner 的 Attach 存在「读旧槽 → 被抢占 → 写 null」竞态。
            if (!_ownsChannel) return;
            _ownsChannel = false;

            // 持有者：核对占用、摘回调、释放占用与摘除监听器全部在同一把 s_attachGate 内，
            // 与后来者的 claim+挂接原子互斥；Emit 只取 _writeGate、不取本闸。
            lock (s_attachGate)
            {
                if (s_owner is { } slot && slot.TryGetTarget(out var current) && !ReferenceEquals(current, this))
                    return;   // 防御：占用已在他者手中，不动共享监听器
                s_owner = null;
                s_sink.Detach(this);
                if (Trace.UseGlobalLock)
                {
                    for (var index = s_attachedSources.Count - 1; index >= 0; index--)
                    {
                        try
                        {
                            s_attachedSources[index].Listeners.Remove(s_sink);
                            s_attachedSources.RemoveAt(index);
                        }
                        catch (Exception) { _removalFailed = true; }
                    }
                }
                else
                {
                    // 宿主关闭全局锁：不动列表（发出端不再持 critSec，改列表可能撞上正在遍历的读取）；
                    // inert 单例保留在列表中，同一对象跨代不积攒，下次 claim+Start 检测到仍在列表直接复用。
                    _removalFailed = true;
                }
            }
        }
    }

    public AgentRuntimeLogState GetState()
    {
        lock (_gate)
        {
            if (!_started)
                return State("Inactive", CoverageIdle);

            // 占用事实优先：另一活跃实例占用时如实报占用，不因自身未挂接误报 Active/Limited。
            if (ForeignOwner(this) is not null)
                return State("Unavailable", CoverageOccupied);

            if (!_ownsChannel)
                return State("Inactive", CoverageRetry);

            if (_attachIssue is not null)
                return State("Unavailable", $"追踪通道不可用（{_attachIssue}）；Agent 不改 TraceSource 开关");

            var issue = LiveIssue();
            if (issue is null)
                return State("Active",
                    $"被动挂接 {_attachedCount}/{s_sources.Length} 个公开 PresentationTraceSources" +
                    "（事件级别/事件号/原始模板：仅类型化标量参数），不改 Switch/Refresh/其他监听器");

            return State("Limited",
                $"追踪通道不可用（{issue}）；Agent 不改 TraceSource 开关、不动其他监听器");
        }
    }

    /// <summary>另一仍存活的采集实例占用（同进程单通道）；本实例持有或无主时返回 null。</summary>
    private static WpfRuntimeLogCollector? ForeignOwner(WpfRuntimeLogCollector self)
    {
        lock (s_attachGate)
        {
            if (s_owner is { } slot && slot.TryGetTarget(out var current) && !ReferenceEquals(current, self))
                return current;
            return null;
        }
    }

    /// <summary>独占占用：已有活跃他者（弱引用仍存活）时拒绝；无主或本实例持有时取得。</summary>
    private static bool TryClaimOwnership(WpfRuntimeLogCollector collector)
    {
        lock (s_attachGate)
        {
            if (s_owner is { } slot && slot.TryGetTarget(out var current) && !ReferenceEquals(current, collector))
                return false;
            s_owner = new WeakReference<WpfRuntimeLogCollector>(collector);
            return true;
        }
    }

    private AgentRuntimeLogState State(string status, string coverage)
    {
        var failures = Interlocked.Read(ref _captureFailures);
        if (failures > 0) coverage += $"；采集异常 {failures} 次（已隔离）";
        if (_removalFailed) coverage += "；监听器已停用，列表摘除未完成";
        return new(status, Channel, coverage, _firstStartedAt);
    }

    // ===== 挂接与存活复核 =====

    private void AttachSources()
    {
        try
        {
            // 只读探测即按需创建源实例；不写 Switch.Level、不调 Refresh，宿主没开追踪就保持静默等待。
            if (!Trace.UseGlobalLock)
            {
                _attachIssue = IssueGlobalLock;
                _attachedCount = 0;
                return;
            }
            var count = 0;
            lock (s_attachGate)
            {
                foreach (var (_, access) in s_sources)
                {
                    try
                    {
                        var source = access();
                        if (!source.Listeners.Contains(s_sink)) source.Listeners.Add(s_sink);
                        if (!s_attachedSources.Contains(source)) s_attachedSources.Add(source);
                        count++;
                    }
                    catch (Exception) { /* 单源挂接失败不阻断其余源，计入覆盖文案 */ }
                }
                if (count > 0) s_sink.Attach(this);
            }
            _attachedCount = count;
            _attachIssue = count > 0 ? null : IssueAttachFailed;
            _removalFailed = false;
        }
        catch (Exception)
        {
            _attachedCount = 0;
            _attachIssue = IssueAttachFailed;
        }
    }

    /// <summary>当前挂接是否仍可用：全局锁仍开、单例仍在全部已挂接源的列表中。</summary>
    private string? LiveIssue()
    {
        if (!Trace.UseGlobalLock) return IssueGlobalLockDisabled;
        lock (s_attachGate)
        {
            foreach (var source in s_attachedSources)
            {
                try
                {
                    if (!source.Listeners.Contains(s_sink)) return IssueRemovedByHost;
                }
                catch (Exception) { return IssueRemovedByHost; }
            }
        }
        return null;
    }

    // ===== 事件入历史（回调路径：不得获取 _gate，避免与摘除等待的 critSec 形成 ABBA） =====

    internal void Emit(string source, TraceEventType type, int id, string template, IReadOnlyList<object?>? values)
    {
        try
        {
            // 全局锁被宿主关闭时保守丢弃：发出端不再持 critSec，写历史可能与列表遍历竞态。
            if (!_collecting || !Trace.UseGlobalLock) return;
            var signal = new AgentRuntimeLogSignal(LevelOf(type), source, template, values, null, id);
            lock (_writeGate)
            {
                if (!_collecting) return;
                _history.Record(signal);
            }
        }
        catch (Exception) { Interlocked.Increment(ref _captureFailures); }
    }

    private static string LevelOf(TraceEventType type) => type switch
    {
        TraceEventType.Critical => "Fatal",
        TraceEventType.Error => "Error",
        TraceEventType.Warning => "Warning",
        TraceEventType.Verbose => "Verbose",
        _ => "Information",   // Information/Start/Stop/Suspend/Resume/Transfer
    };

    /// <summary>
    /// 被动监听器（本 ALC 单例，跨代复用，弱引用持有采集器）：只上报源名/级别/事件号/原始模板与参数；
    /// 参数在入库时即收敛为有界类型化标量，展示文本由历史查询时从原始模板渲染，绝不保留任意对象。
    /// </summary>
    private sealed class TraceSink : TraceListener
    {
        private volatile WeakReference<WpfRuntimeLogCollector>? _active;

        public void Attach(WpfRuntimeLogCollector collector)
            => _active = new WeakReference<WpfRuntimeLogCollector>(collector);

        public void Detach(WpfRuntimeLogCollector collector)
        {
            var slot = _active;
            if (slot is not null && (!slot.TryGetTarget(out var current) || ReferenceEquals(current, collector)))
                _active = null;
        }

        private void Push(string source, TraceEventType type, int id, string template, IReadOnlyList<object?>? values)
        {
            if (_active is { } slot && slot.TryGetTarget(out var collector))
                collector.Emit(source, type, id, template, values);
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id)
            => Push(source, eventType, id, string.Empty, null);

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
            => Push(source, eventType, id, message ?? string.Empty, null);

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
            string? format, params object?[]? args)
            => Push(source, eventType, id, format ?? string.Empty, args);

        public override void TraceData(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, object? data)
            => Push(source, eventType, id, DataText(data), null);

        public override void TraceData(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
            params object?[]? data)
            => Push(source, eventType, id, data is { Length: > 0 } ? DataText(data[0]) : string.Empty, null);

        public override void Write(string? message) { }

        public override void WriteLine(string? message) { }

        /// <summary>数据负载只取字符串与标量文本；任意对象返回空文本（绝不 ToString）。</summary>
        private static string DataText(object? data)
        {
            var argument = AgentRuntimeLogText.Capture(data);
            if (argument.Kind != AgentDiagnosticLabels.Scalar) return string.Empty;
            return argument.Truncated ? argument.Value + "…" : argument.Value!;
        }
    }
}

/// <summary>WPF 运行时日志采集通道：独立于绑定采集器的公开 PresentationTraceSources 被动观察。</summary>
public sealed partial class WpfAgentTarget
{
    public IAgentRuntimeLogCollector? RuntimeLogs { get; } = new WpfRuntimeLogCollector();
}
