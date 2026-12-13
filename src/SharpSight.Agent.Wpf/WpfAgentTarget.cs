using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>WPF 侧的 <see cref="IAgentTarget"/>。所有成员只在 WPF UI 线程执行。</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WpfAgentTarget : IAgentTarget, IAgentRuntimeInspectionTarget, IAgentVisualDiagnosticsTarget, IAgentWaitTarget
{
    private readonly Application _application;
    private readonly Dispatcher _dispatcher;
    private readonly WpfNodeRegistry _registry = new();

    public WpfAgentTarget(Application application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _dispatcher = application.Dispatcher;
        BindingErrors = new WpfBindingErrorCollector(_registry.TryGetId);
    }

    public AgentCapabilities Capabilities { get; } = new(
        Framework: "WPF",
        FrameworkVersion: typeof(Window).Assembly.GetName().Version?.ToString(3) ?? "?",
        AgentVersion: typeof(WpfAgentTarget).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        Features: [.. AgentCapabilities.StandardFeatures, AgentProtocol.MethodHitTest,
            AgentProtocol.MethodBindingInspect, AgentProtocol.MethodBindingUpdate, AgentProtocol.MethodPropertyWatch,
            AgentProtocol.MethodBindingErrors, AgentProtocol.MethodDataContext, AgentProtocol.MethodObjectInspect,
            AgentProtocol.MethodObjectRead, AgentProtocol.MethodObjectWatch, AgentProtocol.MethodCommandInspect,
            AgentProtocol.MethodCommandExecute, AgentProtocol.MethodVisualLayout, AgentProtocol.MethodVisualProperty,
            AgentProtocol.MethodVisualAppearance, AgentProtocol.MethodVisualResource,
            AgentProtocol.MethodWaitSample,
            AgentRuntimeLogProtocol.Method,
        ]);

    public string? MainWindowTitle => _application.MainWindow?.Title;

    /// <summary>
    /// WPF 公开的 Dispatcher 终局状态；<c>ShutdownImpl</c> 在中止排队投递之前就把它置位，
    /// 因此投递被中止时读到的值必然已反映终结。
    /// </summary>
    public bool UiDispatcherShuttingDown => _dispatcher.HasShutdownFinished;

    /// <summary>属性观察限额按进程内稳定的 Dispatcher 对象跨代次共享。</summary>
    public object ObservationScope => _dispatcher;

    /// <summary>绑定错误持续采集：WPF DataBinding 追踪被动监听 + Validation.Error 公开事件。</summary>
    public IAgentBindingErrorCollector? BindingErrors { get; }

    public async Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        EnsureCanStart(deadlineUtc, cancellationToken);
        if (_dispatcher.CheckAccess()) return operation();

        var dispatched = _dispatcher.InvokeAsync(() =>
        {
            EnsureCanStart(deadlineUtc, cancellationToken);
            return operation();
        }, DispatcherPriority.Normal);

        // 必须 async 等待：否则 using 在返回 Task 时立即释放 registration，取消时无法 Abort 尚未出队的操作。
        // Abort 返回 false 表示操作已开始执行；此时 WaitAsync 取消只代表「等待结束」，不代表业务代码已停止，
        // 服务端会把 Started 之后的取消映射为 OutcomeUnknown。
        using var registration = cancellationToken.Register(
            static state => ((DispatcherOperation)state!).Abort(), dispatched);
        return await dispatched.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureCanStart(DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DateTime.UtcNow >= deadlineUtc)
            throw new AgentOperationException(AgentOutcome.Expired, "请求已超过绝对截止时间，未执行。");
    }

    // ===== 共享树/元素工具 =====

    private static IReadOnlyList<DependencyObject> VisualChildren(DependencyObject node)
    {
        var count = node is Visual ? VisualTreeHelper.GetChildrenCount(node) : 0;
        if (count == 0) return [];
        var children = new List<DependencyObject>(count);
        for (var i = 0; i < count; i++) children.Add(VisualTreeHelper.GetChild(node, i));
        return children;
    }

    private static AutomationPeer? CreatePeer(DependencyObject element)
    {
        try
        {
            return element switch
            {
                UIElement ui => UIElementAutomationPeer.CreatePeerForElement(ui),
                ContentElement content => ContentElementAutomationPeer.CreatePeerForElement(content),
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool HasPattern(AutomationPeer? peer, PatternInterface pattern)
    {
        if (peer is null) return false;
        try { return peer.GetPattern(pattern) is not null; }
        catch (Exception) { return false; }
    }

    private static string? AutomationIdOf(DependencyObject element)
    {
        try
        {
            var id = AutomationProperties.GetAutomationId(element);
            return string.IsNullOrEmpty(id) ? null : id;
        }
        catch (Exception) { return null; }
    }

    private static string? NameOf(DependencyObject element)
    {
        try
        {
            var name = AutomationProperties.GetName(element);
            if (!string.IsNullOrEmpty(name)) return name;
        }
        catch (Exception) { }
        return element switch
        {
            FrameworkElement fe when !string.IsNullOrEmpty(fe.Name) => fe.Name,
            _ => null,
        };
    }

    private static string? TextOf(DependencyObject element) => element switch
    {
        TextBlock tb => tb.Text,
        TextBox tb => tb.Text,
        PasswordBox box => box.Password,
        ComboBox cb => cb.Text,
        ContentControl { Content: string s } => s,
        ContentControl { Content: TextBlock { Text: { } t } } => t,
        HeaderedContentControl { Header: string h } => h,
        HeaderedItemsControl { Header: string h } => h,
        System.Windows.Controls.Primitives.RangeBase rb => rb.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>把 CLR 控件类型映射到 UIA 风格名称，保持与现有 ui_find 输出/过滤习惯一致。</summary>
    private static string UiaTypeName(DependencyObject element) => element switch
    {
        Window => "Window",
        TextBlock => "Text",
        TextBox => "Edit",
        RichTextBox => "Edit",
        PasswordBox => "Edit",
        Button => "Button",
        CheckBox => "CheckBox",
        RadioButton => "RadioButton",
        ComboBox => "ComboBox",
        ListBox => "List",   // ListView 派生自 ListBox
        ListViewItem => "ListItem",
        ListBoxItem => "ListItem",
        TabControl => "Tab",
        TabItem => "TabItem",
        TreeView => "Tree",
        TreeViewItem => "TreeItem",
        Menu => "MenuBar",
        MenuItem => "MenuItem",
        Slider => "Slider",
        System.Windows.Controls.Primitives.ScrollBar => "ScrollBar",
        ProgressBar => "ProgressBar",
        ScrollViewer => "Pane",
        GroupBox => "Group",
        Expander => "Group",
        ToolTip => "ToolTip",
        _ => element.GetType().Name,
    };

    private static string? FullTypeOf(DependencyObject element) => element.GetType().FullName;

    private static string? DataContextOf(DependencyObject element) => element switch
    {
        FrameworkElement fe => fe.DataContext?.GetType().FullName,
        FrameworkContentElement fce => fce.DataContext?.GetType().FullName,
        _ => null,
    };

    private static bool IsTemplatePart(DependencyObject element)
        => element is FrameworkElement { TemplatedParent: not null }
           || element is FrameworkContentElement { TemplatedParent: not null };

    private static bool IsFocused(DependencyObject element) => element switch
    {
        UIElement ui => ui.IsKeyboardFocused,
        FrameworkContentElement fce => fce.IsKeyboardFocused,
        _ => false,
    };

    private static bool IsEnabled(DependencyObject element) => element is not UIElement ui || ui.IsEnabled;

    private static bool IsVisible(DependencyObject element) => element is not UIElement ui || ui.IsVisible;

    private static string? PatternsOf(DependencyObject element)
    {
        var peer = CreatePeer(element);
        if (peer is null) return null;
        var patterns = new List<string>(6);
        if (HasPattern(peer, PatternInterface.Invoke)) patterns.Add("invoke");
        if (HasPattern(peer, PatternInterface.Toggle)) patterns.Add("toggle");
        if (HasPattern(peer, PatternInterface.SelectionItem)) patterns.Add("select");
        if (HasPattern(peer, PatternInterface.ExpandCollapse)) patterns.Add("expandcollapse");
        if (HasPattern(peer, PatternInterface.Scroll)) patterns.Add("scroll");
        if (HasPattern(peer, PatternInterface.ScrollItem)) patterns.Add("scrollitem");
        if (HasPattern(peer, PatternInterface.Value)) patterns.Add("value");
        if (HasPattern(peer, PatternInterface.RangeValue)) patterns.Add("rangevalue");
        if (HasPattern(peer, PatternInterface.Window)) patterns.Add("window");
        if (CommandCandidateNames(element) is not null) patterns.Add("command");
        return patterns.Count == 0 ? null : string.Join(",", patterns);
    }

    private static AgentRect? BoundsOf(DependencyObject element, Visual? root)
    {
        if (element is not Visual visual || root is null) return null;
        try
        {
            var size = element is UIElement ui ? ui.RenderSize : default;
            var dpi = VisualTreeHelper.GetDpi(root);
            if (ReferenceEquals(visual, root))
                return new AgentRect(0, 0, size.Width * dpi.DpiScaleX, size.Height * dpi.DpiScaleY);
            var origin = visual.TransformToAncestor(root).Transform(new Point(0, 0));
            return new AgentRect(
                origin.X * dpi.DpiScaleX, origin.Y * dpi.DpiScaleY,
                size.Width * dpi.DpiScaleX, size.Height * dpi.DpiScaleY);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsInSubtree(DependencyObject node, DependencyObject root)
    {
        for (DependencyObject? current = node; current is not null; current = ParentOf(current))
            if (ReferenceEquals(current, root)) return true;
        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject node)
    {
        var logical = LogicalTreeHelper.GetParent(node);
        if (logical is not null) return logical;
        return node is Visual ? VisualTreeHelper.GetParent(node) : null;
    }

    private static IEnumerable<DependencyObject> SelfAndAncestors(DependencyObject node)
    {
        for (DependencyObject? current = node; current is not null; current = ParentOf(current))
            yield return current;
    }

    private static Window? WindowOf(DependencyObject element)
        => SelfAndAncestors(element).OfType<Window>().FirstOrDefault();

    private static string Invariant(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private sealed class WpfNodeRegistry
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

        /// <summary>只读查询：绑定错误采集等旁路只关联已发现节点，不为不可见对象写注册表。</summary>
        public int? TryGetId(object value)
            => _ids.TryGetValue(value, out var box) ? box.Id : null;

        public DependencyObject Get(int id)
        {
            if (_objects.TryGetValue(id, out var weak) && weak.TryGetTarget(out var target) && target is DependencyObject element)
                return element;
            throw new AgentException($"节点 {id} 已失效（控件已从树中移除或已被回收）。请重新 ui_find。");
        }

        private void Purge()
        {
            foreach (var dead in _objects.Where(kv => !kv.Value.TryGetTarget(out _)).Select(kv => kv.Key).ToList())
                _objects.Remove(dead);
        }
    }
}
