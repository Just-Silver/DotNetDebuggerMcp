using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;

namespace FixtureProbes;

/// <summary>
/// Phase 03 视觉诊断副作用探针（WPF）。挂载受 SHARPSIGHT_VISUAL_PROBES=1 门控：
/// 未设置时 AddTo 为无操作，既有夹具用例行为与产物布局保持不变。
/// 四类计数（自定义 getter、延迟资源、布局、模板）只由夹具自身动作或被测 IPC 触发；
/// 计数经 object-read 路径直读属性，不经文本回写——文本更新会引发布局回路，
/// 使布局计数无法区分「读数刷新」与「诊断副作用」。
/// </summary>
public static class WpfVisualProbes
{
    public const string GateEnvironmentVariable = "SHARPSIGHT_VISUAL_PROBES";
    public const string ProbeHostId = "visualProbe";
    public const string LayoutId = "layoutProbe";
    public const string DerivedGridId = "derivedGridProbe";
    public const string TemplateId = "templateProbe";
    public const string TemplateCountId = "templateCountProbe";
    public const string PropertyId = "propertyProbe";
    public const string StyleId = "styleProbe";
    public const string EvidenceId = "agentEvidence";
    public const string DeferredKey = "visualDeferredProbe";
    public const string DeferredEvalButtonId = "deferredEvalButton";
    public const string TemplateOffButtonId = "templateOffButton";
    public const string TemplateOnButtonId = "templateOnButton";
    public const string LayoutInvalidateButtonId = "layoutInvalidateButton";
    public const string DeferredStyleHostId = "deferredStyleHost";
    public const string DeferredStyleActivateButtonId = "deferredStyleActivateButton";
    public const string DeferredStyleKey = "visualDeferredStyleSetter";

    public static Handle AddTo(Panel panel)
    {
        if (Environment.GetEnvironmentVariable(GateEnvironmentVariable) != "1") return Handle.Skipped;
        ArgumentNullException.ThrowIfNull(panel);

        var host = new ProbeHost { Width = 137, Height = 24 };
        SetId(host, ProbeHostId);
        // 标准 ResourceDictionary 字符串键：资源声明扫描只比对字符串，不得读取值触发求值。
        host.Resources[DeferredKey] = new DeferredResourceProbe();

        var layout = new LayoutCounter { Width = 100, Height = 12, Background = Brushes.Gray };
        SetId(layout, LayoutId);

        var template = new Button { Content = "模板探针" };
        SetId(template, TemplateId);

        var templateCount = new TemplateCountProbe { Content = "模板计数" };
        SetId(templateCount, TemplateCountId);

        var propertyProbe = new TextBlock { Text = "local text" };
        SetId(propertyProbe, PropertyId);

        var styleProbe = new TextBlock { Text = "styled text" };
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.BackgroundProperty, Brushes.LightCoral));
        styleProbe.Style = style;
        SetId(styleProbe, StyleId);

        var assemblyName = typeof(WpfVisualProbes).Assembly.GetName().Name;
        var deferredDictionary = (ResourceDictionary)Application.LoadComponent(
            new Uri($"/{assemblyName};component/VisualProbes/WpfDeferredResources.xaml", UriKind.Relative));
        var deferredStyleProbe = new DeferredStyleProbe { Tag = "inactive", Child = new TextBlock { Text = "deferred style idle" } };
        var deferredStyle = new Style(typeof(Border));
        deferredStyle.Resources.MergedDictionaries.Add(deferredDictionary);
        var inactiveTrigger = new Trigger { Property = FrameworkElement.TagProperty, Value = "active" };
        inactiveTrigger.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new DynamicResourceExtension(DeferredStyleKey)));
        deferredStyle.Triggers.Add(inactiveTrigger);
        deferredStyleProbe.Style = deferredStyle;
        SetId(deferredStyleProbe, DeferredStyleHostId);

        var evidence = new TextBlock { TextWrapping = TextWrapping.Wrap };
        SetId(evidence, EvidenceId);
        var refreshEvidence = ActionButton("refreshAgentEvidence", "采集程序集加载证据", () => RefreshEvidence(evidence));

        ControlTemplate? savedTemplate = null;
        var deferredEval = ActionButton(DeferredEvalButtonId, "求值延迟资源", () => _ = host.ResourceProbe.Value);
        var deferredStyleActivate = ActionButton(DeferredStyleActivateButtonId, "激活延迟动态资源 Setter",
            () =>
            {
                deferredStyleProbe.Tag = "active";
                _ = deferredStyleProbe.ToolTip;
            });
        var templateOff = ActionButton(TemplateOffButtonId, "卸下模板", () =>
        {
            savedTemplate = templateCount.Template;
            templateCount.Template = null;
        });
        var templateOn = ActionButton(TemplateOnButtonId, "恢复模板", () =>
        {
            if (savedTemplate is not null) templateCount.Template = savedTemplate;
        });
        var layoutInvalidate = ActionButton(LayoutInvalidateButtonId, "触发布局", () =>
            layout.Width = layout.Width == 100 ? 120 : 100);

        var partialResources = new Border { Resources = new ApplicationResourceDictionary() };
        SetId(partialResources, "partialResourceProbe");
        partialResources.Resources.Add("unscannedResourceKey", new object());
        var overBudgetResources = new Border();
        SetId(overBudgetResources, "overBudgetResourceProbe");
        PopulateOverBudgetResources(overBudgetResources.Resources);
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(13) });
        var gridChild = new Border();
        SetId(gridChild, "gridLayoutProbe");
        grid.Children.Add(gridChild);
        // 基类与派生轨道混排：验证派生条目不被跳过，且其后的条目索引不偏移。
        var derivedGrid = new Grid();
        derivedGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(13) });
        derivedGrid.RowDefinitions.Add(new DerivedRowDefinition { Height = new GridLength(21) });
        derivedGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        derivedGrid.ColumnDefinitions.Add(new DerivedColumnDefinition { Width = new GridLength(9) });
        derivedGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(17) });
        var derivedGridChild = new Border();
        SetId(derivedGridChild, DerivedGridId);
        derivedGrid.Children.Add(derivedGridChild);
        panel.Children.Add(partialResources);
        panel.Children.Add(overBudgetResources);
        panel.Children.Add(grid);
        panel.Children.Add(derivedGrid);
        panel.Children.Add(propertyProbe);
        panel.Children.Add(styleProbe);
        panel.Children.Add(deferredStyleProbe);
        panel.Children.Add(deferredStyleActivate);
        panel.Children.Add(host);
        panel.Children.Add(layout);
        panel.Children.Add(template);
        panel.Children.Add(templateCount);
        panel.Children.Add(evidence);
        panel.Children.Add(refreshEvidence);
        panel.Children.Add(deferredEval);
        panel.Children.Add(templateOff);
        panel.Children.Add(templateOn);
        panel.Children.Add(layoutInvalidate);
        return new Handle(host, layout, templateCount, evidence);
    }

    private sealed class ApplicationResourceDictionary : ResourceDictionary { }

    private static void PopulateOverBudgetResources(ResourceDictionary resources)
    {
        for (var index = 0; index < 513; index++) resources.Add($"probeKey{index}", index);
    }

    private static Button ActionButton(string id, string text, Action onClick)
    {
        var button = new Button { Content = text };
        SetId(button, id);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static void SetId(FrameworkElement element, string id)
        => AutomationProperties.SetAutomationId(element, id);

    /// <summary>已加载 SharpSight 程序集及物理路径：接入路径（包缓存输出目录 / Startup Hook agents 目录）的运行期证据。</summary>
    private static void RefreshEvidence(TextBlock target)
    {
        var parts = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => assembly.GetName().Name?.StartsWith("SharpSight.", StringComparison.Ordinal) == true)
            .Select(assembly =>
            {
                string location;
                try { location = assembly.Location; }
                catch (NotSupportedException) { location = "<不支持位置查询>"; }
                return assembly.GetName().Name + "=" + location;
            })
            .OrderBy(part => part, StringComparer.Ordinal);
        target.Text = string.Join(";", parts);
    }

    public sealed class Handle(ProbeHost host, LayoutCounter layout, TemplateCountProbe templateCount, TextBlock evidence)
    {
        public static readonly Handle Skipped = new(null!, null!, null!, null!);

        public bool Attached { get; } = host is not null;

        public ProbeHost Host => host;

        public LayoutCounter Layout => layout;

        public TemplateCountProbe TemplateCount => templateCount;

        public string EvidenceText => evidence.Text;
    }

    /// <summary>探针宿主：自定义 CLR getter 与延迟资源共置，计数属性供 object-read 直读。</summary>
    public sealed class ProbeHost : Control
    {
        private int _getterReads;

        public ProbeHost() => ResourceProbe = new DeferredResourceProbe();

        public DeferredResourceProbe ResourceProbe { get; }

        /// <summary>自定义 getter：诊断若读取它会计入 <see cref="GetterReads"/>，被动路径必须为 0 增量。</summary>
        public string TrackedValue
        {
            get
            {
                _getterReads++;
                return "getter:" + _getterReads;
            }
        }

        public int GetterReads => _getterReads;

        public int DeferredResourceEvals => ResourceProbe.Evaluations;
    }

    public sealed class DeferredStyleProbe : Border
    {
        public int DeferredValueCreated => DeferredProbeValue.Created;
    }

    /// <summary>延迟资源值：只有读取 Value（或求值等价路径）才计数，键比较不计数。</summary>
    public sealed class DeferredResourceProbe
    {
        private int _evaluations;

        public int Evaluations => _evaluations;

        public string Value
        {
            get
            {
                _evaluations++;
                return "deferred:" + _evaluations;
            }
        }
    }

    /// <summary>布局计数：measure/arrange 真实执行次数；读数经 object-read 直读，不回写文本。</summary>
    public sealed class LayoutCounter : Border
    {
        public int MeasureCount { get; private set; }

        public int ArrangeCount { get; private set; }

        protected override Size MeasureOverride(Size constraint)
        {
            MeasureCount++;
            return base.MeasureOverride(constraint);
        }

        protected override Size ArrangeOverride(Size arrangeBounds)
        {
            ArrangeCount++;
            return base.ArrangeOverride(arrangeBounds);
        }
    }

    /// <summary>模板计数：模板应用（生成视觉树）次数；外观查询不得触发重新应用。</summary>
    public sealed class TemplateCountProbe : Button
    {
        private int _templateApplications;

        public int TemplateApplications => _templateApplications;

        public override void OnApplyTemplate()
        {
            _templateApplications++;
            base.OnApplyTemplate();
        }
    }

    /// <summary>派生行轨道：基类 ActualHeight 非虚且读 Grid 计算值；隐藏 getter 返回哨兵，误调用即可辨。</summary>
    public sealed class DerivedRowDefinition : RowDefinition
    {
        public const double HiddenActualHeight = -101;

        public new double ActualHeight => HiddenActualHeight;
    }

    /// <summary>派生列轨道：基类 ActualWidth 非虚且读 Grid 计算值；隐藏 getter 返回哨兵，误调用即可辨。</summary>
    public sealed class DerivedColumnDefinition : ColumnDefinition
    {
        public const double HiddenActualWidth = -102;

        public new double ActualWidth => HiddenActualWidth;
    }
}

public sealed class DeferredProbeValue
{
    private static int _created;

    public DeferredProbeValue() => Interlocked.Increment(ref _created);

    public static int Created => Volatile.Read(ref _created);
}
