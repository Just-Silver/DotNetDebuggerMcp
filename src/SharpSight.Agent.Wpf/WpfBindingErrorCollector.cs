using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>
/// WPF 绑定错误采集器。两条公开通道：被动挂接到 <see cref="PresentationTraceSources.DataBindingSource"/>
/// 的 TraceListener（只取事件级别与稳定事件号，不解析消息、不读取格式化参数、不改 TraceSource 开关），
/// 以及公开路由事件 <see cref="Validation.ErrorEvent"/>（冒泡事件；仅 NotifyOnValidationError=true 的绑定
/// 才会发出；结构化字段，节点关联仅限 Agent 已发现节点）。
/// Stop/GetState 不依赖 Dispatcher，可在后台停机线程幂等执行；事件回调只写线程安全历史，绝不回拿本实例锁。
/// WPF 没有 RemoveClassHandler：类回调在本程序集/ALC 内按类型注册一次（HashSet 去重，最多 3 个类型），
/// Start/Stop 只切换单个弱订阅位；追踪监听器为本 ALC 单例可复用对象，跨代次共享、不会累积。
/// </summary>
internal sealed class WpfBindingErrorCollector : IAgentBindingErrorCollector
{
    private const string Channel = "System.Windows.Data trace + Validation.Error";
    private const string CoverageIdle =
        "未启动；启动后被动监听 WPF DataBinding 追踪（事件级别/事件号）与 Validation.Error" +
        "（仅 NotifyOnValidationError=true 的绑定；结构化字段），不解析消息、不改 TraceSource 开关";
    private const string CoverageFull =
        "被动监听 WPF DataBinding 追踪（仅事件级别/事件号，不解析消息）与 Validation.Error" +
        "（仅 NotifyOnValidationError=true 的绑定；结构化字段，有把握才关联节点）；不改 TraceSource 开关";
    private const string CoverageTraceOnly =
        "仅 WPF DataBinding 追踪通道可用（Validation.Error 挂接失败）；不解析消息、不改 TraceSource 开关";
    private const string CoverageDown = "追踪与 Validation.Error 通道均未能挂接";
    private const string IssueSwitchOff = "宿主未启用 DataBinding 追踪（Switch=Off）";
    private const string IssueGlobalLock =
        "Trace.UseGlobalLock=false（CLR 列表锁边界：挂接后无法安全移除，故不挂接）";
    private const string IssueGlobalLockDisabled = "Trace.UseGlobalLock 已被宿主关闭";
    private const string IssueRemovedByHost = "监听器已被宿主从追踪源移除";
    private const string IssueAttachFailed = "监听器挂接失败";

    // ===== 进程/ALC 级静态：类回调单次注册 + 单个弱订阅位 + 单例可复用追踪监听器 =====
    private static readonly object s_subscriptionGate = new();
    private static readonly HashSet<Type> s_registeredHandlerTypes = [];
    private static readonly Type[] s_validationHandlerTypes =
        [typeof(UIElement), typeof(FrameworkContentElement), typeof(UIElement3D)];
    private static readonly EventHandler<ValidationErrorEventArgs> s_validationHandler = OnStaticValidationError;
    private static volatile WeakReference<WpfBindingErrorCollector>? s_activeCollector;
    private static readonly TraceSink s_sink = new();

    // 未被 Agent 发现的控件不写节点注册表：用独立弱表分配聚合键，避免为历史对象膨胀注册表。
    private sealed class IdentityBox(long id) { public long Id { get; } = id; }
    private static readonly ConditionalWeakTable<DependencyObject, IdentityBox> s_identities = new();
    private static long s_identityCounter;

    private readonly object _gate = new();
    // 写入闸：只保护「纯结构 signal 的最终 _collecting 判定 + 历史提交」这一小段；
    // 与 Start/Stop 切换 _collecting 共用，保证 Stop 返回（响应发出）后不再有新记录落库。
    // 锁序：_gate → _writeGate → 历史内部锁；回调路径只取 _writeGate→历史锁，
    // 绝不持 _writeGate 执行框架属性 getter，也绝不持它进入 Trace 全局锁（critSec，防 ABBA）。
    private readonly object _writeGate = new();
    private readonly AgentBindingErrorHistory _history = new();
    private readonly Func<DependencyObject, int?> _tryGetNodeId;

    private bool _traceAttached;
    private string? _traceIssue;
    private bool _validationFailed;
    private bool _started;
    private volatile bool _collecting;
    private DateTimeOffset? _firstStartedAt;
    private long _captureFailures;
    private bool _traceRemovalFailed;

    public WpfBindingErrorCollector(Func<DependencyObject, int?> tryGetNodeId)
    {
        _tryGetNodeId = tryGetNodeId;
    }

    public AgentBindingErrorHistory History => _history;

    public void Start()
    {
        lock (_gate)
        {
            if (_started) return;
            _firstStartedAt ??= DateTimeOffset.UtcNow;
            AttachTrace();
            AttachValidation();
            lock (s_subscriptionGate)
            {
                s_activeCollector = new WeakReference<WpfBindingErrorCollector>(this);
            }
            lock (_writeGate) { _collecting = true; }
            _started = true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            // 先在写入闸内关掉提交口：此后回调最多读完框架属性即被丢弃，绝不晚于 Stop 返回落库；
            // 随即释放写入闸——之后的 Detach/Listeners.Remove 会进入 Trace 全局锁（critSec），
            // 持写入锁等 critSec 会与「持有 critSec 的发出回调等写入锁」形成 ABBA。
            lock (_writeGate) { _collecting = false; }
            _traceAttached = false;

            lock (s_subscriptionGate)
            {
                // 只解除自己占用的弱订阅位；被更新代次占用时不覆盖。net8 ref 实测 WeakReference<T> 只有 TryGetTarget。
                if (s_activeCollector is { } slot
                    && (!slot.TryGetTarget(out var current) || ReferenceEquals(current, this)))
                    s_activeCollector = null;
            }

            // 先让单例监听器 inert（清回调引用），再决定是否动列表：
            // UseGlobalLock=true（默认）时增删与发出同持 critSec，移除安全；
            // 宿主若关闭全局锁，发出端不再持 critSec，此刻改列表可能撞上正在遍历的索引读取 ——
            // 保留列表中的 inert 单例（同一对象，代次间不会累积），下次 Start 检测到仍在列表直接复用。
            s_sink.Detach();
            if (Trace.UseGlobalLock)
            {
                try
                {
                    PresentationTraceSources.DataBindingSource.Listeners.Remove(s_sink);
                    _traceRemovalFailed = false;
                }
                catch (Exception) { _traceRemovalFailed = true; }
            }
        }
    }

    public AgentBindingErrorState GetState()
    {
        lock (_gate)
        {
            if (!_started)
                return State("Inactive", CoverageIdle);

            var issue = TraceIssue();
            if (issue is null)
                return State("Active", _validationFailed ? CoverageTraceOnly : CoverageFull);
            if (_validationFailed)
                return State("Unavailable", CoverageDown);

            return State("Limited",
                $"追踪通道不可用（{issue}），仅 Validation.Error 可用（需 NotifyOnValidationError=true）；Agent 不改 TraceSource 开关");
        }
    }

    private AgentBindingErrorState State(string status, string coverage)
    {
        var failures = Interlocked.Read(ref _captureFailures);
        if (failures > 0) coverage += $"；采集异常 {failures} 次（已隔离）";
        if (_traceRemovalFailed) coverage += "；监听器已停用，列表摘除失败";
        return new(status, Channel, coverage, _firstStartedAt);
    }

    // ===== 挂接与存活复核 =====

    private void AttachTrace()
    {
        try
        {
            // 只读探测即创建源实例；不写 Switch.Level、不调 Refresh，宿主没开追踪就保持静默等待。
            var source = PresentationTraceSources.DataBindingSource;
            if (!Trace.UseGlobalLock)
            {
                _traceIssue = IssueGlobalLock;
                return;
            }
            if (!source.Listeners.Contains(s_sink)) source.Listeners.Add(s_sink);
            s_sink.Attach(EmitTrace);
            _traceAttached = true;
            _traceIssue = null;
            _traceRemovalFailed = false;
        }
        catch
        {
            _traceAttached = false;
            _traceIssue = IssueAttachFailed;
        }
    }

    /// <summary>当前追踪通道是否仍可用：单例仍在列表、全局锁仍开、开关允许发出 Error 级事件。</summary>
    private string? TraceIssue()
    {
        if (!_traceAttached) return _traceIssue ?? IssueAttachFailed;
        if (!Trace.UseGlobalLock) return IssueGlobalLockDisabled;
        try
        {
            if (!PresentationTraceSources.DataBindingSource.Listeners.Contains(s_sink)) return IssueRemovedByHost;
        }
        catch { return IssueRemovedByHost; }
        return SwitchEmits() ? null : IssueSwitchOff;
    }

    private static bool SwitchEmits()
    {
        try { return PresentationTraceSources.DataBindingSource.Switch.ShouldTrace(TraceEventType.Error); }
        catch { return false; }
    }

    private void AttachValidation()
    {
        try
        {
            // 类处理器沿类型层次生效（WPF 自身即在 UIElement 基类上注册类处理器）；handledEventsToo 保证不被业务 handler 掩盖。
            // WPF 无 RemoveClassHandler：按类型去重，本程序集/ALC 内最多注册一次，之后 Start 只换弱订阅位。
            lock (s_subscriptionGate)
            {
                foreach (var type in s_validationHandlerTypes)
                {
                    if (!s_registeredHandlerTypes.Add(type)) continue;
                    try { EventManager.RegisterClassHandler(type, Validation.ErrorEvent, s_validationHandler, true); }
                    catch { s_registeredHandlerTypes.Remove(type); throw; }
                }
            }
            _validationFailed = false;
        }
        catch { _validationFailed = true; }
    }

    // ===== 事件入历史（回调路径：不得获取 _gate，避免与 Add/Remove 等待的 critSec 形成 ABBA） =====

    private static void OnStaticValidationError(object? sender, ValidationErrorEventArgs args)
    {
        // Validation.Error 是冒泡路由事件，类回调会在路由每一步以该步元素为 sender 重复命中；
        // 只认事件真正 raised 的源节点，保证一次失败只记一条（Count 不虚增）。
        if (!ReferenceEquals(sender, args.OriginalSource)) return;
        // 弱订阅位：Stop/代次消亡后这里取不到目标，回调不再触达采集器，也不钉住其生命周期。
        if (s_activeCollector is not { } slot || !slot.TryGetTarget(out var collector) || collector is null) return;
        collector.HandleValidationError(args);
    }

    private void EmitTrace(TraceEventType type, int id)
    {
        try
        {
            // WPF 走 System.Diagnostics.TraceEventType 固定枚举（无 Fatal）：只收失败级别，
            // Information/Verbose/Start/Stop/Suspend/Resume/Transfer 不是绑定失败。
            if (!_collecting || !Trace.UseGlobalLock
                || type is not (TraceEventType.Error or TraceEventType.Warning or TraceEventType.Critical)) return;
            var signal = new AgentBindingErrorSignal(LevelOf(type), ReasonOf(id), EventId: id);
            // 最终判定与历史提交同锁：与 Stop 的标记切换全序，Stop 返回后不再新增。
            lock (_writeGate)
            {
                if (!_collecting) return;
                _history.Record(signal);
            }
        }
        catch (Exception) { Interlocked.Increment(ref _captureFailures); }
    }

    private void HandleValidationError(ValidationErrorEventArgs args)
    {
        try
        {
            if (!_collecting) return;   // 快路径：已停则不读框架属性
            if (args.Action != ValidationErrorEventAction.Added) return;
            if (args.Error is not { BindingInError: BindingExpressionBase binding }) return;
            var target = binding.Target;
            if (target is null) return;
            var property = binding.TargetProperty;
            // 框架属性 getter（类型/DP/路径/规则名/注册表与弱表查询）全部在锁外完成，
            // 产出纯结构 signal 后才进写入闸——锁内绝不执行框架属性 getter。
            var signal = new AgentBindingErrorSignal(
                Level: "Error",
                Reason: "ValidationFailed",
                TargetType: target.GetType().Name,
                Property: property?.Name,
                Path: PathOf(binding),
                FailurePoint: args.Error.RuleInError?.GetType().Name,
                NodeId: NodeIdOf(target),
                TargetIdentity: IdentityOf(target));
            lock (_writeGate)
            {
                if (!_collecting) return;
                _history.Record(signal);
            }
        }
        catch (Exception) { Interlocked.Increment(ref _captureFailures); }
    }

    /// <summary>只关联 Agent 已发现的稳定节点（CWT 只读，不写注册表、不分配新 Id）。</summary>
    private int? NodeIdOf(DependencyObject target)
    {
        try { return _tryGetNodeId(target); }
        catch { return null; }
    }

    private static long? IdentityOf(DependencyObject target)
    {
        try
        {
            return s_identities.GetValue(target, static _ => new IdentityBox(Interlocked.Increment(ref s_identityCounter))).Id;
        }
        catch { return null; }
    }

    private static string? PathOf(BindingExpressionBase binding)
    {
        try { return (binding as BindingExpression)?.ParentBinding?.Path?.Path; }
        catch { return null; }
    }

    private static string LevelOf(TraceEventType type) => type switch
    {
        TraceEventType.Critical => "Critical",
        TraceEventType.Warning => "Warning",
        _ => "Error",
    };

    /// <summary>
    /// WPF 稳定追踪事件号 → 安全 Reason 白名单；编号对照 PresentationFramework 生成的 AvTraceMessages
    /// （v8.0.28 与 v10.0.9 全部 160 条 id+模板逐条一致）。未收录的 Error 级事件按通用绑定错误归档。
    /// </summary>
    private static string ReasonOf(int eventId) => eventId switch
    {
        1 or 9 or 11 or 12 or 22 or 23 => "ConversionFailed",
        3 or 4 or 17 or 19 or 21 or 33 or 34 or 35 or 36 or 37 or 38 or 39
            or 45 or 46 or 47 or 49 or 50 or 51 or 54 => "SourceUnavailable",
        5 or 10 => "TargetUpdateFailed",
        6 or 7 or 27 or 28 or 29 or 30 or 31 or 32 => "ConverterFailed",
        8 or 18 => "SourceUpdateFailed",
        40 or 41 or 42 or 48 or 52 => "PathError",
        43 => "ValidationFailed",
        _ => "BindingError",
    };

    /// <summary>
    /// 被动监听器（本 ALC 单例，跨代次复用）：只上报事件类型与事件号；
    /// 不格式化消息、不触碰格式化参数（参数里是业务值与异常）。
    /// </summary>
    private sealed class TraceSink : TraceListener
    {
        private Action<TraceEventType, int>? _emit;

        public void Attach(Action<TraceEventType, int> emit) => Volatile.Write(ref _emit, emit);

        public void Detach() => Volatile.Write(ref _emit, null);

        private void Push(TraceEventType type, int id) => Volatile.Read(ref _emit)?.Invoke(type, id);

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id)
            => Push(eventType, id);

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
            => Push(eventType, id);

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
            string? format, params object?[]? args)
            => Push(eventType, id);

        public override void TraceData(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, object? data)
            => Push(eventType, id);

        public override void TraceData(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
            params object?[]? data)
            => Push(eventType, id);

        public override void Write(string? message) { }

        public override void WriteLine(string? message) { }
    }
}
