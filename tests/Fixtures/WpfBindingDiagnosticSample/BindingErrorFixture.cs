using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace WpfBindingDiagnosticSample;

/// <summary>
/// 绑定错误夹具扩展（独立文件，Program.cs 仅两行显式调用）：
/// 1) <see cref="ConfigureTrace"/> 在 Main 最先执行：SHARPSIGHT_BINDING_TRACE=1 时由宿主自身启用
///    WPF DataBinding 追踪（Refresh 打开 AvTrace 总闸、Switch.Level 决定事件级别）——这是宿主配置行为，
///    Agent 只被动挂接监听器、从不改开关；
/// 2) <see cref="AttachProbe"/> 在面板构建后追加探针控件：
///    - bindingErrorProbeBox：NotifyOnValidationError=true 的 TwoWay/Explicit 绑定（Validation.Error
///      事件按绑定声明才发出），带 BlockedNameRule 与 NotifyDataError 规则；
///    - bindingErrorProbeConvert：string→double 默认转换必失败的绑定（默认转换路径被 WPF ConvertHelper
///      捕获并稳定报出事件 6；用户转换器抛异常属故意不捕获路径，不可用作探针）；
///    - bindingErrorProbe 按钮：每次点击依次对编辑器提交会抛异常的源写入（追踪事件 8），
///     再向探针框提交 blocked（验证失败事件）。同键聚合：重复点击 Count 增长、Cursor 前进。
/// </summary>
internal static class BindingErrorFixture
{
    internal const string TraceVariable = "SHARPSIGHT_BINDING_TRACE";
    internal const string ProbeAutomationId = "bindingErrorProbe";
    internal const string ProbeBoxAutomationId = "bindingErrorProbeBox";
    internal const string ConvertProbeAutomationId = "bindingErrorProbeConvert";
    internal const string LockToggleAutomationId = "bindingErrorLockToggle";

    private const string EditorAutomationId = "editor";

    internal static void ConfigureTrace()
    {
        if (!IsTraceRequested()) return;
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
    }

    internal static void AttachProbe(Panel panel)
    {
        panel.Children.Add(BuildProbeBox());
        panel.Children.Add(BuildConvertProbe());
        panel.Children.Add(BuildProbeButton(panel));
        panel.Children.Add(BuildLockToggle());
    }

    /// <summary>
    /// 宿主侧翻转 <see cref="Trace.UseGlobalLock"/>（宿主自身配置行为，Agent 不改开关）：
    /// 用于真实复现"挂接后宿主关闭/重开全局锁"序列，验证采集状态不误报、单例监听器不积攒。
    /// </summary>
    private static Button BuildLockToggle()
    {
        var toggle = new Button { Content = "Toggle trace global lock" };
        AutomationProperties.SetAutomationId(toggle, LockToggleAutomationId);
        toggle.Click += (_, _) => Trace.UseGlobalLock = !Trace.UseGlobalLock;
        return toggle;
    }

    private static TextBox BuildProbeBox()
    {
        var box = new TextBox();
        AutomationProperties.SetAutomationId(box, ProbeBoxAutomationId);
        var binding = new Binding(nameof(Model.Name))
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.Explicit,
            NotifyOnValidationError = true,
            ValidatesOnNotifyDataErrors = true,
        };
        binding.ValidationRules.Add(new BlockedNameRule());
        box.SetBinding(TextBox.TextProperty, binding);
        return box;
    }

    /// <summary>
    /// string→double 默认转换每次传输都必失败：DefaultValueConverter 抛出的异常被 ConvertHelper 捕获，
    /// WPF 稳定报出事件 6（BadConverterForTransfer）。用户转换器 Convert/ConvertBack 抛异常属
    /// 故意不捕获路径（BindingExpression bug 992237），会直接终止进程，不可用作探针。
    /// </summary>
    private static TextBlock BuildConvertProbe()
    {
        var block = new TextBlock();
        AutomationProperties.SetAutomationId(block, ConvertProbeAutomationId);
        block.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(Model.Name)));
        return block;
    }

    private static Button BuildProbeButton(Panel panel)
    {
        var probe = new Button { Content = "Probe binding error" };
        AutomationProperties.SetAutomationId(probe, ProbeAutomationId);
        probe.Click += (_, _) => TriggerFailures(panel);
        return probe;
    }

    private static bool IsTraceRequested()
    {
        var value = Environment.GetEnvironmentVariable(TraceVariable)?.Trim().ToLowerInvariant();
        return value is not (null or "" or "0" or "false");
    }

    private static void TriggerFailures(Panel panel)
    {
        Commit(panel, EditorAutomationId, "Alice");
        Commit(panel, EditorAutomationId, "throw");   // 源 setter 抛异常 → 追踪事件 8（开追踪时）
        Commit(panel, ProbeBoxAutomationId, "Alice"); // 复位并清除既有验证错误
        Commit(panel, ProbeBoxAutomationId, "blocked"); // BlockedNameRule 失败 → Validation.Error Added
    }

    private static void Commit(Panel panel, string automationId, string value)
    {
        var box = panel.Children.OfType<TextBox>()
            .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == automationId);
        if (box is null) return;
        var expression = BindingOperations.GetBindingExpression(box, TextBox.TextProperty);
        if (expression is null) return;
        // SetCurrentValue 保留绑定；显式 UpdateSource 提交当前值。
        box.SetCurrentValue(TextBox.TextProperty, value);
        expression.UpdateSource();
    }
}
