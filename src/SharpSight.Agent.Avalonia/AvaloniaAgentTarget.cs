using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

/// <summary>Avalonia 侧的 <see cref="IAgentTarget"/>。所有成员只在 UI 线程执行。</summary>
public sealed partial class AvaloniaAgentTarget : IAgentTarget, IAgentRuntimeInspectionTarget, IAgentVisualDiagnosticsTarget, IAgentWaitTarget, IDisposable
{
    private readonly Application _application;
    private readonly HashSet<Window> _windows = new(ReferenceEqualityComparer.Instance);
    private readonly AvaloniaNodeRegistry _registry = new();
    private readonly IDisposable _windowOpenedSubscription;
    private readonly IDisposable _windowClosedSubscription;
    private int _disposed;
    private volatile bool _dispatcherShutdownObserved;

    public AvaloniaAgentTarget(Application application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        if (application.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows) _windows.Add(window);

        _windowOpenedSubscription = Window.WindowOpenedEvent.Raised.Subscribe(
            new Observer<(object, RoutedEventArgs)>(e =>
            {
                if (_disposed == 0 && e.Item1 is Window window) lock (_windows) _windows.Add(window);
            }));
        _windowClosedSubscription = Window.WindowClosedEvent.Raised.Subscribe(
            new Observer<(object, RoutedEventArgs)>(e =>
            {
                if (_disposed == 0 && e.Item1 is Window window) lock (_windows) _windows.Remove(window);
            }));

        // Avalonia 未公开 shutdown 状态查询；ShutdownStarted 在排空队列（中止已排队投递）之前触发，
        // 配合 ShutdownFinished 覆盖晚于 Started 才接入的代次。
        Dispatcher.UIThread.ShutdownStarted += OnDispatcherShutdownChanged;
        Dispatcher.UIThread.ShutdownFinished += OnDispatcherShutdownChanged;
    }

    private void OnDispatcherShutdownChanged(object? sender, EventArgs e) => _dispatcherShutdownObserved = true;

    /// <summary>公开生命周期事件提供的终结证据；未观察到时按未终结处理。</summary>
    public bool UiDispatcherShuttingDown => _dispatcherShutdownObserved;

    /// <summary>属性观察限额按进程内稳定的 Dispatcher 对象跨代次共享。</summary>
    public object ObservationScope => Dispatcher.UIThread;

    /// <summary>释放全局窗口事件订阅；重复停止后旧目标不得继续接收窗口变化。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Dispatcher.UIThread.ShutdownStarted -= OnDispatcherShutdownChanged;
        Dispatcher.UIThread.ShutdownFinished -= OnDispatcherShutdownChanged;
        _windowOpenedSubscription.Dispose();
        _windowClosedSubscription.Dispose();
        lock (_windows) _windows.Clear();
    }

    public AgentCapabilities Capabilities { get; } = new(
        Framework: "Avalonia",
        FrameworkVersion: typeof(AvaloniaObject).Assembly.GetName().Version?.ToString(3) ?? "?",
        AgentVersion: typeof(AvaloniaAgentTarget).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        Features:
        [
            .. AgentCapabilities.StandardFeatures, AgentProtocol.MethodHitTest, AgentProtocol.MethodWheelEvent,
            AgentProtocol.MethodBindingInspect, AgentProtocol.MethodBindingUpdate, AgentProtocol.MethodPropertyWatch,
            AgentProtocol.MethodBindingErrors,
            AgentProtocol.MethodDataContext, AgentProtocol.MethodObjectInspect, AgentProtocol.MethodObjectRead,
            AgentProtocol.MethodObjectWatch, AgentProtocol.MethodCommandInspect, AgentProtocol.MethodCommandExecute,
            AgentProtocol.MethodVisualLayout, AgentProtocol.MethodVisualProperty,
            AgentProtocol.MethodVisualAppearance, AgentProtocol.MethodVisualResource,
            AgentProtocol.MethodWaitSample,
            AgentRuntimeLogProtocol.Method,
        ]);

    public string? MainWindowTitle =>
        (_application.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Title;

    private readonly object _bindingErrorsGate = new();
    private AvaloniaBindingErrorCollector? _bindingErrors;

    /// <summary>
    /// 持续绑定错误采集通道：惰性创建并复用同一实例；启停由 binding-errors 动作显式驱动，
    /// 服务端 dispose 会在后台线程调用 Stop（线程安全、不依赖 Dispatcher）。
    /// </summary>
    public IAgentBindingErrorCollector? BindingErrors
    {
        get
        {
            lock (_bindingErrorsGate)
                return _bindingErrors ??= new AvaloniaBindingErrorCollector(LookupNodeId);
        }
    }

    /// <summary>只认注册表已有的节点（CWT TryGetValue，不创建条目）；未发现的目标 NodeId 保持 null。</summary>
    private int? LookupNodeId(object target) => _registry.TryGetId(target, out var id) ? id : null;

    public async Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        EnsureCanStart(deadlineUtc, cancellationToken);
        if (Dispatcher.UIThread.CheckAccess()) return operation();

        var dispatched = Dispatcher.UIThread.InvokeAsync(() =>
        {
            EnsureCanStart(deadlineUtc, cancellationToken);
            return operation();
        });

        // 必须 async 等待：否则 using 在返回 Task 时立即释放 registration，取消时无法 Abort 尚未出队的操作。
        // Abort 失败表示操作已开始执行；此时取消只代表停止等待，不代表业务代码已停止（服务端映射为 OutcomeUnknown）。
        using var registration = cancellationToken.Register(() => dispatched.Abort());
        return await dispatched.GetTask().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureCanStart(DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DateTime.UtcNow >= deadlineUtc)
            throw new AgentOperationException(AgentOutcome.Expired, "请求已超过绝对截止时间，未执行。");
    }

    // ===== 共享树/元素工具 =====

    private static IReadOnlyList<Visual> VisualChildren(Visual visual)
        => visual.GetVisualChildren().ToList();

    private static AutomationPeer? CreatePeer(Control? control)
        => control is null ? null : ControlAutomationPeer.CreatePeerForElement(control);

    private static bool HasProvider<T>(AutomationPeer? peer) where T : class
    {
        if (peer is null) return false;
        try { return peer.GetProvider<T>() is not null; }
        catch (Exception) { return false; }
    }

    private static string? AutomationIdOf(StyledElement? element)
    {
        if (element is null) return null;
        try
        {
            var id = AutomationProperties.GetAutomationId(element);
            return string.IsNullOrEmpty(id) ? null : id;
        }
        catch (Exception) { return null; }
    }

    private static string? NameOf(StyledElement? element)
    {
        if (element is null) return null;
        try
        {
            var name = AutomationProperties.GetName(element);
            if (!string.IsNullOrEmpty(name)) return name;
        }
        catch (Exception) { }
        return string.IsNullOrEmpty(element.Name) ? null : element.Name;
    }

    private static string? TextOf(object element) => element switch
    {
        TextBlock tb => tb.Text,
        TextBox tb => tb.Text,
        ContentControl { Content: string s } => s,
        ContentControl { Content: TextBlock { Text: { } t } } => t,
        HeaderedContentControl { Header: string h } => h,
        HeaderedItemsControl { Header: string h } => h,
        ComboBox { SelectedItem: string s } => s,
        NumericUpDown nud => nud.Value?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        RangeBase rb => rb.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string UiaTypeName(Visual visual) => visual switch
    {
        Window => "Window",
        TextBlock => "Text",
        TextBox => "Edit",
        CheckBox => "CheckBox",       // Avalonia 的 ToggleButton 派生自 Button，必须排在 Button 前
        RadioButton => "RadioButton",
        Button => "Button",
        ComboBox => "ComboBox",
        ListBox => "List",
        ListBoxItem => "ListItem",
        TabControl => "Tab",
        TabItem => "TabItem",
        TreeView => "Tree",
        TreeViewItem => "TreeItem",
        Menu => "MenuBar",
        MenuItem => "MenuItem",
        Slider => "Slider",
        ScrollBar => "ScrollBar",
        ProgressBar => "ProgressBar",
        ScrollViewer => "Pane",
        Border => "Pane",
        Panel => "Pane",
        _ => visual.GetType().Name,
    };

    private static string? FullTypeOf(Visual visual) => visual.GetType().FullName;

    private static string? DataContextOf(Visual visual) => (visual as StyledElement)?.DataContext?.GetType().FullName;

    private static bool IsTemplatePart(Visual visual)
        => visual is StyledElement { TemplatedParent: not null };

    private static bool IsFocused(Visual visual) => visual is InputElement { IsFocused: true };

    private static bool IsEnabled(Visual visual) => visual is not InputElement ie || ie.IsEffectivelyEnabled;

    private static bool IsVisible(Visual visual) => visual.IsEffectivelyVisible;

    private static string? PatternsOf(Visual visual)
    {
        var peer = CreatePeer(visual as Control);
        if (peer is null) return null;
        var patterns = new List<string>(6);
        if (HasProvider<IInvokeProvider>(peer)) patterns.Add("invoke");
        if (HasProvider<IToggleProvider>(peer)) patterns.Add("toggle");
        if (HasProvider<ISelectionItemProvider>(peer)) patterns.Add("select");
        if (HasProvider<IExpandCollapseProvider>(peer)) patterns.Add("expandcollapse");
        if (HasProvider<IScrollProvider>(peer)) patterns.Add("scroll");
        if (HasProvider<IValueProvider>(peer)) patterns.Add("value");
        if (HasProvider<IRangeValueProvider>(peer)) patterns.Add("rangevalue");
        if (FindCommandSlots(visual as AvaloniaObject).Count > 0) patterns.Add("command");
        return patterns.Count == 0 ? null : string.Join(",", patterns);
    }

    private static AgentRect? BoundsOf(Visual visual, Visual root)
    {
        try
        {
            var scaling = TopLevel.GetTopLevel(root)?.RenderScaling ?? 1.0;
            if (ReferenceEquals(visual, root))
                return new AgentRect(0, 0, visual.Bounds.Width * scaling, visual.Bounds.Height * scaling);
            var origin = visual.TranslatePoint(default, root);
            return origin is { } p
                ? new AgentRect(p.X * scaling, p.Y * scaling,
                    visual.Bounds.Width * scaling, visual.Bounds.Height * scaling)
                : null;
        }
        catch (Exception) { return null; }
    }

    private static Visual? ParentOf(Visual visual)
        => visual is TopLevel ? null : visual.GetVisualParent();

    private static IEnumerable<Visual> SelfAndAncestors(Visual visual)
    {
        for (Visual? current = visual; current is not null; current = ParentOf(current))
            yield return current;
    }

    private static Window? WindowOf(Visual visual) => SelfAndAncestors(visual).OfType<Window>().FirstOrDefault();

    private static string Invariant(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => onNext(value);
    }

    private sealed class AvaloniaNodeRegistry
    {
        private sealed class Box(int id) { public int Id { get; } = id; }

        private readonly ConditionalWeakTable<object, Box> _ids = new();
        private readonly Dictionary<int, WeakReference<object>> _objects = new();
        private int _next;

        public int IdOf(object value)
        {
            var box = _ids.GetValue(value, key =>
            {
                var id = ++_next;
                _objects[id] = new WeakReference<object>(key);
                if (_objects.Count % 2048 == 0) Purge();
                return new Box(id);
            });
            return box.Id;
        }

        /// <summary>只查已有节点：CWT TryGetValue 不创建条目，可在采集线程安全调用。</summary>
        public bool TryGetId(object value, out int id)
        {
            if (_ids.TryGetValue(value, out var box))
            {
                id = box.Id;
                return true;
            }
            id = 0;
            return false;
        }

        public Visual Get(int id)
        {
            if (_objects.TryGetValue(id, out var weak) && weak.TryGetTarget(out var target) && target is Visual visual)
                return visual;
            throw new AgentOperationException(AgentOutcome.Rejected, $"节点 {id} 已失效。请重新 ui_find。");
        }

        private void Purge()
        {
            foreach (var dead in _objects.Where(kv => !kv.Value.TryGetTarget(out _)).Select(kv => kv.Key).ToList())
                _objects.Remove(dead);
        }
    }
}
