using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;

namespace FixtureProbes;

/// <summary>
/// Phase 03 视觉诊断副作用探针（Avalonia）。挂载受 SHARPSIGHT_VISUAL_PROBES=1 门控：
/// 未设置时 AddTo 为无操作，既有夹具用例行为与产物布局保持不变。
/// 四类计数（自定义 getter、延迟资源、布局、模板）只由夹具自身动作或被测 IPC 触发；
/// 计数经 object-read 路径直读属性，不经文本回写——文本更新会引发布局回路，
/// 使布局计数无法区分「读数刷新」与「诊断副作用」。
/// </summary>
public static class AvaloniaVisualProbes
{
    public const string GateEnvironmentVariable = "SHARPSIGHT_VISUAL_PROBES";
    public const string ProbeHostId = "visualProbe";
    public const string LayoutId = "layoutProbe";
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
    public const string DeferredFactoryKey = "visualDeferredFactory";
    public const string DeferredFactoryButtonId = "deferredFactoryButton";
    public const string DeferredFactoryHostId = "deferredFactoryHost";
    public const string TemplateBuildHostId = "templateBuildHost";
    public const string TemplateBuildApplyButtonId = "templateBuildApplyButton";
    // P1-01 敏感属性探针：派生 new 隐藏计数 + automationName 覆盖 framework Name。
    public const string SensitiveNameId = "sensitiveNameProbe";
    public const string SensitiveNameHideId = "sensitiveNameHideProbe";
    public const string SensitivePasswordId = "sensitivePasswordProbe";
    public const string SensitivePasswordHideId = "sensitivePasswordHideProbe";
    public const string SensitiveHideReadButtonId = "sensitiveHideReadButton";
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
        var style = new Style(selector => selector.OfType<TextBlock>());
        style.Setters.Add(new Setter(TextBlock.BackgroundProperty, Brushes.LightCoral));
        styleProbe.Styles.Add(style);
        SetId(styleProbe, StyleId);

        var evidence = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        SetId(evidence, EvidenceId);
        // Startup Hook 可在视觉树挂载后加载适配器，因此由已连接的测试触发采样。
        var refreshEvidence = ActionButton("refreshAgentEvidence", "采集程序集加载证据", () => RefreshEvidence(evidence));

        var deferredFactory = new DeferredFactoryProbe();
        var deferredFactoryHost = new TextBlock { Text = "deferred factory" };
        SetId(deferredFactoryHost, DeferredFactoryHostId);
        var deferredFactoryResources = new ResourceDictionary();
        deferredFactoryResources.AddDeferred(DeferredFactoryKey, _ => deferredFactory.Build());
        deferredFactoryHost.Resources = deferredFactoryResources;

        var templateBuild = new TemplateBuildProbe();
        var templateBuildHost = new Button { Content = "模板构建", Template = new FuncControlTemplate((_, _) => templateBuild.Build()) };
        SetId(templateBuildHost, TemplateBuildHostId);

        var deferredStyle = new DeferredFactoryProbe();
        var deferredStyleHost = new DeferredStyleProbe(deferredStyle);
        SetId(deferredStyleHost, DeferredStyleHostId);
        var deferredClassStyle = new Style(selector => selector.OfType<DeferredStyleProbe>().Class("r1-deferred-resource-active"));
        var deferredStyleResources = new ResourceDictionary();
        deferredStyleResources.AddDeferred(DeferredStyleKey, _ => deferredStyle.Build());
        deferredClassStyle.Resources = deferredStyleResources;
        deferredClassStyle.Setters.Add(new Setter(TextBlock.TextProperty, new DynamicResourceExtension(DeferredStyleKey)));
        deferredStyleHost.Styles.Add(deferredClassStyle);

        var savedTemplate = templateCount.Template;
        var deferredEval = ActionButton(DeferredEvalButtonId, "求值延迟资源", () => _ = host.ResourceProbe.Value);
        var deferredFactoryInvoke = ActionButton(DeferredFactoryButtonId, "求值延迟资源工厂", () => deferredFactoryHost.Resources.TryGetValue(DeferredFactoryKey, out _));
        var templateBuildApply = ActionButton(TemplateBuildApplyButtonId, "应用模板工厂", () => templateBuildHost.ApplyTemplate());
        var deferredStyleActivate = ActionButton(DeferredStyleActivateButtonId, "激活延迟动态资源 Setter",
            () => deferredStyleHost.Classes.Add("r1-deferred-resource-active"));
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
        for (var index = 0; index < 513; index++) overBudgetResources.Resources.Add($"probeKey{index}", index);
        partialResources.Styles.Add(new ApplicationStyle());
        var grid = new Grid();
        var gridChild = new Border();
        SetId(gridChild, "gridLayoutProbe");
        grid.Children.Add(gridChild);
        var bareVisual = new BareVisualHost();
        panel.Children.Add(partialResources);
        panel.Children.Add(overBudgetResources);
        panel.Children.Add(grid);
        panel.Children.Add(bareVisual);

        // P1-01：framework Name=Password（敏感名单）但 AutomationProperties.Name="ordinary"
        // （非敏感覆盖）。旧 NameOf 只返回 Automation 名 -> IsSensitiveTarget 漏判，
        // ui_property_source 对非字符串框架属性（如 Width）会明文返回。
        var sensitiveName = new ProbeHost { Width = 42, Height = 14, Name = "Password" };
        AutomationProperties.SetName(sensitiveName, "ordinary");
        SetId(sensitiveName, SensitiveNameId);
        panel.Children.Add(sensitiveName);

        // P1-01 反证控件：派生 new 隐藏 Name/PasswordChar（基类引用不可达，正控经派生引用计数）。
        // 经基类引用赋值走框架 setter，避免派生隐藏 setter 干扰。
        var nameHide = new NameHideControl();
        ((StyledElement)nameHide).Name = "ordinaryName";
        SetId(nameHide, SensitiveNameHideId);
        // PasswordChar 保持 '\0'：隐藏分发反证只验证基类引用不走隐藏 getter。
        var passwordHide = new PasswordCharHideTextBox();
        SetId(passwordHide, SensitivePasswordId);
        var passwordHide2 = new PasswordCharHideTextBox();
        SetId(passwordHide2, SensitivePasswordHideId);
        panel.Children.Add(nameHide);
        panel.Children.Add(passwordHide);
        panel.Children.Add(passwordHide2);
        var hideRead = ActionButton(SensitiveHideReadButtonId, "读取隐藏 Getter（正控）", () =>
        {
            _ = nameHide.Name;
            _ = passwordHide.PasswordChar;
            _ = passwordHide2.PasswordChar;
        });
        panel.Children.Add(hideRead);
        panel.Children.Add(propertyProbe);
        Control nestedStyleProbe = styleProbe;
        for (var depth = 0; depth < 17; depth++)
            nestedStyleProbe = new Border { Child = nestedStyleProbe };
        panel.Children.Add(nestedStyleProbe);
        panel.Children.Add(host);
        panel.Children.Add(layout);
        panel.Children.Add(template);
        panel.Children.Add(templateCount);
        panel.Children.Add(evidence);
        panel.Children.Add(refreshEvidence);
        panel.Children.Add(deferredEval);
        panel.Children.Add(deferredFactoryHost);
        panel.Children.Add(deferredFactoryInvoke);
        panel.Children.Add(templateBuildHost);
        panel.Children.Add(deferredStyleHost);
        panel.Children.Add(deferredStyleActivate);
        panel.Children.Add(templateBuildApply);
        panel.Children.Add(templateOff);
        panel.Children.Add(templateOn);
        panel.Children.Add(layoutInvalidate);
        return new Handle(host, layout, templateCount, evidence, deferredFactory, templateBuild);
    }

    private sealed class ApplicationResourceDictionary : ResourceDictionary { }

    private sealed class ApplicationStyle : Style { }

    private sealed class BareVisual : Visual { }

    private sealed class BareVisualHost : Control
    {
        public BareVisualHost()
        {
            var child = new BareVisual();
            SetId(child, "bareVisualProbe");
            VisualChildren.Add(child);
        }
    }

    private static Button ActionButton(string id, string text, Action onClick)
    {
        var button = new Button { Content = text };
        SetId(button, id);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static void SetId(StyledElement element, string id)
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

    public sealed class Handle(ProbeHost host, LayoutCounter layout, TemplateCountProbe templateCount, TextBlock evidence,
        DeferredFactoryProbe deferredFactory, TemplateBuildProbe templateBuild)
    {
        public static readonly Handle Skipped = new(null!, null!, null!, null!, null!, null!);

        public bool Attached { get; } = host is not null;

        public ProbeHost Host => host;

        public LayoutCounter Layout => layout;

        public TemplateCountProbe TemplateCount => templateCount;

        public string EvidenceText => evidence.Text ?? string.Empty;

        public DeferredFactoryProbe DeferredFactory => deferredFactory;

        public TemplateBuildProbe TemplateBuild => templateBuild;
    }

    /// <summary>
    /// 探针宿主：自定义 CLR getter、DirectProperty 自定义 getter 与延迟资源共置。
    /// DirectProperty 查询按被动边界必须 Unsupported 且不得执行 getter。
    /// </summary>
    public sealed class ProbeHost : Control
    {
        public static readonly DirectProperty<ProbeHost, string> TrackedDirectProperty =
            AvaloniaProperty.RegisterDirect<ProbeHost, string>(
                nameof(TrackedDirect), host => host.TrackedDirect);

        private int _getterReads;
        private int _directGetterReads;
        private string _trackedDirect = "";

        public ProbeHost() => ResourceProbe = new DeferredResourceProbe();

        public DeferredResourceProbe ResourceProbe { get; }

        /// <summary>自定义 CLR getter：诊断若读取它会计入 <see cref="GetterReads"/>，被动路径必须为 0 增量。</summary>
        public string TrackedValue
        {
            get
            {
                _getterReads++;
                return "getter:" + _getterReads;
            }
        }

        public int GetterReads => _getterReads;

        /// <summary>
        /// DirectProperty 包装：属性系统读取（含注册 getter 路由）与 CLR 直读都会计数——
        /// ui_property_source 若走 GetDiagnostic/GetValue 路径执行自定义 getter，计数必须为 0 增量。
        /// </summary>
        public string TrackedDirect
        {
            get
            {
                _directGetterReads++;
                return _trackedDirect;
            }
            set => SetAndRaise(TrackedDirectProperty, ref _trackedDirect, value);
        }

        public int DirectGetterReads => _directGetterReads;

        public int DeferredResourceEvals => ResourceProbe.Evaluations;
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

    /// <summary>延迟资源工厂：Avalonia ResourceDictionary.AddDeferred 的工厂只在读取资源值时执行。</summary>
    public sealed class DeferredFactoryProbe
    {
        private int _factoryBuilds;

        public int FactoryBuilds => _factoryBuilds;

        public string Build()
        {
            _factoryBuilds++;
            return "factory:" + _factoryBuilds;
        }
    }

    public sealed class DeferredStyleProbe(DeferredFactoryProbe factory) : TextBlock
    {
        public int FactoryBuilds => factory.FactoryBuilds;
    }

    /// <summary>模板工厂：FuncControlTemplate 只在模板应用时调用 Build。</summary>
    public sealed class TemplateBuildProbe
    {
        private int _templateBuilds;

        public int TemplateBuilds => _templateBuilds;

        public Border Build()
        {
            _templateBuilds++;
            return new Border();
        }
    }

    /// <summary>布局计数：measure/arrange 真实执行次数；读数经 object-read 直读，不回写文本。</summary>
    public sealed class LayoutCounter : Border
    {
        public int MeasureCount { get; private set; }

        public int ArrangeCount { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            MeasureCount++;
            return base.MeasureOverride(availableSize);
        }

        protected override Size ArrangeOverride(Size finalBounds)
        {
            ArrangeCount++;
            return base.ArrangeOverride(finalBounds);
        }
    }

    /// <summary>P1-01：new 隐藏 Name 的派生控件。隐藏 getter 独立槽位，经 StyledElement 引用不可达；经派生引用计数（正控）。计数暴露为计数属性（GetterReadsHide 风格），避免 object-read 字段路径取不到。命名避免 HideReads 本身与隐藏语义混淆。</summary>
    public sealed class NameHideControl : Border
    {
        private int _hideReads;
        public int HideReadCount => _hideReads;
#pragma warning disable CS0108 // 隐藏基类 Name：独立分发槽位，正控用
        public new string? Name
        {
            get { _hideReads++; return "hidden-name"; }
            set { _hideReads++; }
        }
#pragma warning restore CS0108
    }

    /// <summary>P1-01：new 隐藏 PasswordChar 的派生 TextBox（非虚框架属性，基类引用走框架 getter）。PasswordChar 保持 '\0'（非敏感），隐藏 getter 仅经正控按钮读取——避免 object-inspect 整体脱敏掩盖计数读数；PasswordChar 框架敏感判定本身由既有 secretBox 覆盖。</summary>
    public sealed class PasswordCharHideTextBox : TextBox
    {
        private int _hideReads;
        public int HideReadCount => _hideReads;
#pragma warning disable CS0108
        public new char PasswordChar
        {
            get { _hideReads++; return 'x'; }
            set { _hideReads++; }
        }
#pragma warning restore CS0108
    }

    /// <summary>模板计数：模板应用（生成视觉树）次数；外观查询不得触发重新应用。</summary>
    public sealed class TemplateCountProbe : Button
    {
        private int _templateApplications;

        public int TemplateApplications => _templateApplications;

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            _templateApplications++;
            base.OnApplyTemplate(e);
        }
    }
}
